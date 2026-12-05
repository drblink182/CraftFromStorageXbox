using System;
using System.Collections.Generic;
using BepInEx.Logging;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using SpaceCraft;
using Unity.Netcode;
using UnityEngine;

namespace CraftFromStorageXbox;

internal static class CoOpDiagnostics
{
    private static Func<bool> enabled;
    private static Func<float> range;
    private static ManualLogSource log;

    internal static void Install(Harmony harmony, Func<bool> enabledSetting, Func<float> rangeSetting, ManualLogSource logger)
    {
        enabled = enabledSetting;
        range = rangeSetting;
        log = logger;
        var handler = typeof(InventoriesHandler);
        Patch(typeof(UiWindowCraft), nameof(UiWindowCraft.OnOpen), nameof(ObserveVisibility));
        Patch(handler, nameof(InventoriesHandler.BeginInventoryWatch), nameof(WatchOpened), typeof(Inventory));
        Patch(handler, nameof(InventoriesHandler.StopInventoryWatch), nameof(WatchClosed), typeof(Inventory));
        Patch(handler, nameof(InventoriesHandler.OnClientDisconnectCallback), nameof(PlayerDisconnected), typeof(ulong));
        harmony.Patch(Target(handler, nameof(InventoriesHandler.GetOrCreateNewInventoryFromWoIDServerRpc),
            new[] { typeof(int), typeof(RpcParams) }), prefix: Hook(nameof(WorldRead)));
        harmony.Patch(Target(handler, nameof(InventoriesHandler.GetOrCreateNewInventoryServerRpc),
            new[] { typeof(bool), typeof(int), typeof(int), typeof(int), typeof(Il2CppStructArray<int>),
                typeof(Il2CppStructArray<int>), typeof(RpcParams) }), prefix: Hook(nameof(InventoryRead)));
        var receipt = new[] { typeof(int), typeof(int), typeof(Il2CppStructArray<int>), typeof(Il2CppStructArray<int>),
            typeof(bool), typeof(ClientRpcParams) };
        harmony.Patch(Target(handler, nameof(InventoriesHandler.RetrieveInventoryClientRpc), receipt),
            prefix: Hook(nameof(ReceiptBefore)), postfix: Hook(nameof(InventoryReceived)));
        harmony.Patch(Target(handler, nameof(InventoriesHandler.DirtyInventoryClientRpc), receipt),
            prefix: Hook(nameof(ReceiptBefore)), postfix: Hook(nameof(InventoryUpdated)));

        harmony.Patch(Target(handler, nameof(InventoriesHandler.TransferItemServerRpc),
                new[] { typeof(int), typeof(int), typeof(int), typeof(RpcParams) }),
            prefix: Hook(nameof(TransferBefore)), postfix: Hook(nameof(TransferAfter)));

        void Patch(Type type, string target, string observer, params Type[] parameters) =>
            harmony.Patch(Target(type, target, parameters), postfix: Hook(observer));
    }

    private static System.Reflection.MethodInfo Target(Type type, string name, Type[] parameters) =>
        AccessTools.DeclaredMethod(type, name, parameters) ?? throw new MissingMethodException(type.FullName, name);

    private static HarmonyMethod Hook(string name) => new(AccessTools.DeclaredMethod(typeof(CoOpDiagnostics), name));

    private static void Observe(Action<NetworkManager> action, bool includeSoloHost = false)
    {
        try
        {
            var network = NetworkManager.Singleton;
            if (enabled() && network != null && network.IsListening &&
                (!network.IsServer || includeSoloHost || !DirectCraft.IsSolo()))
                action(network);
        }
        catch (Exception error) { log.LogWarning($"Co-op observation failed: {error.Message}"); }
    }

    private static void ObserveVisibility() => Observe(network =>
    {
        var player = Managers.GetManager<PlayersManager>()?.GetActivePlayerController();
        var objects = WorldObjectsHandler.Instance?.GetConstructedWorldObjects();
        var inventories = InventoriesHandler.Instance;
        if (player == null || objects == null || inventories == null)
        {
            log.LogInfo($"Co-op {Role(network)} closed-storage visibility unavailable (player={player != null}, " +
                $"world registry={objects != null}, inventory handler={inventories != null}).");
            return;
        }

        var position = player.transform.position;
        var planet = Managers.GetManager<PlanetLoader>()?.GetCurrentPlanetData();
        var nearby = new List<string>();
        foreach (var worldObject in objects)
        {
            if (worldObject == null || !worldObject.GetIsPlaced())
                continue;
            var group = worldObject.GetGroup()?.GetId();
            var distance = Vector3.Distance(position, worldObject.GetPosition());
            if (group is not ("Container1" or "Container2" or "Container3" or "Locker1") || !float.IsFinite(distance) || distance > range())
                continue;
            int id = worldObject.GetLinkedInventoryId();
            nearby.Add($"{group}/world={worldObject.GetId()}/inventory={id}/planet={worldObject.GetPlanetHash()}/" +
                $"cached={(id > 0 && inventories.GetInventoryById(id) != null)}/distance={distance:F1}");
        }
        nearby.Sort(StringComparer.Ordinal);
        log.LogInfo($"Co-op {Role(network)} storage visibility scenePlanet={planet?.GetPlanetHash()} range={range()}m: {string.Join("; ", nearby)}");
    });

    private static void WatchOpened(Inventory __0) => Watch("watch began", __0);
    private static void WatchClosed(Inventory __0) => Watch("watch stopped", __0);

    private static void Watch(string action, Inventory inventory) => Observe(network =>
        log.LogInfo($"Co-op {Role(network)} {action}: {Snapshot(inventory)}"));

    private static void PlayerDisconnected(ulong __0) => Observe(network =>
        log.LogInfo($"Co-op {Role(network)} vanilla inventory disconnect cleanup client={__0}"), includeSoloHost: true);

    private static void WorldRead(InventoriesHandler __instance, int __0, RpcParams __1) => Observe(network =>
    {
        if (network.IsServer && __instance.__rpc_exec_stage == NetworkBehaviour.__RpcExecStage.Execute)
            log.LogInfo($"Co-op host vanilla world inventory read world={__0} {Sender(__1.Receive.SenderClientId)}");
    });

    private static void InventoryRead(InventoriesHandler __instance, int __2, RpcParams __6) => Observe(network =>
    {
        if (network.IsServer && __instance.__rpc_exec_stage == NetworkBehaviour.__RpcExecStage.Execute)
            log.LogInfo($"Co-op host vanilla inventory read inventory={__2} {Sender(__6.Receive.SenderClientId)}");
    });

    private static void ReceiptBefore(InventoriesHandler __instance, out bool __state)
    {
        __state = false;
        var received = false;
        Observe(_ => received = __instance.__rpc_exec_stage != NetworkBehaviour.__RpcExecStage.Send);
        __state = received;
    }

    private static void InventoryReceived(InventoriesHandler __instance, int __1, bool __state)
    {
        if (__state)
            Receipt(__instance, __1, "read receipt");
    }

    private static void InventoryUpdated(InventoriesHandler __instance, int __1, bool __state)
    {
        if (__state)
            Receipt(__instance, __1, "dirty receipt");
    }

    private static void Receipt(InventoriesHandler handler, int id, string eventName) => Observe(network =>
        log.LogInfo($"Co-op {Role(network)} {eventName} inventory={id}: {Snapshot(handler.GetInventoryById(id))}"));

    private static void TransferBefore(InventoriesHandler __instance, int __0, int __1, int __2, RpcParams __3, out bool __state)
    {
        bool recorded = false;
        Observe(network =>
        {
            // Negative source IDs are mod requests riding on this RPC, not transfers.
            if (__0 < 0 || !network.IsServer || __instance.__rpc_exec_stage != NetworkBehaviour.__RpcExecStage.Execute)
                return;

            var from = __instance.GetInventoryById(__0);
            var to = __instance.GetInventoryById(__1);
            var world = WorldObjectsHandler.Instance;
            var item = world?.GetWorldObjectViaId(__2);
            var container = (from == null ? null : world?.GetWorldObjectForInventory(from)) ??
                (to == null ? null : world?.GetWorldObjectForInventory(to));
            var sender = __3.Receive.SenderClientId;
            var player = Managers.GetManager<PlayersManager>()?.GetOwnedPlayerController(sender);
            float? distance = player == null || container == null ? null :
                Vector3.Distance(player.transform.position, container.GetPosition());
            log.LogInfo($"Co-op host transfer before item={__2} {Sender(sender)} targetPlanet={container?.GetPlanetHash()} " +
                $"distance={distance?.ToString("F1")} sourceHasItem={(item != null && from?.ContainWorldObject(item) == true)} " +
                $"destinationAcceptsItem={(item != null && to?.GetIsAuthorized(item) == true)} locked={item?.GetIsLockedInInventory()} " +
                $"from={__0} {Snapshot(from)} to={__1} {Snapshot(to)}");
            recorded = true;
            if (sender != network.LocalClientId && player?.GetPlayerBackpack()?.GetInventory()?.GetId() == __1)
                ObserveLocker(__instance, from, sender, "vanilla withdrawal request", log);
        });
        __state = recorded;
    }

    private static void TransferAfter(InventoriesHandler __instance, int __0, int __1, int __2, bool __state)
    {
        if (__state)
            Observe(_ => log.LogInfo($"Co-op host transfer after item={__2} from={__0} {Snapshot(__instance.GetInventoryById(__0))} " +
                $"to={__1} {Snapshot(__instance.GetInventoryById(__1))}"));
    }

    private static string Sender(ulong id)
    {
        var player = Managers.GetManager<PlayersManager>()?.GetOwnedPlayerController(id);
        var planet = Managers.GetManager<PlanetLoader>()?.GetCurrentPlanetData();
        return $"sender={id} resolved={player != null} owner={player?.OwnerClientId} observedPosition={player?.transform.position} " +
            $"serverScenePlanet={planet?.GetPlanetHash()} backpack={player?.GetPlayerBackpack()?.GetInventory()?.GetId()}";
    }

    internal static void ObserveLocker(InventoriesHandler handler, Inventory inventory, ulong peer, string sample,
        ManualLogSource logger)
    {
        if (handler == null || inventory == null)
            return;
        try
        {
            int id = inventory.GetId();
            var world = WorldObjectsHandler.Instance?.GetWorldObjectForInventory(inventory);
            if (world == null || world.GetLinkedInventoryId() != id || !world.GetIsPlaced() ||
                !NearbyIngredients.IsStorageBlueprint(world.GetGroup()))
            {
                logger.LogInfo($"Host locker observation sample={sample} peer={peer} inventory={id} lockerIdentity=unverified.");
                return;
            }

            var watchers = handler._clientInventoryWatchers;
            uint? watches = null;
            if (watchers != null)
            {
                if (!watchers.TryGetValue(id, out var byPeer))
                    watches = 0;
                else if (byPeer != null)
                    watches = byPeer.TryGetValue(peer, out uint count) ? count : 0u;
            }

            var root = world.GetGameObject();
            string ownership = "locker object unavailable";
            if (root != null)
            {
                var component = root.GetComponent<OwnershipSwitcher>();
                ownership = component == null ? "absent on root" : !component.IsSpawned ? "unspawned on root" :
                    $"spawn={component.NetworkObjectId} owner={component.OwnerClientId} locked={component.GetIsLocked()}";
            }
            logger.LogInfo($"Host locker observation sample={sample} peer={peer} inventory={id} " +
                $"world={world.GetId()} group={world.GetGroup().GetId()} peerWatchCount={watches?.ToString() ?? "unknown"} " +
                $"rootOwnershipSwitcher=[{ownership}] withdrawalPermission=unverified.");
        }
        catch (Exception error) { logger.LogWarning($"Host locker observation unavailable for peer={peer}: {error.Message}"); }
    }

    private static string Snapshot(Inventory inventory)
    {
        var items = inventory?.GetInsideWorldObjects();
        if (items == null)
            return "cache unavailable";
        var ids = new List<int>(items.Count);
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (item != null)
                ids.Add(item.GetId());
        }
        // In slot order, so a receipt shows the order the items arrived in as well as which they are.
        return $"inventory={inventory.GetId()} watching={inventory._watchingInventory} " +
            $"slots={items.Count}/{inventory.GetSize()} items=[{string.Join(",", ids)}]";
    }

    private static string Role(NetworkManager network) => network.IsServer ? "host" : "client";
}
