using System;
using FarseerPhysics.Dynamics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Rotorcraft;

internal interface ICinematicAirframe
{
    RotorcraftRuntime Runtime { get; }
    Body Body { get; }
    Vector2 Frame { get; }
    bool Authoritative { get; }
    bool Master { get; set; }
    bool Critical { get; }
    void Orient(float heading);
    bool Cast(Vector2 from, Vector2 to, Vector2 up, out Vector2 point, out Vector2 normal);
}

internal sealed class SandboxAirframe : ICinematicAirframe
{
    internal readonly RotorcraftSandbox Sandbox;
    internal SandboxAirframe(RotorcraftSandbox sandbox) => Sandbox = sandbox;
    public RotorcraftRuntime Runtime => Sandbox.Runtime;
    public Body Body => Sandbox.Body;
    public Vector2 Frame => Sandbox.Origin;
    public bool Authoritative => true;
    public bool Master { get => Sandbox.Master; set => Sandbox.Master = value; }
    public bool Critical => Sandbox.Destroyed;
    public void Orient(float heading) { }
    public bool Cast(Vector2 from, Vector2 to, Vector2 up, out Vector2 point, out Vector2 normal) => Sandbox.Cast(from, to, up, out point, out normal, out _);
}

internal static class CinematicAirframe
{
    private const float HubProbeRange = RotorcraftSandbox.HubProbeRange, WarmGasShare = .8f, TrimmedFlightSpeed = .5f;

    internal static bool Acquire<T>(T airframe, ulong owner) where T : ICinematicAirframe
    {
        if (!airframe.Authoritative) return false;
        RotorcraftRuntime rotor = airframe.Runtime;
        bool held = rotor.Cinematic.Active;
        if (!rotor.Cinematic.Acquire(owner, airframe.Master, rotor.GearDown)) return false;
        if (!held) { rotor.InputAge = float.PositiveInfinity; rotor.Revision++; }
        return true;
    }

    internal static bool WarmStart<T>(T airframe, ulong owner, Vector2 velocity) where T : ICinematicAirframe
    {
        if (!airframe.Authoritative || !float.IsFinite(velocity.X) || !float.IsFinite(velocity.Y)) return false;
        RotorcraftRuntime rotor = airframe.Runtime;
        if (!rotor.Cinematic.Active || rotor.Cinematic.Owner != owner) return false;
        float idle = rotor.Spec.Engines.IdleGasGenerator, cruise = idle + WarmGasShare * (1f - idle);
        ref RotorcraftPowertrain power = ref rotor.State.Power;
        power.Engine0 = new TurboshaftState { Mode = TurboshaftMode.Running, GasGenerator = cruise };
        power.Engine1 = new TurboshaftState { Mode = TurboshaftMode.Running, GasGenerator = cruise };
        power.RotorSpeed = rotor.Spec.Rotor.NominalSpeed;
        power.Auxiliary = 1f; power.AuxiliaryRunning = false; power.MasterOn = true;
        power.TransmissionStress = 0f;
        rotor.RotorIcing = 0f;
        rotor.Control.LiftIntegral = 0f;
        rotor.AutomationAvailable = true;
        rotor.Control.Landed = false;
        airframe.Master = true;
        if (!rotor.Report.WeightOnWheels)
        {
            airframe.Body.LinearVelocity = velocity * rotor.WorldScale;
            if (MathF.Abs(velocity.X) > TrimmedFlightSpeed)
            {
                float heading = velocity.X > 0f ? MathF.PI : 0f;
                airframe.Orient(heading);
                rotor.Resync(airframe.Body.Rotation, airframe.Body.AngularVelocity, heading);
            }
        }
        else airframe.Body.LinearVelocity = Vector2.Zero;
        rotor.Revision++;
        return true;
    }

    internal static bool Command<T>(T airframe, ulong owner, Vector2 velocity, Vector2 acceleration, float heading, uint switches) where T : ICinematicAirframe
    {
        if (!airframe.Authoritative || (switches & ~15u) != 0) return false;
        if (!float.IsFinite(velocity.X) || !float.IsFinite(velocity.Y) || !float.IsFinite(acceleration.X) || !float.IsFinite(acceleration.Y) || !float.IsFinite(heading)) return false;
        RotorcraftRuntime rotor = airframe.Runtime;
        float speed = rotor.Spec.Airframe.NeverExceedSpeed, maximum = RotorcraftFlightModel.Gravity * MathF.Tan(rotor.Spec.Controls.HoverTiltLimit);
        velocity.X = Math.Clamp(velocity.X, -speed, speed);
        velocity.Y = Math.Clamp(velocity.Y, -rotor.Spec.Controls.ClimbRate, rotor.Spec.Controls.ClimbRate);
        acceleration.X = Math.Clamp(acceleration.X, -maximum, maximum);
        acceleration.Y = Math.Clamp(acceleration.Y, -RotorcraftFlightModel.Gravity * .5f, RotorcraftFlightModel.Gravity * .5f);
        if (!rotor.Cinematic.Renew(owner, velocity, acceleration, heading, (switches & 1) != 0, (switches & 4) != 0)) return false;
        airframe.Master = (switches & 2) != 0;
        rotor.GearDown = (switches & 8) != 0 || rotor.Report.WeightOnWheels;
        return true;
    }

    internal static void Release<T>(T airframe, ulong owner, bool completed) where T : ICinematicAirframe
    {
        RotorcraftRuntime rotor = airframe.Runtime;
        if (!airframe.Authoritative || rotor.Cinematic.Owner != owner) return;
        bool previousMaster = rotor.Cinematic.PreviousMaster, previousGear = rotor.Cinematic.PreviousGear;
        rotor.Cinematic = default;
        rotor.InputAge = float.PositiveInfinity;
        if (!completed && (rotor.Report.WeightOnWheels || airframe.Critical)) airframe.Master = previousMaster;
        if (!completed && (previousGear || !rotor.Report.WeightOnWheels)) rotor.GearDown = previousGear;
        rotor.Revision++;
    }

    internal static bool Observe<T>(T airframe, out Vector4 motion, out Vector4 attitude, out Vector4 limits, out Vector4 geometry, out uint flags) where T : ICinematicAirframe
    {
        motion = attitude = limits = geometry = default; flags = 0;
        RotorcraftRuntime rotor = airframe.Runtime;
        Body body = airframe.Body;
        float scale = rotor.WorldScale;
        if (!(scale > 0f) || !float.IsFinite(scale)) return false;
        Vector3 arm = -rotor.State.Attitude.ToWorld(rotor.Mass.Center);
        Vector2 frame = airframe.Frame;
        Vector2 position = (body.WorldCenter + frame) / scale + new Vector2(arm.X, arm.Y);
        Vector3 velocity = new Vector3(body.LinearVelocity / scale, 0f) + Vector3.Cross(rotor.State.AngularVelocity, arm);
        motion = new Vector4(position.X, position.Y, velocity.X, velocity.Y);
        FlightControlSpec controls = rotor.Spec.Controls;
        float share = rotor.State.Power.RotorSpeed / rotor.Spec.Rotor.NominalSpeed;
        attitude = new Vector4(rotor.State.Attitude.ScreenTilt, rotor.State.Attitude.Heading, rotor.State.AngularVelocity.Z, share);
        limits = new Vector4(controls.HoverTiltLimit, rotor.Spec.Airframe.NeverExceedSpeed, controls.ClimbRate, 1f / controls.VelocityBandwidth);
        geometry = new Vector4(rotor.Spec.Rotor.Radius, rotor.LowestWheelOffset, rotor.State.Flow.InducedVelocity, scale);
        if (rotor.Report.WeightOnWheels) flags |= 1;
        if (rotor.AutomationAvailable && share >= RotorcraftFlightControl.RotorSpeedFloor) flags |= 2;
        if (airframe.Critical || !rotor.AutomationAvailable && share > rotor.Spec.Controls.AutomationRotorShare) flags |= 4;
        if (airframe.Master) flags |= 8;
        if (rotor.Cinematic.Active || rotor.RemoteCinematic) flags |= 16;
        if (rotor.State.Power.AnyRunning) flags |= 32;
        bool gearReady = true;
        for (int i = 0; i < rotor.Spec.Gear.Length; i++) if (!rotor.State.Gear.Legs[i].DownLocked || rotor.State.Gear.Legs[i].Has(GearFault.StrutBroken)) { gearReady = false; break; }
        if (gearReady) flags |= 64;
        return true;
    }

    internal static bool Surface<T>(T airframe, Vector2 site, out Vector4 support) where T : ICinematicAirframe
    {
        support = default;
        RotorcraftRuntime rotor = airframe.Runtime;
        float scale = rotor.WorldScale;
        float highest = float.NegativeInfinity, up = 1f;
        Span<Vector2> points = stackalloc Vector2[rotor.Spec.Gear.Length];
        for (int i = 0; i < rotor.Spec.Gear.Length; i++)
        {
            GearLeg leg = rotor.Spec.Gear[i];
            Vector3 offset = rotor.State.Attitude.ToWorld(LandingGearModel.WheelCentre(leg, 1f, 0f));
            float x = site.X + offset.X;
            Vector2 top = new Vector2(x, site.Y + rotor.Spec.HubAboveWheels + 3f) * scale;
            Vector2 bottom = new Vector2(x, site.Y - rotor.Spec.HubAboveWheels - 10f) * scale;
            if (!airframe.Cast(top, bottom, Vector2.UnitY, out Vector2 at, out Vector2 normal)) return false;
            points[i] = at / scale;
            highest = MathF.Max(highest, at.Y / scale - offset.Y + leg.WheelRadius); up = MathF.Min(up, normal.Y);
        }
        if (!LandingSite.Fit(points, out float planeUp, out float unevenness)) return false;
        support = new Vector4(highest, MathF.Min(up, planeUp), unevenness, rotor.Spec.Controls.TouchdownRate);
        return float.IsFinite(highest);
    }

    internal static bool Envelope(RotorcraftRuntime rotor, out Vector4 envelope, out Vector4 regulation)
    {
        float travel = 0f;
        for (int i = 0; i < rotor.Spec.Gear.Length; i++) travel = MathF.Max(travel, rotor.Spec.Gear[i].Strut.Travel);
        envelope = new Vector4(rotor.Spec.Airframe.Length * .5f, rotor.Spec.Rotor.Hub.Y, travel, rotor.Spec.Controls.TouchdownRate);
        regulation = new Vector4(rotor.Spec.Controls.HoverPositionGain, rotor.Spec.Controls.VelocityBandwidth, rotor.Spec.Controls.AutomationRotorShare, rotor.Spec.Controls.AttitudeRate);
        return true;
    }

    internal static bool Trace<T>(T airframe, Vector2 from, Vector2 to, out Vector2 point, out Vector2 normal) where T : ICinematicAirframe
    {
        float scale = airframe.Runtime.WorldScale;
        bool hit = airframe.Cast(from * scale, to * scale, Vector2.Zero, out Vector2 at, out normal);
        point = at / scale;
        return hit;
    }

    internal static bool Outwash<T>(T airframe, Vector2 point, out Vector4 flow) where T : ICinematicAirframe
    {
        flow = default;
        RotorcraftRuntime rotor = airframe.Runtime;
        float scale = rotor.WorldScale;
        Vector3 hubOffset = rotor.WorldOffset(rotor.Spec.Rotor.Hub);
        Vector2 hub = airframe.Body.WorldCenter + airframe.Frame + new Vector2(hubOffset.X, hubOffset.Y);
        if (!airframe.Cast(hub, hub - new Vector2(0f, HubProbeRange * scale), Vector2.UnitY, out Vector2 ground, out _)) return false;
        float height = (hub.Y - ground.Y) / scale;
        float induced = rotor.State.Flow.InducedVelocity, radius = rotor.Spec.Rotor.Radius;
        float wake = RotorDownwash.GroundWake(induced, height, radius);
        float impact = hub.X / scale + RotorDownwash.Impingement(height, induced, airframe.Body.LinearVelocity.X / scale);
        float distance = point.X - impact;
        float speed = RotorDownwash.Outwash(wake, radius, distance);
        flow = new Vector4(MathF.Sign(distance) * speed, ground.Y / scale, wake, speed / RotorDownwash.SnowThreshold);
        return true;
    }
}
