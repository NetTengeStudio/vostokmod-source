using System;
using Vostok.Vehicles.Combat;
using Barotrauma;
using Vostok.Vehicles.Physics;
using FarseerPhysics;
using HarmonyLib;
using Barotrauma.Particles;
using Vostok.Vehicles.Core;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace Vostok.Vehicles;

internal static class VehicleTacticalVisuals
{
    private const float ExposureSeconds = .035f;
    private static readonly Color[] TracerCore = { new(255, 226, 205), new(226, 255, 214), new(255, 244, 205) };
    private static readonly Color[] TracerGlow = { new(255, 66, 36), new(70, 255, 90), new(255, 184, 82) };
    private struct Trace
    {
        internal Item Owner;
        internal Vector2 Position, Velocity, Impact, Muzzle;
        internal float Drag, ReferenceMach, Range, Travelled, BurnSeconds, Mass, Retracted;
        internal ushort Sequence;
        internal double Created, Advanced;
        internal byte Station, Colour;
        internal bool Tracer, HasImpact, Done, Dead, Cracked;
    }
    private struct Casing { internal Item Owner; internal Vector2 Start, Velocity; internal double Created; internal float Rotation, Length, Spin; internal byte Colour; }
    private static readonly Trace[] Traces = new Trace[96];
    private static readonly Casing[] Casings = new Casing[96];
    private static int cursor;
    private static int casingCursor;
    private static Texture2D white, density, streak, glow;

    internal static void Shot(Item owner, Vector2 start, float angle, ushort sequence, byte station)
    {
        if (owner?.GetComponent<VostokVehicleComponent>() is not { } tracked) return;
        Core.VehicleGeometry geometry = Core.VehicleGeometry.For(owner);
        VehicleAutomaticMount mount = station == VehicleMachineGunFlight.CommanderStation ? null : tracked.Tactical.Automatic((Core.VehicleAutomaticStation)(station - 1));
        Core.VehicleBulletSpec bullet = mount?.Bullet ?? geometry.Tactical.CommanderBullet;
        Vector2 direction = new(MathF.Cos(angle), MathF.Sin(angle));
        Vector2 inherited = owner.body != null ? owner.body.LinearVelocity + (owner.Submarine?.Velocity ?? Vector2.Zero) : Vector2.Zero;
        Vector2 position = ConvertUnits.ToSimUnits(start);
        Traces[cursor] = new Trace
        {
            Owner = owner, Position = position,
            Velocity = direction * VehicleBulletBallistics.MuzzleSpeed(bullet.Velocity, VehicleFireSupport.Air.MuzzleVelocityFactor, sequence, station) + inherited,
            Drag = Core.VehicleWorldScale.FlightDragPerMetre(bullet.Drag), ReferenceMach = ProjectileAerodynamics.ReferenceMach(bullet.Velocity), Range = Core.VehicleWorldScale.FlightDistance(bullet.Range),
            BurnSeconds = geometry.Tactical.MachineGunTracerSeconds * Core.VehicleWorldScale.Speed,
            Tracer = sequence % bullet.TracerInterval == 0, Station = station, Colour = bullet.Tracer, Mass = bullet.Mass, Muzzle = position,
            Sequence = sequence, Created = Timing.TotalTime, Advanced = Timing.TotalTime
        };
        cursor = (cursor + 1) % Traces.Length;
        Vector2 eject = mount == null ? VehiclePoseSockets.MachineGunWorld(owner) : geometry.Gun.WorldMountPivot(owner);
        Vector2 casingInherited = owner.body != null ? ConvertUnits.ToDisplayUnits(owner.body.LinearVelocity) : Vector2.Zero;
        float side = (sequence & 1) == 0 ? 1 : -1;
        VehicleBulletClass kind = VehicleBulletClasses.Of(bullet.Mass);
        Vector2 port = new(-direction.Y * side, direction.X * side);
        if (port.Y < 0) port = -port;
        uint variation = sequence * 2654435761u;
        float kick = 1 + ((variation >> 8) & 255) / 255f * .6f;
        Vector2 ejected = casingInherited + port * (95 * kick) + direction * (-20 + ((variation >> 16) & 63)) + new Vector2(0, 70 + ((variation >> 4) & 63));
        Casings[casingCursor] = new Casing { Owner = owner, Start = eject, Velocity = ejected, Created = Timing.TotalTime,
            Rotation = sequence * 2.399f, Length = VehicleBulletClasses.CaseLength(kind), Spin = (side * (14 + (variation & 7))), Colour = bullet.Tracer };
        casingCursor = (casingCursor + 1) % Casings.Length;
        VehicleMachineGunEffects.Brass(eject, ejected, bullet.Mass);
        VehicleBulletAudio.Shot(owner, start, mount == null ? "commander" : mount.Station == Core.VehicleAutomaticStation.Main ? "automatic" : "coaxial", kind,
            Core.AcousticReach.PropellantKilograms(bullet.Mass, bullet.Velocity));
    }

    internal static void Impact(Item owner, Vector2 point, ushort sequence, byte station)
    {
        for (int i = 0; i < Traces.Length; i++)
        {
            ref Trace trace = ref Traces[i];
            if (trace.Owner != owner || trace.Sequence != sequence || trace.Station != station || trace.Done) continue;
            trace.Impact = ConvertUnits.ToSimUnits(point);
            trace.HasImpact = true;
            return;
        }
    }

    private static void Advance(ref Trace trace, double now)
    {
        float seconds = (float)Math.Min(now - trace.Advanced, .25);
        trace.Advanced = now;
        VehicleAir air = VehicleFireSupport.AirFlight;
        while (seconds > 1e-6f && !trace.Done)
        {
            float step = MathF.Min(VehicleBulletBallistics.MaximumStep, seconds);
            seconds -= step;
            Vector2 from = trace.Position;
            VehicleBulletBallistics.Step(ref trace.Position, ref trace.Velocity, trace.Drag, trace.ReferenceMach, step, in air);
            Vector2 segment = trace.Position - from;
            float length = segment.Length();
            trace.Travelled += length;
            if (trace.HasImpact && length > 1e-5f)
            {
                float along = Vector2.Dot(trace.Impact - from, segment) / (length * length);
                if (along <= 1f) { trace.Position = along <= 0 ? from : trace.Impact; trace.Done = true; }
            }
            if (trace.Travelled >= trace.Range || now - trace.Created >= trace.BurnSeconds) trace.Done = true;
        }
    }

    private static void Crack(ref Trace trace)
    {
        if (GameMain.SoundManager is not { Disabled: false } sound || Timing.TotalTime - trace.Created < .06) return;
        Vector2 head = ConvertUnits.ToDisplayUnits(trace.Position);
        Vector3 listener = sound.ListenerPosition;
        if (Vector2.DistanceSquared(head, new Vector2(listener.X, listener.Y)) > 380f * 380f) return;
        trace.Cracked = true;
        if (Character.Controlled is { } controlled && VostokVehicleRiderComponent.TryGetSeat(controlled, out Item seated, out _) && seated == trace.Owner) return;
        VehicleBulletAudio.Crack(head, VehicleBulletClasses.Of(trace.Mass));
    }

    private static void Initialize(GraphicsDevice graphics)
    {
        if (white != null) return;
        white = new Texture2D(graphics, 1, 1); white.SetData(new[] { Color.White });
        density = new Texture2D(graphics, 128, 128);
        Color[] colors = new Color[128 * 128];
        for (int y = 0; y < 128; y++) for (int x = 0; x < 128; x++)
        {
            float px = (x - 63.5f) / 63.5f, py = (y - 63.5f) / 63.5f;
            float radius = MathF.Sqrt(px * px + py * py);
            float field = MathF.Sin(px * 13 + MathF.Sin(py * 11)) * MathF.Cos(py * 16 + MathF.Sin(px * 8));
            float alpha = Math.Clamp((1 - radius) * 3, 0, 1) * (.58f + .17f * field);
            colors[y * 128 + x] = Color.White * alpha;
        }
        density.SetData(colors);
        const int streakWidth = 256, streakHeight = 32;
        streak = new Texture2D(graphics, streakWidth, streakHeight);
        Color[] light = new Color[streakWidth * streakHeight];
        for (int y = 0; y < streakHeight; y++)
            for (int x = 0; x < streakWidth; x++)
            {
                float u = (x + .5f) / streakWidth, v = ((y + .5f) / streakHeight - .5f) * 2;
                float along = MathF.Pow(u, 2.4f) + .9f * Math.Clamp((u - .93f) / .07f, 0, 1);
                float across = MathF.Exp(-v * v * 5.5f);
                byte value = (byte)(Math.Clamp(along * across, 0, 1) * 255);
                light[y * streakWidth + x] = new Color((byte)255, (byte)255, (byte)255, value);
            }
        streak.SetData(light);
        glow = new Texture2D(graphics, 64, 64);
        Color[] soft = new Color[64 * 64];
        for (int y = 0; y < 64; y++)
            for (int x = 0; x < 64; x++)
            {
                float r = MathF.Sqrt((x - 31.5f) * (x - 31.5f) + (y - 31.5f) * (y - 31.5f)) / 31.5f;
                float falloff = Math.Clamp(1 - r, 0, 1);
                soft[y * 64 + x] = new Color((byte)255, (byte)255, (byte)255, (byte)(falloff * falloff * 255));
            }
        glow.SetData(soft);
    }
    internal static void Draw(SpriteBatch batch, Item owner, float depth)
    {
        Initialize(batch.GraphicsDevice);
        double now = Timing.TotalTime;
        foreach (var rope in VehicleTowService.Tethers)
        {
            if (rope.A != owner) continue;
            if (!rope.BuiltIn && rope.Cable is not { Removed: false }) continue;
            bool carried = rope.TargetKind == VehicleTowService.TetherTargetKind.Carried;
            if (rope.TargetKind is VehicleTowService.TetherTargetKind.Vehicle or VehicleTowService.TetherTargetKind.Item &&
                rope.B is not { Removed: false, body: { Enabled: true } }) continue;

            Vector2 a = VehicleAccessGeometry.World(rope.A, rope.AnchorA);
            Vector2 b = rope.TargetKind switch
            {
                VehicleTowService.TetherTargetKind.Vehicle => VehicleAccessGeometry.World(rope.B, rope.AnchorB),
                VehicleTowService.TetherTargetKind.Item => rope.B.WorldPosition,
                VehicleTowService.TetherTargetKind.StaticWorld => rope.AnchorB,
                _ => rope.Cable.WorldPosition
            };
            float length = carried && rope.Cable != null
                ? rope.Cable.GetComponent<VostokVehicleTowCableComponent>()?.LengthMetres ?? 12f
                : rope.Length;
            float distance = Vector2.Distance(a, b);
            if (distance < 2f) continue;
            float sag = Service.VehicleTowAnchor.Sag(distance, length);
            float tension = Math.Clamp(rope.Tension, 0f, 1f);
            Vector2 span = b - a;
            Vector2 perp = new Vector2(-span.Y, span.X) / distance;
            float vibeAmp = tension > 0.12f ? (tension - 0.12f) * 2.2f : 0f;
            Color coreColor = tension < 0.55f
                ? Color.Lerp(new Color(124, 132, 140), new Color(216, 162, 78), tension / 0.55f)
                : Color.Lerp(new Color(216, 162, 78), new Color(236, 86, 52), (tension - 0.55f) / 0.45f);
            Color outlineColor = new(24, 28, 32, 235);
            Color highlightColor = Color.Lerp(new Color(210, 222, 234, 180), new Color(255, 214, 160, 210), tension);

            const int segments = 20;
            Vector2 previous = new(a.X, -a.Y);
            for (int n = 1; n <= segments; n++)
            {
                float t = n / (float)segments;
                Vector2 point = Vector2.Lerp(a, b, t);
                point.Y -= 4f * sag * t * (1f - t);
                if (vibeAmp > 0.01f && n < segments)
                {
                    float wave = MathF.Sin((float)now * 58f + t * MathF.Tau * 2.5f) * MathF.Sin(t * MathF.PI);
                    point += perp * (wave * vibeAmp);
                }
                Vector2 next = new(point.X, -point.Y), segment = next - previous;
                float segLen = segment.Length();
                if (segLen > 0.1f)
                {
                    float angle = MathF.Atan2(segment.Y, segment.X);
                    batch.Draw(white, previous, null, outlineColor, angle, new Vector2(0, .5f), new Vector2(segLen + 0.8f, 4.6f), SpriteEffects.None, depth - .0058f);
                    batch.Draw(white, previous, null, coreColor, angle, new Vector2(0, .5f), new Vector2(segLen + 0.4f, 2.8f), SpriteEffects.None, depth - .0060f);
                    batch.Draw(white, previous, null, highlightColor, angle, new Vector2(0, .85f), new Vector2(segLen, 1.1f), SpriteEffects.None, depth - .0062f);
                }
                previous = next;
            }
            // Forged steel tow shackles at hook & anchor endpoints.
            Color shackleColor = rope.WinchDrive != 0 ? new Color(230, 178, 76) : new Color(176, 184, 192);
            batch.Draw(white, new Vector2(a.X, -a.Y), null, outlineColor, 0f, new Vector2(.5f), new Vector2(9f, 9f), SpriteEffects.None, depth - .0063f);
            batch.Draw(white, new Vector2(a.X, -a.Y), null, shackleColor, 0f, new Vector2(.5f), new Vector2(6f, 6f), SpriteEffects.None, depth - .0064f);
            batch.Draw(white, new Vector2(b.X, -b.Y), null, outlineColor, 0f, new Vector2(.5f), new Vector2(9f, 9f), SpriteEffects.None, depth - .0063f);
            batch.Draw(white, new Vector2(b.X, -b.Y), null, shackleColor, 0f, new Vector2(.5f), new Vector2(6f, 6f), SpriteEffects.None, depth - .0064f);
        }
        for (int i = 0; i < Traces.Length; i++)
        {
            ref Trace trace = ref Traces[i];
            if (trace.Owner != owner) continue;
            float age = (float)(now - trace.Created);
            if (age < .03f)
            {
                Vector2 muzzle = ConvertUnits.ToDisplayUnits(trace.Muzzle);
                float glare = 1.7f + .45f * VehicleBulletClasses.Scale(VehicleBulletClasses.Of(trace.Mass));
                Enqueue(new Light { Head = muzzle, Radius = glare * 20, Intensity = VehicleClientSettings.FlashStrength * (1 - age / .03f), Colour = 3, Glare = true });
            }
            if (!trace.Done) Advance(ref trace, now);
            if (!trace.Done && !trace.Cracked) Crack(ref trace);
            if (!trace.Tracer) { if (trace.Done) trace.Dead = true; continue; }
            Vector2 flight = ConvertUnits.ToDisplayUnits(trace.Velocity);
            float speed = flight.Length();
            if (speed < 1f) { trace.Dead = true; continue; }
            Vector2 heading = flight / speed;
            if (trace.Done)
            {
                trace.Retracted += speed * (float)Math.Min(now - trace.Advanced, .1);
                trace.Advanced = now;
            }
            float length = MathF.Min(Math.Clamp(speed * ExposureSeconds, 70f, 520f), ConvertUnits.ToDisplayUnits(trace.Travelled)) - trace.Retracted;
            if (length <= 1f) { if (trace.Done) trace.Dead = true; continue; }
            Vector2 headPoint = ConvertUnits.ToDisplayUnits(trace.Position);
            float burn = MathF.Max(.05f, trace.BurnSeconds);
            float ignition = Math.Clamp((age - .012f) / .05f, 0, 1);
            float guttering = 1 - Math.Clamp((age / burn - .6f) / .4f, 0, 1);
            float flicker = .9f + .1f * MathF.Sin(age * 83f + trace.Sequence * 1.7f);
            float intensity = ignition * guttering * flicker;
            if (intensity <= .02f) { if (trace.Done) trace.Dead = true; continue; }
            DrawTracer(headPoint, heading, length, trace.Colour, intensity, Math.Clamp(age / burn, 0, 1));
        }
        if (VehicleClientSettings.EffectsQuality > 0)
            foreach (Casing casing in Casings)
            {
                float age = (float)(Timing.TotalTime - casing.Created);
                if (casing.Owner != owner || age < 0 || age > 1.6f) continue;
                Vector2 position = casing.Start + casing.Velocity * age - Vector2.UnitY * (490 * age * age);
                Color tint = casing.Colour == 1 ? new Color(88, 96, 78) : new Color(196, 150, 66);
                float alpha = Math.Clamp((1.6f - age) * 4, 0, 1);
                float angle = casing.Rotation + age * casing.Spin;
                batch.Draw(white, new Vector2(position.X, -position.Y), null, tint * alpha, angle, new Vector2(.5f),
                    new Vector2(casing.Length, casing.Length * .24f), SpriteEffects.None, depth - .007f);
                batch.Draw(white, new Vector2(position.X, -position.Y), null, new Color(255, 236, 170) * (alpha * .55f), angle, new Vector2(.5f, 1f),
                    new Vector2(casing.Length * .8f, MathF.Max(1f, casing.Length * .06f)), SpriteEffects.None, depth - .0069f);
            }
    }
    private struct Light
    {
        internal Vector2 Head, Heading;
        internal float Length, Intensity, Burned, Radius;
        internal byte Colour;
        internal bool Glare;
    }
    private static readonly Light[] LightQueue = new Light[640];
    private static int lightCount;
    private static void Enqueue(in Light light) { if (lightCount < LightQueue.Length) LightQueue[lightCount++] = light; }

    private static void DrawTracer(Vector2 headDisplay, Vector2 heading, float length, byte colour, float intensity, float burned) =>
        Enqueue(new Light { Head = headDisplay, Heading = heading, Length = length, Intensity = intensity, Burned = burned, Colour = colour });

    internal static void MotorFlame(Vector2 nozzleDisplay, Vector2 forward, float length, float intensity) =>
        Enqueue(new Light { Head = nozzleDisplay, Heading = forward, Length = length, Intensity = intensity, Burned = 0f, Colour = 2 });

    internal static void FlushLight(SpriteBatch batch, Camera cam)
    {
        if (streak == null || cam == null) { lightCount = 0; return; }
        float zoom = MathF.Max(.15f, cam.Zoom);
        float glowScale = Vostok.Core.VisualSettings.VehicleGlowBloom;
        if (glowScale <= 0.001f) { lightCount = 0; return; }
        for (int i = 0; i < lightCount; i++)
        {
            ref readonly Light l = ref LightQueue[i];
            Color glowColor = TracerGlow[Math.Min((int)l.Colour, 2)], coreColor = TracerCore[Math.Min((int)l.Colour, 2)];
            Vector2 head = cam.WorldToScreen(l.Head);
            if (head.X < -300 || head.Y < -300 || head.X > GameMain.GraphicsWidth + 300 || head.Y > GameMain.GraphicsHeight + 300) continue;
            float scaled = l.Intensity * glowScale;
            if (l.Glare)
            {
                batch.Draw(glow, head, null, Add(new Color(255, 217, 120), scaled), 0, new Vector2(32), l.Radius * zoom / 32f, SpriteEffects.None, 0);
                continue;
            }
            Vector2 tail = cam.WorldToScreen(l.Head - l.Heading * l.Length);
            Vector2 along = head - tail;
            float pixels = along.Length();
            if (pixels < 1f) continue;
            float angle = MathF.Atan2(along.Y, along.X);
            Vector3 hot = Vector3.Lerp(new Vector3(1f, .97f, .86f), coreColor.ToVector3(), Math.Clamp(l.Burned * 1.6f, 0, 1));
            Vector2 origin = new(streak.Width, streak.Height * .5f);
            float sheath = MathF.Max(2.2f, 2.8f * zoom), core = MathF.Max(1f, 1.1f * zoom);
            batch.Draw(streak, head, null, Add(glowColor, scaled * .95f), angle, origin,
                new Vector2(pixels * 1.15f / streak.Width, sheath * 2.3f / streak.Height), SpriteEffects.None, 0);
            batch.Draw(streak, head, null, Add(new Color(hot.X, hot.Y, hot.Z), scaled), angle, origin,
                new Vector2(pixels * .8f / streak.Width, core * 2.1f / streak.Height), SpriteEffects.None, 0);
            batch.Draw(glow, head, null, Add(glowColor, scaled * .8f), 0, new Vector2(32), MathF.Max(4.5f, 11f * zoom) / 32f, SpriteEffects.None, 0);
            batch.Draw(glow, head, null, Add(new Color(hot.X, hot.Y, hot.Z), scaled), 0, new Vector2(32), MathF.Max(2.2f, 4f * zoom) / 32f, SpriteEffects.None, 0);
        }
        lightCount = 0;
    }

    private static Color Add(Color color, float intensity)
    {
        intensity = Math.Clamp(intensity, 0, 1.5f);
        return new Color(Math.Clamp(color.R / 255f * intensity, 0, 1), Math.Clamp(color.G / 255f * intensity, 0, 1), Math.Clamp(color.B / 255f * intensity, 0, 1), 1f);
    }

    internal static void Install(Harmony harmony) => harmony.Patch(
        AccessTools.Method(typeof(ParticleManager), nameof(ParticleManager.Draw),
            new[] { typeof(SpriteBatch), typeof(bool), typeof(bool?), typeof(ParticleBlendState), typeof(bool?) }),
        postfix: new HarmonyMethod(typeof(VehicleTacticalVisuals), nameof(DrawSmoke)));
    private static void DrawSmoke(SpriteBatch spriteBatch, bool inWater, bool? inSub, ParticleBlendState blendState, bool? background)
    {
        if (inWater || inSub != null || background == true || blendState != ParticleBlendState.AlphaBlend) return;
        SpriteBatch batch = spriteBatch;
        Initialize(batch.GraphicsDevice);
        ReadOnlySpan<SmokeVolume> clouds = VehicleSmokeSystem.Volumes;
        for (int i = 0; i < clouds.Length; i++)
        {
            ref readonly SmokeVolume cloud = ref clouds[i];
            VehicleSmokeScreenRenderer.Initialize(batch.GraphicsDevice);
            VehicleSmokeScreenRenderer.Draw(batch, in cloud, Timing.TotalTime, VehicleClientSettings.EffectsQuality);
        }
    }
    internal static void Reset() { Array.Clear(Traces); Array.Clear(Casings); cursor = casingCursor = 0; lightCount = 0; }
    internal static void Dispose() { Reset(); white?.Dispose(); density?.Dispose(); streak?.Dispose(); glow?.Dispose(); white = density = streak = glow = null; VehicleSmokeScreenRenderer.Dispose(); }
}
