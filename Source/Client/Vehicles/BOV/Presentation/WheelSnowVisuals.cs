using System;
using Barotrauma;
using Vostok.Weather;
using Vostok.Footsteps;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Effects;
using Vostok.Vehicles.Physics;
using Vostok.Weather.Snow;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Vec2 = Vostok.Core.Vec2;

namespace Vostok.Vehicles;

internal sealed class WheelSnowVisuals : IDisposable
{
    private const int TextureHeight = WheeledSnow.Axles * TreadSnow.WidthBands;
    private readonly Color[] pixels = new Color[TreadSnow.AngularCells * TextureHeight];
    [System.Runtime.CompilerServices.InlineArray(WheeledSnow.Axles)]
    private struct Axles { private WheelSnowFx first; }
    private Axles effects;
    internal readonly Vector4[] Arches = new Vector4[WheeledSnow.Axles];
    internal uint Revision { get; private set; }
    private uint uploadedRevision = uint.MaxValue;
    private Texture2D fieldTexture;
    private readonly Vector4[][] bins = [new Vector4[6], new Vector4[6], new Vector4[6]];
    private readonly Vector4[] profiles = new Vector4[WheeledSnow.Axles];
    private float crunchTravel;
    internal Vector4[] Bins(int axle) => bins[Math.Clamp(axle, 0, WheeledSnow.Axles - 1)];
    internal Vector4 Profile(int axle) => profiles[Math.Clamp(axle, 0, WheeledSnow.Axles - 1)];

    internal Texture2D EnsureTexture(GraphicsDevice graphics)
    {
        if (fieldTexture == null || fieldTexture.IsDisposed)
        {
            fieldTexture = new Texture2D(graphics, TreadSnow.AngularCells, TextureHeight, false, SurfaceFormat.Color);
            uploadedRevision = uint.MaxValue;
        }
        if (uploadedRevision != Revision)
        {
            if (ReferenceEquals(graphics.Textures[2], fieldTexture)) graphics.Textures[2] = null;
            fieldTexture.SetData(pixels);
            uploadedRevision = Revision;
        }
        return fieldTexture;
    }

    public void Dispose()
    {
        fieldTexture?.Dispose();
        fieldTexture = null;
    }

    internal void Coat(int axle, float load, Vector2 wheel, float radius, TreadSnowState tread, float angle, float wet)
    {
        const int n = TreadSnow.AngularCells;
        bool mapped = tread is { Authoritative: true };
        if (mapped) load = tread.TireSnowLoad[axle];
        Vector4 arch = new(wheel, radius, load * .42f);
        Vector4 profile = new(0, load, mapped ? 1f : 0f, load > 0 ? wet : 0);
        bool changed = Arches[axle] != arch || profiles[axle] != profile;
        if (!changed && (!mapped || load == 0)) return;
        Arches[axle] = arch;
        profiles[axle] = profile;
        int offset = mapped ? (int)MathF.Round((tread.Phase[axle] - angle) * (n / MathF.Tau)) % n : 0;
        Span<float> caps = stackalloc float[n / 2];
        caps.Clear();
        for (int w = 0; w < TreadSnow.WidthBands; w++)
        for (int t = 0; t < n; t++)
        {
            int row = axle * TreadSnow.Cells + w * n;
            TreadCell cell = mapped ? tread.Cells[row + (n + t + offset) % n] : new TreadCell { Groove = load };
            Color pixel = new(cell.Crown, cell.Groove, Math.Clamp(cell.Fracture, 0, 1), profile.W);
            changed |= pixels[row + t] != pixel;
            pixels[row + t] = pixel;
            caps[t / 2] = MathF.Max(caps[t / 2], cell.Crown);
        }
        if (!changed) return;
        for (int k = 0; k < 6; ++k)
            bins[axle][k] = new(caps[4*k], caps[4*k+1], caps[4*k+2], caps[4*k+3]);
        Revision++;
    }

    internal static void RegisterDrawTyres(Item item, in TrackVisualMotion motion, in VehicleSpec spec)
    {
        if (spec.Wheeled == null || TruckPlumes.Count == 0) return;
        uint keyBase = (uint)item.ID << 3;
        for (int axle = 0; axle < WheeledSnow.Axles; ++axle)
        {
            VehicleMeshRenderer.TruckHubPair(item, in motion, in spec, axle, true, out Vector2 nearHub, out Vector2 farHub, out _);
            TruckPlumes.Anchor(keyBase | (uint)axle, nearHub);
            TruckPlumes.Anchor(keyBase | (uint)(axle + 3), farHub);
        }
        if (item.GetComponent<VostokVehicleComponent>() is not { } truck) return;
        Vector2 mount = truck.ExhaustEmitter;
        Vector3 exhaust3D = new(mount.X, mount.Y, -190f);
        if (VehicleMeshRenderer.TryProjectTruck3D(item, exhaust3D, true, out Vector2 exWorld, out _))
            TruckPlumes.Anchor(keyBase | 6u, exWorld);
    }

    internal void Update(Item item, in TrackVisualMotion motion, in VehicleSpec spec, float deltaTime)
    {
        if (!(deltaTime > 0f && item.Scale > 0) || !float.IsFinite(deltaTime)) return;
        float dt = MathF.Min(deltaTime, .1f);
        float radius = spec.Geometry.WheelRadius * item.Scale / WeatherService.UnitsPerMetre;
        float modelUnits = spec.Geometry.NominalScale / WeatherService.UnitsPerMetre;
        bool near = Vector2.DistanceSquared(item.WorldPosition, Screen.Selected?.Cam?.WorldViewCenter ?? item.WorldPosition) < 3500f * 3500f;
        bool active = SnowRuntime.RenderReady && near;
        ReadOnlySpan<WheelContact> solved = motion.UsesLocalContacts ? Plugin.TruckContacts(item.ID) : default;
        var vehicle = item.GetComponent<VostokVehicleComponent>();
        var tread = vehicle?.TreadSnow;
        var weather = WeatherService.Current;
        float wet = WeatherService.Active ? MathF.Round(32 * Math.Clamp((weather.Temperature + 4) / 6, 0, 1)
            * (.45f + .55f * Math.Clamp(weather.Humidity, 0, 1))) / 32 : 0;
        float projection = MathF.Cos(motion.TruckHeading(false, vehicle?.Steering.Heading ?? 0));
        Vec2 up = new(-MathF.Sin(item.body.Rotation), MathF.Cos(item.body.Rotation));
        Vector2 linear = item.body.LinearVelocity + (item.Submarine?.Velocity ?? Vector2.Zero) - WeatherMap.FrameVelocity;
        float quality = VehicleClientSettings.EffectsQuality switch { 0 => 0, 1 => .65f, _ => 1 };
        for (int axle = 0; axle < WheeledSnow.Axles; ++axle)
        {
            WheeledSnow.UnpackTread(motion.TreadState, axle, out _, out float coating);
            Coat(axle, coating, spec.Geometry.Wheel(axle, false) * modelUnits, spec.Geometry.WheelRadius * modelUnits,
                tread, motion.WheelAngleAt(axle, projection >= 0), wet);
            bool loaded = (motion.ContactMask & (1 << axle)) != 0;
            VehicleSurfaceKind surface = (VehicleSurfaceKind)((motion.PackedSurfaces >> (4 * axle)) & 15);
            bool mineral = surface is VehicleSurfaceKind.Dirt or VehicleSurfaceKind.Sand or VehicleSurfaceKind.Rock or VehicleSurfaceKind.Concrete;
            bool dry = near && mineral && loaded && quality > 0 && !item.InWater;
            if (!active && !dry) { effects[axle] = default; continue; }

            VehicleMeshRenderer.TruckHubPair(item, in motion, in spec, axle, false, out Vector2 hub, out Vector2 farHub, out float r);
            Vec2 local = WeatherMap.Local(hub);
            Vector2 arm = (hub - item.WorldPosition) / WeatherService.UnitsPerMetre;
            Vec2 velocity = new(linear.X - item.body.AngularVelocity * arm.Y, linear.Y + item.body.AngularVelocity * arm.X);
            WheelContact c = axle < solved.Length ? solved[axle] : default;
            bool localSample = motion.UsesLocalContacts && c.Axle.Valid;
            WheelSnowSample s = WheelSnowSample.Read(axle, loaded, motion.WheelSnow, motion.TreadState,
                localSample ? c.RimSpeed : motion.WheelSpeed(axle) * (r / radius), motion.GroundSpeed, in c, localSample, dt);
            uint keyNear = ((uint)item.ID << 3) | (uint)axle;
            uint keyFar = ((uint)item.ID << 3) | (uint)(axle + 3);
            Vec2 normal = loaded && c.Load > 0 ? new(c.Normal.X, c.Normal.Y) : up;
            Vec2 tangent = new Vec2(-normal.Y, normal.X) * projection;
            float wheelSteer = axle == 0 ? motion.TruckSteerAngle(false, vehicle?.Steering.SteerAngle ?? 0f) : 0f;
            if (dry && s.Depth == 0)
            {
                TruckPlumes.Dust(keyNear, surface, hub, r, tangent, normal, in s, quality, behind: false);
                TruckPlumes.Dust(keyFar, surface, farHub, r, tangent, normal, in s, quality * 0.85f, behind: true);
            }
            else if (active && loaded && s.Depth > SnowField.MinRenderDepth && quality > 0 && !item.InWater)
            {
                // Far-side tyre plumes always sort BEHIND the chassis & wheels; near-side emit from lower-rear tread patch.
                TruckPlumes.Snow(keyNear, hub, r, tangent, normal, in s, wheelSteer, quality, behind: false);
                TruckPlumes.Snow(keyFar, farHub, r, tangent, normal, in s, wheelSteer, quality * 0.85f, behind: true);
            }
            if (!active) { effects[axle] = default; continue; }
            var particles = WeatherClient.Particles;
            particles.RegisterArch(keyNear, local, r * 1.15f, velocity,
                s.Depth > 0 ? local.Y - r + SnowTuning.TyreCoverMetres : float.NaN, local.X);
            if (s.Depth > SnowField.MinRenderDepth && axle == (s.Ground >= 0 ? 0 : 2) && MathF.Abs(s.Ground) > .10f)
            {
                crunchTravel += MathF.Abs(s.Ground) * dt;
                if (crunchTravel > r)
                {
                    crunchTravel %= r;
                    if (FootstepAudio.Audible(hub)) FootstepAudio.RollSnow(hub, s.Compact, s.Depth);
                }
            }
            effects[axle].Emit(particles, SnowRuntime.Field, keyNear, local, velocity, r, tangent, normal, in s, dt * quality);
        }
    }
}
