using System;
using System.Globalization;
using FarseerPhysics;
using FarseerPhysics.Collision.Shapes;
using FarseerPhysics.Dynamics;
using Microsoft.Xna.Framework;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Physics;

internal static class TruckPoseStep
{
    const float Dt = 1f / 60f;
    static readonly VehicleDamageState Healthy = new(1,1,1,1,1);
    static int loadedSamples, airborneSamples, negativeSamples;
    static float worstHubError;

    static void Check(bool success, string detail)
    {
        if (!success) throw new InvalidOperationException(detail);
    }

    static void Run(in VehicleSpec spec, float yawDegrees, bool bump, bool articulated)
    {
        var world = new World(new Vector2(0, -9.81f));
        var ground = new Body { BodyType = BodyType.Static };
        world.Add(ground, false);
        void Edge(Vector2 a, Vector2 b) =>
            ground.CreateFixture(new EdgeShape(a, b) { Radius = 0 }, Category.Cat1, Category.All);
        if (!bump) Edge(new(50,0), new(-50,0));
        else
        {
            Edge(new(50,0), new(-2.2f,0)); Edge(new(-2.2f,0), new(-2.75f,.15f));
            Edge(new(-2.75f,.15f), new(-3.3f,0)); Edge(new(-3.3f,0), new(-50,0));
        }
        var body = new Body { BodyType = BodyType.Dynamic };
        world.Add(body, false);
        body.Mass = 9600; body.Inertia = 48000; body.Position = new Vector2(0, articulated ? 1.59f : 1.45f);
        body.GravityScale = .8f;
        if (bump) body.LinearVelocity = new Vector2(-1, 0);
        float yaw = yawDegrees * MathF.PI / 180f, signed = MathF.Cos(yaw);
        var probe = new GroundProbe();
        TrackedDriveState state = default;
        state.Reset(); state.WheelContacts = new WheelContact[3]; state.WheeledEmptyMass = body.Mass;
        if (articulated) state.BogieArticulation = .14f;

        int grounded = 0;
        for (int tick = 0; tick < 180; ++tick)
        {
            WheeledDynamics.Step(body, signed < 0 ? -1 : 1, 1, false, world, in spec, in Healthy,
                probe, 0, bump ? 0 : 1, Dt, ref state, out var telemetry, false, MathF.Abs(signed));
            grounded = telemetry.ContactCount;
            for (int i = 0; i < state.WheelContacts.Length; ++i)
            {
                ref readonly WheelContact c = ref state.WheelContacts[i];
                Check(c.Axle.Valid, "pre-step sample missing");
                if (c.Load <= 0)
                {
                    airborneSamples++;
                    Check(c.Compression == c.Axle.FreeCompression, "unloaded axle ignored rocker");
                    continue;
                }
                loadedSamples++;
                if (c.Compression < 0)
                {
                    negativeSamples++;
                    Check((byte)(telemetry.PackedCompressions >> (8 * i)) == 0, "legacy under-range byte changed meaning");
                }
                Vector2 expectedHub = c.Ground + c.Normal * (.01f * spec.Geometry.WheelRadius);
                float error = Vector2.Distance(c.Hub, expectedHub);
                worstHubError = MathF.Max(worstHubError, error);
                Check(error < .00004f, $"pre-step dry contact gap {error} m, scenario {yawDegrees}/{bump}/{articulated} tick {tick}");
            }
            world.Step(Dt);
            Check(float.IsFinite(body.Position.X + body.Position.Y + body.Rotation), "non-finite chassis");
        }
        Check(grounded == 3, "three axles must settle");
    }

    static void Main()
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        ConvertUnits.SetDisplayUnitToSimUnitRatio(100);
        var spec = SnowDrive.Spec();
        foreach (float yaw in new[] { 0f, 45f, 90f, 135f, 180f }) Run(in spec, yaw, false, false);
        Run(in spec, 0f, true, false);
        Run(in spec, 0f, false, true);
        Check(negativeSamples > 0 && airborneSamples > 0, "drive did not exercise signed or free pose");
        Console.WriteLine($"PASS production Step, 7 x 180 ticks, dry plane/diagonal bump/rocker: {loadedSamples} loaded, {negativeSamples} signed negative, {airborneSamples} unloaded. Worst dry hub gap {worstHubError:G4} m.");
    }
}
