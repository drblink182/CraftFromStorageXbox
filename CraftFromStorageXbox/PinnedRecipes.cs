using System;
using System.Collections.Generic;
using BepInEx.Logging;
using HarmonyLib;
using SpaceCraft;
using UnityEngine;
using Groups = Il2CppSystem.Collections.Generic.List<SpaceCraft.Group>;

namespace CraftFromStorageXbox;

// The recipes a player has pinned to the HUD. The game lights each ingredient the backpack holds and
// greys the rest. This also lights the ones nearby storage would supply, as the crafting and
// construction panels do. Display only: nothing here moves an item.
//
// The game redraws the rows from the backpack when a recipe is pinned and when the backpack changes.
// Storage and the player's position change without either, so the rows are also gone over on a timer.
//
// The game's redraw runs inside its inventory callback, which this mod's own crafts and builds also
// set off. Nothing is worked out in there: the icons lit before are lit again as they were, and the
// storage search follows at the next frame.
internal static class PinnedRecipes
{
    private const float RefreshSeconds = 2f;

    private static Func<bool> enabled;
    private static Func<bool> soloCraft;
    private static Func<bool> hostCraft;
    private static Func<bool> guestCraft;
    private static Func<float> range;
    private static Func<bool> preferBackpack;
    private static ManualLogSource log;
    private static float refreshed;
    // Which ingredients this class last lit for each pinned recipe, by recipe hash, so that an icon lit
    // earlier is greyed again when storage no longer has the item.
    private static readonly Dictionary<int, int> lit = new();
    private static readonly HashSet<string> logged = new(StringComparer.Ordinal);

    internal static void Install(Harmony harmony, Func<bool> enabledSetting, Func<bool> soloSetting, Func<bool> hostSetting,
        Func<bool> guestSetting, Func<float> rangeSetting, Func<bool> preference, ManualLogSource logger)
    {
        enabled = enabledSetting;
        soloCraft = soloSetting;
        hostCraft = hostSetting;
        guestCraft = guestSetting;
        range = rangeSetting;
        preferBackpack = preference;
        log = logger;
        var canvas = typeof(CanvasPinedRecipes);
        harmony.Patch(Target(canvas, nameof(CanvasPinedRecipes.AddPinedRecipe), typeof(Group)), postfix: Hook(nameof(Redrawn)));
        harmony.Patch(Target(canvas, nameof(CanvasPinedRecipes.OnInventoryModified), typeof(WorldObject), typeof(bool)),
            postfix: Hook(nameof(Redrawn)));
        harmony.Patch(Target(canvas, nameof(CanvasPinedRecipes.Update)), postfix: Hook(nameof(Tick)));
    }

    private static System.Reflection.MethodInfo Target(Type type, string name, params Type[] parameters) =>
        AccessTools.DeclaredMethod(type, name, parameters) ?? throw new MissingMethodException(type.FullName, name);

    private static HarmonyMethod Hook(string name) => new(AccessTools.DeclaredMethod(typeof(PinnedRecipes), name));

    // The game has just redrawn the rows from the backpack alone. Called from inside the game's inventory
    // callback, so nothing may escape from here and nothing is searched.
    private static void Redrawn(CanvasPinedRecipes __instance)
    {
        try
        {
            if (Features.On(Feature.PinnedIcons))
                Light(__instance, false);
            // The next frame works out what storage holds now.
            refreshed = -RefreshSeconds;
        }
        catch (Exception error) { Features.Failed(Feature.PinnedIcons, "Pinned recipes could not be lit again", error); }
    }

    // Every frame the HUD is up. Everything past the time check runs once in RefreshSeconds.
    private static void Tick(CanvasPinedRecipes __instance)
    {
        try
        {
            float now = Time.unscaledTime;
            if (now - refreshed < RefreshSeconds)
                return;
            refreshed = now;
            if (Features.On(Feature.PinnedIcons))
                Light(__instance, true);
        }
        catch (Exception error) { Features.Failed(Feature.PinnedIcons, "Pinned recipes could not be lit", error); }
    }

    // search: work out what storage would supply now. Without it the icons lit last time are lit again.
    private static void Light(CanvasPinedRecipes canvas, bool search)
    {
        var groups = canvas?._groupsAdded;
        var rows = canvas?._informationDisplayers;
        if (groups == null || rows == null || groups.Count == 0)
            return;
        var player = Managers.GetManager<PlayersManager>()?.GetActivePlayerController();
        var pack = player?.GetPlayerBackpack()?.GetInventory();
        if (pack == null)
            return;
        // With the mod switched off or free crafting on, nothing comes from storage: what was lit goes grey.
        bool active = enabled();
        for (int row = 0; row < groups.Count && row < rows.Count; row++)
        {
            var group = groups[row];
            var ingredients = group?.GetRecipe()?.GetIngredientsGroupInRecipe();
            var icons = rows[row]?.groupList?.groupsDisplayer;
            if (ingredients == null || ingredients.Count == 0 || icons == null)
                continue;
            int hash = group.stableHashCode;
            lit.TryGetValue(hash, out int before);
            var carried = pack.ItemsContainsStatus(ingredients);
            int stored = search ? 0 : before;
            // False while a guest is waiting for the host's answer: the row is left as it is.
            if (search && active && !Covers(carried, ingredients.Count) && !FromStorage(player, group, ingredients, out stored))
                continue;
            if (stored == 0 && before == 0)
                continue;

            int count = 0, now = 0;
            for (int slot = 0; slot < ingredients.Count && slot < icons.Count && slot < 31; slot++)
            {
                // An ingredient the player carries is the game's to show.
                if ((carried != null && slot < carried.Count && carried[slot]) || icons[slot] == null)
                    continue;
                int bit = 1 << slot;
                bool on = (stored & bit) != 0;
                // An icon this class never lit is grey already.
                if (!on && (before & bit) == 0)
                    continue;
                icons[slot].SetGreyedStatus(!on);
                if (on)
                {
                    now |= bit;
                    count++;
                }
            }
            lit[hash] = now;
            if (search && Plugin.Verbose && count > 0 && logged.Add($"{group.GetId()}:{count}/{ingredients.Count}"))
                log.LogInfo($"Lit {count} of {ingredients.Count} ingredient icons for {group.GetId()} from nearby storage (pinned).");
        }
    }

    private static bool Covers(Il2CppSystem.Collections.Generic.List<bool> carried, int count)
    {
        if (carried == null || carried.Count < count)
            return false;
        for (int slot = 0; slot < count; slot++)
            if (!carried[slot])
                return false;
        return true;
    }

    // Which ingredients, by position, storage near the player would supply. False when that is not known
    // yet. The same rules as the panels: only where this mod would use that storage, nothing when the
    // backpack covers the recipe.
    private static bool FromStorage(PlayerMainController player, Group group, Groups ingredients, out int mask)
    {
        mask = 0;
        bool blueprint = group.TryCast<GroupConstructible>() != null;
        Func<WorldObject, Inventory, bool> eligible = null;
        if (DirectCraft.IsSolo())
        {
            if (blueprint ? !ConstructionFromLockers.SupportsBlueprint(group) : !soloCraft())
                return true;
        }
        else if (hostCraft() && HostCraft.InSession())
        {
            if (blueprint && !ConstructionFromLockers.HostSupportsBlueprint(group))
                return true;
            eligible = HostCraft.IsPlainStorage;
        }
        else
        {
            // A guest cannot see storage contents itself. The host answers.
            if (!guestCraft() || !Features.On(Feature.GuestRequests) ||
                (blueprint && !ConstructionFromLockers.GuestSupportsBlueprint(group)))
                return true;
            return GuestChannel.PinnedAnswer(group, out mask);
        }

        // The rows are gone over together, so the search of the storage in range is shared between them.
        NearbyIngredients.InspectRegistry(player, group, range(), preferBackpack(), true,
            out var backpack, out var selected, out _, out bool covered, eligible, true);
        if (backpack != null && !covered && DirectCraft.UsesLocker(backpack, selected))
            mask = HostCraft.StorageMask(backpack, selected, ingredients);
        return true;
    }
}
