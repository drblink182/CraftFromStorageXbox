using System;
using System.Collections.Generic;
using SpaceCraft;

namespace CraftFromStorageXbox;

internal static class NearbyIngredients
{
    private readonly record struct Source(Inventory Inventory, float DistanceSquared);
    internal readonly record struct Selection(Inventory Inventory, WorldObject Item);

    internal static string Describe(PlayerMainController player, Group recipe, float range, bool preferBackpack,
        bool samePlanetOnly, out Inventory backpack, out List<Selection> staged, out bool complete,
        out bool backpackSufficient)
    {
        var localPlayer = Managers.GetManager<PlayersManager>()?.GetActivePlayerController();
        if (player == null || localPlayer == null || player.Pointer != localPlayer.Pointer)
        {
            staged = new List<Selection>();
            complete = backpackSufficient = false;
            backpack = player?.GetPlayerBackpack()?.GetInventory();
            return "unavailable (requesting player is not the local player)";
        }
        return InspectRegistry(player, recipe, range, preferBackpack, samePlanetOnly, out backpack, out staged,
            out complete, out backpackSufficient);
    }

    private readonly record struct ItemInfo(WorldObject Item, string Group, int Id);

    // What reuseThisFrame keeps: the storage in range and the unlocked items of each inventory read so far.
    // Valid for one frame. Any call without reuse forgets it, so a craft never plans from it and nothing
    // planned after a craft in the same frame sees the items it consumed.
    private sealed class Kept
    {
        internal float Range;
        internal bool PlanetOnly;
        internal Func<WorldObject, Inventory, bool> Eligible;
        internal List<Source> Sources;
    }

    // The storage in range depends on who is asking, so it is kept per player; with two guests asking in
    // one frame neither pushes the other's scan out. Item lists do not depend on the player and are shared.
    private static int keptFrame = -1;
    private static readonly Dictionary<IntPtr, Kept> keptByPlayer = new();
    private static readonly Dictionary<int, List<ItemInfo>> keptItems = new();

    // Read-only snapshot. Range is relative to this controller; planet filtering uses the local scene.
    // The optional filter drops storage a caller may not take from, so the plan falls through to the next source.
    // reuseThisFrame is for answering many read-only questions in one frame (a guest asking about every
    // recipe of a bench): the scan of all constructed objects and the item lists are then read once.
    // onlyThese replaces the recipe's ingredients with a given set of group IDs and counts, and is
    // planned from storage alone: the backpack is not a source. The recipe then need not have ingredients.
    internal static string InspectRegistry(PlayerMainController player, Group recipe, float range, bool preferBackpack,
        bool samePlanetOnly, out Inventory backpack, out List<Selection> staged, out bool complete,
        out bool backpackSufficient, Func<WorldObject, Inventory, bool> eligible = null, bool reuseThisFrame = false,
        Dictionary<string, int> onlyThese = null)
    {
        staged = new List<Selection>();
        var selected = staged;
        complete = false;
        backpackSufficient = false;
        backpack = player?.GetPlayerBackpack()?.GetInventory();
        var objects = Managers.GetManager<WorldObjectsHandler>()?.GetConstructedWorldObjects();
        var inventories = InventoriesHandler.Instance;
        var planet = Managers.GetManager<PlanetLoader>()?.GetCurrentPlanetData();
        var ingredients = recipe?.GetRecipe()?.GetIngredientsGroupInRecipe();
        if (backpack == null || objects == null || inventories == null || (samePlanetOnly && planet == null) ||
            (ingredients == null && onlyThese == null) || !float.IsFinite(range))
            return $"unavailable (backpack={backpack != null}, constructed objects={objects != null}, " +
                $"inventory manager={inventories != null}, planet={planet != null}, recipe ingredients={ingredients != null}, range={range})";

        var remaining = new SortedDictionary<string, int>(StringComparer.Ordinal);
        if (onlyThese != null)
            foreach (var wanted in onlyThese)
                remaining[wanted.Key] = wanted.Value;
        for (int index = 0; onlyThese == null && index < ingredients.Count; index++)
        {
            var id = ingredients[index]?.GetId();
            if (string.IsNullOrEmpty(id))
                return "unavailable (recipe ingredient has no group ID)";
            remaining.TryGetValue(id, out var required);
            remaining[id] = required + 1;
        }

        int frame = UnityEngine.Time.frameCount;
        if (!reuseThisFrame || keptFrame != frame)
        {
            // A new frame, or a caller that has to read everything fresh: forget what was kept.
            keptByPlayer.Clear();
            keptItems.Clear();
            keptFrame = reuseThisFrame ? frame : -1;
        }
        Kept mine = null;
        bool kept = reuseThisFrame && keptByPlayer.TryGetValue(player.Pointer, out mine) && mine.Range == range &&
            mine.PlanetOnly == samePlanetOnly && Equals(mine.Eligible, eligible);
        var position = player.transform.position;
        var planetHash = planet?.GetPlanetHash();
        var rangeSquared = (double)range * range;
        var sources = kept ? mine.Sources : new List<Source>();
        int backpackId = backpack.GetId();
        if (!kept)
        foreach (var worldObject in objects)
        {
            if (worldObject == null)
                continue;
            // The same tests as ever, cheapest first: most placed objects have no inventory, and most
            // storage is out of range. The blueprint test reads a text ID, so it comes last.
            int id = worldObject.GetLinkedInventoryId();
            if (id <= 0 || id == backpackId)
                continue;
            float distanceSquared = (worldObject.GetPosition() - position).sqrMagnitude;
            if (!float.IsFinite(distanceSquared) || distanceSquared > rangeSquared || !worldObject.GetIsPlaced() ||
                (samePlanetOnly && worldObject.GetPlanetHash() != planetHash) ||
                !IsStorageBlueprint(worldObject.GetGroup()))
                continue;

            var inventory = inventories.GetInventoryById(id);
            if (inventory != null && inventory.GetId() == id && (eligible == null || eligible(worldObject, inventory)))
                sources.Add(new Source(inventory, distanceSquared));
        }

        if (!kept)
            sources.Sort((left, right) =>
            {
                int distance = left.DistanceSquared.CompareTo(right.DistanceSquared);
                return distance != 0 ? distance : left.Inventory.GetId().CompareTo(right.Inventory.GetId());
            });
        if (reuseThisFrame && !kept)
            keptByPlayer[player.Pointer] = new Kept { Range = range, PlanetOnly = samePlanetOnly, Eligible = eligible, Sources = sources };

        var usedInventories = new HashSet<int>();
        var usedItems = new HashSet<int>();
        var allocations = new List<string>();
        backpackSufficient = ingredients != null && backpack.ContainsItems(ingredients);
        if (preferBackpack && onlyThese == null)
            Count(backpack, -1);
        foreach (var source in sources)
            Count(source.Inventory, source.DistanceSquared);
        if (!preferBackpack && onlyThese == null)
            Count(backpack, -1);

        complete = remaining.Count == 0;
        return $"range {range:G} m, eligible storage {sources.Count}, allocations [{string.Join(", ", allocations)}], " +
            $"remaining [{string.Join(", ", remaining)}]";

        // distanceSquared below zero stands for the backpack. The description of a source is only put
        // together when something is taken from it.
        void Count(Inventory inventory, double distanceSquared)
        {
            if (remaining.Count == 0 || !usedInventories.Add(inventory.GetId()))
                return;
            string label = null;
            string Label() => label ??= distanceSquared < 0 ? "backpack"
                : $"storage {inventory.GetId()} at {Math.Sqrt(distanceSquared):F1} m";

            if (reuseThisFrame)
            {
                // Same selection rule as below, over a list read once per frame.
                if (!keptItems.TryGetValue(inventory.GetId(), out var infos))
                {
                    infos = new List<ItemInfo>();
                    var inside = inventory.GetInsideWorldObjects();
                    for (int index = 0; inside != null && index < inside.Count; index++)
                    {
                        var item = inside[index];
                        var id = item?.GetGroup()?.GetId();
                        if (id != null && !item.GetIsLockedInInventory())
                            infos.Add(new ItemInfo(item, id, item.GetId()));
                    }
                    keptItems[inventory.GetId()] = infos;
                }
                for (int index = 0; index < infos.Count && remaining.Count > 0; index++)
                {
                    var info = infos[index];
                    if (!remaining.TryGetValue(info.Group, out var required) || !usedItems.Add(info.Id))
                        continue;
                    if (required == 1)
                        remaining.Remove(info.Group);
                    else
                        remaining[info.Group] = required - 1;
                    allocations.Add($"{info.Group} from {Label()}");
                    selected.Add(new Selection(inventory, info.Item));
                }
                return;
            }

            var items = inventory.GetInsideWorldObjects();
            if (items == null)
                return;
            for (int index = 0; index < items.Count && remaining.Count > 0; index++)
            {
                var item = items[index];
                var id = item?.GetGroup()?.GetId();
                if (id == null || !remaining.TryGetValue(id, out var required) ||
                    item.GetIsLockedInInventory() || !usedItems.Add(item.GetId()))
                    continue;

                if (required == 1)
                    remaining.Remove(id);
                else
                    remaining[id] = required - 1;
                allocations.Add($"{id} from {Label()}");
                selected.Add(new Selection(inventory, item));
            }
        }
    }

    private static Func<bool> includeMachines = () => false;
    private static string[] extraGroups = Array.Empty<string>();
    private static readonly Dictionary<string, bool> knownGroups = new(StringComparer.Ordinal);

    // Called once at load. Changing either setting needs a restart because results are cached per group.
    internal static void Configure(Func<bool> machines, string extraGroupPrefixes)
    {
        includeMachines = machines;
        extraGroups = (extraGroupPrefixes ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        knownGroups.Clear();
    }

    // Which placed blueprints count as storage to take ingredients from. The caller still requires a
    // placed object with a linked inventory.
    internal static bool IsStorageBlueprint(Group group)
    {
        var id = group?.GetId();
        if (id == null)
            return false;
        // All four IDs were observed on player-built storage with a matching linked inventory. Container3
        // (80 slots) was seen on December 4, 2026; until then it sat behind a prefab check, which that
        // storage did not pass. Locker1 (30 slots) was seen on December 6, 2026.
        if (id is "Container1" or "Container2" or "Container3" or "Locker1")
            return true;
        if (knownGroups.TryGetValue(id, out bool known))
            return known;

        var blueprint = group.TryCast<GroupConstructible>();
        var prefab = blueprint?.GetAssociatedGameObject();
        if (prefab == null)
        {
            // Remembered like any other answer, so the search does not look it up again for every object.
            knownGroups[id] = false;
            return false;
        }
        bool storage;
        if (Array.Exists(extraGroups, prefix => id.StartsWith(prefix, StringComparison.Ordinal)))
            storage = true;
        else
            // Machines that generate items into their own inventory, such as water collectors, extractors
            // and beehives. Machines whose inventory holds inputs (growers, recyclers, rockets) are left out.
            storage = includeMachines() && prefab.GetComponentInChildren<MachineGenerator>(true) != null;
        knownGroups[id] = storage;
        return storage;
    }
}
