using System;
using System.IO;
using System.Runtime.InteropServices;
using Barotrauma;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Vostok.Vehicles.Core;
using static Vostok.Vehicles.TruckDashboardCalibration;

namespace Vostok.Vehicles;

// A private depth pass is prepared before GUI.SpriteBatch. Never switch targets
// inside the active GUI batch. All poses and pick volumes share BOV bind space.
internal sealed class TruckDashboard4310 : IDisposable
{
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct Vertex : IVertexType
    {
        internal Vector3 Position, Normal;
        internal Vector2 UV;
        internal Color Tangent;
        private static readonly VertexDeclaration Format = new(
            new VertexElement(0, VertexElementFormat.Vector3, VertexElementUsage.Position, 0),
            new VertexElement(12, VertexElementFormat.Vector3, VertexElementUsage.Normal, 0),
            new VertexElement(24, VertexElementFormat.Vector2, VertexElementUsage.TextureCoordinate, 0),
            new VertexElement(32, VertexElementFormat.Color, VertexElementUsage.Color, 0));
        VertexDeclaration IVertexType.VertexDeclaration => Format;
    }

    private struct Node
    {
        internal int Start, Triangles;
        internal Vector3 Pivot;
        internal BoundingBox Bounds;
        internal Matrix World;
        internal bool Hidden;
    }

    private const int Switch = 10, Lamp = 17, Dial = 32, Glass = 40, Mount = 41;
    private readonly Node[] nodes = new Node[Mount + 1];
    private readonly RenderTargetSnapshot targets = new();
    private readonly GraphicsDevice device;
    private readonly Matrix view = Matrix.CreateLookAt(new Vector3(0, 0, 3.4f), Vector3.Zero, Vector3.Up);
    private readonly Matrix projection = Matrix.CreatePerspectiveFieldOfView(2 * MathF.Atan(.253f / 3.4f),
        Width / (float)Height, .5f, 6);
    private readonly BlendState glassBlend = new()
    {
        ColorSourceBlend = Blend.One, ColorDestinationBlend = Blend.InverseSourceAlpha,
        AlphaSourceBlend = Blend.One, AlphaDestinationBlend = Blend.InverseSourceAlpha
    };
    private Effect fx;
    private readonly Vector4[] filaments = new Vector4[12];
    private EffectParameter lampSources, eyePosition, viewProjection;
    private EffectParameter world, cabin, pivot, bulb, paint, occluders, radiance, glow, pixelSize;
    private EffectPass depthPass, mountPass, metalPass, dialPass, bulbPass, glassPass, scatterPass, resolvePass;
    private static readonly VertexPositionTexture[] Quad =
    [
        new(new Vector3(-1, 1, 0), new Vector2(0, 0)),
        new(new Vector3(1, 1, 0), new Vector2(1, 0)),
        new(new Vector3(-1, -1, 0), new Vector2(0, 1)),
        new(new Vector3(1, -1, 0), new Vector2(1, 1))
    ];
    private Texture2D enamel, surface, tangent, dials, cabinMap, finish;
    private VertexBuffer vertices;
    private RenderTarget2D picture, scene, highlights, shadow;
    internal RenderTarget2D Picture => picture;
    private DashboardSpring yaw, tilt, bounce;
    private float lastStroke, phase;
    private bool ready;

    internal TruckDashboard4310(GraphicsDevice graphics, string vehicleRoot)
    {
        device = graphics;
        string folder = Path.Combine(vehicleRoot, "UI", "Truck");
        string assets = Path.Combine(folder, "Dashboard3D");
        try
        {
            fx = VehicleGpuEffect.Load(device, vehicleRoot, "dashboard4310");
            world = fx.Parameters["World"];
            viewProjection = fx.Parameters["ViewProjection"];
            eyePosition = fx.Parameters["EyePosition"];
            mountPass = fx.Techniques["MountPass"].Passes[0];
            cabin = fx.Parameters["Cabin"];
            pivot = fx.Parameters["Pivot"];
            lampSources = fx.Parameters["Filaments"];
            bulb = fx.Parameters["Bulb"];
            paint = fx.Parameters["Paint"];
            occluders = fx.Parameters["Occluders"];
            radiance = fx.Parameters["Radiance"];
            glow = fx.Parameters["Glow"];
            pixelSize = fx.Parameters["PixelSize"];
            depthPass = fx.Techniques["DepthPass"].Passes[0];
            scatterPass = fx.Techniques["ScatterPass"].Passes[0];
            resolvePass = fx.Techniques["ResolvePass"].Passes[0];
            metalPass = fx.Techniques["MetalPass"].Passes[0];
            dialPass = fx.Techniques["DialPass"].Passes[0];
            bulbPass = fx.Techniques["BulbPass"].Passes[0];
            glassPass = fx.Techniques["GlassPass"].Passes[0];
            dials = Load(folder, "c4310.png", 992);
            enamel = Load(assets, "enamel.png");
            surface = Load(assets, "surface.png");
            tangent = Load(assets, "tangent.png");
            cabinMap = Load(assets, "cabin.png", 1024);
            finish = Load(assets, "finish.png", 1024);
            fx.Parameters["CabMap"].SetValue(cabinMap);
            fx.Parameters["FinishMap"].SetValue(finish);
            fx.Parameters["Surface"].SetValue(surface);
            fx.Parameters["TangentMap"].SetValue(tangent);
            ReadMesh(Path.Combine(assets, "panel.bovmesh"));
        }
        catch { Dispose(); throw; }
    }

    private Texture2D Load(string directory, string name, int height = 2048)
    {
        string file = Path.Combine(directory, name);
        using var stream = File.OpenRead(file);
        Texture2D texture = TextureLoader.FromStream(stream, file, compress: false, handleExceptions: false);
        if (texture != null && !ReferenceEquals(texture, TextureLoader.PlaceHolderTexture))
        {
            if (texture.GraphicsDevice == device && texture.Width == 2048 && texture.Height == height) return texture;
            texture.Dispose();
        }
        throw new InvalidDataException(file);
    }

    private void ReadMesh(string path)
    {
        using BinaryReader input = new(File.OpenRead(path));
        int count = VehicleMeshContract.ReadHeader(input), total = 0;
        if (count != nodes.Length) throw new InvalidDataException("Dashboard node count");
        var data = new Vertex[(int)Math.Min(VehicleMeshContract.MaximumVertices, input.BaseStream.Length / VehicleMeshContract.VertexBytes)];
        for (int i = 0; i < count; i++)
        {
            int start = total;
            var header = VehicleMeshContract.ReadPart(input, i, ref total);
            if (header.Index != i || header.Kind != 0) throw new InvalidDataException("Dashboard node order");
            Vector3 min = new(float.MaxValue), max = new(float.MinValue);
            for (int j = start; j < total; j++)
            {
                var v = VehicleMeshContract.ReadVertex(input);
                min = Vector3.Min(min, v.Position);
                max = Vector3.Max(max, v.Position);
                data[j] = new Vertex { Position = v.Position, Normal = v.Normal, UV = v.UV,
                    Tangent = new Color { PackedValue = v.Occlusion } };
            }
            nodes[i] = new Node { Start = start, Triangles = header.Vertices / 3, Pivot = header.Pivot,
                Bounds = new BoundingBox(min, max), World = Matrix.Identity };
        }
        VehicleMeshContract.ReadEnd(input);
        vertices = new VertexBuffer(device, typeof(Vertex), total, BufferUsage.WriteOnly);
        vertices.SetData(data, 0, total);
    }

    internal void Reset()
    {
        ready = false;
        yaw = tilt = bounce = default;
        lastStroke = phase = 0;
    }

    public void Dispose()
    {
        Reset();
        picture?.Dispose();
        shadow?.Dispose();
        scene?.Dispose();
        highlights?.Dispose();
        vertices?.Dispose();
        glassBlend.Dispose();
        fx?.Dispose();
        enamel?.Dispose();
        surface?.Dispose();
        tangent?.Dispose();
        cabinMap?.Dispose();
        finish?.Dispose();
        dials?.Dispose();
        picture = null;
    }

    internal int Pick(Vector2 mouse, Rectangle dock)
    {
        if (!ready || !dock.Contains((int)mouse.X, (int)mouse.Y)) return -1;
        Viewport vp = new(dock.X, dock.Y, dock.Width, dock.Height);
        int hit = -1;
        float best = float.MaxValue;
        for (int i = 0; i < 7; i++)
        {
            ref readonly Node node = ref nodes[Switch + i];
            // Unproject straight into each moving part's bind frame. A local
            // AABB in this space is the animated OBB in the camera's frame.
            Vector3 a = vp.Unproject(new Vector3(mouse, 0), projection, view, node.World);
            Vector3 b = vp.Unproject(new Vector3(mouse, 1), projection, view, node.World);
            Ray ray = new(a, Vector3.Normalize(b - a));
            Vector3 pad = new(.004f, .004f, .001f);
            BoundingBox box = new(node.Bounds.Min - pad, node.Bounds.Max + pad);
            float? distance = ray.Intersects(box);
            if (i < 2)
            {
                // The fixed hinge remains accessible even when the grip points away.
                float? pin = ray.Intersects(new BoundingSphere(node.Pivot, .022f));
                if (pin.HasValue && (!distance.HasValue || pin.Value < distance.Value)) distance = pin;
            }
            if (distance is float d && d < best) { best = d; hit = i; }
        }
        return hit;
    }

    private void Hand(int index, float? measurement, float degrees, in Matrix rig)
    {
        ref Node n = ref nodes[index];
        n.Hidden = !measurement.HasValue;
        float angle = -degrees * Radians;
        n.World = MeshArticulation.About(n.Pivot, Matrix.CreateRotationZ(angle)) * rig;
    }

    private void Pose(Rectangle dock, in Truck4310Signals s, TruckDashboardControls controls, float stroke, float dt)
    {
        Vector2 cursor = PlayerInput.MousePosition;
        float x = Math.Clamp((cursor.X - dock.Center.X) / dock.Width, -.7f, .7f);
        float y = Math.Clamp((cursor.Y - dock.Center.Y) / dock.Height, -.7f, .7f);
        float engine = s.Rpm is > 500 ? s.Rpm.Value : 0;
        if (dt is > 0 and < .3f) phase = (phase + engine * dt * .10471976f) % MathHelper.TwoPi;
        float shake = engine > 0 ? MathF.Sin(phase) * .00029f : 0;
        float deflection = ready && dt is > 0 and < .3f ? Math.Clamp((stroke - lastStroke) / dt, -1.6f, 1.6f) : 0;
        lastStroke = stroke;
        float kick = bounce.Step(deflection, dt, 3.55f, .54f);
        float yawAngle = yaw.Step(-x * .052f, dt, 2.4f, .93f);
        float pitchAngle = tilt.Step(-y * .046f, dt, 2.3f, .93f) + .002f * kick;
        // The narrow HUD camera preserves pick precision. Specularity sees the driver's
        // physical eye distance and the same damped head motion as the instrument rig.
        eyePosition.SetValue(new Vector3(-yawAngle * 2.55f, .09f + pitchAngle * 2.1f, 1.03f));
        Matrix rig = Matrix.CreateRotationY(yawAngle)
            * Matrix.CreateRotationX(pitchAngle)
            * Matrix.CreateTranslation(shake * .38f, shake + kick * .0016f, 0);
        for (int i = 0; i < nodes.Length; i++) nodes[i].World = rig;
        Hand(1, s.Speed, Speed(s.Speed.GetValueOrDefault()), rig);
        Hand(2, s.Rpm, Rpm(s.Rpm.GetValueOrDefault()), rig);
        Hand(3, s.AirPressure, LeftAir(s.AirPressure.GetValueOrDefault()), rig);
        Hand(4, s.BrakeAir1, BrakeCircuitTop(s.BrakeAir1.GetValueOrDefault()), rig);
        Hand(5, s.BrakeAir2, BrakeCircuitBottom(s.BrakeAir2.GetValueOrDefault()), rig);
        Hand(6, s.OilPressure, Oil(s.OilPressure.GetValueOrDefault()), rig);
        Hand(7, s.Fuel, Fuel(s.Fuel.GetValueOrDefault()), rig);
        Hand(8, s.Amps, Amps(s.Amps.GetValueOrDefault()), rig);
        Hand(9, s.Temperature, Temperature(s.Temperature.GetValueOrDefault()), rig);
        for (int i = 0; i < 7; i++)
        {
            ref Node n = ref nodes[Switch + i];
            float value = controls.AngleOrTravel[i];
            Matrix articulation = i switch
            {
                < 2 => MeshArticulation.About(n.Pivot, Matrix.CreateRotationX(value)),
                3 => MeshArticulation.About(n.Pivot, Matrix.CreateRotationZ(value)),
                _ => Matrix.CreateTranslation(0, 0, value)
            };
            n.World = articulation * rig;
        }
    }

    private void DrawNode(int index, EffectPass pass)
    {
        ref readonly Node n = ref nodes[index];
        if (n.Hidden) return;
        world.SetValue(n.World);
        pass.Apply();
        device.DrawPrimitives(PrimitiveType.TriangleList, n.Start, n.Triangles);
    }

    private void DrawParts(TruckDashboardControls controls, float night, float flood, float heat)
    {
        device.SetVertexBuffer(vertices);
        device.RasterizerState = RasterizerState.CullNone;
        device.DepthStencilState = DepthStencilState.Default;
        device.BlendState = BlendState.Opaque;
        for (int j = 0; j < filaments.Length; j++)
        {
            Vector3 lens = nodes[Lamp + j].Pivot;
            filaments[j] = new Vector4(lens.X, lens.Y, controls.Heat[j], 0);
        }
        lampSources.SetValue(filaments);
        paint.SetValue(enamel);
        cabin.SetValue(new Vector4(1 - night, flood, heat, 0));
        DrawNode(0, metalPass);
        for (int i = Switch; i < Lamp; i++) DrawNode(i, metalPass);
        cabin.SetValue(new Vector4(1 - night, flood, heat, .13f + flood * .76f));
        for (int i = 1; i < Switch; i++) DrawNode(i, metalPass);
        paint.SetValue(dials);
        for (int i = Dial; i < Glass; i++)
        {
            Vector3 centre = nodes[i].Pivot;
            centre.Z = nodes[i].Bounds.Max.X - centre.X;
            pivot.SetValue(centre);
            DrawNode(i, dialPass);
        }
        for (int i = Lamp; i < Dial; i++)
        {
            int j = i - Lamp;
            Vector3 tint = j switch
            {
                1 or 2 => new Vector3(.28f, .59f, .16f),
                0 or 3 or 4 or 5 or 6 => new Vector3(1, .32f, .046f),
                _ => new Vector3(.82f, .055f, .014f)
            };
            bulb.SetValue(new Vector4(tint, controls.Heat[j]));
            pivot.SetValue(nodes[i].Pivot);
            DrawNode(i, bulbPass);
        }
        DrawNode(Mount, mountPass);
        // Select the crown by its outward normal in the shader on both backends.
        device.DepthStencilState = DepthStencilState.DepthRead;
        device.BlendState = glassBlend;
        DrawNode(Glass, glassPass);
    }

    private void EnsureTargets(int width, int height)
    {
        if (picture != null && picture.Width == width && picture.Height == height) return;
        picture?.Dispose();
        scene?.Dispose();
        highlights?.Dispose();
        shadow ??= new RenderTarget2D(device, 1536, 768, false, SurfaceFormat.Single, DepthFormat.Depth24);
        // Supersample in each axis, respecting the 4096-wide GL target limit.
        // Add MSAA for subpixel triangles at ordinary HUD sizes.
        int samples = width <= 1168 ? 4 : width <= 1872 ? 2 : 0;
        int sx = Math.Min(width * 2, 4096);
        try
        {
            scene = new RenderTarget2D(device, sx, height * 2, false, SurfaceFormat.HalfVector4,
                DepthFormat.Depth24, samples, RenderTargetUsage.DiscardContents);
        }
        catch (Exception ex) when (samples > 0 && ex is (NotSupportedException or ArgumentException))
        {
            scene = new RenderTarget2D(device, sx, height * 2, false, SurfaceFormat.HalfVector4, DepthFormat.Depth24);
        }
        highlights = new RenderTarget2D(device, Math.Max(1, width / 3), Math.Max(1, height / 3), false,
            SurfaceFormat.HalfVector4, DepthFormat.None);
        picture = new RenderTarget2D(device, width, height, false, SurfaceFormat.Color, DepthFormat.None);
        pixelSize.SetValue(new Vector2(1f / width, 1f / height));
    }

    private void CastShadows()
    {
        device.SetRenderTarget(shadow);
        device.Clear(ClearOptions.Target | ClearOptions.DepthBuffer, Color.White, 1, 0);
        device.RasterizerState = RasterizerState.CullNone;
        device.DepthStencilState = DepthStencilState.Default;
        device.BlendState = BlendState.Opaque;
        device.SetVertexBuffer(vertices);
        // A missing sender also removes its caster. Transparent glass admits the key.
        for (int i = 0; i < Dial; i++) DrawNode(i, depthPass);
        DrawNode(Mount, depthPass);
    }

    private void Resolve()
    {
        device.SetRenderTarget(highlights);
        device.DepthStencilState = DepthStencilState.None;
        device.BlendState = BlendState.Opaque;
        device.RasterizerState = RasterizerState.CullNone;
        radiance.SetValue(scene);
        scatterPass.Apply();
        device.DrawUserPrimitives(PrimitiveType.TriangleStrip, Quad, 0, 2);
        device.SetRenderTarget(picture);
        glow.SetValue(highlights);
        resolvePass.Apply();
        device.DrawUserPrimitives(PrimitiveType.TriangleStrip, Quad, 0, 2);
    }

    // The central plate retains the calibrated viewport. Extra render area on each
    // side includes the heater ducts, brow and skirt, without rescaling input.
    internal static Rectangle Surround(Rectangle dock)
    {
        dock.Inflate((int)MathF.Round(dock.Width * SideMargin), (int)MathF.Round(dock.Height * VerticalMargin));
        return dock;
    }

    internal void Render(Rectangle dock, in Truck4310Signals signals, TruckDashboardControls controls,
        float night, float flood, float heat, float stroke, float dt)
    {
        Pose(dock, in signals, controls, stroke, dt);
        var frame = Surround(dock);
        EnsureTargets(frame.Width, frame.Height);
        viewProjection.SetValue(view * projection * Matrix.CreateScale(
            dock.Width / (float)frame.Width, dock.Height / (float)frame.Height, 1));
        targets.Capture(device);
        var viewport = device.Viewport;
        var scissor = device.ScissorRectangle;
        var blend = device.BlendState;
        var depth = device.DepthStencilState;
        var raster = device.RasterizerState;
        var indices = device.Indices;
        var t0 = device.Textures[0]; var t1 = device.Textures[1]; var t2 = device.Textures[2];
        var s0 = device.SamplerStates[0]; var s1 = device.SamplerStates[1]; var s2 = device.SamplerStates[2];
        var t3 = device.Textures[3];
        var s3 = device.SamplerStates[3];
        var t4 = device.Textures[4]; var t5 = device.Textures[5];
        var s4 = device.SamplerStates[4]; var s5 = device.SamplerStates[5];
        try
        {
            CastShadows();
            device.SetRenderTarget(scene);
            occluders.SetValue(shadow);
            device.Clear(ClearOptions.Target | ClearOptions.DepthBuffer, Color.Transparent, 1, 0);
            DrawParts(controls, night, flood, heat);
            Resolve();
            ready = true;
        }
        finally
        {
            targets.Restore(device);
            device.Viewport = viewport;
            device.ScissorRectangle = scissor;
            device.BlendState = blend;
            device.DepthStencilState = depth;
            device.RasterizerState = raster;
            device.SetVertexBuffer(null);
            device.Indices = indices;
            device.SamplerStates[0] = s0; device.SamplerStates[1] = s1; device.SamplerStates[2] = s2;
            device.SamplerStates[4] = s4; device.SamplerStates[5] = s5;
            device.Textures[4] = t4; device.Textures[5] = t5;
            device.SamplerStates[3] = s3; device.Textures[3] = t3;
            device.Textures[0] = t0; device.Textures[1] = t1; device.Textures[2] = t2;
        }
    }
}
