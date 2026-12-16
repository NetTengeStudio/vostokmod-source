using System;
using Barotrauma;
using Vostok.Weather;
using Vostok.Footsteps;
using Vostok.Vehicles.Core;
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
    private readonly float[] emissions = new float[WheeledSnow.Axles];
    private readonly float[] wakeFractions = new float[WheeledSnow.Axles];
    internal readonly Vector4[] Arches = new Vector4[WheeledSnow.Axles];
    internal uint Revision { get; private set; }
    private uint uploadedRevision = uint.MaxValue;
    private Texture2D fieldTexture;
    private readonly float[] previousSpeed = new float[WheeledSnow.Axles];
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

    // Texture coordinates are in the unposed mesh. Each patch follows the
    // same lug through wheel rotation, including during a stationary spin.
    private void Coat(int axle, float load, Vector2 wheel, float radius)
    {
        Vector4 arch = new(wheel, radius, load * .42f);
        if (Arches[axle] == arch && Revision != 0) return;
        Arches[axle] = arch;
        profiles[axle] = new Vector4(0, load, 0, 0);
        Span<float> caps = stackalloc float[24];
        caps.Clear();
        for (int w = 0; w < TreadSnow.WidthBands; w++)
        for (int t = 0; t < TreadSnow.AngularCells; t++)
        {
            int idx = axle * TreadSnow.Cells + w * TreadSnow.AngularCells + t;
            uint h = unchecked((uint)(idx + 1) * 2654435761u);
            h = unchecked((h ^ (h >> 16)) * 2246822519u);
            float pocket = (h >> 16) / 65535f;
            float groove = Math.Clamp(MathF.Sqrt(load) * (.42f + pocket), 0, 1);
            float crown = load * pocket * pocket;
            pixels[idx] = new Color(crown, groove, 1f - pocket, .22f);
            caps[t / 2] = MathF.Max(caps[t / 2], crown);
        }
        for (int k = 0; k < 6; ++k)
            bins[axle][k] = new(caps[4*k], caps[4*k+1], caps[4*k+2], caps[4*k+3]);
        Revision++;
    }

    internal void Update(Item item, in TrackVisualMotion motion, in VehicleSpec spec, float deltaTime)
    {
        if (!(deltaTime > 0f) || !float.IsFinite(deltaTime)) return;
        float dt = MathF.Min(deltaTime, .1f);
        float radius = spec.Geometry.WheelRadius * item.Scale / WeatherService.UnitsPerMetre;
        float modelUnits = spec.Geometry.NominalScale / WeatherService.UnitsPerMetre;
        bool near = Vector2.DistanceSquared(item.WorldPosition, Screen.Selected?.Cam?.WorldViewCenter ?? item.WorldPosition) < 3500f * 3500f;
        // Visuals are independent of the authoritative page/journal barrier.
        bool active = SnowRuntime.RenderReady && near;
        ReadOnlySpan<WheelContact> solved = motion.UsesLocalContacts ? Plugin.TruckContacts(item.ID) : default;
        float angle = item.body.Rotation;
        Vector2 forward = new(-MathF.Cos(angle) * item.body.Dir, -MathF.Sin(angle) * item.body.Dir);
        Vector2 up = new(-MathF.Sin(angle), MathF.Cos(angle));
        Vec2 velocity = new(item.body.LinearVelocity.X, item.body.LinearVelocity.Y);
        for (int axle = 0; axle < WheeledSnow.Axles; ++axle)
        {
            WheelContact c = axle < solved.Length ? solved[axle] : default;
            float r = radius * (c.RadiusRatio > 0 ? c.RadiusRatio : 1f);
            float speed = motion.WheelSpeed(axle) * (r / radius);
            float acceleration = (speed - previousSpeed[axle]) / dt;
            previousSpeed[axle] = speed;
            WheeledSnow.Unpack(motion.WheelSnow, axle, out float depth, out float compact, out float normalLoad);
            bool hasTread = WheeledSnow.UnpackTread(motion.TreadState, axle, out float slip, out float coating);
            bool hasContact = axle < solved.Length && c.Load > 0 && (motion.ContactMask & (1 << axle)) != 0;
            if (hasContact)
            {
                // Local (including predicted) contacts carry unquantized inputs.
                // Axle load fraction still uses the same normalisation as MP.
                slip = c.SlipRatio;
                depth = c.SnowForce > 0 ? c.SnowSinkage : 0;
                compact = c.SnowCompaction;
            }
            else if (motion.UsesLocalContacts || !hasTread)
                slip = WheeledSnow.SlipRatio(speed, motion.GroundSpeed);
            Vector2 wheel = spec.Geometry.Wheel(axle, false);
            Coat(axle, coating, wheel * modelUnits, spec.Geometry.WheelRadius * modelUnits);
            if (!active) continue;
            float lift = motion.WheelOffsets.Length > axle ? -motion.WheelOffsets[axle] : 0f;
            Vector2 hub = item.WorldPosition + (-forward * wheel.X + up * (wheel.Y + lift)) * item.Scale;
            Vec2 local = WeatherMap.Local(hub);
            uint key = ((uint)item.ID << 2) | (uint)axle;
            bool loaded = normalLoad > 0f && depth > 0;
            var particles = WeatherClient.Particles;
            particles.RegisterArch(key, local, r * 1.15f, velocity,
                loaded ? local.Y - r + SnowTuning.TyreCoverMetres : float.NaN, local.X);
            Vector2 drawHub = item.body.DrawPosition + Vector2.Transform(hub - item.WorldPosition,
                Matrix.CreateRotationZ(item.body.DrawRotation - angle));
            particles.SetDrawTyre(item.ID, axle, drawHub, r * WeatherService.UnitsPerMetre);
            if (loaded && axle == (speed >= 0 ? 0 : 2) && MathF.Abs(motion.GroundSpeed) > .10f)
            {
                crunchTravel += MathF.Abs(motion.GroundSpeed) * dt;
                if (crunchTravel > r)
                {
                    crunchTravel %= r;
                    if (FootstepAudio.Audible(hub)) FootstepAudio.RollSnow(hub, compact, depth);
                }
            }
            if (VehicleClientSettings.EffectsQuality == 0) continue;
            Vec2 tangent = hasContact ? new(c.Tangent.X, c.Tangent.Y) : new(forward.X, forward.Y);
            Vec2 normal = hasContact ? new(c.Normal.X, c.Normal.Y) : new(up.X, up.Y);
            float emissionTime = dt * (VehicleClientSettings.EffectsQuality == 1 ? .65f : 1f);
            bool wake = loaded && particles.Wake.Emit(SnowRuntime.Field, local, r, tangent, normal, depth, compact,
                slip, speed, hasContact ? c.GroundSpeed : motion.GroundSpeed, normalLoad, emissionTime, ref wakeFractions[axle]);
            particles.EmitWheel(local, r, tangent, normal, loaded ? depth : 0, compact, slip, speed,
                acceleration, coating, normalLoad, emissionTime, key, ref emissions[axle], transferDust: wake);
        }
    }
}
