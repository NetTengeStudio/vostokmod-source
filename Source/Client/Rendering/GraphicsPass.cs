using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace Vostok.Rendering {
    // One graphics-thread stack. Scopes are not a substitute for re-binding vertex streams
    // and effects at the next owner. Off-screen callers may only leave targets whose
    // remaining valid pixels they don't need (or which use PreserveContents).
    public readonly struct GraphicsPass : IDisposable {
        private const int TargetLimit = 8, SlotLimit = 16, DepthLimit = 16;

        private sealed class State {
            internal GraphicsDevice Device;
            internal readonly RenderTargetBinding[][] ByCount = TargetStorage();
            internal RenderTargetBinding[] Targets;
            internal Viewport Viewport;
            internal Rectangle Scissor;
            internal BlendState Blend;
            internal Color BlendFactor;
            internal DepthStencilState Depth;
            internal RasterizerState Rasterizer;
            internal IndexBuffer Indices;
            internal readonly SamplerState[] Samplers = new SamplerState[SlotLimit];
            internal readonly Texture[] Textures = new Texture[SlotLimit];
            internal int TextureSlots;
            internal long Generation;
        }

        private static readonly State[] stack = MakeStack();
        private static readonly RenderTargetBinding[][] queryTargets = TargetStorage();
        private static int depth;
        private readonly int slot;
        private readonly long generation;

        private static RenderTargetBinding[][] TargetStorage() {
            var storage = new RenderTargetBinding[TargetLimit + 1][];
            storage[0] = Array.Empty<RenderTargetBinding>();
            for (int i = 1; i < storage.Length; ++i) storage[i] = new RenderTargetBinding[i];
            return storage;
        }

        private static State[] MakeStack() {
            var states = new State[DepthLimit];
            for (int i = 0; i < states.Length; ++i) states[i] = new State();
            return states;
        }

        private GraphicsPass(int slot, long generation) { this.slot = slot; this.generation = generation; }

        internal static void Prewarm() => GC.KeepAlive(stack);

        public static GraphicsPass Capture(GraphicsDevice device) => Capture(device, 1);
        public static GraphicsPass Capture(GraphicsDevice device, int textureSlots) => Save(device, textureSlots, true);

        // Only for passes guaranteed to draw directly into the currently bound target.
        // Never restore/rebind render targets here: their current contents belong to the caller.
        internal static GraphicsPass CaptureInPlace(GraphicsDevice device, int textureSlots) =>
            Save(device, textureSlots, false);

        internal static bool IsCurrentTarget(GraphicsDevice device, Texture2D texture) {
            if (texture is not RenderTarget2D) return false;
            int count = device.RenderTargetCount;
            if (count == 0) return false;
            if ((uint)count > TargetLimit) return true; // Refuse to sample on an unrecognised layout.
            RenderTargetBinding[] bindings = queryTargets[count];
            device.GetRenderTargets(bindings);
            bool aliased = Contains(bindings, texture);
            Array.Clear(bindings);
            return aliased;
        }

        private static bool Contains(RenderTargetBinding[] bindings, Texture texture) {
            for (int i = 0; i < bindings.Length; ++i)
                if (ReferenceEquals(bindings[i].RenderTarget, texture)) return true;
            return false;
        }

        private static GraphicsPass Save(GraphicsDevice device, int textureSlots, bool includeTargets) {
            ArgumentNullException.ThrowIfNull(device);
            if ((uint)(textureSlots - 1) >= SlotLimit) throw new ArgumentOutOfRangeException(nameof(textureSlots));
            if (depth == DepthLimit) throw new InvalidOperationException("GPU pass nesting limit exceeded.");
            State state = stack[depth];
            if (includeTargets) {
                int count = device.RenderTargetCount;
                if ((uint)count > TargetLimit) throw new InvalidOperationException("Too many render targets to capture.");
                state.Targets = state.ByCount[count];
                if (count != 0) device.GetRenderTargets(state.Targets);
            }
            state.Device = device;
            state.Viewport = device.Viewport;
            state.Scissor = device.ScissorRectangle;
            state.Blend = device.BlendState;
            state.BlendFactor = device.BlendFactor;
            state.Depth = device.DepthStencilState;
            state.Rasterizer = device.RasterizerState;
            state.Indices = device.Indices;
            state.TextureSlots = textureSlots;
            for (int i = 0; i < textureSlots; ++i) {
                state.Samplers[i] = device.SamplerStates[i];
                state.Textures[i] = device.Textures[i];
            }
            return new GraphicsPass(depth++, ++state.Generation);
        }

        public void Dispose() {
            if (depth != slot + 1 || stack[slot].Generation != generation)
                throw new InvalidOperationException("GPU passes must be restored exactly once, in nesting order.");

            State state = stack[slot];
            GraphicsDevice device = state.Device;
            RenderTargetBinding[] targets = state.Targets;
            try {
                for (int i = 0; i < state.TextureSlots; ++i) device.Textures[i] = null;
                // The game's MonoGame fork compares texture+slice and early-outs if equal.
                if (targets != null) device.SetRenderTargets(targets);
                device.Viewport = state.Viewport;
                device.ScissorRectangle = state.Scissor;
                device.BlendState = state.Blend;
                device.BlendFactor = state.BlendFactor;
                device.DepthStencilState = state.Depth;
                device.RasterizerState = state.Rasterizer;
                device.Indices = state.Indices is { IsDisposed: false } ? state.Indices : null;
                for (int i = 0; i < state.TextureSlots; ++i) {
                    device.SamplerStates[i] = state.Samplers[i];
                    Texture tex = state.Textures[i];
                    if (tex is not { IsDisposed: false }) continue;
                    bool aliased = targets != null ? Contains(targets, tex) :
                        tex is RenderTarget2D renderTarget && IsCurrentTarget(device, renderTarget);
                    if (!aliased) device.Textures[i] = tex;
                }
            } finally {
                if (targets != null) Array.Clear(targets);
                state.Targets = null;
                Array.Clear(state.Textures, 0, state.TextureSlots);
                Array.Clear(state.Samplers, 0, state.TextureSlots);
                state.Device = null;
                state.Blend = null;
                state.Depth = null;
                state.Rasterizer = null;
                state.Indices = null;
                --depth;
            }
        }
    }
}
