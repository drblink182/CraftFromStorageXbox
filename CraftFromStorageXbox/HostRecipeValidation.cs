using System.Collections.Generic;
using System.Diagnostics;
using BepInEx.Logging;
using SpaceCraft;
using Unity.Netcode;
using Unity.Netcode.Components;
using UnityEngine;

namespace CraftFromStorageXbox;

internal static class HostRecipeValidation
{
    // The host selects the bench and recipe. No remote request or inventory operation is dispatched.
    internal static void Observe(NetworkManager network, ActionCrafter station, GroupItem recipe, float range,
        bool preferBackpack, ManualLogSource log)
    {
        if (!network.IsHost || !network.IsListening || network.ShutdownInProgress)
            return;
        var peers = network.ConnectedClientsIds;
        if (peers == null || peers.Cast<Il2CppSystem.Collections.Generic.IReadOnlyCollection<ulong>>().Count != 2 ||
            (peers[0] != network.LocalClientId && peers[1] != network.LocalClientId))
        {
            log.LogInfo("Host recipe probe skipped: requires one host and one remote player.");
            return;
        }
        ulong peer = peers[0] == network.LocalClientId ? peers[1] : peers[0];
        var players = Managers.GetManager<PlayersManager>();
        var player = players?.GetOwnedPlayerController(peer);
        var host = players?.GetActivePlayerController();
        if (peer == network.LocalClientId || player == null || !player.IsSpawned || player.OwnerClientId != peer ||
            host == null || host.Pointer == player.Pointer)
        {
            log.LogInfo($"Host recipe probe skipped: no distinct spawned controller for remote peer={peer}.");
            return;
        }
        var pack = player.GetPlayerBackpack()?.GetInventory();
        var localPack = host.GetPlayerBackpack()?.GetInventory();
        if (pack == null || localPack == null || pack.GetId() <= 0 || pack.GetId() == localPack.GetId() ||
            InventoriesHandler.Instance?.GetInventoryById(pack.GetId())?.Pointer != pack.Pointer)
        {
            log.LogInfo($"Host recipe probe skipped: remote backpack registry identity unavailable for peer={peer}.");
            return;
        }

        var position = player.transform.position;
        var scene = Managers.GetManager<PlanetLoader>()?.GetCurrentPlanetData();
        float distance = Vector3.Distance(position, station.transform.position);
        if (!float.IsFinite(distance) || scene == null)
        {
            log.LogInfo($"Host recipe probe skipped: station distance or host scene unavailable for peer={peer}.");
            return;
        }
        var sync = player.NetworkObject.GetComponent<NetworkTransform>();
        var stationWorld = station.GetComponentInParent<WorldObjectAssociated>()?._worldObjectAssociated;
        log.LogInfo($"Host recipe probe peer={peer} owner={player.OwnerClientId} positionObserved={position} " +
            $"rootSyncServerAuthoritative={sync?.IsServerAuthoritative().ToString() ?? "unknown"} hostScenePlanet={scene.GetPlanetHash()} " +
            $"stationWorld={stationWorld?.GetId().ToString() ?? "unknown"} stationPlanet={stationWorld?.GetPlanetHash().ToString() ?? "unknown"} remoteToHostBench={distance:F3}m " +
            $"recipe={recipe.GetId()} stationType={station.GetCrafterIdentifier()} stationSupportsRecipe={Plugin.IsSupportedRecipe(station, recipe)} " +
            $"stationEnabled={station.isActiveAndEnabled && !station.cantCraft} hostPlanetScene={scene.GetPlanetSceneName()} " +
            $"ngoSceneManagement={network.NetworkConfig.EnableSceneManagement} distributedAuthority={network.DistributedAuthorityMode}. " +
            "Remote position authority, planet, station access and storage permission unverified.");

        var plan = NearbyIngredients.InspectRegistry(player, recipe, range, preferBackpack, true,
            out var plannedPack, out var selected, out var complete, out _);
        var contents = pack.GetInsideWorldObjects();
        if (plannedPack?.Pointer != pack.Pointer || contents == null)
        {
            log.LogInfo($"Host recipe probe peer={peer} inventory snapshot unavailable.");
            return;
        }
        int freedSlots = 0;
        var itemIds = new List<string>(selected.Count);
        foreach (var selection in selected)
        {
            int inventoryId = selection.Inventory.GetId();
            if (inventoryId == pack.GetId())
                freedSlots++;
            itemIds.Add($"{inventoryId}/{selection.Item.GetId()}");
        }
        string outputFits = complete ? DirectCraft.HasOutputSpace(pack, selected).ToString() : "unevaluated (incomplete plan)";
        log.LogInfo($"Host recipe probe peer={peer} recipe={recipe.GetId()} backpack={pack.GetId()} " +
            $"slots={contents.Count}/{pack.GetSize()} selectedBackpackSlots={freedSlots} livePlanComplete={complete} " +
            $"oneOutputFitsAfterInputs={outputFits} selectedInventory/item=[{string.Join(", ", itemIds)}] " +
            $"outputItemAcceptance=unverified; {plan}.");

        var observedLockers = new HashSet<int>();
        foreach (var selection in selected)
        {
            int id = selection.Inventory.GetId();
            if (id != pack.GetId() && observedLockers.Add(id))
                CoOpDiagnostics.ObserveLocker(InventoriesHandler.Instance, selection.Inventory, peer, "recipe hover", log);
        }

        if (sync == null || !sync.IsSpawned || sync.OwnerClientId != peer ||
            sync.NetworkObjectId != player.NetworkObjectId || sync.IsServerAuthoritative())
        {
            log.LogInfo($"Host position sample peer={peer} unavailable: no matching spawned owner-authoritative root.");
            return;
        }

        // Bracket the local read. The replicated tick is message data, not a host receipt timestamp.
        long start = Stopwatch.GetTimestamp();
        var inbound = sync.InboundState;
        long end = Stopwatch.GetTimestamp();
        var hostTime = network.ServerTime;
        log.LogInfo($"Host position sample peer={peer} spawn={sync.NetworkObjectId} rootInstance={sync.GetInstanceID()} " +
            $"hostReadStart={start} hostReadEnd={end} clockHz={Stopwatch.Frequency} " +
            $"hostTick={hostTime.Tick} tickRate={hostTime.TickRate} inboundTick={inbound.NetworkTick} " +
            $"positionX={inbound.HasPositionX} positionY={inbound.HasPositionY} positionZ={inbound.HasPositionZ} " +
            $"synchronizing={inbound.IsSynchronizing} teleporting={inbound.IsTeleportingNextFrame}.");
    }
}
