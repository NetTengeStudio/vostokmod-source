using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace VostokSnowVerify;

/// <summary>
/// Refuses to capture frames from binaries that are older than the sources: stale DLL, stale .mgfxo,
/// a game-side copy that differs from the freshly staged build, or a loaded module that is not the staged one.
/// </summary>
internal static class BuildFreshness
{
    internal static readonly string SourceModRoot = ResolveSourceRoot();
    private static string ResolveSourceRoot()
    {
        string rel = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        if (File.Exists(Path.Combine(rel, "PluginInfo.xml"))) return rel;
        string cwd = Directory.GetCurrentDirectory();
        if (File.Exists(Path.Combine(cwd, "PluginInfo.xml"))) return cwd;
        return @"D:\VostokMod";
    }
    private static readonly Regex Include = new("^\\s*#include\\s+\"([^\"]+)\"", RegexOptions.Multiline | RegexOptions.Compiled);

    internal static string ResolveStagedClient(string sourceRoot)
    {
        // The build validated the complete overlay and copied these exact bytes beside the harness.
        // Never measure against the repository fixture, or against a different path supplied after build.
        return Path.Combine(AppContext.BaseDirectory, "VostokModClient.dll");
    }

    internal static List<string> CheckFiles(string sourceRoot, string gameRoot)
    {
        var errors = new List<string>();
        string gameMod = Path.Combine(gameRoot, "LocalMods", "VostokMod");
        string stagedClient = ResolveStagedClient(sourceRoot);
        string liveClient = Path.Combine(gameMod, "Windows", "Client", "VostokModClient.dll");
        if (!File.Exists(stagedClient)) { errors.Add("staged client DLL missing: " + stagedClient); return errors; }

        DateTime newestSource = DateTime.MinValue;
        string newestSourcePath = null;
        foreach (string dir in new[] { "Client", "Shared" })
            foreach (string cs in Directory.EnumerateFiles(Path.Combine(sourceRoot, "Source", dir), "*.cs", SearchOption.AllDirectories))
            {
                DateTime t = File.GetLastWriteTimeUtc(cs);
                if (t > newestSource) { newestSource = t; newestSourcePath = cs; }
            }
        if (File.GetLastWriteTimeUtc(stagedClient) < newestSource)
            errors.Add($"staged VostokModClient.dll ({File.GetLastWriteTime(stagedClient):HH:mm:ss}) is older than source {Path.GetFileName(newestSourcePath)} ({newestSource.ToLocalTime():HH:mm:ss}): run Build-Vostok.ps1 -Shaders");

        if (!File.Exists(liveClient)) errors.Add("game-side client DLL missing: " + liveClient);
        else if (Hash(liveClient) != Hash(stagedClient))
            errors.Add($"game copy {liveClient} differs from the staged build; sync it before capture");

        string shaders = Path.Combine(sourceRoot, "Shaders");
        foreach (string fx in Directory.EnumerateFiles(shaders, "*.fx"))
        {
            DateTime source = File.GetLastWriteTimeUtc(fx);
            foreach (Match m in Include.Matches(File.ReadAllText(fx)))
            {
                string header = Path.Combine(shaders, m.Groups[1].Value);
                if (File.Exists(header)) source = source > File.GetLastWriteTimeUtc(header) ? source : File.GetLastWriteTimeUtc(header);
            }
            foreach (string backend in new[] { "dx11", "opengl" })
            {
                string compiled = Path.Combine(gameMod, "Shaders", Path.GetFileNameWithoutExtension(fx) + "_" + backend + ".mgfxo");
                if (!File.Exists(compiled)) errors.Add("missing " + compiled);
                else if (File.GetLastWriteTimeUtc(compiled) < source)
                    errors.Add($"{Path.GetFileName(compiled)} is older than {Path.GetFileName(fx)} or its includes: run Build-Vostok.ps1 -Shaders");
            }
        }
        return errors;
    }

    internal static string MvidOf(string assemblyPath)
    {
        using var stream = File.OpenRead(assemblyPath);
        using var pe = new PEReader(stream);
        MetadataReader md = pe.GetMetadataReader();
        return md.GetGuid(md.GetModuleDefinition().Mvid).ToString("D");
    }

    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }
}
