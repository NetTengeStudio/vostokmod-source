using System;
using Barotrauma;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Effects;
using Vostok.Vehicles.Physics;
using FarseerPhysics;
using Microsoft.Xna.Framework;
namespace Vostok.Vehicles;

internal struct VehicleTrackEffects
{
    private GroundProbe ground;
    private float grit, cloud, trail, clods, skid, thump, sparks;
    private float[] previousOffsets;
    private uint counter;
    private int probeWheel;
    private bool hasGround;
    private Vector2 contactLocal, normal;
    private VehicleSurfaceDefinition surface;
    private VostokVehicleComponent tracked;

    internal void Update(Item item, in TrackVisualMotion motion, float deltaTime)
    {
        if (item?.body is not { Enabled: true } body || GameMain.World == null || !float.IsFinite(deltaTime) || deltaTime <= 0) return;
        float dt = MathF.Min(deltaTime, .2f);
        VehicleGeometry geometry = VehicleGeometry.For(item);
        int wheels = geometry.RoadWheelCount;
        float bump = Bump(in motion, dt);
        if (motion.ContactCount == 0 || wheels == 0) { hasGround = false; Clear(); return; }
        float rotation = body.Rotation;
        Vector2 forward = new(-MathF.Cos(rotation) * body.Dir, -MathF.Sin(rotation) * body.Dir);
        Vector2 up = new(-MathF.Sin(rotation), MathF.Cos(rotation));
        tracked ??= item.GetComponent<VostokVehicleComponent>();
        if (!Probe(item, in motion, geometry, forward, up)) return;
        if (item.InWater || surface.Kind is VehicleSurfaceKind.ShallowWater or VehicleSurfaceKind.DeepWater)
        {
            if (MathF.Abs(motion.GroundSpeed) > .4f && VehicleFx.Random() < dt * 8f)
                VehicleFx.Native("bovwaterspray", Contact(item, forward, up, VehicleFx.Random() * 2 - 1), -forward * motion.BeltSpeed * 20f + normal * 30f);
            return;
        }
        if (tracked?.Spec.Wheeled != null && surface.Kind is VehicleSurfaceKind.Dirt or VehicleSurfaceKind.Sand
            or VehicleSurfaceKind.Rock or VehicleSurfaceKind.Concrete or VehicleSurfaceKind.Snow) return;
        float brake = VehiclePresentationChannel.TryGet(item.ID, out VehiclePresentationState state) ? state.Brake ? 1 : 0 :
            Plugin.TryGetVehicleTelemetry(item.ID, out VehicleTelemetry telemetry) ? telemetry.Brake : 0;
        float track = tracked == null ? 1f : Math.Clamp(MathF.Min(tracked.Modules.Health(VehicleModuleId.LeftTrack), tracked.Modules.Health(VehicleModuleId.RightTrack)) * 4f, 0f, 1f);
        float speed = MathF.Abs(motion.GroundSpeed), slip = MathF.Abs(motion.BeltSpeed - motion.GroundSpeed);
        TrackGroundRates rates = TrackGround.Rates(new TrackGroundContact(speed, slip, brake, bump, track, surface.Dust, surface.Cohesion));
        float quality = VehicleClientSettings.EffectsQuality == 0 ? .35f : VehicleClientSettings.EffectsQuality == 1 ? .65f : 1f;
        float travelSign = MathF.Sign(motion.BeltSpeed) is var s && s != 0 ? s : 1;
        Vector2 travel = forward * travelSign, tangent = new(normal.Y, -normal.X);
        Vector2 inherited = ConvertUnits.ToDisplayUnits(body.LinearVelocity + (item.Submarine?.Velocity ?? Vector2.Zero));
        float agitation = MathF.Max(speed, slip * .65f);

        for (int n = TrackGround.Due(ref grit, rates.Grit * quality, dt); n > 0; n--)
        {
            Vector2 at = Contact(item, forward, up, VehicleFx.Random() * 2 - 1);
            Vector2 velocity = inherited * .18f - travel * (12f + agitation * 4f);
            TrackContactEffect.Emit(item, at, velocity, normal, tangent, surface.Kind, agitation, slip, ++counter + (uint)item.ID * 277u, false);
        }
        if (VehicleFx.Quality == 0) return;
        for (int n = TrackGround.Due(ref cloud, rates.Cloud * quality, dt); n > 0; n--)
            TrackDustEffect.Cloud(Contact(item, forward, up, VehicleFx.Random() * 2 - 1), travel, normal, speed, ++counter * 31u + item.ID);
        for (int n = TrackGround.Due(ref trail, rates.Trail * quality, dt); n > 0; n--)
            TrackDustEffect.Trail(Contact(item, forward, up, -travelSign * (.85f + .15f * VehicleFx.Random())), travel, normal, speed, surface.Dust, ++counter * 57u + item.ID);
        for (int n = TrackGround.Due(ref clods, rates.Clods * quality, dt); n > 0; n--)
            TrackDustEffect.Clod(Contact(item, forward, up, -travelSign * VehicleFx.Random()), travel, normal, speed, ++counter * 13u + item.ID);
        for (int n = TrackGround.Due(ref skid, rates.Skid * quality, dt); n > 0; n--)
            TrackDustEffect.Skid(Contact(item, forward, up, travelSign * (.7f + .3f * VehicleFx.Random())), travel, normal, speed, ++counter * 19u + item.ID);
        for (int n = TrackGround.Due(ref thump, rates.Thump * quality, dt); n > 0; n--)
            TrackDustEffect.Thump(Contact(item, forward, up, VehicleFx.Random() * 2 - 1), normal, surface.Dust, ++counter * 23u + item.ID);
        for (int n = TrackGround.Due(ref sparks, rates.Sparks * quality, dt); n > 0; n--)
            VehicleFx.Spawn(FxEffect.ImpactSpark, Contact(item, forward, up, VehicleFx.Random() * 2 - 1), -travel * (80f + agitation * 30f) + normal * 60f, 0, .5f, .6f);
    }

    private bool Probe(Item item, in TrackVisualMotion motion, VehicleGeometry geometry, Vector2 forward, Vector2 up)
    {
        int wheels = geometry.RoadWheelCount;
        for (int attempt = 0; attempt < wheels; attempt++)
        {
            probeWheel = (probeWheel + 1) % wheels;
            if ((motion.ContactMask & (1 << probeWheel)) != 0) break;
        }
        if ((motion.ContactMask & (1 << probeWheel)) == 0) return hasGround;
        float wheelOffset = motion.WheelOffsets.Length > probeWheel ? motion.WheelOffsets[probeWheel] : 0;
        Vector2 estimate = item.WorldPosition - up * ((geometry.LowerRun + wheelOffset + geometry.LinkThickness * .5f) * item.Scale) -
            forward * (geometry.Wheel(probeWheel, item.body.Dir < 0).X * item.Scale);
        Vector2 offset = item.Submarine?.SimPosition ?? Vector2.Zero;
        ground ??= new GroundProbe();
        FarseerPhysics.Dynamics.Fixture fixture;
        Vector2 contact, found;
        bool hit;
        if (tracked?.Spec.Wheeled != null)
        {
            float scale = ConvertUnits.ToSimUnits(item.Scale);
            float staticCompression = GameMain.World.Gravity.Length() / MathF.Pow(MathHelper.TwoPi * tracked.Spec.Suspension.FrequencyHz, 2);
            Vector2 wheel = geometry.Wheel(probeWheel, false) * scale;
            Vector2 anchor = item.body.SimPosition - forward * wheel.X + up * (wheel.Y + tracked.Spec.Suspension.RestLength - staticCompression);
            VehicleModuleState modules = tracked.Modules;
            if (GameMain.NetworkMember != null && VehicleModuleChannel.TryGet(item.ID, out VehicleModuleState remote)) modules = remote;
            VehicleModuleId axle = probeWheel == 0 ? VehicleModuleId.LeftTrack : probeWheel == 1 ? VehicleModuleId.RightTrack : VehicleModuleId.RoadWheels;
            float radius = geometry.WheelRadius * scale * WheeledDynamics.TyreRadius(tracked.Spec.Wheeled, modules.Health(axle));
            hit = ground.CastWheel(GameMain.World, item.body.FarseerBody, anchor, up, radius, tracked.Spec.Suspension.ProbeTravel, out _, out contact, out found);
            fixture = ground.SurfaceFixture;
        }
        else hit = ground.Cast(GameMain.World, item.body.FarseerBody, ConvertUnits.ToSimUnits(estimate + up * 45f) - offset,
            ConvertUnits.ToSimUnits(estimate - up * 100f) - offset, up, out _, out fixture, out contact, out found);
        if (!hit) return tracked?.Spec.Wheeled == null && hasGround;
        Vector2 point = ConvertUnits.ToDisplayUnits(contact + offset) + found * 3f;
        contactLocal = new Vector2(Vector2.Dot(point - item.WorldPosition, forward), Vector2.Dot(point - item.WorldPosition, up));
        normal = found;
        surface = VehicleProjectileCatalog.ResolveSurface(fixture, ground.SurfacePoint, item.InWater);
        if (tracked?.Spec.Wheeled != null && ((motion.WheelSnow >> (probeWheel * 16)) & 63) != 0)
        { hasGround = false; Clear(); return false; }
        hasGround = true;
        return true;
    }

    private readonly Vector2 Contact(Item item, Vector2 forward, Vector2 up, float along)
    {
        VehicleGeometry geometry = VehicleGeometry.For(item);
        if (tracked?.Spec.Wheeled != null)
            return item.WorldPosition + up * contactLocal.Y + forward *
                (contactLocal.X + along * geometry.WheelRadius * item.Scale * .2f);
        float half = (geometry.BeltRear - geometry.BeltFront) * .45f * item.Scale;
        return item.WorldPosition + up * contactLocal.Y - forward * (along * half);
    }

    private float Bump(in TrackVisualMotion motion, float dt)
    {
        ReadOnlySpan<float> offsets = motion.WheelOffsets;
        if (previousOffsets == null || previousOffsets.Length != offsets.Length) { previousOffsets = offsets.ToArray(); return 0; }
        float fastest = 0;
        for (int i = 0; i < offsets.Length; i++)
        {
            fastest = MathF.Max(fastest, MathF.Abs(offsets[i] - previousOffsets[i]) / dt);
            previousOffsets[i] = offsets[i];
        }
        return ConvertUnits.ToSimUnits(fastest);
    }

    private void Clear() => grit = cloud = trail = clods = skid = thump = sparks = 0;
}
