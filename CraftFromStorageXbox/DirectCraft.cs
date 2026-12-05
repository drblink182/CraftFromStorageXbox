using System;
using System.Collections.Generic;
using BepInEx.Logging;
using SpaceCraft;
using Unity.Netcode;

namespace CraftFromStorageXbox;

internal static class DirectCraft
{
    internal static bool Active { get; private set; }

    internal static bool IsSolo()
    {
        var network = NetworkManager.Singleton;
        if (network == null || !network.IsListening || !network.IsHost || network.ShutdownInProgress)
            return false;

        var clients = network.ConnectedClientsIds;
        return clients != null && clients.Cast<Il2CppSystem.Collections.Generic.IReadOnlyCollection<ulong>>().Count == 1 &&
            clients[0] == network.LocalClientId;
    }

    internal static bool UsesLocker(Inventory backpack, List<NearbyIngredients.Selection> selections) =>
        backpack != null && selections.Exists(selection => selection.Inventory.GetId() != backpack.GetId());

    // <checked: solo> Offline checks, kept outside this repository, compile everything from here to the closing marker.

    internal static bool HasOutputSpace(Inventory backpack, List<NearbyIngredients.Selection> selections)
    {
        var contents = backpack.GetInsideWorldObjects();
        if (contents == null)
            return false;

        int backpackId = backpack.GetId();
        int consumedFromBackpack = 0;
        foreach (var selection in selections)
        {
            if (selection.Inventory.GetId() == backpackId)
                consumedFromBackpack++;
        }

        return contents.Count - consumedFromBackpack < backpack.GetSize();
    }

    internal static bool TryCraft(ActionCrafter crafter, GroupItem recipe, Inventory backpack,
        List<NearbyIngredients.Selection> selections, ManualLogSource log, bool debug)
    {
        var world = Managers.GetManager<WorldObjectsHandler>();
        if (Active || !IsSolo() || CraftManager._crafting || world == null || !HasOutputSpace(backpack, selections))
            return false;

        foreach (var selection in selections)
        {
            if (!selection.Inventory.ContainWorldObject(selection.Item) || selection.Item.GetIsLockedInInventory())
                return false;
        }

        var touched = new Dictionary<int, Inventory> { [backpack.GetId()] = backpack };
        var detached = new List<NearbyIngredients.Selection>(selections.Count);
        // The slot each detached item came from, in the same order, for putting it back.
        var slots = new List<int>(selections.Count);
        WorldObject output = null;
        bool committed = false;
        Active = true;
        try
        {
            output = world.CreateNewWorldObject(recipe, 0, null, true);
            if (output == null || !backpack.GetIsAuthorized(output))
                return false;

            foreach (var selection in selections)
            {
                touched[selection.Inventory.GetId()] = selection.Inventory;
                detached.Add(selection);
                slots.Add(SlotOf(selection.Inventory, selection.Item));
                if (!selection.Inventory.RemoveItem(selection.Item) || selection.Inventory.ContainWorldObject(selection.Item))
                    return false;
            }

            if (!backpack.AddItem(output, false) || !backpack.ContainWorldObject(output))
                return false;

            committed = true;
            foreach (var selection in detached)
            {
                int itemId = selection.Item.GetId();
                DestroyDetached(world, selection.Item, log);
                if (debug)
                    log.LogInfo($"Direct craft consumed item {itemId} from inventory {selection.Inventory.GetId()}.");
            }
        }
        catch (Exception error)
        {
            log.LogError($"Direct craft failed: {error}");
        }
        finally
        {
            try
            {
                if (!committed)
                {
                    RollBack(world, backpack, output, detached, slots, log);
                    // It started and did not finish, by an early return above or by an exception: everything
                    // was put back, and it is not tried again in this launch. This is inside the finally so
                    // that the early returns reach it too.
                    Features.SwitchOff(Feature.SoloCrafting, "a craft from storage could not be completed and was undone");
                }
                foreach (var inventory in touched.Values)
                {
                    try { inventory.RefreshDisplayerContent(); }
                    catch (Exception error) { log.LogWarning($"Could not refresh inventory display: {error.Message}"); }
                }
            }
            finally
            {
                Active = false;
            }
        }

        if (committed)
        {
            // The game tells whatever follows an inventory (pinned recipes, machines that show or react to
            // their contents) after every change. Inventory.AddItem and RemoveItem do not do it themselves.
            foreach (var selection in detached)
                Notify(selection.Inventory, selection.Item, false, log);
            Notify(backpack, output, true, log);
            try
            {
                world.AddOneToTotalCraftServerRpc();
                crafter.CraftAnimation(recipe, false);
            }
            catch (Exception error)
            {
                log.LogWarning($"Craft completed, but its animation or statistics update failed: {error.Message}");
            }
        }
        return committed;
    }

    private static void Notify(Inventory inventory, WorldObject item, bool added, ManualLogSource log)
    {
        try { inventory.PropagateModification(item, added); }
        catch (Exception error) { log.LogWarning($"Could not tell the game that inventory {inventory.GetId()} changed: {error.Message}"); }
    }

    private static int SlotOf(Inventory inventory, WorldObject item)
    {
        var items = inventory.GetInsideWorldObjects();
        for (int index = 0; items != null && index < items.Count; index++)
            if (items[index]?.Pointer == item.Pointer)
                return index;
        return -1;
    }

    private static void RollBack(WorldObjectsHandler world, Inventory backpack, WorldObject output,
        List<NearbyIngredients.Selection> detached, List<int> slots, ManualLogSource log)
    {
        if (output != null)
        {
            // Destroy the uncommitted output before restoring a slot freed by a backpack ingredient.
            try
            {
                if (backpack.ContainWorldObject(output))
                    backpack.RemoveItem(output);
            }
            catch (Exception error)
            {
                log.LogError($"Could not remove the uncommitted output: {error}");
            }
            DestroyDetached(world, output, log);
        }
        // Last taken, first returned, each into the slot it came from. The list is written directly: the
        // game's own add appends, and refuses an inventory that is already at its size.
        for (int index = detached.Count - 1; index >= 0; index--)
        {
            var selection = detached[index];
            try
            {
                if (selection.Inventory.ContainWorldObject(selection.Item))
                    continue;
                var list = selection.Inventory._worldObjectsInInventory;
                int slot = index < slots.Count ? slots[index] : -1;
                list.Insert(slot < 0 ? list.Count : Math.Min(slot, list.Count), selection.Item);
                if (!selection.Inventory.ContainWorldObject(selection.Item))
                    log.LogError($"Could not restore ingredient {selection.Item.GetId()} to inventory {selection.Inventory.GetId()}.");
            }
            catch (Exception error)
            {
                log.LogError($"Could not restore a detached ingredient: {error}");
            }
        }
    }

    private static void DestroyDetached(WorldObjectsHandler world, WorldObject item, ManualLogSource log)
    {
        try { world.DestroyWorldObject(item, false); }
        catch (Exception error) { log.LogError($"Could not clean up detached world object: {error}"); }
    }

    // </checked: solo>
}
