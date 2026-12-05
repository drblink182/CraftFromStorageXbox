using System;
using System.Collections.Generic;
using BepInEx.Logging;
using HarmonyLib;
using SpaceCraft;
using Unity.Netcode;
using UnityEngine;

namespace CraftFromStorageXbox;

// Request channel between the guest's mod and the host's mod, and the guest side of guest crafting.
//
// A request rides on the vanilla item transfer RPC with a source inventory ID no real inventory has.
// A host without this mod, or with guest crafting off, finds no such inventory and answers false through
// the vanilla reply RPC, so the guest reads false as "no" and stays on vanilla behavior. No managed
// delegate is handed to the game. The host does all inventory work; the guest only asks and displays.
internal static class GuestChannel
{
    private const int Marker = 0x43460000;
    private const int MarkerMask = 0x7FFF0000;
    // Goes up whenever a request is added, removed or changes meaning. A host answers false to every
    // request of another version except Hello, so two games on different versions of the mod play the
    // ordinary game together and never half-understand each other.
    private const int Version = 4;
    // The version this game answers for as host. Differs from Version only under the test switch that
    // stands in for a host on a later version of the mod.
    private static int hostVersion = Version;
    internal static void TestHostVersion(int offset) => hostVersion = Version + offset;
    internal const int ProtocolVersion = Version;
    private const int Ping = 1;   // a = nonce. True when the host serves guest crafting.
    private const int Query = 2;  // a = recipe hash, b = station network object ID. True when a craft would go ahead.
    private const int Craft = 3;  // same payload. True when the craft was committed.
    // SlotBase + n: same payload. True when ingredient n of the recipe (in recipe order) would come from
    // storage near the guest, whether or not the rest of the recipe is covered. A host without this
    // opcode replies false once, like any unknown request, so the icon simply stays grey.
    private const int SlotBase = 0x10;
    private const int MaxSlots = 16;
    // Construction. a = blueprint hash, b = the planet hash the guest is on. BuildQuery: true when one
    // placement could be paid from the guest's backpack plus storage near it. BuildSlotBase + n: as
    // SlotBase, for the blueprint's recipe. BuildPay: sent after the game reports a placement, in place
    // of the vanilla backpack removal; true when the host consumed the materials.
    private const int BuildQuery = 4;
    private const int BuildPay = 5;
    // Same payload as Craft. For a recipe that takes something the guest is wearing: true when the host
    // moved the ingredients the guest neither carries nor wears into its backpack. Nothing is crafted;
    // the guest's own game does that next. A host without this opcode replies false.
    private const int Fetch = 6;
    // a = the asking game's version. True from a host that has this mod with guest crafting on, whatever
    // version either side runs; this request must keep its number and meaning in every later version.
    // Asked once per session after a ping came back false, to tell a host without the mod from a host
    // on another version of it.
    private const int Hello = 7;
    private const int BuildSlotBase = 0x30;
    // The recipes a guest has pinned to its HUD. Display only. a = recipe or blueprint hash, b = the
    // planet hash the guest is on. PinQuery: true when every ingredient the guest does not carry would
    // come from storage near it. PinSlotBase + n: true when ingredient n would. No station is named and
    // nothing is checked beyond what storage holds.
    private const int PinQuery = 8;
    private const int PinSlotBase = 0x50;
    // A click in the recipe list of a machine that is filled, not crafted at. a = recipe hash, b = the
    // network object ID of the machine. Load: true when the host put the ingredients into the machine,
    // from the guest's backpack and storage near it, and started it. LoadFull is asked after a no: true
    // when the machine's storage is occupied, which the guest then tells its player.
    private const int Load = 9;
    private const int LoadFull = 10;
    // A click on an item in the list of a machine whose window the guest has open, the genetic extractor.
    // a = the item's hash, b = the ID of the machine's storage. True when the host put one such item into
    // it, from the guest's backpack or storage near it.
    private const int Put = 11;
    private const float PinnedRefreshSeconds = 5f;
    private const float PingRetrySeconds = 30f;
    // A yes older than this does not allow a placement. While a ghost is up the question is repeated
    // every AnswerRefreshSeconds, so only a host that has stopped answering leaves it this old.
    private const float BuildYesSeconds = 5f;
    private const float AnswerRefreshSeconds = 2f;
    private const float CraftBlockSeconds = 10f;

    private sealed class Request
    {
        internal int Number, Opcode, Recipe, Where, Ahead;
        internal float Sent;
        // Whole-recipe questions only: the answer is wanted for icons, so a no is followed by one
        // question per ingredient.
        internal bool WantSlots;
        // Craft requests only: what to finish on the guest's screen when the host says it is done.
        internal ActionCrafter Station;
        internal GroupItem Item;
        internal bool KeepWindowOpen;
        // Build payments only: the builder whose placement is being paid for.
        internal PlayerBuilder Builder;
        // Craft requests only: the recipe takes something the guest is wearing, so the host only fetches
        // the other ingredients and the guest's own game does the craft.
        internal bool FinishWithVanilla;
        // Craft requests only: the game builds the result in the world, at the station.
        internal bool InWorld;
    }

    // What the host has said about one recipe. The entry exists from the moment the questions are sent.
    private sealed class Answer
    {
        internal bool Known;      // the answer for the whole recipe has arrived
        internal bool Available;  // the host can make the whole recipe
        internal int Slots;       // bit n: the host said ingredient n would come from storage
        internal float Asked;     // when the questions were last sent
        internal float Answered;  // when the answer for the whole recipe last arrived
    }

    private static Func<bool> enabled;
    private static Func<float> range;
    private static Func<bool> preferBackpack;
    private static ManualLogSource log;
    private static int sequence;
    // Guest state. Requests are answered in the order they were sent, interleaved with vanilla replies.
    private static readonly List<Request> pending = new();
    private static readonly Dictionary<int, Answer> answers = new();
    private static readonly HashSet<int> queried = new();
    // What the host has said about the recipes pinned to the HUD. Kept apart from the answers above: those
    // are about crafting at a station or placing a blueprint, these only about what storage holds.
    private static readonly Dictionary<int, Answer> pinned = new();
    private static bool pinnedPing;
    private static IntPtr session;
    private static ulong sessionClient;
    // The inventory handler of the session the remembered requests belong to. It owns the reply queue.
    private static IntPtr sessionHandler;
    // Host: requests of an unknown kind already reported, so each is logged once per guest.
    private static readonly HashSet<(ulong, int)> unknownRequests = new();
    private static bool hostServes;
    private static bool helloSent;
    // Host: guests already reported as running another version, so each is logged once.
    private static readonly HashSet<(ulong, int)> otherVersions = new();
    private static GroupInfosDisplayer shownDisplay;
    private static Group shownRecipe;
    private static ActionCrafter shownStation;
    private static bool shownBuild;
    // The recipe on show is in a machine's recipe list: answered like a pinned recipe, with no station.
    private static bool shownBoard;
    private static Func<bool> construction = () => false;
    private static float lastPing = -1000f;

    // Whether co-op construction is switched on in this game, for both the guest and the host side.
    internal static void ConfigureConstruction(Func<bool> setting) => construction = setting;

    internal static void Install(Harmony harmony, Func<bool> enabledSetting, Func<float> rangeSetting,
        Func<bool> preference, ManualLogSource logger)
    {
        enabled = enabledSetting;
        range = rangeSetting;
        preferBackpack = preference;
        log = logger;
        var handler = typeof(InventoriesHandler);
        harmony.Patch(Target(typeof(UiWindowCraft), nameof(UiWindowCraft.OnOpen)), postfix: Hook(nameof(WindowOpened)));
        // The build menu rebuilds its grid on opening, on a tab change and on the lower-tiers toggle.
        try
        {
            // Looked up by name alone: the method takes parameters this code has no use for.
            var createGrid = AccessTools.DeclaredMethod(typeof(UiWindowConstruction), nameof(UiWindowConstruction.CreateGrid))
                ?? throw new MissingMethodException(nameof(UiWindowConstruction), nameof(UiWindowConstruction.CreateGrid));
            harmony.Patch(createGrid, postfix: Hook(nameof(BuildGridCreated)));
        }
        catch (Exception error) { logger.LogWarning($"Build menu prefetch unavailable: {error.Message}"); }
        // A second way to notice a new session, besides the handler comparison in GuestReady.
        try { harmony.Patch(Target(handler, nameof(InventoriesHandler.OnNetworkSpawn)), postfix: Hook(nameof(SessionStarted))); }
        catch (Exception error) { logger.LogWarning($"Session start is not hooked; new sessions are noticed by comparison only: {error.Message}"); }
        harmony.Patch(Target(handler, nameof(InventoriesHandler.TransferItemServerRpc),
            typeof(int), typeof(int), typeof(int), typeof(RpcParams)), prefix: Hook(nameof(HostReceive)));
        harmony.Patch(Target(handler, nameof(InventoriesHandler.AddOrRemoveItemClientRpc), typeof(bool), typeof(ClientRpcParams)),
            prefix: Hook(nameof(ReplyBefore)), postfix: Hook(nameof(ReplyAfter)));
    }

    private static System.Reflection.MethodInfo Target(Type type, string name, params Type[] parameters) =>
        AccessTools.DeclaredMethod(type, name, parameters) ?? throw new MissingMethodException(type.FullName, name);

    private static HarmonyMethod Hook(string name) => new(AccessTools.DeclaredMethod(typeof(GuestChannel), name));

    private static int Encode(int opcode) => -(Marker | (Version << 8) | opcode);
    private static bool IsRequest(int from) => from < 0 && (-from & MarkerMask) == Marker;
    private static bool IsSlot(int opcode) => opcode >= SlotBase && opcode < SlotBase + MaxSlots;
    private static bool IsBuildSlot(int opcode) => opcode >= BuildSlotBase && opcode < BuildSlotBase + MaxSlots;
    private static bool IsPinSlot(int opcode) => opcode >= PinSlotBase && opcode < PinSlotBase + MaxSlots;
    private static bool IsKnown(int opcode) => opcode == Ping || opcode == Query || opcode == Craft || opcode == BuildQuery ||
        opcode == BuildPay || opcode == Fetch || opcode == Hello || opcode == PinQuery || opcode == Load || opcode == LoadFull || opcode == Put || IsSlot(opcode) || IsBuildSlot(opcode) ||
        IsPinSlot(opcode);
    private static string Name(int opcode) => opcode == Ping ? "ping" : opcode == Query ? "query" : opcode == Craft ? "craft" :
        opcode == BuildQuery ? "build query" : opcode == BuildPay ? "build payment" : opcode == Fetch ? "fetch" : opcode == Hello ? "hello" :
        IsSlot(opcode) ? $"ingredient {opcode - SlotBase + 1}" :
        IsBuildSlot(opcode) ? $"build ingredient {opcode - BuildSlotBase + 1}" :
        opcode == Load ? "machine load" : opcode == LoadFull ? "machine occupied" : opcode == Put ? "machine item" : opcode == PinQuery ? "pinned query" : IsPinSlot(opcode) ? $"pinned ingredient {opcode - PinSlotBase + 1}" : opcode.ToString();

    private static bool IsRemoteClient(NetworkManager network) =>
        network != null && network.IsListening && network.IsClient && !network.IsServer && !network.ShutdownInProgress;

    // ---------------------------------------------------------------- guest

    // True on a guest whose current session is known. A new session forgets everything from the last one.
    private static bool GuestReady()
    {
        var network = NetworkManager.Singleton;
        if (!enabled() || !Features.On(Feature.GuestRequests) || !IsRemoteClient(network))
            return false;
        // A session is one inventory handler: the game makes a new one, with a new reply queue, each time
        // a world is joined. The manager object stays the same across sessions, and the client ID is the
        // same again when the host has restarted the game, so those two are not enough.
        var handler = InventoriesHandler.Instance;
        var handlerPointer = handler == null ? IntPtr.Zero : handler.Pointer;
        if (network.Pointer != session || network.LocalClientId != sessionClient || handlerPointer != sessionHandler)
        {
            session = network.Pointer;
            sessionClient = network.LocalClientId;
            sessionHandler = handlerPointer;
            Forget();
        }
        return true;
    }

    // Everything remembered about the host and about requests on their way.
    private static void Forget()
    {
        if (pending.Count > 0)
            log?.LogInfo($"Forgot {pending.Count} request(s) left over from an earlier session.");
        pending.Clear();
        answers.Clear();
        pinned.Clear();
        pinnedPing = false;
        hostServes = false;
        helloSent = false;
        lastPing = -1000f;
        shownDisplay = null;
    }

    // The game has made the inventory handler of a new session. Nothing sent before can be answered.
    private static void SessionStarted()
    {
        try
        {
            Forget();
            session = IntPtr.Zero;
            sessionHandler = IntPtr.Zero;
        }
        catch (Exception error) { log?.LogWarning($"Guest state could not be reset for a new session: {error.Message}"); }
    }

    private static bool Send(int opcode, int a, int b)
    {
        var handler = InventoriesHandler.Instance;
        var queue = handler?._callbackAddOrRemoveQueue;
        if (queue == null)
            return false;
        int ahead = queue.Count;
        // While this handler is executing a received RPC its stage is Execute, and an RPC called then runs
        // its receiving body here instead of being sent. Requests that follow a reply are sent from that state.
        var stage = handler.__rpc_exec_stage;
        handler.__rpc_exec_stage = NetworkBehaviour.__RpcExecStage.Send;
        try
        {
            // The interop wrapper takes the RPC parameters as a boxed object, so a null or default value throws
            // before anything is sent. An empty instance matches what the vanilla wrapper passes.
            handler.TransferItemServerRpc(Encode(opcode), a, b, new RpcParams());
        }
        finally { handler.__rpc_exec_stage = stage; }
        // Every reply dequeues one entry on this client, so each request needs exactly one. It is added
        // only after the send returned; the reply cannot arrive before this method ends.
        queue.Enqueue(null);
        pending.Add(new Request { Number = ++sequence, Opcode = opcode, Recipe = a, Where = b, Ahead = ahead, Sent = Time.unscaledTime });
        return true;
    }

    // One ping per opened crafting window tells the guest whether the host serves guest crafting.
    private static void WindowOpened()
    {
        try
        {
            shownDisplay = null;
            if (!GuestReady())
                return;
            answers.Clear();
            SendPing();
        }
        catch (Exception error) { Features.Failed(Feature.GuestRequests, "A question to the host could not be sent", error); }
    }

    private static void SendPing()
    {
        if (pending.Exists(request => request.Opcode == Ping) || !Send(Ping, 1000 + sequence, 0))
            return;
        lastPing = Time.unscaledTime;
        log.LogInfo($"Guest request #{sequence} ping sent.");
    }

    // The build menu has no window hook here, so the host is asked once when construction first needs it
    // and again only after a while if it said no.
    private static void EnsurePing()
    {
        if (!hostServes && Time.unscaledTime - lastPing > PingRetrySeconds)
            SendPing();
    }

    private static int CurrentPlanet() =>
        Managers.GetManager<PlanetLoader>()?.GetCurrentPlanetData()?.GetPlanetHash() ?? 0;

    private static IntPtr unnamedStation;

    // A guest does not hold world object IDs (the game fetches them from the host on demand), so the
    // station is named by the network object it belongs to, which both sides know. 0 means unknown.
    private static int StationId(ActionCrafter station)
    {
        if (station == null)
            return 0;
        var root = station.GetComponentInParent<NetworkObject>();
        ulong id = root != null && root.IsSpawned ? root.NetworkObjectId : 0;
        if (id > 0 && id <= int.MaxValue)
            return (int)id;
        if (station.Pointer != unnamedStation)
        {
            unnamedStation = station.Pointer;
            log.LogWarning($"Guest crafting is not available at this station: no usable network object (found={root != null} id={id}).");
        }
        return 0;
    }

    internal static void ClearShown() => shownDisplay = null;

    // Asks about every recipe in the open crafting window, so a hover can light its icons from what is
    // already known instead of waiting for a round trip. Runs when the host confirms it serves guests
    // and after a craft that leaves the window open.
    private static void Prefetch()
    {
        try
        {
            var windows = Managers.GetManager<WindowsHandler>();
            if (windows == null || windows.GetOpenedUi() != DataConfig.UiType.Craft || !Plugin.RequiresIngredients())
                return;
            var window = windows.GetWindowViaUiId(DataConfig.UiType.Craft)?.TryCast<UiWindowCraft>();
            var pack = Managers.GetManager<PlayersManager>()?.GetActivePlayerController()?.GetPlayerBackpack()?.GetInventory();
            if (window == null || window.grid == null || pack == null)
                return;
            // A machine's recipe list is this window with crafting off. Its recipes are asked about the
            // way pinned recipes are, with no station.
            bool board = !window.canCraft && MachineRecipes.IsBoard(window);
            if (!window.canCraft && !board)
                return;
            var station = window.sourceCrafter;
            int stationId = board ? -1 : StationId(station);
            if (stationId == 0)
                return;
            int before = sequence, recipes = 0;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            // Each active tile of the grid carries its recipe. Tiles the game hid are not on offer here.
            foreach (var tile in window.grid.GetComponentsInChildren<EventHoverShowGroup>(false))
            {
                var recipe = tile?._associatedGroup?.TryCast<GroupItem>();
                var ingredients = recipe?.GetRecipe()?.GetIngredientsGroupInRecipe();
                if (ingredients == null || pack.ContainsItems(ingredients) ||
                    !(board ? MachineRecipes.Makes(station, recipe) : Plugin.StationMakes(station, recipe)))
                    continue;
                if (board)
                    PinnedAnswer(recipe, out _);
                else
                    Ask(recipe, stationId);
                recipes++;
            }
            if (Plugin.Verbose)
                log.LogInfo($"Guest prefetch: {recipes} recipes at {(board ? "a machine's recipe list" : $"station {stationId}")}, {sequence - before} requests sent in {watch.Elapsed.TotalMilliseconds:F1} ms.");
        }
        catch (Exception error) { Features.Failed(Feature.GuestRequests, "The recipes of a station could not be asked about", error); }
    }

    private static void BuildGridCreated(UiWindowConstruction __instance)
    {
        try
        {
            if (!construction() || !GuestReady())
                return;
            if (hostServes)
                PrefetchBuild(__instance);
            else
                EnsurePing();
        }
        catch (Exception error) { Features.Failed(Feature.GuestRequests, "The blueprints of the build menu could not be asked about", error); }
    }

    // Asks about every blueprint the build menu lists, as Prefetch does for a bench. With no
    // window given, the open build menu is looked up, which is the case when the host's ping reply arrives.
    private static void PrefetchBuild(UiWindowConstruction window = null)
    {
        try
        {
            if (!construction() || !Plugin.RequiresIngredients())
                return;
            if (window == null)
            {
                var windows = Managers.GetManager<WindowsHandler>();
                if (windows == null || windows.GetOpenedUi() != DataConfig.UiType.Construction)
                    return;
                window = windows.GetWindowViaUiId(DataConfig.UiType.Construction)?.TryCast<UiWindowConstruction>();
            }
            var root = window?.contentRoot;
            var pack = Managers.GetManager<PlayersManager>()?.GetActivePlayerController()?.GetPlayerBackpack()?.GetInventory();
            if (root == null || pack == null)
                return;
            int planet = CurrentPlanet();
            int before = sequence, blueprints = 0;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            foreach (var tile in root.GetComponentsInChildren<EventHoverShowGroup>(false))
            {
                var blueprint = tile?._associatedGroup;
                var ingredients = blueprint?.GetRecipe()?.GetIngredientsGroupInRecipe();
                if (ingredients == null || ingredients.Count == 0 || !ConstructionFromLockers.GuestSupportsBlueprint(blueprint) ||
                    pack.ContainsItems(ingredients))
                    continue;
                Ask(blueprint, planet, true);
                blueprints++;
            }
            if (Plugin.Verbose)
                log.LogInfo($"Guest build prefetch: {blueprints} blueprints, {sequence - before} requests sent in {watch.Elapsed.TotalMilliseconds:F1} ms.");
        }
        catch (Exception error) { Features.Failed(Feature.GuestRequests, "The blueprints of the build menu could not be asked about", error); }
    }

    // Called for each recipe panel the guest's crafting window shows. Lights the icons from what the host
    // has said so far, and asks the host again when that is missing or old.
    internal static void ShowForGuest(GroupInfosDisplayer display, Group recipe, ActionCrafter station,
        PlayerMainController player, bool build = false, bool board = false)
    {
        if (!GuestReady() || display == null || recipe == null || (station == null && !build) || player == null ||
            (build && !construction()))
            return;
        var ingredients = recipe.GetRecipe()?.GetIngredientsGroupInRecipe();
        var pack = player.GetPlayerBackpack()?.GetInventory();
        // When the backpack covers the recipe, vanilla has lit everything and crafts it unaided.
        if (ingredients == null || pack == null || pack.ContainsItems(ingredients))
            return;
        shownDisplay = display;
        shownRecipe = recipe;
        shownStation = station;
        shownBuild = build;
        shownBoard = board;
        if (hostServes)
            Refresh();
        else if (build)
            EnsurePing();
    }

    private static void Refresh()
    {
        var display = shownDisplay;
        if (display == null || shownRecipe == null)
            return;
        if (shownBoard)
        {
            // Asks when the last answer is old. What is known is shown at once, the rest when it arrives.
            PinnedAnswer(shownRecipe, out _);
            if (pinned.TryGetValue(shownRecipe.stableHashCode, out var known) && known.Known)
                Paint(display, shownRecipe, known);
            return;
        }
        if (answers.TryGetValue(shownRecipe.stableHashCode, out var answer))
            Paint(display, shownRecipe, answer);
        Ask(shownRecipe, shownBuild ? CurrentPlanet() : StationId(shownStation), shownBuild);
    }

    // Asks whether the whole recipe can be made, unless that was asked a moment ago. A yes says every
    // ingredient the guest does not hold would come from storage. Only after a no, and only when the
    // answer is wanted for icons, is each such ingredient asked about on its own (AskSlots): the host
    // replies yes or no, so each ingredient is its own question.
    // For a blueprint the second value is the planet the guest is on, not a station.
    private static void Ask(Group recipe, int station, bool build = false, bool icons = true)
    {
        int hash = recipe.stableHashCode;
        float now = Time.unscaledTime;
        if ((station == 0 && !build) || (answers.TryGetValue(hash, out var entry) && now - entry.Asked <= AnswerRefreshSeconds))
            return;
        if (recipe.GetRecipe()?.GetIngredientsGroupInRecipe() == null || !Send(build ? BuildQuery : Query, hash, station))
            return;
        pending[pending.Count - 1].WantSlots = icons;
        if (entry == null)
            answers[hash] = entry = new Answer();
        entry.Asked = now;
        if (Plugin.Verbose && queried.Add(hash))
            log.LogInfo($"Guest request #{sequence} first query sent recipe={recipe.GetId()} station={station}.");
    }

    // After a no for the whole recipe: one question for each ingredient the backpack does not hold.
    private static void AskSlots(Request question)
    {
        var ingredients = GroupsHandler.GetGroupFromHash(question.Recipe)?.GetRecipe()?.GetIngredientsGroupInRecipe();
        if (ingredients == null)
            return;
        int first = question.Opcode == BuildQuery ? BuildSlotBase : question.Opcode == PinQuery ? PinSlotBase : SlotBase;
        var held = Managers.GetManager<PlayersManager>()?.GetActivePlayerController()?.GetPlayerBackpack()?.GetInventory()
            ?.ItemsContainsStatus(ingredients);
        for (int index = 0; index < ingredients.Count && index < MaxSlots; index++)
            if (held == null || index >= held.Count || !held[index])
                Send(first + index, question.Recipe, question.Where);
    }

    // Sets the icons this mod answers for. An ingredient the player carries or wears is the game's to
    // show and is left alone. Each of the others is lit when the host said the whole recipe can be made
    // or that this ingredient would come from storage, and grey otherwise, so an icon lit on an earlier
    // answer goes grey again when the answer changes.
    private static void Paint(GroupInfosDisplayer display, Group recipe, Answer answer)
    {
        var icons = display._groupDisplayer;
        var ingredients = recipe.GetRecipe()?.GetIngredientsGroupInRecipe();
        if (icons == null || ingredients == null)
            return;
        var player = Managers.GetManager<PlayersManager>()?.GetActivePlayerController();
        var carried = player?.GetPlayerBackpack()?.GetInventory()?.ItemsContainsStatus(ingredients);
        var worn = player?.GetPlayerEquipment()?.GetInventory()?.ItemsContainsStatus(ingredients);
        for (int index = 0; index < ingredients.Count && index < icons.Count; index++)
        {
            if (icons[index] == null || (carried != null && index < carried.Count && carried[index]) ||
                (worn != null && index < worn.Count && worn[index]))
                continue;
            bool lit = answer.Available || (index < MaxSlots && (answer.Slots & (1 << index)) != 0);
            icons[index].SetGreyedStatus(!lit);
        }
    }

    // After the host changed inventories for this guest. What was known may be out of date, but it is
    // still the best there is to show, so the answers are kept for the icons and marked as not known:
    // nothing is placed on them, and each is asked again the next time it is shown.
    private static void Stale()
    {
        foreach (var answer in answers.Values)
        {
            answer.Known = false;
            answer.Asked = 0f;
        }
        // The pinned recipes go on showing what was last known and are asked about again at their next refresh.
        foreach (var answer in pinned.Values)
            answer.Asked = 0f;
    }

    // Guest click. True when the click was turned into a craft request, or swallowed because one is in
    // flight. False leaves the click to vanilla, which is every case the host has not said yes to.
    // Set while a vanilla craft started by this class is running, so its call is not taken for a click.
    private static bool finishing;

    // True when vanilla would take one of the ingredients from the equipment: the backpack lacks it and
    // the equipment has it. The host uses the same rule to decide between crafting and fetching.
    private static bool WearsAnIngredient(PlayerMainController player, Inventory pack,
        Il2CppSystem.Collections.Generic.List<Group> ingredients)
    {
        var worn = player.GetPlayerEquipment()?.GetInventory();
        var carried = pack.ItemsContainsStatus(ingredients);
        if (worn == null)
            return false;
        var rest = new Il2CppSystem.Collections.Generic.List<Group>();
        for (int index = 0; index < ingredients.Count; index++)
            if (carried == null || index >= carried.Count || !carried[index])
                rest.Add(ingredients[index]);
        if (rest.Count == 0)
            return false;
        var status = worn.ItemsContainsStatus(rest);
        for (int index = 0; status != null && index < status.Count; index++)
            if (status[index])
                return true;
        return false;
    }

    internal static bool TryRequestCraft(ActionCrafter station, PlayerMainController actor, GroupItem recipe, bool inWorld = false)
    {
        if (finishing || !GuestReady() || !hostServes || station == null || actor == null || recipe == null)
            return false;
        var local = Managers.GetManager<PlayersManager>()?.GetActivePlayerController();
        var ingredients = recipe.GetRecipe()?.GetIngredientsGroupInRecipe();
        var pack = actor.GetPlayerBackpack()?.GetInventory();
        if (local == null || local.Pointer != actor.Pointer || ingredients == null || pack == null ||
            pack.ContainsItems(ingredients))
            return false;
        int hash = recipe.stableHashCode;
        float now = Time.unscaledTime;
        // A yes of any age is enough to ask: the host checks everything again, and without the host this
        // click cannot craft anyway because the backpack does not cover the recipe. Answers are forgotten
        // when the window opens and after every craft.
        if (!answers.TryGetValue(hash, out var answer) || !answer.Available)
        {
            // Vanilla tells a player whose backpack is full. Its own check never gets that far here,
            // because it stops at the ingredients the backpack lacks, so the message is shown for it.
            bool full = answer != null && answer.Known && NoRoomIsTheReason(actor, pack, ingredients, answer);
            log.LogInfo($"Guest click left to vanilla: recipe={recipe.GetId()} host answer={(answer == null || !answer.Known ? "none yet" : "no")}" +
                $"{(full ? ", backpack full" : "")}.");
            if (full)
                ShowInventoryFull();
            return false;
        }
        if (pending.Exists(request => (request.Opcode == Craft || request.Opcode == Fetch) && now - request.Sent <= CraftBlockSeconds))
            return true;
        int stationId = StationId(station);
        // The guest says which it wants, so the host's yes has one meaning for each.
        // A craft into the world is always a fetch: the game builds the result itself, from the backpack.
        bool wears = inWorld;
        try { wears = inWorld || WearsAnIngredient(actor, pack, ingredients); }
        catch (Exception error) { log.LogWarning($"Guest craft could not read the equipment: {error.Message}"); }
        if (stationId == 0 || !Send(wears ? Fetch : Craft, hash, stationId))
        {
            log.LogWarning($"Guest craft request could not be sent: recipe={recipe.GetId()} station={stationId}.");
            return false;
        }
        var sent = pending[pending.Count - 1];
        sent.Station = station;
        sent.Item = recipe;
        sent.FinishWithVanilla = wears;
        sent.InWorld = inWorld;
        // Vanilla keeps the window open after a craft while this key is held.
        try { sent.KeepWindowOpen = actor.GetPlayerInputDispatcher()?.IsPressingAccessibilityKey() == true; }
        catch (Exception error) { log.LogWarning($"Guest craft could not read the keep-open key: {error.Message}"); }
        log.LogInfo($"Guest request #{sequence} {(wears ? "fetch" : "craft")} sent recipe={recipe.GetId()} station={stationId}.");
        return true;
    }

    internal enum BuildAnswer { NotServed, Unknown, Yes, No }

    // What the host has said about paying for one placement of this blueprint from storage near the guest.
    // Asks when nothing recent is known. NotServed: no host answer is available at all, vanilla rules apply.
    internal static BuildAnswer BuildState(Group blueprint)
    {
        if (blueprint == null || !construction() || !GuestReady())
            return BuildAnswer.NotServed;
        if (!hostServes)
        {
            EnsurePing();
            return BuildAnswer.NotServed;
        }
        // While a payment is with the host, what is known about storage is out of date: no new placement.
        if (pending.Exists(request => request.Opcode == BuildPay && Time.unscaledTime - request.Sent <= CraftBlockSeconds))
            return BuildAnswer.Unknown;
        answers.TryGetValue(blueprint.stableHashCode, out var known);
        // For a ghost, not for icons: no per-ingredient questions.
        Ask(blueprint, CurrentPlanet(), true, false);
        if (known == null || !known.Known)
            return BuildAnswer.Unknown;
        if (!known.Available)
            return BuildAnswer.No;
        // Storage may have changed since an old yes. Unknown keeps the ghost and refuses the placement.
        return Time.unscaledTime - known.Answered <= BuildYesSeconds ? BuildAnswer.Yes : BuildAnswer.Unknown;
    }

    // For a recipe pinned to the HUD. False while the host's answer is still on its way. Otherwise bit n of
    // mask says that the host would take ingredient n from storage near this guest, and every bit is set
    // when it said that of all of them. Asks again when the last question is old.
    internal static bool PinnedAnswer(Group recipe, out int mask)
    {
        mask = 0;
        // Not a guest in a session, or the guest's part is off: nothing comes from storage.
        if (recipe == null || !GuestReady())
            return true;
        if (!hostServes)
        {
            // A bench or the build menu asks the host when it opens. A player who only looks at the HUD
            // has opened neither, so the pinned recipes ask once per session themselves.
            if (!pinnedPing)
            {
                pinnedPing = true;
                SendPing();
            }
            return true;
        }
        int hash = recipe.stableHashCode;
        float now = Time.unscaledTime;
        pinned.TryGetValue(hash, out var entry);
        if ((entry == null || now - entry.Asked > PinnedRefreshSeconds) &&
            recipe.GetRecipe()?.GetIngredientsGroupInRecipe() != null && Send(PinQuery, hash, CurrentPlanet()))
        {
            if (entry == null)
                pinned[hash] = entry = new Answer();
            entry.Asked = now;
        }
        if (entry == null || !entry.Known)
            return false;
        mask = entry.Available ? int.MaxValue : entry.Slots;
        return true;
    }

    // Guest click on a recipe in a machine's recipe list. The host is asked whatever is known here: it
    // alone can see the machine's storage and what is near this player.
    internal static void RequestLoad(ActionCrafter station, GroupItem recipe)
    {
        if (!GuestReady() || !hostServes || station == null || recipe == null)
            return;
        float now = Time.unscaledTime;
        if (pending.Exists(request => request.Opcode == Load && now - request.Sent <= CraftBlockSeconds))
            return;
        int stationId = StationId(station);
        if (stationId == 0 || !Send(Load, recipe.stableHashCode, stationId))
        {
            log.LogWarning($"Guest machine load request could not be sent: recipe={recipe.GetId()} machine={stationId}.");
            return;
        }
        var sent = pending[pending.Count - 1];
        sent.Station = station;
        sent.Item = recipe;
        log.LogInfo($"Guest request #{sequence} machine load sent recipe={recipe.GetId()} machine={stationId}.");
    }

    // Guest click on an item in the list of a machine whose window is open. The guest sees that storage
    // itself, so it can tell a full one without asking.
    internal static void RequestPut(Group wanted, Inventory storage)
    {
        if (!GuestReady() || !hostServes || wanted == null || storage == null)
            return;
        if (storage.IsFull())
        {
            ShowInventoryFull();
            return;
        }
        // One at a time: the next click counts once the host has answered this one.
        if (pending.Exists(request => request.Opcode == Put && Time.unscaledTime - request.Sent <= CraftBlockSeconds))
            return;
        int storageId = storage.GetId();
        if (storageId <= 0 || !Send(Put, wanted.stableHashCode, storageId))
        {
            log.LogWarning($"Guest machine item request could not be sent: item={wanted.GetId()} storage={storageId}.");
            return;
        }
        log.LogInfo($"Guest request #{sequence} machine item sent item={wanted.GetId()} storage={storageId}.");
    }

    private static void LoadAnswered(Request request, bool result)
    {
        if (request.Opcode == Put)
        {
            // Inventories changed on a yes, so nothing known is relied on.
            Stale();
            log.LogInfo($"Guest request #{request.Number} machine item={GroupsHandler.GetGroupFromHash(request.Recipe)?.GetId()} put in={result}.");
            return;
        }
        if (request.Opcode == LoadFull)
        {
            log.LogInfo($"Guest request #{request.Number} machine occupied={result}.");
            if (result)
                ShowInventoryFull();
            return;
        }
        // Inventories changed on a yes, so nothing known is relied on.
        Stale();
        log.LogInfo($"Guest request #{request.Number} machine load recipe={GroupsHandler.GetGroupFromHash(request.Recipe)?.GetId()} loaded={result}.");
        if (result)
            // As after a craft: the list closes, if it is still the one the click was made in.
            FinishCraftOnScreen(request, false);
        else if (!Send(LoadFull, request.Recipe, request.Where))
            log.LogWarning($"Guest request #{request.Number}: the reason for the refusal could not be asked.");
    }

    // Sent when the game reports a placement the guest's backpack could not pay for. The host takes the
    // materials from storage; the builder's own follow-up runs when the host has answered.
    internal static bool RequestBuildPayment(Group blueprint, PlayerBuilder builder)
    {
        if (blueprint == null || !construction() || !GuestReady() || !hostServes ||
            !Send(BuildPay, blueprint.stableHashCode, CurrentPlanet()))
        {
            log.LogWarning($"Guest build payment could not be requested: blueprint={blueprint?.GetId()}.");
            return false;
        }
        pending[pending.Count - 1].Builder = builder;
        log.LogInfo($"Guest request #{sequence} build payment sent blueprint={blueprint.GetId()}.");
        return true;
    }

    // True when the host's no can only be about room. Every ingredient the guest does not carry has to be
    // either worn or, by the host's answers, in storage; a missing ingredient is the reason
    // instead, and vanilla says nothing about that. Then:
    // - an ordinary recipe is crafted in place, so room is short only when the backpack is full and no
    //   ingredient would leave it;
    // - a recipe that takes something worn has its other ingredients fetched into the backpack first, so
    //   room is short when there are fewer free slots than ingredients to fetch.
    private static bool NoRoomIsTheReason(PlayerMainController player, Inventory pack,
        Il2CppSystem.Collections.Generic.List<Group> ingredients, Answer answer)
    {
        var items = pack?.GetInsideWorldObjects();
        if (items == null || ingredients == null || answer == null)
            return false;
        int free = pack.GetSize() - items.Count;
        var carried = pack.ItemsContainsStatus(ingredients);
        var rest = new Il2CppSystem.Collections.Generic.List<Group>();
        var positions = new List<int>();
        for (int index = 0; index < ingredients.Count; index++)
            if (carried == null || index >= carried.Count || !carried[index])
            {
                rest.Add(ingredients[index]);
                positions.Add(index);
            }
        if (rest.Count == 0)
            return false;
        var worn = player?.GetPlayerEquipment()?.GetInventory()?.ItemsContainsStatus(rest);
        int fromWorn = 0, toFetch = 0;
        for (int index = 0; index < positions.Count; index++)
        {
            if (worn != null && index < worn.Count && worn[index])
            {
                fromWorn++;
                continue;
            }
            int position = positions[index];
            // A yes for the whole recipe covers every ingredient; only after a no is each asked about.
            if (!answer.Available && (position >= MaxSlots || (answer.Slots & (1 << position)) == 0))
                return false;
            toFetch++;
        }
        if (fromWorn > 0)
            return toFetch > 0 && free < toFetch;
        return free <= 0 && rest.Count == ingredients.Count;
    }

    private static void ShowInventoryFull() => Plugin.ShowInventoryFull();

    private static Request answering;
    private static bool answeringResult;

    // Replies arrive in request order. Each executed reply removes the front entry of the game's queue,
    // so the request with nothing ahead of it is the one being answered. The answer is acted on in
    // ReplyAfter, once the game has removed that entry, so a follow-up request counts the queue correctly.
    private static void ReplyBefore(InventoriesHandler __instance, bool __0)
    {
        answering = null;
        try
        {
            if (pending.Count == 0 || __instance.__rpc_exec_stage != NetworkBehaviour.__RpcExecStage.Execute ||
                !IsRemoteClient(NetworkManager.Singleton))
                return;
            // Requests remembered for another session's handler can never be answered through this one.
            if (__instance.Pointer != sessionHandler)
            {
                Forget();
                return;
            }
            Request mine = null;
            foreach (var request in pending)
            {
                if (request.Ahead > 0)
                    request.Ahead--;
                else if (mine == null)
                    mine = request;
            }
            if (mine == null)
                return;
            // The game is about to take the front entry of its queue for this reply. For a request of this
            // mod that entry is the empty placeholder added when the request was sent. Anything else
            // means the queue and the requests remembered here have come apart, as after a lost reply,
            // and every later answer would be read as the answer to something else.
            var queue = __instance._callbackAddOrRemoveQueue;
            if (queue == null || queue.Count == 0 || queue.Peek() != null)
            {
                pending.Clear();
                answers.Clear();
                pinned.Clear();
                hostServes = false;
                Features.SwitchOff(Feature.GuestRequests, "the host's replies no longer line up with the requests sent");
                return;
            }
            pending.Remove(mine);
            answering = mine;
            answeringResult = __0;
        }
        catch (Exception error) { Features.Failed(Feature.GuestRequests, "A reply from the host could not be read", error); }
    }

    private static void ReplyAfter()
    {
        var request = answering;
        answering = null;
        if (request == null)
            return;
        try { Answered(request, answeringResult); }
        catch (Exception error) { Features.Failed(Feature.GuestRequests, "A reply from the host could not be handled", error); }
    }

    private static void Answered(Request request, bool result)
    {
        if (request.Opcode == Ping)
        {
            hostServes = result;
            log.LogInfo($"Guest request #{request.Number} ping reply={result} ({(result ? "host serves guest crafting" : "host does not serve guest crafting")}).");
            if (result)
            {
                Refresh();
                Prefetch();
                PrefetchBuild();
            }
            else if (!helloSent && Send(Hello, Version, 0))
                helloSent = true;
        }
        else if (request.Opcode == Hello)
        {
            if (result)
                log.LogWarning($"The host has this mod in another version (this game runs protocol {Version}). Crafting and building " +
                    "from storage are off in this session; the ordinary game applies. Both players need the same version of the mod.");
            else
                log.LogInfo("The host does not have this mod, or has guest crafting off. The ordinary game applies in this session.");
        }
        else if (request.Opcode == BuildPay)
        {
            // Storage changed on a yes and the answer was wrong on a no, so nothing known is relied on.
            Stale();
            log.LogInfo($"Guest request #{request.Number} build payment blueprint={GroupsHandler.GetGroupFromHash(request.Recipe)?.GetId()} paid={result}.");
            // What vanilla runs when its backpack removal reports back: with the keep-building key held
            // it starts the next ghost.
            try { UpdateGuard.RestartGhost(request.Builder, result); }
            catch (Exception error) { log.LogWarning($"Guest build could not be finished: {error.Message}"); }
            Refresh();
        }
        else if (request.Opcode == Query || request.Opcode == BuildQuery)
        {
            // No entry means the answers were forgotten since the question was sent.
            if (!answers.TryGetValue(request.Recipe, out var entry))
                return;
            bool changed = !entry.Known || entry.Available != result;
            entry.Known = true;
            entry.Available = result;
            entry.Answered = Time.unscaledTime;
            if (changed && Plugin.Verbose)
                log.LogInfo($"Guest request #{request.Number} query recipe={GroupsHandler.GetGroupFromHash(request.Recipe)?.GetId()} available={result}.");
            if (shownDisplay != null && shownRecipe != null && shownRecipe.stableHashCode == request.Recipe)
                Paint(shownDisplay, shownRecipe, entry);
            // A yes covers every ingredient. After a no the icons need to know which ones storage has.
            if (!result && request.WantSlots)
                AskSlots(request);
        }
        else if (request.Opcode == PinQuery)
        {
            // No entry means the answers were forgotten since the question was sent.
            if (!pinned.TryGetValue(request.Recipe, out var entry))
                return;
            bool changed = !entry.Known || entry.Available != result;
            entry.Known = true;
            entry.Available = result;
            entry.Answered = Time.unscaledTime;
            if (changed && Plugin.Verbose)
                log.LogInfo($"Guest request #{request.Number} pinned recipe={GroupsHandler.GetGroupFromHash(request.Recipe)?.GetId()} available={result}.");
            if (shownBoard && shownDisplay != null && shownRecipe != null && shownRecipe.stableHashCode == request.Recipe)
                Paint(shownDisplay, shownRecipe, entry);
            // A yes covers every ingredient. After a no the icons need to know which ones storage has.
            if (!result)
                AskSlots(request);
        }
        else if (IsPinSlot(request.Opcode))
        {
            int index = request.Opcode - PinSlotBase, bit = 1 << index;
            if (!pinned.TryGetValue(request.Recipe, out var entry) || ((entry.Slots & bit) != 0) == result)
                return;
            entry.Slots = result ? entry.Slots | bit : entry.Slots & ~bit;
            if (Plugin.Verbose)
                log.LogInfo($"Guest request #{request.Number} pinned recipe={GroupsHandler.GetGroupFromHash(request.Recipe)?.GetId()} ingredient {index + 1} in storage={result}.");
            if (shownBoard && shownDisplay != null && shownRecipe != null && shownRecipe.stableHashCode == request.Recipe)
                Paint(shownDisplay, shownRecipe, entry);
        }
        else if (request.Opcode == Load || request.Opcode == LoadFull || request.Opcode == Put)
            LoadAnswered(request, result);
        else if (IsSlot(request.Opcode) || IsBuildSlot(request.Opcode))
        {
            int index = request.Opcode - (IsSlot(request.Opcode) ? SlotBase : BuildSlotBase), bit = 1 << index;
            // No entry means the answers were forgotten since the question was sent.
            if (!answers.TryGetValue(request.Recipe, out var entry) || ((entry.Slots & bit) != 0) == result)
                return;
            entry.Slots = result ? entry.Slots | bit : entry.Slots & ~bit;
            if (Plugin.Verbose)
                log.LogInfo($"Guest request #{request.Number} recipe={GroupsHandler.GetGroupFromHash(request.Recipe)?.GetId()} ingredient {index + 1} in storage={result}.");
            if (shownDisplay == null || shownRecipe == null || shownRecipe.stableHashCode != request.Recipe)
                return;
            var icons = shownDisplay._groupDisplayer;
            if (icons == null || index >= icons.Count || icons[index] == null)
                return;
            if (result)
                icons[index].SetGreyedStatus(false);
            else if (!entry.Available)
            {
                // The icon was lit on an earlier yes. Grey it again unless the backpack now holds the item.
                var ingredients = shownRecipe.GetRecipe()?.GetIngredientsGroupInRecipe();
                var held = ingredients == null ? null : Managers.GetManager<PlayersManager>()?.GetActivePlayerController()
                    ?.GetPlayerBackpack()?.GetInventory()?.ItemsContainsStatus(ingredients);
                if (held == null || index >= held.Count || !held[index])
                    icons[index].SetGreyedStatus(true);
            }
        }
        else if (request.Opcode == Craft || request.Opcode == Fetch)
        {
            // Inventories changed on a yes and the answer was wrong on a no, so nothing known is relied on.
            answers.TryGetValue(request.Recipe, out var before);
            Stale();
            log.LogInfo($"Guest request #{request.Number} {(request.Opcode == Fetch ? "fetch" : "craft")} recipe={GroupsHandler.GetGroupFromHash(request.Recipe)?.GetId()} " +
                $"{(request.Opcode == Fetch ? "fetched" : "committed")}={result}.");
            if (result && request.Opcode == Fetch)
            {
                FinishWithVanilla(request);
                return;
            }
            if (result && FinishCraftOnScreen(request))
                return;
            if (!result)
            {
                // The host said yes a moment ago and now no. With a full backpack and no ingredient in it
                // to make room, room is the likely reason.
                var player = Managers.GetManager<PlayersManager>()?.GetActivePlayerController();
                var pack = player?.GetPlayerBackpack()?.GetInventory();
                var ingredients = request.Item?.GetRecipe()?.GetIngredientsGroupInRecipe();
                if (NoRoomIsTheReason(player, pack, ingredients, before))
                    ShowInventoryFull();
            }
            // The window is still open. The recipe on show is asked about again now, the others when they
            // are next shown.
            Refresh();
        }
    }

    // The host has fetched what the guest neither carried nor wore into the guest's backpack; that update
    // arrives before the reply. The guest's own game now crafts, which is the only way an item is taken
    // out of the equipment properly. Vanilla plays the effects itself.
    private static void FinishWithVanilla(Request request)
    {
        var player = Managers.GetManager<PlayersManager>()?.GetActivePlayerController();
        var handler = InventoriesHandler.Instance;
        bool crafted = false;
        // Only for the bench the click was made at, if it still stands and its window is still the one open.
        var windows = Managers.GetManager<WindowsHandler>();
        var window = windows != null && windows.GetOpenedUi() == DataConfig.UiType.Craft
            ? windows.GetWindowViaUiId(DataConfig.UiType.Craft)?.TryCast<UiWindowCraft>() : null;
        bool sameBench = request.Station != null && window != null && window.sourceCrafter?.Pointer == request.Station.Pointer;
        if (!sameBench)
            log.LogInfo($"Guest request #{request.Number}: the bench window is no longer open; the fetched ingredients stay in the backpack.");
        if (sameBench && player != null && handler != null && request.Item != null)
        {
            // The craft sends its own requests through this handler, which is in the middle of a reply.
            var stage = handler.__rpc_exec_stage;
            finishing = true;
            try
            {
                handler.__rpc_exec_stage = NetworkBehaviour.__RpcExecStage.Send;
                crafted = request.InWorld
                    ? CraftManager.TryToCraftInWorld(request.Station, player, request.Item, window.checkSpawnPosition)
                    : CraftManager.TryToCraftInInventory(request.Station, player, request.Item);
            }
            catch (Exception error) { Features.Failed(Feature.GuestRequests, "The craft after a fetch by the host did not run", error); }
            finally
            {
                finishing = false;
                handler.__rpc_exec_stage = stage;
            }
        }
        log.LogInfo($"Guest request #{request.Number} ingredients fetched; vanilla craft recipe={request.Item?.GetId()} returned {crafted}.");
        if (crafted && FinishCraftOnScreen(request, false))
            return;
        Refresh();
    }

    // What a vanilla craft does on the crafting player's screen once it succeeds: the station's sound and
    // effects, sent on to the other players as vanilla sends them, then the window closes unless the
    // keep-open key was held at the click. True when the window was closed.
    private static bool FinishCraftOnScreen(Request request, bool playEffects = true)
    {
        try
        {
            var station = request.Station;
            if (station == null)
                return false;
            if (playEffects && station.isActiveAndEnabled && request.Item != null)
                station.CraftAnimation(request.Item, true);
            if (request.KeepWindowOpen)
                return false;
            var windows = Managers.GetManager<WindowsHandler>();
            if (windows == null || windows.GetOpenedUi() != DataConfig.UiType.Craft)
                return false;
            var window = windows.GetWindowViaUiId(DataConfig.UiType.Craft)?.TryCast<UiWindowCraft>();
            // Only the window the click was made in. The player may have moved to another station since.
            if (window == null || window.sourceCrafter?.Pointer != station.Pointer)
                return false;
            shownDisplay = null;
            window.CloseAll();
            return true;
        }
        catch (Exception error)
        {
            log.LogWarning($"Guest craft could not be finished on screen: {error.Message}");
            return false;
        }
    }

    // ---------------------------------------------------------------- host

    private static int burstFrame = -1, burstCount;
    private static int burstNumber;
    private static double burstMs;

    // A guest opening a bench sends its questions for the whole window at once. This records what serving
    // such a burst costs the host in one frame, replies included.
    private static void CountServed(double milliseconds)
    {
        if (Time.frameCount != burstFrame)
        {
            // Every burst is logged, about one line per bench the guest opens. The first burst of a session
            // also pays one-time costs (first use of the code, one log line per recipe), so one figure is not enough.
            if (burstCount >= 10 && Plugin.Verbose)
                log.LogInfo($"Guest requests: burst {++burstNumber}, {burstCount} served in one frame in {burstMs:F1} ms.");
            burstFrame = Time.frameCount;
            burstCount = 0;
            burstMs = 0;
        }
        burstCount++;
        burstMs += milliseconds;
    }

    // Answer a marked request and keep it away from the vanilla transfer handler.
    private static bool HostReceive(InventoriesHandler __instance, int __0, int __1, int __2, RpcParams __3)
    {
        if (!IsRequest(__0))
            return true;
        int version, opcode;
        ulong sender;
        try
        {
            var network = NetworkManager.Singleton;
            // With the host's part off, the game's own handler answers false, as a host without the mod would.
            if (!enabled() || !Features.On(Feature.CoOpCrafting) || network == null || !network.IsServer ||
                __instance.__rpc_exec_stage != NetworkBehaviour.__RpcExecStage.Execute)
                return true;
            int code = -__0;
            version = (code >> 8) & 0xFF;
            opcode = code & 0xFF;
            sender = __3.Receive.SenderClientId;
        }
        catch (Exception error)
        {
            // Nothing was sent and the stage is untouched. Vanilla finds no inventory for the marker
            // and replies false once.
            log.LogWarning($"Guest request could not be read: {error.Message}");
            return true;
        }

        // Vanilla clears the execute stage before it does its work. Without this, every RPC this handler
        // sends while serving the request (inventory updates, the reply) would run its receiving body on
        // the host instead of being sent. From here the request counts as answered: falling back to
        // vanilla could reply twice.
        __instance.__rpc_exec_stage = NetworkBehaviour.__RpcExecStage.Send;
        bool result = false;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            if (version != hostVersion && otherVersions.Add((sender, version)))
                log.LogWarning($"Guest {sender} runs protocol {version} of this mod and this game runs protocol {hostVersion}. Its requests are " +
                    "refused, so it plays the ordinary game. Both players need the same version of the mod.");
            if (opcode == Hello)
                result = true;
            else if (version == hostVersion && opcode == Ping)
                result = true;
            else if (version == hostVersion && (opcode == Query || opcode == Craft))
                result = HostCraft.ServeGuest(sender, __1, __2, opcode == Query, range(), preferBackpack());
            else if (version == hostVersion && opcode == Fetch)
                result = HostCraft.ServeGuest(sender, __1, __2, false, range(), preferBackpack(), -1, true);
            else if (version == hostVersion && IsSlot(opcode))
                result = HostCraft.ServeGuest(sender, __1, __2, true, range(), preferBackpack(), opcode - SlotBase);
            else if (version == hostVersion && construction() && (opcode == BuildQuery || opcode == BuildPay))
                result = HostCraft.ServeGuestBuild(sender, __1, __2, opcode == BuildPay, -1, range(), preferBackpack());
            else if (version == hostVersion && construction() && IsBuildSlot(opcode))
                result = HostCraft.ServeGuestBuild(sender, __1, __2, false, opcode - BuildSlotBase, range(), preferBackpack());
            else if (version == hostVersion && (opcode == PinQuery || IsPinSlot(opcode)))
                result = HostCraft.ServeGuestPinned(sender, __1, __2, opcode == PinQuery ? -1 : opcode - PinSlotBase, range(), preferBackpack());
            else if (version == hostVersion && (opcode == Load || opcode == LoadFull))
                result = HostCraft.ServeGuestLoad(sender, __1, __2, opcode == LoadFull, range(), preferBackpack());
            else if (version == hostVersion && opcode == Put)
                result = HostCraft.ServeGuestPut(sender, __1, __2, range(), preferBackpack());
            if (version == hostVersion && !IsKnown(opcode) && unknownRequests.Add((sender, opcode)))
                log.LogWarning($"Guest {sender} sent a request of a kind this version of the mod does not know ({opcode}). It is answered no.");
            // With developer logging off the crafts, fetches and payments themselves are logged by HostCraft.
            if (Plugin.Verbose && opcode != Query && opcode != BuildQuery && opcode != PinQuery && !IsSlot(opcode) && !IsBuildSlot(opcode) &&
                !IsPinSlot(opcode))
                log.LogInfo($"Guest request sender={sender} version={version} {Name(opcode)} a={__1} b={__2} reply={result}.");
        }
        catch (Exception error) { log.LogError($"Guest request {Name(opcode)} failed: {error}"); }

        try { __instance.AddOrRemoveItemClientRpc(result, NetworkUtils.GetSenderClientParams(__3)); }
        catch (Exception error) { log.LogError($"Guest request reply failed: {error}"); }
        // The pinned recipes ask every few seconds for as long as the guest plays. They are not a burst.
        if (opcode != PinQuery && !IsPinSlot(opcode))
            CountServed(watch.Elapsed.TotalMilliseconds);
        return false;
    }
}
