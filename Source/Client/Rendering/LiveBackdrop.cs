using System;
using Barotrauma;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace Vostok.Rendering {

    public sealed class LiveBackdrop : IDisposable {
        public const int Factor = 4;
        private const int BlurRadius = 2;
        private const float BlurWeight = 1f / (2 * BlurRadius + 1);

        private static readonly BlendState Accumulate = new BlendState {
            ColorSourceBlend = Blend.One, ColorDestinationBlend = Blend.One,
            AlphaSourceBlend = Blend.One, AlphaDestinationBlend = Blend.One
        };

        private RenderSurface first, second;
        private SpriteBatch batch;
        private bool disposed;

        public bool Ready { get; private set; }

        public void Build(SpriteBatch hud) {
            if (disposed) { throw new ObjectDisposedException(nameof(LiveBackdrop)); }
            Ready = false;
            GameScreen screen = GameMain.GameScreen;
            RenderTarget2D world = screen?.renderTargetFinal;
            if (world == null || world.IsDisposed || !SpriteBatchPause.Supported(hud)) { return; }
            GraphicsDevice device = world.GraphicsDevice;
            int width = Math.Max(1, world.Width / Factor), height = Math.Max(1, world.Height / Factor);
            EnsureTargets(device, width, height);
            SpriteBatches.Ensure(ref batch, device);
            float scale = width / (float)world.Width;
            float texel = scale;

            using var pause = new SpriteBatchPause(hud);
            using var state = GraphicsPass.Capture(device);

            device.SetRenderTarget(first.Target); device.Clear(Color.Transparent);
            batch.Begin(SpriteSortMode.Deferred, Accumulate, SamplerState.LinearClamp, DepthStencilState.None, RasterizerState.CullNone);
            Color quarter = Color.White * 0.25f;

            batch.Draw(world, new Vector2(-texel, -texel), null, quarter, 0f, Vector2.Zero, scale, SpriteEffects.None, 0f);
            batch.Draw(world, new Vector2(texel, -texel), null, quarter, 0f, Vector2.Zero, scale, SpriteEffects.None, 0f);
            batch.Draw(world, new Vector2(-texel, texel), null, quarter, 0f, Vector2.Zero, scale, SpriteEffects.None, 0f);
            batch.Draw(world, new Vector2(texel, texel), null, quarter, 0f, Vector2.Zero, scale, SpriteEffects.None, 0f);
            batch.End();

            device.SetRenderTarget(second.Target); device.Clear(Color.Transparent);
            batch.Begin(SpriteSortMode.Deferred, Accumulate, SamplerState.LinearClamp, DepthStencilState.None, RasterizerState.CullNone);
            for (int k = -BlurRadius; k <= BlurRadius; k++) {
                batch.Draw(first.Target, new Vector2(k, 0f), null, Color.White * BlurWeight, 0f, Vector2.Zero, 1f, SpriteEffects.None, 0f);
            }
            batch.End();

            device.SetRenderTarget(first.Target); device.Clear(Color.Transparent);
            batch.Begin(SpriteSortMode.Deferred, Accumulate, SamplerState.LinearClamp, DepthStencilState.None, RasterizerState.CullNone);
            for (int k = -BlurRadius; k <= BlurRadius; k++) {
                batch.Draw(second.Target, new Vector2(0f, k), null, Color.White * BlurWeight, 0f, Vector2.Zero, 1f, SpriteEffects.None, 0f);
            }
            batch.End();
            Ready = true;
        }

        public void Draw(SpriteBatch hud, float alpha) {
            if (!Ready || alpha <= 0.001f || disposed) { return; }
            hud.Draw(first.Target, new Rectangle(0, 0, GameMain.GraphicsWidth, GameMain.GraphicsHeight), Color.White * Math.Min(alpha, 1f));
        }

        public void Reset() => Ready = false;

        private void EnsureTargets(GraphicsDevice device, int width, int height) {
            if (first != null && first.Target.Width == width && first.Target.Height == height) { return; }
            first?.Dispose(); second?.Dispose();
            first = new RenderSurface(device, width, height, RenderSurface.Cameras);
            second = new RenderSurface(device, width, height, RenderSurface.Cameras);
        }

        public void Dispose() {
            if (disposed) { return; }
            disposed = true; Ready = false;
            first?.Dispose(); second?.Dispose(); batch?.Dispose();
            first = second = null; batch = null;
        }
    }
}
