using System;

namespace Vostok.Vehicles.Core;

internal readonly struct TrackGroundContact
{
    internal readonly float Speed, Slip, Brake, Bump;
    internal readonly float Track;
    internal readonly float Dust, Cohesion;

    internal TrackGroundContact(float speed, float slip, float brake, float bump, float track, float dust, float cohesion)
    {
        Speed = MathF.Abs(speed); Slip = MathF.Abs(slip); Brake = Math.Clamp(brake, 0f, 1f); Bump = MathF.Max(0f, bump);
        Track = Math.Clamp(track, 0f, 1f); Dust = MathF.Max(0f, dust); Cohesion = Math.Clamp(cohesion, 0f, 1f);
    }
}

internal readonly struct TrackGroundRates
{
    internal readonly float Grit, Cloud, Trail, Clods;
    internal readonly float Skid, Thump, Sparks;
    internal TrackGroundRates(float grit, float cloud, float trail, float clods, float skid, float thump, float sparks)
    { Grit = grit; Cloud = cloud; Trail = trail; Clods = clods; Skid = skid; Thump = thump; Sparks = sparks; }
}

internal static class TrackGround
{
    internal const float CloudSpeed = 1.6f, TrailSpeed = 3.5f, ClodSpeed = 2.5f, ThumpBump = .45f;

    internal static TrackGroundRates Rates(in TrackGroundContact c)
    {
        float work = MathF.Max(c.Speed, c.Slip * .65f);
        float grit = work > .15f ? (4f + MathF.Min(work, 18f) * 1.1f) * (.4f + .6f * c.Track) : 0f;
        float cloud = c.Speed > CloudSpeed ? c.Dust * (2.2f + 3.2f * Math.Clamp((c.Speed - CloudSpeed) / 8f, 0f, 1f)) : 0f;
        float trail = c.Speed > TrailSpeed ? c.Dust * (1.2f + 3f * Math.Clamp((c.Speed - TrailSpeed) / 10f, 0f, 1f)) : 0f;
        float clods = work > ClodSpeed ? c.Cohesion * c.Track * (1f + .35f * (work - ClodSpeed) + .5f * c.Slip) : 0f;
        float skid = c.Brake > .3f && c.Speed > 1.5f ? c.Dust * c.Brake * (2f + c.Speed * .6f) : 0f;
        float thump = c.Bump > ThumpBump ? MathF.Min(6f, (c.Bump - ThumpBump) * 8f) * (.4f + .6f * c.Dust) : 0f;
        float sparks = c.Track < .5f && work > .5f ? (1f - c.Track) * (2f + work) * (c.Dust < .5f ? 1f : .3f) : 0f;
        return new TrackGroundRates(grit, cloud, trail, clods, skid, thump, sparks);
    }

    internal static int Due(ref float accumulator, float rate, float dt, int cap = 4)
    {
        accumulator = MathF.Min(cap, accumulator + MathF.Max(0f, rate) * dt);
        int whole = (int)accumulator;
        accumulator -= whole;
        return whole;
    }
}
