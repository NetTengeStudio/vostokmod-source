using System;
using Barotrauma;
using Vostok.Vehicles.Core;
using FarseerPhysics;
using FarseerPhysics.Dynamics;
using Microsoft.Xna.Framework;
using Vostok.Core;
using Vostok.Weather;
using Vostok.Weather.Snow;

namespace Vostok.Vehicles.Physics;

internal static class WheeledDynamics
{
    internal static void Step(Item item, in VehicleSpec spec, in VehicleDamageState damage, GroundProbe probe,
        float throttle, float brake, float seconds, ref TrackedDriveState drive, out VehicleTelemetry telemetry,
        bool engineRunning, float projection)
    {
        telemetry = default;
        if (item.Removed || item.body is not { Enabled: true } physics || item.ParentInventory != null || item.Scale <= 0)
        {
            if (drive.WheelContacts != null) Array.Clear(drive.WheelContacts);
            drive.TyreTrails = default;
            return;
        }
        Body body = physics.FarseerBody;
        if (GameMain.World == null || body.BodyType != BodyType.Dynamic ||
            !float.IsFinite(body.Position.X + body.Position.Y + body.LinearVelocity.X + body.LinearVelocity.Y + body.Rotation +
                body.AngularVelocity + throttle + brake + seconds) || seconds <= 0)
        { drive.Reset(); return; }
        if (!body.Awake && (MathF.Abs(throttle) > .01f || MathF.Abs(drive.BeltSpeed) > .02f)) body.Awake = true;
        Step(body, physics.Dir < 0 ? -1 : 1, item.Scale, item.InWater, GameMain.World, in spec, in damage, probe,
            Math.Clamp(throttle, -1, 1), Math.Clamp(brake, 0, 1), seconds, ref drive, out telemetry, engineRunning, projection);
    }

#if CLIENT
    internal static void SampleReplica(Item item, float speed, float brake, ref TrackedDriveState drive, out VehicleTelemetry telemetry)
    {
        telemetry = default;
        if (item.Removed || item.body is not { Enabled: true } physics || item.ParentInventory != null || item.Scale <= 0) return;
        if (drive.WheelContacts != null) Array.Clear(drive.WheelContacts);
        drive.BeltSpeed = float.IsFinite(speed) ? speed : 0;
        drive.LastTraction = 0;
        telemetry.Brake = Math.Clamp(float.IsFinite(brake) ? brake : 0, 0, 1);
        Vector2 forward = new(-MathF.Cos(physics.Rotation) * physics.Dir, -MathF.Sin(physics.Rotation) * physics.Dir);
        float groundSpeed = Vector2.Dot(physics.LinearVelocity, forward);
        telemetry.AverageGroundSpeed = float.IsFinite(groundSpeed) ? groundSpeed : 0;
        telemetry.DriveSlip = drive.BeltSpeed - telemetry.AverageGroundSpeed;
        telemetry.Gear = drive.Gear;
        telemetry.BeltSpeed = drive.BeltSpeed;
        telemetry.EngineRpm = drive.EngineRpm;
        telemetry.Clutch = drive.Clutch;
        telemetry.EngineLoad = Math.Clamp(drive.EnginePowerFraction, 0, 1);
    }
#endif

    private struct ProbeResult
    {
        internal bool Hit;
        internal float Length, SnowHeight;
        internal int SnowCenter, SnowColumns;
        internal Vector2 Point, Normal, SurfaceVelocity, SurfacePoint;
    }

    internal static void Step(Body body, float direction, float itemScale, bool inWater, World world,
        in VehicleSpec spec, in VehicleDamageState damage, GroundProbe probe, float throttle, float brake,
        float dt, ref TrackedDriveState state, out VehicleTelemetry telemetry,
        bool engineRunning, float projection)
    {
        telemetry = default;
        int count = spec.Geometry.RoadWheelCount;
        Span<WheelContact> contacts = stackalloc WheelContact[count];
        Span<ProbeResult> probed = stackalloc ProbeResult[count];
        Span<float> axles = stackalloc float[count];
        contacts.Clear();
        probed.Clear();
        float scale = ConvertUnits.ToSimUnits(itemScale);
        Vector2 forward = new(-MathF.Cos(body.Rotation) * direction, -MathF.Sin(body.Rotation) * direction);
        Vector2 up = new(-MathF.Sin(body.Rotation), MathF.Cos(body.Rotation));
        Vector2 gravity = WheelSupportSolver.Gravity(body, world.Gravity);
        float inertia = BodyInertia.Centroidal(body.Inertia, body.Mass, body.LocalCenter);
        if (!(inertia > 0) || !float.IsFinite(inertia))
        {
            if (state.WheelContacts != null) Array.Clear(state.WheelContacts);
            state.TyreTrails = default;
            return;
        }
        Vector2 drag = Vector2.Zero;
        if (!inWater && spec.Geometry.BodyDragArea > 0)
        {
            VehicleMeteoState air = VehicleFireSupport.Air;
            float ratio = itemScale / spec.Geometry.NominalScale;
            drag = GroundAerodynamics.Force(body.LinearVelocity - air.Wind, air.AirDensity, spec.Geometry.BodyDragArea * ratio * ratio);
        }
        Vector2 acceleration = gravity + drag / body.Mass;
        float emptyMass = state.WheeledEmptyMass > 0 ? state.WheeledEmptyMass : body.Mass;
        Vector2 emptyCenter = state.WheeledEmptyMass > 0 ? state.WheeledEmptyCenter : body.LocalCenter;
        float wheelRadius = spec.Geometry.WheelRadius * scale;
        var planar = new TruckGroundProjection(projection);
        projection = planar.Along;
        float depthProjection = planar.Across;
        float halfTrack = .5f * spec.Geometry.TrackGaugeMetres * itemScale / spec.Geometry.NominalScale * depthProjection;
        float contactWidth = spec.Wheeled.ContactWidthMetres * itemScale / spec.Geometry.NominalScale;
        Span<TyreColumn> columns = probe.TyreColumns;
        byte mask = 0;
        float totalLoad = 0, weightedSpeed = 0;
        float staticCompression = TruckAxleFrame.StaticSag(gravity.Length(), spec.Suspension.FrequencyHz);
        for (int i = 0; i < count; ++i)
        {
            Vector2 station = spec.Geometry.Wheel(i, false) * scale;
            axles[i] = station.X;
            ref WheelContact c = ref contacts[i];
            c.Axle = new TruckAxleFrame(body.Position, up, station, direction * projection, spec.Suspension.RestLength,
                staticCompression, TruckAxleFrame.RockerOffset(i, state.BogieArticulation), dt, spec.Suspension.ProbeTravel);
            c.RadiusRatio = TyreRadius(spec.Wheeled, damage.Tyres(i));
            c.RadiusMetres = wheelRadius * c.RadiusRatio;
            c.Compression = c.Axle.FreeCompression; // even a completely unloaded axle has a pose
        }
        float stiffnessScale = Math.Clamp(damage.SuspensionStiffness, .1f, 1);
        Item vehicle = VehicleCollisionPolicy.Owner(body.UserData) as Item;
        bool activeTyres = vehicle == null || !VehicleCollisionPolicy.IsWreck(vehicle);
        Vector2 frameOffset = vehicle?.Submarine?.SimPosition ?? Vector2.Zero;
        if (activeTyres && up.Y > .2f)
        {
            ref readonly SuspensionSpec suspension = ref spec.Suspension;
            float rockerLimit = MathF.Max(0, MathF.Min(suspension.RestLength - suspension.BumpStopLength,
                suspension.ProbeTravel - suspension.RestLength));
            Span<WheelSpring> springs = stackalloc WheelSpring[count];
            Span<WheelSupport> loads = stackalloc WheelSupport[count];
            Span<float> response = stackalloc float[count * count];
            springs.Clear(); response.Clear();

            // 1. Take a read-only snapshot of ALL hard contacts and snow
            // strips. No tyre has cut a rut or exerted a force at this point.
            for (int i = 0; i < count; i++)
            {
                float rocker = i == 1 ? 1f : i == 2 ? -1f : 0f;
                float emptyShare = WheelSupportSolver.AxleShare(axles, emptyCenter.X * direction, i);
                float loadedShare = WheelSupportSolver.AxleShare(axles, body.LocalCenter.X * direction, i);
                ref WheelSpring spring = ref springs[i];
                ref readonly TruckAxleFrame frame = ref contacts[i].Axle;
                spring.Sag = staticCompression;
                spring.Rest = suspension.RestLength + frame.Rocker;
                spring.MaxTravel = suspension.RestLength - frame.FreeCompression;
                spring.BumpLength = suspension.BumpStopLength + frame.Rocker;
                spring.Width = contactWidth;
                spring.ColumnStart = i * TyreColumn.Capacity;
                WheelSupportSolver.SetRates(ref spring, emptyMass * emptyShare, body.Mass * loadedShare,
                    suspension.FrequencyHz, stiffnessScale, suspension.CompressionDampingRatio,
                    suspension.ReboundDampingRatio, suspension.BumpStopMultiplier, gravity.Length(), suspension.MaxLoadFactor);

                float radius = contacts[i].RadiusMetres;
                spring.Radius = radius;
                Vector2 anchor = contacts[i].Axle.Anchor;
                // Sweep through the snow, never against a proxy support
                // fixture. MaxTravel above (not probe depth) gates the spring.
                float reach = spring.MaxTravel + (WeatherBridge.HasWheelLoad ? SnowField.MaxWireDepth : 0f);
                if (!probe.CastWheel(world, body, anchor, up, radius, reach, out float length,
                    out Vector2 point, out Vector2 normal)) { probe.ReleaseSupport(i); continue; }
                probe.RecordSupport(i);
                probed[i] = new ProbeResult { Hit = true, Length = length, Point = point, Normal = normal,
                    SurfaceVelocity = probe.SurfaceVelocity, SurfacePoint = probe.SurfacePoint };
                Vector2 relative = body.GetLinearVelocityFromWorldPoint(point) - probe.SurfaceVelocity;
                Vector2 surfaceGravity = WheelSupportSolver.Gravity(probe.SurfaceBody, world.Gravity);
                spring.Length = length;
                spring.Support = Vector2.Dot(normal, up);
                spring.FreeVelocity = Vector2.Dot(relative + (acceleration - surfaceGravity) * dt, normal)
                    - rocker * state.BogieRate * spring.Support;
                spring.TravelX = relative.X * normal.Y - relative.Y * normal.X;
                if (probe.SurfaceBody.BodyType != BodyType.Dynamic && normal.Y > .2f)
                    probed[i].SnowColumns = spring.ColumnCount = WeatherBridge.ReadTyre(ConvertUnits.ToDisplayUnits(point + frameOffset),
                        radius, columns.Slice(spring.ColumnStart, TyreColumn.Capacity), out probed[i].SnowCenter);
            }
            for (int i = 0; i < count; ++i)
            {
                if (!probed[i].Hit) continue;
                ref readonly ProbeResult a = ref probed[i];
                for (int j = 0; j <= i; ++j)
                {
                    if (!probed[j].Hit) continue;
                    ref readonly ProbeResult b = ref probed[j];
                    float entry = Response(body, a.Point, a.Normal, b.Point, b.Normal);
                    if (probe.SupportBody(i) == probe.SupportBody(j))
                        entry += Response(probe.SupportBody(i), a.SurfacePoint, a.Normal, b.SurfacePoint, b.Normal);
                    response[i * count + j] = response[j * count + i] = entry;
                }
            }

            // 2. Coupled implicit support, then a single driveline solve.
            WheelSupportSolver.Solve(springs, response, columns, loads, dt);
            if (count == 3)
                WheelSupportSolver.AdvanceRocker(loads[1].Load * springs[1].Support, loads[2].Load * springs[2].Support,
                    spec.Drivetrain.TrackEquivalentMass * (spec.Wheeled.InertiaShare[1] + spec.Wheeled.InertiaShare[2]),
                    springs[1].CompressionDamper + springs[2].CompressionDamper, rockerLimit, dt,
                    ref state.BogieArticulation, ref state.BogieRate);

            for (int i = 0; i < count; i++)
            {
                ref readonly WheelSupport soil = ref loads[i];
                float load = soil.Load;
                if (!probed[i].Hit || !(springs[i].Support > .2f)) continue;
                ref readonly ProbeResult hit = ref probed[i];
                ref readonly WheelSpring spring = ref springs[i];
                probed[i].SnowHeight = soil.Height;
                float lift = soil.Height / spring.Support;
                // Unilateral contact: during rebound the damper can remove
                // the entire reaction while the tyre still touches the bed.
                // Keep its geometric pose and surface frame so visual draw
                // reprojection never detaches for a tick.
                float compression = MathF.Max(contacts[i].Axle.FreeCompression, suspension.RestLength - hit.Length + lift);
                contacts[i].Compression = compression;
                contacts[i].Ground = hit.Point;
                contacts[i].Normal = hit.Normal;
                contacts[i].SurfaceVelocity = hit.SurfaceVelocity;
                if (!(load > 0) || !float.IsFinite(load)) continue;
                Body surface = probe.SupportBody(i);
                Vector2 point = hit.Point + up * lift;
                Vector2 normal = hit.Normal;
                Vector2 tangent = new(normal.Y, -normal.X);
                if (halfTrack > 0 && surface.BodyType != BodyType.Dynamic)
                {
                    float tilt = up.Y * normal.X - up.X * normal.Y;
                    float rate = body.AngularVelocity - surface.AngularVelocity;
                    float resistance = spring.Rate * tilt + .5f * (spring.CompressionDamper + spring.ReboundDamper) * rate;
                    float transfer = body.LocalCenter.X * (1 - projection) - halfTrack * halfTrack * resistance / load;
                    point += tangent * Math.Clamp(transfer, -halfTrack, halfTrack);
                }
                if (Vector2.Dot(tangent, forward) < 0) tangent = -tangent;
                Vector2 relative = body.GetLinearVelocityFromWorldPoint(point) - hit.SurfaceVelocity;
                float x = Vector2.Dot(relative, tangent);
                float longitudinal = projection * x + depthProjection * state.DepthSpeed;
                float tyreHealth = damage.Tyres(i);
                VehicleSurfaceDefinition material = VehicleProjectileCatalog.ResolveSurface(probe.SupportFixture(i), hit.SurfacePoint, inWater);
                bool soft = material.Kind is VehicleSurfaceKind.Dirt or VehicleSurfaceKind.Sand or VehicleSurfaceKind.Mud or VehicleSurfaceKind.Snow;
                float roadGrip = material.Grip * (1 - material.Slip * .5f) * suspension.Grip *
                    (soft ? spec.Geometry.Mobility.SoftGrip : 1);
                float roadRolling = material.RollingResistance * (soft ? spec.Geometry.Mobility.SoftRolling :
                    spec.Geometry.Mobility.HardRolling) * spec.Drivetrain.RollingCoefficient;
                if (state.SurfaceGrip != null)
                {
                    float travel = MathF.Abs(x) * dt;
                    bool continuous = (state.SurfaceContactMask & (1 << i)) != 0;
                    float transition = spec.Chassis.SurfaceTransitionLength * itemScale;
                    roadGrip = state.SurfaceGrip[i] = VehicleSurfaceTransition.Advance(state.SurfaceGrip[i], roadGrip, travel, transition, continuous);
                    roadRolling = state.SurfaceRollingResistance[i] = VehicleSurfaceTransition.Advance(state.SurfaceRollingResistance[i], roadRolling, travel, transition, continuous);
                }
                float grip = (soil.Traction + soil.RoadLoad * roadGrip) / load;
                float rolling = (soil.RoadLoad * roadRolling + soil.SnowLoad * spec.Drivetrain.RollingCoefficient) / load;
                contacts[i] = new WheelContact
                {
                    Axle = contacts[i].Axle, Ground = hit.Point, Point = point, Arm = point - body.WorldCenter, Normal = normal, Tangent = tangent,
                    SurfaceVelocity = hit.SurfaceVelocity, Load = load, Grip = grip * damage.TrackGrip *
                        (spec.Wheeled.DeflatedGrip + (1 - spec.Wheeled.DeflatedGrip) * tyreHealth),
                    Rolling = rolling * (1 + (spec.Wheeled.DeflatedRolling - 1) * (1 - tyreHealth)), Compression = compression,
                    Surface = soil.SnowLoad > 0 ? (byte)VehicleSurfaceKind.Snow : (byte)material.Kind,
                    SnowForce = soil.SnowLoad, HalfPatch = soil.HalfLength, SnowDepth = soil.Height + soil.Sinkage,
                    SnowCompaction = soil.Compaction, SnowSinkage = soil.Sinkage, SnowDensity = soil.Density, SnowCohesion = soil.Cohesion,
                    GroundSpeed = longitudinal, SoilResistance = soil.Rolling + soil.Plowing, PlowResistance = soil.Plowing,
                    RadiusRatio = contacts[i].RadiusRatio, RadiusMetres = spring.Radius, LoadLimit = spring.Maximum
                };
                mask |= (byte)(1 << i);
                totalLoad += load;
                weightedSpeed += longitudinal * load;
                telemetry.PackedLoads |= (ulong)Quantize(load, spring.Maximum) << (i * 8);
                telemetry.PackedSurfaces |= (uint)contacts[i].Surface << (i * 4);
                telemetry.WheelSnow = WheeledSnow.Pack(telemetry.WheelSnow, i, soil.Sinkage, soil.Compaction, load / spring.Maximum);
            }
        }
        // Relative tangential and normal reactions on a moving deck must all
        // use the SAME solved normals, anchors and support identities.
        if (mask != 0)
            WheelSupportSolver.BuildSupportRows(contacts, probe.WheelSupports, probe.WheelSupportPoints, world.Gravity, dt);
        for (int i = 0; i < count; ++i)
            telemetry.PackedCompressions |= (ulong)TruckAxleFrame.StrokeByte(contacts[i].Compression, spec.Suspension.RestLength, spec.Suspension.ProbeTravel) << (i * 8);
        float speed = totalLoad > 0 ? weightedSpeed / totalLoad : Vector2.Dot(body.LinearVelocity, forward);
        WheeledDrive.Step(ref state, in spec.Drivetrain, spec.Wheeled, contacts, mask, throttle, brake, engineRunning && activeTyres,
            damage.EngineOutput, damage.TransmissionEfficiency, projection, body.Mass, inertia,
            body.LinearVelocity, body.AngularVelocity, acceleration, speed, dt, damage.BrakeCapacity);
        // Angular speed follows the rotating driveline, not chassis translation.
        // Store effective rim travel even if this axle has just gone airborne.
        for (int i = 0; i < count; ++i) contacts[i].RimSpeed = state.Wheels[i].Speed * contacts[i].RadiusRatio;
#if CLIENT && SNOW_RD
        contacts[0].InspectionFrame = frameOffset; contacts[0].InspectionCenter = body.WorldCenter;
        contacts[0].InspectionMass = body.Mass;
#endif
        if (state.WheelContacts != null) contacts.CopyTo(state.WheelContacts);
        var tread = Vostok.Weather.WeatherService.Authority && spec.Wheeled != null && count <= WheeledSnow.Axles &&
            vehicle?.GetComponent<VostokVehicleComponent>() is { } tracked
            ? tracked.TreadSnow ??= new TreadSnowState() : null;
        Span<SnowPayload> tirePickups = stackalloc SnowPayload[count];
        tirePickups.Clear();
        for (int i = 0; i < count; i++)
        {
            if ((mask & (1 << i)) == 0) { state.TyreTrails[i] = default; continue; }
            ref readonly WheelContact contact = ref contacts[i];
            Vector2 force = contact.Normal * contact.Load + contact.Tangent * ((contact.Impulse + contact.ResistanceImpulse) / dt);
            body.ApplyForce(force, contact.Point);
            probe.ApplyReaction(i, force);
            if (contact.SnowForce > 0 && contact.SnowSinkage > 0 && contact.HalfPatch > 0)
            {
                Vector2 display = ConvertUnits.ToDisplayUnits(contact.Ground + frameOffset);
                var patch = new WheelSnowLoad(contact.HalfPatch, contactWidth, contact.SnowForce, dt, contact.SnowSinkage,
                    contact.SlipSpeed, contact.ShearWork, contact.Travel, contact.PlowWork,
                    new Vec2(contact.Normal.X, contact.Normal.Y), contact.Tangent.X, ResolvedTyre: true, TyreRadius: wheelRadius * contact.RadiusRatio,
                    Collection: tread?.Incoming, Axle: i);
                ref readonly var support = ref probed[i];
                if (support.SnowColumns > 0)
                    WeatherBridge.LoadSupportedTyre(display, support.SnowCenter,
                        columns.Slice(i * TyreColumn.Capacity, support.SnowColumns), support.SnowHeight, in patch, ref state.TyreTrails[i]);
                else state.TyreTrails[i] = default;
                if (Vostok.Diagnostics.SnowLiveTrace.SampleStep)
                    Vostok.Diagnostics.SnowLiveTrace.Write("wheel.snow.contact",
                        $"vehicle={vehicle?.ID} axle={i} loadN={patch.Force:F1} slip={patch.Slip:F3} travel={patch.Travel:F4} shearJ={patch.ShearWork:F4} plowJ={patch.PlowWork:F4} sink={patch.Sinkage:F4} dt={dt:F4}");
            }
            else state.TyreTrails[i] = default;
        }
        if (activeTyres && up.Y > .2f && !inWater && count >= 2)
        {
            // Real 6x6 undercarriage contact is frame rails, differential housings and
            // front skid plate — not a sealed full-width barge hull between the tyres.
            float effectiveBellyWidth = TruckBellyFootprint.Width(spec.Geometry.WidthMetres, spec.Wheeled.ContactWidthMetres) *
                itemScale / spec.Geometry.NominalScale;
            Belly(body, frameOffset, axles[0] * direction, axles[count - 1] * direction,
                effectiveBellyWidth, projection, gravity, inertia, dt, contacts, spec.Geometry.Name == "c4310");
        }

        if (tread is { } ts)
        {
            ts.Authoritative = true;
            Span<TreadRelease> releases = stackalloc TreadRelease[24];
            float loadRef = MathF.Max(emptyMass, body.Mass) / Math.Max(1, count) * gravity.Length() * spec.Suspension.MaxLoadFactor;
            for (int i = 0; i < count; i++)
            {
                bool onGround = (mask & (1 << i)) != 0;
                ref readonly WheelContact c = ref contacts[i];
                float rEff = wheelRadius * (onGround && c.RadiusRatio > 0f ? c.RadiusRatio : TyreRadius(spec.Wheeled, damage.Tyres(i)));
                // Drive speed is angular velocity times the nominal radius.
                float angularSpeed = state.Wheels[i].Speed / wheelRadius;
                float rimSpeed = angularSpeed * rEff;
                float advance = -angularSpeed * dt;
                float groundSpeed = onGround ? c.GroundSpeed :
                    projection * Vector2.Dot(body.LinearVelocity, forward) + depthProjection * state.DepthSpeed;
                float den = c.SnowDensity;
                float coh = c.SnowCohesion;
                float loadFrac = onGround ? Math.Clamp(c.Load / MathF.Max(1f, loadRef), 0f, 1.5f) : 0f;
                float immersion = onGround ? c.SnowSinkage : 0f;

                Span<TreadCell> wheelCells = ts.Cells.AsSpan(i * TreadSnow.Cells, TreadSnow.Cells);
                // Tread payload and capacity are both stored per metre of out-of-plane width.
                tirePickups[i].Add(ts.Incoming[i]);
                ts.Incoming[i] = default;
                TreadSnow.Step(wheelCells, releases, out int relCount, in tirePickups[i], out SnowPayload overflow,
                    ts.Phase[i], advance, immersion, den, coh, loadFrac, rimSpeed, ts.PrevSpeed[i], groundSpeed, rEff, width: 1f, dt: dt);
                ts.Phase[i] = MathHelper.WrapAngle(ts.Phase[i] + advance);
                ts.PrevSpeed[i] = rimSpeed;
                ts.TireSnowLoad[i] = TreadSnow.Load(wheelCells, rEff);
                telemetry.PackedCompressions = WheeledSnow.PackTread(telemetry.PackedCompressions, i, c.SlipRatio, ts.TireSnowLoad[i]);

                Vector2 hubSim = c.Hub;
                Vector2 frameVelocity = vehicle.Submarine?.Velocity ?? Vector2.Zero;
                overflow.Add(ts.Pending[i]);
                ts.Pending[i] = default;
                if (overflow.Mass > 0)
                {
                    Vector2 ovWorld = ConvertUnits.ToDisplayUnits((onGround ? c.Ground : hubSim - up * rEff) + frameOffset);
                    WeatherBridge.ReleaseWheelSnow(ovWorld, body.GetLinearVelocityFromWorldPoint(hubSim) + frameVelocity, 0f, ref overflow);
                    ts.Pending[i].Add(overflow);
                }
                float rimOut = MathF.Abs(rimSpeed) * .16f;
                for (int r = 0; r < relCount; r++)
                {
                    ref readonly TreadRelease rel = ref releases[r];
                    SnowPayload chunk = rel.Payload;
                    if (chunk.Mass <= 0) continue;
                    (float sa, float ca) = MathF.SinCos(rel.Angle);
                    Vector2 outward = -up * ca - forward * (sa * projection);
                    Vector2 spinTan = up * sa - forward * (ca * projection);
                    Vector2 releasePoint = hubSim + outward * rEff;
                    Vector2 relWorld = ConvertUnits.ToDisplayUnits(releasePoint + frameOffset);
                    Vector2 relVel = body.GetLinearVelocityFromWorldPoint(releasePoint) + frameVelocity + spinTan * rimSpeed + outward * rimOut;
                    WeatherBridge.ReleaseWheelSnow(relWorld, relVel, -MathF.Sign(rimSpeed) * Math.Clamp(MathF.Abs(rel.Slip) * 2.5f + 4f, 3f, 20f), ref chunk);
                    ts.Pending[i].Add(chunk);
                }
            }
        }
        if (drag != Vector2.Zero) body.ApplyForce(drag, body.WorldCenter);
        telemetry.Brake = state.AppliedBrake;
        telemetry.WheelSpeeds = WheelDriveline.Pack(in state.Wheels);
        telemetry.Gear = state.Gear;
        telemetry.EngineRpm = state.EngineRpm;
        telemetry.EngineLoad = state.EnginePowerFraction;
        telemetry.Powertrain = WheelDriveline.Powertrain(state.FuelRack, state.ClutchTorque, spec.Drivetrain.PeakTorque);
        telemetry.Clutch = state.Clutch;
        telemetry.BeltSpeed = state.BeltSpeed;
        telemetry.DriveSlip = state.BeltSpeed - speed;
        telemetry.AverageGroundSpeed = speed;
        telemetry.TotalLoad = totalLoad;
        telemetry.TotalTraction = state.LastTraction;
        telemetry.ContactMask = mask;
        telemetry.ContactCount = (byte)System.Numerics.BitOperations.PopCount(mask);
    }

    // The C-4310 full hull is tagged Roof because its upper face is
    // walkable. The auxiliary suspension stop is a hard-floor safeguard,
    // not a skid plate. Loading it on snow unloads the steer axle twice.
    private static bool BellyBottom(Body body, float low, float high, out float bottom)
    {
        bottom = float.PositiveInfinity;
        for (int i = 0; i < body.FixtureList.Count; ++i)
        {
            Fixture f = body.FixtureList[i];
            if (f.IsSensor || f.UserData is not (VehicleFixtureRole.Hull or VehicleFixtureRole.Roof) ||
                f.Shape is not FarseerPhysics.Collision.Shapes.PolygonShape shape) continue;
            var vertices = shape.Vertices;
            for (int j = 0; j < vertices.Count; ++j)
                TruckBellyFootprint.ClipEdge(vertices[j], vertices[(j + 1) % vertices.Count], low, high, ref bottom);
        }
        return float.IsFinite(bottom);
    }

    private static void Belly(Body body, Vector2 frame, float firstX, float lastX, float width,
        float projection, Vector2 gravity, float inertia, float dt, ReadOnlySpan<WheelContact> wheels, bool projectedHull)
    {
        if (!(width > 0) || !WeatherBridge.HasWheelLoad) return;
        // Resolve the underbody in narrow strips. Read them all before
        // stamping: a berm from one strip cannot lift a neighbour this tick.
        const int strips = 16;
        Span<(Vector2 point, int node, float width, float speed, float support, float work)> stamps =
            stackalloc (Vector2, int, float, float, float, float)[strips];
        int stampCount = 0;
        var footprint = new TruckBellyFootprint(firstX, lastX, width, projection);
        float pitch = footprint.Span / strips;
        float half = pitch * MathF.Abs(MathF.Cos(body.Rotation)) * .5f;
        if (!(half > 0)) return;
        Vector2 velocity = body.LinearVelocity + gravity * dt;
        float spin = body.AngularVelocity;
        foreach (ref readonly WheelContact c in wheels)
        {
            Vector2 impulse = c.Normal * (c.Load * dt) + c.Tangent * (c.Impulse + c.ResistanceImpulse);
            velocity += impulse / body.Mass;
            spin += WheeledDrive.Cross(c.Arm, impulse) / inertia;
        }

        // Soft snow beneath an open undercarriage yields laterally into the wheel ruts
        // rather than acting as a rigid hydraulic jack. Cap total vertical belly buoyancy
        // so loose snow can never lift half the truck's weight off the driven tyres.
        float totalWeight = body.Mass * gravity.Length();
        float maxBellyVertical = totalWeight * 0.16f;
        float usedBellyVertical = 0f;
        bool positive = velocity.X > 0;
        float previousDepth = 0;
        for (int j = 0; j < strips; ++j)
        {
            int i = positive ? strips - j - 1 : j;
            float x = footprint.Start + (i + .5f) * pitch;
            // The truck hull fixture is already in the projected frame;
            // inverse projection belongs only to legacy side-plane shapes.
            float low = x, high = x;
            if (!projectedHull) footprint.SourceRange(x, out low, out high);
            if (!BellyBottom(body, low, high, out float y)) { previousDepth = 0; continue; }
            Vector2 point = body.GetWorldPoint(new Vector2(x, y));
            Vector2 world = ConvertUnits.ToDisplayUnits(point + frame);
            if (!WeatherBridge.ReadBelly(world, out BellySample sample, out int node)) { previousDepth = 0; continue; }

            Vector2 normal = new(sample.NormalX, sample.NormalY);
            Vector2 tangent = new(normal.Y, -normal.X);
            Vector2 arm = point - body.WorldCenter;
            Vector2 relative = velocity + new Vector2(-arm.Y, arm.X) * spin;
            float approach = Vector2.Dot(relative, normal);
            float stripWidth = footprint.StripWidth(i, strips);
            float area = stripWidth * (2 * half / normal.Y);
            float inverse = Response(body, point, normal, point, normal);
            float rawSupport = sample.Reaction(area, approach, inverse, dt);
            float support = MathF.Min(rawSupport, MathF.Max(0f, maxBellyVertical - usedBellyVertical));
            usedBellyVertical += support;
            float speed = Vector2.Dot(relative, tangent);
            // Side-by-side strips must not each plough the full bow wave.
            // Leading edge displaces snow laterally into the open tyre trenches.
            float exposed = MathF.Max(0, sample.Stroke - previousDepth);
            previousDepth = sample.Stroke;
            float plow = SnowMaterial.BulldozingResistance(stripWidth * 0.72f, exposed, sample.Density, sample.Cohesion);
            float stop = MathF.Abs(speed) / (dt * Response(body, point, tangent, point, tangent));
            float loss = MathF.Min(stop, sample.Friction * support + plow);
            Vector2 force = normal * support - tangent * MathF.CopySign(loss, speed);
            body.ApplyForce(force, point);
            velocity += force * (dt / body.Mass);
            spin += WheeledDrive.Cross(arm, force) * dt / inertia;
            float deliveredPlow = plow > 0f ? loss * plow / MathF.Max(.000001f, sample.Friction * support + plow) : 0f;
            float work = deliveredPlow * MathF.Abs(speed) * dt;
            if (support > 0f || work > 0f)
                stamps[stampCount++] = (world, node, stripWidth, speed * tangent.X, support, work);
        }
        float rake = MathF.Tan(body.Rotation);
        for (int i = 0; i < stampCount; ++i)
        {
            ref readonly var stamp = ref stamps[i];
            WeatherBridge.LoadBelly(stamp.point, stamp.node, half, stamp.width, rake,
                stamp.speed, dt, stamp.support, stamp.work);
        }
    }

    private static int Quantize(float value, float maximum) => (int)Math.Clamp(MathF.Round(value / maximum * 255), 0, 255);

    internal static float TyreRadius(WheeledSpec spec, float health) => spec.DeflatedRadius + (1 - spec.DeflatedRadius) * health;

    private static float Response(Body body, Vector2 a, Vector2 axisA, Vector2 b, Vector2 axisB)
    {
        if (body.BodyType != BodyType.Dynamic || !(body.Mass > 0)) return 0;
        float inertia = BodyInertia.Centroidal(body.Inertia, body.Mass, body.LocalCenter);
        float torqueA = WheeledDrive.Cross(a - body.WorldCenter, axisA);
        float torqueB = WheeledDrive.Cross(b - body.WorldCenter, axisB);
        return Vector2.Dot(axisA, axisB) / body.Mass + (!body.FixedRotation && inertia > 0 ? torqueA * torqueB / inertia : 0);
    }
}
