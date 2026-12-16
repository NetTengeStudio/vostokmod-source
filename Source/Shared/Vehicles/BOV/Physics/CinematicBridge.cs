using System;
using System.Runtime.CompilerServices;
using Barotrauma;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Rotorcraft;
using FarseerPhysics;
using FarseerPhysics.Dynamics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles;

public static class CinematicBridge
{
    public const int Version = 5;
    public const int PoseFloats = RotorcraftPose.Floats;
    private static readonly ConditionalWeakTable<Item, Physics.GroundProbe> probes = new();

    private readonly struct LiveAirframe : ICinematicAirframe
    {
        private readonly Item item;
        private readonly Physics.VostokVehicleComponent tracked;
        internal LiveAirframe(Item item, Physics.VostokVehicleComponent tracked) { this.item = item; this.tracked = tracked; }
        public RotorcraftRuntime Runtime => tracked.Rotor;
        public Body Body => item.body.FarseerBody;
        public Vector2 Frame => item.Submarine?.SimPosition ?? Vector2.Zero;
        public bool Authoritative => Physics.VehicleFleetStore.IsAuthoritative;
        public bool Master { get => tracked.Ignition.Requested; set => tracked.Ignition.Requested = value; }
        public bool Critical
        {
            get
            {
                bool critical = Physics.RotorcraftDynamics.Critical(item, tracked.Rotor, tracked.Modules);
                if (critical && tracked.Rotor.Cinematic.Active)
                    Vostok.Core.ModLog.Once($"BOV_CIN_CRIT #{item.ID} cond={item.Condition:0}/{item.MaxCondition:0} lost={tracked.Rotor.LostSections} trans={tracked.Modules.Health(Physics.VehicleModuleId.Transmission):0.00} ur={tracked.Modules.Health(Physics.VehicleModuleId.UpperRotor):0.00} lr={tracked.Modules.Health(Physics.VehicleModuleId.LowerRotor):0.00} e0={tracked.Modules.Health(Physics.VehicleModuleId.Engine):0.00} e1={tracked.Modules.Health(Physics.VehicleModuleId.SecondEngine):0.00} hyd={tracked.Modules.Health(Physics.VehicleModuleId.Hydraulics):0.00}");
                return critical;
            }
        }
        public void Orient(float heading) => tracked.Steering.Restore(heading);
        public bool Cast(Vector2 from, Vector2 to, Vector2 up, out Vector2 point, out Vector2 normal)
        {
            point = normal = default;
            if (GameMain.World == null) return false;
            Vector2 frame = Frame;
            var probe = probes.GetValue(item, static _ => new Physics.GroundProbe());
            if (!probe.Cast(GameMain.World, item.body.FarseerBody, from - frame, to - frame, up, out _, out _, out Vector2 local, out normal)) return false;
            point = local + frame;
            return true;
        }
    }

    private sealed class BridgeSandbox
    {
        internal readonly SandboxAirframe Airframe;
        internal readonly VehicleGeometry Geometry;
        internal readonly string ContentRoot;
        internal BridgeSandbox(SandboxAirframe airframe, VehicleGeometry geometry, string contentRoot) { Airframe = airframe; Geometry = geometry; ContentRoot = contentRoot; }
    }

    public static bool IsActive() => Plugin.CinematicAvailable;

    public static bool Acquire(Item item, ulong owner) => Live(item, out LiveAirframe airframe) && item.body.FarseerBody.BodyType == BodyType.Dynamic && CinematicAirframe.Acquire(airframe, owner);
    public static bool WarmStart(Item item, ulong owner, Vector2 velocity) => Live(item, out LiveAirframe airframe) && CinematicAirframe.WarmStart(airframe, owner, velocity);
    public static bool Command(Item item, ulong owner, Vector2 velocity, Vector2 acceleration, float heading, uint switches) => Live(item, out LiveAirframe airframe) && CinematicAirframe.Command(airframe, owner, velocity, acceleration, heading, switches);
    public static void Release(Item item, ulong owner, bool completed) { if (Live(item, out LiveAirframe airframe)) CinematicAirframe.Release(airframe, owner, completed); }
    public static bool Observe(Item item, out Vector4 motion, out Vector4 attitude, out Vector4 limits, out Vector4 geometry, out uint flags)
    {
        motion = attitude = limits = geometry = default; flags = 0;
        return Live(item, out LiveAirframe airframe) && CinematicAirframe.Observe(airframe, out motion, out attitude, out limits, out geometry, out flags);
    }
    public static bool Surface(Item item, Vector2 site, out Vector4 support) { support = default; return Live(item, out LiveAirframe airframe) && CinematicAirframe.Surface(airframe, site, out support); }
    public static bool Envelope(Item item, out Vector4 envelope, out Vector4 regulation) { envelope = regulation = default; return Live(item, out LiveAirframe airframe) && CinematicAirframe.Envelope(airframe.Runtime, out envelope, out regulation); }
    public static bool Trace(Item item, Vector2 from, Vector2 to, out Vector2 point, out Vector2 normal) { point = normal = default; return Live(item, out LiveAirframe airframe) && CinematicAirframe.Trace(airframe, from, to, out point, out normal); }
    public static bool Outwash(Item item, Vector2 point, out Vector4 flow) { flow = default; return Live(item, out LiveAirframe airframe) && CinematicAirframe.Outwash(airframe, point, out flow); }

    public static object SandboxCreate(Item template, Vector2 originSim, uint seed)
    {
        if (template is not { Removed: false } || template.GetComponent<Physics.VostokVehicleComponent>() is not { } tracked) return null;
        VehicleGeometry geometry = VehicleGeometry.For(template);
        if (geometry.Rotorcraft is not { } spec || !Physics.VehicleProjectileCatalog.TryGetVehicle(template.Prefab.Identifier.ToString(), out var definition) ||
            definition.Fixtures is not { Length: > 0 } fixtures) return null;
        var outlines = new Vector2[fixtures.Length][];
        var depths = new Vector2[fixtures.Length];
        for (int i = 0; i < fixtures.Length; i++)
        {
            if (fixtures[i].VerticesDisplay == null) return null;
            outlines[i] = fixtures[i].VerticesDisplay; depths[i] = fixtures[i].DepthDisplay;
        }
        float scale = template.Scale / geometry.NominalScale;
        if (!(scale > 0f) || !float.IsFinite(scale)) return null;
        Vector2 start = ConvertUnits.ToSimUnits(template.WorldPosition);
        var sandbox = new RotorcraftSandbox(spec, outlines, depths, scale, originSim, start, tracked.Steering.Heading, seed) { Gusts = true, Surface = SandboxSurface };
        string root = Core.VehicleModelCatalog.PackageRoot(template.Prefab.ContentPackage?.Dir ?? "");
        if (string.IsNullOrWhiteSpace(root) || !System.IO.Directory.Exists(System.IO.Path.Combine(root, "Shaders"))) {
            root = Vostok.Core.ModAssets.Resolve("Content/Vehicles");
        }
        return new BridgeSandbox(new SandboxAirframe(sandbox), geometry, root);
    }

    public static void SandboxGround(object sandbox, ReadOnlySpan<Vector2> polygon, float grip)
    {
        if (sandbox is BridgeSandbox { Airframe: var airframe }) airframe.Sandbox.AddGround(polygon, grip > 0f && float.IsFinite(grip) ? grip : RotorcraftSandbox.DefaultGrip);
    }

    private static Core.DeformableSurface SandboxSurface(Vector2 point, float reach) => WeatherBridge.SurfaceAt(ConvertUnits.ToDisplayUnits(point), reach);

    public static void SandboxConfigure(object sandbox, float payloadKg, Vector2 wind, bool gusts)
    {
        if (sandbox is not BridgeSandbox { Airframe: var airframe } || !float.IsFinite(payloadKg) || payloadKg < 0f || !float.IsFinite(wind.X) || !float.IsFinite(wind.Y)) return;
        airframe.Sandbox.PayloadMass = payloadKg; airframe.Sandbox.Wind = wind; airframe.Sandbox.Gusts = gusts;
    }

    public static bool SandboxStep(object sandbox, float dt)
    {
        if (sandbox is not BridgeSandbox { Airframe: var airframe } || !(dt > 0f) || dt > .1f) return false;
        airframe.Sandbox.Advance(dt);
        Vector2 position = airframe.Sandbox.Body.Position;
        return float.IsFinite(position.X) && float.IsFinite(position.Y) && float.IsFinite(airframe.Sandbox.Body.Rotation);
    }

    public static bool SandboxPose(object sandbox, Span<float> pose)
    {
        if (sandbox is not BridgeSandbox { Airframe: var airframe } || pose.Length < PoseFloats) return false;
        RotorcraftPose.Capture(airframe.Runtime, airframe.Body, airframe.Frame).Write(pose);
        return true;
    }

    public static bool SandboxAcquire(object sandbox, ulong owner) => sandbox is BridgeSandbox { Airframe: var airframe } && CinematicAirframe.Acquire(airframe, owner);
    public static bool SandboxWarmStart(object sandbox, ulong owner, Vector2 velocity) => sandbox is BridgeSandbox { Airframe: var airframe } && CinematicAirframe.WarmStart(airframe, owner, velocity);
    public static bool SandboxCommand(object sandbox, ulong owner, Vector2 velocity, Vector2 acceleration, float heading, uint switches) => sandbox is BridgeSandbox { Airframe: var airframe } && CinematicAirframe.Command(airframe, owner, velocity, acceleration, heading, switches);
    public static void SandboxRelease(object sandbox, ulong owner, bool completed) { if (sandbox is BridgeSandbox { Airframe: var airframe }) CinematicAirframe.Release(airframe, owner, completed); }
    public static bool SandboxObserve(object sandbox, out Vector4 motion, out Vector4 attitude, out Vector4 limits, out Vector4 geometry, out uint flags)
    {
        motion = attitude = limits = geometry = default; flags = 0;
        return sandbox is BridgeSandbox { Airframe: var airframe } && CinematicAirframe.Observe(airframe, out motion, out attitude, out limits, out geometry, out flags);
    }
    public static bool SandboxSurface(object sandbox, Vector2 site, out Vector4 support) { support = default; return sandbox is BridgeSandbox { Airframe: var airframe } && CinematicAirframe.Surface(airframe, site, out support); }
    public static bool SandboxEnvelope(object sandbox, out Vector4 envelope, out Vector4 regulation) { envelope = regulation = default; return sandbox is BridgeSandbox { Airframe: var airframe } && CinematicAirframe.Envelope(airframe.Runtime, out envelope, out regulation); }
    public static bool SandboxTrace(object sandbox, Vector2 from, Vector2 to, out Vector2 point, out Vector2 normal) { point = normal = default; return sandbox is BridgeSandbox { Airframe: var airframe } && CinematicAirframe.Trace(airframe, from, to, out point, out normal); }
    public static bool SandboxOutwash(object sandbox, Vector2 point, out Vector4 flow) { flow = default; return sandbox is BridgeSandbox { Airframe: var airframe } && CinematicAirframe.Outwash(airframe, point, out flow); }

    public static bool IsRotorcraft(Item item)
    {
        if (item is not { Removed: false } || item.GetComponent<Physics.VostokVehicleComponent>() is not { } tracked) return false;
        return (VehicleGeometry.TryForPrefab(item.Prefab.Identifier, out VehicleGeometry owned) ? owned : tracked.Spec.Geometry)?.IsRotorcraft == true;
    }

    public static int PassengerSeats(Item item, Span<int> seats)
    {
        if (item is not { Removed: false } || item.GetComponent<Physics.VostokVehicleComponent>() == null) return 0;
        VehicleGeometry geometry = VehicleGeometry.For(item);
        return VehicleSeatSpec.AddressablePassengers(geometry.Seats, seats);
    }

    public static Character Occupant(Item item, int seat) => item is { Removed: false } && seat >= 0 && seat < VehicleGeometry.For(item).SeatCount
        ? Physics.VostokVehicleRiderComponent.Occupant(item, seat) : null;

    public static bool Actor(Item item, Character character, int seat, byte operation)
    {
        if (!Physics.VehicleFleetStore.IsAuthoritative || item is not { Removed: false } || character is not { Removed: false }) return false;
        return operation switch
        {
            0 => seat >= 0 && seat < VehicleGeometry.For(item).SeatCount && Plugin.BeginBoarding(character, item.ID, (byte)seat),
            1 => Disembark(item, character),
            2 => !Physics.VehicleBoardingService.IsBoarding(character) && !Physics.VehicleApproachService.IsApproaching(character),
            3 => CancelActor(character),
            4 => seat >= 0 && seat < VehicleGeometry.For(item).SeatCount && Plugin.PlaceInSeat(character, item, (byte)seat),
            5 => Plugin.RollbackCinematicSeat(character, item),
            _ => false
        };
    }

    private static readonly ConditionalWeakTable<Character, string> refusals = new();

    public static string Refusal(Character character) => character != null && refusals.TryGetValue(character, out string reason) ? reason : "";

    private static bool Refuse(Character character, string reason) { refusals.AddOrUpdate(character, reason); return false; }

    private static bool Disembark(Item item, Character character)
    {
        if (item.GetComponent<Physics.VostokVehicleComponent>() is not { Rotor: { } rotor } tracked) return Refuse(character, "not a rotorcraft");
        if (!rotor.Report.WeightOnWheels) return Refuse(character, "weight is not on the wheels yet");
        if (item.body is not { } body) return Refuse(character, "airframe has no body");
        if (body.LinearVelocity.LengthSquared() > Physics.VehicleCollisionPolicy.StationarySpeedSquared || MathF.Abs(body.AngularVelocity) > .2f)
            return Refuse(character, $"airframe still moving (speed {body.LinearVelocity.Length():0.00} m/s, spin {body.AngularVelocity:0.00})");
        if (!Physics.VostokVehicleRiderComponent.TryGetSeat(character, out Item owner, out int index) || owner != item ||
            !Physics.VehicleBoardingService.ExitAligned(item,tracked,(byte)index)) return Refuse(character,"unstable door projection");
        if (Physics.VostokVehicleRiderComponent.TryGetSeat(character, out Item seatedIn, out _) && seatedIn == item)
        {
            Physics.VehicleClimbPlan.TakeRefusal(character);
            if (!Physics.VostokVehicleRiderComponent.PrepareExit(item, character))
            {
                string door = Physics.VehicleClimbPlan.TakeRefusal(character);
                return Refuse(character, "no clear exit position or no ground under the door; the person stays seated" + (door == "" ? " (see the BOV_EXIT lines)" : ": " + door));
            }
        }
        if (!Plugin.Eject(character, item.ID)) return Refuse(character, "seat service refused the exit (no seat, no clear exit, or blocked line of sight)");
        if (!Physics.VehicleBoardingService.IsBoarding(character)) return Refuse(character, "exit accepted but no door traversal started; the seat is already released and the person stands where it was (door projection unsupported or the climb was refused)");
        refusals.Remove(character);
        return true;
    }

    private static bool CancelActor(Character character)
    {
        Physics.VehicleApproachService.Cancel(character);
        Physics.VehicleBoardingService.Cancel(character);
        return true;
    }

    public static string Ending(Character character) => Physics.VehicleBoardingService.LastEnding(character);

    private static bool Live(Item item, out LiveAirframe airframe)
    {
        airframe = default;
        if (!Plugin.CinematicAvailable || item is not { Removed: false, body.Enabled: true } || item.GetComponent<Physics.VostokVehicleComponent>() is not { Rotor: { } rotor } tracked) return false;
        rotor.SyncWorldScale(item.Scale, tracked.Spec.Geometry.NominalScale);
        airframe = new LiveAirframe(item, tracked);
        return true;
    }

#if CLIENT
    private static ulong listenerOwner;
    private static double listenerAt;
    private static Vector2 listenerVelocity;
    internal static bool ListenerActive => listenerOwner != 0 && Timing.TotalTime >= listenerAt && Timing.TotalTime - listenerAt < .5;
    internal static Vector2 ListenerVelocity => ListenerActive ? listenerVelocity : Vector2.Zero;

    public static void CameraListener(ulong owner, Vector2 velocity, bool enabled)
    {
        if (owner == 0) return;
        if (!enabled) { if (listenerOwner == owner) listenerOwner = 0; return; }
        if (!float.IsFinite(velocity.X) || !float.IsFinite(velocity.Y)) return;
        listenerOwner = owner; listenerAt = Timing.TotalTime; listenerVelocity = velocity;
    }

    public static void PresentationGain(Item item, float gain)
    {
        if (item is { Removed: false } && float.IsFinite(gain) && item.GetComponent<VostokVehicleVisualComponent>() is { } visual)
            visual.CinematicGain = Math.Clamp(gain, 0f, 1f);
    }

    public static object GhostCreate(object sandbox) => sandbox is BridgeSandbox owned
        ? VehicleMeshRenderer.CreateGhost(owned.Geometry, owned.Airframe.Runtime.Spec, owned.Airframe.Runtime.WorldScale, owned.ContentRoot) : null;

    public static bool GhostPrepare(object ghost, Microsoft.Xna.Framework.Graphics.GraphicsDevice graphics, ReadOnlySpan<float> pose, float dt, float zoom) =>
        VehicleMeshRenderer.PrepareGhost(graphics, ghost, pose, dt, zoom);

    public static bool GhostDraw(object ghost, Microsoft.Xna.Framework.Graphics.SpriteBatch batch, Color color, float depth) =>
        VehicleMeshRenderer.DrawGhost(batch, ghost, color, depth);

    public static void GhostDispose(object ghost) => VehicleMeshRenderer.DisposeGhost(ghost);

    public static bool IsRoundReadyClient() => !Plugin.CinematicAvailable || (Input.VehicleConfigChannel.IsReady && VehicleMeshRenderer.AreRoundModelsReady());
#else
    public static bool IsClientVerified(Barotrauma.Networking.Client client) => !Plugin.CinematicAvailable || Input.VehicleConfigChannel.IsVerified(client);
#endif
}
