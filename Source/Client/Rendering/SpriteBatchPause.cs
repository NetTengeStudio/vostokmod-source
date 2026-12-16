using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace Vostok.Rendering {
    internal readonly struct SpriteBatchPause : IDisposable {
        private readonly SpriteBatch batch;
        private readonly SpriteSortMode sort;
        private readonly BlendState blend;
        private readonly SamplerState sampler;
        private readonly DepthStencilState depth;
        private readonly RasterizerState rasterizer;
        private readonly SpriteBatch.EffectWithParams shader;
        private readonly Matrix? transform;
        internal static bool Supported(SpriteBatch batch) {
            if (batch == null) { return true; }
            SpriteSortMode sort = batch._sortMode; DepthStencilState state = batch._depthStencilState;
            return (sort == SpriteSortMode.Deferred || sort == SpriteSortMode.Immediate) && (state == null || !state.DepthBufferEnable && !state.StencilEnable);
        }
        internal static Matrix MatrixOf(SpriteBatch batch) => batch == null ? Matrix.Identity : batch._matrix ?? Matrix.Identity;
        internal SpriteBatchPause(SpriteBatch batch) {
            this.batch = batch;
            if (batch == null) { sort = default; blend = null; sampler = null; depth = null; rasterizer = null; shader = default; transform = null; return; }
            sort = batch._sortMode; blend = batch._blendState; sampler = batch._samplerState; depth = batch._depthStencilState; rasterizer = batch._rasterizerState; shader = batch._effect; transform = batch._matrix;
            batch.End();
        }
        public void Dispose() {
            if (batch == null) { return; }
            batch.Begin(sort, blend, sampler, depth, rasterizer, shader.Effect, transform); batch.SwapEffect(shader);
        }
    }
}
