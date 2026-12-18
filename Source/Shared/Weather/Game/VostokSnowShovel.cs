using System;
using System.Runtime.CompilerServices;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.Networking;
using FarseerPhysics;
using Microsoft.Xna.Framework;
using Vostok.Core;
using Vostok.Weather.Snow;
#if CLIENT
using Microsoft.Xna.Framework.Graphics;
#endif

namespace Vostok.Weather;

public sealed class VostokSnowShovel : ItemComponent, IServerSerializable
#if CLIENT
    , IDrawableComponent
#endif
{
    public const float BladeSpan = .35f, Bite = .43f, CutDepth = .21f, CapacityKg = 12, WorkWatts = 310, HandReach = 2.35f;
    internal const float BladeOffset = .455f, FrontGripOffset = .08f, LoadOffset = .320f, LoadHeight = -.009f, ScoopVolumeDensity = 175f;
    internal const float HandReachSq = HandReach * HandReach;
    internal const double MaxMassPerSpan = (double)CapacityKg / BladeSpan;
    private const double LoadByteScale = 255.0 * BladeSpan / CapacityKg;

    private readonly ShovelRigSolver rig;
    private ShovelStrokeState strokeState;
    private SnowPayload payload;
    internal double CarriedMassKg => WeatherService.Authority ? payload.Mass * BladeSpan : shownMass * (CapacityKg / 255.0);
    internal int StrokeId => strokeState.Id;
    internal byte DisplayVolume => shownVolume;
    private Vec2 lastBladeWorld, bladeVelocity;
    private double strokeWork;
    private int cutSample, released;
    private Vec2 previousEdge;
    private float releaseSpeed;
    private Vec2 throwDirection;
    private const int CutSamples = 24, ReleaseSamples = 16;
    private uint payloadEpoch;
    private byte shownMass, shownVolume;

#if SERVER
    private byte sentMass, sentVolume;
    private double nextPublish;
#endif

#if CLIENT
    private ShovelSnowSim snowSim;
    private ShovelSnowSurface snowSurface;
    private bool predictedStroke;
    private double predictedStrokeStartedAt;
    private float lastServerStamp = float.NegativeInfinity;
    private float clientParticleResidue;
    private SnowPayload previewLoad;
#endif

    public VostokSnowShovel(Item item, ContentXElement element) : base(item, element)
    {
        Holdable holdable = item.GetComponent<Holdable>() ?? throw new InvalidOperationException("snow shovel needs a holdable component");
        rig = new ShovelRigSolver(holdable);
        item.IsShootable = true;
        IsActive = true;
    }

    private Vec2 Blade => WeatherMap.Local(item.WorldPosition) + BladeAxis * BladeOffset;

    private Vec2 BladeAxis
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            float rotation = item.body?.Rotation ?? 0f;
            float facing = item.body?.Dir ?? 1f;
            (float sin, float cos) = MathF.SinCos(rotation);
            return new Vec2(cos * facing, sin * facing);
        }
    }

    public override bool Use(float deltaTime, Character character = null)
    {
        bool authority = WeatherService.Authority;
#if CLIENT
        bool localPredict = !authority && ReferenceEquals(character, Character.Controlled);
#else
        const bool localPredict = false;
#endif
        if ((!authority && !localPredict) || !WeatherService.Active || !SnowRuntime.Ready ||
            !CanStroke(character) || !character.IsKeyDown(InputType.Shoot)) return false;

        EnterRound();
        if (strokeState.Active) return false;

        Vec2 cursor = WeatherMap.Local(character.CursorWorldPosition);
        Vec2 origin = WeatherMap.Local(character.WorldPosition);
        bool aim = character.IsKeyDown(InputType.Aim);
        bool hasLoad = authority ? payload.Mass > 0 : (shownMass > 0 || shownVolume > 0);
        if (!float.IsFinite(cursor.X + cursor.Y) || (aim && !hasLoad)) return false;

        SnowField cover = SnowRuntime.Field;
        if (cover == null) return false;

        // A held trigger must unload a full pan before the next bite. Reuse
        // the normal throw stroke and its mass reservations. An explicit aim
        // always retains the player's direction, even for a partial load.
        if (!aim && (authority ? payload.Mass >= MaxMassPerSpan - 1e-5 : shownMass == 255))
        {
            float side = MathF.Abs(cursor.X - origin.X) < .05f
                ? character.AnimController.Dir : MathF.Sign(cursor.X - origin.X);
            cursor = origin + new Vec2(side * 1.65f, .8f);
            aim = true;
        }
        int support = -1;
        Vec2 surface = cursor;
        if (!aim)
        {
            support = ShovelExcavator.ResolveDigTarget(cover, origin, cursor, out surface);
            if (support < 0) return false;
        }
        else
        {
            Vec2 toCursor = cursor - origin;
            float distSq = toCursor.LengthSquared();
            // Capture aim and shoot from the same authoritative input. A pose can
            // lag by a turn, and the moving blade can pass a close cursor.
            if (!ShovelExcavator.TryAim(origin, cursor, out throwDirection)) return false;
            Vec2 dir = throwDirection;
            character.AnimController.TargetDir = dir.X < 0 ? Direction.Left : Direction.Right;
            surface = origin + dir * Math.Clamp(MathF.Sqrt(distSq), 1.4f, HandReach);
        }

        Submarine anchor = support >= 0 ? ShovelExcavator.ResolveSupportAnchor(cover, support) : character.Submarine;
        float maxCut = !aim ? ShovelExcavator.ComputeMaxCut(cover, support, Blade.Y - surface.Y) : 0f;
        ShovelStroke kind = aim ? ShovelStroke.Throw : ShovelStroke.Dig;

        Vec2 blade = Blade;
        strokeState.Begin(kind, blade, surface, anchor, shownMass / 255f, maxCut);
        lastBladeWorld = blade + WeatherMap.FrameMetres;
        bladeVelocity = default;
        cutSample = released = 0;
        strokeWork = releaseSpeed = 0;
#if CLIENT
        clientParticleResidue = 0f;
        previewLoad = default;
        if (localPredict)
        {
            if (kind == ShovelStroke.Throw) StartPreview();
            predictedStroke = true;
            predictedStrokeStartedAt = Timing.TotalTime;
        }
        if (kind == ShovelStroke.Dig)
        {
            snowSim.Reseed(strokeState.Id, (uint)item.ID);
            float comp = support >= 0 ? cover.CompactionAt(support) : 0.25f;
            float crust = support >= 0 ? cover.Crust[support] : 0.15f;
            float stain = support >= 0 ? cover.Stain[support] : 0f;
            float dirX = character.AnimController?.Dir ?? 1f;
            WeatherClient.Particles.EmitShovelSlice(surface, new Vec2(dirX, 0.9f), 0.72f, comp, crust, stain, entryBurst: true);
        }
        else
        {
            WeatherClient.Particles.EmitShovelThrowPuff(blade, throwDirection, Math.Max(0.25f, shownMass / 255f), 0.35f, 0f);
        }
#endif
        if (authority) Publish();
        return true;
    }

    public override void Update(float deltaTime, Camera cam)
    {
        float dt = Math.Clamp(deltaTime, 0f, .05f);
        if (dt <= 0f || !WeatherService.Active || !SnowRuntime.Ready)
        {
            rig.Restore();
            return;
        }

        bool authority = WeatherService.Authority;
        EnterRound();

#if CLIENT
        snowSim.Step(dt, item, shownMass, shownVolume, strokeState.Kind, strokeState.Phase);
#endif

        Character holder = item.ParentInventory?.Owner as Character;
        bool aiming = holder != null && holder.IsKeyDown(InputType.Aim) && CanStroke(holder);
        if (!strokeState.Active && !aiming && shownMass == 0 && shownVolume == 0 && payload.Mass <= 0)
        {
            rig.Restore();
            return;
        }

        if (!CanStroke(holder))
        {
            rig.Restore();
            if (authority)
            {
                bool changed = item.ParentInventory == null && payload.Mass > 0;
                if (changed) Spill();
                if (changed || strokeState.Active) Finish();
            }
            else if (strokeState.Active) Finish();
            return;
        }

        var anim = (HumanoidAnimController)holder.AnimController;
        float facing = anim.Dir;
        Vec2 shoulder = ShovelRigSolver.ResolveShoulder(holder, anim, out float torso);
        float load = !strokeState.Active ? shownMass / 255f : strokeState.OriginalLoad;
        Vec2 rest = shoulder + new Vec2(facing * (.96f - .06f * load), -.42f - .08f * load);

        if (!strokeState.Active)
        {
            if (aiming) rig.ApplyAimPose(holder, shoulder, torso, facing, load, anim.ArmLength);
            else rig.ApplyPose(shoulder, torso, facing, rest, .10f + .08f * load, anim.ArmLength);
            return;
        }

        if (!strokeState.TryResolveAnchor(out Submarine anchor))
        {
            rig.Restore();
            Finish();
            return;
        }

        Vec2 frame = WeatherMap.Local(anchor?.Position ?? Vector2.Zero);
        Vec2 aim = strokeState.Target + frame;
        // The target is world anchored. Keep both hands on the same side
        // throughout the stroke even if the cursor crosses the actor.
        float forward = aim.X - WeatherMap.Local(holder.WorldPosition).X;
        if (MathF.Abs(forward) > .20f)
            anim.TargetDir = forward > 0 ? Direction.Right : Direction.Left;
        bool completed = strokeState.Advance(dt, out float previous, out float phase);

        Vec2 edge = ShovelMotion.Pose(strokeState.Kind, phase, strokeState.From + frame, aim, rest, facing,
            strokeState.MaximumCut, load, out float pitch, out float lean);

        if (strokeState.Kind == ShovelStroke.Dig && anim.OnGround && phase < .76f && shoulder.Y - aim.Y > .55f)
            anim.Crouching = true;
        if (anim.OnGround && MathF.Abs(lean) > .001f && anim.GetLimb(LimbType.Torso) is { } body)
            body.body.SmoothRotate(torso - lean * facing, 18f * body.Mass);

        rig.ApplyPose(shoulder, torso, facing, edge, pitch, anim.ArmLength);

#if CLIENT
#if SNOW_RD && VOSTOK_DIAG
        if (ReferenceEquals(holder, Character.Controlled))
            Diagnostics.InEngineDiagHost.SnowSeries.Blade(Blade, phase);
#endif
        EmitClientStrokeParticles(dt, edge, aim, facing, load, previous, phase);
#endif

        if (authority
#if CLIENT
            || previewLoad.Mass > 0
#endif
        )
        {
            Vec2 blade = Blade;
            Vec2 world = blade + WeatherMap.FrameMetres;
            Vec2 velocity = (world - lastBladeWorld) / dt;
            bladeVelocity += (velocity - bladeVelocity) * MathF.Min(1f, 26f * dt);

            bool aligned = MathF.Abs(forward) <= .20f || BladeAxis.X * forward > 0;
            if (authority && aligned && strokeState.Kind == ShovelStroke.Dig && phase >= ShovelMotion.Entry && previous < ShovelMotion.Scoop)
            {
                // Sample the same path that drives the two-hand rig. Integrate
                // fixed portions of the stroke even when the server skips frames.
                const float interval = (ShovelMotion.Scoop - ShovelMotion.Entry) / CutSamples;
                while (cutSample <= CutSamples && ShovelMotion.Entry + cutSample * interval <= phase + 1e-5f)
                {
                    float at = ShovelMotion.Entry + cutSample * interval;
                    Vec2 tip = ShovelMotion.Pose(ShovelStroke.Dig, at, strokeState.From + frame,
                        aim, rest, facing, strokeState.MaximumCut, load, out _, out _);
                    if (cutSample > 0)
                    {
                        strokeWork += WorkWatts * strokeState.Duration * interval;
                        ShovelExcavator.ExecuteCut(holder, previousEdge + frame, tip, aim,
                            strokeState.From.Y - strokeState.Target.Y, strokeState.MaximumCut,
                            strokeState.Id, cutSample, ref strokeWork, ref payload);
                    }
                    previousEdge = tip - frame;
                    cutSample++;
                }
            }
            else if (aligned && strokeState.Kind == ShovelStroke.Throw && phase >= ShovelMotion.Release)
            {
                ref SnowPayload loadToRelease = ref payload;
#if CLIENT
                if (!authority) loadToRelease = ref previewLoad;
#endif
                // Partition by remaining mass. Failed reservations stay on
                // the pan, including when a large avalanche fills the pool.
                int due = Math.Min(ReleaseSamples, 1 + (int)((phase - ShovelMotion.Release) * (ReleaseSamples - 1) / .125f));
                while (released < due && loadToRelease.Mass > 0)
                {
                    if (!ShovelExcavator.ExecuteThrow(item, blade, BladeAxis, bladeVelocity, throwDirection, strokeState.Id,
                        released, ReleaseSamples - released, ref releaseSpeed, ref loadToRelease, preview: !authority)) break;
                    released++;
                }
            }

            lastBladeWorld = world;
            if (authority) PresentLoad();
#if SERVER
            if (!completed && Timing.TotalTime >= nextPublish &&
                (Math.Abs(shownMass - sentMass) >= 5 || Math.Abs(shownVolume - sentVolume) >= 5)) Publish();
#endif
        }

        if (completed) Finish();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool CanStroke(Character actor) => item.body != null &&
        actor is { Removed: false, IsDead: false, IsIncapacitated: false, IsClimbing: false } &&
        actor.AnimController is HumanoidAnimController { InWater: false } && actor.HasEquippedItem(item) && item.Condition > 0 &&
        !WeatherBov.IsSeated(actor);

    private void EnterRound()
    {
        uint epoch = WeatherService.Epoch;
        if (payloadEpoch == epoch) return;
        payloadEpoch = epoch;
        payload = default;
        shownMass = shownVolume = 0;
        strokeState.Reset();
#if CLIENT
        snowSim.Reset();
        lastServerStamp = float.NegativeInfinity;
        snowSurface?.MarkDirty();
        predictedStroke = false;
        previewLoad = default;
        clientParticleResidue = 0f;
#endif
        rig.Restore();
    }

    private void Spill()
    {
        if (!WeatherService.Authority || !WeatherService.Active || !SnowRuntime.Ready ||
            payloadEpoch != WeatherService.Epoch || payload.Mass <= 0) return;
        ShovelExcavator.ExecuteSpill(item, BladeAxis, ref payload);
    }

    private void Finish()
    {
        strokeState.Kind = ShovelStroke.None;
#if CLIENT
        predictedStroke = false;
        previewLoad = default;
        clientParticleResidue = 0f;
#endif
        if (WeatherService.Authority) Publish();
    }

#if CLIENT
    private void StartPreview()
    {
        previewLoad = new SnowPayload {
            Mass = shownMass / LoadByteScale,
            Volume = shownVolume / (ScoopVolumeDensity * LoadByteScale)
        };
        released = 0;
        releaseSpeed = 0;
        bladeVelocity = default;
        lastBladeWorld = Blade + WeatherMap.FrameMetres;
    }

    private void EmitClientStrokeParticles(float dt, Vec2 edge, Vec2 aim, float facing, float load, float previous, float phase)
    {
        if (!SnowTuning.EnableContactParticles || SnowRuntime.Field is not { } field) return;
        if (strokeState.Kind == ShovelStroke.Dig)
        {
            if (phase < .02f || phase > ShovelMotion.Lift) return;
            bool inCut = phase >= ShovelMotion.Entry && phase <= ShovelMotion.Scoop;
            float rate = inCut ? 42f : (phase < ShovelMotion.Entry ? 18f : 16f);
            clientParticleResidue += dt * rate;
            int bursts = Math.Min(3, (int)clientParticleResidue);
            if (bursts <= 0) return;
            clientParticleResidue -= bursts;
            Vec2 samplePt = inCut ? edge : Vec2.Lerp(edge, aim, 0.35f);
            int node = field.FindCover(samplePt, 0.65f, includePrediction: true);
            float comp = node >= 0 ? field.CompactionAt(node) : 0.25f;
            float crust = node >= 0 ? field.Crust[node] : 0.12f;
            float stain = node >= 0 ? field.Stain[node] : 0f;
            float intensity = inCut ? 0.95f : (phase < ShovelMotion.Entry ? 0.45f : 0.52f);
            for (int i = 0; i < bursts; i++)
                WeatherClient.Particles.EmitShovelSlice(samplePt, new Vec2(facing * (inCut ? 0.85f : 0.45f), 0.95f), intensity, comp, crust, stain, entryBurst: false);
        }
        else if (strokeState.Kind == ShovelStroke.Throw && phase >= ShovelMotion.Release && phase <= 0.72f)
        {
            clientParticleResidue += dt * 36f;
            int bursts = Math.Min(3, (int)clientParticleResidue);
            if (bursts <= 0) return;
            clientParticleResidue -= bursts;
            Vec2 dir = ShovelMath.SafeNormalize(aim - edge, new Vec2(facing, 0.35f));
            for (int i = 0; i < bursts; i++)
                WeatherClient.Particles.EmitShovelThrowPuff(edge, dir, Math.Max(0.25f, load), 0.35f, 0f);
        }
    }
#endif

    private void Publish()
    {
        PresentLoad();
#if SERVER
        sentMass = shownMass;
        sentVolume = shownVolume;
        nextPublish = Timing.TotalTime + .09;
        if (!item.Removed) ShovelNet.Queue(this);
#endif
    }

#if SERVER
    internal void WriteCompactNet(Vostok.Net.WireWriter w)
    {
        w.U16(item.ID);
        w.U8((byte)strokeState.Kind);
        w.U8(shownMass);
        w.U8(shownVolume);
        if (strokeState.Kind == ShovelStroke.None) return;
        w.U16(strokeState.Id);
        w.U16(strokeState.AnchorId);
        w.F32(strokeState.Elapsed);
        w.F32(strokeState.OriginalLoad);
        w.F32(strokeState.MaximumCut);
        w.F32(strokeState.From.X);
        w.F32(strokeState.From.Y);
        w.F32(strokeState.Target.X);
        w.F32(strokeState.Target.Y);
    }
#endif

#if CLIENT
    internal void ApplyCompactNet(ref Vostok.Net.WireReader r, float sendingTime)
    {
        var kind = (ShovelStroke)r.U8();
        byte mass = r.U8();
        byte volume = r.U8();
        if (r.Failed) return;
        EnterRound();
        ushort prevId = strokeState.Id;
        // Server uptime orders packets from this round only. It has no
        // shared origin with client uptime, especially on late join.
        bool awaitingStart = predictedStroke && Timing.TotalTime - predictedStrokeStartedAt <
            Math.Clamp(WeatherService.Clock.Latency + .10, .15, .55);
        if (kind == ShovelStroke.None)
        {
            if (sendingTime < lastServerStamp) return;
            lastServerStamp = sendingTime;
            shownMass = mass;
            shownVolume = volume;
            if (awaitingStart) return;
            Finish();
            return;
        }
        ushort id = r.U16();
        ushort anchor = r.U16();
        float time = r.F32();
        float initial = r.F32();
        float depth = r.F32();
        Vec2 entry = new(r.F32(), r.F32());
        Vec2 aim = new(r.F32(), r.F32());
        if (r.Failed) return;
        float ends = MathF.Max(1e-3f, ShovelMotion.Duration(kind, initial));
        if (kind is not (ShovelStroke.Dig or ShovelStroke.Throw) ||
            !float.IsFinite(time + initial + depth + entry.X + entry.Y + aim.X + aim.Y) ||
            time < 0f || time > ends || initial is < 0f or > 1f || depth is < 0f or > CutDepth)
            return;
        if (sendingTime < lastServerStamp) return;
        lastServerStamp = sendingTime;
        if (awaitingStart && unchecked((short)(id - prevId)) < 0) return;
        float lag = (float)Math.Clamp(WeatherService.Clock.Latency * .5, 0, .12);
        float compensated = MathF.Min(ends, time + lag);
        bool matchedPrediction = predictedStroke && strokeState.Kind == kind && id == prevId;
        bool sameStroke = id == prevId && strokeState.Kind == kind;
        if (!sameStroke) previewLoad = default;
        strokeState.Elapsed = sameStroke ? MathF.Max(strokeState.Elapsed, compensated) : compensated;
        strokeState.Id = id;
        strokeState.AnchorId = anchor;
        strokeState.Duration = ends;
        strokeState.OriginalLoad = initial;
        strokeState.MaximumCut = depth;
        strokeState.From = entry;
        strokeState.Target = aim;
        strokeState.Kind = strokeState.Elapsed < strokeState.Duration ? kind : ShovelStroke.None;
        predictedStroke = false;
        shownMass = mass;
        shownVolume = volume;
        if (strokeState.Kind == ShovelStroke.Throw && !sameStroke && time < ends * ShovelMotion.Release &&
            item.ParentInventory?.Owner is Character actor)
        {
            Vec2 target = aim + WeatherMap.Local(strokeState.TryResolveAnchor(out var sub) ? sub?.Position ?? Vector2.Zero : Vector2.Zero);
            if (ShovelExcavator.TryAim(WeatherMap.Local(actor.WorldPosition), target, out throwDirection)) StartPreview();
        }
        if (strokeState.Kind == ShovelStroke.Dig && strokeState.Id != prevId && !matchedPrediction)
            snowSim.Reseed(strokeState.Id, (uint)item.ID);
    }
#endif

    // AOI Unreliable Encode-Once shovel batch channel (eliminates item.CreateServerEvent Reliable ch0 spam)
    internal static class ShovelNet
    {
        internal const string Channel = "vostok.shovel.v1";
        private const int MaxPacketBytes = 960;
#if SERVER
        private static readonly System.Collections.Generic.List<VostokSnowShovel> pending = new(16);
        private static readonly System.Collections.Generic.List<VostokSnowShovel> deferred = new(16);
        private static readonly System.Collections.Generic.HashSet<VostokSnowShovel> queued = new();
        private static readonly System.Collections.Generic.Dictionary<Client, double> nextSendAt = new();
        private static readonly Vostok.Net.WireWriter[] encoded = new Vostok.Net.WireWriter[32];
        private static readonly Vec2[] encodedPos = new Vec2[32];
        private static readonly Vostok.Net.WireWriter batchWriter = new(MaxPacketBytes);
        private const double MinPeerIntervalSec = 1.0 / 20.0;
        internal static long SentPackets { get; private set; }
        internal static long SkippedUnready { get; private set; }
        internal static long RateLimited { get; private set; }

        internal static void Attach() { }
        internal static void Reset() { pending.Clear(); deferred.Clear(); queued.Clear(); nextSendAt.Clear(); SentPackets = SkippedUnready = RateLimited = 0; }
        internal static void Forget(Client client) { if (client != null) nextSendAt.Remove(client); }
        internal static void Queue(VostokSnowShovel shovel)
        {
            if (shovel != null && queued.Add(shovel)) pending.Add(shovel);
        }
        internal static void Flush()
        {
            if (pending.Count == 0 || GameMain.Server == null || !WeatherService.Active) { pending.Clear(); queued.Clear(); return; }
            var clients = GameMain.Server.ConnectedClients;
            if (clients.Count == 0 || !WeatherNetwork.HasWeatherReadyPeers()) { pending.Clear(); queued.Clear(); return; }
            int count = Math.Min(pending.Count, encoded.Length);
            // Encode-Once outside client fan-out loop
            for (int i = 0; i < count; i++)
            {
                VostokSnowShovel s = pending[i];
                encoded[i] ??= new Vostok.Net.WireWriter(48);
                encoded[i].Clear();
                if (s.item == null || s.item.Removed) continue;
                s.WriteCompactNet(encoded[i]);
                encodedPos[i] = WeatherMap.Local(s.item.WorldPosition);
            }
            double now = Timing.TotalTime;
            float sentAt = (float)now;
            bool anyRateLimited = false;
            for (int c = 0; c < clients.Count; c++)
            {
                Client client = clients[c];
                if (client?.Connection == null || !client.InGame || !WeatherNetwork.IsClientEpochSynced(client))
                {
                    SkippedUnready++;
                    continue;
                }
                if (nextSendAt.TryGetValue(client, out double due) && now < due)
                {
                    RateLimited++;
                    anyRateLimited = true;
                    continue;
                }
                var observer = client.Character?.WorldPosition ?? client.SpectatePos;
                Vec2 obs = observer.HasValue ? WeatherMap.Local(observer.Value) : default;
                batchWriter.Clear();
                batchWriter.U32(WeatherService.Epoch);
                batchWriter.F32(sentAt);
                int countAt = batchWriter.Length;
                batchWriter.U8(0);
                byte written = 0;
                for (int i = 0; i < count; i++)
                {
                    int len = encoded[i].Length;
                    if (len == 0) continue;
                    if (observer.HasValue && (MathF.Abs(obs.X - encodedPos[i].X) > 45f || MathF.Abs(obs.Y - encodedPos[i].Y) > 30f)) continue;
                    if (batchWriter.Length + len > MaxPacketBytes) break;
                    batchWriter.Raw(encoded[i].Span);
                    written++;
                }
                if (written == 0) continue;
                batchWriter.Buffer[countAt] = written;
                VostokNet.SendBytes(Channel, client.Connection, batchWriter.Span, DeliveryMethod.Unreliable, false);
                nextSendAt[client] = now + MinPeerIntervalSec;
                SentPackets++;
            }
            if (anyRateLimited)
            {
                // Retain live shovels for the next tick so rate-limited peers never miss terminal Finish()/mass updates.
                deferred.Clear();
                for (int i = 0; i < count && deferred.Count < 32; i++)
                {
                    VostokSnowShovel s = pending[i];
                    if (s.item != null && !s.item.Removed) deferred.Add(s);
                }
                pending.Clear();
                queued.Clear();
                for (int i = 0; i < deferred.Count; i++)
                {
                    pending.Add(deferred[i]);
                    queued.Add(deferred[i]);
                }
                deferred.Clear();
            }
            else
            {
                pending.Clear();
                queued.Clear();
            }
        }
#else
        internal static void Attach() => VostokNet.ReceiveSpan(Channel, 1024, Receive);
        internal static void Reset() { }
        private static void Receive(ReadOnlySpan<byte> payload)
        {
            if (!WeatherService.Active || !WeatherNetwork.Ready) return;
            var r = new Vostok.Net.WireReader(payload);
            uint epoch = r.U32();
            float sentAt = r.F32();
            int count = r.U8();
            if (r.Failed || epoch != WeatherService.Epoch || !float.IsFinite(sentAt) || count <= 0 || count > 32) return;
            for (int i = 0; i < count; i++)
            {
                ushort itemId = r.U16();
                if (r.Failed) return;
                if (Entity.FindEntityByID(itemId) is Item item && !item.Removed && item.GetComponent<VostokSnowShovel>() is { } shovel)
                {
                    shovel.ApplyCompactNet(ref r, sentAt);
                }
                else
                {
                    // Skip unread payload for unknown item to stay synchronized in stream
                    var kind = (ShovelStroke)r.U8();
                    r.U8(); r.U8();
                    if (kind != ShovelStroke.None) { r.U16(); r.U16(); r.F32(); r.F32(); r.F32(); r.F32(); r.F32(); r.F32(); r.F32(); }
                }
                if (r.Failed) return;
            }
        }
#endif
    }

    private void PresentLoad()
    {
        shownMass = (byte)Math.Clamp(Math.Round(payload.Mass * LoadByteScale), 0, 255);
        shownVolume = (byte)Math.Clamp(Math.Round(payload.Volume * ScoopVolumeDensity * LoadByteScale), 0, 255);
        if (payload.Mass > 1e-4 && shownVolume == 0) shownVolume = 1;
    }

#if SERVER
    public void ServerEventWrite(IWriteMessage message, Client client, NetEntityEvent.IData extraData = null)
    {
        strokeState.Write(message, shownMass, shownVolume);
    }
#endif

    protected override void RemoveComponentSpecific()
    {
        Spill();
        payload = default;
        rig.Restore();
#if CLIENT
        snowSurface?.Dispose();
        snowSurface = null;
#endif
        base.RemoveComponentSpecific();
    }

#if CLIENT
    public void ClientEventRead(IReadMessage message, float sendingTime)
    {
        ushort prevId = strokeState.Id;
        if (!strokeState.Read(message, sendingTime, out byte mass, out byte volume)) return;
        shownMass = mass;
        shownVolume = volume;
        if (strokeState.Kind == ShovelStroke.Dig && strokeState.Id != prevId)
            snowSim.Reseed(strokeState.Id, (uint)item.ID);
    }

    public Vector2 DrawSize => new(180);

    public void Draw(SpriteBatch spriteBatch, bool editing, float itemDepth = -1, Color? overrideColor = null)
    {
        // Item.Draw still visits IDrawableComponent when a holstered item's
        // body is disabled. Respect the same visibility rule as the steel pan.
        if (item.body is not { Enabled: true } || item.HiddenInGame || !WeatherService.Active) return;
#if SNOW_RD && VOSTOK_DIAG
        if (!overrideColor.HasValue) Diagnostics.InEngineDiagHost.SnowSeries.BladeDraw(item, BladeOffset * WeatherService.UnitsPerMetre);
#endif
        if (snowSim.VisualLoad <= .002f && shownVolume == 0 && snowSim.FrostFilm <= .02f && snowSim.ActiveShedCount == 0) return;
        snowSurface ??= new ShovelSnowSurface();
        snowSurface.Draw(spriteBatch, item, ref snowSim, shownVolume, itemDepth, overrideColor);
    }
#endif
}

internal static class ShovelMath
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vec2 SafeNormalize(Vec2 value, Vec2 fallback)
    {
        float lenSq = value.LengthSquared();
        if (!float.IsFinite(lenSq) || lenSq <= 1e-8f) return fallback;
        return value / MathF.Sqrt(lenSq);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint MixSeed(uint a, uint b)
    {
        uint x = unchecked(a * 0x9E3779B1u ^ b * 0x85EBCA77u ^ 0xC2B2AE3Du);
        x ^= x >> 16;
        x = unchecked(x * 0x7FEB352Du);
        x ^= x >> 15;
        return x;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float Hash01(uint seed, uint salt)
    {
        uint h = unchecked((seed ^ salt) * 0x27D4EB2Du);
        h ^= h >> 15;
        return (h & 0xFFFFu) * (1f / 65535f);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float Smoothstep(float e0, float e1, float x)
    {
        float t = Math.Clamp((x - e0) / (e1 - e0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float Lattice(int x, int y, uint seed)
    {
        uint h = unchecked((uint)x * 374761393u + (uint)y * 668265263u ^ seed * 2246822519u);
        h = unchecked((h ^ (h >> 13)) * 1274126177u);
        h ^= h >> 16;
        return (h & 0xFFFFu) * (1f / 65535f);
    }

    public static float ValueNoise(float x, float y, uint seed)
    {
        int ix = (int)MathF.Floor(x);
        int iy = (int)MathF.Floor(y);
        float fx = x - ix;
        float fy = y - iy;
        float ux = fx * fx * fx * (fx * (fx * 6f - 15f) + 10f);
        float uy = fy * fy * fy * (fy * (fy * 6f - 15f) + 10f);

        float a = Lattice(ix, iy, seed);
        float b = Lattice(ix + 1, iy, seed);
        float c = Lattice(ix, iy + 1, seed);
        float d = Lattice(ix + 1, iy + 1, seed);
        return a + (b - a) * ux + (c - a) * uy + (a - b - c + d) * ux * uy;
    }

    public static float Fbm2D(float x, float y, uint seed, int octaves)
    {
        float sum = 0f, amp = .54f, freq = 1f;
        for (int o = 0; o < octaves; o++)
        {
            sum += ValueNoise(x * freq, y * freq, seed + (uint)(o * 53)) * amp;
            freq *= 2.06f;
            amp *= .48f;
        }
        return sum;
    }

    public static float Fbm1D(float x, uint seed)
    {
        float sum = 0f, amp = .56f, freq = 1f;
        for (int o = 0; o < 3; o++)
        {
            int ix = (int)MathF.Floor(x * freq);
            float fx = x * freq - ix;
            float u = fx * fx * (3f - 2f * fx);
            float a = Lattice(ix, o, seed);
            float b = Lattice(ix + 1, o, seed);
            sum += (a + (b - a) * u) * amp;
            freq *= 2.13f;
            amp *= .46f;
        }
        return sum;
    }
}

internal struct ShovelStrokeState
{
    public ShovelStroke Kind;
    public ushort Id;
    public ushort AnchorId;
    public Vec2 From;
    public Vec2 Target;
    public float Elapsed;
    public float Duration;
    public float OriginalLoad;
    public float MaximumCut;

    public readonly bool Active => Kind != ShovelStroke.None;
    public readonly float Phase => Duration > 1e-4f ? Math.Clamp(Elapsed / Duration, 0f, 1f) : 0f;

    public void Reset()
    {
        Kind = ShovelStroke.None;
        Elapsed = Duration = OriginalLoad = MaximumCut = 0f;
        AnchorId = Entity.NullEntityID;
    }

    public void Begin(ShovelStroke kind, Vec2 blade, Vec2 aim, Submarine anchor, float loadFraction, float maxCut)
    {
        Vec2 frame = WeatherMap.Local(anchor?.Position ?? Vector2.Zero);
        Id = unchecked((ushort)(Id + 1));
        AnchorId = anchor?.ID ?? Entity.NullEntityID;
        Kind = kind;
        From = blade - frame;
        Target = aim - frame;
        Elapsed = 0f;
        OriginalLoad = loadFraction;
        MaximumCut = maxCut;
        Duration = MathF.Max(1e-3f, ShovelMotion.Duration(kind, loadFraction));
    }

    public readonly bool TryResolveAnchor(out Submarine anchor)
    {
        if (AnchorId == Entity.NullEntityID)
        {
            anchor = null;
            return true;
        }
        anchor = Entity.FindEntityByID(AnchorId) as Submarine;
        return anchor is { Removed: false };
    }

    public bool Advance(float dt, out float previousPhase, out float currentPhase)
    {
        float safeDuration = MathF.Max(1e-3f, Duration);
        previousPhase = Math.Clamp(Elapsed / safeDuration, 0f, 1f);
        Elapsed = MathF.Min(safeDuration, Elapsed + dt);
        currentPhase = Math.Clamp(Elapsed / safeDuration, 0f, 1f);
        return Elapsed >= safeDuration;
    }

#if SERVER
    public readonly void Write(IWriteMessage message, byte shownMass, byte shownVolume)
    {
        message.WriteByte((byte)Kind);
        message.WriteByte(shownMass);
        message.WriteByte(shownVolume);
        if (Kind == ShovelStroke.None) return;
        message.WriteUInt16(Id);
        message.WriteUInt16(AnchorId);
        message.WriteSingle(Elapsed);
        message.WriteSingle(OriginalLoad);
        message.WriteSingle(MaximumCut);
        message.WriteSingle(From.X);
        message.WriteSingle(From.Y);
        message.WriteSingle(Target.X);
        message.WriteSingle(Target.Y);
    }
#endif

#if CLIENT
    public bool Read(IReadMessage message, float sendingTime, out byte mass, out byte volume)
    {
        var kind = (ShovelStroke)message.ReadByte();
        mass = message.ReadByte();
        volume = message.ReadByte();
        if (kind == ShovelStroke.None)
        {
            Kind = ShovelStroke.None;
            return true;
        }

        ushort id = message.ReadUInt16();
        ushort anchor = message.ReadUInt16();
        float time = message.ReadSingle();
        float initial = message.ReadSingle();
        float depth = message.ReadSingle();
        Vec2 entry = new(message.ReadSingle(), message.ReadSingle());
        Vec2 aim = new(message.ReadSingle(), message.ReadSingle());

        float ends = MathF.Max(1e-3f, ShovelMotion.Duration(kind, initial));
        if (kind is not (ShovelStroke.Dig or ShovelStroke.Throw) ||
            !float.IsFinite(time + initial + depth + entry.X + entry.Y + aim.X + aim.Y) ||
            time < 0f || time > ends || initial is < 0f or > 1f || depth is < 0f or > VostokSnowShovel.CutDepth)
            return false;

        float lag = Math.Clamp((float)Timing.TotalTime - sendingTime, 0f, .12f);
        float compensated = MathF.Min(ends, time + lag);
        Elapsed = id == Id ? MathF.Max(Elapsed, compensated) : compensated;
        Id = id;
        AnchorId = anchor;
        Duration = ends;
        OriginalLoad = initial;
        MaximumCut = depth;
        From = entry;
        Target = aim;
        Kind = Elapsed < Duration ? kind : ShovelStroke.None;
        return true;
    }
#endif
}

internal sealed class ShovelRigSolver
{
    private readonly Holdable holdable;
    private readonly Vector2 idleHold, idleAim;
    private readonly float idleHoldAngle, idleAimAngle;
    private bool moved;

    public ShovelRigSolver(Holdable holdable)
    {
        this.holdable = holdable;
        idleHold = holdable.HoldPos;
        idleAim = holdable.AimPos;
        idleHoldAngle = holdable.HoldAngle;
        idleAimAngle = holdable.AimAngle;
    }

    public static Vec2 ResolveShoulder(Character holder, HumanoidAnimController anim, out float torsoAngle)
    {
        Limb torso = anim.GetLimb(LimbType.Torso) ?? anim.MainLimb;
        if (torso == null)
        {
            torsoAngle = 0f;
            return WeatherMap.Local(holder.WorldPosition);
        }
        LimbJoint shoulder = anim.GetJointBetweenLimbs(torso.type, LimbType.RightArm)
            ?? anim.GetJointBetweenLimbs(torso.type, LimbType.LeftArm);
        torsoAngle = torso.Rotation;
        if (shoulder == null) return WeatherMap.Local(torso.WorldPosition);
        Vector2 anchor = shoulder.WorldAnchorA;
        return WeatherMap.Local(ConvertUnits.ToDisplayUnits(anchor) + (holder.Submarine?.Position ?? Vector2.Zero));
    }

    public void ApplyAimPose(Character holder, Vec2 shoulder, float torso, float facing, float load, float simArmLength)
    {
        Vec2 cursor = WeatherMap.Local(holder.CursorWorldPosition);
        Vec2 diff = cursor - shoulder;
        float rawPitch = diff.LengthSquared() > 1e-4f ? MathF.Atan2(diff.Y, MathF.Max(.25f, diff.X * facing)) : .15f;
        float aimPitch = load > .01f
            ? Math.Clamp(rawPitch * .42f + .14f, -.10f, .44f)
            : Math.Clamp(rawPitch * .65f, -.55f, .55f);
        Vec2 readyEdge = shoulder + new Vec2(facing * (.88f - .10f * load), -.32f + MathF.Sin(aimPitch) * .36f - .06f * load);
        ApplyPose(shoulder, torso, facing, readyEdge, aimPitch, simArmLength);
    }

    public void ApplyPose(Vec2 shoulder, float torso, float facing, Vec2 edge, float pitch, float simArmLength)
    {
        float safePitch = Math.Clamp(pitch, -1.05f, .78f);
        (float pitchSin, float pitchCos) = MathF.SinCos(safePitch);
        Vec2 forward = new(facing * pitchCos, pitchSin);

        Vec2 grip = (edge - shoulder) - forward * VostokSnowShovel.BladeOffset;
        float gripForward = grip.X * facing;
        if (gripForward < .16f)
            grip = new Vec2(facing * .16f, grip.Y);
        float gripY = Math.Clamp(grip.Y, -.62f, .44f);
        grip = new Vec2(grip.X, gripY);

        float upm = WeatherService.UnitsPerMetre;
        Vec2 safeEdge = grip + forward * VostokSnowShovel.BladeOffset;
        Vec2 offset = safeEdge * upm;
        float maxEdgeReach = MathF.Max(34f, ConvertUnits.ToDisplayUnits(simArmLength) * 1.04f)
            + (VostokSnowShovel.BladeOffset + VostokSnowShovel.FrontGripOffset) * upm;
        float offsetLenSq = offset.LengthSquared();
        if (offsetLenSq > maxEdgeReach * maxEdgeReach)
            offset *= maxEdgeReach / MathF.Sqrt(offsetLenSq);

        float angle = MathF.Atan2(forward.Y * facing, forward.X * facing);
        (float sine, float cosine) = MathF.SinCos(angle);
        holdable.HoldPos = new Vector2((offset.X * cosine + offset.Y * sine) * facing - VostokSnowShovel.BladeOffset * upm,
            offset.Y * cosine - offset.X * sine);
        holdable.HoldAngle = MathHelper.ToDegrees(MathHelper.WrapAngle(angle - torso)) * facing;
        holdable.AimPos = Vector2.Zero;
        holdable.AimAngle = 0f;
        moved = true;
    }

    public void Restore()
    {
        if (!moved) return;
        holdable.HoldPos = idleHold;
        holdable.AimPos = idleAim;
        holdable.HoldAngle = idleHoldAngle;
        holdable.AimAngle = idleAimAngle;
        moved = false;
    }
}

internal static class ShovelExcavator
{
    public static Submarine ResolveSupportAnchor(SnowField cover, int support)
    {
        int owner = cover.Grid.Geometry.SnowOwner(cover.Topology.Nodes[support].Shape);
        if (owner < 0) return Submarine.MainSub;
        if (owner <= ushort.MaxValue) return (Entity.FindEntityByID((ushort)owner) as Structure)?.Submarine;
        return null;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double WorkDensity(SnowField cover, int id, float density, float depth, float lift)
    {
        float cohesion = SnowMaterial.Cohesion(density, cover.Crust[id]);
        return SnowPhysics.ExcavationWorkDensity(density, depth, lift, cohesion, cover.Config.Repose);
    }

    public static float ComputeMaxCut(SnowField cover, int support, float liftHeight)
    {
        double fracture = WorkDensity(cover, support, cover.Density[support], VostokSnowShovel.CutDepth, MathF.Max(.15f, liftHeight));
        double denom = fracture * VostokSnowShovel.Bite * VostokSnowShovel.BladeSpan;
        return denom > 1e-6
            ? (float)Math.Clamp(.58 * VostokSnowShovel.WorkWatts / denom, .018, VostokSnowShovel.CutDepth)
            : VostokSnowShovel.CutDepth;
    }

    public static int ResolveDigTarget(SnowField cover, Vec2 origin, Vec2 cursor, out Vec2 surface)
    {
        surface = cursor;
        Vec2 eye = origin + new Vec2(0f, .28f);

        if (Vec2.DistanceSquared(eye, cursor) <= VostokSnowShovel.HandReachSq && cover.Grid.Bounds.Contains(cursor.X, cursor.Y))
        {
            int direct = cover.FindGround(cursor, .85f, 1.35f);
            if (MathF.Abs(cursor.X - origin.X) < 1.13f &&
                ValidateDigSupport(cover, eye, direct, cursor.X, out surface)) return direct;
        }

        Vec2 dir = ShovelMath.SafeNormalize(cursor - eye, ShovelMath.SafeNormalize(new Vec2(1f, -.45f), new Vec2(1f, 0f)));
        // The cursor selects a direction. The cutting lip must still be
        // within the two-handed reach of the actual rig.
        float side = dir.X < 0 ? -1f : 1f;
        Vec2 preferred = new(origin.X + side * .86f, origin.Y);
        int nearby = cover.FindGround(preferred, .85f, 1.75f);
        if (ValidateDigSupport(cover, eye, nearby, preferred.X, out surface)) return nearby;
        int lastChecked = -1;
        const float invRaySteps = 1f / 20f;
        for (int s = 2; s <= 20; s++)
        {
            Vec2 probe = eye + dir * (VostokSnowShovel.HandReach * (s * invRaySteps));
            if (!cover.Grid.Bounds.Contains(probe.X, probe.Y)) continue;
            int hit = cover.FindGround(probe, .75f, 1.35f);
            if (hit < 0) continue;
            if (hit == lastChecked && s < 20) continue;
            lastChecked = hit;
            if (ValidateDigSupport(cover, eye, hit, probe.X, out surface)) return hit;
        }

        float sign = MathF.Abs(dir.X) > .08f ? MathF.Sign(dir.X) : 1f;
        lastChecked = -1;
        const float sweepSpan = VostokSnowShovel.HandReach * .92f / 14f;
        for (int s = 1; s <= 14; s++)
        {
            Vec2 probe = new(origin.X + sign * (sweepSpan * s), origin.Y);
            if (!cover.Grid.Bounds.Contains(probe.X, probe.Y)) continue;
            int hit = cover.FindGround(probe, .85f, 1.75f);
            if (hit < 0) continue;
            if (hit == lastChecked && s < 14) continue;
            lastChecked = hit;
            if (ValidateDigSupport(cover, eye, hit, probe.X, out surface)) return hit;
        }

        return -1;
    }

    private static bool ValidateDigSupport(SnowField cover, Vec2 eye, int support, float x, out Vec2 surface)
    {
        surface = default;
        if (support < 0) return false;
        ref readonly SnowTopologyNode ground = ref cover.Topology.Nodes[support];
        float clampedX = Math.Clamp(x, ground.LeftX, ground.RightX);
        float top = cover.TopAt(support, clampedX);
        if (top - ground.GroundAt(clampedX) < SnowField.MinSupportDepth) return false;
        surface = new Vec2(clampedX, top);
        return MathF.Abs(eye.X - surface.X) <= 1.13f &&
            Vec2.DistanceSquared(eye, surface) <= VostokSnowShovel.HandReachSq &&
            cover.Grid.Geometry.SnowSegmentClear(eye, surface + new Vec2(0f, .03f));
    }

    public static void ExecuteCut(Character holder, Vec2 lastBlade, Vec2 blade, Vec2 aim,
        float lift, float depth, ushort stroke, int sample, ref double joules, ref SnowPayload payload)
    {
        SnowField cover = SnowRuntime.Field;
        if (cover == null || payload.Mass >= VostokSnowShovel.MaxMassPerSpan) return;
        Vec2 eye = WeatherMap.Local(holder.WorldPosition) + new Vec2(0, .28f);
        Vec2 entry = new(blade.X, aim.Y + .03f);
        if (Vec2.DistanceSquared(eye, entry) > VostokSnowShovel.HandReachSq ||
            !cover.Grid.Geometry.SnowSegmentClear(eye, entry)) return;
        int id = cover.FindCover(aim, .65f, includePrediction: false);
        if (id < 0) return;
        SnowPayload cut = cover.CutBlade(id, lastBlade, blade, aim, depth, lift,
            VostokSnowShovel.MaxMassPerSpan - payload.Mass, ref joules, out float fracture);
        if (cut.Mass <= 0) return;
        payload.Add(cut);
        if (sample % 5 == 0 || fracture > .6f && cut.Volume > .001)
        {
            Vec2 normal = ShovelMath.SafeNormalize(new Vec2(holder.AnimController.Dir * .50f, 1), Vec2.UnitY);
            cover.Flights.EmitSpray(entry, normal, .065f + .035f * fracture,
                Math.Clamp((float)cut.Volume * 46 + .08f * fracture, .055f, .27f),
                ShovelMath.MixSeed(stroke, (uint)sample));
        }
    }

    internal static bool TryAim(Vec2 actor, Vec2 cursor, out Vec2 direction)
    {
        Vec2 delta = cursor - actor;
        float length2 = delta.LengthSquared();
        direction = default;
        if (!float.IsFinite(length2) || length2 <= 1e-6f) return false;
        direction = delta / MathF.Sqrt(length2);
        return true;
    }

    public static bool ExecuteThrow(Item item, Vec2 blade, Vec2 axis, Vec2 velocity, Vec2 direction, ushort stroke,
        int ordinal, int remaining, ref float speed, ref SnowPayload payload, bool preview = false)
    {
        Vec2 origin = blade - axis * (VostokSnowShovel.BladeOffset - VostokSnowShovel.LoadOffset)
            + new Vec2(0, VostokSnowShovel.LoadHeight + .025f);
        if (!preview) Bath.BathModule.Accept(origin + WeatherMap.FrameMetres, ref payload);
        if (payload.Mass <= 0 || WeatherService.Flights is not { } pool) return false;
        if (direction.Y is > -.18f and < .26f)
            direction = ShovelMath.SafeNormalize(new Vec2(direction.X, .26f), Vec2.UnitY);
        if (speed <= 0)
        {
            float kg = (float)payload.Mass * VostokSnowShovel.BladeSpan + (item.body?.Mass ?? 2f) * .45f;
            float limit = MathF.Sqrt(2f * VostokSnowShovel.WorkWatts * .33f / MathF.Max(1f, kg));
            speed = MathF.Min(limit, 3.65f + .42f * MathF.Max(0, Vec2.Dot(velocity, direction)));
        }
        return ReleasePortion(pool, origin, direction, speed, stroke, ordinal, remaining, ref payload, preview);
    }

    internal static bool ReleasePortion(SnowFlights pool, Vec2 origin, Vec2 direction, float speed,
        ushort stroke, int ordinal, int remaining, ref SnowPayload payload, bool preview = false)
    {
        if (remaining < 1 || payload.Volume <= 0 || pool.Count == SnowFlights.Capacity) return false;
        uint seed = ShovelMath.MixSeed(stroke, (uint)ordinal);
        float jitter = ShovelMath.Hash01(seed, 17) - .5f;
        float firmness = SnowMaterial.CompactionMetric(payload.Density);
        Vec2 normal = new(-direction.Y, direction.X);
        Vec2 velocity = direction * (speed * (1.055f - .008f * ordinal + jitter * .054f))
            + normal * (jitter * (.53f - .19f * firmness));
        SnowPayload part = payload.TakeVolume(payload.Volume / remaining);
        bool chips = ShovelMath.Hash01(seed, 31) < .33f + .60f * firmness;
        if (preview)
        {
            if (pool.PreviewThrow(origin, velocity, jitter * 15, 1.16f + jitter, chips, seed, in part)) return true;
            payload.Add(part);
            return false;
        }
        bool sent = chips
            ? pool.LaunchClod(origin, velocity, jitter * 15, 1.16f + jitter, ref part, VostokSnowShovel.BladeSpan)
            : pool.Launch(origin, velocity, ref part, VostokSnowShovel.BladeSpan);
        payload.Add(part);
        if (sent && ordinal % 5 == 0) pool.EmitSpray(origin, direction, .082f, .16f - firmness * .10f, seed);
        return sent;
    }

    public static void ExecuteSpill(Item item, Vec2 axis, ref SnowPayload payload)
    {
        Vec2 where = WeatherMap.Local(item.WorldPosition) + axis * VostokSnowShovel.LoadOffset;
        Bath.BathModule.Accept(where + WeatherMap.FrameMetres, ref payload);
        if (payload.Mass <= 0) return;

        float upm = WeatherService.UnitsPerMetre;
        Vector2 velocity = default;
        if (item.body is { Enabled: true, FarseerBody: { } farseer } body)
        {
            Vector2 point = body.SimPosition + ConvertUnits.ToSimUnits(new Vector2(axis.X, axis.Y) * (VostokSnowShovel.LoadOffset * upm));
            velocity = farseer.GetLinearVelocityFromWorldPoint(point);
        }
        velocity = upm > 1e-4f
            ? ConvertUnits.ToDisplayUnits(velocity + (item.Submarine?.Velocity ?? Vector2.Zero)) / upm
            : Vector2.Zero;
        SnowRuntime.Field?.Spill(where, new Vec2(velocity.X, velocity.Y), ref payload, VostokSnowShovel.BladeSpan);
    }
}

#if CLIENT
internal struct ShovelSnowSim
{
    public const int Columns = 32;
    public const int MaxShed = 48;

    [InlineArray(Columns)]
    public struct ColumnBuffer
    {
        private float element0;
    }

    public struct ShedClump
    {
        public Vector2 Position;
        public Vector2 Velocity;
        public float Age;
        public float Life;
        public float ScaleX;
        public float ScaleY;
        public float Rotation;
        public float Spin;
        public byte Variant;
    }

    [InlineArray(MaxShed)]
    public struct ShedBuffer
    {
        private ShedClump element0;
    }

    public ColumnBuffer Heights;
    public ShedBuffer Shed;
    public float VisualLoad;
    public float VisualPack;
    public float FrostFilm;
    public float Compression;
    public uint Seed;
    public int ActiveShedCount;
    public bool SurfaceDirty;

    private Vector2 lastBladePos;
    private Vector2 lastBladeVel;
    private float lastRotation;
    private float shedAccumulator;
    private uint rngState;
    private int nextShedSlot;
    private bool hasMotionHistory;
    private bool hasProfile;

    public void Reset()
    {
        for (int i = 0; i < Columns; i++) Heights[i] = 0f;
        for (int i = 0; i < MaxShed; i++) Shed[i] = default;
        VisualLoad = VisualPack = FrostFilm = Compression = 0f;
        ActiveShedCount = 0;
        shedAccumulator = 0f;
        hasMotionHistory = false;
        hasProfile = false;
        SurfaceDirty = true;
    }

    public void Reseed(ushort strokeId, uint itemId)
    {
        Seed = ShovelMath.MixSeed(strokeId, itemId);
        rngState = Seed ^ 0xA3C59AC3u;
        SurfaceDirty = true;
    }

    public void Step(float dt, Item item, byte shownMass, byte shownVolume, ShovelStroke stroke, float strokePhase)
    {
        if (Seed == 0) Reseed(1, (uint)item.ID);
        float targetLoad = shownVolume / 255f;
        float ratio = shownVolume > 0 ? Math.Clamp(shownMass / (float)shownVolume, .65f, 2.2f) : 1f;
        float targetPack = Math.Clamp((ratio - .95f) / 1.15f, 0f, 1f);

        float prevLoad = VisualLoad;
        float prevPack = VisualPack;
        float prevFrost = FrostFilm;

        float rate = targetLoad < VisualLoad ? 24f : 16f;
        VisualLoad += (targetLoad - VisualLoad) * (1f - MathF.Exp(-rate * dt));
        if (targetLoad == 0f && (VisualLoad < .002f || stroke == ShovelStroke.Throw)) VisualLoad = 0f;
        VisualPack += (targetPack - VisualPack) * (1f - MathF.Exp(-10f * dt));

        if (VisualLoad > .015f)
            FrostFilm = MathF.Max(FrostFilm, MathF.Min(1f, VisualLoad * 2.8f));
        else if (FrostFilm > 0f)
            FrostFilm = MathF.Max(0f, FrostFilm - dt * .18f);

        if (MathF.Abs(VisualLoad - prevLoad) > .0015f ||
            MathF.Abs(VisualPack - prevPack) > .008f ||
            MathF.Abs(FrostFilm - prevFrost) > .015f)
            SurfaceDirty = true;

        UpdateShedClumps(dt);

        if (item.body == null)
        {
            hasMotionHistory = false;
            return;
        }

        float rotation = item.body.DrawRotation;
        float facing = item.body.Dir;
        (float sin, float cos) = MathF.SinCos(rotation);
        Vector2 axis = new(cos * facing, sin * facing);
        Vector2 up = new(-sin, cos);
        float upm = WeatherService.UnitsPerMetre;
        Vector2 bladePos = item.body.DrawPosition
            + axis * (VostokSnowShovel.LoadOffset * upm)
            + up * (VostokSnowShovel.LoadHeight * upm);

        Vector2 bladeVel = Vector2.Zero;
        Vector2 bladeAccel = Vector2.Zero;
        float angVel = 0f;
        if (hasMotionHistory)
        {
            bladeVel = (bladePos - lastBladePos) / dt;
            bladeAccel = (bladeVel - lastBladeVel) / dt;
            angVel = MathHelper.WrapAngle(rotation - lastRotation) / dt;
        }
        lastBladePos = bladePos;
        lastBladeVel = bladeVel;
        lastRotation = rotation;
        hasMotionHistory = true;

        float loadDelta = VisualLoad - prevLoad;
        if (VisualLoad <= .002f)
        {
            if (hasProfile)
            {
                for (int i = 0; i < Columns; i++) Heights[i] = 0f;
                hasProfile = false;
                SurfaceDirty = true;
            }
            Compression = 0f;
            return;
        }

        if (!hasProfile)
        {
            InitializeProfile(VisualLoad);
            hasProfile = true;
            SurfaceDirty = true;
        }
        else if (MathF.Abs(loadDelta) > 1e-4f)
        {
            AdjustProfileMass(loadDelta, stroke == ShovelStroke.Dig);
            SurfaceDirty = true;
        }

        float invUpm = upm > 1e-3f ? 1f / upm : .01f;
        float accelT = Math.Clamp(Vector2.Dot(bladeAccel, axis) * invUpm, -35f, 35f);
        float accelN = Math.Clamp(Vector2.Dot(bladeAccel, up) * invUpm, -35f, 35f);
        float gravT = -sin * facing * 9.81f;
        float whipBias = stroke == ShovelStroke.Throw ? MathF.Max(0f, strokePhase - .30f) * 9.5f : 0f;
        float effectiveSlopeDrive = (gravT - accelT * .24f - angVel * facing * 1.55f + whipBias) * .0062f;

        float prevComp = Compression;
        float targetComp = Math.Clamp((accelN * .018f) + (stroke == ShovelStroke.Dig ? .10f : 0f), -.08f, .18f) * (1f - VisualPack * .45f);
        Compression += (targetComp - Compression) * (1f - MathF.Exp(-14f * dt));
        if (MathF.Abs(Compression - prevComp) > .006f) SurfaceDirty = true;

        if (RelaxGranularHeap(dt, effectiveSlopeDrive)) SurfaceDirty = true;

        float tiltSpill = MathF.Max(0f, MathF.Abs(sin) - .24f) * 32f;
        float motionSpill = MathF.Max(0f, MathF.Abs(effectiveSlopeDrive) * 26f + bladeVel.Length() * invUpm * .65f - (.38f + VisualPack * .42f)) * 18f;
        float spawnRate = (tiltSpill + motionSpill) * (.45f + VisualLoad * .95f);
        if (spawnRate > .2f)
        {
            shedAccumulator += spawnRate * dt;
            int count = Math.Min(4, (int)shedAccumulator);
            shedAccumulator -= count;
            float edgeSign = effectiveSlopeDrive >= 0f ? 1f : -1f;
            float span = (.14f + .09f * MathF.Sqrt(VisualLoad)) * upm;
            for (int k = 0; k < count; k++)
            {
                float jitter = (NextFloat() - .5f) * .08f * upm;
                Vector2 pos = bladePos + axis * (edgeSign * span + jitter) + up * ((.015f + NextFloat() * .045f) * upm);
                Vector2 vel = bladeVel * .32f + axis * (edgeSign * (.20f + NextFloat() * .68f) * upm)
                    + up * ((.04f + NextFloat() * .32f) * upm);
                byte variant = NextFloat() < .36f ? (byte)0 : NextFloat() < .68f ? (byte)1 : NextFloat() < .88f ? (byte)2 : (byte)3;
                SpawnClump(pos, vel, variant, heavy: tiltSpill > 4f || NextFloat() < .45f);
            }
        }
        else
        {
            shedAccumulator = 0f;
        }
    }

    private void InitializeProfile(float load)
    {
        float sum = 0f;
        float peakShift = (ShovelMath.Hash01(Seed, 7u) - .5f) * .26f;
        for (int i = 0; i < Columns; i++)
        {
            float u = (i / (float)(Columns - 1)) * 2f - 1f;
            float edgeMask = ShovelMath.Smoothstep(1f, .64f, MathF.Abs(u));
            float shifted = u - peakShift;
            float mound = MathF.Max(0f, 1f - shifted * shifted * .88f) * edgeMask;
            float ridge = .70f + .56f * ShovelMath.Fbm1D(u * 2.4f + 3.7f, Seed);
            float h = mound * ridge;
            Heights[i] = h;
            sum += h;
        }
        float norm = sum > 1e-5f ? (load * Columns) / sum : 0f;
        for (int i = 0; i < Columns; i++) Heights[i] = MathF.Min(1.45f, Heights[i] * norm);
    }

    private void AdjustProfileMass(float delta, bool fromTip)
    {
        if (delta > 0f)
        {
            float sum = 0f;
            float totalAdd = delta * Columns;
            float center = fromTip ? .64f : .50f;
            for (int i = 0; i < Columns; i++)
            {
                float u = i / (float)(Columns - 1);
                float edgeMask = ShovelMath.Smoothstep(0f, .10f, u) * ShovelMath.Smoothstep(1f, .90f, u);
                float d = u - center;
                float w = MathF.Exp(-d * d * 5.0f) * edgeMask * (.76f + .48f * ShovelMath.Fbm1D(u * 6.5f + 1.3f, Seed));
                sum += w;
            }
            float inv = sum > 1e-5f ? totalAdd / sum : 0f;
            for (int i = 0; i < Columns; i++)
            {
                float u = i / (float)(Columns - 1);
                float edgeMask = ShovelMath.Smoothstep(0f, .10f, u) * ShovelMath.Smoothstep(1f, .90f, u);
                float d = u - center;
                float w = MathF.Exp(-d * d * 5.0f) * edgeMask * (.76f + .48f * ShovelMath.Fbm1D(u * 6.5f + 1.3f, Seed));
                Heights[i] = MathF.Min(1.45f, Heights[i] + w * inv);
            }
        }
        else
        {
            float currentSum = 0f;
            for (int i = 0; i < Columns; i++) currentSum += Heights[i];
            float targetSum = MathF.Max(0f, VisualLoad * Columns);
            float scale = currentSum > 1e-5f ? targetSum / currentSum : 0f;
            for (int i = 0; i < Columns; i++) Heights[i] *= scale;
        }
    }

    private bool RelaxGranularHeap(float dt, float slopeDrive)
    {
        float repose = .022f + VisualPack * .056f;
        float flowRate = MathF.Min(.44f, (16f - VisualPack * 9f) * dt);
        float maxTransfer = 0f;

        for (int iter = 0; iter < 3; iter++)
        {
            for (int i = 0; i < Columns - 1; i++)
            {
                float diff = (Heights[i] - Heights[i + 1]) + slopeDrive;
                float excess = MathF.Abs(diff) - repose;
                if (excess <= 0f) continue;

                float transfer = MathF.Sign(diff) * excess * flowRate;
                if (transfer > 0f) transfer = MathF.Min(transfer, Heights[i] * .44f);
                else transfer = -MathF.Min(-transfer, Heights[i + 1] * .44f);

                Heights[i] -= transfer;
                Heights[i + 1] += transfer;
                float absT = MathF.Abs(transfer);
                if (absT > maxTransfer) maxTransfer = absT;
            }
        }

        Heights[0] *= .76f;
        Heights[1] *= .92f;
        Heights[Columns - 2] *= .92f;
        Heights[Columns - 1] *= .76f;

        float sum = 0f;
        for (int i = 0; i < Columns; i++) sum += Heights[i];
        float targetSum = VisualLoad * Columns;
        if (sum > 1e-5f)
        {
            float renorm = targetSum / sum;
            for (int i = 0; i < Columns; i++) Heights[i] = MathF.Min(1.45f, Heights[i] * renorm);
        }

        return maxTransfer > .0012f;
    }

    private void SpawnClump(Vector2 pos, Vector2 vel, byte variant, bool heavy)
    {
        ref ShedClump p = ref Shed[nextShedSlot];
        nextShedSlot = (nextShedSlot + 1) % MaxShed;
        p.Position = pos;
        p.Velocity = vel;
        p.Age = 0f;
        // World units are centimetres. The airborne grains are purely optical,
        // the shovel and the authoritative field retain all of the mass.
        float scale = (heavy ? .112f : .078f) + NextFloat() * .062f;
        p.Life = .28f + NextFloat() * .30f;
        p.ScaleX = scale;
        p.ScaleY = scale * (.85f + NextFloat() * .28f);
        p.Rotation = NextFloat() * MathHelper.TwoPi;
        p.Spin = (NextFloat() - .5f) * (heavy ? 7.5f : 11.5f);
        p.Variant = variant;
    }

    private void UpdateShedClumps(float dt)
    {
        int active = 0;
        float heavyDrag = MathF.Exp(-1.35f * dt);
        float veilDrag = MathF.Exp(-3.4f * dt);
        for (int i = 0; i < MaxShed; i++)
        {
            ref ShedClump p = ref Shed[i];
            if (p.Life <= 0f) continue;
            p.Age += dt;
            if (p.Age >= p.Life)
            {
                p.Life = 0f;
                continue;
            }
            bool veil = p.Variant == 2;
            p.Velocity.Y += (veil ? -120f : -365f) * dt;
            p.Velocity *= veil ? veilDrag : heavyDrag;
            p.Position += p.Velocity * dt;
            p.Rotation += p.Spin * dt;
            active++;
        }
        ActiveShedCount = active;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private float NextFloat()
    {
        uint x = rngState;
        if (x == 0) x = 0x6D2B79F5u;
        x ^= x << 13;
        x ^= x >> 17;
        x ^= x << 5;
        rngState = x;
        return (x & 0xFFFFu) * (1f / 65535f);
    }
}

internal sealed class ShovelSnowSurface : IDisposable
{
    private const int TexWidth = 112;
    private const int TexHeight = 56;
    private const float BaselineRow = TexHeight - 5f;
    private const int ClumpAtlasWidth = 64;
    private const int ClumpTileSize = 16;

    private static readonly Rectangle[] ClumpRects =
    {
        new(0, 0, ClumpTileSize, ClumpTileSize),
        new(16, 0, ClumpTileSize, ClumpTileSize),
        new(32, 0, ClumpTileSize, ClumpTileSize),
        new(48, 0, ClumpTileSize, ClumpTileSize)
    };

    private static GraphicsDevice clumpDevice;
    private static Texture2D sharedClumpAtlas;

    private readonly Color[] pixelBuffer = new Color[TexWidth * TexHeight];
    private readonly float[] zBuffer = new float[TexWidth * TexHeight];
    private readonly float[] maskBuffer = new float[TexWidth * TexHeight];
    private readonly float[] foldBuffer = new float[TexWidth * TexHeight];
    private readonly float[] topProfile = new float[TexWidth];
    private readonly float[] baseProfile = new float[TexWidth];

    private GraphicsDevice deviceRef;
    private Texture2D surfaceTexture;
    private float lastBakedRot = float.NaN;
    private float lastBakedFacing;
    private bool forceDirty = true;

    public void MarkDirty() => forceDirty = true;

    public void Dispose()
    {
        if (surfaceTexture is { IsDisposed: false }) surfaceTexture.Dispose();
        surfaceTexture = null;
        deviceRef = null;
    }

    public void Draw(SpriteBatch spriteBatch, Item item, ref ShovelSnowSim sim, byte shownVolume,
        float itemDepth, Color? overrideColor)
    {
        GraphicsDevice device = spriteBatch.GraphicsDevice;
        if (device == null) return;

        float load = sim.VisualLoad > .002f ? sim.VisualLoad : shownVolume / 255f;
        bool hasSurface = load > .002f || sim.FrostFilm > .02f;
        float depth = itemDepth < 0 ? item.GetDrawDepth() : itemDepth;
        Color surfaceTint = ResolveSnowTint(overrideColor, 1f);

        if (hasSurface)
        {
            Texture2D tex = EnsureSurfaceTexture(device);
            float rotation = item.body.DrawRotation;
            float facing = item.body.Dir;
            bool rotChanged = !float.IsFinite(lastBakedRot) || MathF.Abs(MathHelper.WrapAngle(rotation - lastBakedRot)) > .04f;
            if (forceDirty || sim.SurfaceDirty || rotChanged || facing != lastBakedFacing)
            {
                RasterizeOrganicSnow(ref sim, load, rotation, facing);
                tex.SetData(pixelBuffer);
                lastBakedRot = rotation;
                lastBakedFacing = facing;
                forceDirty = false;
                sim.SurfaceDirty = false;
            }

            (float sin, float cos) = MathF.SinCos(rotation);
            Vector2 axis = new(cos * facing, sin * facing);
            Vector2 up = new(-sin, cos);
            float upm = WeatherService.UnitsPerMetre;
            Vector2 bladeAnchor = item.body.DrawPosition
                + axis * (VostokSnowShovel.LoadOffset * upm)
                + up * (VostokSnowShovel.LoadHeight * upm);

            float worldSpanPx = .273f * upm;
            float scale = worldSpanPx / (TexWidth - 10f);
            SpriteEffects flip = facing < 0 ? SpriteEffects.FlipHorizontally : SpriteEffects.None;

            spriteBatch.Draw(tex, new Vector2(bladeAnchor.X, -bladeAnchor.Y), null, surfaceTint,
                -rotation, new Vector2(TexWidth * .5f, BaselineRow), new Vector2(scale, scale), flip, depth - .00022f);
        }

        if (sim.ActiveShedCount > 0)
        {
            Texture2D clumpTex = EnsureClumpAtlas(device);
            Vector2 origin = new(ClumpTileSize * .5f, ClumpTileSize * .5f);
            for (int i = 0; i < ShovelSnowSim.MaxShed; i++)
            {
                ref readonly ShovelSnowSim.ShedClump p = ref sim.Shed[i];
                if (p.Life <= 0f) continue;
                float t = Math.Clamp(p.Age / p.Life, 0f, 1f);
                float fade = 1f - t * t;
                int idx = p.Variant & 3;
                float alpha = fade * .68f;
                Color tint = ResolveSnowTint(overrideColor, alpha);
                float pixelScale = 1f / MathF.Max(.1f, GameMain.GameScreen?.Cam?.Zoom ?? 1f);
                float denom = MathF.Max(1e-4f, ClumpTileSize * MathF.Abs(p.ScaleX));
                float grow = Math.Clamp(1f - t * .18f, .95f * pixelScale / denom, 3.2f * pixelScale / denom);
                spriteBatch.Draw(clumpTex, new Vector2(p.Position.X, -p.Position.Y),
                    ClumpRects[idx], tint, p.Rotation, origin,
                    new Vector2(p.ScaleX * grow, p.ScaleY * grow), SpriteEffects.None, depth - .00029f);
            }
        }
    }

    private Texture2D EnsureSurfaceTexture(GraphicsDevice device)
    {
        if (surfaceTexture is { IsDisposed: false } && ReferenceEquals(deviceRef, device))
            return surfaceTexture;
        if (surfaceTexture is { IsDisposed: false }) surfaceTexture.Dispose();
        deviceRef = device;
        surfaceTexture = new Texture2D(device, TexWidth, TexHeight, false, SurfaceFormat.Color);
        forceDirty = true;
        return surfaceTexture;
    }

    private static Texture2D EnsureClumpAtlas(GraphicsDevice device)
    {
        if (sharedClumpAtlas is { IsDisposed: false } && ReferenceEquals(clumpDevice, device))
            return sharedClumpAtlas;
        if (sharedClumpAtlas is { IsDisposed: false }) sharedClumpAtlas.Dispose();
        clumpDevice = device;

        var tex = new Texture2D(device, ClumpAtlasWidth, ClumpTileSize, false, SurfaceFormat.Color);
        var px = new Color[ClumpAtlasWidth * ClumpTileSize];

        for (int y = 0; y < ClumpTileSize; y++)
        {
            float ny = (y / 15f) * 2f - 1f;
            for (int x = 0; x < ClumpTileSize; x++)
            {
                float nx = (x / 15f) * 2f - 1f;

                float n0 = ShovelMath.Fbm2D(nx * 2.2f + 3.1f, ny * 2.2f + 1.9f, 521u, 2);
                float p0 = MathF.Max(MathF.Abs(nx * .94f + ny * .32f), MathF.Abs(nx * -.38f + ny * .96f));
                float a0 = ShovelMath.Smoothstep(.92f, .52f, p0 + (n0 - .5f) * .46f);
                float l0 = Math.Clamp(.82f - ny * .16f + (n0 - .5f) * .16f, .64f, 1f);
                px[y * ClumpAtlasWidth + x] = new Color(l0 * .91f, l0 * .96f, MathF.Min(1f, l0 * 1.04f), a0);

                float n1 = ShovelMath.Fbm2D(nx * 2.6f + 6.4f, ny * 3.0f + 2.7f, 643u, 2);
                float p1 = MathF.Max(MathF.Max(MathF.Abs(nx * .88f + ny * .25f), MathF.Abs(ny * 1.18f)), MathF.Abs(nx * .52f - ny * .92f));
                float a1 = ShovelMath.Smoothstep(.90f, .48f, p1 + (n1 - .5f) * .42f);
                float l1 = Math.Clamp(.80f - ny * .20f + (n1 - .5f) * .14f, .62f, 1f);
                px[y * ClumpAtlasWidth + (x + 16)] = new Color(l1 * .89f, l1 * .95f, MathF.Min(1f, l1 * 1.04f), a1);

                float relief = ShovelMath.ValueNoise(x * .45f, y * .45f, 811u);
                float d2 = MathF.Max(MathF.Abs(nx + ny * .32f), MathF.Abs(ny - nx * .21f));
                float a2 = ShovelMath.Smoothstep(.84f, .47f, d2 + .36f * (relief - .5f));
                px[y * ClumpAtlasWidth + (x + 32)] = new Color(.90f, .95f, 1f, a2);

                float p3 = MathF.Max(MathF.Max(MathF.Abs(nx * 1.08f + ny * .48f), MathF.Abs(nx * -.58f + ny * 1.05f)), MathF.Abs(nx * .22f - ny * .98f));
                float n3 = ShovelMath.ValueNoise(x * .7f, y * .7f, 919u);
                float a3 = ShovelMath.Smoothstep(.88f, .46f, p3 + (n3 - .5f) * .28f);
                float l3 = Math.Clamp(.86f - (nx * .14f + ny * .18f), .68f, 1f);
                px[y * ClumpAtlasWidth + (x + 48)] = new Color(l3 * .93f, l3 * .97f, 1f, a3);
            }
        }

        tex.SetData(px);
        return sharedClumpAtlas = tex;
    }

    private void RasterizeOrganicSnow(ref ShovelSnowSim sim, float load, float rotation, float facing)
    {
        Array.Clear(pixelBuffer, 0, pixelBuffer.Length);
        Array.Clear(zBuffer, 0, zBuffer.Length);
        Array.Clear(maskBuffer, 0, maskBuffer.Length);
        Array.Clear(foldBuffer, 0, foldBuffer.Length);

        uint seed = sim.Seed;
        float pack = sim.VisualPack;
        float fluff = 1f - pack;
        float frost = sim.FrostFilm;
        float moundScale = MathF.Sqrt(MathF.Max(0f, load));
        float maxHeightPx = (47f * moundScale) * (1f + fluff * .14f) * (1f - sim.Compression);

        (float sin, float cos) = MathF.SinCos(rotation);
        float lx = sin * facing * .80f - .28f * cos;
        float ly = cos * .90f + .20f;
        float lz = .62f;
        float invL = 1f / MathF.Sqrt(lx * lx + ly * ly + lz * lz);
        lx *= invL;
        ly *= invL;
        lz *= invL;

        const float pad = 5f;
        const float usableW = TexWidth - pad * 2f;
        const int cols = ShovelSnowSim.Columns;

        for (int x = 0; x < TexWidth; x++)
        {
            float u = (x - pad) / usableW;
            if (u < 0f || u > 1f)
            {
                baseProfile[x] = BaselineRow;
                topProfile[x] = 0f;
                continue;
            }

            float panCurve = -2.2f * (1f - u) * (1f - u) + .45f * MathF.Sin(u * MathF.PI);
            baseProfile[x] = BaselineRow + panCurve;

            if (load <= .002f)
            {
                topProfile[x] = 0f;
                continue;
            }

            float colPos = u * (cols - 1);
            int c0 = Math.Clamp((int)MathF.Floor(colPos), 0, cols - 1);
            int c1 = Math.Min(cols - 1, c0 + 1);
            int cm = Math.Max(0, c0 - 1);
            int cp = Math.Min(cols - 1, c1 + 1);
            float t = colPos - c0;

            float h0 = sim.Heights[c0];
            float h1 = sim.Heights[c1];
            float hm = sim.Heights[cm];
            float hp = sim.Heights[cp];
            float t2 = t * t;
            float t3 = t2 * t;
            float hs = .5f * ((2f * h0) + (-hm + h1) * t + (2f * hm - 5f * h0 + 4f * h1 - hp) * t2 + (-hm + 3f * h0 - 3f * h1 + hp) * t3);
            if (hs < 0f) hs = 0f;

            float macroRidge = (ShovelMath.Fbm1D(u * 5.2f + 1.4f, seed ^ 0x517CC1B7u) - .48f) * (5.6f + 2.2f * fluff);
            float fineTuft = (ShovelMath.Fbm1D(u * 14.5f + 6.3f, seed ^ 0x94D049BBu) - .50f) * (2.8f * fluff + 1.3f);
            float crustStep = 0f;
            if (pack > .35f)
            {
                float rRaw = ShovelMath.Fbm1D(u * 7.8f + 2.9f, seed ^ 0x27D4EB2Du) * 2f - 1f;
                crustStep = MathF.Sign(rRaw) * MathF.Pow(MathF.Abs(rRaw), .65f) * 3.0f * (pack - .35f);
            }

            float edgeFade = ShovelMath.Smoothstep(0f, .07f, u) * ShovelMath.Smoothstep(1f, .93f, u);
            // The simulated columns already contain the load. Normalize before
            // applying the area-to-height scale so a half scoop retains volume.
            float crown = MathF.Sqrt(MathF.Max(0, 4 * u * (1 - u))) * (1.12f - .22f * u);
            float section = Math.Clamp(hs / load, 0, 1.7f);
            float hPx = (MathF.Pow(section, .64f) * maxHeightPx * crown
                + (macroRidge + fineTuft + crustStep) * moundScale) * edgeFade;
            topProfile[x] = Math.Clamp(hPx, 0f, BaselineRow - 3f);
        }

        if (load > .002f)
        {
            for (int x = 1; x < TexWidth - 1; x++)
            {
                float hp = topProfile[x];
                if (hp <= .35f) continue;

                float by = baseProfile[x];
                float ty = by - hp;
                int y0 = Math.Max(1, (int)MathF.Floor(ty) - 1);
                int y1 = Math.Min(TexHeight - 2, (int)MathF.Ceiling(by));

                for (int y = y0; y <= y1; y++)
                {
                    float dTop = y - ty;
                    float dBot = by - y;
                    if (dTop < -.7f || dBot < -.4f) continue;

                    float cov = ShovelMath.Smoothstep(-.55f, .45f, dTop) * ShovelMath.Smoothstep(-.30f, .55f, dBot);
                    if (cov <= .01f) continue;

                    int idx = y * TexWidth + x;
                    maskBuffer[idx] = cov;

                    float dNorm = Math.Clamp(dTop / MathF.Max(3f, hp), 0f, 1f);
                    float dCurve = dNorm * 1.75f - .85f;
                    float dome = MathF.Sqrt(MathF.Max(0f, 1f - dCurve * dCurve * .55f)) * MathF.Min(1f, hp * .085f);

                    float sx = x * .052f;
                    float sy = y * .082f;
                    float wx = sx + (ShovelMath.Fbm2D(sx * 1.3f + 2.1f, sy * 1.3f + 4.7f, seed ^ 0x11111111u, 2) - .5f) * 1.45f;
                    float wy = sy + (ShovelMath.Fbm2D(sx * 1.3f + 7.3f, sy * 1.3f + 1.9f, seed ^ 0x22222222u, 2) - .5f) * 1.15f;
                    float billow = ShovelMath.Fbm2D(wx, wy, seed ^ 0x33333333u, 3);

                    float ridgeFold = 1f - MathF.Abs(ShovelMath.Fbm2D(wx * 1.45f + 3.1f, wy * 1.45f + 5.2f, seed ^ 0x44444444u, 2) * 2f - 1f);
                    ridgeFold *= ridgeFold;

                    float grain = ShovelMath.ValueNoise(x * .52f, y * .52f, seed ^ 0x1B873593u);
                    zBuffer[idx] = MathF.Max(0f, dome * 4.4f + (billow - .42f) * (3.0f + 1.2f * fluff)
                        + ridgeFold * (1.2f + 2.0f * pack) + (grain - .5f) * .55f);
                    foldBuffer[idx] = (1f - billow) * .55f + (1f - ridgeFold) * .45f;
                }
            }
        }

        float stepX = lx * 1.4f;
        float stepY = -ly * 1.4f;

        for (int x = 1; x < TexWidth - 1; x++)
        {
            float u = (x - pad) / usableW;
            float by = baseProfile[x];

            if (frost > .02f && u >= .04f && u <= .96f)
            {
                float fn = ShovelMath.ValueNoise(x * .36f, 3.1f, seed ^ 0x3C6EF372u);
                float fn2 = ShovelMath.ValueNoise(x * .92f, 7.3f, seed ^ 0x6C078965u);
                float thresh = 1f - frost * .88f;
                int fy = Math.Clamp((int)MathF.Round(by) - 1, 1, TexHeight - 2);
                int fIdx = fy * TexWidth + x;
                if (maskBuffer[fIdx] < .2f)
                {
                    float sheen = frost * .30f * ShovelMath.Smoothstep(.04f, .14f, u) * ShovelMath.Smoothstep(.96f, .86f, u);
                    float grainA = fn > thresh ? Math.Clamp((fn - thresh) * 2.6f * (.65f + .35f * fn2), 0f, .88f) : 0f;
                    float fa = MathF.Max(sheen, grainA);
                    if (fa > .02f)
                    {
                        float fl = .90f + .10f * MathF.Max(0f, ly);
                        pixelBuffer[fIdx] = new Color(fl * .92f, fl * .96f, fl, fa);
                    }
                    if (fy > 1 && fn > thresh + .18f && fn2 > .48f && maskBuffer[(fy - 1) * TexWidth + x] < .2f)
                    {
                        float fa2 = grainA * .72f;
                        pixelBuffer[(fy - 1) * TexWidth + x] = new Color(.94f, .98f, 1f, fa2);
                    }
                }
            }

            float hp = topProfile[x];
            if (hp <= .35f) continue;

            float ty = by - hp;
            int y0 = Math.Max(1, (int)MathF.Floor(ty) - 1);
            int y1 = Math.Min(TexHeight - 2, (int)MathF.Ceiling(by));

            for (int y = y0; y <= y1; y++)
            {
                int idx = y * TexWidth + x;
                float cov = maskBuffer[idx];
                if (cov <= .01f) continue;

                float dTop = MathF.Max(0f, y - ty);
                float dBot = MathF.Max(0f, by - y);
                float dNorm = Math.Clamp(dTop / MathF.Max(3.5f, hp), 0f, 1f);

                float dzDx = (zBuffer[idx + 1] - zBuffer[idx - 1]) * .5f;
                float dzDyImg = (zBuffer[idx + TexWidth] - zBuffer[idx - TexWidth]) * .5f;
                float nx = -dzDx * .95f;
                float ny = dzDyImg * .95f;
                float invN = 1f / MathF.Sqrt(nx * nx + ny * ny + 1f);
                nx *= invN;
                ny *= invN;
                float nz = invN;

                float z0 = zBuffer[idx];
                float shadow = 1f;
                for (int s = 1; s <= 4; s++)
                {
                    int sx = (int)MathF.Round(x + stepX * s);
                    int sy = (int)MathF.Round(y + stepY * s);
                    if (sx <= 0 || sx >= TexWidth - 1 || sy <= 0 || sy >= TexHeight - 1) break;
                    float occ = zBuffer[sy * TexWidth + sx] - (z0 + lz * s * .78f);
                    if (occ > .18f) shadow -= Math.Clamp(occ * .14f, 0f, .20f);
                }
                shadow = Math.Clamp(shadow, .64f, 1f);

                float ndotl = Math.Clamp(nx * lx + ny * ly + nz * lz, 0f, 1f);
                float wrapLit = (.56f + .44f * ndotl) * shadow;
                float sss = MathF.Exp(-dTop * (.055f + .035f * pack));
                float foldAo = 1f - foldBuffer[idx] * (.12f + .08f * pack) * dNorm;
                float bladeAo = .76f + .24f * ShovelMath.Smoothstep(0f, 3.0f, dBot);
                float ao = foldAo * bladeAo;

                float lit = Math.Clamp(wrapLit * (.52f + .48f * sss) + .24f * sss, 0f, 1f);
                float r = (.60f + .40f * lit) * ao - pack * .03f;
                float g = (.72f + .28f * lit) * ao - pack * .015f;
                float b = (.86f + .14f * lit) * ao;

                if (dTop < 3.0f)
                {
                    float rim = MathF.Exp(-dTop * .60f) * MathF.Max(0f, .45f + ndotl * .55f) * (.12f + .08f * fluff);
                    r += rim;
                    g += rim * .99f;
                    b += rim * .97f;
                }

                float grain = ShovelMath.ValueNoise(x * .85f, y * .85f, seed ^ 0x5BF03635u);
                r += (grain - .5f) * .042f;
                g += (grain - .5f) * .038f;
                b += (grain - .5f) * .032f;

                if (dTop < 5.0f && ndotl > .62f && grain > .78f)
                {
                    float cphase = MathF.Sin(rotation * 11f + x * 2.13f + y * 3.41f);
                    if (cphase > .70f)
                    {
                        float spec = (cphase - .70f) * (1f / .30f) * (.5f + .5f * pack);
                        r += spec * .35f;
                        g += spec * .35f;
                        b += spec * .38f;
                    }
                }

                r = Math.Clamp(r, .48f, 1f);
                g = Math.Clamp(g, .58f, 1f);
                b = Math.Clamp(b, .72f, 1f);
                pixelBuffer[idx] = new Color(r, g, b, cov);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Color ResolveSnowTint(Color? overrideColor, float alpha)
    {
        float a = Math.Clamp(alpha, 0f, 1f);
        // LightManager draws held objects into its shadow mask with a black
        // override. Raising that value turns the snow into a light source.
        Color tint = overrideColor ?? new Color(.86f, .90f, .94f);
        tint.A = (byte)MathF.Round(tint.A * a);
        return tint;
    }
}
#endif