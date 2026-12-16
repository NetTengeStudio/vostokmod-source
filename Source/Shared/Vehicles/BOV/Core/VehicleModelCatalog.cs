using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Xml.Linq;
using Barotrauma;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Core;

internal static class VehicleModelCatalog
{
    private static Dictionary<string, VehicleGeometry> models;
    private static Dictionary<Identifier, VehicleGeometry> prefabs;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> packageRootCache = new(StringComparer.OrdinalIgnoreCase);
    internal static string PackageRoot(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return directory;
        return packageRootCache.GetOrAdd(directory, static dir =>
        {
            string sub = Path.Combine(dir, "Content", "Vehicles");
            return File.Exists(Path.Combine(sub, "Data", "VehicleModels.xml")) ? sub : dir;
        });
    }

    internal static IEnumerable<string> DataDirectories(string directory = null)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string embedded = Vostok.Core.ModAssets.Resolve("Content/Vehicles");
        if (!string.IsNullOrEmpty(embedded))
        {
            embedded = Path.GetFullPath(embedded);
            seen.Add(embedded);
            yield return embedded;
        }
        if (!string.IsNullOrEmpty(directory))
        {
            string root = Path.GetFullPath(PackageRoot(directory));
            if (seen.Add(root)) yield return root;
        }
        foreach (ContentPackage package in ContentPackageManager.EnabledPackages.All)
        {
            if (string.IsNullOrEmpty(package?.Dir) || string.Equals(package.Name, "Black October Vehicles", StringComparison.OrdinalIgnoreCase) ||
                package.UgcId.TryUnwrap(out var id) && id is SteamWorkshopId { Value: 3827118348 }) continue;
            string root = Path.GetFullPath(PackageRoot(package.Dir));
            if (seen.Add(root)) yield return root;
        }
    }

    internal static void Initialize(string directory = null)
    {
        if (models != null) return;
        var nextModels = new Dictionary<string, VehicleGeometry>(StringComparer.Ordinal);
        var nextPrefabs = new Dictionary<Identifier, VehicleGeometry>();
        foreach (string folder in DataDirectories(directory))
        {
            string path = Path.Combine(folder, "Data", "VehicleModels.xml");
            if (!File.Exists(path)) continue;
            XDocument doc = XDocument.Load(path);
            if (doc.Root?.Name != "VehicleModels" || (string)doc.Root.Attribute("version") != "1")
                throw new InvalidDataException("Unsupported vehicle model catalog: " + path);
            foreach (XElement element in doc.Root.Elements("Model"))
            {
                VehicleGeometry geometry = new(element, folder);
                if (!nextModels.TryAdd(geometry.Name, geometry)) throw new InvalidDataException("Duplicate vehicle model: " + geometry.Name);
                foreach (XElement alias in element.Elements("Prefab"))
                {
                    Identifier id = VehicleModelData.Text(alias, "id").ToIdentifier();
                    if (!nextPrefabs.TryAdd(id, geometry)) throw new InvalidDataException("Duplicate vehicle model prefab: " + id);
                }
            }
        }
        if (nextModels.Count == 0) throw new InvalidDataException("BOV_MODEL requires the enabled base VehicleModels.xml catalog");
        models = nextModels; prefabs = nextPrefabs;
    }
    internal static VehicleGeometry Get(string name)
    {
        Initialize();
        return models.TryGetValue(name, out VehicleGeometry result) ? result :
            throw new InvalidDataException("Unknown vehicle model: " + name);
    }
    internal static bool Contains(string name) { Initialize(); return models.ContainsKey(name); }
    internal static string[] Names()
    {
        Initialize();
        var names = new List<string>(models.Keys); names.Sort(StringComparer.Ordinal);
        return names.ToArray();
    }
    internal static bool TryForPrefab(Identifier id, out VehicleGeometry result)
    { Initialize(); return prefabs.TryGetValue(id, out result); }
    internal static void AppendFingerprint(System.Security.Cryptography.IncrementalHash hash)
    {
        Initialize();

        var keys = new List<string>(models.Keys); keys.Sort(StringComparer.Ordinal);
        foreach (string key in keys)
        {
            VehicleGeometry model = models[key];
            hash.AppendData(System.Text.Encoding.UTF8.GetBytes(key + "\n" + model.Contract + "\n"));
            AppendFile(hash, model.PrefabFile);
            if (model.WreckFile != null) AppendFile(hash, model.WreckFile);
        }
    }
    private static void AppendFile(System.Security.Cryptography.IncrementalHash hash, string path)
    {
        using FileStream stream = File.OpenRead(path);
        if (stream.Length > 1_048_576) throw new IOException("Oversized vehicle prefab contract");
        byte[] bytes = new byte[checked((int)stream.Length)]; stream.ReadExactly(bytes);
        hash.AppendData(BitConverter.GetBytes(bytes.Length)); hash.AppendData(bytes);
    }
    internal static void Reset() { models = null; prefabs = null; }
}
