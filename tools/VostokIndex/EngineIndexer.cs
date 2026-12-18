using Mono.Cecil;

namespace VostokIndex;

public static class EngineIndexer
{
    private static readonly string[] EngineAssemblies =
    [
        "Barotrauma.dll",
        "DedicatedServer.dll",
        "BarotraumaCore.dll",
        "Farseer.NetStandard.dll",
        "Lidgren.NetStandard.dll",
        "MonoGame.Framework.Windows.NetStandard.dll"
    ];

    public static List<EngineMemberEntry> IndexEngine(string gamePath)
    {
        var list = new List<EngineMemberEntry>(120_000);
        foreach (var dllName in EngineAssemblies)
        {
            var full = Path.Combine(gamePath, dllName);
            if (!File.Exists(full)) continue;
            var asmTag = Path.GetFileNameWithoutExtension(dllName);

            using var asm = AssemblyDefinition.ReadAssembly(full, new ReaderParameters { ReadingMode = ReadingMode.Deferred });
            foreach (var type in EnumerateAllTypes(asm.MainModule.Types))
            {
                if (type.Name.StartsWith("<", StringComparison.Ordinal)) continue;
                var typeFqn = type.FullName.Replace('/', '.');
                var typeAccess = type.IsPublic || type.IsNestedPublic ? "public" : "internal/private";
                var baseName = type.BaseType is null ? "" : $" : {ShortType(type.BaseType.Name)}";
                var kind = type.IsInterface ? "interface" : type.IsEnum ? "enum" : type.IsValueType ? "struct" : "class";
                list.Add(new EngineMemberEntry(asmTag, typeFqn, type.Name, kind, typeAccess, $"{typeAccess} {kind} {type.Name}{baseName}"));

                foreach (var m in type.Methods)
                {
                    if (m.IsCompilerControlled || m.Name.StartsWith("<", StringComparison.Ordinal)) continue;
                    if (m.IsSpecialName && (m.Name.StartsWith("get_", StringComparison.Ordinal) || m.Name.StartsWith("set_", StringComparison.Ordinal) || m.Name.StartsWith("add_", StringComparison.Ordinal) || m.Name.StartsWith("remove_", StringComparison.Ordinal)))
                        continue;
                    var acc = m.IsPublic ? "public" : m.IsFamily ? "protected" : m.IsAssembly ? "internal" : "private";
                    var stat = m.IsStatic ? "static " : "";
                    var pars = string.Join(", ", m.Parameters.Select(p => $"{ShortType(p.ParameterType.Name)} {p.Name}"));
                    var sig = $"{acc} {stat}{ShortType(m.ReturnType.Name)} {m.Name}({pars})";
                    list.Add(new EngineMemberEntry(asmTag, typeFqn, m.Name, m.IsConstructor ? "ctor" : "method", acc, sig));
                }

                foreach (var p in type.Properties)
                {
                    var acc = (p.GetMethod?.IsPublic == true || p.SetMethod?.IsPublic == true) ? "public" : "nonpublic";
                    var accKinds = (p.GetMethod != null ? "get;" : "") + (p.SetMethod != null ? " set;" : "");
                    list.Add(new EngineMemberEntry(asmTag, typeFqn, p.Name, "prop", acc, $"{acc} {ShortType(p.PropertyType.Name)} {p.Name} {{ {accKinds.Trim()} }}"));
                }

                foreach (var f in type.Fields)
                {
                    if (f.Name.StartsWith("<", StringComparison.Ordinal)) continue;
                    var acc = f.IsPublic ? "public" : f.IsFamily ? "protected" : f.IsAssembly ? "internal" : "private";
                    var stat = f.IsStatic ? "static " : "";
                    list.Add(new EngineMemberEntry(asmTag, typeFqn, f.Name, "field", acc, $"{acc} {stat}{ShortType(f.FieldType.Name)} {f.Name}"));
                }
            }
        }
        return list;
    }

    public static (int checkedCount, List<string> unresolved) VerifyHarmonyAgainstEngine(
        IEnumerable<HarmonyHookEntry> hooks,
        IEnumerable<EngineMemberEntry> engineMembers)
    {
        var typeIndex = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var shortNameToFqns = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var em in engineMembers)
        {
            if (!typeIndex.TryGetValue(em.TypeFqn, out var set))
            {
                set = new HashSet<string>(StringComparer.Ordinal);
                typeIndex[em.TypeFqn] = set;
                var shortName = em.TypeFqn.Contains('.') ? em.TypeFqn[(em.TypeFqn.LastIndexOf('.') + 1)..] : em.TypeFqn;
                if (!shortNameToFqns.TryGetValue(shortName, out var list))
                {
                    list = new List<string>();
                    shortNameToFqns[shortName] = list;
                }
                list.Add(em.TypeFqn);
            }
            set.Add(em.MemberName);
        }

        int checkedCount = 0;
        var unresolved = new List<string>();

        foreach (var h in hooks)
        {
            if (h.PatchKind == "ImperativePatch" || h.TargetType is "(unknown)" or "(manual)") continue;
            if (h.TargetMethod is "(ctor/unknown)" || string.IsNullOrWhiteSpace(h.TargetMethod)) continue;

            checkedCount++;
            var cleanType = h.TargetType.Trim();
            List<string>? candidateFqns = null;
            if (typeIndex.ContainsKey(cleanType))
                candidateFqns = [cleanType];
            else if (shortNameToFqns.TryGetValue(cleanType, out var matches))
                candidateFqns = matches;
            else
            {
                var tail = cleanType.Contains('.') ? cleanType[(cleanType.LastIndexOf('.') + 1)..] : cleanType;
                if (shortNameToFqns.TryGetValue(tail, out var tailMatches))
                    candidateFqns = tailMatches;
            }

            if (candidateFqns == null)
            {
                // Might be a mod-internal type (skip if starts with Vostok)
                if (!cleanType.StartsWith("Vostok", StringComparison.OrdinalIgnoreCase))
                    unresolved.Add($"[TYPE-NOT-FOUND] {h.File}:{h.Line} -> {h.TargetType}.{h.TargetMethod} ({h.PatchKind})");
                continue;
            }

            var methodFound = candidateFqns.Any(fqn =>
                typeIndex[fqn].Contains(h.TargetMethod)
                || typeIndex[fqn].Contains($"get_{h.TargetMethod}")
                || typeIndex[fqn].Contains($"set_{h.TargetMethod}"));

            if (!methodFound)
            {
                unresolved.Add($"[MEMBER-NOT-FOUND] {h.File}:{h.Line} -> {h.TargetType}.{h.TargetMethod} ({h.PatchKind})");
            }
        }

        return (checkedCount, unresolved);
    }

    private static IEnumerable<TypeDefinition> EnumerateAllTypes(IEnumerable<TypeDefinition> types)
    {
        foreach (var t in types)
        {
            yield return t;
            if (t.HasNestedTypes)
            {
                foreach (var n in EnumerateAllTypes(t.NestedTypes))
                    yield return n;
            }
        }
    }

    private static string ShortType(string name) => name switch
    {
        "Void" => "void",
        "Single" => "float",
        "Double" => "double",
        "Int32" => "int",
        "Int64" => "long",
        "UInt32" => "uint",
        "Boolean" => "bool",
        "String" => "string",
        "Object" => "object",
        "Byte" => "byte",
        _ => name
    };
}
