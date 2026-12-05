using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Reflection.PortableExecutable;
using BepInEx.Logging;
using SpaceCraft;
using Unity.Netcode;

namespace CraftFromStorageXbox;

// What the mod does at start-up to notice that the game has been updated under it. The mod always
// runs, on any game build; what cannot work is left out and the rest is installed.
//
// 1. Compatibility.Verify finds the mod's own methods that cannot run because a game type, method or
//    field they use is gone or has changed. Each part of the mod (see Feature) is switched off if
//    anything it can reach is among them. Nothing is installed only if the start-up code itself is hit.
// 2. The named values of game enums compiled into the mod must still have their numbers.
// 3. The game build is logged and compared with the builds this version of the mod was run against.
//    An unlisted build is only noted in the log.
//
// None of this can see a change in what a game method does while its signature stays the same. For
// that, each part counts its own failures while the game runs and switches itself off (see Features).
internal static class UpdateGuard
{
    // Game builds this version of the mod has been run against in game, as the start-up line
    // "Game build ..." prints them. Add a build here only after testing on it.
    private static readonly string[] TestedGameBuilds =
    {
        // Xbox PC Game Pass, tested December 5, 2026: solo, co-op with one guest, host far from the base.
        "2.103/6AD11B5F",
    };

    // The game's handler that puts the next ghost up after a build when the keep-building key is held.
    // Its name is generated from its signature and position, so it is looked up, not compiled in.
    private const string RestartGhostPrefix = "Method_Private_Void_Boolean_PDM_";
    private static MethodInfo restartGhost;

    // False when nothing can be installed. Check must not name a game type itself: it has to be able
    // to run when one is missing.
    internal static bool Check(Assembly mod, ManualLogSource log)
    {
        Compatibility.Report report;
        try { report = Compatibility.Verify(mod); }
        catch (Exception error)
        {
            log.LogError($"The compatibility check could not run ({error.GetType().Name}: {error.Message}). " +
                "Nothing is installed; the game runs unmodified.");
            return false;
        }

        if (report.Ok)
            log.LogInfo($"Compatibility check passed: {report.References} references resolved, {report.Methods} methods compiled, " +
                $"{report.Unchecked} left to the compile step, {report.Milliseconds:F0} ms ({report.ResolveMilliseconds:F0} ms resolving).");
        else
        {
            log.LogWarning("This version of the game no longer has everything this version of the mod uses. " +
                "The parts of the mod that need what is missing are left out; look for an updated mod.");
            const int shown = 25;
            for (int index = 0; index < report.Problems.Count && index < shown; index++)
                log.LogWarning($"  {report.Problems[index]}");
            if (report.Problems.Count > shown)
                log.LogWarning($"  and {report.Problems.Count - shown} more.");
        }

        try
        {
            if (!SortOut(report, log))
                return false;
        }
        catch (Exception error)
        {
            log.LogError($"The parts of the mod could not be checked ({error.GetType().Name}: {error.Message}). " +
                "Nothing is installed; the game runs unmodified.");
            return false;
        }

        try { CheckNamedValues(log); }
        catch (Exception error)
        {
            log.LogError($"The game constants could not be checked ({error.GetType().Name}: {error.Message}). " +
                "Nothing is installed; the game runs unmodified.");
            return false;
        }
        if (!constantsUsable)
            return false;

        try { FindRestartGhost(log); }
        catch (Exception error) { log.LogWarning($"Keep-building after a storage-paid build is unavailable: {error.Message}"); }

        string build;
        try { build = GameBuild(); }
        catch (Exception error)
        {
            build = null;
            log.LogWarning($"The game build could not be read: {error.Message}");
        }
        if (build != null && Array.IndexOf(TestedGameBuilds, build) >= 0)
            log.LogInfo($"Game build {build}: tested with this version of the mod.");
        else
            log.LogInfo($"Game build {build ?? "unknown"} is not one this version of the mod was tested with (tested: " +
                $"{(TestedGameBuilds.Length == 0 ? "none recorded" : string.Join(", ", TestedGameBuilds))}). The mod runs; " +
                "a part that fails switches itself off and says so here.");
        return true;
    }

    // Switches off every part that can reach a method that cannot run. False when the start-up code
    // itself cannot run.
    private static bool SortOut(Compatibility.Report report, ManualLogSource log)
    {
        bool startable = PartMap.Evaluate(report, typeof(UpdateGuard).Assembly,
            missing => log.LogError($"Internal: the start-up check looked for {missing}, which does not exist. Report this."),
            (part, broken) => Features.SwitchOff(part, $"this version of the game no longer has something it needs ({broken} cannot run)"));
        if (!startable)
            log.LogError("The mod's start-up code cannot run on this version of the game. Nothing is installed; " +
                "the game runs unmodified. Look for an updated mod.");
        return startable;
    }

    private static bool constantsUsable = true;

    // An enum value is compiled into the mod as a number. If the game renumbers the enum, the number
    // would silently mean something else.
    private static void CheckNamedValues(ManualLogSource log)
    {
        // The netcode stage is only used by the co-op parts.
        if (!Named(NetworkBehaviour.__RpcExecStage.Send, nameof(NetworkBehaviour.__RpcExecStage.Send), log) |
            !Named(NetworkBehaviour.__RpcExecStage.Execute, nameof(NetworkBehaviour.__RpcExecStage.Execute), log))
        {
            Features.SwitchOff(Feature.CoOpCrafting, "the game's network message stages have been renumbered");
            Features.SwitchOff(Feature.GuestRequests, "the game's network message stages have been renumbered");
        }
        // Which window is open decides everything else.
        if (!Named(DataConfig.UiType.Craft, nameof(DataConfig.UiType.Craft), log) |
            !Named(DataConfig.UiType.Construction, nameof(DataConfig.UiType.Construction), log) |
            !Named(DataConfig.EquipableType.Null, nameof(DataConfig.EquipableType.Null), log))
        {
            constantsUsable = false;
            log.LogError("The game's window or equipment types have been renumbered. Nothing is installed; " +
                "the game runs unmodified. Look for an updated mod.");
        }
    }

    // Compared by number, not by the name the number prints as: an enum may give one number several
    // names (the netcode stage enum keeps None and Server beside Send and Execute).
    private static bool Named(Enum value, string name, ManualLogSource log)
    {
        var type = value.GetType();
        long compiled = Convert.ToInt64(value);
        if (!Enum.IsDefined(type, name))
        {
            log.LogWarning($"{type.FullName}.{name} no longer exists (it was {compiled}).");
            return false;
        }
        long now = Convert.ToInt64(Enum.Parse(type, name));
        if (now == compiled)
            return true;
        log.LogWarning($"{type.FullName}.{name} was {compiled} and is now {now}.");
        return false;
    }

    private static void FindRestartGhost(ManualLogSource log)
    {
        const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly;
        var found = new List<MethodInfo>();
        foreach (var method in typeof(PlayerBuilder).GetMethods(all))
        {
            var parameters = method.GetParameters();
            if (method.Name.StartsWith(RestartGhostPrefix, StringComparison.Ordinal) && method.ReturnType == typeof(void) &&
                parameters.Length == 1 && parameters[0].ParameterType == typeof(bool))
                found.Add(method);
        }
        // More than one candidate means the game gained or lost such a handler and the names may have moved.
        if (found.Count == 1)
            restartGhost = found[0];
        else
            log.LogWarning($"Keep-building after a storage-paid build is off: expected one PlayerBuilder handler named " +
                $"{RestartGhostPrefix}N and found {found.Count}. Building from storage still works; the next ghost has to be picked by hand.");
    }

    // After a build the mod paid for: lets the game put the next ghost up if the keep-building key is held.
    internal static void RestartGhost(PlayerBuilder builder, bool paid)
    {
        if (builder == null || restartGhost == null)
            return;
        try { restartGhost.Invoke(builder, new object[] { paid }); }
        catch (TargetInvocationException error) when (error.InnerException != null) { throw error.InnerException; }
    }

    // The game's own version text and the link time of its native binary, which differs for every build.
    private static string GameBuild()
    {
        string version = UnityEngine.Application.version;
        string stamp = "unknown";
        try
        {
            string path = Path.Combine(BepInEx.Paths.GameRootPath, "GameAssembly.dll");
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var image = new PEReader(stream);
            stamp = ((uint)image.PEHeaders.CoffHeader.TimeDateStamp).ToString("X8");
        }
        catch (Exception) { }
        return $"{version}/{stamp}";
    }
}
