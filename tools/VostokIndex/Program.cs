using System.Diagnostics;

namespace VostokIndex;

internal static class Program
{
    private const string DefaultIndexDir = @"D:\_AgentArtifacts\runs\vostok_cache\index";
    private const string DefaultGamePath = @"C:\Steam\steamapps\common\Barotrauma";

    public static int Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help")
        {
            PrintUsage();
            return 0;
        }

        var cmd = args[0].ToLowerInvariant();
        var sw = Stopwatch.StartNew();

        try
        {
            return cmd switch
            {
                "build" => RunBuild(args[1..], sw),
                "find" => RunFind(args[1..]),
                "outline" => RunOutline(args[1..]),
                "impact" => RunImpact(args[1..]),
                "engine" => RunEngine(args[1..]),
                "verify-harmony" => RunVerifyHarmony(args[1..]),
                "check-clamp" => RunCheckClamp(args[1..]),
                _ => Unknown(cmd)
            };
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[VostokIndex ERROR] {ex.Message}");
            return 1;
        }
    }

    private static int Unknown(string cmd)
    {
        Console.Error.WriteLine($"Unknown command: {cmd}");
        PrintUsage();
        return 1;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
            VostokIndex — Fast Roslyn + Mono.Cecil code & Barotrauma engine indexer

            Commands:
              build [--root <dir>] [--out <dir>] [--maps <dir>] [--engine] [--game <dir>]
              find <query> [--out <dir>] [--kind type|method|prop|field] [--limit 30]
              outline <fileOrClass> [--out <dir>]
              impact <symbolOrShader> [--out <dir>] [--limit 40]
              engine <TypeOrMember> [--out <dir>] [--client|--server] [--limit 40]
              verify-harmony [--out <dir>]
              check-clamp [--root <dir>] [--files f1.cs f2.cs ...]
            """);
    }

    private static string GetOpt(string[] args, string name, string fallback)
    {
        for (int i = 0; i < args.Length - 1; i++)
            if (args[i].Equals(name, StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        return fallback;
    }

    private static bool HasFlag(string[] args, string name) =>
        args.Any(a => a.Equals(name, StringComparison.OrdinalIgnoreCase));

    private static int GetIntOpt(string[] args, string name, int fallback) =>
        int.TryParse(GetOpt(args, name, ""), out var v) ? v : fallback;

    private static int RunBuild(string[] args, Stopwatch sw)
    {
        var root = GetOpt(args, "--root", Directory.GetCurrentDirectory());
        var outDir = GetOpt(args, "--out", DefaultIndexDir);
        var mapsDir = GetOpt(args, "--maps", Path.Combine(root, "docs", "maps"));
        var gamePath = GetOpt(args, "--game", Environment.GetEnvironmentVariable("GamePath") ?? DefaultGamePath);
        var doEngine = HasFlag(args, "--engine") || !File.Exists(Path.Combine(outDir, "baro_engine.tsv"));

        Directory.CreateDirectory(outDir);

        var res = CodeIndexer.IndexRepository(root);
        TsvCodec.WriteSymbols(Path.Combine(outDir, "symbols.tsv"), res.Symbols);
        TsvCodec.WriteHarmony(Path.Combine(outDir, "harmony.tsv"), res.HarmonyHooks);
        TsvCodec.WriteShaders(Path.Combine(outDir, "shaders.tsv"), res.ShaderBindings);
        TsvCodec.WriteRefs(Path.Combine(outDir, "refs.tsv"), res.Refs);

        MapGenerator.GenerateMaps(mapsDir, res.Symbols, res.HarmonyHooks, res.ShaderBindings);

        Console.WriteLine($"[INDEX] Code indexed: {res.CsFileCount} .cs, {res.FxFileCount} .fx -> {res.Symbols.Count} symbols, {res.HarmonyHooks.Count} harmony hooks, {res.ShaderBindings.Count} shader bindings, {res.Refs.Count} refs ({sw.Elapsed.TotalSeconds:F2}s)");
        Console.WriteLine($"[INDEX] Maps updated: {mapsDir}");

        if (doEngine)
        {
            var eSw = Stopwatch.StartNew();
            var engineMembers = EngineIndexer.IndexEngine(gamePath);
            TsvCodec.WriteEngine(Path.Combine(outDir, "baro_engine.tsv"), engineMembers);
            Console.WriteLine($"[INDEX] Engine indexed from {gamePath}: {engineMembers.Count} members ({eSw.Elapsed.TotalSeconds:F2}s)");
        }
        return 0;
    }

    private static int RunFind(string[] args)
    {
        if (args.Length == 0) { Console.Error.WriteLine("Usage: find <query>"); return 1; }
        var query = args[0];
        var outDir = GetOpt(args, "--out", DefaultIndexDir);
        var kind = GetOpt(args, "--kind", "");
        var limit = GetIntOpt(args, "--limit", 30);

        var path = Path.Combine(outDir, "symbols.tsv");
        EnsureExists(path);

        var matches = TsvCodec.ReadSymbols(path)
            .Where(s => s.Fqn.Contains(query, StringComparison.OrdinalIgnoreCase)
                     || s.File.Contains(query, StringComparison.OrdinalIgnoreCase))
            .Where(s => string.IsNullOrEmpty(kind)
                     || (kind.Equals("type", StringComparison.OrdinalIgnoreCase) && s.Kind is "class" or "struct" or "record" or "interface" or "enum")
                     || s.Kind.Equals(kind, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(s => s.Fqn.EndsWith("." + query, StringComparison.OrdinalIgnoreCase) || s.Fqn.Equals(query, StringComparison.OrdinalIgnoreCase))
            .ThenBy(s => s.Kind is "class" or "struct" or "interface" ? 0 : 1)
            .ThenBy(s => s.Fqn.Length)
            .Take(limit)
            .ToList();

        foreach (var m in matches)
            Console.WriteLine($"{m.File}:{m.StartLine}-{m.EndLine} [{m.Kind}] {m.Fqn} :: {m.Signature}");
        Console.WriteLine($"--- {matches.Count} hit(s) (limit={limit}) ---");
        return 0;
    }

    private static int RunOutline(string[] args)
    {
        if (args.Length == 0) { Console.Error.WriteLine("Usage: outline <fileOrClass>"); return 1; }
        var target = args[0].Replace('\\', '/');
        var outDir = GetOpt(args, "--out", DefaultIndexDir);
        var path = Path.Combine(outDir, "symbols.tsv");
        EnsureExists(path);

        var all = TsvCodec.ReadSymbols(path).ToList();
        var byFile = all.Where(s => s.File.Contains(target, StringComparison.OrdinalIgnoreCase)).ToList();
        var results = byFile.Count > 0
            ? byFile
            : all.Where(s => s.Fqn.Contains(target, StringComparison.OrdinalIgnoreCase)).ToList();

        foreach (var g in results.GroupBy(s => s.File))
        {
            Console.WriteLine($"=== {g.Key} ===");
            foreach (var s in g.OrderBy(x => x.StartLine))
            {
                var indent = s.Kind is "class" or "struct" or "record" or "interface" or "enum" ? "" : "  ";
                Console.WriteLine($"{indent}L{s.StartLine}-{s.EndLine} [{s.Kind}] {s.Signature}");
            }
        }
        if (results.Count == 0) Console.WriteLine("No matches.");
        return 0;
    }

    private static int RunImpact(string[] args)
    {
        if (args.Length == 0) { Console.Error.WriteLine("Usage: impact <symbolOrShader>"); return 1; }
        var q = args[0];
        var outDir = GetOpt(args, "--out", DefaultIndexDir);
        var limit = GetIntOpt(args, "--limit", 40);

        var symPath = Path.Combine(outDir, "symbols.tsv");
        var harmPath = Path.Combine(outDir, "harmony.tsv");
        var shPath = Path.Combine(outDir, "shaders.tsv");
        var refPath = Path.Combine(outDir, "refs.tsv");
        EnsureExists(symPath);

        Console.WriteLine($"=== DEFINITIONS matching '{q}' ===");
        foreach (var s in TsvCodec.ReadSymbols(symPath)
            .Where(s => s.Fqn.Contains(q, StringComparison.OrdinalIgnoreCase))
            .Take(12))
            Console.WriteLine($"  {s.File}:{s.StartLine}-{s.EndLine} [{s.Kind}] {s.Fqn}");

        Console.WriteLine($"=== HARMONY HOOKS matching '{q}' ===");
        foreach (var h in TsvCodec.ReadHarmony(harmPath)
            .Where(h => h.TargetType.Contains(q, StringComparison.OrdinalIgnoreCase)
                     || h.TargetMethod.Contains(q, StringComparison.OrdinalIgnoreCase)
                     || h.PatchClass.Contains(q, StringComparison.OrdinalIgnoreCase))
            .Take(15))
            Console.WriteLine($"  {h.File}:{h.Line} [{h.PatchKind}] {h.TargetType}.{h.TargetMethod} (in {h.PatchClass})");

        Console.WriteLine($"=== SHADER BINDINGS matching '{q}' ===");
        foreach (var b in TsvCodec.ReadShaders(shPath)
            .Where(b => b.ShaderName.Contains(q, StringComparison.OrdinalIgnoreCase)
                     || b.ParamName.Contains(q, StringComparison.OrdinalIgnoreCase)
                     || b.File.Contains(q, StringComparison.OrdinalIgnoreCase))
            .Take(15))
            Console.WriteLine($"  {b.File}:{b.Line} [{b.Kind}] {b.ShaderName} :: {b.ParamName}");

        Console.WriteLine($"=== CALLERS / REFS matching '{q}' ===");
        var tail = q.Contains('.') ? q[(q.LastIndexOf('.') + 1)..] : q;
        var refHits = TsvCodec.ReadRefs(refPath)
            .Where(r => r.Symbol.Equals(tail, StringComparison.OrdinalIgnoreCase)
                     || r.Symbol.Contains(q, StringComparison.OrdinalIgnoreCase))
            .Take(limit)
            .ToList();
        foreach (var r in refHits)
            Console.WriteLine($"  {r.File}:{r.Line} ({r.EnclosingType}) -> {r.Symbol}");
        Console.WriteLine($"--- {refHits.Count} ref hit(s) (limit={limit}) ---");
        return 0;
    }

    private static int RunEngine(string[] args)
    {
        if (args.Length == 0) { Console.Error.WriteLine("Usage: engine <Type>[.<Member>]"); return 1; }
        var q = args[0];
        var outDir = GetOpt(args, "--out", DefaultIndexDir);
        var limit = GetIntOpt(args, "--limit", 40);
        var clientOnly = HasFlag(args, "--client");
        var serverOnly = HasFlag(args, "--server");

        var path = Path.Combine(outDir, "baro_engine.tsv");
        EnsureExists(path);

        string typeFilter = q;
        string memberFilter = "";
        if (q.Contains('.'))
        {
            var idx = q.LastIndexOf('.');
            typeFilter = q[..idx];
            memberFilter = q[(idx + 1)..];
        }

        var hits = TsvCodec.ReadEngine(path)
            .Where(e => (!clientOnly || e.Assembly.Equals("Barotrauma", StringComparison.OrdinalIgnoreCase))
                     && (!serverOnly || e.Assembly.Equals("DedicatedServer", StringComparison.OrdinalIgnoreCase)))
            .Where(e =>
            {
                if (string.IsNullOrEmpty(memberFilter))
                    return e.TypeFqn.Contains(typeFilter, StringComparison.OrdinalIgnoreCase)
                        || e.MemberName.Contains(typeFilter, StringComparison.OrdinalIgnoreCase);
                return e.TypeFqn.Contains(typeFilter, StringComparison.OrdinalIgnoreCase)
                    && e.MemberName.Contains(memberFilter, StringComparison.OrdinalIgnoreCase);
            })
            .Take(limit)
            .ToList();

        foreach (var h in hits)
            Console.WriteLine($"[{h.Assembly}] {h.TypeFqn} :: [{h.Kind}] {h.Signature}");
        Console.WriteLine($"--- {hits.Count} engine hit(s) (limit={limit}) ---");
        return 0;
    }

    private static int RunVerifyHarmony(string[] args)
    {
        var outDir = GetOpt(args, "--out", DefaultIndexDir);
        var harmPath = Path.Combine(outDir, "harmony.tsv");
        var engPath = Path.Combine(outDir, "baro_engine.tsv");
        EnsureExists(harmPath);
        EnsureExists(engPath);

        var (checkedCount, unresolved) = EngineIndexer.VerifyHarmonyAgainstEngine(
            TsvCodec.ReadHarmony(harmPath),
            TsvCodec.ReadEngine(engPath));

        Console.WriteLine($"[HARMONY-VERIFY] Checked {checkedCount} declarative patch target(s), unresolved={unresolved.Count}");
        foreach (var u in unresolved.Take(30))
            Console.WriteLine("  " + u);
        return unresolved.Count == 0 ? 0 : 2;
    }

    private static int RunCheckClamp(string[] args)
    {
        var root = GetOpt(args, "--root", Directory.GetCurrentDirectory());
        var files = new List<string>();
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i].Equals("--files", StringComparison.OrdinalIgnoreCase))
            {
                for (int j = i + 1; j < args.Length && !args[j].StartsWith("--"); j++)
                    files.Add(args[j]);
                break;
            }
        }
        var issues = CodeIndexer.CheckClampSafety(root, files);
        var errors = issues.Where(i => i.StartsWith("[CLAMP-ERROR]", StringComparison.Ordinal)).ToList();
        var warns = issues.Where(i => i.StartsWith("[CLAMP-WARN]", StringComparison.Ordinal)).ToList();
        foreach (var iss in errors) Console.WriteLine(iss);
        foreach (var w in warns.Take(30)) Console.WriteLine(w);
        Console.WriteLine($"[CLAMP-CHECK] errors={errors.Count}, dynamic-min-warnings={warns.Count}");
        return errors.Count == 0 ? 0 : 1;
    }

    private static void EnsureExists(string path)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException($"Index file not found: {path}. Run `vostok-index build --engine` first.");
    }
}
