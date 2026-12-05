using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.CompilerServices;

namespace CraftFromStorageXbox;

// Finds out at start-up whether this assembly still fits the assemblies it was compiled against, and
// which of its own methods are affected when it does not.
//
// The game's managed assemblies are regenerated from the game binary after every game update. A type,
// method or field this mod uses may then be gone or have a different signature. Without this check that
// shows only when the code using it first runs, which can be half-way through a craft.
//
// No game, Unity or BepInEx type is used here, so that this file can be compiled on its own and run
// against assemblies made to mismatch. Those checks are kept outside this repository.
internal static class Compatibility
{
    internal sealed class Report
    {
        internal int References, Unchecked, Methods;
        internal double Milliseconds, ResolveMilliseconds;
        internal readonly List<string> Problems = new();
        // Methods of this assembly that cannot be compiled, and types of it that cannot be loaded.
        internal readonly HashSet<MethodBase> Broken = new();
        internal readonly HashSet<Type> BrokenTypes = new();
        internal bool Ok => Problems.Count == 0;
    }

    internal static Report Verify(Assembly assembly)
    {
        var report = new Report();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var seen = new HashSet<string>();
        void Problem(string text)
        {
            if (seen.Add(text))
                report.Problems.Add(text);
        }

        try { ResolveReferences(assembly, report, Problem); }
        catch (Exception error) { Problem($"references could not be read: {error.GetType().Name}: {error.Message}"); }
        report.ResolveMilliseconds = watch.Elapsed.TotalMilliseconds;
        try { CompileMethods(assembly, report, Problem); }
        catch (Exception error) { Problem($"methods could not be compiled: {error.GetType().Name}: {error.Message}"); }
        report.Milliseconds = watch.Elapsed.TotalMilliseconds;
        return report;
    }

    // Every type and member of another assembly that this one names, resolved the way the runtime will.
    private static void ResolveReferences(Assembly assembly, Report report, Action<string> problem)
    {
        string path = assembly.Location;
        if (string.IsNullOrEmpty(path))
        {
            report.Unchecked++;
            return;
        }
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var image = new PEReader(stream);
        var metadata = image.GetMetadataReader();
        var module = assembly.ManifestModule;

        foreach (var handle in metadata.TypeReferences)
        {
            var reference = metadata.GetTypeReference(handle);
            string name = TypeName(metadata, reference);
            Resolve(() => module.ResolveType(MetadataTokens.GetToken(handle)), $"type {name}", false, report, problem);
        }
        foreach (var handle in metadata.MemberReferences)
        {
            var reference = metadata.GetMemberReference(handle);
            string owner = reference.Parent.Kind == HandleKind.TypeReference
                ? TypeName(metadata, metadata.GetTypeReference((TypeReferenceHandle)reference.Parent))
                : "(generic or local type)";
            bool field = reference.GetKind() == MemberReferenceKind.Field;
            string name = $"{(field ? "field" : "method")} {owner}.{metadata.GetString(reference.Name)}";
            // The runtime reports a field it cannot find on an ordinary type as a bad token.
            bool badTokenMeansMissing = field && reference.Parent.Kind == HandleKind.TypeReference;
            Resolve(() => module.ResolveMember(MetadataTokens.GetToken(handle)), name, badTokenMeansMissing, report, problem);
        }
    }

    private static string TypeName(MetadataReader metadata, TypeReference reference)
    {
        string space = metadata.GetString(reference.Namespace);
        string name = metadata.GetString(reference.Name);
        if (reference.ResolutionScope.Kind == HandleKind.TypeReference)
            return TypeName(metadata, metadata.GetTypeReference((TypeReferenceHandle)reference.ResolutionScope)) + "+" + name;
        return string.IsNullOrEmpty(space) ? name : space + "." + name;
    }

    private static void Resolve(Func<object> resolve, string name, bool badTokenMeansMissing, Report report,
        Action<string> problem)
    {
        try
        {
            if (resolve() == null)
                problem($"missing {name}");
            report.References++;
        }
        catch (Exception error) when (IsMissing(error) || (badTokenMeansMissing && error is ArgumentException))
        {
            report.References++;
            problem($"missing {name}");
        }
        // A reference that needs the generic arguments of the method using it cannot be resolved on its
        // own. Compiling the methods covers those.
        catch (Exception) { report.Unchecked++; }
    }

    private static bool IsMissing(Exception error) =>
        error is MissingMemberException || error is TypeLoadException || error is FileNotFoundException ||
        error is FileLoadException || error is BadImageFormatException;

    private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static |
        BindingFlags.Instance | BindingFlags.DeclaredOnly;

    // Compiles every method now. A method that cannot be compiled later would fail at its first call.
    private static void CompileMethods(Assembly assembly, Report report, Action<string> problem)
    {
        Type[] types;
        try { types = assembly.GetTypes(); }
        catch (ReflectionTypeLoadException error)
        {
            foreach (var inner in error.LoaderExceptions)
            {
                if (inner != null)
                    problem($"type could not be loaded: {inner.Message}");
            }
            types = Array.FindAll(error.Types, type => type != null);
        }

        foreach (var type in types)
        {
            if (type.ContainsGenericParameters)
                continue;
            var methods = new List<MethodBase>();
            try
            {
                methods.AddRange(type.GetMethods(All));
                methods.AddRange(type.GetConstructors(All));
            }
            catch (Exception error) when (IsMissing(error))
            {
                report.BrokenTypes.Add(type);
                problem($"{type.FullName}: {error.Message}");
                continue;
            }
            foreach (var method in methods)
            {
                if (method.IsAbstract || method.ContainsGenericParameters)
                    continue;
                try
                {
                    if (method.GetMethodBody() == null)
                        continue;
                    RuntimeHelpers.PrepareMethod(method.MethodHandle);
                    report.Methods++;
                }
                catch (Exception error)
                {
                    report.Broken.Add(method);
                    problem($"{type.FullName}.{method.Name} cannot run: {error.GetType().Name}: {error.Message}");
                }
            }
        }
    }

    // The methods of a type and of the types nested in it, such as the classes the compiler makes for
    // lambdas. With names, only the type's own methods of those names.
    internal static List<MethodBase> MethodsOf(Type type, params string[] names)
    {
        var found = new List<MethodBase>();
        foreach (var method in type.GetMethods(All))
        {
            if (names.Length == 0 || Array.IndexOf(names, method.Name) >= 0)
                found.Add(method);
        }
        if (names.Length == 0)
        {
            found.AddRange(type.GetConstructors(All));
            foreach (var nested in type.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
                found.AddRange(MethodsOf(nested));
        }
        return found;
    }

    // Follows calls within the assembly from the given methods and returns the first one found that
    // cannot run, or null. Everything a part of the mod may end up calling is covered that way, so a
    // part is only started when all of it can run.
    // stopAt: methods that are not followed. They belong to another part, which is checked on its own
    // and asked whether it is still running before it is called.
    internal static string FirstBrokenReachable(Report report, IEnumerable<MethodBase> roots,
        Func<MethodBase, bool> stopAt = null)
    {
        if (report.Broken.Count == 0 && report.BrokenTypes.Count == 0)
            return null;
        var seen = new HashSet<MethodBase>();
        var queue = new Queue<MethodBase>();
        foreach (var root in roots)
        {
            if (root != null && seen.Add(root))
                queue.Enqueue(root);
        }
        while (queue.Count > 0)
        {
            var method = queue.Dequeue();
            if (report.Broken.Contains(method))
                return $"{method.DeclaringType?.FullName}.{method.Name}";
            if (method.DeclaringType != null && report.BrokenTypes.Contains(method.DeclaringType))
                return method.DeclaringType.FullName;
            foreach (var called in Calls(method))
            {
                if (seen.Add(called) && (stopAt == null || !stopAt(called)))
                    queue.Enqueue(called);
            }
        }
        return null;
    }

    private static Dictionary<short, OpCode> opcodes;

    // The methods of the same assembly that a method calls, takes the address of or constructs, plus the
    // static constructor of every type of the assembly it touches.
    private static List<MethodBase> Calls(MethodBase method)
    {
        var calls = new List<MethodBase>();
        byte[] code;
        try { code = method.GetMethodBody()?.GetILAsByteArray(); }
        catch (Exception) { return calls; }
        if (code == null)
            return calls;
        if (opcodes == null)
        {
            opcodes = new Dictionary<short, OpCode>();
            foreach (var field in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
            {
                if (field.GetValue(null) is OpCode opcode)
                    opcodes[opcode.Value] = opcode;
            }
        }

        var module = method.Module;
        Type[] typeArguments = null, methodArguments = null;
        try
        {
            if (method.DeclaringType != null && method.DeclaringType.IsGenericType)
                typeArguments = method.DeclaringType.GetGenericArguments();
            if (method.IsGenericMethod)
                methodArguments = method.GetGenericArguments();
        }
        catch (Exception) { }

        void Add(MemberInfo member)
        {
            if (member == null || member.Module != module)
                return;
            if (member is MethodBase target)
                calls.Add(target);
            var owner = member as Type ?? member.DeclaringType;
            var initializer = owner?.TypeInitializer;
            if (initializer != null)
                calls.Add(initializer);
        }

        int position = 0;
        while (position < code.Length)
        {
            short value = code[position++];
            if (value == 0xFE && position < code.Length)
                value = unchecked((short)(0xFE00 | code[position++]));
            if (!opcodes.TryGetValue(value, out var opcode))
                break;
            switch (opcode.OperandType)
            {
                case OperandType.InlineMethod:
                case OperandType.InlineField:
                case OperandType.InlineType:
                case OperandType.InlineTok:
                    if (position + 4 <= code.Length)
                    {
                        try { Add(module.ResolveMember(BitConverter.ToInt32(code, position), typeArguments, methodArguments)); }
                        catch (Exception) { }
                    }
                    position += 4;
                    break;
                case OperandType.InlineNone:
                    break;
                case OperandType.ShortInlineBrTarget:
                case OperandType.ShortInlineI:
                case OperandType.ShortInlineVar:
                    position += 1;
                    break;
                case OperandType.InlineVar:
                    position += 2;
                    break;
                case OperandType.InlineI8:
                case OperandType.InlineR:
                    position += 8;
                    break;
                case OperandType.InlineSwitch:
                    if (position + 4 > code.Length)
                        return calls;
                    position += 4 + 4 * BitConverter.ToInt32(code, position);
                    break;
                default:
                    // InlineBrTarget, InlineI, InlineSig, InlineString, ShortInlineR.
                    position += 4;
                    break;
            }
        }
        return calls;
    }
}
