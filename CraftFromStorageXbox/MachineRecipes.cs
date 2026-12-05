using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using BepInEx.Logging;
using HarmonyLib;
using SpaceCraft;
using Unity.Netcode;

namespace CraftFromStorageXbox;

// Some machines, the incubator for one, turn what is put into their own storage into something else.
// The player fills the storage, has the machine analyse it and starts it. Such a machine also shows the
// recipes it knows in a list: the game's crafting window, opened with crafting off, so a click in it
// does nothing.
//
// This part makes that click do what the player would do by hand: the recipe's ingredients go from the
// backpack and nearby storage into the machine, and the machine is started. Which result the machine
// works on is decided the way the game decides it when it analyses what is inside: among the unlocked
// recipes of the machine that these ingredients make, by the game's own chances. For ingredients that
// make only one thing, that is the recipe clicked.
internal static class MachineRecipes
{
    private static Func<bool> enabled, solo, host, guest;
    private static Func<float> range;
    private static Func<bool> preferBackpack;
    private static ManualLogSource log;
    private static readonly HashSet<IntPtr> described = new();
    private static readonly Random random = new();
    private static bool lookupFailed;

    internal static void Install(Harmony harmony, Func<bool> enabledSetting, Func<bool> soloSetting, Func<bool> hostSetting,
        Func<bool> guestSetting, Func<float> rangeSetting, Func<bool> preference, ManualLogSource logger)
    {
        enabled = enabledSetting;
        solo = soloSetting;
        host = hostSetting;
        guest = guestSetting;
        range = rangeSetting;
        preferBackpack = preference;
        log = logger;
        var craft = AccessTools.DeclaredMethod(typeof(UiWindowCraft), nameof(UiWindowCraft.Craft), new[] { typeof(GroupItem) });
        if (craft?.ReturnType != typeof(void))
            throw new MissingMethodException(nameof(UiWindowCraft), nameof(UiWindowCraft.Craft));
        // Read once here, so that a game without these fails now and not at the first click.
        _ = typeof(LinkedGroupsProxy);
        _ = typeof(GrowthProxy);
        harmony.Patch(craft, prefix: new HarmonyMethod(AccessTools.DeclaredMethod(typeof(MachineRecipes), nameof(Clicked))));
        // The genetic extractor lists the items it can work on in its own window. A click on one does
        // nothing in the ordinary game.
        var listed = AccessTools.DeclaredMethod(typeof(UiWindowDNAExtractor), nameof(UiWindowDNAExtractor.OnGroupClicked),
            new[] { typeof(EventTriggerCallbackData) });
        if (listed?.ReturnType != typeof(void))
            throw new MissingMethodException(nameof(UiWindowDNAExtractor), nameof(UiWindowDNAExtractor.OnGroupClicked));
        harmony.Patch(listed, prefix: new HarmonyMethod(AccessTools.DeclaredMethod(typeof(MachineRecipes), nameof(ListClicked))));
    }

    // True for a placed machine whose window is the genetic extractor's.
    internal static bool IsExtractor(WorldObject machine)
    {
        var root = machine?.GetGameObject();
        if (root == null)
            return false;
        foreach (var opener in root.GetComponentsInChildren<ActionOpenable>(true))
            if (opener != null && opener.uiType == DataConfig.UiType.DNAExtractor)
                return true;
        return false;
    }

    // A click on an item in the genetic extractor's list: one such item goes into the extractor, from
    // the backpack or from nearby storage. The extracting is left to the window's own button. The game's
    // handling runs after this; it acts only in free-craft mode, which this leaves alone.
    private static void ListClicked(UiWindowDNAExtractor __instance, EventTriggerCallbackData __0)
    {
        try
        {
            if (!enabled() || !Features.On(Feature.MachineRecipes) || __instance == null || !Plugin.RequiresIngredients())
                return;
            var wanted = __0?.group;
            var storage = __instance._inventoryRight;
            var player = Managers.GetManager<PlayersManager>()?.GetActivePlayerController();
            if (wanted == null || storage == null || player == null)
                return;
            HostCraft.LoadOutcome outcome;
            if (solo() && DirectCraft.IsSolo())
                outcome = HostCraft.PutInMachine(player, wanted, storage, 0, range(), preferBackpack(), null);
            else if (host() && HostCraft.AppliesToSession())
                outcome = HostCraft.PutInMachine(player, wanted, storage, NetworkManager.Singleton.LocalClientId, range(),
                    preferBackpack(), HostCraft.IsPlainStorage);
            else
            {
                if (guest() && Features.On(Feature.GuestRequests))
                    GuestChannel.RequestPut(wanted, storage);
                return;
            }
            if (outcome == HostCraft.LoadOutcome.Occupied)
                Plugin.ShowInventoryFull();
        }
        catch (Exception error) { Features.Failed(Feature.MachineRecipes, "A click in a machine's list could not be handled", error); }
    }

    // True for the recipe list of a machine this part can fill. Used by the icons as well, so it never
    // throws: a game in which the lookup no longer works simply has no such lists.
    internal static bool IsBoard(UiWindowCraft window)
    {
        try { return window != null && !window.canCraft && Find(window.sourceCrafter, out _, out _); }
        catch (Exception error)
        {
            if (!lookupFailed)
            {
                lookupFailed = true;
                log?.LogWarning($"A machine's recipe list could not be recognised (logged once): {error.GetType().Name}: {error.Message}");
            }
            return false;
        }
    }

    // The machine a recipe list belongs to: the placed object the list is part of, when that object
    // carries what the game's own machine window works with, a growth value and a result being worked on.
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static bool Find(ActionCrafter station, out WorldObject machine, out LinkedGroupsProxy linked)
    {
        machine = null;
        linked = null;
        if (station == null)
            return false;
        var associated = station.GetComponentInParent<WorldObjectAssociated>();
        var root = associated == null ? null : associated.gameObject;
        if (root == null)
            return false;
        // Where the game's machine window looks first, then anywhere on the same placed object.
        linked = station.GetComponentInParent<LinkedGroupsProxy>() ?? root.GetComponentInChildren<LinkedGroupsProxy>(true);
        var growth = station.GetComponentInParent<GrowthProxy>() ?? root.GetComponentInChildren<GrowthProxy>(true);
        if (linked == null || growth == null)
            return false;
        machine = associated._worldObjectAssociated;
        if (Plugin.Verbose && described.Add(station.Pointer))
            log?.LogInfo($"Machine recipe list: station={station.GetCrafterIdentifier()} cantCraft={station.cantCraft} " +
                $"machine={machine?.GetGroup()?.GetId() ?? "unknown here"} inventory={machine?.GetLinkedInventoryId() ?? 0} " +
                $"converter={root.GetComponentInChildren<MachineConvertRecipe>(true) != null}.");
        return true;
    }

    internal static bool Makes(ActionCrafter station, GroupItem recipe) =>
        station != null && recipe != null && recipe.CanBeCraftedIn(station.GetCrafterIdentifier());

    // What the game's analysis would settle on for what is inside the machine: an unlocked recipe of the
    // machine with as many ingredients as there are items inside and none that is not inside. One match
    // is the result. Among several, one is drawn at random and kept when it has no chance value or its
    // chance value beats a draw from 0 to 99; otherwise it is set aside and another is drawn.
    internal static GroupItem Choose(DataConfig.CraftableIn where, Inventory content, GroupItem clicked)
    {
        var inside = content.GetInsideWorldObjects();
        var present = new HashSet<int>();
        for (int index = 0; inside != null && index < inside.Count; index++)
        {
            var group = inside[index]?.GetGroup();
            if (group != null)
                present.Add(group.stableHashCode);
        }
        int count = inside?.Count ?? 0;
        var candidates = new List<GroupItem>();
        var all = GroupsHandler.GetAllGroups();
        for (int index = 0; all != null && index < all.Count; index++)
        {
            var item = all[index]?.TryCast<GroupItem>();
            if (item == null || !item.CanBeCraftedIn(where) || item.GetUnlockingInfos()?.GetIsUnlocked(false) != true)
                continue;
            var ingredients = item.GetRecipe()?.GetIngredientsGroupInRecipe();
            if (ingredients == null || ingredients.Count != count)
                continue;
            bool every = true;
            for (int ingredient = 0; every && ingredient < ingredients.Count; ingredient++)
                every = ingredients[ingredient] != null && present.Contains(ingredients[ingredient].stableHashCode);
            if (every)
                candidates.Add(item);
        }
        if (candidates.Count == 1)
            return candidates[0];
        if (candidates.Count == 0)
            return clicked;
        var pool = new List<GroupItem>(candidates);
        for (int round = 0; round < 200; round++)
        {
            if (pool.Count == 0)
                pool.AddRange(candidates);
            var pick = pool[random.Next(pool.Count)];
            float chance = pick.chanceToSpawn;
            if (chance == 0f || chance >= random.Next(100))
                return pick;
            pool.Remove(pick);
        }
        // The game gives up here and reports no match. The ingredients are already inside, so the recipe
        // that was clicked, which they do make, is started instead.
        return clicked;
    }

    // Runs before the game's own handling of a click on a recipe, which does nothing in a list that
    // cannot craft. Nothing here may throw into the game, and the game's handling always runs after it.
    private static void Clicked(UiWindowCraft __instance, GroupItem __0)
    {
        try
        {
            if (!enabled() || !Features.On(Feature.MachineRecipes) || __instance == null || __0 == null || __instance.canCraft ||
                !Plugin.RequiresIngredients())
                return;
            var station = __instance.sourceCrafter;
            if (!IsBoard(__instance) || !Makes(station, __0))
                return;
            var player = Managers.GetManager<PlayersManager>()?.GetActivePlayerController();
            if (player == null)
                return;
            HostCraft.LoadOutcome outcome;
            if (solo() && DirectCraft.IsSolo())
                outcome = HostCraft.LoadMachine(station, player, __0, 0, range(), preferBackpack(), null);
            else if (host() && HostCraft.AppliesToSession())
                outcome = HostCraft.LoadMachine(station, player, __0, NetworkManager.Singleton.LocalClientId, range(),
                    preferBackpack(), HostCraft.IsPlainStorage);
            else
            {
                // A guest cannot move items itself. The host does it and answers.
                if (guest() && Features.On(Feature.GuestRequests))
                    GuestChannel.RequestLoad(station, __0);
                return;
            }
            if (outcome == HostCraft.LoadOutcome.Occupied)
                Plugin.ShowInventoryFull();
            else if (outcome == HostCraft.LoadOutcome.Loaded)
                __instance.CloseAll();
        }
        catch (Exception error) { Features.Failed(Feature.MachineRecipes, "A click in a machine's recipe list could not be handled", error); }
    }
}
