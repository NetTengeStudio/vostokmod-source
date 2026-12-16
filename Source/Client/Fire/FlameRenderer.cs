using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Vostok.Rendering;

namespace Vostok.Fire {

    public struct FlameFrame {
        public Vector2 Mouth;
        public float Radius, Length;
        public float Clock, PuffHertz, Vigour, MetresPerPixel, Seed;
        public Vector2 Wind;
        public float EmberChance, SmokeOpacity, EmberBrightness;
        public int EmberSlots, SmokeSlots;
    }

    internal sealed class FlameRenderer : IDisposable {
        internal const int MaxEmbers = 96, MaxSmoke = 24;
        private struct Vertex : IVertexType {
            private static readonly VertexDeclaration declaration = new VertexDeclaration(new VertexElement(0, VertexElementFormat.Vector4, VertexElementUsage.Position, 0));
            public Vector4 Position;
            VertexDeclaration IVertexType.VertexDeclaration => declaration;
        }
        private static readonly BlendState Glow = new BlendState { ColorSourceBlend = Blend.One, ColorDestinationBlend = Blend.One, AlphaSourceBlend = Blend.Zero, AlphaDestinationBlend = Blend.One };
        private static readonly BlendState GlowScaled = new BlendState { ColorSourceBlend = Blend.BlendFactor, ColorDestinationBlend = Blend.One, AlphaSourceBlend = Blend.Zero, AlphaDestinationBlend = Blend.One };
        private readonly GraphicsDevice device;
        private readonly Effect effect;
        private readonly EffectParameter transform, rig, beat, air, soot, heat;
        private readonly VertexBuffer flame, embers, smoke;
        private readonly IndexBuffer indices;

        internal FlameRenderer(GraphicsDevice device, byte[] shader) {
            this.device = device;
            effect = new Effect(device, shader);
            try {
                transform = Param("MatrixTransform"); rig = Param("Rig"); beat = Param("Beat"); air = Param("Air"); soot = Param("Soot"); heat = Param("Heat");
                flame = Slots(1); embers = Slots(MaxEmbers); smoke = Slots(MaxSmoke);
                var order = new short[MaxEmbers * 6];
                for (int i = 0; i < MaxEmbers; i++) { int v = i * 4, o = i * 6; order[o] = (short)v; order[o + 1] = (short)(v + 1); order[o + 2] = (short)(v + 2); order[o + 3] = (short)(v + 2); order[o + 4] = (short)(v + 1); order[o + 5] = (short)(v + 3); }
                indices = new IndexBuffer(device, IndexElementSize.SixteenBits, order.Length, BufferUsage.WriteOnly); indices.SetData(order);
            } catch { Dispose(); throw; }
        }
        private EffectParameter Param(string name) => effect.Parameters[name] ?? throw new InvalidOperationException("MGFX parameter missing: " + name);

        private VertexBuffer Slots(int count) {
            var vertices = new Vertex[count * 4];
            for (int i = 0; i < count; i++)
                for (int k = 0; k < 4; k++) vertices[i * 4 + k].Position = new Vector4((k & 1) * 2 - 1, (k >> 1) * 2 - 1, i, 0);
            var buffer = new VertexBuffer(device, typeof(Vertex), vertices.Length, BufferUsage.WriteOnly); buffer.SetData(vertices);
            return buffer;
        }

        internal void DrawSmoke(in FlameFrame f, Matrix view) {
            if (f.SmokeSlots <= 0 || f.SmokeOpacity <= 0) return;
            using var pass = GraphicsPass.Capture(device);
            Prepare(f, view, "Smoke", BlendState.NonPremultiplied);
            device.SetVertexBuffer(smoke); device.Indices = indices;
            device.DrawIndexedPrimitives(PrimitiveType.TriangleList, 0, 0, Math.Min(f.SmokeSlots, MaxSmoke) * 2);
        }
        internal void DrawGlow(in FlameFrame f, Matrix view, float flameScale = 1f) {
            using var pass = GraphicsPass.Capture(device);
            Color priorFactor = device.BlendFactor;
            try {
                if (flameScale > 0.001f) {
                    BlendState flameBlend = flameScale >= 1f ? Glow : GlowScaled;
                    if (flameScale < 1f) { device.BlendFactor = new Color(flameScale, flameScale, flameScale, 1f); }
                    Prepare(f, view, "Flame", flameBlend);
                    device.SetVertexBuffer(flame); device.Indices = indices;
                    device.DrawIndexedPrimitives(PrimitiveType.TriangleList, 0, 0, 2);
                    if (flameScale > 1f) {
                        float extra = Math.Clamp(flameScale - 1f, 0f, 1f);
                        device.BlendFactor = new Color(extra, extra, extra, 1f);
                        device.BlendState = GlowScaled;
                        device.DrawIndexedPrimitives(PrimitiveType.TriangleList, 0, 0, 2);
                    }
                } else {
                    Prepare(f, view, "Flame", Glow);
                }
                int slots = f.EmberBrightness > 0.001f ? Math.Min(f.EmberSlots, MaxEmbers) : 0;
                if (slots <= 0) return;
                device.BlendState = Glow;
                effect.CurrentTechnique = effect.Techniques["Sparks"]; effect.CurrentTechnique.Passes[0].Apply();
                device.SetVertexBuffer(embers);
                device.DrawIndexedPrimitives(PrimitiveType.TriangleList, 0, 0, slots * 2);
            } finally {
                device.BlendFactor = priorFactor;
            }
        }
        private void Prepare(in FlameFrame f, Matrix view, string technique, BlendState blend) {
            transform.SetValue(view * Matrix.CreateOrthographicOffCenter(0, device.Viewport.Width, device.Viewport.Height, 0, 0, 1));
            rig.SetValue(new Vector4(f.Mouth, f.Radius, f.Length));
            beat.SetValue(new Vector4(f.Clock, f.PuffHertz, f.Vigour, f.MetresPerPixel));
            air.SetValue(new Vector4(f.Wind, f.Seed, f.EmberChance));
            soot.SetValue(new Vector4(f.SmokeOpacity, f.SmokeSlots, f.EmberBrightness, 0));
            heat.SetValue(new Vector4(FlameModel.FlameTipKelvin, FlameModel.FlameBaseKelvin, FlameModel.EmberCoolKelvin, FlameModel.LeanPerWind));
            device.BlendState = blend; device.DepthStencilState = DepthStencilState.None; device.RasterizerState = RasterizerState.CullNone;
            effect.CurrentTechnique = effect.Techniques[technique]; effect.CurrentTechnique.Passes[0].Apply();
        }

        public void Dispose() { flame?.Dispose(); embers?.Dispose(); smoke?.Dispose(); indices?.Dispose(); effect?.Dispose(); }
    }
}
