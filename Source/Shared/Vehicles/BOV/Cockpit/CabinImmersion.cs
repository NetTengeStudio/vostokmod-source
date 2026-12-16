using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Cockpit;

internal enum CanopyFilm : byte { None, Dust, Water, Snow }

internal struct CanopyWashSample
{
    private const double Freshness = .5;
    private float lift;
    private CanopyFilm film;
    private double at;
    private bool known;

    internal void Publish(float value, CanopyFilm material, double time)
    {
        if (!float.IsFinite(value) || value < 0f || material > CanopyFilm.Snow || !double.IsFinite(time))
            throw new ArgumentOutOfRangeException(nameof(value));
        lift = value; film = material; at = time; known = true;
    }

    internal readonly float Read(double time, out CanopyFilm material)
    {
        material = CanopyFilm.None;
        if (!known || !double.IsFinite(time) || time < at || time - at > Freshness) return 0f;
        material = film;
        return lift;
    }
}

internal struct CabinStimulus
{
    internal Vector3 Vibration;
    internal float RotorSpeed, Airspeed, WashLift, StationHealth, Hit;
    internal Vector2 HitDirection;
    internal int BladePassages;
    internal CanopyFilm Wash;
    internal uint Seed;
}

internal readonly struct CanopyCrack
{
    internal readonly Vector2 Centre;
    internal readonly float Size;
    internal readonly int First, Count;

    internal CanopyCrack(Vector2 centre, float size, int first, int count) { Centre = centre; Size = size; First = first; Count = count; }
}

internal sealed class CabinImmersion
{
    internal const float GreyOnset = 3.5f, GreyFull = 5.5f, GreyOnsetSeconds = 3f, GreyRecoverySeconds = 1.5f;
    internal const float RedOnset = -2f, RedFull = -3f, RedOnsetSeconds = 1f, RedRecoverySeconds = 2f;
    internal const float VeilReleaseSeconds = .25f, AfterimageSeconds = 2.5f, AfterimageGain = .6f, AfterimageCeiling = 1f;
    internal const float DustDeposit = .35f, WaterDeposit = 1.2f, SnowDeposit = .8f;
    internal const float DustCleanSeconds = 40f, WaterCleanSeconds = 4f, SnowCleanSeconds = 12f, CleanSpeed = 30f;
    internal const float PanelHz = 7f, PanelDamping = .3f, BladeAmplitude = .7f, ImbalanceAmplitude = 2.2f, BuffetAmplitude = 1.4f, HitAmplitude = 260f, PanelLimit = 14f;
    internal const int MaximumCracks = 6, SegmentsPerCrack = 96;
    internal const float CrackOnsetHealth = .85f;

    internal float GForce = 1f, Greyout, Redout, Veil, Afterimage, Film;
    internal CanopyFilm FilmKind;
    internal Vector2 GlareDirection, Panel;
    internal readonly CanopyCrack[] Cracks = new CanopyCrack[MaximumCracks];
    internal readonly Vector2[] CrackSegments = new Vector2[MaximumCracks * SegmentsPerCrack * 2];
    internal int CrackCount;
    private Vector2 panelVelocity;
    private float rotorPhase, previousHit;
    private uint noise = 0x9E3779B9u, crackSeed;

    internal void Reset()
    {
        GForce = 1f; Greyout = Redout = Veil = Afterimage = Film = 0f; FilmKind = CanopyFilm.None;
        GlareDirection = Panel = panelVelocity = Vector2.Zero; rotorPhase = previousHit = 0f; CrackCount = 0; crackSeed = 0;
    }

    internal void Flash(float exposure, Vector2 direction)
    {
        if (!(exposure > 0f) || !float.IsFinite(exposure)) return;
        if (exposure > Veil)
        {
            Veil = exposure;
            if (direction.LengthSquared() > 1e-6f && float.IsFinite(direction.X) && float.IsFinite(direction.Y)) GlareDirection = Vector2.Normalize(direction);
        }
        Afterimage = MathF.Min(AfterimageCeiling, Afterimage + AfterimageGain * exposure * exposure / (1f + exposure));
    }

    internal const float BrownoutDiameters = 1f, BrownoutClearSpeed = 12f;

    internal static float Brownout(float height, float radius, float airspeed) =>
        radius > 0f && float.IsFinite(height) && float.IsFinite(airspeed)
            ? Math.Clamp(1f - height / (2f * radius * BrownoutDiameters), 0f, 1f) * Math.Clamp(1f - MathF.Abs(airspeed) / BrownoutClearSpeed, 0f, 1f)
            : 0f;

    internal static float Exposure(float weight, float distance, float reference) =>
        !(weight > 0f) || !(reference > 0f) || !float.IsFinite(distance) ? 0f : weight / (1f + distance * distance / (reference * reference));

    internal void Step(in CabinStimulus s, float gForce, float dt)
    {
        if (!(dt > 0f) || !float.IsFinite(dt)) return;
        GForce = float.IsFinite(gForce) ? gForce : GForce;
        Tolerance(dt);
        Veil = Follow(Veil, 0f, dt, VeilReleaseSeconds);
        Afterimage = Follow(Afterimage, 0f, dt, AfterimageSeconds);
        Canopy(in s, dt);
        Mount(in s, dt);
        Crack(s.StationHealth, s.Seed);
    }

    private void Tolerance(float dt)
    {
        float grey = Math.Clamp((GForce - GreyOnset) / (GreyFull - GreyOnset), 0f, 1f);
        Greyout = Follow(Greyout, grey, dt, grey > Greyout ? GreyOnsetSeconds : GreyRecoverySeconds);
        float red = Math.Clamp((GForce - RedOnset) / (RedFull - RedOnset), 0f, 1f);
        Redout = Follow(Redout, red, dt, red > Redout ? RedOnsetSeconds : RedRecoverySeconds);
    }

    private void Canopy(in CabinStimulus s, float dt)
    {
        float lift = float.IsFinite(s.WashLift) ? Math.Clamp(s.WashLift, 0f, 1f) : 0f;
        if (lift > 0f && s.Wash != CanopyFilm.None && s.Wash != FilmKind)
        {
            if (Film < .05f || lift > .5f) FilmKind = s.Wash;
        }
        float deposit = FilmKind switch { CanopyFilm.Dust => DustDeposit, CanopyFilm.Water => WaterDeposit, CanopyFilm.Snow => SnowDeposit, _ => 0f };
        if (s.Wash != FilmKind) deposit = 0f;
        float clean = FilmKind switch { CanopyFilm.Water => WaterCleanSeconds, CanopyFilm.Snow => SnowCleanSeconds, _ => DustCleanSeconds };
        float speed = float.IsFinite(s.Airspeed) ? MathF.Abs(s.Airspeed) / CleanSpeed : 0f;
        float rate = deposit * lift, removal = (1f + speed * speed) / clean;
        float total = rate + removal;
        float target = total > 0f ? rate / total : 0f;
        Film = target + (Film - target) * MathF.Exp(-total * dt);
        if (Film < 1e-3f && lift <= 0f) { Film = 0f; FilmKind = CanopyFilm.None; }
    }

    private void Mount(in CabinStimulus s, float dt)
    {
        int passages = Math.Max(1, s.BladePassages);
        float advance = MathF.Max(0f, float.IsFinite(s.RotorSpeed) ? s.RotorSpeed : 0f) * dt;
        rotorPhase = (rotorPhase + advance) % (MathF.Tau * passages);
        noise ^= noise << 13; noise ^= noise >> 17; noise ^= noise << 5;
        float buffet = (noise & 0xffff) / 32767.5f - 1f;
        Vector3 v = s.Vibration;
        if (!float.IsFinite(v.X) || !float.IsFinite(v.Y) || !float.IsFinite(v.Z)) v = Vector3.Zero;
        Vector2 forcing = new(FrameAverage(rotorPhase + 1.3f, advance) * v.Y * ImbalanceAmplitude * .6f,
            FrameAverage(rotorPhase * passages, advance * passages) * v.X * BladeAmplitude + FrameAverage(rotorPhase, advance) * v.Y * ImbalanceAmplitude + buffet * v.Z * BuffetAmplitude);
        float hit = float.IsFinite(s.Hit) ? s.Hit : 0f;
        if (hit > previousHit + .01f && s.HitDirection.LengthSquared() > 1e-6f)
            panelVelocity += Vector2.Normalize(s.HitDirection) * ((hit - previousHit) * HitAmplitude);
        previousHit = hit;
        float omega = MathF.Tau * PanelHz;
        float steps = MathF.Ceiling(dt * PanelHz * 8f);
        int count = (int)Math.Clamp(steps, 1f, 64f);
        float h = dt / count;
        for (int k = 0; k < count; k++)
        {
            Vector2 acceleration = -omega * omega * (Panel - forcing) - 2f * PanelDamping * omega * panelVelocity;
            panelVelocity += acceleration * h;
            Panel += panelVelocity * h;
        }
        if (Panel.LengthSquared() > PanelLimit * PanelLimit) { Panel = Vector2.Normalize(Panel) * PanelLimit; panelVelocity *= .5f; }
    }

    internal static float FrameAverage(float phase, float advance)
    {
        float half = advance * .5f;
        return MathF.Sin(phase - half) * (MathF.Abs(half) < 1e-4f ? 1f : MathF.Sin(half) / half);
    }

    internal static int CrackTarget(float health)
    {
        if (!float.IsFinite(health)) return 0;
        float damage = Math.Clamp((CrackOnsetHealth - health) / CrackOnsetHealth, 0f, 1f);
        return damage <= 0f ? 0 : Math.Min(MaximumCracks, 1 + (int)(damage * (MaximumCracks - 1) + .5f));
    }

    private void Crack(float health, uint seed)
    {
        int target = CrackTarget(health);
        if (seed != crackSeed) { CrackCount = 0; crackSeed = seed; }
        if (target < CrackCount) CrackCount = target;
        while (CrackCount < target) Generate(CrackCount++, seed);
    }

    private void Generate(int index, uint seed)
    {
        uint r = Hash(seed ^ (uint)(index + 1) * 0x85EBCA6Bu);
        float x = .12f + .76f * Unit(ref r), y = .08f + .5f * Unit(ref r);
        float size = .045f + .06f * Unit(ref r);
        int first = index * SegmentsPerCrack * 2, written = 0;
        int rays = 6 + (int)(Unit(ref r) * 5f);
        Span<float> ringRadius = stackalloc float[2];
        ringRadius[0] = .12f + .1f * Unit(ref r); ringRadius[1] = .3f + .15f * Unit(ref r);
        Span<Vector2> ringPoints = stackalloc Vector2[24];
        for (int ray = 0; ray < rays && written < SegmentsPerCrack - 4; ray++)
        {
            float angle = (ray + .3f * (Unit(ref r) - .5f)) * MathF.Tau / rays;
            Vector2 at = Vector2.Zero;
            float reach = .6f + .4f * Unit(ref r);
            int pieces = 4 + (int)(Unit(ref r) * 4f);
            for (int p = 0; p < pieces && written < SegmentsPerCrack - 2; p++)
            {
                angle += .7f * (Unit(ref r) - .5f);
                (float s, float c) = MathF.SinCos(angle);
                Vector2 next = at + new Vector2(c, s) * (reach / pieces);
                CrackSegments[first + written * 2] = at; CrackSegments[first + written * 2 + 1] = next; written++;
                at = next;
            }
            if (ray < ringPoints.Length / 2)
            {
                (float s, float c) = MathF.SinCos(angle);
                ringPoints[ray * 2] = new Vector2(c, s) * ringRadius[0];
                ringPoints[ray * 2 + 1] = new Vector2(c, s) * ringRadius[1] * reach;
            }
        }
        int ringed = Math.Min(rays, ringPoints.Length / 2);
        for (int ring = 0; ring < 2; ring++)
            for (int ray = 0; ray < ringed && written < SegmentsPerCrack; ray++)
            {
                if (Unit(ref r) < .45f) continue;
                Vector2 a = ringPoints[ray * 2 + ring], b = ringPoints[(ray + 1) % ringed * 2 + ring];
                CrackSegments[first + written * 2] = a; CrackSegments[first + written * 2 + 1] = b; written++;
            }
        Cracks[index] = new CanopyCrack(new Vector2(x, y), size, first, written);
    }

    private static uint Hash(uint x)
    {
        x ^= x >> 16; x *= 0x7FEB352Du; x ^= x >> 15; x *= 0x846CA68Bu; x ^= x >> 16;
        return x;
    }

    private static float Unit(ref uint state)
    {
        state = Hash(state + 0x9E3779B9u);
        return (state >> 8) * (1f / 16777216f);
    }

    internal static float Follow(float value, float target, float dt, float tau)
    {
        if (!float.IsFinite(target)) return value;
        if (!float.IsFinite(value) || !(tau > 0f)) return target;
        return target + (value - target) * MathF.Exp(-dt / tau);
    }
}

internal static class CabinTextures
{
    internal static void Vignette(Span<byte> alpha, int size)
    {
        float half = size * .5f;
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                float dx = (x + .5f - half) / half, dy = (y + .5f - half) / half;
                float r = MathF.Sqrt(dx * dx + dy * dy);
                float t = Math.Clamp((r - .25f) / .75f, 0f, 1f);
                alpha[y * size + x] = (byte)(255f * t * t * (3f - 2f * t) + .5f);
            }
    }

    internal static void Bloom(Span<byte> alpha, int size)
    {
        float half = size * .5f;
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                float dx = (x + .5f - half) / half, dy = (y + .5f - half) / half;
                float t = MathF.Max(0f, 1f - MathF.Sqrt(dx * dx + dy * dy));
                alpha[y * size + x] = (byte)(255f * t * t + .5f);
            }
    }

    internal static void Film(Span<byte> alpha, int size, uint seed)
    {
        alpha.Clear();
        uint state = seed | 1u;
        int blobs = size * size / 192;
        for (int i = 0; i < blobs; i++)
        {
            state ^= state << 13; state ^= state >> 17; state ^= state << 5;
            int cx = (int)(state % (uint)size);
            state ^= state << 13; state ^= state >> 17; state ^= state << 5;
            int cy = (int)(state % (uint)size);
            int rad = 2 + (int)((state >> 8) % 4u);
            byte peak = (byte)(24 + (state >> 16) % 72);
            for (int dy = -rad; dy <= rad; dy++)
            {
                int py = (cy + dy + size) % size;
                for (int dx = -rad; dx <= rad; dx++)
                {
                    float dist = MathF.Sqrt(dx * dx + dy * dy) / (rad + .5f);
                    if (dist >= 1f) continue;
                    float fall = 1f - dist;
                    byte v = (byte)(peak * fall * fall);
                    int px = (cx + dx + size) % size;
                    int at = py * size + px;
                    if (alpha[at] < v) alpha[at] = v;
                }
            }
        }
    }
}
