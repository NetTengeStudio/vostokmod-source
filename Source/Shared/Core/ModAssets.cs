using System;
using System.IO;
using Barotrauma;
using Barotrauma.Plugins;

namespace Vostok.Core {
    public static class ModAssets {
        internal static ContentPackage Package { get; private set; }
        public static string Root => Package?.Dir ?? string.Empty;

        public static void Mount(IContentPackageRetrievalService retrieval) {
            Package = retrieval?.ContentPackage;
            if (Package == null) { ModLog.Error("VostokMod content package folder not found"); }
        }

        public static void Release() => Package = null;

        public static string Resolve(string relativePath) {
            if (ModAssetPath.TrySplit(relativePath, out string package, out string inner)) {
                foreach (ContentPackage candidate in ContentPackageManager.EnabledPackages.All)
                    if (string.Equals(candidate.Name, package, StringComparison.Ordinal)) return Path.Combine(candidate.Dir, inner);
                return string.Empty;
            }
            return Package == null ? string.Empty : Path.Combine(Package.Dir, relativePath);
        }
    }
}
