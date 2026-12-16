using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace Vostok.Rendering {
    // Use at draw boundaries. The next owner binds its shaders and vertex streams explicitly.
    // A render target rebound here must preserve any pixels the next owner still needs.
    public readonly struct GraphicsPass : IDisposable {
        private sealed class State {
            internal GraphicsDevice Device;
            internal readonly RenderTargetBinding[][] ByCount = new RenderTargetBinding[9][];
            internal RenderTargetBinding[] Targets = Array.Empty<RenderTargetBinding>();
            internal Viewport Viewport;
            internal Rectangle Scissor;
            internal BlendState Blend;
            internal Color BlendFactor;
            internal DepthStencilState Depth;
            internal RasterizerState Rasterizer;
            internal IndexBuffer Indices;
            internal readonly SamplerState[] Samplers = new SamplerState[16];
            internal readonly Texture[] Textures = new Texture[16];
            internal int TextureSlots;
            internal long Generation;
        }
        private static readonly State[] stack = MakeStack();
        private static int depth;
        private readonly int slot;
        private readonly long generation;
        private static State[] MakeStack() { var states = new State[16]; for (int i = 0; i < states.Length; i++) { states[i] = new State(); } return states; }
        private GraphicsPass(int slot, long generation) { this.slot = slot; this.generation = generation; }
        public static GraphicsPass Capture(GraphicsDevice device) => Capture(device, 1);
        public static GraphicsPass Capture(GraphicsDevice device, int textureSlots) {
            if (device == null) { throw new ArgumentNullException(nameof(device)); }
            if (textureSlots < 1 || textureSlots > 16) throw new ArgumentOutOfRangeException(nameof(textureSlots));
            if (depth == stack.Length) { throw new InvalidOperationException("GPU pass nesting limit exceeded."); }
            State state = stack[depth]; int count = device.RenderTargetCount;
            if (count >= state.ByCount.Length) { throw new InvalidOperationException("Too many render targets to capture."); }
            state.Targets = state.ByCount[count] ??= new RenderTargetBinding[count];
            device.GetRenderTargets(state.Targets); state.Device = device; state.Viewport = device.Viewport; state.Scissor = device.ScissorRectangle;
            state.Blend = device.BlendState; state.BlendFactor = device.BlendFactor;
            state.Depth = device.DepthStencilState; state.Rasterizer = device.RasterizerState; state.Indices = device.Indices;
            state.TextureSlots = textureSlots;
            for (int i = 0; i < textureSlots; i++) { state.Samplers[i] = device.SamplerStates[i]; state.Textures[i] = device.Textures[i]; }
            state.Generation++;
            return new GraphicsPass(depth++, state.Generation);
        }
        public void Dispose() {
            if (depth != slot + 1 || stack[slot].Generation != generation) { throw new InvalidOperationException("GPU passes must be restored exactly once, in nesting order."); }
            State state = stack[slot]; GraphicsDevice device = state.Device;
            try {
                for (int i = 0; i < state.TextureSlots; i++) device.Textures[i] = null;
                device.SetRenderTargets(state.Targets); device.Viewport = state.Viewport; device.ScissorRectangle = state.Scissor;
                device.BlendState = state.Blend; device.BlendFactor = state.BlendFactor;
                device.DepthStencilState = state.Depth; device.RasterizerState = state.Rasterizer;
                device.Indices = state.Indices is { IsDisposed: false } ? state.Indices : null;
                for (int i = 0; i < state.TextureSlots; i++) { device.SamplerStates[i] = state.Samplers[i]; device.Textures[i] = state.Textures[i]; }
            } finally { Array.Clear(state.Targets); state.Targets = Array.Empty<RenderTargetBinding>(); Array.Clear(state.Textures, 0, state.TextureSlots); Array.Clear(state.Samplers, 0, state.TextureSlots); state.Device = null; state.Blend = null; state.Depth = null; state.Rasterizer = null; state.Indices = null; depth--; }
        }
    }
}
