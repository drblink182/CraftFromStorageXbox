using System;
using System.Collections.Generic;
using System.Linq;
using BepInEx.Logging;
using HarmonyLib;
using SpaceCraft;
using Unity.Netcode;
using UnityEngine;

namespace CraftFromStorageXbox;

// Lets the local host of a co-op session craft a station recipe from nearby storage. Written and
// tested with one guest; since December 4, 2026 any number of guests is allowed, untested beyond one.
// Entered synchronously by the local station click. Nothing here handles an RPC or a preview.
internal static class HostCraft
{
    // NotApplicable: nothing was changed and vanilla should handle the click.
    // Rejected: the click was handled and the craft failed. Committed: the click was handled and succeeded.
    // Available: a query found that a craft would go ahead; nothing was changed.
    // ToppedUp: the ingredients the player neither carries nor wears were fetched into the backpack, and
    // vanilla is to do the craft.
    internal enum Outcome { NotApplicable, Rejected, Committed, Available, ToppedUp }

    private static ManualLogSource log;
    private static bool failFirst;
    // Test only. This many watcher sends are made to fail, once per launch, for a storage inventory.
    private static int failSends;
    private static bool halted;
    // Set while a transaction is changing inventories. Transaction.Run clears it before it returns.
    private static bool changing;
    // Test only. While set, a committed craft is not sent to watchers until the next station click.
    private static bool holdPublish;
    private static List<int> heldPublish;
    private static long sequence;
    [ThreadStatic] private static IntPtr clickWindow;
    [ThreadStatic] private static IntPtr clickRecipe;
    internal static bool Active { get; private set; }
    // Item-by-item records of each inventory, and a line per send. With developer logging off a craft
    // writes one line.
    private static bool Detailed => Plugin.Verbose;

    internal static void Initialize(bool injectFailure, bool holdCommitPublish, int injectSendFailures, ManualLogSource logger)
    {
        log = logger;
        failFirst = injectFailure;
        holdPublish = holdCommitPublish;
        failSends = injectSendFailures;
    }

    // Transaction.Run handles its own failures and clears the flag before it returns. If an exception
    // still reaches a caller while the flag is set, inventories may have been changed and nothing has
    // reported it. That is a halt, not a refusal.
    // Checks that threw before anything was changed. One can come from a player leaving or an object
    // going away at the wrong moment, so a few are tolerated: failures in the same second count once (a
    // guest asks about a whole station in one frame), and a count below the limit is forgotten after
    // five minutes (see StrikeCount). At the limit host crafting halts and the ordinary game applies.
    private static readonly StrikeCount strikes = new();

    private static void Strike(string what, Exception error)
    {
        if (halted || !strikes.Add(out _))
            return;
        halted = true;
        log.LogError($"Host crafting halted until restart: {what} failed {StrikeCount.Limit} times within five minutes, last with " +
            $"{error.GetType().Name}: {error.Message}. The ordinary game applies.");
    }

    private static bool HaltIfChanging(long attempt, Exception error)
    {
        if (!changing)
            return false;
        changing = false;
        halted = true;
        log.LogError($"Host craft #{attempt} host crafting halted until restart: unexpected error after changes began. {error}");
        return true;
    }

    // Sends the current contents of inventories whose commit publish was held by the test switch.
    private static void ReleaseHeldPublish()
    {
        var held = heldPublish;
        if (held == null)
            return;
        heldPublish = null;
        foreach (int id in held)
        {
            try
            {
                InventoriesHandler.Instance.DirtyInventory(id, NetworkManager.Singleton.LocalClientId, false);
                log.LogWarning($"Host craft TEST: held watcher publish released inventory={id}");
            }
            catch (Exception error) { log.LogWarning($"Host craft TEST: held watcher publish inventory={id} failed: {error.Message}"); }
        }
    }

    internal static void InstallClickScope(Harmony harmony)
    {
        var target = AccessTools.DeclaredMethod(typeof(UiWindowCraft), nameof(UiWindowCraft.Craft), new[] { typeof(GroupItem) });
        if (target?.ReturnType != typeof(void))
            throw new MissingMethodException(nameof(UiWindowCraft), nameof(UiWindowCraft.Craft));
        harmony.Patch(target, prefix: new HarmonyMethod(typeof(HostCraft), nameof(BeginClick)),
            finalizer: new HarmonyMethod(typeof(HostCraft), nameof(EndClick)));
        log.LogInfo("Host craft station click hook installed.");
    }

    private static void BeginClick(UiWindowCraft __instance, GroupItem __0)
    {
        ReleaseHeldPublish();
        clickWindow = __instance.Pointer;
        clickRecipe = __0?.Pointer ?? IntPtr.Zero;
    }

    private static void EndClick()
    {
        clickWindow = clickRecipe = IntPtr.Zero;
    }

    // True when this click is the local host's own station click in a session with at least one guest,
    // for an inventory recipe the host's backpack cannot cover by itself.
    internal static bool IsLocalHostCraft(ActionCrafter station, PlayerMainController actor, GroupItem recipe,
        out ulong guest)
    {
        guest = 0;
        if (clickWindow == IntPtr.Zero || recipe?.Pointer != clickRecipe || !Plugin.StationMakes(station, recipe))
            return false;
        var network = NetworkManager.Singleton;
        if (network == null || !network.IsHost || !network.IsListening || network.ShutdownInProgress ||
            network.DistributedAuthorityMode || actor == null || !actor.IsSpawned || actor.OwnerClientId != network.LocalClientId)
            return false;
        var peers = network.ConnectedClientsIds;
        int connected = peers == null ? 0 : peers.Cast<Il2CppSystem.Collections.Generic.IReadOnlyCollection<ulong>>().Count;
        if (connected < 2)
            return false;
        // Named in the log line only: the first guest. Nothing below depends on which guests are connected;
        // the changed inventories are sent to whoever is watching them.
        for (int index = 0; index < connected; index++)
            if (peers[index] != network.LocalClientId)
            {
                guest = peers[index];
                break;
            }
        var players = Managers.GetManager<PlayersManager>();
        if (players == null || players.GetActivePlayerController()?.Pointer != actor.Pointer ||
            players.GetOwnedPlayerController(network.LocalClientId)?.Pointer != actor.Pointer)
            return false;

        var windows = Managers.GetManager<WindowsHandler>();
        if (windows?.GetOpenedUi() != DataConfig.UiType.Craft)
            return false;
        var window = windows.GetWindowViaUiId(DataConfig.UiType.Craft)?.TryCast<UiWindowCraft>();
        var bench = station.GetComponentInParent<WorldObjectAssociated>()?._worldObjectAssociated;
        var planet = Managers.GetManager<PlanetLoader>()?.GetCurrentPlanetData();
        var pack = actor.GetPlayerBackpack()?.GetInventory();
        return window?.Pointer == clickWindow && window.canCraft && window.sourceCrafter?.Pointer == station.Pointer &&
            station.isActiveAndEnabled && !station.cantCraft && bench != null && bench.GetIsPlaced() && planet != null &&
            bench.GetPlanetHash() == planet.GetPlanetHash() &&
            pack != null && Plugin.RequiresIngredients() && !pack.ContainsItems(recipe.GetRecipe().GetIngredientsGroupInRecipe());
    }

    // Read-only. True when the local process hosts a session with at least one guest and the host path
    // has not halted, which is when a station click can reach Attempt.
    internal static bool AppliesToSession() => !halted && InSession();

    // As AppliesToSession, but still true after host crafting has halted. For the ingredient icons, which
    // go on showing what storage holds when taking from it has stopped working.
    internal static bool InSession()
    {
        var network = NetworkManager.Singleton;
        if (network == null || !network.IsHost || !network.IsListening || network.ShutdownInProgress ||
            network.DistributedAuthorityMode)
            return false;
        var peers = network.ConnectedClientsIds;
        return peers != null && peers.Cast<Il2CppSystem.Collections.Generic.IReadOnlyCollection<ulong>>().Count >= 2;
    }

    internal static Outcome Execute(ActionCrafter station, PlayerMainController actor, GroupItem recipe, ulong guest,
        float range, bool preferBackpack)
    {
        EndClick();
        long attempt = ++sequence;
        try { return Attempt(attempt, station, actor, recipe, guest, range, preferBackpack); }
        catch (Exception error)
        {
            // Transaction.Run handles every failure once it starts, so an exception that reaches here
            // came from a precondition read. It is still reported as handled: vanilla is only allowed
            // to take over on the explicit not-applicable returns below.
            if (HaltIfChanging(attempt, error))
                return Outcome.Rejected;
            log.LogWarning($"Host craft #{attempt} rejected: precondition check threw: {error.Message}");
            Strike("the check before a host craft", error);
            return Outcome.Rejected;
        }
    }

    // Storage the host path may take from. Logistics settings are allowed, as in the solo path.
    internal static bool IsPlainStorage(WorldObject storage, Inventory inventory)
    {
        var root = storage?.GetGameObject();
        return root != null && inventory != null && storage.GetLinkedInventoryId() == inventory.GetId() &&
            root.GetComponent<OwnershipSwitcher>() == null;
    }

    // Serves a request from the guest's mod. The guest's controller is the actor, so its position sets the
    // range, its backpack is both an ingredient source and the destination, and its equipment is the one
    // protected. A query runs the same checks and stops before anything is changed.
    // Query refusals are logged once per recipe and station, not once per hover.
    private static readonly HashSet<string> refusedQueries = new(StringComparer.Ordinal);
    private static readonly HashSet<int> describedStations = new();

    // Read-only answers worked out this frame, one entry per guest and recipe or blueprint, so two guests
    // asking in the same frame do not push each other out. Any craft or payment forgets them all.
    private sealed class FrameAnswer
    {
        internal bool? Whole;
        internal int? Mask;
    }

    private static int answersFrame = -1;
    private static readonly Dictionary<string, FrameAnswer> frameAnswers = new(StringComparer.Ordinal);

    private static FrameAnswer AnswerFor(string key)
    {
        if (Time.frameCount != answersFrame)
        {
            answersFrame = Time.frameCount;
            frameAnswers.Clear();
        }
        if (!frameAnswers.TryGetValue(key, out var answer))
            frameAnswers[key] = answer = new FrameAnswer();
        return answer;
    }

    private static FrameAnswer KnownAnswer(string key) =>
        Time.frameCount == answersFrame && frameAnswers.TryGetValue(key, out var answer) ? answer : null;

    private static void ForgetFrameAnswers()
    {
        answersFrame = -1;
        frameAnswers.Clear();
    }

    // With slot >= 0 the question is narrower: would ingredient number slot come from storage near the guest.
    // A guest sends the questions about one recipe together, so read-only answers for the same guest,
    // recipe and station are worked out once per frame.
    // fetchOnly is the guest's request to have the ingredients it neither carries nor wears moved into its
    // backpack; true then means exactly that they were, and nothing was crafted.
    internal static bool ServeGuest(ulong sender, int recipeHash, int stationId, bool queryOnly, float range,
        bool preferBackpack, int slot = -1, bool fetchOnly = false)
    {
        if (!queryOnly)
        {
            ForgetFrameAnswers();
            return ServeGuestNow(sender, recipeHash, stationId, false, range, preferBackpack, false, fetchOnly) != 0;
        }
        var answer = AnswerFor($"c:{sender}:{recipeHash}:{stationId}");
        if (slot < 0)
            return answer.Whole ??= ServeGuestNow(sender, recipeHash, stationId, true, range, preferBackpack, false) != 0;
        answer.Mask ??= ServeGuestNow(sender, recipeHash, stationId, true, range, preferBackpack, true);
        return slot < 31 && (answer.Mask.Value & (1 << slot)) != 0;
    }

    // Returns the ingredient mask when wantMask is set, otherwise 1 for yes and 0 for no.
    private static int ServeGuestNow(ulong sender, int recipeHash, int stationId, bool queryOnly, float range,
        bool preferBackpack, bool wantMask, bool fetchOnly = false)
    {
        long attempt = queryOnly ? 0 : ++sequence;
        try
        {
            var network = NetworkManager.Singleton;
            var actor = Managers.GetManager<PlayersManager>()?.GetOwnedPlayerController(sender);
            var recipe = GroupsHandler.GetGroupFromHash(recipeHash)?.TryCast<GroupItem>();
            // The guest names the station by its network object ID: a guest does not know world object IDs
            // without asking for them. One network object can hold several crafters.
            NetworkObject root = null;
            if (stationId > 0)
                network?.SpawnManager?.SpawnedObjects?.TryGetValue((ulong)stationId, out root);
            // Of the crafters under that object that make the recipe, take the one nearest the guest. Whether
            // the crafter is active on the host is not required: in the first test the host's copy of a bench
            // the guest had open was not (isActiveAndEnabled false or cantCraft true), and the guest's own game
            // already decided the bench could be used, which is the level of trust vanilla gives a guest.
            ActionCrafter station = null;
            int supporting = 0;
            float nearest = float.MaxValue;
            if (root != null && recipe != null && actor != null)
                foreach (var candidate in root.GetComponentsInChildren<ActionCrafter>(true))
                {
                    if (candidate == null || !Plugin.StationMakes(candidate, recipe))
                        continue;
                    supporting++;
                    float distance = Vector3.Distance(actor.transform.position, candidate.transform.position);
                    if (distance < nearest)
                    {
                        nearest = distance;
                        station = candidate;
                    }
                }
            if (station != null && Plugin.Verbose && describedStations.Add(stationId))
                log.LogInfo($"Guest station network object {stationId}: crafter={station.GetCrafterIdentifier()} supporting={supporting} " +
                    $"objectActive={station.gameObject.activeInHierarchy} componentEnabled={station.enabled} cantCraft={station.cantCraft} " +
                    $"guestDistance={nearest:F1}m.");
            var bench = station == null ? null : station.GetComponentInParent<WorldObjectAssociated>()?._worldObjectAssociated;
            var planet = Managers.GetManager<PlanetLoader>()?.GetCurrentPlanetData();
            var pack = actor?.GetPlayerBackpack()?.GetInventory();
            // The first check that fails is named in the log.
            string refusal =
                network == null || !network.IsHost || !network.IsListening || network.ShutdownInProgress ? "host session not ready" :
                sender == network.LocalClientId || actor == null ? "no player controller for the sender" :
                !actor.IsSpawned || actor.OwnerClientId != sender ? $"controller spawned={actor.IsSpawned} owner={actor.OwnerClientId}" :
                recipe == null ? "unknown recipe" :
                root == null ? "no such network object" :
                station == null ? "no crafter for the recipe under that network object" :
                bench == null ? "station has no world object" :
                !bench.GetIsPlaced() ? "station is not placed" :
                planet == null || bench.GetPlanetHash() != planet.GetPlanetHash()
                    ? $"station planet {bench.GetPlanetHash()} is not the host planet {planet?.GetPlanetHash()}" :
                pack == null ? "guest has no backpack inventory" :
                !Plugin.RequiresIngredients() ? "free craft is on" :
                pack.ContainsItems(recipe.GetRecipe().GetIngredientsGroupInRecipe()) ? $"guest backpack {pack.GetId()} already covers the recipe" :
                null;
            if (refusal != null)
            {
                if (!queryOnly || (Plugin.Verbose && refusedQueries.Add($"{recipeHash}@{stationId}:{refusal}")))
                    log.LogInfo($"Host craft #{attempt} for guest {sender} refused: recipe {recipe?.GetId() ?? recipeHash.ToString()} " +
                        $"at station network object {stationId}: {refusal}.");
                return 0;
            }
            if (wantMask)
                // Answered also when host crafting has halted: the guest's icons then still show what storage holds.
                return GuestSlots(sender, stationId, actor, recipe, range, preferBackpack);
            var outcome = Attempt(attempt, station, actor, recipe, sender, range, preferBackpack, true, queryOnly, fetchOnly);
            // One meaning per request: a fetch succeeded only if it fetched, a craft only if it committed.
            return (fetchOnly ? outcome == Outcome.ToppedUp : outcome == Outcome.Committed || outcome == Outcome.Available) ? 1 : 0;
        }
        catch (Exception error)
        {
            // Attempt handles every failure once its transaction starts, so this came from a read.
            if (HaltIfChanging(attempt, error))
                return 0;
            log.LogWarning($"Host craft #{attempt} for guest {sender} refused: request check threw: {error.Message}");
            Strike("the check of a guest's request", error);
            return 0;
        }
    }

    private static readonly HashSet<string> loggedSlots = new(StringComparer.Ordinal);

    // Which ingredients of the recipe, by position, a craft for this guest would take from storage. Bit n is
    // ingredient n. Same rule as the host's own recipe panel (Plugin.LightNearbyIngredients): ingredients the
    // backpack holds are skipped, and nothing is reported when the backpack covers the recipe, no storage
    // would be used, or an equipped item could be an ingredient. The caller keeps the result for the frame
    // (FrameAnswer.Mask), and a craft in between forgets it.
    private static int GuestSlots(ulong sender, int stationId, PlayerMainController actor, GroupItem recipe,
        float range, bool preferBackpack)
    {
        string key = $"{sender}:{recipe.stableHashCode}:{stationId}";
        int mask = 0;
        NearbyIngredients.InspectRegistry(actor, recipe, range, preferBackpack, true,
            out var pack, out var selected, out _, out bool backpackSufficient, IsPlainStorage, true);
        var ingredients = recipe.GetRecipe()?.GetIngredientsGroupInRecipe();
        if (pack != null && ingredients != null && !backpackSufficient && DirectCraft.UsesLocker(pack, selected) &&
            Plugin.CanKeepEquipmentIntact(actor, recipe, pack, selected))
        {
            var fromStorage = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var selection in selected)
            {
                var id = selection.Item.GetGroup()?.GetId();
                if (id == null || selection.Inventory.GetId() == pack.GetId())
                    continue;
                fromStorage.TryGetValue(id, out int count);
                fromStorage[id] = count + 1;
            }
            var inBackpack = pack.ItemsContainsStatus(ingredients);
            for (int index = 0; index < ingredients.Count && index < 31; index++)
            {
                if (inBackpack != null && index < inBackpack.Count && inBackpack[index])
                    continue;
                var id = ingredients[index]?.GetId();
                if (id == null || !fromStorage.TryGetValue(id, out int left) || left == 0)
                    continue;
                fromStorage[id] = left - 1;
                mask |= 1 << index;
            }
        }
        if (Plugin.Verbose && loggedSlots.Add($"{key}:{mask}"))
            log.LogInfo($"Guest ingredient icons recipe={recipe.GetId()} guest={sender} station={stationId}: " +
                $"storage covers ingredients mask={Convert.ToString(mask, 2)} of {ingredients?.Count ?? 0}.");
        return mask;
    }

    private static Outcome Attempt(long attempt, ActionCrafter station, PlayerMainController actor, GroupItem recipe,
        ulong guest, float range, bool preferBackpack, bool forGuest = false, bool queryOnly = false, bool fetchOnly = false)
    {
        string recipeId = recipe.GetId();
        // Nothing has been changed on either return path. For the host's own click, Skip hands the click to
        // vanilla, which also covers recipes that vanilla can complete from equipped items. For a guest
        // request both mean "no". Queries are not logged: there is one per recipe hover.
        // key replaces the reason for deciding whether a query's refusal was already logged.
        // A question is logged once per recipe with developer logging on. A click the host leaves to the
        // game is logged with developer logging on. A guest's craft that is refused is always logged.
        Outcome Skip(string reason, string key = null)
        {
            if (queryOnly ? Plugin.Verbose && refusedQueries.Add($"{recipeId}:{key ?? reason}") : forGuest || Plugin.Verbose)
                log.LogInfo($"Host craft #{attempt} recipe={recipeId} {(forGuest ? "refused for guest" : "left to vanilla")}: {reason}.");
            return Outcome.NotApplicable;
        }
        Outcome Reject(string reason)
        {
            if (queryOnly ? Plugin.Verbose && refusedQueries.Add($"{recipeId}:{reason}") : forGuest || Plugin.Verbose)
                log.LogInfo($"Host craft #{attempt} recipe={recipeId} rejected: {reason}.");
            return Outcome.Rejected;
        }
        if (halted)
            return Skip("host crafting is halted until restart");
        if (Active || CraftManager._crafting)
            return Reject("a craft is already active");
        var handler = InventoriesHandler.Instance;
        var world = WorldObjectsHandler.Instance;
        var planet = Managers.GetManager<PlanetLoader>()?.GetCurrentPlanetData();
        if (handler == null || world == null || planet == null)
            return Skip("inventory, world or planet manager unavailable");
        // A recipe that takes something the player is wearing is not crafted here; see TopUp. A guest says
        // which of the two it wants, so its reply cannot be mistaken: a craft request is never answered
        // with a fetch and a fetch request never crafts. The host's own click and a query consider both.
        if (!forGuest || queryOnly || fetchOnly)
        {
            var topUp = TopUp(attempt, actor, recipe, guest, range, queryOnly, IsPlainStorage, !forGuest);
            if (fetchOnly)
                return topUp;
            if (topUp != Outcome.NotApplicable)
                return topUp;
        }
        // The game builds this one in the world itself. All this mod does for it is the fetch above.
        if (recipe.GetCraftedInWorld())
            return Skip("crafted into the world, and storage cannot supply what the backpack lacks", "world");
        // A query changes nothing, so it may share one storage scan with the other queries of its frame.
        var plan = NearbyIngredients.InspectRegistry(actor, recipe, range, preferBackpack, true,
            out var pack, out var inputs, out bool complete, out _, IsPlainStorage, queryOnly);
        if (!complete)
        {
            // The plan text carries distances, which change whenever the guest moves. For a query the
            // line is written once per set of missing ingredients.
            int missing = plan.IndexOf("remaining [", StringComparison.Ordinal);
            return Skip(plan, missing < 0 ? plan : plan.Substring(missing));
        }
        if (!DirectCraft.UsesLocker(pack, inputs))
            return Skip("no storage ingredient selected");
        if (!Plugin.CanKeepEquipmentIntact(actor, recipe, pack, inputs))
            return Skip("an equipped item could be an ingredient");
        if (!DirectCraft.HasOutputSpace(pack, inputs))
        {
            if (!forGuest)
                Plugin.ShowInventoryFull();
            return Reject("no room for the output after consuming backpack inputs");
        }

        var sources = new List<Inventory>();
        foreach (var s in inputs)
            if (s.Inventory.Pointer != pack.Pointer && !sources.Any(known => known.Pointer == s.Inventory.Pointer))
                sources.Add(s.Inventory);
        var watchers = handler._clientInventoryWatchers;
        var watches = new List<string>();
        foreach (var source in sources)
        {
            int id = source.GetId();
            var storage = world.GetWorldObjectForInventory(source);
            if (id <= 0 || handler.GetInventoryById(id)?.Pointer != source.Pointer || !IsPlainStorage(storage, source) ||
                !NearbyIngredients.IsStorageBlueprint(storage.GetGroup()) || !storage.GetIsPlaced() ||
                storage.GetPlanetHash() != planet.GetPlanetHash() ||
                !(Vector3.Distance(actor.transform.position, storage.GetPosition()) <= range))
                return Skip($"storage {id} is not a plain, placed, in-range, same-planet container");
            // Evidence only. A source nobody watches is allowed: the guest reads it fresh when it next opens it.
            // For a guest's request the count is that guest's; for the host's own craft it is every guest's.
            uint count = 0;
            if (watchers != null && watchers.TryGetValue(id, out var byPeer) && byPeer != null)
            {
                if (forGuest)
                    byPeer.TryGetValue(guest, out count);
                else
                {
                    ulong host = NetworkManager.Singleton.LocalClientId;
                    foreach (var watching in byPeer)
                        if (watching.Key != host)
                            count += watching.Value;
                }
            }
            watches.Add($"{id}:{count}");
        }
        if (pack.GetId() <= 0 || handler.GetInventoryById(pack.GetId())?.Pointer != pack.Pointer ||
            inputs.Any(s => world.GetWorldObjectViaId(s.Item.GetId())?.Pointer != s.Item.Pointer ||
                            s.Item.GetIsPlaced() || s.Item.GetIsLockedInInventory() || !s.Inventory.ContainWorldObject(s.Item)))
            return Skip("registry, membership or item lock changed");
        if (queryOnly)
            return Outcome.Available;

        Active = true;
        try
        {
            var craft = new Transaction(attempt, handler, world, pack, sources, inputs);
            log.LogInfo($"Host craft #{attempt} recipe={recipeId} {(forGuest ? "for guest" : "guest")}={guest} " +
                $"backpack={pack.GetId()} watches=[{string.Join(",", watches)}] " +
                $"selected=[{string.Join(", ", inputs.Select(s => $"{s.Inventory.GetId()}/{s.Item.GetId()}"))}]" +
                (Detailed ? " " + plan : ""));
            if (!craft.Run(recipe))
                return Outcome.Rejected;
            if (!Detailed)
                log.LogInfo($"Host craft #{attempt} recipe={recipeId} committed.");
            try
            {
                world.AddOneToTotalCraftServerRpc();
                if (Plugin.Verbose)
                    log.LogInfo($"Host craft #{attempt} counter call returned.");
            }
            catch (Exception error) { log.LogError($"Host craft #{attempt} counter failed: {error.Message}"); }
            // As in a vanilla craft, the crafting player's game plays the bench effects and sends them to
            // everyone else. For a guest's request that is the guest's game, so nothing is played here.
            try { if (!forGuest) station.CraftAnimation(recipe, true); }
            catch (Exception error) { log.LogError($"Host craft #{attempt} animation failed: {error.Message}"); }
            return Outcome.Committed;
        }
        finally { Active = false; }
    }

    // ---------------------------------------------------------------- recipes that take worn equipment

    // Some recipes take an item the player is wearing, such as the previous tier of a tool. Only the game
    // knows how to take an item out of the equipment (it resizes inventories around it), so for these the
    // mod does not craft. It moves the ingredients the player neither carries nor wears from storage into
    // the backpack, with the inventory calls the craft transaction uses, and vanilla then crafts as if the
    // player had fetched them by hand. If anything stops half way, the fetched items stay in the backpack.
    //
    // Which ingredients count as carried or worn follows vanilla: the backpack first, then the equipment.
    // A worn ingredient is therefore used even when storage holds a spare.
    //
    // NotApplicable: no ingredient is worn, nothing needs fetching, or storage cannot supply the rest;
    // nothing was changed. Rejected: handled and refused. Available: a query; it would work.
    // ToppedUp: fetched, vanilla should craft now.
    internal static Outcome TopUp(long attempt, PlayerMainController actor, GroupItem recipe, ulong requester, float range,
        bool queryOnly, Func<WorldObject, Inventory, bool> eligible, bool showFull)
    {
        if (halted || Active || CraftManager._crafting || actor == null || recipe == null)
            return Outcome.NotApplicable;
        var handler = InventoriesHandler.Instance;
        var world = WorldObjectsHandler.Instance;
        var planet = Managers.GetManager<PlanetLoader>()?.GetCurrentPlanetData();
        var pack = actor.GetPlayerBackpack()?.GetInventory();
        var worn = actor.GetPlayerEquipment()?.GetInventory();
        var ingredients = recipe.GetRecipe()?.GetIngredientsGroupInRecipe();
        if (handler == null || world == null || planet == null || pack == null || worn == null || ingredients == null)
            return Outcome.NotApplicable;

        var carried = pack.ItemsContainsStatus(ingredients);
        var rest = new Il2CppSystem.Collections.Generic.List<Group>();
        for (int index = 0; index < ingredients.Count; index++)
            if (carried == null || index >= carried.Count || !carried[index])
                rest.Add(ingredients[index]);
        if (rest.Count == 0)
            return Outcome.NotApplicable;
        // For a craft into the world the game looks in the backpack only, so nothing worn counts and
        // everything the backpack lacks is fetched.
        bool inWorld = recipe.GetCraftedInWorld();
        var wornStatus = inWorld ? null : worn.ItemsContainsStatus(rest);
        var needed = new Dictionary<string, int>(StringComparer.Ordinal);
        int fromWorn = 0, toFetch = 0;
        for (int index = 0; index < rest.Count; index++)
        {
            if (wornStatus != null && index < wornStatus.Count && wornStatus[index])
            {
                fromWorn++;
                continue;
            }
            var id = rest[index]?.GetId();
            if (string.IsNullOrEmpty(id))
                return Outcome.NotApplicable;
            needed.TryGetValue(id, out int count);
            needed[id] = count + 1;
            toFetch++;
        }
        // Nothing worn: an ordinary recipe. Nothing to fetch: vanilla can craft it as things stand.
        if ((fromWorn == 0 && !inWorld) || toFetch == 0)
            return Outcome.NotApplicable;

        string recipeId = recipe.GetId();
        string plan = NearbyIngredients.InspectRegistry(actor, recipe, range, false, true, out _, out var fetch,
            out bool complete, out _, eligible, queryOnly, needed);
        if (!complete)
        {
            int missing = plan.IndexOf("remaining [", StringComparison.Ordinal);
            if (!queryOnly || (Plugin.Verbose && refusedQueries.Add($"{recipeId}:fetch:{(missing < 0 ? plan : plan.Substring(missing))}")))
                log.LogInfo($"Host fetch #{attempt} recipe={recipeId} for={requester}: storage cannot supply what is neither carried nor worn: {plan}.");
            return Outcome.NotApplicable;
        }
        var held = pack.GetInsideWorldObjects();
        if (held == null || held.Count + toFetch > pack.GetSize())
        {
            if (!queryOnly || (Plugin.Verbose && refusedQueries.Add($"{recipeId}:fetch:no room")))
                log.LogInfo($"Host fetch #{attempt} recipe={recipeId} for={requester} rejected: the backpack has no room for {toFetch} fetched ingredient(s).");
            if (showFull && !queryOnly)
                Plugin.ShowInventoryFull();
            return Outcome.Rejected;
        }
        if (queryOnly)
            return Outcome.Available;

        foreach (var s in fetch)
        {
            int id = s.Inventory.GetId();
            var storage = world.GetWorldObjectForInventory(s.Inventory);
            if (id <= 0 || s.Inventory.Pointer == pack.Pointer || handler.GetInventoryById(id)?.Pointer != s.Inventory.Pointer ||
                storage == null || (eligible != null && !eligible(storage, s.Inventory)) ||
                !NearbyIngredients.IsStorageBlueprint(storage.GetGroup()) || !storage.GetIsPlaced() ||
                storage.GetPlanetHash() != planet.GetPlanetHash() ||
                !(Vector3.Distance(actor.transform.position, storage.GetPosition()) <= range) ||
                world.GetWorldObjectViaId(s.Item.GetId())?.Pointer != s.Item.Pointer || s.Item.GetIsPlaced() ||
                s.Item.GetIsLockedInInventory() || !s.Inventory.ContainWorldObject(s.Item) || pack.ContainWorldObject(s.Item))
            {
                log.LogInfo($"Host fetch #{attempt} recipe={recipeId} for={requester}: storage {id} or item {s.Item.GetId()} changed, nothing fetched.");
                return Outcome.NotApplicable;
            }
        }

        // Every inventory a move is attempted on is noted before the attempt, so it is redrawn and sent
        // whatever happens. A fetch either completes or is undone: when one item cannot be moved, the
        // items already moved go back to the slots they came from.
        var moved = new List<(NearbyIngredients.Selection Selection, int Slot)>();
        var touched = new List<Inventory>();
        void Touch(Inventory inventory)
        {
            if (!touched.Any(known => known.Pointer == inventory.Pointer))
                touched.Add(inventory);
        }
        bool failed = false;
        Active = true;
        try { failed = MoveAll(attempt, recipeId, pack, fetch, moved, Touch); }
        catch (Exception error)
        {
            failed = true;
            log.LogError($"Host fetch #{attempt} recipe={recipeId} stopped: {error}");
        }
        finally { Active = false; }

        // Content callbacks for what actually ended up in the backpack, then show and send every inventory
        // that was touched, each step on its own so one failure does not skip the next.
        foreach (var (s, _) in moved)
        {
            try { s.Inventory.PropagateModification(s.Item, false); }
            catch (Exception error) { log.LogWarning($"Host fetch #{attempt} content callback for {s.Inventory.GetId()} failed: {error.Message}"); }
            try { pack.PropagateModification(s.Item, true); }
            catch (Exception error) { log.LogWarning($"Host fetch #{attempt} content callback for the backpack failed: {error.Message}"); }
        }
        bool unsent = false;
        foreach (var inventory in touched)
        {
            int id = 0;
            try { id = inventory.GetId(); }
            catch (Exception error) { log.LogWarning($"Host fetch #{attempt} could not read an inventory ID: {error.Message}"); }
            try { inventory.RefreshDisplayerContent(); }
            catch (Exception error) { log.LogWarning($"Host fetch #{attempt} local redraw of inventory={id} failed: {error.Message}"); }
            if (!PublishTwice(attempt, handler, id))
                unsent = true;
        }
        bool all = !failed && moved.Count == fetch.Count;
        log.LogInfo($"Host fetch #{attempt} recipe={recipeId} for={requester} backpack={pack.GetId()} worn ingredients={fromWorn} " +
            $"fetched=[{string.Join(", ", moved.Select(m => $"{m.Selection.Inventory.GetId()}/{m.Selection.Item.GetId()}"))}] complete={all}" +
            $"{(failed && moved.Count > 0 ? " (could not all be returned; they stay in the backpack)" : "")}" +
            (Detailed ? " " + plan : ""));
        // As after a craft: other players would go on seeing the old contents. Playing alone there is nobody
        // to tell.
        if (unsent && eligible != null && !halted)
        {
            halted = true;
            log.LogError($"Host fetch #{attempt} host crafting halted until restart: a changed inventory could not be sent to the other players, twice. The ordinary game applies.");
        }
        if (failed)
        {
            // Moving items did not work as it should. It is not tried again in this launch.
            if (eligible == null)
                Features.SwitchOff(Feature.SoloCrafting, "ingredients could not be moved from storage into the backpack");
            else if (!halted)
            {
                halted = true;
                log.LogError($"Host fetch #{attempt} host crafting halted until restart: ingredients could not be moved from storage. The ordinary game applies.");
            }
        }
        return all ? Outcome.ToppedUp : Outcome.Rejected;
    }

    // <checked: fetch> Offline checks, kept outside this repository, compile everything from here to the closing marker.

    // Moves every item into the backpack. True when something failed. The items already moved have then
    // been put back in the slots they came from; any that could not be stay in the backpack and stay
    // listed in moved.
    private static bool MoveAll(long attempt, string recipeId, Inventory pack, List<NearbyIngredients.Selection> fetch,
        List<(NearbyIngredients.Selection Selection, int Slot)> moved, Action<Inventory> touch)
    {
        bool failed = false;
        foreach (var s in fetch)
        {
            touch(s.Inventory);
            touch(pack);
            int slot = SlotOf(s.Inventory, s.Item);
            bool ok = false;
            try
            {
                // The order vanilla's own transfer uses: into the destination first, then out of the source.
                ok = pack.AddItem(s.Item, false) && s.Inventory.RemoveItem(s.Item);
            }
            catch (Exception error) { log.LogError($"Host fetch #{attempt} recipe={recipeId} item {s.Item.GetId()} threw: {error}"); }
            int owner = Owner(s.Item, s.Inventory, pack);
            // In the backpack and nowhere else: the move happened, whatever the calls reported. It is
            // listed so that it is undone with the rest, or reported if it cannot be.
            if (owner == 1)
                moved.Add((s, slot));
            if (ok && owner == 1)
                continue;
            failed = true;
            if (owner != 1)
                SettleOwner(attempt, s.Item, s.Inventory, pack, slot);
            break;
        }
        if (failed)
            for (int index = moved.Count - 1; index >= 0; index--)
            {
                var (s, slot) = moved[index];
                if (ReturnToSource(attempt, s.Item, s.Inventory, pack, slot))
                    moved.RemoveAt(index);
            }
        return failed;
    }

    // One retry, as after a craft. False when both sends failed.
    private static bool PublishTwice(long attempt, InventoriesHandler handler, int id)
    {
        for (int send = 1; send <= 2; send++)
        {
            try
            {
                handler.DirtyInventory(id, NetworkManager.Singleton.LocalClientId, false);
                return true;
            }
            catch (Exception error) { log.LogWarning($"Host fetch #{attempt} publish inventory={id} send={send} failed: {error.Message}"); }
        }
        return false;
    }

    private static int SlotOf(Inventory inventory, WorldObject item)
    {
        var items = inventory.GetInsideWorldObjects();
        for (int index = 0; items != null && index < items.Count; index++)
            if (items[index]?.Pointer == item.Pointer)
                return index;
        return -1;
    }

    // 0: only the source lists the item. 1: only the backpack. 2: both. -1: neither.
    private static int Owner(WorldObject item, Inventory source, Inventory pack)
    {
        bool inSource = source.ContainWorldObject(item), inPack = pack.ContainWorldObject(item);
        return inSource && inPack ? 2 : inPack ? 1 : inSource ? 0 : -1;
    }

    // After a move that did not complete: leave the item with exactly one owner, the source if possible.
    private static void SettleOwner(long attempt, WorldObject item, Inventory source, Inventory pack, int slot)
    {
        try
        {
            int owner = Owner(item, source, pack);
            if (owner == 2 && (!pack.RemoveItem(item) || pack.ContainWorldObject(item)))
                log.LogError($"Host fetch #{attempt} item {item.GetId()} is still listed in the backpack and in inventory {source.GetId()}.");
            else if (owner == -1)
            {
                var slots = source._worldObjectsInInventory;
                slots.Insert(Math.Max(0, Math.Min(slot, slots.Count)), item);
                log.LogWarning($"Host fetch #{attempt} item {item.GetId()} was listed nowhere and was put back in inventory {source.GetId()}.");
            }
        }
        catch (Exception error) { log.LogError($"Host fetch #{attempt} could not settle item {item.GetId()}: {error}"); }
    }

    // Undo one completed move, into the slot the item came from. False leaves the item in the backpack,
    // where it is safe.
    private static bool ReturnToSource(long attempt, WorldObject item, Inventory source, Inventory pack, int slot)
    {
        try
        {
            if (Owner(item, source, pack) != 1 || !pack.RemoveItem(item) || pack.ContainWorldObject(item))
                return false;
            var slots = source._worldObjectsInInventory;
            slots.Insert(Math.Max(0, Math.Min(slot, slots.Count)), item);
            if (source.ContainWorldObject(item))
                return true;
            // Could not go back: keep it in the backpack rather than lose it.
            if (!pack.AddItem(item, false))
                log.LogError($"Host fetch #{attempt} item {item.GetId()} could not be returned to inventory {source.GetId()} or to the backpack.");
            return false;
        }
        catch (Exception error)
        {
            log.LogError($"Host fetch #{attempt} could not return item {item.GetId()}: {error}");
            return false;
        }
    }

    // </checked: fetch>

    // ---------------------------------------------------------------- machines

    // NotApplicable: nothing was changed and there is nothing to tell the player. Occupied: the machine's
    // storage is not empty. Missing: backpack and storage do not hold the ingredients. Loaded: the
    // ingredients are in the machine.
    internal enum LoadOutcome { NotApplicable, Occupied, Missing, Loaded }

    // Puts the ingredients of one recipe into a machine's own storage, from the actor's backpack and from
    // storage near the actor, and then starts the machine the way its own window does: the result to
    // work on is set and the storage is locked. eligible is null when playing alone.
    //
    // The moves either all happen or are undone, with the calls a fetch uses. If the machine cannot be
    // started after that, the ingredients stay in it, unlocked, and its own window starts it.
    // occupiedOnly asks the one question a guest needs after a refusal: is the storage occupied.
    internal static LoadOutcome LoadMachine(ActionCrafter station, PlayerMainController actor, GroupItem recipe,
        ulong requester, float range, bool preferBackpack, Func<WorldObject, Inventory, bool> eligible, bool occupiedOnly = false)
    {
        if ((eligible != null && halted) || Active || changing || CraftManager._crafting || station == null || actor == null ||
            recipe == null || !Features.On(Feature.MachineRecipes))
            return LoadOutcome.NotApplicable;
        long attempt = occupiedOnly ? 0 : ++sequence;
        var handler = InventoriesHandler.Instance;
        var world = WorldObjectsHandler.Instance;
        var planet = Managers.GetManager<PlanetLoader>()?.GetCurrentPlanetData();
        var pack = actor.GetPlayerBackpack()?.GetInventory();
        var ingredients = recipe.GetRecipe()?.GetIngredientsGroupInRecipe();
        string recipeId = recipe.GetId();
        if (handler == null || world == null || planet == null || pack == null || ingredients == null || ingredients.Count == 0 ||
            !MachineRecipes.Find(station, out var machine, out var linked) || machine == null)
            return LoadOutcome.NotApplicable;
        int machineId = machine.GetLinkedInventoryId();
        var storage = machineId > 0 ? handler.GetInventoryById(machineId) : null;
        // The first check that fails is named in the log.
        string refusal =
            storage == null || storage.GetId() != machineId ? "the machine has no storage" :
            !machine.GetIsPlaced() ? "the machine is not placed" :
            machine.GetPlanetHash() != planet.GetPlanetHash() ? $"the machine's planet {machine.GetPlanetHash()} is not this planet {planet.GetPlanetHash()}" :
            !MachineRecipes.Makes(station, recipe) ? "the machine does not make this" :
            recipe.GetUnlockingInfos()?.GetIsUnlocked(false) != true ? "the recipe is not unlocked" :
            !Plugin.RequiresIngredients() ? "free craft is on" :
            null;
        if (refusal != null)
        {
            if (!occupiedOnly)
                log.LogInfo($"Machine load #{attempt} recipe={recipeId} for={requester} refused: {refusal}.");
            return LoadOutcome.NotApplicable;
        }
        var inside = storage.GetInsideWorldObjects();
        if (inside == null || inside.Count > 0)
        {
            if (!occupiedOnly)
                log.LogInfo($"Machine load #{attempt} recipe={recipeId} for={requester} refused: machine storage {machineId} holds {inside?.Count ?? -1} item(s).");
            return LoadOutcome.Occupied;
        }
        if (occupiedOnly)
            return LoadOutcome.NotApplicable;
        if (storage.GetSize() < ingredients.Count)
        {
            log.LogInfo($"Machine load #{attempt} recipe={recipeId} for={requester} refused: machine storage {machineId} has {storage.GetSize()} slot(s) for {ingredients.Count} ingredient(s).");
            return LoadOutcome.NotApplicable;
        }

        string plan = NearbyIngredients.InspectRegistry(actor, recipe, range, preferBackpack, true, out _, out var take,
            out bool complete, out _, eligible);
        if (!complete)
        {
            log.LogInfo($"Machine load #{attempt} recipe={recipeId} for={requester}: backpack and storage do not hold the ingredients: {plan}.");
            return LoadOutcome.Missing;
        }
        var moved = MoveInto(attempt, $"recipe={recipeId}", requester, actor, pack, storage, machineId, take, range, eligible,
            out bool all, out bool failed);
        if (moved == null)
            return LoadOutcome.NotApplicable;
        GroupItem result = null;
        bool started = false;
        if (all)
        {
            try
            {
                result = MachineRecipes.Choose(station.GetCrafterIdentifier(), storage, recipe);
                var working = new Il2CppSystem.Collections.Generic.List<Group>();
                working.Add(result);
                // The two calls the machine's own window makes when its start button is pressed.
                linked.SetLinkedGroups(working);
                handler.LockInventoryContent(storage, true, 0f, null);
                started = true;
            }
            catch (Exception error)
            {
                Features.Failed(Feature.MachineRecipes, "A machine could not be started after its ingredients were put in", error);
            }
        }
        log.LogInfo($"Machine load #{attempt} recipe={recipeId} for={requester} machine={machine.GetGroup()?.GetId()} storage={machineId} " +
            $"moved=[{string.Join(", ", moved.Select(m => $"{m.Selection.Inventory.GetId()}/{m.Selection.Item.GetId()}"))}] complete={all}" +
            $"{(failed && moved.Count > 0 ? " (could not all be returned; they stay in the machine)" : "")}" +
            $"{(all ? $" started={started} working on={result?.GetId()}" : "")}" + (Detailed ? " " + plan : ""));
        return all ? LoadOutcome.Loaded : LoadOutcome.NotApplicable;
    }

    // Moves the selected items into a machine's storage. Each is checked first; then all are moved or
    // none, with the calls a fetch uses, and the game and the other players are told. Null when a check
    // failed, in which case nothing was touched. Otherwise the items now in the machine: all of them
    // when complete is set, and when it is not, only those that could not be put back.
    private static List<(NearbyIngredients.Selection Selection, int Slot)> MoveInto(long attempt, string what, ulong requester,
        PlayerMainController actor, Inventory pack, Inventory storage, int machineId, List<NearbyIngredients.Selection> take,
        float range, Func<WorldObject, Inventory, bool> eligible, out bool complete, out bool failed)
    {
        complete = failed = false;
        var handler = InventoriesHandler.Instance;
        var world = WorldObjectsHandler.Instance;
        var planet = Managers.GetManager<PlanetLoader>()?.GetCurrentPlanetData();
        if (handler == null || world == null || planet == null)
            return null;
        foreach (var s in take)
        {
            int id = s.Inventory.GetId();
            bool carried = s.Inventory.Pointer == pack.Pointer;
            var source = carried ? null : world.GetWorldObjectForInventory(s.Inventory);
            bool sound = id > 0 && s.Inventory.Pointer != storage.Pointer && !s.Item.GetIsPlaced() && !s.Item.GetIsLockedInInventory() &&
                s.Inventory.ContainWorldObject(s.Item) && !storage.ContainWorldObject(s.Item);
            // Storage is checked as for a fetch. What the actor carries is the actor's to use.
            if (sound && !carried)
                sound = handler.GetInventoryById(id)?.Pointer == s.Inventory.Pointer && source != null &&
                    (eligible == null || eligible(source, s.Inventory)) && NearbyIngredients.IsStorageBlueprint(source.GetGroup()) &&
                    source.GetIsPlaced() && source.GetPlanetHash() == planet.GetPlanetHash() &&
                    Vector3.Distance(actor.transform.position, source.GetPosition()) <= range &&
                    world.GetWorldObjectViaId(s.Item.GetId())?.Pointer == s.Item.Pointer;
            if (!sound)
            {
                log.LogInfo($"Machine load #{attempt} {what} for={requester}: inventory {id} or item {s.Item.GetId()} changed, nothing moved.");
                return null;
            }
            // What the game's own add would refuse. Asked first, so that a refusal is not taken for a fault.
            if (!storage.GetIsAuthorized(s.Item) || !storage.CanAddItInsideIfDnaInventory(s.Item))
            {
                log.LogInfo($"Machine load #{attempt} {what} for={requester} refused: machine storage {machineId} does not take {s.Item.GetGroup()?.GetId()}.");
                return null;
            }
        }

        var moved = new List<(NearbyIngredients.Selection Selection, int Slot)>();
        var touched = new List<Inventory>();
        void Touch(Inventory inventory)
        {
            if (!touched.Any(known => known.Pointer == inventory.Pointer))
                touched.Add(inventory);
        }
        Active = true;
        // The machine's storage stands where a fetch has the backpack: the destination of every move.
        try { failed = MoveAll(attempt, what, storage, take, moved, Touch); }
        catch (Exception error)
        {
            failed = true;
            log.LogError($"Machine load #{attempt} {what} stopped: {error}");
        }
        finally { Active = false; }

        foreach (var (s, _) in moved)
        {
            try { s.Inventory.PropagateModification(s.Item, false); }
            catch (Exception error) { log.LogWarning($"Machine load #{attempt} content callback for {s.Inventory.GetId()} failed: {error.Message}"); }
            try { storage.PropagateModification(s.Item, true); }
            catch (Exception error) { log.LogWarning($"Machine load #{attempt} content callback for the machine failed: {error.Message}"); }
        }
        bool unsent = false;
        foreach (var inventory in touched)
        {
            int id = 0;
            try { id = inventory.GetId(); }
            catch (Exception error) { log.LogWarning($"Machine load #{attempt} could not read an inventory ID: {error.Message}"); }
            try { inventory.RefreshDisplayerContent(); }
            catch (Exception error) { log.LogWarning($"Machine load #{attempt} local redraw of inventory={id} failed: {error.Message}"); }
            if (!PublishTwice(attempt, handler, id))
                unsent = true;
        }
        complete = !failed && moved.Count == take.Count;
        if (unsent && eligible != null && !halted)
        {
            halted = true;
            log.LogError($"Machine load #{attempt} host crafting halted until restart: a changed inventory could not be sent to the other players, twice. The ordinary game applies.");
        }
        if (failed)
            // Moving items did not work as it should. It is not tried again in this launch.
            Features.SwitchOff(Feature.MachineRecipes, "items could not be moved into a machine");
        return moved;
    }

    // Puts one item of the wanted kind into a machine's storage, from the actor's backpack or from
    // storage near the actor, and leaves the rest to the player: this is for a machine whose own window
    // is open and has its own button, such as the genetic extractor. Occupied here means full.
    internal static LoadOutcome PutInMachine(PlayerMainController actor, Group wanted, Inventory storage, ulong requester,
        float range, bool preferBackpack, Func<WorldObject, Inventory, bool> eligible)
    {
        if ((eligible != null && halted) || Active || changing || CraftManager._crafting || actor == null || wanted == null ||
            storage == null || !Features.On(Feature.MachineRecipes))
            return LoadOutcome.NotApplicable;
        long attempt = ++sequence;
        var handler = InventoriesHandler.Instance;
        var world = WorldObjectsHandler.Instance;
        var planet = Managers.GetManager<PlanetLoader>()?.GetCurrentPlanetData();
        var pack = actor.GetPlayerBackpack()?.GetInventory();
        string wantedId = wanted.GetId();
        int machineId = storage.GetId();
        var machine = world == null ? null : world.GetWorldObjectForInventory(storage);
        if (handler == null || world == null || planet == null || pack == null || string.IsNullOrEmpty(wantedId))
            return LoadOutcome.NotApplicable;
        // The first check that fails is named in the log.
        string refusal =
            machineId <= 0 || handler.GetInventoryById(machineId)?.Pointer != storage.Pointer || storage.Pointer == pack.Pointer
                ? "not a machine's storage" :
            machine == null || machine.GetLinkedInventoryId() != machineId ? "no machine for that storage" :
            !machine.GetIsPlaced() ? "the machine is not placed" :
            machine.GetPlanetHash() != planet.GetPlanetHash() ? $"the machine's planet {machine.GetPlanetHash()} is not this planet {planet.GetPlanetHash()}" :
            !MachineRecipes.IsExtractor(machine) ? "the machine is not one that items are put into from a list" :
            !Plugin.RequiresIngredients() ? "free craft is on" :
            null;
        if (refusal != null)
        {
            log.LogInfo($"Machine load #{attempt} item={wantedId} for={requester} refused: {refusal}.");
            return LoadOutcome.NotApplicable;
        }
        var inside = storage.GetInsideWorldObjects();
        if (inside == null || inside.Count >= storage.GetSize())
        {
            log.LogInfo($"Machine load #{attempt} item={wantedId} for={requester} refused: machine storage {machineId} is full.");
            return LoadOutcome.Occupied;
        }

        // One item: what the actor carries first, or last, as for everything else.
        NearbyIngredients.Selection? pick = preferBackpack ? Carried(pack, wantedId) : null;
        string plan = null;
        if (pick == null)
        {
            plan = NearbyIngredients.InspectRegistry(actor, wanted, range, false, true, out _, out var found,
                out bool complete, out _, eligible, false, new Dictionary<string, int>(StringComparer.Ordinal) { [wantedId] = 1 });
            if (complete && found.Count == 1)
                pick = found[0];
        }
        pick ??= preferBackpack ? null : Carried(pack, wantedId);
        if (pick == null)
        {
            log.LogInfo($"Machine load #{attempt} item={wantedId} for={requester}: neither the backpack nor storage holds one: {plan}.");
            return LoadOutcome.Missing;
        }
        var take = new List<NearbyIngredients.Selection> { pick.Value };
        var moved = MoveInto(attempt, $"item={wantedId}", requester, actor, pack, storage, machineId, take, range, eligible,
            out bool all, out bool failed);
        if (moved == null)
            return LoadOutcome.NotApplicable;
        log.LogInfo($"Machine load #{attempt} item={wantedId} for={requester} machine={machine.GetGroup()?.GetId()} storage={machineId} " +
            $"moved=[{string.Join(", ", moved.Select(m => $"{m.Selection.Inventory.GetId()}/{m.Selection.Item.GetId()}"))}] complete={all}" +
            $"{(failed && moved.Count > 0 ? " (could not be returned; it stays in the machine)" : "")}" + (Detailed && plan != null ? " " + plan : ""));
        return all ? LoadOutcome.Loaded : LoadOutcome.NotApplicable;
    }

    // The first item of that kind in the backpack that is free to move.
    private static NearbyIngredients.Selection? Carried(Inventory pack, string groupId)
    {
        var items = pack.GetInsideWorldObjects();
        for (int index = 0; items != null && index < items.Count; index++)
        {
            var item = items[index];
            if (item != null && !item.GetIsLockedInInventory() && item.GetGroup()?.GetId() == groupId)
                return new NearbyIngredients.Selection(pack, item);
        }
        return null;
    }

    // A guest clicked an item in the list of a machine whose window it has open. The machine is named by
    // its storage, which host and guest know by the same number.
    internal static bool ServeGuestPut(ulong sender, int groupHash, int storageId, float range, bool preferBackpack)
    {
        try
        {
            ForgetFrameAnswers();
            var network = NetworkManager.Singleton;
            var actor = Managers.GetManager<PlayersManager>()?.GetOwnedPlayerController(sender);
            var wanted = GroupsHandler.GetGroupFromHash(groupHash);
            var storage = storageId > 0 ? InventoriesHandler.Instance?.GetInventoryById(storageId) : null;
            string refusal =
                network == null || !network.IsHost || !network.IsListening || network.ShutdownInProgress ? "host session not ready" :
                sender == network.LocalClientId || actor == null ? "no player controller for the sender" :
                !actor.IsSpawned || actor.OwnerClientId != sender ? $"controller spawned={actor.IsSpawned} owner={actor.OwnerClientId}" :
                wanted == null ? "unknown item" :
                storage == null ? "no such storage" :
                null;
            if (refusal != null)
            {
                log.LogInfo($"Machine load for guest {sender} refused: item {wanted?.GetId() ?? groupHash.ToString()} into storage {storageId}: {refusal}.");
                return false;
            }
            return PutInMachine(actor, wanted, storage, sender, range, preferBackpack, IsPlainStorage) == LoadOutcome.Loaded;
        }
        catch (Exception error)
        {
            // PutInMachine handles every failure once an item is being moved, so this came from a read.
            Features.Failed(Feature.MachineRecipes, "A guest's click in a machine's list could not be served", error);
            return false;
        }
    }

    // A guest clicked a recipe in a machine's recipe list. The guest's controller is the actor: its
    // backpack and the storage near it supply the ingredients. occupiedOnly is the guest's follow-up
    // after a no: true when the machine's storage is occupied, so the guest can say so.
    internal static bool ServeGuestLoad(ulong sender, int recipeHash, int stationId, bool occupiedOnly, float range, bool preferBackpack)
    {
        try
        {
            if (!occupiedOnly)
                ForgetFrameAnswers();
            var network = NetworkManager.Singleton;
            var actor = Managers.GetManager<PlayersManager>()?.GetOwnedPlayerController(sender);
            var recipe = GroupsHandler.GetGroupFromHash(recipeHash)?.TryCast<GroupItem>();
            NetworkObject root = null;
            if (stationId > 0)
                network?.SpawnManager?.SpawnedObjects?.TryGetValue((ulong)stationId, out root);
            // Of the recipe lists under that object that show the recipe, the one nearest the guest.
            ActionCrafter station = null;
            float nearest = float.MaxValue;
            if (root != null && recipe != null && actor != null)
                foreach (var candidate in root.GetComponentsInChildren<ActionCrafter>(true))
                {
                    if (candidate == null || !MachineRecipes.Makes(candidate, recipe) || !MachineRecipes.Find(candidate, out _, out _))
                        continue;
                    float distance = Vector3.Distance(actor.transform.position, candidate.transform.position);
                    if (distance < nearest)
                    {
                        nearest = distance;
                        station = candidate;
                    }
                }
            string refusal =
                network == null || !network.IsHost || !network.IsListening || network.ShutdownInProgress ? "host session not ready" :
                sender == network.LocalClientId || actor == null ? "no player controller for the sender" :
                !actor.IsSpawned || actor.OwnerClientId != sender ? $"controller spawned={actor.IsSpawned} owner={actor.OwnerClientId}" :
                recipe == null ? "unknown recipe" :
                root == null ? "no such network object" :
                station == null ? "no machine recipe list for the recipe under that network object" :
                null;
            if (refusal != null)
            {
                if (!occupiedOnly)
                    log.LogInfo($"Machine load for guest {sender} refused: recipe {recipe?.GetId() ?? recipeHash.ToString()} " +
                        $"at network object {stationId}: {refusal}.");
                return false;
            }
            var outcome = LoadMachine(station, actor, recipe, sender, range, preferBackpack, IsPlainStorage, occupiedOnly);
            return occupiedOnly ? outcome == LoadOutcome.Occupied : outcome == LoadOutcome.Loaded;
        }
        catch (Exception error)
        {
            // LoadMachine handles every failure once items are being moved, so this came from a read.
            Features.Failed(Feature.MachineRecipes, "A guest's click in a machine's recipe list could not be served", error);
            return false;
        }
    }

    // ---------------------------------------------------------------- construction

    // Read-only. True when one placement of this blueprint by this player could be paid from its backpack
    // plus storage near it, and at least one ingredient would come from storage. backpackSufficient is
    // the vanilla case, which this path leaves alone.
    internal static bool CanPayBuild(PlayerMainController actor, Group blueprint, float range, bool preferBackpack,
        out Inventory pack, out bool backpackSufficient) =>
        CanPayBuild(actor, blueprint, range, preferBackpack, false, out pack, out backpackSufficient, out _, out _);

    private static bool CanPayBuild(PlayerMainController actor, Group blueprint, float range, bool preferBackpack,
        bool reuseThisFrame, out Inventory pack, out bool backpackSufficient, out List<NearbyIngredients.Selection> inputs,
        out string plan)
    {
        pack = null;
        backpackSufficient = false;
        inputs = null;
        plan = null;
        if (actor == null || blueprint == null)
            return false;
        // The plan is worked out also when host crafting has halted, for the icons. Nothing is payable then.
        plan = NearbyIngredients.InspectRegistry(actor, blueprint, range, preferBackpack, true,
            out pack, out inputs, out bool complete, out backpackSufficient, IsPlainStorage, reuseThisFrame);
        return !halted && complete && !backpackSufficient && pack != null && DirectCraft.UsesLocker(pack, inputs);
    }

    private static readonly HashSet<string> refusedBuilds = new(StringComparer.Ordinal);

    // Serves a guest's construction request. The guest's controller is the actor: its position sets the
    // range and its backpack is the first source. The guest names the planet it is on, which the host
    // takes on trust as vanilla does, and the host only answers for its own planet because the storage
    // it can see in range is the storage of the scene it has loaded.
    // slot >= 0 asks whether ingredient number slot would come from storage; pay consumes the materials
    // for a placement the game has already made. Read-only answers are worked out once per frame.
    internal static bool ServeGuestBuild(ulong sender, int blueprintHash, int guestPlanet, bool pay, int slot,
        float range, bool preferBackpack)
    {
        try
        {
            // A guest sends the questions about one blueprint together. Once the first has passed the
            // checks below, the rest of that frame are answered from what it worked out.
            string key = $"b:{sender}:{blueprintHash}:{guestPlanet}";
            var known = pay ? null : KnownAnswer(key);
            if (known?.Whole != null && known.Mask != null)
                return slot < 0 ? known.Whole.Value : slot < 31 && (known.Mask.Value & (1 << slot)) != 0;
            var network = NetworkManager.Singleton;
            var actor = Managers.GetManager<PlayersManager>()?.GetOwnedPlayerController(sender);
            var blueprint = GroupsHandler.GetGroupFromHash(blueprintHash)?.TryCast<GroupConstructible>();
            var planet = Managers.GetManager<PlanetLoader>()?.GetCurrentPlanetData();
            string refusal =
                network == null || !network.IsHost || !network.IsListening || network.ShutdownInProgress ? "host session not ready" :
                !InSession() ? "no guest is connected" :
                sender == network.LocalClientId || actor == null ? "no player controller for the sender" :
                !actor.IsSpawned || actor.OwnerClientId != sender ? $"controller spawned={actor.IsSpawned} owner={actor.OwnerClientId}" :
                blueprint == null || blueprint.GetAssociatedGameObject() == null ? "unknown blueprint" :
                planet == null || planet.GetPlanetHash() != guestPlanet
                    ? $"guest planet {guestPlanet} is not the host planet {planet?.GetPlanetHash()}" :
                !Plugin.RequiresIngredients() ? "free craft is on" :
                null;
            if (refusal != null)
            {
                if (pay || (Plugin.Verbose && refusedBuilds.Add($"{blueprintHash}:{refusal}")))
                    log.LogInfo($"Host build for guest {sender} refused: blueprint {blueprint?.GetId() ?? blueprintHash.ToString()}: {refusal}.");
                return false;
            }
            if (pay)
            {
                ForgetFrameAnswers();
                return PayBuild(actor, blueprint, sender, range, preferBackpack);
            }

            var answer = AnswerFor(key);
            if (answer.Whole == null || answer.Mask == null)
            {
                bool payable = CanPayBuild(actor, blueprint, range, preferBackpack, true, out var pack, out bool covered,
                    out var inputs, out var plan);
                answer.Whole = payable;
                // The same rule as the host's own panel: nothing is lit when the backpack covers the recipe
                // or no storage would be used.
                var ingredients = blueprint.GetRecipe()?.GetIngredientsGroupInRecipe();
                answer.Mask = pack == null || inputs == null || ingredients == null || covered || !DirectCraft.UsesLocker(pack, inputs)
                    ? 0 : StorageMask(pack, inputs, ingredients);
                if (Plugin.Verbose && loggedSlots.Add($"b:{key}:{payable}:{answer.Mask}"))
                    log.LogInfo($"Guest build query blueprint={blueprint.GetId()} guest={sender}: payable={payable} " +
                        $"storage covers ingredients mask={Convert.ToString(answer.Mask.Value, 2)} of {ingredients?.Count ?? 0}. {plan}");
            }
            return slot < 0 ? answer.Whole.Value : slot < 31 && (answer.Mask.Value & (1 << slot)) != 0;
        }
        catch (Exception error)
        {
            log.LogWarning($"Host build for guest {sender} refused: request check threw: {error.Message}");
            Strike("the check of a guest's build request", error);
            return false;
        }
    }

    private static bool pinnedFailureLogged;

    // Serves a guest's question about a recipe it has pinned to its HUD. Display only: any recipe or
    // blueprint, no station, and nothing is checked beyond what storage near the guest holds. Answered
    // also when host crafting has halted. slot < 0 asks whether every ingredient the guest does not carry
    // would come from storage; slot >= 0 asks about that one ingredient.
    internal static bool ServeGuestPinned(ulong sender, int groupHash, int guestPlanet, int slot, float range,
        bool preferBackpack)
    {
        try
        {
            var answer = AnswerFor($"p:{sender}:{groupHash}:{guestPlanet}");
            if (answer.Whole == null || answer.Mask == null)
            {
                answer.Whole = false;
                answer.Mask = 0;
                var network = NetworkManager.Singleton;
                var actor = Managers.GetManager<PlayersManager>()?.GetOwnedPlayerController(sender);
                var group = GroupsHandler.GetGroupFromHash(groupHash);
                var ingredients = group?.GetRecipe()?.GetIngredientsGroupInRecipe();
                var planet = Managers.GetManager<PlanetLoader>()?.GetCurrentPlanetData();
                if (network != null && network.IsHost && network.IsListening && !network.ShutdownInProgress && InSession() &&
                    sender != network.LocalClientId && actor != null && actor.IsSpawned && actor.OwnerClientId == sender &&
                    ingredients != null && ingredients.Count > 0 && planet != null && planet.GetPlanetHash() == guestPlanet &&
                    Plugin.RequiresIngredients())
                {
                    NearbyIngredients.InspectRegistry(actor, group, range, preferBackpack, true,
                        out var pack, out var inputs, out bool complete, out bool covered, IsPlainStorage, true);
                    if (pack != null && inputs != null && !covered && DirectCraft.UsesLocker(pack, inputs))
                    {
                        answer.Whole = complete;
                        answer.Mask = StorageMask(pack, inputs, ingredients);
                    }
                }
            }
            return slot < 0 ? answer.Whole.Value : slot < 31 && (answer.Mask.Value & (1 << slot)) != 0;
        }
        catch (Exception error)
        {
            // Display only, so this does not count against host crafting.
            if (!pinnedFailureLogged)
            {
                pinnedFailureLogged = true;
                log.LogWarning($"A guest's question about a pinned recipe could not be answered (logged once): {error.Message}");
            }
            return false;
        }
    }

    // Bit n is set when ingredient n, in recipe order, is one the backpack does not hold and the plan
    // takes from storage.
    internal static int StorageMask(Inventory pack, List<NearbyIngredients.Selection> selected,
        Il2CppSystem.Collections.Generic.List<Group> ingredients)
    {
        var fromStorage = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var selection in selected)
        {
            var id = selection.Item.GetGroup()?.GetId();
            if (id == null || selection.Inventory.GetId() == pack.GetId())
                continue;
            fromStorage.TryGetValue(id, out int count);
            fromStorage[id] = count + 1;
        }
        int mask = 0;
        var inBackpack = pack.ItemsContainsStatus(ingredients);
        for (int index = 0; index < ingredients.Count && index < 31; index++)
        {
            if (inBackpack != null && index < inBackpack.Count && inBackpack[index])
                continue;
            var id = ingredients[index]?.GetId();
            if (id == null || !fromStorage.TryGetValue(id, out int left) || left == 0)
                continue;
            fromStorage[id] = left - 1;
            mask |= 1 << index;
        }
        return mask;
    }

    // Pays for a placement the game has already carried out, the point at which vanilla takes the recipe
    // from the backpack. The ingredients are consumed through the craft transaction with no output, so a
    // failure before any ingredient is destroyed returns everything and the watchers are told either way.
    // True when the ingredients were consumed. False leaves the placement unpaid; it is never half paid
    // unless the transaction halts, which it reports.
    internal static bool PayBuild(PlayerMainController actor, Group blueprint, ulong payer, float range, bool preferBackpack)
    {
        long attempt = ++sequence;
        string id = blueprint?.GetId();
        try
        {
            string unpaid = null;
            var handler = InventoriesHandler.Instance;
            var world = WorldObjectsHandler.Instance;
            var planet = Managers.GetManager<PlanetLoader>()?.GetCurrentPlanetData();
            Inventory pack = null;
            List<NearbyIngredients.Selection> inputs = null;
            string plan = null;
            if (halted)
                unpaid = "host crafting is halted until restart";
            else if (Active || CraftManager._crafting)
                unpaid = "a craft is active";
            else if (handler == null || world == null || planet == null || actor == null || blueprint == null)
                unpaid = "inventory, world or planet manager unavailable";
            else
            {
                plan = NearbyIngredients.InspectRegistry(actor, blueprint, range, preferBackpack, true,
                    out pack, out inputs, out bool complete, out _, IsPlainStorage);
                if (!complete || pack == null)
                    unpaid = $"the materials are no longer all there: {plan}";
            }
            var sources = new List<Inventory>();
            if (unpaid == null)
            {
                foreach (var s in inputs)
                    if (s.Inventory.Pointer != pack.Pointer && !sources.Any(known => known.Pointer == s.Inventory.Pointer))
                        sources.Add(s.Inventory);
                foreach (var source in sources)
                {
                    int inventoryId = source.GetId();
                    var storage = world.GetWorldObjectForInventory(source);
                    if (inventoryId <= 0 || handler.GetInventoryById(inventoryId)?.Pointer != source.Pointer ||
                        !IsPlainStorage(storage, source) || !storage.GetIsPlaced() ||
                        storage.GetPlanetHash() != planet.GetPlanetHash())
                        unpaid ??= $"storage {inventoryId} is not a plain, placed, same-planet container";
                }
                if (pack.GetId() <= 0 || handler.GetInventoryById(pack.GetId())?.Pointer != pack.Pointer ||
                    inputs.Any(s => world.GetWorldObjectViaId(s.Item.GetId())?.Pointer != s.Item.Pointer ||
                                    s.Item.GetIsPlaced() || s.Item.GetIsLockedInInventory() || !s.Inventory.ContainWorldObject(s.Item)))
                    unpaid ??= "registry, membership or item lock changed";
            }
            if (unpaid != null)
            {
                log.LogWarning($"Host build #{attempt} blueprint={id} payer={payer} NOT PAID: {unpaid}.");
                return false;
            }

            Active = true;
            try
            {
                log.LogInfo($"Host build #{attempt} blueprint={id} payer={payer} backpack={pack.GetId()} " +
                    $"selected=[{string.Join(", ", inputs.Select(s => $"{s.Inventory.GetId()}/{s.Item.GetId()}"))}]" +
                    (Detailed ? " " + plan : ""));
                bool paid = new Transaction(attempt, handler, world, pack, sources, inputs).Run(null);
                log.LogInfo($"Host build #{attempt} blueprint={id} paid={paid}.");
                return paid;
            }
            finally { Active = false; }
        }
        catch (Exception error)
        {
            if (HaltIfChanging(attempt, error))
                return false;
            log.LogWarning($"Host build #{attempt} blueprint={id} NOT PAID: check threw: {error.Message}");
            Strike("the check before a build payment", error);
            return false;
        }
    }

    private sealed class Transaction
    {
        private readonly long attempt;
        private readonly InventoriesHandler handler;
        private readonly WorldObjectsHandler world;
        private readonly Inventory pack;
        private readonly Inventory[] inventories;
        private readonly List<NearbyIngredients.Selection> inputs;
        private readonly Dictionary<int, List<int>> before = new();
        private readonly HashSet<int> changed = new();
        private WorldObject output;

        internal Transaction(long attempt, InventoriesHandler handler, WorldObjectsHandler world, Inventory pack,
            IEnumerable<Inventory> sources, List<NearbyIngredients.Selection> inputs)
        {
            this.attempt = attempt;
            this.handler = handler;
            this.world = world;
            this.pack = pack;
            this.inputs = inputs;
            inventories = new[] { pack }.Concat(sources).ToArray();
        }

        private static List<int> Contents(Inventory inventory)
        {
            var items = inventory.GetInsideWorldObjects();
            var result = new List<int>(items.Count);
            for (int i = 0; i < items.Count; i++)
                result.Add(items[i].GetId());
            return result;
        }

        private void Check(bool condition, string message)
        {
            if (!condition)
                throw new InvalidOperationException(message);
        }

        // DestroyWorldObject searches all registered inventories. Verify exclusive ownership
        // before removal and zero owners before destruction, so it cannot dirty another inventory.
        private void CheckOwners(bool detached)
        {
            foreach (var inventory in handler.GetAllInventories().Values)
            {
                if (output != null && inventory.ContainWorldObject(output) != (detached && inventory.Pointer == pack.Pointer))
                    throw new InvalidOperationException($"unexpected output owner in {inventory.GetId()}");
                foreach (var s in inputs)
                    if (inventory.ContainWorldObject(s.Item) != (!detached && inventory.Pointer == s.Inventory.Pointer))
                        throw new InvalidOperationException($"unexpected owner for {s.Item.GetId()} in {inventory.GetId()}");
            }
        }

        private void VerifyContents(bool withOutput)
        {
            foreach (var inventory in inventories)
            {
                var expected = new List<int>(before[inventory.GetId()]);
                if (withOutput)
                {
                    foreach (var s in inputs.Where(s => s.Inventory.Pointer == inventory.Pointer))
                        Check(expected.Remove(s.Item.GetId()), "expected ingredient missing");
                    if (output != null && inventory.Pointer == pack.Pointer)
                        expected.Add(output.GetId());
                }
                Check(Contents(inventory).SequenceEqual(expected), $"unexpected slots in inventory {inventory.GetId()}");
            }
        }

        private void Record(string phase)
        {
            if (!Detailed)
                return;
            foreach (var inv in inventories)
                log.LogInfo($"Host craft #{attempt} {phase} inventory={inv.GetId()} ids=[{string.Join(",", Contents(inv))}]");
        }

        internal bool Run(GroupItem recipe)
        {
            try
            {
                foreach (var inventory in inventories)
                {
                    var ids = Contents(inventory);
                    Check(ids.Distinct().Count() == ids.Count, $"duplicate item ID in {inventory.GetId()}");
                    before.Add(inventory.GetId(), ids);
                }
                Record("before");
                CheckOwners(false);
            }
            catch (Exception error)
            {
                // Nothing has been created or moved yet. This is a rejection, not a halt, and like
                // every other rejection it leaves the one-shot injected failure armed.
                log.LogWarning($"Host craft #{attempt} rejected: pre-mutation check failed, nothing changed: {error.Message}");
                return false;
            }
            changing = true;
            bool creating = false;
            bool retiring = false;
            try
            {
                // A null recipe is a payment: the inputs are consumed and nothing is created.
                if (recipe != null)
                {
                    creating = true;
                    output = world.CreateNewWorldObject(recipe, 0, null, true);
                    creating = false;
                    Check(output != null && world.GetWorldObjectViaId(output.GetId())?.Pointer == output.Pointer &&
                        output.GetGroup()?.GetId() == recipe.GetId() && pack.GetIsAuthorized(output), "provisional output rejected");
                }
                foreach (var s in inputs)
                {
                    changed.Add(s.Inventory.GetId());
                    Check(!s.Item.GetIsLockedInInventory() && s.Inventory.RemoveItem(s.Item) &&
                        !s.Inventory.ContainWorldObject(s.Item), "detach failed");
                }
                if (output != null)
                {
                    changed.Add(pack.GetId());
                    Check(pack.AddItem(output, false), "provisional insertion failed");
                }
                VerifyContents(true);
                CheckOwners(true);
                if (failFirst)
                {
                    failFirst = false;
                    throw new InvalidOperationException($"injected failure before first input destruction, provisional output={output?.GetId()}");
                }

                retiring = true;
                foreach (var s in inputs)
                {
                    int id = s.Item.GetId();
                    world.DestroyWorldObject(s.Item, false);
                    var remaining = world.GetWorldObjectViaId(id);
                    Check(WorldObjectsIdHandler.IsWorldObjectFromScene(id)
                        ? remaining?.Pointer == s.Item.Pointer && !remaining.GetIsPlaced()
                        : remaining == null, $"unexpected retirement state for input {id}");
                }
                VerifyContents(true);
                CheckOwners(true);
                Check(output == null || world.GetWorldObjectViaId(output.GetId())?.Pointer == output.Pointer, "output lost at commit");
            }
            catch (Exception error)
            {
                log.LogWarning($"Host craft #{attempt} {error.Message}");
                if (creating || retiring)
                {
                    Stop("uncertain creation or irreversible retirement", error);
                    PublishHalted();
                }
                else
                {
                    try
                    {
                        RollBack();
                        Record("verified rollback");
                        Publish();
                    }
                    catch (Exception failure)
                    {
                        Stop("rollback verification failed", failure);
                        PublishHalted();
                    }
                }
                changing = false;
                return false;
            }

            // Terminal. No exception or notification retry below can enter the rollback or crafting paths.
            try
            {
                Record($"verified commit output={(output == null ? "none" : output.GetId().ToString())}");
                foreach (var s in inputs)
                    NotifyLocal(s.Inventory, s.Item, false);
                if (output != null)
                    NotifyLocal(pack, output, true);
                if (holdPublish)
                    HoldPublish();
                else
                    Publish();
            }
            catch (Exception error)
            {
                // Only reached when the commit record throws, which is before Publish.
                Stop("post-commit reporting failed", error);
                PublishHalted();
            }
            changing = false;
            return true;
        }

        // Returning the inputs is the part of a rollback that protects player items, so every input
        // is attempted before any provisional-output check can abort the rollback. Only the output's
        // backpack entry is removed first, which keeps the backpack within capacity while inputs return.
        private void RollBack()
        {
            Exception first = null;
            if (output != null)
            {
                try
                {
                    if (pack.ContainWorldObject(output))
                        Check(pack.RemoveItem(output), "could not detach provisional output");
                    Check(!pack.ContainWorldObject(output), "provisional output still present");
                }
                catch (Exception error) { first = error; }
            }
            foreach (var inventory in inventories)
            {
                // Native RemoveItem removes a list entry. Undo that exact operation on the host
                // in original slot order, without AddItem's append/reset or an intermediate RPC.
                var original = before[inventory.GetId()];
                foreach (var s in inputs.Where(s => s.Inventory.Pointer == inventory.Pointer)
                             .OrderBy(s => original.IndexOf(s.Item.GetId())))
                {
                    try
                    {
                        Check(world.GetWorldObjectViaId(s.Item.GetId())?.Pointer == s.Item.Pointer, "input identity changed");
                        if (!inventory.ContainWorldObject(s.Item))
                        {
                            // The index only exceeds the count if an earlier input could not be returned.
                            var slots = inventory._worldObjectsInInventory;
                            slots.Insert(Math.Min(original.IndexOf(s.Item.GetId()), slots.Count), s.Item);
                        }
                    }
                    catch (Exception error) { first ??= error; }
                }
            }
            if (first != null)
                throw new InvalidOperationException($"rollback incomplete: {first.Message}", first);

            if (output != null)
            {
                int id = output.GetId();
                Check(world.GetWorldObjectViaId(id)?.Pointer == output.Pointer, "provisional registry identity changed");
                foreach (var inventory in handler.GetAllInventories().Values)
                    Check(!inventory.ContainWorldObject(output), "provisional output found in another inventory");
                world.DestroyWorldObject(output, false);
                Check(world.GetWorldObjectViaId(id) == null, "provisional output survived");
            }
            VerifyContents(false);
            CheckOwners(false);
        }

        // A halt leaves the host in whatever state the failure produced. Send that state once so a
        // watching guest does not keep a stale view. Best effort: no retry and no further halt.
        private void PublishHalted()
        {
            foreach (var inventory in inventories)
            {
                int id = 0;
                try
                {
                    id = inventory.GetId();
                    if (!changed.Contains(id))
                        continue;
                    log.LogWarning($"Host craft #{attempt} halted state inventory={id} ids=[{string.Join(",", Contents(inventory))}]");
                    try { inventory.RefreshDisplayerContent(); }
                    catch (Exception error) { log.LogWarning($"Host craft #{attempt} local redraw failed: {error.Message}"); }
                    handler.DirtyInventory(id, NetworkManager.Singleton.LocalClientId, false);
                    log.LogWarning($"Host craft #{attempt} halt publish inventory={id}");
                }
                catch (Exception error) { log.LogWarning($"Host craft #{attempt} halt publish inventory={id} failed: {error.Message}"); }
            }
        }

        private void NotifyLocal(Inventory inventory, WorldObject item, bool added)
        {
            try { inventory.PropagateModification(item, added); }
            catch (Exception error) { Stop($"host content callback for {inventory.GetId()} failed", error); }
        }

        // Test only: redraw locally but leave watchers with their old view until the next station click.
        private void HoldPublish()
        {
            var held = new List<int>();
            foreach (var inventory in inventories)
            {
                if (!changed.Contains(inventory.GetId()))
                    continue;
                try { inventory.RefreshDisplayerContent(); }
                catch (Exception error) { log.LogWarning($"Host craft #{attempt} local redraw failed: {error.Message}"); }
                held.Add(inventory.GetId());
            }
            heldPublish = held;
            log.LogWarning($"Host craft #{attempt} TEST: watcher publish held for inventories [{string.Join(",", held)}] until the next station click");
        }

        private void Publish()
        {
            foreach (var inventory in inventories)
            {
                if (!changed.Contains(inventory.GetId()))
                    continue;
                try { inventory.RefreshDisplayerContent(); }
                catch (Exception error) { log.LogWarning($"Host craft #{attempt} local redraw failed: {error.Message}"); }
                PublishInventory(inventory.GetId());
            }
        }

        private void PublishInventory(int inventoryId)
        {
            for (int send = 1; send <= 2; send++)
            {
                try
                {
                    if (failSends > 0 && inventoryId != pack.GetId())
                    {
                        failSends--;
                        throw new InvalidOperationException("injected send failure (test switch)");
                    }
                    handler.DirtyInventory(inventoryId, NetworkManager.Singleton.LocalClientId, false);
                    if (Detailed)
                        log.LogInfo($"Host craft #{attempt} watcher publish inventory={inventoryId} send={send}");
                    return;
                }
                catch (Exception error)
                {
                    log.LogWarning($"Host craft #{attempt} watcher publish inventory={inventoryId} send={send} failed: {error.Message}");
                    if (send == 2)
                        Stop("watcher publication failed twice", error);
                }
            }
        }

        private void Stop(string reason, Exception error)
        {
            halted = true;
            log.LogError($"Host craft #{attempt} host crafting halted until restart: {reason}. {error}");
        }
    }
}
