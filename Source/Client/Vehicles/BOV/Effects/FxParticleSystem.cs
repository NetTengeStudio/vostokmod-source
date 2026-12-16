using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Effects;

internal struct FxParticle
{
    internal Vector2 Position, Velocity, Ground, GroundNormal;
    internal float Age, Life, Radius, Angle, AngularVelocity, Intensity, Seed, PendingTime;
    internal FxEffect Effect;
}

internal sealed class FxParticleSystem
{
    private const float TurbulenceScale = .0045f, TurbulenceDrift = .35f;
    private readonly FxParticle[] particles;
    private int capacity, birthBudget, births;
    private uint seed;

    internal FxParticleSystem(int maximum)
    {
        particles = new FxParticle[maximum];
        capacity = maximum;
        birthBudget = maximum;
    }

    internal IFxCollider Collider { get; set; }
    internal Vector2 Focus { get; set; } = new(float.NaN);

    private readonly struct MotionStep
    {
        internal readonly float Decay, Transport, ForceTransport;
        internal MotionStep(float drag, float dt)
        {
            double decay = Math.Exp(-(double)drag * dt);
            Decay = (float)decay;
            Transport = drag > 1e-6f ? (float)((1 - decay) / drag) : dt;
            ForceTransport = drag > 1e-6f ? (float)((dt - (1 - decay) / drag) / drag) : dt * dt * .5f;
        }
    }

    internal Vector2 Origin { get; private set; } = new(float.NaN);

    internal static bool Sweep(IFxCollider collider, Vector2 from, Vector2 to, out Vector2 free, out Vector2 inward)
    {
        Vector2 path = to - from;
        float length = path.Length();
        inward = length > 1e-4f ? path / length : Vector2.Zero;
        int steps = Math.Clamp((int)MathF.Ceiling(length / (collider.CellSize * .5f)), 1, 256);
        free = from;
        for (int k = 1; k <= steps; k++)
        {
            Vector2 sample = from + path * ((float)k / steps);
            if (collider.Solid(sample)) return true;
            free = sample;
        }
        return false;
    }

    private static bool IsGas(in FxRecipe recipe) => recipe.Shader is FxShader.Smoke or FxShader.Flame or FxShader.Haze && recipe.Gravity < 100f;

    private struct LambOseenVortexPair
    {
        internal Vector2 Center;
        internal float HalfSep, Gamma, CoreSq, Age, MaxAge, RiseSpeed;
    }
    private readonly LambOseenVortexPair[] vortices = new LambOseenVortexPair[8];
    private int vortexCount;

    internal void AddVortexPair(Vector2 center, float strength)
    {
        if (!float.IsFinite(center.X + center.Y + strength) || strength <= 0f) return;
        int slot = vortexCount < vortices.Length ? vortexCount++ : 0;
        if (vortexCount >= vortices.Length)
        {
            float oldest = -1f;
            for (int k = 0; k < vortices.Length; k++)
                if (vortices[k].Age > oldest) { oldest = vortices[k].Age; slot = k; }
        }
        vortices[slot] = new LambOseenVortexPair
        {
            Center = center + new Vector2(0f, 55f * strength),
            HalfSep = 85f * Math.Clamp(strength, 0.5f, 2f),
            Gamma = 240000f * Math.Clamp(strength, 0.4f, 2.5f),
            CoreSq = (65f * Math.Clamp(strength, 0.5f, 2f)) * (65f * Math.Clamp(strength, 0.5f, 2f)),
            Age = 0f,
            MaxAge = 4.5f,
            RiseSpeed = 115f * Math.Clamp(strength, 0.6f, 1.8f)
        };
    }

    private Vector2 SampleVortices(Vector2 pos)
    {
        Vector2 sum = Vector2.Zero;
        for (int v = 0; v < vortexCount; v++)
        {
            ref readonly LambOseenVortexPair pair = ref vortices[v];
            float fade = 1f - pair.Age / pair.MaxAge;
            if (fade <= 0f) continue;
            float rcSq = pair.CoreSq + 4f * 850f * pair.Age;
            float coeff = pair.Gamma * fade / (MathF.Tau);
            // Right vortex (+Gamma CCW) & Left vortex (-Gamma CW) form a toroidal rising mushroom cap
            Vector2 dr = pos - new Vector2(pair.Center.X + pair.HalfSep, pair.Center.Y);
            float rrSq = dr.LengthSquared();
            if (rrSq > 4f && rrSq < 900f * 900f)
            {
                float s = coeff * (1f - MathF.Exp(-rrSq / rcSq)) / rrSq;
                sum += new Vector2(-dr.Y * s, dr.X * s);
            }
            Vector2 dl = pos - new Vector2(pair.Center.X - pair.HalfSep, pair.Center.Y);
            float rlSq = dl.LengthSquared();
            if (rlSq > 4f && rlSq < 900f * 900f)
            {
                float s = -coeff * (1f - MathF.Exp(-rlSq / rcSq)) / rlSq;
                sum += new Vector2(-dl.Y * s, dl.X * s);
            }
        }
        return sum;
    }

    internal void Shock(Vector2 centre, float radius, float speed)
    {
        AddVortexPair(centre, Math.Clamp(radius / 1500f, 0.5f, 2.2f));
        float radiusSquared = radius * radius;
        for (int i = 0; i < Count; i++)
        {
            ref FxParticle p = ref particles[i];
            if (!IsGas(in FxCatalog.Get(p.Effect))) continue;
            Vector2 away = p.Position - centre;
            float d2 = away.LengthSquared();
            if (d2 >= radiusSquared) continue;
            float d = MathF.Sqrt(d2), falloff = 1f - d / radius;
            p.Velocity += (d > 1f ? away / d : Vector2.UnitY) * (speed * falloff * falloff);
        }
    }

    internal int Count { get; private set; }
    internal int Maximum => particles.Length;
    internal ReadOnlySpan<FxParticle> Active => particles.AsSpan(0, Count);

    internal static int Detail(FxEffect effect, float distanceSquared)
    {
        if (!float.IsFinite(distanceSquared) || distanceSquared < 0) return 0;
        if (distanceSquared <= 10000f * 10000f) return 1;
        if (distanceSquared > 40000f * 40000f) return 0;
        return effect switch
        {
            FxEffect.ExplosionFlash => 1,
            FxEffect.ExplosionFire or FxEffect.Fireball => 2,
            FxEffect.ExplosionSmoke or FxEffect.BurnSmoke or FxEffect.SootSmoke or FxEffect.DirtColumn => 4,
            _ => 0
        };
    }

    internal void Configure(int activeCapacity, int framebirths)
    {
        capacity = Math.Clamp(activeCapacity, 1, particles.Length);
        birthBudget = Math.Max(1, framebirths);
        while (Count > capacity) particles[--Count] = default;
    }

    internal (uint Seed, Vector2 Origin) BeginEvent(ulong id, Vector2 origin)
    {
        var previous = (seed, Origin);
        seed = (uint)id ^ (uint)(id >> 32);
        Origin = origin;
        return previous;
    }

    internal void EndEvent((uint Seed, Vector2 Origin) previous) { seed = previous.Seed; Origin = previous.Origin; }

    internal uint NextSeed() => unchecked(seed += 0x9E3779B9u);

    internal bool Spawn(FxEffect effect, Vector2 position, Vector2 velocity, float angle = 0, float scale = 1, float intensity = 1,
        Vector2 groundNormal = default)
    {
        if (!float.IsFinite(position.X) || !float.IsFinite(position.Y) || !float.IsFinite(velocity.X) || !float.IsFinite(velocity.Y) ||
            !float.IsFinite(angle) || !float.IsFinite(scale) || scale <= 0 || !float.IsFinite(intensity) || intensity <= 0 ||
            !float.IsFinite(groundNormal.X) || !float.IsFinite(groundNormal.Y) || (uint)effect >= (uint)FxEffect.Count) return false;
        ref readonly FxRecipe recipe = ref FxCatalog.Get(effect);
        // iGPU screen-space overdraw protection: scale particle cap cleanly on Medium/Low visual tiers
        int tierCap = Math.Max(48, (int)(capacity * Vostok.Core.VisualSettings.CosmeticParticleScale));
        int reserve = (3 - recipe.Priority) * (tierCap / 16);
        if (births >= birthBudget || Count >= tierCap - reserve) return false;
        births++;
        if (Collider is { Ready: true } collider && float.IsFinite(Origin.X) && Sweep(collider, Origin, position, out Vector2 free, out Vector2 inward))
        {
            position = free;
            float into = Vector2.Dot(velocity, inward);
            if (into > 0f) velocity -= inward * (into * 1.4f);
        }
        uint random = NextSeed();
        float jitter = FxNoise.Unit(random);
        particles[Count++] = new FxParticle
        {
            Position = position, Velocity = velocity, Angle = angle, Effect = effect,
            Life = recipe.Life * (1 + recipe.Variance * (jitter - .5f)), Radius = recipe.Radius * scale * (1 + recipe.Variance * (FxNoise.Unit(random + 1) - .5f)),
            AngularVelocity = recipe.Spin * FxNoise.Signed(random + 2), Intensity = Math.Clamp(intensity, 0, 4), Seed = FxNoise.Unit(random + 3),
            Ground = position,
            GroundNormal = groundNormal.LengthSquared() > .01f ? Vector2.Normalize(groundNormal) : Vector2.Zero
        };
        return true;
    }

    internal void Update(float deltaTime, float time)
    {
        births = 0;
        if (!float.IsFinite(deltaTime) || deltaTime <= 0 || !float.IsFinite(time)) return;
        float frameStep = MathF.Min(deltaTime, .1f);
        Span<MotionStep> near = stackalloc MotionStep[(int)FxEffect.Count], far = stackalloc MotionStep[(int)FxEffect.Count];
        for (int i = 0; i < near.Length; i++)
        {
            float drag = FxCatalog.Get((FxEffect)i).Drag;
            near[i] = new MotionStep(drag, frameStep); far[i] = new MotionStep(drag, .1f);
        }
        float drift = time * TurbulenceDrift;
        for (int v = 0; v < vortexCount;)
        {
            vortices[v].Age += deltaTime;
            vortices[v].Center.Y += vortices[v].RiseSpeed * MathF.Exp(-0.45f * vortices[v].Age) * deltaTime;
            vortices[v].HalfSep += 24f * deltaTime;
            if (vortices[v].Age >= vortices[v].MaxAge)
                vortices[v] = vortices[--vortexCount];
            else v++;
        }
        IFxCollider collider = Collider is { Ready: true } ready ? ready : null;
        for (int i = 0; i < Count;)
        {
            ref FxParticle particle = ref particles[i];
            particle.Age += deltaTime;
            if (particle.Age >= particle.Life)
            {
                particle = particles[--Count];
                particles[Count] = default;
                continue;
            }
            ref readonly FxRecipe recipe = ref FxCatalog.Get(particle.Effect);
            particle.PendingTime += deltaTime;
            bool distant = float.IsFinite(Focus.X) && Vector2.DistanceSquared(Focus, particle.Position) > 6000f * 6000f && IsGas(in recipe);
            float interval = distant ? .1f : frameStep;
            while (particle.PendingTime >= interval || !distant && particle.PendingTime > 1e-6f)
            {
                float dt = MathF.Min(.1f, particle.PendingTime);
                if (distant) dt = .1f;
                MotionStep step = dt == frameStep ? near[(int)particle.Effect] : dt == .1f ? far[(int)particle.Effect] : new MotionStep(recipe.Drag, dt);
                Vector2 force = new(0, recipe.Buoyancy - recipe.Gravity);
                if (particle.Effect is FxEffect.SootSmoke or FxEffect.BurnSmoke && Weather.WeatherService.Active)
                    force.X += Weather.WeatherService.Current.Wind.X * 100f * recipe.Drag;
                if (recipe.Turbulence > 0)
                    force += FxNoise.Curl(particle.Position.X * TurbulenceScale + particle.Seed * 17 + drift,
                        particle.Position.Y * TurbulenceScale - drift) * recipe.Turbulence;
                if (vortexCount > 0 && IsGas(in recipe))
                    force += SampleVortices(particle.Position) * MathF.Max(1.2f, recipe.Drag);
                Vector2 before = particle.Position;
                particle.Position += particle.Velocity * step.Transport + force * step.ForceTransport;
                particle.Velocity = particle.Velocity * step.Decay + force * step.Transport;
                if (particle.Effect == FxEffect.Debris && Weather.WeatherService.Grid is { } grid)
                {
                    var a = Weather.WeatherMap.Local(before);
                    var b = Weather.WeatherMap.Local(particle.Position);
                    if (grid.Geometry.SnowImpact(a, b, out float fraction, out var n))
                    {
                        Vector2 normal = new(n.X, n.Y);
                        particle.Position = Vector2.Lerp(before, particle.Position, fraction) + normal * .6f;
                        float speed = MathF.Min(0, Vector2.Dot(particle.Velocity, normal));
                        particle.Velocity = (particle.Velocity - 1.32f * speed * normal) * .74f;
                        particle.AngularVelocity *= .58f;
                    }
                }
                else if (collider != null && IsGas(in recipe) &&
                    (Vector2.DistanceSquared(before, particle.Position) > collider.CellSize * collider.CellSize * .25f || collider.Solid(particle.Position)))
                {
                    if (collider.Solid(before))
                    {
                        particle.Position = before + collider.Normal(before) * (collider.CellSize * .5f);
                        particle.Velocity *= .5f;
                    }
                    else if (Sweep(collider, before, particle.Position, out Vector2 free, out Vector2 inward))
                    {
                        Vector2 normal = collider.Normal(particle.Position);
                        if (Vector2.Dot(normal, inward) > -.2f) normal = -inward;
                        particle.Position = free;
                        float into = Vector2.Dot(particle.Velocity, normal);
                        if (into < 0f) particle.Velocity -= normal * (into * 1.35f);
                        particle.Velocity *= .78f;
                    }
                }
                particle.Angle += particle.AngularVelocity * dt;
                particle.PendingTime = MathF.Max(0, particle.PendingTime - dt);
            }
            i++;
        }
    }

    internal void Clear()
    {
        Array.Clear(particles, 0, Count);
        Count = 0;
        vortexCount = 0;
        births = 0;
        seed = 0;
    }
}
