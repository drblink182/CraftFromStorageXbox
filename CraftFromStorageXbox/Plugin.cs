using System;
using System.Collections.Generic;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;
using SpaceCraft;
using Unity.Netcode;

namespace CraftFromStorageXbox;

[BepInPlugin(PluginId, "Craft from Storage for Xbox GamePass for PC", "1.0.0")]
public sealed class Plugin : BasePlugin
{
    // BepInEx names the settings file after this: CraftFromStorageXbox.cfg.
    private const string PluginId = "CraftFromStorageXbox";
    private const string General = "General";
    // One Harmony instance per installed part, so a part that cannot be installed is removed on its own.
    private readonly List<Harmony> installed = new();
    private static ConfigEntry<bool> enabled;
    private static ConfigEntry<bool> debugLogging;
    private static ConfigEntry<bool> hostRecipeProbe;
    private static ConfigEntry<bool> hostCraft;
    private static ConfigEntry<bool> guestCraft;
    private static ConfigEntry<bool> coopConstruction;
    private static ConfigEntry<bool> construction;
    private static ConfigEntry<bool> multiplayer;
    private static ConfigEntry<bool> preview;
    private static ConfigEntry<int> traceInventory;
    private static ConfigEntry<int> testHostProtocol;
    // What the settings ask for. Whether a part still works is a separate question: see Features.
    private static bool HostCraftOn => hostCraft.Value;
    private static bool GuestCraftOn => guestCraft.Value;
    private static bool CoOpBuildOn => coopConstruction.Value;
    private static ConfigEntry<float> rangeMeters;
    private static ConfigEntry<bool> preferBackpack;
    private static ConfigEntry<bool> prototype;
    private static ManualLogSource log;

    public override void Load()
    {
        log = Log;
        Features.Initialize(Log);
        // Which build wrote this log. The value is the SHA-256 of the installed DLL, the same figure the
        // deployment steps compare.
        try
        {
            string path = typeof(Plugin).Assembly.Location;
            using var sha = System.Security.Cryptography.SHA256.Create();
            string build = string.IsNullOrEmpty(path) ? "unknown (no file location)"
                : Convert.ToHexString(sha.ComputeHash(System.IO.File.ReadAllBytes(path)));
            Log.LogInfo($"Build SHA-256 {build}.");
        }
        catch (Exception error) { Log.LogInfo($"Build SHA-256 unavailable: {error.Message}"); }

        // The whole settings file: these two entries.
        enabled = Config.Bind(General, "Enabled", true,
            "Master switch. When false the mod installs nothing and the game runs unmodified. Restart after changing.");
        rangeMeters = Config.Bind(General, "RangeMeters", 200f,
            new ConfigDescription("How far from the player storage is searched, in meters. Write decimals with a point. In a co-op game the host's value is used for every player.",
                new AcceptableValueRange<float>(0f, float.MaxValue)));
        if (!enabled.Value)
        {
            Log.LogInfo("Enabled = false: nothing is installed.");
            return;
        }
        if (!UpdateGuard.Check(typeof(Plugin).Assembly, Log))
            return;
        try { Start(); }
        catch (Exception error)
        {
            Log.LogError($"The mod could not start; the game runs unmodified: {error}");
            Unload();
        }
    }

    // Start itself names no game type, so that it can run, and leave out what cannot, when one is
    // missing. Each part is installed by a method of its own.
    private void Start()
    {
        // Everything but the two settings above is kept out of the settings file players see. It is
        // read from a file of its own, and only when someone has put that file there: without it the
        // entries keep the defaults below and nothing is written.
        string devPath = System.IO.Path.Combine(Paths.ConfigPath, PluginId + ".dev.cfg");
        bool devFile = System.IO.File.Exists(devPath);
        var dev = new ConfigFile(devPath, false) { SaveOnConfigSet = devFile };
        const string parts = "Parts", storage = "Storage", development = "Development";
        prototype = dev.Bind(parts, "EnableSoloCrafting", true,
            "Playing alone: craft at stations with ingredients from nearby storage. Restart after changing.");
        construction = dev.Bind(parts, "EnableSoloConstruction", true,
            "Playing alone: build with materials from nearby storage. Needs EnableSoloCrafting. Restart after changing.");
        hostCraft = dev.Bind(parts, "EnableHostCoOpCrafting", true,
            "Hosting a co-op game: craft at stations with ingredients from nearby storage. Restart after changing.");
        guestCraft = dev.Bind(parts, "EnableGuestCrafting", true,
            "Lets a guest craft with ingredients from storage near it by asking the host, which does the work. The host and the guest both need the mod with this on. Restart after changing.");
        coopConstruction = dev.Bind(parts, "EnableCoOpConstruction", true,
            "Build with materials from nearby storage in a co-op game. The host also needs EnableHostCoOpCrafting. For a guest, the host and the guest both need EnableGuestCrafting. Restart after changing.");
        preferBackpack = dev.Bind(storage, "PreferPlayerInventory", true,
            "Use ingredients from the backpack before ingredients from storage. When false, storage is used first.");
        var machines = dev.Bind(storage, "IncludeMachineInventories", true,
            "Also take ingredients from machines that produce items into their own inventory, such as water collectors, extractors and beehives. Restart after changing.");
        var extraStorage = dev.Bind(storage, "ExtraStorageGroups", "",
            "Comma-separated group ID prefixes of other placed objects whose inventory should count as storage. Restart after changing.");
        debugLogging = dev.Bind(development, "DebugLogging", false,
            "Write detailed crafting and building lines to the BepInEx log. Restart after changing.");
        var failFirst = dev.Bind(development, "RollBackFirstHostCraft", false,
            "Test only: once per game launch, roll back the first host co-op craft after tentative output insertion and before destroying any ingredient.");
        var holdPublish = dev.Bind(development, "HoldHostCraftPublish", false,
            "Test only: after each host co-op craft, do not send the changed inventories to the guest until the host's next station click. Restart after changing.");
        var failSends = dev.Bind(development, "FailHostCraftPublishSends", 0,
            new ConfigDescription("Test only: once per game launch, make this many sends of a changed storage inventory fail after a host co-op craft. 1 exercises the retry; 2 halts host crafting until restart. Leave at 0 in normal play.",
                new AcceptableValueRange<int>(0, 2)));
        testHostProtocol = dev.Bind(development, "TestHostProtocolOffset", 0,
            new ConfigDescription("Test only: as host, answer guests as if this game ran a guest protocol this much newer, which is what a host on a later version of the mod looks like to a guest. Leave at 0 in normal play.",
                new AcceptableValueRange<int>(0, 1)));
        multiplayer = dev.Bind(development, "MultiplayerReadOnlyDiagnostics", false,
            "Log vanilla co-op inventory activity. Restart after changing.");
        preview = dev.Bind(development, "MultiplayerRecipePreview", false,
            "Log what a co-op recipe preview from locally cached inventory data would say. Restart after changing.");
        hostRecipeProbe = dev.Bind(development, "HostRecipeValidationProbe", false,
            "Log a read-only Oxygen Capsule evaluation for the single remote player when the host hovers that recipe with MultiplayerRecipePreview on.");
        traceInventory = dev.Bind(development, "PreviewTraceInventoryId", 0,
            new ConfigDescription("Remote client preview: log distance and scan decision for this locker inventory ID. Zero disables tracing.",
                new AcceptableValueRange<int>(0, int.MaxValue)));
        if (devFile)
            Log.LogInfo($"Developer settings read from {System.IO.Path.GetFileName(devPath)}.");

        // Storage discovery is shared by every part. If it cannot be set up, nothing can run.
        NearbyIngredients.Configure(() => machines.Value, extraStorage.Value);
        try { HostCraft.Initialize(failFirst.Value, holdPublish.Value, failSends.Value, Log); }
        catch (Exception error) { Features.SwitchOff(Feature.CoOpCrafting, $"it could not be set up ({error.GetType().Name}: {error.Message})"); }
        Log.LogInfo($"Settings: solo crafting={prototype.Value}, solo construction={prototype.Value && construction.Value}, " +
            $"host co-op crafting={hostCraft.Value}, guest crafting={guestCraft.Value}, co-op construction={coopConstruction.Value}, " +
            $"range={rangeMeters.Value} m, rollback armed={failFirst.Value}, publish hold armed={holdPublish.Value}, send failures armed={failSends.Value}.");

        bool crafting = prototype.Value || hostCraft.Value || guestCraft.Value;
        bool building = (prototype.Value && construction.Value) || coopConstruction.Value;
        if (crafting || debugLogging.Value)
            InstallPart("Crafting from storage", ".craft", InstallCraftHook, Feature.SoloCrafting, Feature.CoOpCrafting);
        // Without this hook the host's own station clicks are never recognised and stay ordinary clicks.
        if (hostCraft.Value && Features.On(Feature.CoOpCrafting))
            InstallPart("The host's own crafting from storage", ".hostclick", HostCraft.InstallClickScope);
        if (building && Features.On(Feature.Construction))
            InstallPart("Building from storage", ".construction", InstallConstruction, Feature.Construction);
        if ((crafting || building) && Features.On(Feature.Icons))
            InstallPart("Lighting ingredient icons", ".icons", InstallIcons, Feature.Icons);
        if ((crafting || building) && Features.On(Feature.PinnedIcons))
            InstallPart("Lighting pinned recipes", ".pinned", InstallPinned, Feature.PinnedIcons);
        if (crafting && Features.On(Feature.MachineRecipes))
            InstallPart("Filling a machine from its recipe list", ".machines", InstallMachineRecipes, Feature.MachineRecipes);
        // One channel serves both ends: a guest's requests and the host's answers to them.
        if (guestCraft.Value && (Features.On(Feature.GuestRequests) || Features.On(Feature.CoOpCrafting)))
            InstallPart("The channel between guests and the host", ".guestchannel", InstallGuestChannel, Feature.GuestRequests);
        InstallPart("Clearing the game's building flag when a world is entered", ".buildflag", InstallBuildFlagReset);
        if (debugLogging.Value)
            InstallPart("Diagnostic logging of building and opened storage", ".diagnostics", InstallDiagnostics);
        if (multiplayer.Value)
            InstallPart("Co-op inventory diagnostics", ".coopdiagnostics", InstallCoOpDiagnostics);
        if (preview.Value)
            InstallPart("Co-op recipe preview diagnostics", ".cooppreview", InstallPreview);
        if (hostRecipeProbe.Value)
            InstallPart("Host scene receipt probe", ".hostscene", InstallSceneProbe);
    }

    // Installs one part with a Harmony instance of its own. If any of its hooks cannot be found in this
    // version of the game, whatever it had hooked is removed again and the parts named are switched off.
    private void InstallPart(string what, string id, Action<Harmony> install, params Feature[] lost)
    {
        var part = new Harmony(PluginId + id);
        try
        {
            install(part);
            installed.Add(part);
            Log.LogInfo($"Installed: {what}.");
        }
        catch (Exception error)
        {
            try { part.UnpatchSelf(); }
            catch (Exception) { }
            string reason = $"it could not be hooked into this version of the game ({error.GetType().Name}: {error.Message})";
            if (lost.Length == 0)
                Log.LogWarning($"{what} is off: {reason}.");
            foreach (var feature in lost)
                Features.SwitchOff(feature, reason);
        }
    }

    private void InstallCraftHook(Harmony part)
    {
        AddCraftHook(part, nameof(CraftManager.TryToCraftInInventory),
            typeof(ActionCrafter), typeof(PlayerMainController), typeof(GroupItem));
        AddCraftHook(part, nameof(CraftManager.TryToCraftInWorld),
            typeof(ActionCrafter), typeof(PlayerMainController), typeof(GroupItem), typeof(bool));
    }

    private void InstallConstruction(Harmony part)
    {
        GuestChannel.ConfigureConstruction(() => enabled.Value && CoOpBuildOn && GuestCraftOn);
        // The co-op setting covers both roles; which one applies is decided per session.
        ConstructionFromLockers.Install(part,
            () => enabled.Value && prototype.Value && construction.Value && RequiresIngredients(),
            () => enabled.Value && HostCraftOn && CoOpBuildOn && RequiresIngredients(),
            () => enabled.Value && GuestCraftOn && CoOpBuildOn && RequiresIngredients(),
            () => rangeMeters.Value, () => preferBackpack.Value, Log,
            GuestCraftOn && CoOpBuildOn);
    }

    private void InstallIcons(Harmony part) =>
        AddPostfix(part, typeof(GroupInfosDisplayer), nameof(GroupInfosDisplayer.Show), typeof(void), nameof(ShowNearbyAvailability),
            typeof(UnityEngine.Vector2), typeof(Group), typeof(GroupInfosDisplayerBlocksSwitches),
            typeof(WorldObject), typeof(UnityEngine.GameObject));

    private void InstallPinned(Harmony part) =>
        PinnedRecipes.Install(part, () => enabled.Value && RequiresIngredients(), () => prototype.Value,
            () => HostCraftOn, () => GuestCraftOn, () => rangeMeters.Value, () => preferBackpack.Value, Log);

    private void InstallMachineRecipes(Harmony part) =>
        MachineRecipes.Install(part, () => enabled.Value, () => prototype.Value, () => HostCraftOn, () => GuestCraftOn,
            () => rangeMeters.Value, () => preferBackpack.Value, Log);

    private void InstallBuildFlagReset(Harmony part)
    {
        var spawned = AccessTools.DeclaredMethod(typeof(InventoriesHandler), nameof(InventoriesHandler.OnNetworkSpawn), Type.EmptyTypes);
        if (spawned?.ReturnType != typeof(void))
            throw new MissingMethodException(nameof(InventoriesHandler), nameof(InventoriesHandler.OnNetworkSpawn));
        // Read once here, so that a game without this flag fails now and not inside one of its own calls.
        _ = PlayerBuilder.IsDuringConstruction;
        part.Patch(spawned, postfix: new HarmonyMethod(AccessTools.DeclaredMethod(typeof(Plugin), nameof(ClearStaleBuildFlag))));
    }

    // The game keeps "a ghost is being placed" in a flag that outlives the world it was set in. Picking a
    // blueprint sets it; placing or cancelling the ghost clears it; nothing else does. While it is set,
    // crafting stations and containers ignore every click. A player who loses the connection while
    // holding a ghost therefore comes back to stations that do nothing until something has been built.
    // This runs when the inventory handler of a new world appears, which is before any ghost can exist
    // there, and clears a flag left over from the last one.
    private static void ClearStaleBuildFlag()
    {
        try
        {
            if (!PlayerBuilder.IsDuringConstruction)
                return;
            if (Managers.GetManager<PlayersManager>()?.GetActivePlayerController()?.GetPlayerBuilder()?._ghost != null)
                return;
            PlayerBuilder.IsDuringConstruction = false;
            log.LogInfo("The game's building flag was still set from an earlier world. Cleared, so stations and containers respond to clicks again.");
        }
        catch (Exception error) { log.LogWarning($"The game's building flag could not be checked: {error.Message}"); }
    }

    private void InstallGuestChannel(Harmony part)
    {
        GuestChannel.Install(part, () => enabled.Value && GuestCraftOn, () => rangeMeters.Value, () => preferBackpack.Value, Log);
        GuestChannel.TestHostVersion(testHostProtocol.Value);
        Log.LogInfo($"Guest protocol {GuestChannel.ProtocolVersion}{(testHostProtocol.Value != 0 ? $", TEST: as host answering as protocol {GuestChannel.ProtocolVersion + testHostProtocol.Value}" : "")}.");
    }

    private void InstallDiagnostics(Harmony part)
    {
        AddPostfix(part, typeof(ConstructibleGhost), nameof(ConstructibleGhost.Place), typeof(bool), nameof(LogVanillaResult),
            typeof(Il2CppSystem.Action<UnityEngine.GameObject>));
        AddPostfix(part, typeof(PlayerBuilder), nameof(PlayerBuilder.OnConstructed), typeof(void), nameof(LogConstructionCallback),
            typeof(UnityEngine.GameObject));
        AddPostfix(part, typeof(ActionOpenable), nameof(ActionOpenable.OpenInventories), typeof(void), nameof(LogOpenedInventory),
            typeof(Inventory), typeof(WorldObject));
    }

    private void InstallCoOpDiagnostics(Harmony part) =>
        CoOpDiagnostics.Install(part, () => enabled.Value && multiplayer.Value, () => rangeMeters.Value, Log);

    private void InstallPreview(Harmony part) =>
        CoOpRecipePreview.Install(part, () => enabled.Value && preview.Value, () => rangeMeters.Value, () => traceInventory.Value, Log);

    private void InstallSceneProbe(Harmony part)
    {
        var handler = AccessTools.DeclaredMethod(typeof(NetworkSceneManager), "HandleSessionOwnerEvent",
            new[] { typeof(uint), typeof(ulong) });
        if (handler?.ReturnType != typeof(void))
            throw new MissingMethodException(nameof(NetworkSceneManager), "HandleSessionOwnerEvent");
        part.Patch(handler, prefix: new HarmonyMethod(typeof(Plugin), nameof(ObserveSceneReceipt)));
    }

    public override bool Unload()
    {
        bool removed = true;
        foreach (var part in installed)
        {
            try { part.UnpatchSelf(); }
            catch (Exception error)
            {
                removed = false;
                Log.LogWarning($"Could not remove a part of the mod: {error.Message}");
            }
        }
        installed.Clear();
        return removed;
    }

    private static void AddPostfix(Harmony part, Type type, string method, Type returnType, string postfix, params Type[] parameters)
    {
        var target = AccessTools.DeclaredMethod(type, method, parameters);
        if (target?.ReturnType != returnType)
            throw new MissingMethodException(type.FullName, method);

        part.Patch(target, postfix: new HarmonyMethod(AccessTools.DeclaredMethod(typeof(Plugin), postfix)));
    }

    private static void ObserveSceneReceipt(NetworkSceneManager __instance, uint __0, ulong __1)
    {
        try
        {
            if (!enabled.Value || !hostRecipeProbe.Value)
                return;
            var network = __instance.NetworkManager;
            if (network == null || !network.IsHost || !network.IsListening || network.ShutdownInProgress ||
                network.DistributedAuthorityMode || __1 == network.LocalClientId)
                return;
            var events = __instance.SceneEventDataStore;
            if (events == null || !events.TryGetValue(__0, out var received) || received == null)
                return;
            var type = received.SceneEventType;
            if (type == SceneEventType.SynchronizeComplete)
            {
                log.LogInfo($"Host scene receipt peer={__1} event={__0} type={type} scope=session.");
                return;
            }
            if (type != SceneEventType.LoadComplete && type != SceneEventType.UnloadComplete)
                return;
            uint hash = received.SceneHash;
            var indices = __instance.HashToBuildIndex;
            string reportedScene = indices != null && indices.ContainsKey(hash) ? __instance.SceneNameFromHash(hash) : null;
            var planet = Managers.GetManager<PlanetLoader>()?.GetCurrentPlanetData();
            log.LogInfo($"Host scene receipt peer={__1} event={__0} type={type} ngoSceneHash={hash} " +
                $"reportedScene={reportedScene ?? "unmapped"} hostPlanetScene={planet?.GetPlanetSceneName() ?? "unknown"} " +
                $"hostPlanetHash={planet?.GetPlanetHash().ToString() ?? "unknown"}.");
        }
        catch (Exception error) { log.LogWarning($"Host scene receipt unavailable: {error.Message}"); }
    }

    private static void AddCraftHook(Harmony part, string method, params Type[] parameters)
    {
        var target = AccessTools.DeclaredMethod(typeof(CraftManager), method, parameters);
        if (target?.ReturnType != typeof(bool))
            throw new MissingMethodException(typeof(CraftManager).FullName, method);

        part.Patch(target,
            prefix: new HarmonyMethod(AccessTools.DeclaredMethod(typeof(Plugin), nameof(ObserveCraftStart))),
            postfix: new HarmonyMethod(AccessTools.DeclaredMethod(typeof(Plugin), nameof(ObserveCraftReturn))));
    }

    private sealed class CraftState
    {
        internal string Before;
        internal bool Handled;
    }

    // Runs before the game's own craft. Nothing here may throw into the game: whatever goes wrong, the
    // game's craft either runs untouched or, where a part had already taken the click over, does not run.
    private static bool ObserveCraftStart(System.Reflection.MethodBase __originalMethod, ActionCrafter __0,
        PlayerMainController __1, GroupItem __2, ref bool __result, out CraftState __state)
    {
        __state = null;
        // The part whose code is running, for charging a failure to it.
        Feature? acting = null;
        try
        {
            if (!enabled.Value || (!debugLogging.Value && !prototype.Value && !HostCraftOn && !GuestCraftOn))
                return true;
            if (DirectCraft.Active || HostCraft.Active)
            {
                __result = false;
                return false;
            }

            // The other craft is into the world: a rocket, say, which the game builds at its station from
            // a backpack that holds every ingredient. There the missing ingredients are fetched into the
            // backpack and the game does the rest.
            bool inInventory = __originalMethod.Name == nameof(CraftManager.TryToCraftInInventory);
            if (GuestCraftOn && Features.On(Feature.GuestRequests))
            {
                acting = Feature.GuestRequests;
                if (GuestChannel.TryRequestCraft(__0, __1, __2, !inInventory))
                {
                    // The guest asked the host to craft. The result arrives later as an inventory update, so this
                    // click reports no craft and vanilla must not also try.
                    __state = new CraftState { Handled = true, Before = debugLogging.Value ? DescribeBackpack(__1) : null };
                    __result = false;
                    return false;
                }
            }
            if (HostCraftOn && Features.On(Feature.CoOpCrafting))
            {
                acting = Feature.CoOpCrafting;
                if (HostCraft.IsLocalHostCraft(__0, __1, __2, out var guest))
                {
                    // Execute never throws. Vanilla may only take over when Execute reports that nothing was changed;
                    // every other outcome is final.
                    __state = new CraftState { Handled = true, Before = debugLogging.Value ? DescribeBackpack(__1) : null };
                    var outcome = HostCraft.Execute(__0, __1, __2, guest, rangeMeters.Value, preferBackpack.Value);
                    // After a fetch for a recipe that takes worn equipment, vanilla crafts in this same click.
                    if (outcome != HostCraft.Outcome.NotApplicable && outcome != HostCraft.Outcome.ToppedUp)
                    {
                        __result = outcome == HostCraft.Outcome.Committed;
                        return false;
                    }
                    __state.Handled = false;
                    return true;
                }
            }
            acting = null;
            if (!inInventory && prototype.Value && Features.On(Feature.SoloCrafting) && DirectCraft.IsSolo() &&
                RequiresIngredients() && IsWorldRecipe(__0, __2))
            {
                // Alone: fetch what the backpack lacks, then the game crafts. Refused only for want of room.
                acting = Feature.SoloCrafting;
                if (HostCraft.TopUp(0, __1, __2, 0, rangeMeters.Value, false, null, true) == HostCraft.Outcome.Rejected)
                {
                    __state = new CraftState { Handled = true };
                    __result = false;
                    return false;
                }
                acting = null;
            }
            bool canCraftDirectly = prototype.Value && inInventory && Features.On(Feature.SoloCrafting) &&
                DirectCraft.IsSolo() && RequiresIngredients() && IsSupportedRecipe(__0, __2);
            if (!canCraftDirectly && !debugLogging.Value)
                return true;
            if (canCraftDirectly)
                acting = Feature.SoloCrafting;

            __state = new CraftState { Before = debugLogging.Value ? DescribeBackpack(__1) : null };
            var plan = NearbyIngredients.Describe(__1, __2, rangeMeters.Value, preferBackpack.Value,
                true, out var backpack, out var selections, out var complete, out var backpackSufficient);
            if (debugLogging.Value)
                log.LogInfo($"Nearby ingredients for {__2?.GetId()}: {plan}.");
            if (canCraftDirectly && !backpackSufficient)
            {
                // Solo, and the recipe takes something worn: fetch the rest and let vanilla craft.
                var fetched = HostCraft.TopUp(0, __1, __2, 0, rangeMeters.Value, false, null, true);
                if (fetched == HostCraft.Outcome.ToppedUp)
                    return true;
                if (fetched == HostCraft.Outcome.Rejected)
                {
                    __state.Handled = true;
                    __result = false;
                    return false;
                }
            }
            if (!canCraftDirectly || !complete || backpackSufficient || !DirectCraft.UsesLocker(backpack, selections) ||
                !CanKeepEquipmentIntact(__1, __2, backpack, selections))
                return true;

            __state.Handled = true;
            if (!DirectCraft.HasOutputSpace(backpack, selections))
            {
                __result = false;
                ShowInventoryFull();
                return false;
            }

            __result = DirectCraft.TryCraft(__0, __2, backpack, selections, log, debugLogging.Value);
            return false;
        }
        catch (Exception error)
        {
            if (acting.HasValue)
                Features.Failed(acting.Value, "A craft from storage could not be worked out", error);
            else
                log.LogWarning($"Could not observe a craft: {error.Message}");
            return __state?.Handled != true;
        }
    }

    private static void ObserveCraftReturn(System.Reflection.MethodBase __originalMethod, PlayerMainController __1,
        GroupItem __2, bool __result, CraftState __state)
    {
        if (__state?.Before == null || !enabled.Value || !debugLogging.Value)
            return;

        try
        {
            string path = __state.Handled ? "Direct" : "Vanilla";
            log.LogInfo($"[{GetNetworkRole()}] {path} {__originalMethod.Name} recipe={__2?.GetId()} returned {__result}; " +
                $"backpack before [{__state.Before}], at return [{DescribeBackpack(__1)}].");
        }
        catch (Exception)
        {
            // Diagnostic logging must never interrupt the game method.
        }
    }

    // A recipe of this station whose result lands in the backpack.
    internal static bool IsSupportedRecipe(ActionCrafter crafter, GroupItem recipe) =>
        crafter != null && recipe != null && !recipe.GetCraftedInWorld() &&
        recipe.CanBeCraftedIn(crafter.GetCrafterIdentifier());

    // A recipe of this station whose result the game builds in the world, at the station.
    internal static bool IsWorldRecipe(ActionCrafter crafter, GroupItem recipe) =>
        crafter != null && recipe != null && recipe.GetCraftedInWorld() &&
        recipe.CanBeCraftedIn(crafter.GetCrafterIdentifier());

    // Either kind.
    internal static bool StationMakes(ActionCrafter crafter, GroupItem recipe) =>
        crafter != null && recipe != null && recipe.CanBeCraftedIn(crafter.GetCrafterIdentifier());

    // True when host co-op crafting is enabled and a station click in this session can use it.
    internal static bool HostCraftApplies() => HostCraftOn && HostCraft.AppliesToSession();

    internal static void ObserveHostRecipe(NetworkManager network, ActionCrafter station, GroupItem recipe)
    {
        if (!hostRecipeProbe.Value || recipe.GetId() != "OxygenCapsule1")
            return;
        try
        {
            HostRecipeValidation.Observe(network, station, recipe, rangeMeters.Value, preferBackpack.Value, log);
        }
        catch (Exception error)
        {
            log.LogWarning($"Host recipe probe unavailable: {error.Message}");
        }
    }

    internal static bool CanKeepEquipmentIntact(PlayerMainController player, GroupItem recipe, Inventory backpack,
        List<NearbyIngredients.Selection> selections)
    {
        if (recipe.GetEquipableType() == DataConfig.EquipableType.Null)
            return true;

        var equipped = player.GetPlayerEquipment()?.GetInventory()?.GetInsideWorldObjects();
        if (equipped == null)
            return false;
        int backpackId = backpack.GetId();
        foreach (var selection in selections)
        {
            if (selection.Inventory.GetId() == backpackId)
                continue;
            var id = selection.Item.GetGroup()?.GetId();
            for (int index = 0; index < equipped.Count; index++)
            {
                if (equipped[index]?.GetGroup()?.GetId() == id)
                    return false;
            }
        }
        return true;
    }

    // Per-recipe and per-hover diagnostics are written only with DebugLogging on. Crafts, builds, payments,
    // refusals of an actual request and every warning are always written.
    internal static bool Verbose => debugLogging != null && debugLogging.Value;

    private static bool keepKeyLogged;

    // Diagnostic, once per launch: which key the game reads to keep building or to keep the crafting
    // window open. The game has no settings entry for it.
    private static void LogKeepKey(PlayerMainController player)
    {
        try
        {
            var action = player.GetPlayerInputDispatcher()?.accessibilityKey?.action;
            string keys = action == null ? "unavailable"
                : UnityEngine.InputSystem.InputActionRebindingExtensions.GetBindingDisplayString(action,
                    (UnityEngine.InputSystem.InputBinding.DisplayStringOptions)0, null);
            log.LogInfo($"Keep-building and keep-window-open input: action={action?.name ?? "none"} keys='{keys}'.");
        }
        catch (Exception error) { log.LogInfo($"Keep-building key could not be read: {error.Message}"); }
    }

    // The game's own inventory-full text. The HUD drops any text that is not forced while a window is
    // open (BaseHudHandler keeps a menu-open flag, set from its window event), and every caller here has
    // the crafting window open, so the display is forced.
    internal static void ShowInventoryFull()
    {
        try { Managers.GetManager<BaseHudHandler>()?.DisplayCursorText("UI_InventoryFull", 2f, "", "", true); }
        catch (Exception error) { log.LogWarning($"Could not show the inventory-full message: {error.Message}"); }
    }

    internal static bool RequiresIngredients() =>
        Managers.GetManager<GameSettingsHandler>()?.GetCurrentGameSettings()?.GetFreeCraft() == false;

    private static void ShowNearbyAvailability(GroupInfosDisplayer __instance, Group __1, GroupInfosDisplayerBlocksSwitches __2)
    {
        if (!enabled.Value || !Features.On(Feature.Icons))
            return;

        try
        {
            // The co-op preview is an opt-in diagnostic that only writes to the log.
            if (CoOpRecipePreview.HasWindow)
                CoOpRecipePreview.Show(__instance, __1, __2);
        }
        catch (Exception error)
        {
            if (debugLogging.Value)
                log.LogWarning($"Could not show the co-op recipe preview: {error.Message}");
        }
        try { LightNearbyIngredients(__instance, __1, __2); }
        catch (Exception error) { Features.Failed(Feature.Icons, "Ingredient icons could not be lit", error); }
    }

    private static readonly HashSet<string> loggedLit = new(StringComparer.Ordinal);
    private static bool listHoverLogged;

    // Developer logging only, once: what the game shows for a recipe in a list that cannot craft.
    private static void LogListHover(Group group, GroupInfosDisplayerBlocksSwitches flags)
    {
        try
        {
            var windows = Managers.GetManager<WindowsHandler>();
            if (windows == null || windows.GetOpenedUi() != DataConfig.UiType.Craft)
                return;
            var window = windows.GetWindowViaUiId(DataConfig.UiType.Craft)?.TryCast<UiWindowCraft>();
            if (window == null || window.canCraft)
                return;
            listHoverLogged = true;
            log.LogInfo($"Recipe list that cannot craft: recipe={group.GetId()} showRecipe={flags.showRecipe} " +
                $"showAvailability={flags.showIngredientsAvailibility} machine list={MachineRecipes.IsBoard(window)}.");
        }
        catch (Exception) { listHoverLogged = true; }
    }

    // The vanilla panel greys each ingredient the backpack (and, where the panel asks, the equipment)
    // does not hold. Un-grey the ones a click or placement would take from nearby storage, in the bench
    // and construction panels only, and only where this mod would actually use that storage.
    private static void LightNearbyIngredients(GroupInfosDisplayer display, Group group, GroupInfosDisplayerBlocksSwitches flags)
    {
        // A guest's display is a part of its own; its failing must not stop the lighting below.
        try { GuestChannel.ClearShown(); }
        catch (Exception) { }
        if (debugLogging.Value && !listHoverLogged && group != null && flags != null)
            LogListHover(group, flags);
        if (display == null || group == null || flags == null || !flags.showRecipe || !flags.showIngredientsAvailibility ||
            !RequiresIngredients())
            return;
        var windows = Managers.GetManager<WindowsHandler>();
        var player = Managers.GetManager<PlayersManager>()?.GetActivePlayerController();
        if (windows == null || player == null)
            return;
        if (!keepKeyLogged && Verbose)
        {
            // The flag is set first and the call is guarded here, so a failure to load the input
            // system types cannot repeat or stop the lighting below.
            keepKeyLogged = true;
            try { LogKeepKey(player); }
            catch (Exception error) { log.LogInfo($"Keep-building key could not be read: {error.Message}"); }
        }

        var ui = windows.GetOpenedUi();
        Func<WorldObject, Inventory, bool> eligible = null;
        GroupItem recipe = null;
        if (ui == DataConfig.UiType.Craft)
        {
            var window = windows.GetWindowViaUiId(ui)?.TryCast<UiWindowCraft>();
            recipe = group.TryCast<GroupItem>();
            // A machine's recipe list is this window with crafting off (see MachineRecipes).
            bool board = window != null && !window.canCraft && MachineRecipes.IsBoard(window);
            if (window == null || !(board ? MachineRecipes.Makes(window.sourceCrafter, recipe)
                : window.canCraft && StationMakes(window.sourceCrafter, recipe)))
                return;
            if (prototype.Value && DirectCraft.IsSolo())
                eligible = null;
            else if (HostCraftOn && HostCraft.InSession())
                // Lit also when host crafting has stopped working: the icons still show what storage holds.
                eligible = HostCraft.IsPlainStorage;
            else
            {
                // A guest cannot see storage contents itself. The host answers per recipe.
                if (GuestCraftOn && Features.On(Feature.GuestRequests))
                    GuestChannel.ShowForGuest(display, recipe, window.sourceCrafter, player, false, board);
                return;
            }
        }
        else if (ui != DataConfig.UiType.Construction)
            return;
        else if (ConstructionFromLockers.HostSupportsBlueprint(group))
            eligible = HostCraft.IsPlainStorage;
        else if (ConstructionFromLockers.GuestSupportsBlueprint(group))
        {
            // A guest cannot see storage contents itself. The host answers per blueprint.
            if (GuestCraftOn && Features.On(Feature.GuestRequests))
                GuestChannel.ShowForGuest(display, group, null, player, true);
            return;
        }
        else if (!ConstructionFromLockers.SupportsBlueprint(group))
            return;

        NearbyIngredients.InspectRegistry(player, group, rangeMeters.Value, preferBackpack.Value, true,
            out var backpack, out var selected, out _, out bool backpackSufficient, eligible);
        if (backpack == null || backpackSufficient || !DirectCraft.UsesLocker(backpack, selected) ||
            (recipe != null && !CanKeepEquipmentIntact(player, recipe, backpack, selected)))
            return;

        var ingredients = group.GetRecipe()?.GetIngredientsGroupInRecipe();
        var icons = display._groupDisplayer;
        if (ingredients == null || icons == null)
            return;
        var fromStorage = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var selection in selected)
        {
            var id = selection.Item.GetGroup()?.GetId();
            if (id == null || selection.Inventory.GetId() == backpack.GetId())
                continue;
            fromStorage.TryGetValue(id, out int count);
            fromStorage[id] = count + 1;
        }

        // Repeat the vanilla status calls so only icons the panel left grey are touched.
        var inBackpack = backpack.ItemsContainsStatus(ingredients);
        var inEquipment = flags.showIngredientsFromEquipment
            ? player.GetPlayerEquipment()?.GetInventory()?.ItemsContainsStatus(ingredients) : null;
        int lit = 0;
        for (int index = 0; index < ingredients.Count && index < icons.Count; index++)
        {
            if ((inBackpack != null && index < inBackpack.Count && inBackpack[index]) ||
                (inEquipment != null && index < inEquipment.Count && inEquipment[index]))
                continue;
            var id = ingredients[index]?.GetId();
            if (id == null || !fromStorage.TryGetValue(id, out int left) || left == 0 || icons[index] == null)
                continue;
            fromStorage[id] = left - 1;
            icons[index].SetGreyedStatus(false);
            lit++;
        }

        // One line per distinct result, so a repeated hover does not flood the log.
        if (debugLogging.Value && lit > 0 && loggedLit.Add($"{ui}:{group.GetId()}:{lit}/{ingredients.Count}"))
            log.LogInfo($"Lit {lit} of {ingredients.Count} ingredient icons for {group.GetId()} from nearby storage ({ui}).");
    }

    private static string DescribeBackpack(PlayerMainController player)
    {
        try
        {
            var inventory = player?.GetPlayerBackpack()?.GetInventory();
            var items = inventory?.GetInsideWorldObjects();
            if (items == null)
                return "unavailable";

            var counts = new SortedDictionary<string, int>(StringComparer.Ordinal);
            for (int index = 0; index < items.Count; index++)
            {
                var id = items[index]?.GetGroup()?.GetId() ?? "unknown";
                counts.TryGetValue(id, out int count);
                counts[id] = count + 1;
            }

            return $"{items.Count}/{inventory.GetSize()} slots; {string.Join(", ", counts)}";
        }
        catch (Exception error)
        {
            return $"unavailable ({error.GetType().Name})";
        }
    }

    private static void LogVanillaResult(System.Reflection.MethodBase __originalMethod, bool __result)
    {
        try
        {
            if (enabled.Value && debugLogging.Value)
                log.LogInfo($"[{GetNetworkRole()}] Vanilla {__originalMethod.DeclaringType?.Name}.{__originalMethod.Name} returned {__result}.");
        }
        catch (Exception)
        {
            // Diagnostic logging must never interrupt the game method.
        }
    }

    private static void LogConstructionCallback(UnityEngine.GameObject __0)
    {
        try
        {
            if (enabled.Value && debugLogging.Value)
                log.LogInfo($"[{GetNetworkRole()}] Vanilla PlayerBuilder.OnConstructed returned (object present: {__0 != null}).");
        }
        catch (Exception)
        {
            // Diagnostic logging must never interrupt the game method.
        }
    }

    private static string GetNetworkRole()
    {
        var network = NetworkManager.Singleton;
        if (network == null || !network.IsListening)
            return "no active Netcode session";
        if (network.IsHost)
            return "host";
        if (network.IsServer)
            return "server";
        return network.IsClient ? "client" : "unknown Netcode role";
    }

    private static void LogOpenedInventory(Inventory __0, WorldObject __1)
    {
        if (!enabled.Value || !debugLogging.Value || __0 == null || __1 == null)
            return;

        try
        {
            var player = Managers.GetManager<PlayersManager>()?.GetActivePlayerController();
            var planet = Managers.GetManager<PlanetLoader>()?.GetCurrentPlanetData();
            var worldObjects = Managers.GetManager<WorldObjectsHandler>()?.GetConstructedWorldObjects();
            var group = __1.GetGroup();
            if (group == null)
                return;

            float? distance = player == null ? null : (__1.GetPosition() - player.transform.position).magnitude;
            var withinRange = distance.HasValue && distance.Value <= rangeMeters.Value;
            var samePlanet = planet != null && planet.GetPlanetHash() == __1.GetPlanetHash();
            var isConstructed = worldObjects != null && worldObjects.Contains(__1);
            log.LogInfo($"[{GetNetworkRole()}] Opened group={group.GetId()}, inventory={__0.GetId()}, constructed={isConstructed}, " +
                $"placed={__1.GetIsPlaced()}, linkedInventoryMatches={__1.GetLinkedInventoryId() == __0.GetId()}, " +
                $"slots={__0.GetInsideWorldObjects()?.Count}/{__0.GetSize()}, " +
                $"samePlanet={samePlanet}, distanceMeters={distance?.ToString("F1") ?? "unknown"}, withinRange={withinRange}, " +
                $"worldObject={__1.GetId()}, countsAsStorage={NearbyIngredients.IsStorageBlueprint(group)}.");
            // Every constructed object that claims this inventory, as the ingredient plan would see it. More
            // than one, or a distance unlike the one above, explains a plan that measures storage oddly.
            if (worldObjects != null && player != null)
            {
                var claims = new List<string>();
                foreach (var other in worldObjects)
                    if (other != null && other.GetLinkedInventoryId() == __0.GetId())
                        claims.Add($"{other.GetId()}/{other.GetGroup()?.GetId()} placed={other.GetIsPlaced()} " +
                            $"at {(other.GetPosition() - player.transform.position).magnitude:F1} m");
                log.LogInfo($"[{GetNetworkRole()}] Inventory {__0.GetId()} is linked from: [{string.Join("; ", claims)}]");
            }
            // Slot order with origin, for tests that need a specific item. A star marks a world-origin ID.
            var contents = __0.GetInsideWorldObjects();
            var slots = new List<string>();
            for (int index = 0; contents != null && index < contents.Count; index++)
            {
                var item = contents[index];
                int id = item?.GetId() ?? 0;
                slots.Add($"{index + 1}:{item?.GetGroup()?.GetId()}/{id}{(WorldObjectsIdHandler.IsWorldObjectFromScene(id) ? "*" : "")}");
            }
            log.LogInfo($"[{GetNetworkRole()}] Slot order inventory={__0.GetId()}: [{string.Join(", ", slots)}]");
        }
        catch (Exception error)
        {
            log.LogWarning($"Could not inspect opened inventory: {error.Message}");
        }
    }
}
