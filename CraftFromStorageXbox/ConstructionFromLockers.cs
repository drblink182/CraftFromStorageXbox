using System;
using System.Collections.Generic;
using BepInEx.Logging;
using HarmonyLib;
using SpaceCraft;
using UnityEngine;
using Unity.Netcode;
using Groups = Il2CppSystem.Collections.Generic.List<SpaceCraft.Group>;
using PlacementCallback = Il2CppSystem.Action<UnityEngine.GameObject>;

namespace CraftFromStorageXbox;

internal static class ConstructionFromLockers
{
    private static Func<bool> enabled;
    private static Func<bool> coop;
    private static Func<bool> guestCoop;
    private static Func<float> range;
    private static Func<bool> preferBackpack;
    private static ManualLogSource log;
    private static (Inventory Backpack, Groups Recipe) ghostCheck;
    private static Placement consuming;
    private static Placement pending;
    private static Placement dispatch;
    private static Placement aborted;
    // Co-op, host only. The placement the host is making that storage will pay for once the game reports
    // it built, and the one whose payment just ran inside OnConstructed.
    private static Placement hostBuild;
    private static Placement hostPaid;
    // Co-op, guest only. The placement the guest has sent to the host that storage is to pay for, and when.
    private static Placement guestBuild;
    private static float guestBuildTime;
    private const float GuestBuildTimeout = 10f;

    internal static void Install(Harmony harmony, Func<bool> enabledSetting, Func<bool> coopSetting,
        Func<bool> guestSetting, Func<float> rangeSetting, Func<bool> preference, ManualLogSource logger,
        bool guestHooks = false)
    {
        if (guestHooks)
        {
            // Guest only: while a ghost is up, keep the host's answer for its blueprint current.
            try
            {
                harmony.Patch(Target(typeof(ConstructibleGhost), nameof(ConstructibleGhost.Update), Type.EmptyTypes),
                    postfix: Hook(nameof(RefreshGuestGhost)));
            }
            catch (Exception error) { logger.LogWarning($"Guest ghost refresh unavailable: {error.Message}"); }
        }
        enabled = enabledSetting;
        coop = coopSetting;
        guestCoop = guestSetting;
        range = rangeSetting;
        preferBackpack = preference;
        log = logger;
        harmony.Patch(Target(typeof(PlayerBuilder), nameof(PlayerBuilder.SetNewGhost),
                new[] { typeof(Group), typeof(WorldObject) }),
            prefix: Hook(nameof(BeginGhostCheck)), finalizer: Hook(nameof(EndGhostCheck)));
        harmony.Patch(Target(typeof(Inventory), nameof(Inventory.ContainsItems), new[] { typeof(Groups) }),
            postfix: Hook(nameof(AllowGhost)));
        harmony.Patch(Target(typeof(ConstructibleGhost), nameof(ConstructibleGhost.Place),
                new[] { typeof(PlacementCallback) }),
            prefix: Hook(nameof(PreparePlacement)), finalizer: Hook(nameof(FinishPlacement)));
        harmony.Patch(Target(typeof(PlayerBuilder), nameof(PlayerBuilder.OnConstructed),
                new[] { typeof(GameObject) }),
            prefix: Hook(nameof(CompletePlacement)), finalizer: Hook(nameof(EndCompletion)));
        harmony.Patch(Target(typeof(WorldObjectsHandler),
                nameof(WorldObjectsHandler.CreateAndInstantiateWorldObject),
                new[] { typeof(Group), typeof(Vector3), typeof(Quaternion), typeof(bool), typeof(bool),
                    typeof(bool), typeof(bool), typeof(PlacementCallback) }),
            prefix: Hook(nameof(ReserveBeforeSpawn)), finalizer: Hook(nameof(FinishSpawn)));
        harmony.Patch(Target(typeof(WorldObjectsHandler),
                nameof(WorldObjectsHandler.CreateAndInstantiateWorldObjectClientRpc),
                new[] { typeof(ulong), typeof(ClientRpcParams) }),
            postfix: Hook(nameof(RestoreRejectedReceipt)));
        harmony.Patch(Target(typeof(Panel), nameof(Panel.ChangePanel),
                new[] { typeof(DataConfig.BuildPanelSubType), typeof(bool), typeof(bool) }),
            prefix: Hook(nameof(ReservePanelChange)));
        harmony.Patch(Target(typeof(InventoriesHandler), nameof(InventoriesHandler.RemoveItemsFromInventory),
                new[] { typeof(Groups), typeof(Inventory), typeof(bool), typeof(bool), typeof(Il2CppSystem.Action<bool>) }),
            prefix: Hook(nameof(SkipAlreadyPaidRecipe)));
    }

    private static System.Reflection.MethodInfo Target(Type type, string name, Type[] parameters) =>
        AccessTools.DeclaredMethod(type, name, parameters) ?? throw new MissingMethodException(type.FullName, name);

    private static HarmonyMethod Hook(string name) =>
        new(AccessTools.DeclaredMethod(typeof(ConstructionFromLockers), name));

    private static PlayerMainController LocalPlayer() => Managers.GetManager<PlayersManager>()?.GetActivePlayerController();

    // display: the question comes from the ingredient icons, which go on showing what storage holds
    // after building from storage has stopped working.
    private static bool Supported(Group group, WorldObject source, bool display = false)
    {
        if (source != null || group == null || !enabled() || !DirectCraft.IsSolo() ||
            (!display && !Features.On(Feature.Construction)))
            return false;

        // Every blueprint in the construction menu qualifies, including the Biomass category and wall
        // panels. A placement that starts from a carried item (source != null) consumes that item, not a recipe.
        var blueprint = group.TryCast<GroupConstructible>();
        return blueprint != null && blueprint.GetAssociatedGameObject() != null;
    }

    // Read-only. True when a new placement of this blueprint could be paid from nearby storage.
    // False when locker construction was not installed.
    internal static bool SupportsBlueprint(Group group) => enabled != null && Supported(group, null, true);

    // Co-op: the local player hosts a session with at least one guest and builds a blueprint from the menu. The game
    // places first and takes the recipe afterwards, so nothing is reserved; the host pays from storage at
    // the moment vanilla would have taken the recipe from the backpack.
    private static bool HostSupported(Group group, WorldObject source, bool display = false)
    {
        if (source != null || group == null || coop == null || !coop())
            return false;
        if (display ? !HostCraft.InSession()
            : !Features.On(Feature.Construction) || !Features.On(Feature.CoOpCrafting) || !HostCraft.AppliesToSession())
            return false;
        var blueprint = group.TryCast<GroupConstructible>();
        return blueprint != null && blueprint.GetAssociatedGameObject() != null;
    }

    internal static bool HostSupportsBlueprint(Group group) => HostSupported(group, null, true);

    // Co-op: the local player is a guest. It cannot see storage contents, so the host answers and pays.
    private static bool GuestSupported(Group group, WorldObject source, bool display = false)
    {
        if (source != null || group == null || guestCoop == null || !guestCoop() ||
            (!display && (!Features.On(Feature.Construction) || !Features.On(Feature.GuestRequests))))
            return false;
        var network = NetworkManager.Singleton;
        if (network == null || !network.IsListening || !network.IsClient || network.IsServer)
            return false;
        var blueprint = group.TryCast<GroupConstructible>();
        return blueprint != null && blueprint.GetAssociatedGameObject() != null;
    }

    internal static bool GuestSupportsBlueprint(Group group) => GuestSupported(group, null, true);

    private static float ghostChecked;

    // Runs every frame a ghost exists, so everything past the time check happens at most twice a second.
    // Nothing re-asks the host while the guest stands with a ghost and the menu closed; without this a
    // yes from before the ghost would still allow a placement after the materials had gone.
    private static void RefreshGuestGhost(ConstructibleGhost __instance)
    {
        float now = Time.unscaledTime;
        if (now - ghostChecked < 0.5f)
            return;
        ghostChecked = now;
        try
        {
            var group = __instance._groupConstructible;
            if (!GuestSupported(group, __instance._sourceWo))
                return;
            var player = LocalPlayer();
            var mine = player?.GetPlayerBackpack()?.GetInventory();
            var needed = group.GetRecipe()?.GetIngredientsGroupInRecipe();
            if (mine == null || needed == null || player.GetPlayerBuilder()?._ghost?.Pointer != __instance.Pointer ||
                mine.ContainsItems(needed))
                return;
            // Asks again once the last question is old enough.
            GuestChannel.BuildState(group);
        }
        catch (Exception error) { Features.Failed(Feature.Construction, "The host's answer for a ghost could not be refreshed", error); }
    }

    private static void BeginGhostCheck(PlayerBuilder __instance, Group __0, WorldObject __1,
        out (Inventory Backpack, Groups Recipe) __state)
    {
        __state = ghostCheck;
        ghostCheck = default;
        try
        {
            ExpirePending();
            var player = LocalPlayer();
            if (player == null || player.GetPlayerBuilder()?.Pointer != __instance.Pointer)
                return;
            if (HostSupported(__0, __1))
            {
                if (HostCraft.CanPayBuild(player, __0, range(), preferBackpack(), out var pack, out _))
                    ghostCheck = (pack, __0.GetRecipe().GetIngredientsGroupInRecipe());
                return;
            }
            if (GuestSupported(__0, __1))
            {
                // The ghost is only a preview, so it is also shown while the host's answer is outstanding.
                // Placing needs a yes.
                var mine = player.GetPlayerBackpack()?.GetInventory();
                var needed = __0.GetRecipe()?.GetIngredientsGroupInRecipe();
                if (mine == null || needed == null || mine.ContainsItems(needed))
                    return;
                var answer = GuestChannel.BuildState(__0);
                if (answer == GuestChannel.BuildAnswer.Yes || answer == GuestChannel.BuildAnswer.Unknown)
                    ghostCheck = (mine, needed);
                return;
            }
            if (!Supported(__0, __1))
                return;

            NearbyIngredients.Describe(player, __0, range(), preferBackpack(), true,
                out var backpack, out var selections, out bool complete, out bool backpackSufficient);
            if (complete && !backpackSufficient && DirectCraft.UsesLocker(backpack, selections))
                ghostCheck = (backpack, __0.GetRecipe().GetIngredientsGroupInRecipe());
        }
        catch (Exception error) { Features.Failed(Feature.Construction, "A build from storage could not be planned", error); }
    }

    // The ghost the player holds only because this mod answered for the materials, and whether the
    // answer was changed during the ghost check now running.
    private static IntPtr admittedGhost;
    private static bool allowedThisCheck;

    private static void EndGhostCheck(PlayerBuilder __instance, (Inventory Backpack, Groups Recipe) __state)
    {
        ghostCheck = __state;
        bool allowed = allowedThisCheck;
        allowedThisCheck = false;
        try { admittedGhost = allowed ? __instance._ghost?.Pointer ?? IntPtr.Zero : IntPtr.Zero; }
        catch (Exception) { admittedGhost = IntPtr.Zero; }
    }

    // On a game method that much else calls, so nothing may escape from here.
    private static void AllowGhost(Inventory __instance, Groups __0, ref bool __result)
    {
        try
        {
            if (ghostCheck.Backpack != null && ghostCheck.Backpack.Pointer == __instance.Pointer &&
                SameRecipe(ghostCheck.Recipe, __0))
            {
                __result = true;
                allowedThisCheck = true;
            }
        }
        catch (Exception error)
        {
            ghostCheck = default;
            Features.Failed(Feature.Construction, "A ghost check could not be answered", error);
        }
    }

    private const float PendingTimeout = 10f;

    // Playing alone the game reports a placement inside the placement call. A reservation still waiting
    // seconds later was never reported and never will be: its materials go back where they came from,
    // and building is possible again.
    private static void ExpirePending()
    {
        var stuck = pending;
        if (stuck == null || !stuck.Reserved || Time.unscaledTime - stuck.ReservedAt <= PendingTimeout)
            return;
        log.LogWarning($"A placement of {stuck.Group?.GetId()} was never reported by the game. Its materials are returned to storage.");
        Cancel(stuck);
    }

    // Set while the game is placing an item the player carries. Its report comes inside that call.
    private static bool placingCarried;

    private static bool PreparePlacement(ConstructibleGhost __instance, ref bool __result, out Placement __state)
    {
        __state = null;
        try
        {
            placingCarried = __instance._sourceWo != null;
            ExpirePending();
            var player = LocalPlayer();
            var builder = player?.GetPlayerBuilder();
            if (pending != null && (builder == null || pending.Builder.Pointer != builder.Pointer))
                Cancel(pending);

            var group = __instance._groupConstructible;
            if (builder != null && builder._ghost?.Pointer == __instance.Pointer)
            {
                hostBuild = null;
                if (HostSupported(group, __instance._sourceWo))
                {
                    bool payable = HostCraft.CanPayBuild(player, group, range(), preferBackpack(), out var pack, out bool covered);
                    if (covered)
                        return true;
                    if (!payable)
                    {
                        // Neither the backpack nor storage can pay any more: no placement.
                        __result = false;
                        return false;
                    }
                    hostBuild = new Placement(builder, pack, group, Managers.GetManager<WorldObjectsHandler>(),
                        new List<NearbyIngredients.Selection>(), __instance.GetComponent<ConstraintSamePanel>() != null);
                    return true;
                }
                if (GuestSupported(group, __instance._sourceWo))
                {
                    var mine = player.GetPlayerBackpack()?.GetInventory();
                    var needed = group.GetRecipe()?.GetIngredientsGroupInRecipe();
                    if (mine == null || needed == null)
                        return true;
                    // One storage-paid placement at a time: the host's reply for the last one has to arrive
                    // first, unless it is long overdue.
                    if (guestBuild != null && Time.unscaledTime - guestBuildTime <= GuestBuildTimeout)
                    {
                        __result = false;
                        return false;
                    }
                    guestBuild = null;
                    if (mine.ContainsItems(needed))
                        return true;
                    if (GuestChannel.BuildState(group) != GuestChannel.BuildAnswer.Yes)
                    {
                        // The host has not said storage can pay: no placement.
                        __result = false;
                        return false;
                    }
                    guestBuild = new Placement(builder, mine, group, Managers.GetManager<WorldObjectsHandler>(),
                        new List<NearbyIngredients.Selection>(), __instance.GetComponent<ConstraintSamePanel>() != null);
                    guestBuildTime = Time.unscaledTime;
                    return true;
                }
            }
            if (builder == null || builder._ghost?.Pointer != __instance.Pointer)
                return true;
            if (!Supported(group, __instance._sourceWo))
            {
                // Nobody pays for this ghost from storage any more: the part has switched itself off, or host
                // crafting has halted, since the player picked it up. The game does not check materials at
                // placement and would build it for whatever the backpack happens to hold. A ghost this mod
                // admitted is therefore only placed when the backpack covers it.
                if (admittedGhost == __instance.Pointer && __instance._sourceWo == null && Plugin.RequiresIngredients())
                {
                    var carried = player?.GetPlayerBackpack()?.GetInventory();
                    var recipe = group?.GetRecipe()?.GetIngredientsGroupInRecipe();
                    if (carried != null && recipe != null && !carried.ContainsItems(recipe))
                    {
                        log.LogWarning($"Placement of {group.GetId()} refused: building from storage is not available any more and the backpack does not hold the materials.");
                        __result = false;
                        return false;
                    }
                }
                return true;
            }

            if (pending != null)
            {
                __result = false;
                return false;
            }

            NearbyIngredients.Describe(player, group, range(), preferBackpack(), true,
                out var backpack, out var selections, out bool complete, out bool backpackSufficient);
            if (backpackSufficient)
                return true;

            __result = false;
            var world = Managers.GetManager<WorldObjectsHandler>();
            if (!complete || !DirectCraft.UsesLocker(backpack, selections) || world == null)
                return false;

            // A wall panel is changed in place and reports completion without a new object.
            bool panel = __instance.GetComponent<ConstraintSamePanel>() != null;
            dispatch = pending = __state = new Placement(builder, backpack, group, world, selections, panel);
            return true;
        }
        catch (Exception error)
        {
            log.LogError($"Could not prepare locker construction: {error}");
            Features.Failed(Feature.Construction, "A build from storage could not be prepared", error);
            __result = false;
            return false;
        }
    }

    private static void FinishPlacement(Placement __state, bool __result, Exception __exception)
    {
        placingCarried = false;
        // A host placement the game refused or that threw has nothing to pay for.
        if (hostBuild != null && (!__result || __exception != null))
            hostBuild = null;
        if (guestBuild != null && guestBuildTime == Time.unscaledTime && (!__result || __exception != null))
            guestBuild = null;
        if (__state == null)
            return;
        if (dispatch == __state)
            dispatch = null;
        // A panel change completes inside Place, so one still pending here did not happen.
        if (pending == __state && (!__state.Reserved || !__result || __exception != null || __state.IsPanel))
            Cancel(__state);
        if (aborted == __state)
            aborted = null;
    }

    private static bool ReserveBeforeSpawn(WorldObjectsHandler __instance, Group __0, ref bool __result, out Placement __state)
    {
        __state = dispatch;
        if (__state == null || pending != __state || __state.World.Pointer != __instance.Pointer ||
            __0?.Pointer != __state.Group.Pointer)
        {
            __state = null;
            return true;
        }

        if (__state.Reserve())
            return true;

        __result = false;
        Cancel(__state);
        return false;
    }

    private static void FinishSpawn(Group __0, Placement __state, bool __result, Exception __exception)
    {
        // The game has one slot for the "created" callback and drops a create call while it is taken, yet
        // the placement call still reports success. A guest's storage-paid placement dropped this way will
        // never be reported, so it is forgotten now and does not block placements until its timeout.
        try
        {
            if (guestBuild != null && guestBuildTime == Time.unscaledTime && (!__result || __exception != null) &&
                __0?.Pointer == guestBuild.Group.Pointer)
                guestBuild = null;
        }
        catch (Exception) { }
        if (__state != null && pending == __state && (!__result || __exception != null))
            Cancel(__state);
    }

    private static void RestoreRejectedReceipt(WorldObjectsHandler __instance, ulong __0)
    {
        if (__0 == 0 && pending?.Reserved == true && pending.World.Pointer == __instance.Pointer)
            Cancel(pending);
    }

    // Wall panels do not go through object creation. Take the ingredients immediately before the
    // native panel change, which Place only reaches after its own validity checks.
    private static bool ReservePanelChange()
    {
        var placement = dispatch;
        if (placement == null || pending != placement || !placement.IsPanel)
            return true;
        if (placement.Reserve())
            return true;

        Cancel(placement);
        aborted = placement;
        return false;
    }

    private static bool HoldsBlueprint(PlayerBuilder builder, Group group)
    {
        try
        {
            var current = builder._ghostGroupConstructible;
            return current == null || group == null || current.Pointer == group.Pointer;
        }
        catch (Exception) { return true; }
    }

    private static void Cancel(Placement placement)
    {
        pending = null;
        placement.Restore();
    }

    private static bool CompletePlacement(PlayerBuilder __instance, GameObject __0, out Placement __state)
    {
        __state = consuming;
        var build = hostBuild;
        if (build != null && build.Builder.Pointer == __instance.Pointer)
        {
            // The game reports the placement here and then takes the recipe from the backpack. That removal
            // is skipped and storage pays instead. A null object means the placement was rejected, except
            // for a wall panel, which is changed in place and never reports an object.
            hostBuild = null;
            consuming = build;
            hostPaid = build;
            try
            {
                var player = LocalPlayer();
                var network = NetworkManager.Singleton;
                build.Paid = (__0 != null || build.IsPanel) && player != null && network != null &&
                    HostCraft.PayBuild(player, build.Group, network.LocalClientId, range(), preferBackpack());
            }
            catch (Exception error)
            {
                log.LogError($"Could not pay for host construction: {error}");
                Features.SwitchOff(Feature.Construction, "a build could not be paid for from storage");
            }
            return true;
        }
        var asked = guestBuild;
        // A report that comes while the game is placing a carried item is about that item, not about the
        // storage-paid placement still on its way to the host and back.
        if (asked != null && asked.Builder.Pointer == __instance.Pointer && !placingCarried)
        {
            // As for the host, but the payment is a request: the host takes the materials and its reply
            // runs the builder's follow-up. A rejected placement asks for nothing.
            guestBuild = null;
            consuming = asked;
            // The player may have picked another blueprint before this report arrived. The game would then
            // take that blueprint's recipe from the backpack for a building it does not belong to. The
            // host is asked to pay for what was placed, and the game's removal is skipped whatever it names.
            asked.AnyRecipe = !HoldsBlueprint(__instance, asked.Group);
            bool requested = false;
            try { requested = (__0 == null && !asked.IsPanel) || GuestChannel.RequestBuildPayment(asked.Group, __instance); }
            catch (Exception error)
            {
                log.LogError($"Could not request payment for guest construction: {error}");
                Features.SwitchOff(Feature.Construction, "the host could not be asked to pay for a build");
            }
            if (!requested)
            {
                // Nobody was asked to pay. The game takes what the backpack holds, as it would without the
                // mod, and runs its own follow-up.
                consuming = __state;
                log.LogWarning($"The host could not be asked to pay for {asked.Group?.GetId()}; the game takes what the backpack holds.");
            }
            return true;
        }
        if (aborted != null && aborted.Builder.Pointer == __instance.Pointer)
        {
            // The panel change was skipped, so the vanilla backpack deduction must be skipped too.
            consuming = aborted;
            aborted = null;
            return true;
        }
        var placement = pending;
        if (placement == null || !placement.Reserved || placement.Builder.Pointer != __instance.Pointer)
            return true;

        if (__0 == null && !placement.IsPanel)
        {
            Cancel(placement);
            return true;
        }

        pending = null;
        consuming = placement;
        placement.Commit();
        // The vanilla removal is skipped for this placement, and with it the callback that starts the next
        // ghost while the keep-building key is held. EndCompletion runs it once, as for a host payment.
        placement.Paid = true;
        hostPaid = placement;
        return true;
    }

    private static void EndCompletion(Placement __state)
    {
        consuming = __state;
        var paid = hostPaid;
        if (paid == null)
            return;
        hostPaid = null;
        // Vanilla runs this when its backpack removal reports back: with the keep-building key held it
        // starts the next ghost. The removal was skipped, so it is run here with the payment result.
        try { UpdateGuard.RestartGhost(paid.Builder, paid.Paid); }
        catch (Exception error) { log.LogWarning($"Could not finish host construction: {error.Message}"); }
    }
    // On a game method that much else calls, so nothing may escape from here.
    private static bool SkipAlreadyPaidRecipe(Groups __0, Inventory __1)
    {
        try
        {
            return consuming == null || __1 == null || __1.Pointer != consuming.Backpack.Pointer ||
                (!consuming.AnyRecipe && !SameRecipe(consuming.Recipe, __0));
        }
        catch (Exception error)
        {
            consuming = null;
            Features.Failed(Feature.Construction, "A recipe removal could not be compared", error);
            return true;
        }
    }

    private static bool SameRecipe(Groups expected, Groups actual)
    {
        if (expected == null || actual == null || expected.Count != actual.Count)
            return false;
        for (int index = 0; index < expected.Count; index++)
        {
            if (expected[index]?.GetId() != actual[index]?.GetId())
                return false;
        }
        return true;
    }

    private sealed class Placement
    {
        internal PlayerBuilder Builder { get; }
        internal Inventory Backpack { get; }
        internal Group Group { get; }
        internal Groups Recipe { get; }
        internal WorldObjectsHandler World { get; }
        private readonly List<NearbyIngredients.Selection> selections;
        private readonly List<NearbyIngredients.Selection> detached = new();
        internal bool Reserved { get; private set; }
        internal bool IsPanel { get; }
        // Whether storage paid for it. Set for co-op host placements and for completed solo ones.
        internal bool Paid { get; set; }
        // When the materials were detached, for returning them if the game never reports the placement.
        internal float ReservedAt { get; private set; }
        // Guest only: skip the game's own removal for this report whatever recipe it names.
        internal bool AnyRecipe { get; set; }

        internal Placement(PlayerBuilder builder, Inventory backpack, Group group, WorldObjectsHandler world,
            List<NearbyIngredients.Selection> selections, bool panel)
        {
            IsPanel = panel;
            Builder = builder;
            Backpack = backpack;
            Group = group;
            Recipe = group.GetRecipe().GetIngredientsGroupInRecipe();
            World = world;
            this.selections = selections;
        }

        internal bool Reserve()
        {
            if (!DirectCraft.IsSolo() || Reserved)
                return false;

            try
            {
                foreach (var selection in selections)
                {
                    if (!selection.Inventory.ContainWorldObject(selection.Item) || selection.Item.GetIsLockedInInventory())
                        return false;
                }
                foreach (var selection in selections)
                {
                    detached.Add(selection);
                    if (!selection.Inventory.RemoveItem(selection.Item) || selection.Inventory.ContainWorldObject(selection.Item))
                        return false;
                }
                Reserved = true;
                ReservedAt = Time.unscaledTime;
                return true;
            }
            catch (Exception error)
            {
                log.LogError($"Could not detach construction ingredients: {error}");
                Features.SwitchOff(Feature.Construction, "materials could not be taken from storage for a build");
                return false;
            }
        }

        internal void Restore()
        {
            for (int index = detached.Count - 1; index >= 0; index--)
            {
                var selection = detached[index];
                try
                {
                    if (!selection.Inventory.ContainWorldObject(selection.Item) &&
                        !selection.Inventory.AddItemInInventory(selection.Item, false))
                    {
                        // The source filled up while its item was reserved, which a producing machine can do.
                        // One item over capacity is better than a lost ingredient.
                        selection.Inventory._worldObjectsInInventory.Add(selection.Item);
                        log.LogWarning($"Returned construction ingredient {selection.Item.GetId()} to full inventory {selection.Inventory.GetId()}.");
                    }
                    selection.Inventory.RefreshDisplayerContent();
                }
                catch (Exception error) { log.LogError($"Could not restore a construction inventory: {error}"); }
            }
            detached.Clear();
            Reserved = false;
        }

        internal void Commit()
        {
            int cost = detached.Count;
            foreach (var selection in detached)
            {
                // As the game does after taking a recipe: tell whatever follows this inventory.
                try { selection.Inventory.PropagateModification(selection.Item, false); }
                catch (Exception error) { log.LogWarning($"Could not tell the game that inventory {selection.Inventory.GetId()} changed: {error.Message}"); }
                try
                {
                    World.DestroyWorldObject(selection.Item, false);
                    selection.Inventory.RefreshDisplayerContent();
                }
                catch (Exception error) { log.LogError($"Could not clean up a paid construction ingredient: {error}"); }
            }
            detached.Clear();
            Reserved = false;
            log.LogInfo($"Constructed {Group.GetId()} using {cost} ingredient(s).");
        }
    }
}
