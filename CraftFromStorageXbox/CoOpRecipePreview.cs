using System;
using System.Collections.Generic;
using BepInEx.Logging;
using HarmonyLib;
using SpaceCraft;
using Unity.Netcode;
using UnityEngine;

namespace CraftFromStorageXbox;

internal static class CoOpRecipePreview
{
    private static Func<bool> enabled;
    private static Func<float> range;
    private static Func<int> traceInventory;
    private static ManualLogSource log;
    private static Preview active;
    internal static bool HasWindow => active != null;

    private sealed class Preview
    {
        internal IntPtr Window;
        internal IntPtr Player;
        internal IntPtr Connection;
        internal ulong ClientId;
        internal int Planet;
        internal bool Scanned;
        internal List<Storage> Sources;
        internal bool LoggedSkip;
        internal readonly HashSet<string> ReportedRecipes = new(StringComparer.Ordinal);
    }

    private sealed class Storage
    {
        internal Vector3 Position;
        internal int InventoryId;
        internal Dictionary<int, string> Items;
    }

    internal static void Install(Harmony harmony, Func<bool> enabledSetting, Func<float> rangeSetting,
        Func<int> traceInventorySetting, ManualLogSource logger)
    {
        enabled = enabledSetting;
        range = rangeSetting;
        traceInventory = traceInventorySetting;
        log = logger;
        Add(typeof(UiWindowCraft), nameof(UiWindowCraft.OnOpen), nameof(Open), false);
        Add(typeof(UiWindow), nameof(UiWindow.OnClose), nameof(Close), false);
        Add(typeof(NetworkManager), nameof(NetworkManager.Shutdown), nameof(Disconnect), true, typeof(bool));
        Add(typeof(NetworkManager), "ShutdownInternal", nameof(Disconnect), true);

        void Add(Type type, string method, string observer, bool prefix, params Type[] arguments)
        {
            var target = AccessTools.DeclaredMethod(type, method, arguments) ?? throw new MissingMethodException(type.FullName, method);
            var patch = new HarmonyMethod(AccessTools.DeclaredMethod(typeof(CoOpRecipePreview), observer));
            harmony.Patch(target, prefix: prefix ? patch : null, postfix: prefix ? null : patch);
        }
    }

    private static PlayerMainController LocalPlayer() => Managers.GetManager<PlayersManager>()?.GetActivePlayerController();
    private static PlanetData Planet() => Managers.GetManager<PlanetLoader>()?.GetCurrentPlanetData();

    private static void Open(UiWindowCraft __instance)
    {
        active = null;
        try
        {
            var network = NetworkManager.Singleton;
            if (!enabled() || DirectCraft.IsSolo())
                return;
            if (network == null || !network.IsListening || network.ShutdownInProgress)
            {
                log.LogInfo("Cache-only preview: open skipped (no listening session or shutdown in progress).");
                return;
            }
            var player = LocalPlayer();
            var planet = Planet();
            if (player == null || planet == null)
            {
                log.LogInfo($"Cache-only preview: open skipped (localPlayer={player != null}, planet={planet != null}).");
                return;
            }
            active = new Preview
            {
                Window = __instance.Pointer, Player = player.Pointer, Planet = planet.GetPlanetHash(),
                Connection = network.Pointer, ClientId = network.LocalClientId
            };
            log.LogInfo($"Cache-only preview: craft window opened client={active.ClientId} planet={active.Planet}.");
        }
        catch (Exception error) { log.LogWarning($"Could not open cache-only preview: {error.Message}"); }
    }

    private static List<Storage> ScanCache(Vector3 position, int planet)
    {
        var sources = new List<Storage>();
        var seen = new HashSet<ulong>();
        var handler = InventoriesHandler.Instance;
        int cached = 0;
        float radius = range();
        int target = traceInventory();
        string trace = null;
        foreach (var proxy in UnityEngine.Object.FindObjectsOfType<InventoryAssociatedProxy>())
        {
            if (proxy == null || !proxy.IsSpawned || proxy.GetSecondaryInventoryIndex() >= 0)
                continue;
            var storagePosition = proxy.transform.position;
            float distance = Vector3.Distance(position, storagePosition);
            string decision = Inspect(proxy, storagePosition, distance);
            if (target > 0 && proxy._inventoryId == target)
            {
                // Multiple proxies can refer to one inventory. Prefer an admitted source.
                if (trace == null || decision == "included")
                    trace = $"proxy={proxy.NetworkObjectId} distance={distance:F3}m decision={decision}";
            }
        }
        if (target > 0)
            log.LogInfo($"Preview range trace: inventory={target} player={position} range={radius:G}m " +
                (trace ?? "distance=unavailable decision=no spawned primary proxy with this inventory ID"));
        log.LogInfo($"Cache-only preview: in-range proxies={sources.Count}, cached={cached}, unavailable={sources.Count - cached}.");
        return sources;

        string Inspect(InventoryAssociatedProxy proxy, Vector3 storagePosition, float distance)
        {
            if (!float.IsFinite(distance))
                return "excluded: non-finite distance";
            if (!(distance <= radius))
                return "excluded: outside range";
            var world = proxy._worldObject;
            int worldPlanet = world?.GetPlanetHash() ?? 0;
            if (worldPlanet != 0 && worldPlanet != planet)
                return "excluded: different planet";
            var group = proxy.GetComponentInParent<GroupNetworkBase>()?.GetGroup() ??
                proxy.GetComponentInChildren<GroupNetworkBase>(true)?.GetGroup() ?? world?.GetGroup();
            if (!NearbyIngredients.IsStorageBlueprint(group))
                return "excluded: ineligible storage group";
            if (!seen.Add(proxy.NetworkObjectId))
                return "excluded: duplicate proxy";

            var source = new Storage { Position = storagePosition, InventoryId = proxy._inventoryId };
            sources.Add(source);
            if (source.InventoryId <= 0 || world == null || world.GetId() <= 0 || world.GetGroup()?.GetId() != group.GetId())
                return "unavailable: unresolved storage identity";
            int linked = world.GetLinkedInventoryId();
            if (linked > 0 && linked != source.InventoryId)
                return "unavailable: inventory link mismatch";
            // GetInventoryById is the synchronous local lookup. An empty cache is a valid result.
            var inventory = handler?.GetInventoryById(source.InventoryId);
            if (inventory == null || inventory.GetId() != source.InventoryId)
                return "unavailable: no matching cached inventory";
            source.Items = Snapshot(inventory);
            if (source.Items == null)
                return "unavailable: incomplete cached items";
            cached++;
            log.LogInfo($"Cache-only preview: proxy={proxy.NetworkObjectId} world={world.GetId()} inventory={source.InventoryId} " +
                $"distance={distance:F1}m usableItems={source.Items.Count}.");
            return "included";
        }
    }

    private static Dictionary<int, string> Snapshot(Inventory inventory)
    {
        var items = inventory?.GetInsideWorldObjects();
        if (items == null)
            return null;
        var snapshot = new Dictionary<int, string>();
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            var group = item?.GetGroup()?.GetId();
            if (string.IsNullOrEmpty(group) || item.GetId() <= 0)
                return null;
            if (!item.GetIsLockedInInventory())
                snapshot.TryAdd(item.GetId(), group);
        }
        return snapshot;
    }

    private static bool InRange(Vector3 player, Vector3 storage)
    {
        float distance = Vector3.Distance(player, storage);
        return float.IsFinite(distance) && distance <= range();
    }

    internal static void Show(GroupInfosDisplayer display, Group group, GroupInfosDisplayerBlocksSwitches flags)
    {
        var preview = active;
        var network = NetworkManager.Singleton;
        var player = LocalPlayer();
        var windows = Managers.GetManager<WindowsHandler>();
        string expired = null;
        if (!enabled() || network == null || !network.IsListening || network.ShutdownInProgress)
            expired = "preview disabled or session inactive";
        else if (network.Pointer != preview.Connection || network.LocalClientId != preview.ClientId || DirectCraft.IsSolo())
            expired = "connection or peer role changed";
        else if (player?.Pointer != preview.Player)
            expired = "local player changed";
        else if (Planet()?.GetPlanetHash() != preview.Planet)
            expired = "scene planet changed";
        if (expired != null)
        {
            Skip(expired);
            active = null;
            return;
        }

        var window = windows?.GetWindowViaUiId(DataConfig.UiType.Craft)?.TryCast<UiWindowCraft>();
        var recipe = group?.TryCast<GroupItem>();
        if (windows?.GetOpenedUi() != DataConfig.UiType.Craft || window?.Pointer != preview.Window)
            Skip("craft window mismatch");
        else if (flags == null || !flags.showRecipe || !flags.showIngredientsAvailibility)
            Skip("recipe or ingredient tooltip block disabled");
        else if (!window.canCraft)
            Skip("station canCraft=false");
        else if (!Plugin.IsSupportedRecipe(window.sourceCrafter, recipe))
            Skip("recipe unavailable at this station or crafted in world");
        else if (!Plugin.RequiresIngredients())
            Skip("free crafting or game settings unavailable");
        else if (display.nameText?.text == null)
            Skip("tooltip title unavailable");
        else
        {
            // Log only. The user prefers lit ingredient icons to text, so nothing is added to the panel.
            // A null indicator means the host path applies and the ingredient icons carry the information.
            string indicator = Describe(preview, network, player, recipe, out var contributions);
            if (preview.ReportedRecipes.Add(recipe.GetId()))
            {
                log.LogInfo($"Cache-only preview: recipe={recipe.GetId()} showName={flags.showName} canCraft={window.canCraft} {indicator ?? "no text (host co-op crafting applies)"}." +
                    (contributions == null ? "" : $" Ingredients by inventory (ID=count): [{string.Join(", ", contributions)}]."));
                if (network.IsHost)
                    Plugin.ObserveHostRecipe(network, window.sourceCrafter, recipe);
            }
        }

        void Skip(string reason)
        {
            if (preview.LoggedSkip)
                return;
            preview.LoggedSkip = true;
            log.LogInfo($"Cache-only preview: first tooltip skip={reason} group={group?.GetId()} " +
                $"showName={flags?.showName} showRecipe={flags?.showRecipe} availability={flags?.showIngredientsAvailibility}.");
        }
    }

    private static string Describe(Preview preview, NetworkManager network, PlayerMainController player, GroupItem recipe,
        out List<string> contributions)
    {
        contributions = null;
        if (network.IsServer)
        {
            // With host co-op crafting on, the ingredient icons show availability, so add no text.
            if (Plugin.HostCraftApplies())
                return null;
            NearbyIngredients.Describe(player, recipe, range(), true, true, out _, out _, out bool complete, out _);
            return complete ? "Co-op preview: known ingredients cover recipe" : "Co-op preview: known ingredients incomplete";
        }

        var position = player.transform.position;
        if (!preview.Scanned)
        {
            // At most one local scan per crafting window, on the first supported tooltip.
            preview.Scanned = true;
            preview.Sources = ScanCache(position, preview.Planet);
        }
        var backpack = player.GetPlayerBackpack()?.GetInventory();
        var known = Snapshot(backpack);
        var ingredients = recipe.GetRecipe()?.GetIngredientsGroupInRecipe();
        if (preview.Sources == null || known == null || ingredients == null)
            return "Co-op preview: cached ingredients unavailable";

        var needed = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < ingredients.Count; i++)
        {
            var id = ingredients[i]?.GetId();
            if (string.IsNullOrEmpty(id))
                return "Co-op preview: recipe unavailable";
            needed.TryGetValue(id, out int count);
            needed[id] = count + 1;
        }
        var seen = new HashSet<int>();
        var inventories = new HashSet<int> { backpack.GetId() };
        var detail = preview.ReportedRecipes.Contains(recipe.GetId()) ? null : new List<string>();
        contributions = detail;
        int covered = Count(backpack.GetId(), known);
        int unavailable = 0;
        foreach (var source in preview.Sources)
        {
            if (!InRange(position, source.Position))
                continue;
            if (source.Items == null)
                unavailable++;
            else if (inventories.Add(source.InventoryId))
                covered += Count(source.InventoryId, source.Items);
        }
        return $"Co-op preview: {covered}/{ingredients.Count} known ingredients (cached), {unavailable} storage unavailable";

        int Count(int inventoryId, Dictionary<int, string> items)
        {
            int used = 0;
            foreach (var item in items)
            {
                if (needed.TryGetValue(item.Value, out var remaining) && remaining > 0 && seen.Add(item.Key))
                {
                    needed[item.Value] = remaining - 1;
                    used++;
                }
            }
            if (used > 0)
                detail?.Add($"{inventoryId}={used}");
            return used;
        }
    }

    private static void Close(UiWindow __instance)
    {
        if (active?.Window == __instance.Pointer)
        {
            if (!active.LoggedSkip && active.ReportedRecipes.Count == 0)
                log.LogInfo("Cache-only preview: window closed without a reported recipe tooltip or guard skip.");
            active = null;
        }
    }

    private static void Disconnect() => active = null;
}
