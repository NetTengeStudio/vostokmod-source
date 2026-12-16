using System;
using System.IO;
using Barotrauma;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Rotorcraft;
using FarseerPhysics;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace Vostok.Vehicles;

internal static partial class VehicleMeshRenderer
{
    private sealed class Ghost : IDisposable
    {
        internal readonly VehicleGeometry Geometry;
        internal readonly RotorcraftRuntime Pose;
        internal readonly string ContentRoot;
        internal readonly float ItemScale;
        internal Vector2 Position;
        internal float Rotation;
        internal bool Ready;
        internal readonly Frame Frame = new();
        private readonly float[] rendered = new float[RotorcraftPose.Floats];
        private bool renderedKnown;

        internal Ghost(VehicleGeometry geometry, RotorcraftSpec spec, float worldScale, string contentRoot)
        {
            Geometry = geometry; ContentRoot = contentRoot;
            Pose = new RotorcraftRuntime(spec, 0u) { WorldScale = worldScale };
            ItemScale = worldScale * geometry.NominalScale;
        }

        internal bool Changed(in RotorcraftPose pose)
        {
            Span<float> current = stackalloc float[RotorcraftPose.Floats];
            pose.Write(current);
            if (renderedKnown && current.SequenceEqual(rendered) && Frame.Target is { IsDisposed: false, IsContentLost: false }) return false;
            current.CopyTo(rendered); renderedKnown = true;
            return true;
        }

        public void Dispose() { Frame.Dispose(); Ready = false; renderedKnown = false; }
    }

    internal static object CreateGhost(VehicleGeometry geometry, RotorcraftSpec spec, float worldScale, string contentRoot) => new Ghost(geometry, spec, worldScale, contentRoot);

    internal static void DisposeGhost(object handle) { if (handle is Ghost ghost) ghost.Dispose(); }

    internal static bool PrepareGhost(GraphicsDevice graphics, object handle, ReadOnlySpan<float> sample, float dt, float zoom)
    {
        if (graphics == null || handle is not Ghost ghost || !RotorcraftPose.Read(sample, out RotorcraftPose pose) ||
            Failed.Contains((ghost.Geometry, false)) || ghost.Geometry.MeshFile == null) return false;
        pose.Apply(ghost.Pose);
        ghost.Position = ConvertUnits.ToDisplayUnits(pose.Position);
        ghost.Rotation = pose.Rotation;
        if (!ghost.Changed(in pose) && ghost.Ready && ghost.Pose.State.Power.RotorSpeed <= 0f) return true;
        RenderTargetSnapshot targets = PreparedTargets;
        targets.Capture(graphics);
        Viewport viewport = graphics.Viewport;
        BlendState blend = graphics.BlendState; DepthStencilState depth = graphics.DepthStencilState;
        RasterizerState raster = graphics.RasterizerState; SamplerState sampler = graphics.SamplerStates[0], secondSampler = graphics.SamplerStates[1];
        Texture firstTexture = graphics.Textures[0], secondTexture = graphics.Textures[1];
        try
        {
            EnsureGraphicsDevice(graphics);
            EnsureSurface(graphics, ghost.ContentRoot);
            Model model = Load(graphics, ghost.Geometry);
            Frame frame = ghost.Frame;
            int divisor = PictureResolution.Select(ghost.ItemScale / ghost.Geometry.NominalScale * MathF.Max(.05f, zoom), frame.ResolutionDivisor);
            int width = PictureResolution.Extent(model.Picture.Width, divisor), height = PictureResolution.Extent(model.Picture.Height, divisor);
            if (frame.Target == null || frame.Target.IsDisposed || frame.Target.Width != width || frame.Target.Height != height)
            {
                frame.Target?.Dispose();
                frame.Target = new RenderTarget2D(graphics, width, height, false, SurfaceFormat.Color, DepthFormat.Depth24);
            }
            frame.ResolutionDivisor = divisor;
            frame.Picture = model.Picture;
            frame.LightDirection = DefaultLightDirection; frame.LightColor = DefaultLightColor; frame.Ambient = DefaultAmbient;
            frame.SkyAmbient = DefaultSkyAmbient; frame.GroundBounce = DefaultGroundBounce; frame.LightReady = true;
            BuildGhostCommands(model, ghost);
            Render(graphics, model, ghost.Geometry, 30f, 30f, frame, frame.Target);
            ghost.Ready = true;
            return true;
        }
        catch (Exception error) when (error is InvalidDataException or IOException or NotSupportedException or ArgumentException or InvalidOperationException)
        {
            if (error is InvalidDataException or FileNotFoundException or DirectoryNotFoundException) Failed.Add((ghost.Geometry, false));
            ghost.Ready = false;
            Vostok.Core.ModLog.Error("BOV_3D ghost unavailable for " + ghost.Geometry.Name + ": " + error.Message);
            return false;
        }
        finally
        {
            targets.Restore(graphics); graphics.Viewport = viewport;
            graphics.BlendState = blend; graphics.DepthStencilState = depth; graphics.RasterizerState = raster;
            graphics.SamplerStates[0] = sampler; graphics.SamplerStates[1] = secondSampler;
            graphics.Textures[0] = firstTexture; graphics.Textures[1] = secondTexture;
            graphics.SetVertexBuffer(null);
        }
    }

    internal static bool DrawGhost(SpriteBatch batch, object handle, Color color, float depth)
    {
        if (handle is not Ghost ghost || !ghost.Ready || ghost.Frame.Target is not { IsDisposed: false }) return false;
        batch.Draw(ghost.Frame.Target, new Vector2(ghost.Position.X, -ghost.Position.Y), null, color, -ghost.Rotation, PictureOrigin(ghost.Frame),
            PictureScale(ghost.Frame, ghost.ItemScale / ghost.Geometry.NominalScale), SpriteEffects.None, depth);
        return true;
    }

    private static void BuildGhostCommands(Model model, Ghost ghost)
    {
        Frame frame = ghost.Frame;
        frame.Commands.Clear();
        RotorcraftRuntime rotor = ghost.Pose;
        VehicleGeometry geometry = ghost.Geometry;
        float units = geometry.NominalScale / 100;
        Matrix orientation = Orientation(rotor, ghost.Rotation);
        RotorVisualMotion main = new(rotor, 0, 0), tail = new(rotor, 1, 0);
        foreach (Part part in model.Parts)
        {
            if (part.Count == 0 || part.Kind == 9) continue;
            if (MeshArticulation.IsRotor(part.Kind))
            {
                RotorVisualMotion motion = part.Wheel == 0 ? main : tail;
                if (part.Kind == MeshArticulation.RotorDisc)
                {
                    if (motion.Blur <= .006f) continue;
                    motion.Exposure(rotor, part.Wheel, out Vector4 blur, out Vector4 anglesA, out Vector4 anglesB);
                    frame.Commands.Add(new DrawCommand(part, RotorPose(part, rotor, orientation, 0f), part.Buffer, part.Count, 0f, .99f, blur, anglesA, anglesB));
                }
                else
                {
                    float fade = part.Kind == MeshArticulation.RotorBlade ? 1f - motion.Blur : 1f;
                    if (fade > .01f) frame.Commands.Add(new DrawCommand(part, RotorPose(part, rotor, orientation, motion.Phase), part.Buffer, part.Count, 0f, fade));
                }
                continue;
            }
            var shape = new MeshArticulation.PartShape(part.Kind, part.Wheel, part.Pivot, part.Min, part.Max);
            Matrix articulation = part.Kind switch
            {
                MeshArticulation.GearLeg or GearRig.WheelPart or GearRig.CarrierPart or GearRig.ShockOuterPart or GearRig.ShockInnerPart or GearRig.DoorPart or GearRig.FixedPart or GearRig.ActuatorOuterPart or GearRig.ActuatorInnerPart
                    when (uint)part.Wheel < (uint)rotor.Spec.Gear.Length => GearPose(part, rotor),
                2 or 4 => MeshArticulation.Gun(shape, 0f, 0f),
                MeshArticulation.LauncherBody or MeshArticulation.LauncherRound => MeshArticulation.Launcher(part.Pivot, 0f),
                MeshArticulation.Sight => MeshArticulation.SightBall(part.Pivot, part.Wheel == 1, 0f, 0f),
                (int)VehicleMeshPartKind.Radar => MeshArticulation.Radar(part.Pivot, 0f),
                _ => Matrix.Identity
            };
            if (TurretPart(part, geometry)) articulation *= MeshArticulation.Turret(geometry.Gun.Mount * units, 0f);
            frame.Commands.Add(new DrawCommand(part, articulation * orientation, part.Buffer, part.Count));
        }
    }
}
