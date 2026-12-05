using System;
using System.Collections.Generic;
using System.Reflection;

namespace CraftFromStorageXbox;

// The parts of the mod that can stop working on their own. A part that fails is switched off until the
// game is restarted and the ordinary game takes over there; the other parts keep running.
internal enum Feature
{
    // Lighting the ingredient icons that storage would supply, in the crafting and construction panels.
    Icons,
    // Crafting from storage when playing alone.
    SoloCrafting,
    // The host's inventory work in a co-op game: its own crafts, crafts and fetches for guests, and
    // paying for builds. HostCraft's own halt covers failures while it runs; this covers the rest.
    CoOpCrafting,
    // A guest's questions and requests to the host.
    GuestRequests,
    // Building from storage, alone or in a co-op game.
    Construction,
    // Lighting the ingredient icons that storage would supply in the recipes pinned to the HUD.
    PinnedIcons,
    // A click in the recipe list of a machine that is filled, not crafted at, such as the incubator:
    // the ingredients are put into the machine and it is started.
    MachineRecipes,
}

// Which methods each part of the mod consists of, for deciding at start-up which parts can run.
//
// A part has methods of its own, which must themselves compile, and methods it starts from, from which
// every call within the mod is followed (Compatibility.FirstBrokenReachable). The icons are checked
// narrowly on purpose: they are display only, so they are left running unless their own code or the
// storage search is hit, and whatever else goes wrong in them is caught while the game runs.
//
// Types and methods are named by text, and no game type is used, so that checks kept outside this
// repository can run this against the built mod and a changed set of game assemblies.
internal static class PartMap
{
    private const string Space = "CraftFromStorageXbox.";

    // Calls switchOff for every part that cannot run. Returns false when the start-up code itself
    // cannot run, in which case nothing can be installed. problem receives a name this table uses
    // that the mod no longer has, which is a mistake in the table.
    internal static bool Evaluate(Compatibility.Report report, Assembly mod, Action<string> problem,
        Action<Feature, string> switchOff)
    {
        List<MethodBase> Named(string type, params string[] names)
        {
            var found = Compatibility.MethodsOf(Find(mod, type), names);
            foreach (string name in names)
            {
                if (!found.Exists(method => method.Name == name))
                    problem($"{type}.{name}");
            }
            return found;
        }
        List<MethodBase> AllExcept(string type, params string[] names)
        {
            var found = Compatibility.MethodsOf(Find(mod, type));
            foreach (string name in names)
            {
                if (found.RemoveAll(method => method.Name == name) == 0)
                    problem($"{type}.{name}");
            }
            return found;
        }

        // Looked up whether or not anything is broken, so that a renamed method is noticed in testing.
        var frame = Named("Plugin", "Load", "Start", "Unload", "InstallPart");
        var craftHook = Named("Plugin", "ObserveCraftStart", "ObserveCraftReturn");
        // The co-op branches of building ask whether the host's part or the guest's part is still running
        // before they call into it, so building alone does not depend on either.
        var none = Array.Empty<string>();
        var coOpTypes = new[] { "HostCraft", "GuestChannel" };
        var parts = new (Feature Part, List<MethodBase> Own, List<MethodBase> From, string[] StopAt)[]
        {
            (Feature.Icons,
                Named("Plugin", "ShowNearbyAvailability", "LightNearbyIngredients"),
                Named("NearbyIngredients", "InspectRegistry"), none),
            (Feature.SoloCrafting, craftHook,
                Join(Named("DirectCraft", "TryCraft", "HasOutputSpace", "UsesLocker", "IsSolo"),
                    Named("HostCraft", "TopUp"),
                    Named("NearbyIngredients", "Describe"),
                    Named("Plugin", "CanKeepEquipmentIntact", "IsSupportedRecipe", "IsWorldRecipe", "RequiresIngredients")), none),
            (Feature.CoOpCrafting, Join(craftHook, Named("GuestChannel", "HostReceive")),
                Named("HostCraft", "Execute", "ServeGuest", "ServeGuestBuild", "PayBuild", "CanPayBuild",
                    "IsLocalHostCraft", "BeginClick", "EndClick", "AppliesToSession"), none),
            (Feature.GuestRequests, craftHook,
                AllExcept("GuestChannel", "HostReceive", "CountServed", "Install", "RequestLoad", "LoadAnswered", "RequestPut"), none),
            (Feature.Construction, new List<MethodBase>(),
                AllExcept("ConstructionFromLockers", "Install"), coOpTypes),
            // Display only, like the icons: its own code and the storage search.
            (Feature.PinnedIcons, AllExcept("PinnedRecipes", "Install"),
                Named("NearbyIngredients", "InspectRegistry"), none),
            // The click itself, what the host does for it, and what a guest sends and hears back.
            (Feature.MachineRecipes, AllExcept("MachineRecipes", "Install"),
                Join(Named("HostCraft", "LoadMachine", "ServeGuestLoad", "PutInMachine", "ServeGuestPut"),
                    Named("GuestChannel", "RequestLoad", "LoadAnswered", "RequestPut")), none),
        };

        foreach (var method in frame)
        {
            if (report.Broken.Contains(method))
                return false;
        }
        foreach (var (part, own, from, stopAt) in parts)
        {
            string broken = null;
            foreach (var method in own)
            {
                if (report.Broken.Contains(method))
                    broken ??= $"{method.DeclaringType?.Name}.{method.Name}";
            }
            broken ??= Compatibility.FirstBrokenReachable(report, from,
                stopAt.Length == 0 ? null : method => Array.IndexOf(stopAt, Outermost(method)) >= 0);
            if (broken != null)
                switchOff(part, broken);
        }
        return true;
    }

    // The name of the top-level type a method belongs to, through any nested and compiler-made types.
    private static string Outermost(MethodBase method)
    {
        var type = method.DeclaringType;
        while (type?.DeclaringType != null)
            type = type.DeclaringType;
        return type?.Name;
    }

    private static Type Find(Assembly mod, string type) =>
        mod.GetType(Space + type, false) ?? throw new TypeLoadException($"The mod has no type {type}.");

    private static List<MethodBase> Join(params List<MethodBase>[] lists)
    {
        var all = new List<MethodBase>();
        foreach (var list in lists)
            all.AddRange(list);
        return all;
    }
}
