namespace VostokIndex;

public sealed record SymbolEntry(
    string Fqn,
    string Kind,
    string File,
    int StartLine,
    int EndLine,
    string Subsystem,
    string Signature);

public sealed record HarmonyHookEntry(
    string PatchClass,
    string PatchMethod,
    string File,
    int Line,
    string TargetType,
    string TargetMethod,
    string PatchKind);

public sealed record ShaderBindingEntry(
    string ShaderName,
    string ParamName,
    string File,
    int Line,
    string Kind); // "fx_param" | "fx_tech" | "cs_param" | "cs_load"

public sealed record RefEntry(
    string Symbol,
    string File,
    int Line,
    string EnclosingType);

public sealed record EngineMemberEntry(
    string Assembly,
    string TypeFqn,
    string MemberName,
    string Kind,
    string Access,
    string Signature);

public static class TsvCodec
{
    public static string Esc(string? s) =>
        string.IsNullOrEmpty(s) ? "" : s.Replace("\t", " ").Replace("\r", " ").Replace("\n", " ");

    public static void WriteSymbols(string path, IEnumerable<SymbolEntry> items)
    {
        using var w = new StreamWriter(path);
        foreach (var x in items)
            w.WriteLine($"{Esc(x.Fqn)}\t{Esc(x.Kind)}\t{Esc(x.File)}\t{x.StartLine}\t{x.EndLine}\t{Esc(x.Subsystem)}\t{Esc(x.Signature)}");
    }

    public static IEnumerable<SymbolEntry> ReadSymbols(string path)
    {
        foreach (var line in File.ReadLines(path))
        {
            var p = line.Split('\t');
            if (p.Length < 7) continue;
            yield return new SymbolEntry(p[0], p[1], p[2], int.Parse(p[3]), int.Parse(p[4]), p[5], p[6]);
        }
    }

    public static void WriteHarmony(string path, IEnumerable<HarmonyHookEntry> items)
    {
        using var w = new StreamWriter(path);
        foreach (var x in items)
            w.WriteLine($"{Esc(x.PatchClass)}\t{Esc(x.PatchMethod)}\t{Esc(x.File)}\t{x.Line}\t{Esc(x.TargetType)}\t{Esc(x.TargetMethod)}\t{Esc(x.PatchKind)}");
    }

    public static IEnumerable<HarmonyHookEntry> ReadHarmony(string path)
    {
        foreach (var line in File.ReadLines(path))
        {
            var p = line.Split('\t');
            if (p.Length < 7) continue;
            yield return new HarmonyHookEntry(p[0], p[1], p[2], int.Parse(p[3]), p[4], p[5], p[6]);
        }
    }

    public static void WriteShaders(string path, IEnumerable<ShaderBindingEntry> items)
    {
        using var w = new StreamWriter(path);
        foreach (var x in items)
            w.WriteLine($"{Esc(x.ShaderName)}\t{Esc(x.ParamName)}\t{Esc(x.File)}\t{x.Line}\t{Esc(x.Kind)}");
    }

    public static IEnumerable<ShaderBindingEntry> ReadShaders(string path)
    {
        foreach (var line in File.ReadLines(path))
        {
            var p = line.Split('\t');
            if (p.Length < 5) continue;
            yield return new ShaderBindingEntry(p[0], p[1], p[2], int.Parse(p[3]), p[4]);
        }
    }

    public static void WriteRefs(string path, IEnumerable<RefEntry> items)
    {
        using var w = new StreamWriter(path);
        foreach (var x in items)
            w.WriteLine($"{Esc(x.Symbol)}\t{Esc(x.File)}\t{x.Line}\t{Esc(x.EnclosingType)}");
    }

    public static IEnumerable<RefEntry> ReadRefs(string path)
    {
        foreach (var line in File.ReadLines(path))
        {
            var p = line.Split('\t');
            if (p.Length < 4) continue;
            yield return new RefEntry(p[0], p[1], int.Parse(p[2]), p[3]);
        }
    }

    public static void WriteEngine(string path, IEnumerable<EngineMemberEntry> items)
    {
        using var w = new StreamWriter(path);
        foreach (var x in items)
            w.WriteLine($"{Esc(x.Assembly)}\t{Esc(x.TypeFqn)}\t{Esc(x.MemberName)}\t{Esc(x.Kind)}\t{Esc(x.Access)}\t{Esc(x.Signature)}");
    }

    public static IEnumerable<EngineMemberEntry> ReadEngine(string path)
    {
        foreach (var line in File.ReadLines(path))
        {
            var p = line.Split('\t');
            if (p.Length < 6) continue;
            yield return new EngineMemberEntry(p[0], p[1], p[2], p[3], p[4], p[5]);
        }
    }
}
