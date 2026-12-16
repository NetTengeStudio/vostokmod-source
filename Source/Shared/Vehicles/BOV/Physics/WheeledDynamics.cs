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
        internal float Length;
        internal Vector2 Point, Normal, SurfaceVelocity, SurfacePoint;
    }

    private static readonly Body[] scratchBodies = new Body[TrackedLayout.MaxRoadWheels];
    private static readonly Fixture[] scratchFixtures = new Fixture[TrackedLayout.MaxRoadWheels];

    internal static void Step(Body body, float direction, float itemScale, bool inWater, World world,
        in VehicleSpec spec, in VehicleDamageState damage, GroundProbe probe, float throttle, float brake,
        float dt, ref TrackedDriveState state, out VehicleTelemetry telemetry,
        bool engineRunning, float projection)
    {
        telemetry = default;
        int count = spec.Geometry.RoadWheelCount;
        Span<WheelContact> contacts = stackalloc WheelContact[count];
        Span<DeformableSurface> wheelSurfaces = stackalloc DeformableSurface[count];
        Span<ProbeResult> probed = stackalloc ProbeResult[count];
        Span<float> axles = stackalloc float[count];
        contacts.Clear();
        wheelSurfaces.Clear();
        probed.Clear();
        float scale = ConvertUnits.ToSimUnits(itemScale);
        Vector2 forward = new(-MathF.Cos(body.Rotation) * direction, -MathF.Sin(body.Rotation) * direction);
        Vector2 up = new(-MathF.Sin(body.Rotation), MathF.Cos(body.Rotation));
        Vector2 gravity = world.Gravity * body.GravityScale;
        float inertia = BodyInertia.Centroidal(body.Inertia, body.Mass, body.LocalCenter);
        if (!(inertia > 0) || !float.IsFinite(inertia))
        {
            if (state.WheelContacts != null) Array.Clear(state.WheelContacts);
            return;
        }
        float emptyMass = state.WheeledEmptyMass > 0 ? state.WheeledEmptyMass : body.Mass;
        Vector2 emptyCenter = state.WheeledEmptyMass > 0 ? state.WheeledEmptyCenter : body.LocalCenter;
        float wheelRadius = spec.Geometry.WheelRadius * scale;
        float contactWidth = spec.Wheeled.ContactWidthMetres * itemScale / spec.Geometry.NominalScale;
        for (int i = 0; i < count; i++) axles[i] = spec.Geometry.Wheel(i, false).X * scale;
        byte mask = 0;
        float totalLoad = 0, weightedSpeed = 0;
        float omega = 2 * MathF.PI * spec.Suspension.FrequencyHz;
        float staticCompression = gravity.Length() / (omega * omega);
        float stiffnessScale = Math.Clamp(damage.SuspensionStiffness, .1f, 1);
        Item vehicle = VehicleCollisionPolicy.Owner(body.UserData) as Item;
        ushort surfacePredictor = VostokVehicleRiderComponent.Occupant(vehicle, 0)?.ID ?? 0;
        bool activeTyres = vehicle == null || !VehicleCollisionPolicy.IsWreck(vehicle);
        Vector2 frameOffset = vehicle?.Submarine?.SimPosition ?? Vector2.Zero;
        if (activeTyres && up.Y > .2f)
        {
            float currentMass = MathF.Max(emptyMass, body.Mass);
            float massRatio = currentMass / MathF.Max(1f, emptyMass);
            for (int i = 0; i < count; i++)
            {
                float tyreHealth = damage.Tyres(i);
                Vector2 wheel = spec.Geometry.Wheel(i, false) * scale;
                Vector2 anchor = body.Position - forward * wheel.X + up * (wheel.Y + spec.Suspension.RestLength - staticCompression);
                Vector2 estimatedSnow = WeatherBridge.SnowAt(ConvertUnits.ToDisplayUnits(anchor - up * (spec.Suspension.RestLength + wheelRadius) + frameOffset));
                float extraTravel = i >= 1 ? .14f : 0f;
                if (probe.CastWheel(world, body, anchor, up,
                    spec.Geometry.WheelRadius * scale * TyreRadius(spec.Wheeled, tyreHealth), spec.Suspension.ProbeTravel + extraTravel + MathF.Max(0f, estimatedSnow.X),
                    out float length, out Vector2 point, out Vector2 normal))
                {
                    probed[i] = new ProbeResult { Hit = true, Length = length, Point = point, Normal = normal, SurfaceVelocity = probe.SurfaceVelocity, SurfacePoint = probe.SurfacePoint };
                    scratchBodies[i] = probe.SurfaceBody;
                    scratchFixtures[i] = probe.SurfaceFixture;
                    probe.RecordSupport(i);
                }
            }
            // Smoothly damped tandem rocker-beam bogie equalization (Ural-4320 / C-4310 balance-beam rear suspension).
            // Handles both dual-ground articulation and single-axle droop over deep snow ruts/crests without sudden jolts.
            float bogieEq = 0f;
            if (count == 3)
            {
                const float BogieLimit = .16f;
                float probeMax = spec.Suspension.ProbeTravel + .14f;
                float targetEq = 0f;
                if (probed[1].Hit && probed[2].Hit)
                    targetEq = Math.Clamp((probed[1].Length - probed[2].Length) * .48f, -BogieLimit, BogieLimit);
                else if (probed[1].Hit)
                    targetEq = Math.Clamp((probed[1].Length - probeMax) * .32f, -BogieLimit, 0f);
                else if (probed[2].Hit)
                    targetEq = Math.Clamp((probeMax - probed[2].Length) * .32f, 0f, BogieLimit);
                const float BogieOmega = 14f, BogieZeta = .9f;
                float acc = BogieOmega * BogieOmega * (targetEq - state.BogieArticulation) - 2f * BogieZeta * BogieOmega * state.BogieRate;
                state.BogieRate += acc * dt;
                state.BogieArticulation = Math.Clamp(state.BogieArticulation + state.BogieRate * dt, -BogieLimit, BogieLimit);
                if (MathF.Abs(state.BogieArticulation) >= BogieLimit) state.BogieRate *= .5f;
                bogieEq = state.BogieArticulation;
            }
            for (int i = 0; i < count; i++)
            {
                if (!probed[i].Hit) continue;
                ref readonly ProbeResult hit = ref probed[i];
                float share = WheeledDrive.AxleShare(axles, emptyCenter.X * direction, i);
                float tyreHealth = damage.Tyres(i);
                float sprungMass = currentMass * share;
                float spring = sprungMass * omega * omega * stiffnessScale;
                float damperBase = 2 * sprungMass * omega * MathF.Sqrt(stiffnessScale * massRatio);
                Vector2 point = hit.Point, normal = hit.Normal;
                Vector2 arm = point - body.WorldCenter;
                Vector2 relative = body.GetLinearVelocityFromWorldPoint(point) - hit.SurfaceVelocity;
                float support = Vector2.Dot(normal, up);
                float normalSpeed = Vector2.Dot(relative, normal);
                float inverseNormal = InverseAlong(body, arm, normal) +
                    InverseAlong(scratchBodies[i], hit.SurfacePoint - scratchBodies[i].WorldCenter, normal);
                float restLen = spec.Suspension.RestLength + (i == 1 ? bogieEq : i == 2 ? -bogieEq : 0f);
                float compression = restLen - hit.Length;
                float damper = damperBase * (normalSpeed < 0 ? spec.Suspension.CompressionDampingRatio : spec.Suspension.ReboundDampingRatio);
                var springContact = new WheelSpring(compression, hit.Length, normalSpeed, Vector2.Dot(gravity, normal),
                    spring, damper, spec.Suspension.BumpStopLength, spring * spec.Suspension.BumpStopMultiplier,
                    inverseNormal, support, sprungMass * gravity.Length() * spec.Suspension.MaxLoadFactor);
                DeformableSurface snow = WeatherBridge.SurfaceAt(ConvertUnits.ToDisplayUnits(point + frameOffset), spec.Suspension.ProbeTravel + wheelRadius,
                    MathF.Abs(relative.X) > .05f ? relative.X : forward.X * throttle, wheelRadius);
                Vector2 ground = point;
                float groundY = point.Y + frameOffset.Y;
                float snowDepth = scratchBodies[i].BodyType != BodyType.Dynamic && snow.Present && MathF.Abs(snow.Bottom - groundY) <= .04f
                    ? MathF.Max(0, snow.Top - groundY) * MathF.Max(0, normal.Y) : 0;
                if (snowDepth > 0f) wheelSurfaces[i] = snow;
                float radiusRatio = TyreRadius(spec.Wheeled, tyreHealth);
                Vector2 tangent = new(normal.Y, -normal.X);
                if (Vector2.Dot(tangent, forward) < 0) tangent = -tangent;
                float groundSpeed = Vector2.Dot(relative, tangent);
                float rimSpeed = state.Wheels[i].Speed * radiusRatio * Math.Clamp(projection, 0f, 1f);
                float slipRatio = MathF.Abs(WheeledSnow.SlipRatio(rimSpeed, groundSpeed));
                WheelSoilLoad soil = WheeledSnow.Support(in springContact, wheelRadius * radiusRatio, contactWidth,
                    in snow, snowDepth, dt, out float snowHeight, out float load, slipRatio);
                if (!(load > 0) || !float.IsFinite(load)) continue;
                point += normal * snowHeight;
                arm = point - body.WorldCenter;
                relative = body.GetLinearVelocityFromWorldPoint(point) - hit.SurfaceVelocity;
                compression += snowHeight * support;
                VehicleSurfaceDefinition material = VehicleProjectileCatalog.ResolveSurface(scratchFixtures[i], hit.SurfacePoint, inWater);
                bool soft = material.Kind is VehicleSurfaceKind.Dirt or VehicleSurfaceKind.Sand or VehicleSurfaceKind.Mud or VehicleSurfaceKind.Snow;
                float grip, rolling;
                if (snowDepth > 0f)
                {
                    grip = soil.Traction / load;
                    rolling = 0;
                }
                else
                {
                    grip = material.Grip * (1 - material.Slip * .5f) * (soft ? spec.Geometry.Mobility.SoftGrip : 1);
                    rolling = material.RollingResistance * (soft ? spec.Geometry.Mobility.SoftRolling : spec.Geometry.Mobility.HardRolling) * spec.Drivetrain.RollingCoefficient;
                }
                float travel = MathF.Abs(Vector2.Dot(relative, tangent)) * dt;
                if (state.SurfaceGrip != null && snowDepth <= 0f)
                {
                    bool continuous = (state.SurfaceContactMask & (1 << i)) != 0;
                    float transition = spec.Chassis.SurfaceTransitionLength * itemScale;
                    state.SurfaceGrip[i] = VehicleSurfaceTransition.Advance(state.SurfaceGrip[i], grip, travel, transition, continuous);
                    state.SurfaceRollingResistance[i] = VehicleSurfaceTransition.Advance(state.SurfaceRollingResistance[i], rolling, travel, transition, continuous);
                    grip = state.SurfaceGrip[i]; rolling = state.SurfaceRollingResistance[i];
                }
                float hubTravel = spec.Suspension.RestLength - staticCompression - hit.Length + snowHeight * support;
                Vector2 hub = body.Position - forward * axles[i] + up * (spec.Geometry.Wheel(i, false).Y * scale + hubTravel);
                contacts[i] = new WheelContact { Ground = ground, Point = point, Hub = hub, Arm = arm, Normal = normal, Tangent = tangent,
                    SurfaceVelocity = hit.SurfaceVelocity, Load = load, Grip = grip * (snowDepth > 0f ? 1f : spec.Suspension.Grip) * damage.TrackGrip *
                        (spec.Wheeled.DeflatedGrip + (1 - spec.Wheeled.DeflatedGrip) * tyreHealth),
                    Rolling = rolling * (1 + (spec.Wheeled.DeflatedRolling - 1) * (1 - tyreHealth)), Compression = compression,
                    Surface = snowDepth > 0f ? (byte)VehicleSurfaceKind.Snow : (byte)material.Kind,
                    SnowDepth = snowDepth, SnowCompaction = snow.Compaction, SnowSinkage = snowDepth > 0 ? MathF.Max(.012f, soil.Sinkage) : 0f,
                    SnowDensity = snow.Density, SnowCohesion = snow.Cohesion,
                    GroundSpeed = Vector2.Dot(relative, tangent),
                    SoilResistance = soil.Rolling, PlowResistance = soil.Plowing,
                    RadiusRatio = TyreRadius(spec.Wheeled, tyreHealth),
                    SurfaceInverseMass = InverseAlong(scratchBodies[i], hit.SurfacePoint - scratchBodies[i].WorldCenter, tangent) };
                mask |= (byte)(1 << i);
                totalLoad += load;
                weightedSpeed += Vector2.Dot(relative, tangent) * load;
                telemetry.PackedCompressions |= (ulong)Quantize(compression - (restLen - spec.Suspension.RestLength), spec.Suspension.RestLength) << (i * 8);
                telemetry.PackedLoads |= (ulong)Quantize(load, sprungMass * gravity.Length() * spec.Suspension.MaxLoadFactor) << (i * 8);
                telemetry.PackedSurfaces |= (uint)contacts[i].Surface << (i * 4);
                telemetry.WheelSnow = WheeledSnow.Pack(telemetry.WheelSnow, i, contacts[i].SnowSinkage, snow.Compaction,
                    load / (sprungMass * gravity.Length() * spec.Suspension.MaxLoadFactor));
            }
        }
        float speed = totalLoad > 0 ? weightedSpeed / totalLoad : Vector2.Dot(body.LinearVelocity, forward);
        WheeledDrive.Step(ref state, in spec.Drivetrain, spec.Wheeled, contacts, mask, throttle, brake, engineRunning && activeTyres,
            damage.EngineOutput, damage.TransmissionEfficiency, projection, body.Mass, inertia,
            body.LinearVelocity, body.AngularVelocity, gravity, speed, dt, damage.BrakeCapacity);
#if SERVER
        if (WheeledDiagnostics.Streaming)
#endif
        {
            state.WheelContacts ??= new WheelContact[count];
            contacts.CopyTo(state.WheelContacts);
        }
        Span<SnowPayload> tirePickups = stackalloc SnowPayload[count];
        tirePickups.Clear();
        bool reverseOrder = (MathF.Abs(speed) > .05f ? speed : state.BeltSpeed) < 0f;
        for (int stepIdx = 0; stepIdx < count; stepIdx++)
        {
            int i = reverseOrder ? count - 1 - stepIdx : stepIdx;
            if ((mask & (1 << i)) == 0) continue;
            ref readonly WheelContact contact = ref contacts[i];
            Vector2 force = contact.Normal * contact.Load + contact.Tangent * ((contact.Impulse + contact.ResistanceImpulse) / dt);
            body.ApplyForce(force, contact.Point);
            probe.ApplyReaction(i, force);
            if (contact.SnowDepth > 0 && contact.SnowSinkage > 0)
            {
                Vector2 display = ConvertUnits.ToDisplayUnits(contact.Point + frameOffset);
                float half = DeformableSurface.HalfPatch(wheelRadius * contact.RadiusRatio, contact.SnowSinkage);
                var patch = new WheelSnowLoad(half, contactWidth, contact.Load, dt, contact.SnowSinkage,
                    contact.SlipSpeed, contact.ShearWork, contact.Travel, contact.PlowWork,
                    new Vec2(contact.Normal.X, contact.Normal.Y), contact.Tangent.X, ResolvedTyre: true, TyreRadius: wheelRadius * contact.RadiusRatio);
                WeatherBridge.LoadWheel(display, in patch, surfacePredictor, out tirePickups[i]);
                if (Vostok.Diagnostics.SnowLiveTrace.SampleStep)
                    Vostok.Diagnostics.SnowLiveTrace.Write("wheel.snow.contact",
                        $"vehicle={vehicle?.ID} axle={i} loadN={patch.Force:F1} slip={patch.Slip:F3} travel={patch.Travel:F4} shearJ={patch.ShearWork:F4} plowJ={patch.PlowWork:F4} sink={patch.Sinkage:F4} dt={dt:F4}");
            }
        }
        // Vehicle chassis belly / underbody snow interaction in deep snowdrifts (Rankine belly drag + buoyancy + crest leveling)
        if (!inWater && count >= 2)
        {
            float minAxleX = axles[0], maxAxleX = axles[0];
            float minWheelY = spec.Geometry.Wheel(0, false).Y;
            for (int a = 1; a < count; a++)
            {
                if (axles[a] < minAxleX) minAxleX = axles[a];
                if (axles[a] > maxAxleX) maxAxleX = axles[a];
                float wy = spec.Geometry.Wheel(a, false).Y;
                if (wy < minWheelY) minWheelY = wy;
            }
            float bellyHalfSpan = Math.Clamp((maxAxleX - minAxleX) * 0.52f + wheelRadius * 0.45f, 0.45f, 3.4f);
            float bellyLocalY = (minWheelY * scale) - wheelRadius * 0.22f;
            Vector2 bellySim = body.Position - forward * ((minAxleX + maxAxleX) * 0.5f) + up * bellyLocalY;
            Vector2 bellyWorldDisp = ConvertUnits.ToDisplayUnits(bellySim + frameOffset);
            DeformableSurface bellySnow = WeatherBridge.SurfaceAt(bellyWorldDisp, 1.15f);
            if (bellySnow.Present)
            {
                float bellyYMetres = bellySim.Y + frameOffset.Y;
                float snowCrestY = bellySnow.Bottom + MathF.Max(bellySnow.Top - bellySnow.Bottom, bellySnow.AheadDepth);
                float immersion = snowCrestY - bellyYMetres;
                if (immersion > 0.025f && immersion < 1.35f)
                {
                    float bellyWidth = Math.Clamp(contactWidth * 2.4f, 0.9f, 2.6f);
                    // Soft vertical snow bearing cushion + Rankine belly plowing drag (can bog down wheeled rigs in uncompacted deep drifts!)
                    float bellyArea = MathF.Min(6.0f, bellyHalfSpan * 2f * bellyWidth * 0.45f);
                    float maxSupport = body.Mass * gravity.Length() * 0.42f;
                    float upSupport = MathF.Min(maxSupport, bellySnow.CrushPressure * bellyArea * Math.Clamp(immersion / 0.35f, 0.05f, 1.0f));
                    float vertVel = Vector2.Dot(body.LinearVelocity, up);
                    float bellyDamp = vertVel < 0f ? -vertVel * body.Mass * 2.2f * Math.Clamp(immersion / 0.25f, 0f, 1f) : 0f;
                    float horizSpeed = Vector2.Dot(body.LinearVelocity, forward);
                    float plowDrag = MathF.Abs(horizSpeed) > 0.05f
                        ? Vostok.Weather.Snow.SnowMaterial.BulldozingResistance(bellyWidth, MathF.Min(immersion, 0.65f), bellySnow.Density, bellySnow.Cohesion) * (0.45f + 0.55f * (1f - bellySnow.Compaction))
                        : 0f;
                    float maxDrag = body.Mass * (MathF.Abs(horizSpeed) / MathF.Max(dt, 0.016f)) * 0.35f;
                    Vector2 bellyForce = up * (upSupport + bellyDamp) - forward * (MathF.Sign(horizSpeed) * MathF.Min(plowDrag, maxDrag));
                    body.ApplyForce(bellyForce, bellySim);
                    WeatherBridge.LoadBelly(bellyWorldDisp, bellyHalfSpan, horizSpeed, dt);
                }
            }
        }
        if (Vostok.Weather.WeatherService.Authority && vehicle?.GetComponent<VostokVehicleComponent>() is { } tracked && spec.Wheeled != null && count <= WheeledSnow.Axles)
        {
            TreadSnowState ts = tracked.TreadSnow ??= new TreadSnowState();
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
                float groundSpeed = onGround && c.SnowDepth > 0f ? c.GroundSpeed : Vector2.Dot(body.LinearVelocity, forward);
                ref readonly DeformableSurface surf = ref wheelSurfaces[i];
                float den = surf.Present ? surf.Density : 220f;
                float coh = surf.Present ? surf.Cohesion : 60f;
                float loadFrac = onGround ? Math.Clamp(c.Load / MathF.Max(1f, loadRef), 0f, 1.5f) : 0f;
                float immersion = onGround ? c.SnowSinkage : 0f;

                Span<TreadCell> wheelCells = ts.Cells.AsSpan(i * TreadSnow.Cells, TreadSnow.Cells);
                // Tread payload and capacity are both stored per metre of out-of-plane width.
                TreadSnow.Step(wheelCells, releases, out int relCount, in tirePickups[i], out SnowPayload overflow,
                    ts.Phase[i], advance, immersion, den, coh, loadFrac, rimSpeed, ts.PrevSpeed[i], groundSpeed, rEff, width: 1f, dt: dt);
                ts.Phase[i] = MathHelper.WrapAngle(ts.Phase[i] + advance);
                ts.PrevSpeed[i] = rimSpeed;
                ts.TireSnowLoad[i] = TreadSnow.Load(wheelCells, rEff);
                telemetry.PackedCompressions = WheeledSnow.PackTread(telemetry.PackedCompressions, i, c.SlipRatio, ts.TireSnowLoad[i]);

                Vector2 wheelLocal = spec.Geometry.Wheel(i, false) * scale;
                Vector2 hubSim = onGround ? c.Hub : body.Position - forward * wheelLocal.X + up * wheelLocal.Y;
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
                    Vector2 outward = -up * ca - forward * sa;
                    Vector2 spinTan = up * sa - forward * ca;
                    Vector2 releasePoint = hubSim + outward * rEff;
                    Vector2 relWorld = ConvertUnits.ToDisplayUnits(releasePoint + frameOffset);
                    Vector2 relVel = body.GetLinearVelocityFromWorldPoint(releasePoint) + frameVelocity + spinTan * rimSpeed + outward * rimOut;
                    WeatherBridge.ReleaseWheelSnow(relWorld, relVel, -MathF.Sign(rimSpeed) * Math.Clamp(MathF.Abs(rel.Slip) * 2.5f + 4f, 3f, 20f), ref chunk);
                    ts.Pending[i].Add(chunk);
                }
            }
        }
        if (!inWater && spec.Geometry.BodyDragArea > 0)
        {
            VehicleMeteoState air = VehicleFireSupport.Air;
            float ratio = itemScale / spec.Geometry.NominalScale;
            body.ApplyForce(GroundAerodynamics.Force(body.LinearVelocity - air.Wind, air.AirDensity,
                spec.Geometry.BodyDragArea * ratio * ratio), body.WorldCenter);
        }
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

    private static int Quantize(float value, float maximum) => (int)Math.Clamp(MathF.Round(value / maximum * 255), 0, 255);

    internal static float TyreRadius(WheeledSpec spec, float health) => spec.DeflatedRadius + (1 - spec.DeflatedRadius) * health;

    private static float InverseAlong(Body body, Vector2 arm, Vector2 axis)
    {
        if (body.BodyType != BodyType.Dynamic || !(body.Mass > 0)) return 0;
        float inertia = BodyInertia.Centroidal(body.Inertia, body.Mass, body.LocalCenter);
        float cross = WheeledDrive.Cross(arm, axis);
        return 1 / body.Mass + (inertia > 0 ? cross * cross / inertia : 0);
    }
}
