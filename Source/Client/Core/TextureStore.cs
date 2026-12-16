using System;
using System.Collections.Generic;
using Barotrauma;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Vostok.Assets;

namespace Vostok.Core {
    public static class TextureStore {
        internal sealed class HudBatch : IDisposable {
            private readonly byte[] slotHash, useHash, takeHash;
            private readonly Texture2D use, take;
            internal readonly Sprite Slot;
            private static HudBatch active;
            private bool installed;

            private HudBatch(AssetPreparation batch) {
                slotHash = batch.Slot.Hash;
                useHash = batch.Hand.Hash;
                takeHash = batch.Grab.Hash;
                try {
                    use = Upload(batch.Hand);
                    take = Upload(batch.Grab);
                    var texture = Upload(batch.Slot);
                    try { Slot = new Sprite(texture, VanillaSlotSprite.Source, null); }
                    catch { texture.Dispose(); throw; }
                } catch {
                    Dispose();
                    throw;
                }
            }

            private static Texture2D Upload(in AssetPreparation.Image image) {
                var texture = new Texture2D(GameMain.Instance.GraphicsDevice, image.Width, image.Height, false, SurfaceFormat.Color);
                try { texture.SetData(image.Pixels); return texture; }
                catch { texture.Dispose(); throw; }
            }

            internal static bool Ready => active != null && Valid(active.Slot.Texture) && Valid(active.use) && Valid(active.take) &&
                textures.TryGetValue(AssetPreparation.Use, out var a) && ReferenceEquals(a, active.use) &&
                textures.TryGetValue(AssetPreparation.Take, out var b) && ReferenceEquals(b, active.take);

            private static bool Same(in AssetPreparation.Image image, byte[] hash, Texture2D texture) =>
                image.Width == texture.Width && image.Height == texture.Height && image.Hash.AsSpan().SequenceEqual(hash);

            internal static HudBatch Stage(AssetPreparation batch) =>
                Ready && Same(batch.Slot, active.slotHash, active.Slot.Texture) && Same(batch.Hand, active.useHash, active.use) &&
                Same(batch.Grab, active.takeHash, active.take) ? active : new HudBatch(batch);

            internal void Commit() {
                if (installed) return;
                var previous = active;
                textures.TryGetValue(AssetPreparation.Use, out var priorUse);
                textures.TryGetValue(AssetPreparation.Take, out var priorTake);
                textures[AssetPreparation.Use] = use;
                textures[AssetPreparation.Take] = take;
                rejected.Remove(AssetPreparation.Use);
                rejected.Remove(AssetPreparation.Take);
                active = this;
                installed = true;
                previous?.Slot.Remove();
                DisposeOwned(priorUse);
                DisposeOwned(priorTake);
            }

            internal static void Clear() {
                var prior = active;
                active = null;
                prior?.Slot.Remove();
            }

            public void Dispose() {
                if (installed) return;
                Slot?.Remove();
                DisposeOwned(use);
                DisposeOwned(take);
            }
        }

        private static readonly Dictionary<string, Texture2D> textures = new Dictionary<string, Texture2D>();
        private static readonly Dictionary<string, Sprite> sprites = new Dictionary<string, Sprite>();
        private static readonly Dictionary<string, double> rejected = new Dictionary<string, double>();
        internal static IEnumerable<string> LoadedPaths => textures.Keys;
        internal static IEnumerable<string> RejectedPaths => rejected.Keys;
        private static bool Rejected(string path) => rejected.TryGetValue(path, out double time) && Timing.TotalTime < time;

        public static Texture2D File(string relativePath) => Load(relativePath, false);

        internal static Texture2D Optional(string relativePath) => Load(relativePath, true);

        private static Texture2D Read(string absolute) {
            using var stream = System.IO.File.OpenRead(absolute);
            return TextureLoader.FromStream(stream, absolute, compress: false, handleExceptions: false);
        }

        private static Texture2D Load(string relativePath, bool optional) {
            if (textures.TryGetValue(relativePath, out Texture2D cached)) {
                Texture2D live = Live(cached);
                if (live != null) { return live; }
                textures.Remove(relativePath); DisposeOwned(cached);
            }
            if (Rejected(relativePath)) { return null; }
            if (TextureLoader.PlaceHolderTexture == null) { return null; }
            string absolute = ModAssets.Resolve(relativePath);
            if (absolute.Length == 0) { return null; }
            Texture2D loaded;
            try {
                loaded = optional ? Read(absolute) : TextureLoader.FromFile(absolute, compress: false);
            } catch (Exception) {
                Reject(relativePath, optional);
                return null;
            }
            if (!Valid(loaded)) {
                DisposeOwned(loaded);
                Reject(relativePath, optional);
                return null;
            }
            rejected.Remove(relativePath);
            textures[relativePath] = loaded;
            return loaded;
        }

        public static Texture2D Generated<TSource>(string key, TSource source, Func<TSource, Texture2D> build) {
            if (textures.TryGetValue(key, out Texture2D cached)) {
                Texture2D live = Live(cached);
                if (live != null) { return live; }
            }
            DisposeOwned(cached);
            Texture2D created = build(source);
            if (!Valid(created)) { textures.Remove(key); DisposeOwned(created); return null; }
            textures[key] = created;
            return created;
        }

        public static Sprite Art(string relativePath) => Art(relativePath, null);

        public static Sprite Art(string relativePath, Rectangle? source) => Art(relativePath, source, false);

        internal static Sprite Art(string relativePath, Rectangle? source, bool optional) {
            string key = source.HasValue ? relativePath + source.Value : relativePath;
            if (sprites.TryGetValue(key, out Sprite cached) && Live(cached.Texture) != null) {
                return cached;
            }
            if (cached != null) { sprites.Remove(key); cached.Remove(); }
            if (Rejected(relativePath)) { return null; }
            if (TextureLoader.PlaceHolderTexture == null) { return null; }
            string absolute = ModAssets.Resolve(relativePath);
            if (absolute.Length == 0) { return null; }
            Sprite built;
            if (optional) {
                Texture2D loaded;
                try { loaded = Read(absolute); }
                catch (Exception) { Reject(relativePath, true); return null; }
                if (!Valid(loaded)) { DisposeOwned(loaded); Reject(relativePath, true); return null; }
                built = new Sprite(loaded, source, null);
            } else built = new Sprite(absolute, source, null);
            if (!Valid(built.Texture)) {
                built.Remove();
                Reject(relativePath, optional);
                return null;
            }
            rejected.Remove(relativePath);
            sprites[key] = built;
            return built;
        }

        private static void Reject(string relativePath, bool optional) {
            rejected[relativePath] = Timing.TotalTime + 2;
            if (optional) ModLog.Warning($"{relativePath} cannot be loaded");
            else ModLog.Once($"{relativePath} cannot be loaded");
        }

        public static void Release() {
            HudBatch.Clear();
            foreach (KeyValuePair<string, Texture2D> entry in textures) { DisposeOwned(entry.Value); }
            textures.Clear();
            foreach (KeyValuePair<string, Sprite> entry in sprites) { entry.Value?.Remove(); }
            sprites.Clear();
            rejected.Clear();
        }

        private static void DisposeOwned(Texture2D texture) {
            if (texture is { IsDisposed: false } && !ReferenceEquals(texture, TextureLoader.PlaceHolderTexture)) texture.Dispose();
        }

        internal static bool Valid(Texture2D texture) => texture is { IsDisposed: false, Width: > 0, Height: > 0 } &&
            !ReferenceEquals(texture, TextureLoader.PlaceHolderTexture) && ReferenceEquals(texture.GraphicsDevice, GameMain.Instance?.GraphicsDevice);

        private static Texture2D Live(Texture2D texture) => Valid(texture) ? texture : null;
    }
}
