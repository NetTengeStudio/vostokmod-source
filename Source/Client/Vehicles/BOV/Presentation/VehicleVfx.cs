using System;
using Barotrauma;
using Barotrauma.Lights;
using FarseerPhysics;
using Vostok.Vehicles.Effects;
using Vostok.Vehicles.Physics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles;

internal static class VehicleVfx
{
    private struct FlashLight
    {
        internal LightSource Source;
        internal float Remaining, Duration, BaseRange, BaseAlpha;
        internal byte BaseR, BaseG, BaseB;
        internal bool Warm;
    }

    private struct FireLight
    {
        internal Item Owner;
        internal LightSource Source;
        internal float Remaining, BaseRange, Seed;
        internal byte Channel, Alpha;
    }

    private static readonly FlashLight[] Flashes = new FlashLight[16];
    private static readonly FireLight[] Fires = new FireLight[12];
    private static bool anyFlash, anyFire;

    private static bool IsSubmerged(Item vehicle, Vector2 position) =>
        vehicle?.InWater == true || Hull.FindHull(position) is { } hull && position.Y < hull.WorldSurface;

    internal static void Play(Item vehicle, Vector2 position, VehicleCosmeticEventKind kind, byte normalAngle, byte intensity, ulong eventId = 0,
        in Core.ImpactFrame frame = default)
    {
        using var scope = VehicleFx.Event(eventId, position);
        VehicleCrewBarks.Event(vehicle, position, kind);
        bool validPos = float.IsFinite(position.X + position.Y);

        if (kind == VehicleCosmeticEventKind.Cookoff)
        {
            bool detonated;
            if (vehicle?.GetComponent<VostokVehicleComponent>() is { } cooking)
            {
                AdvanceCookoff(cooking, normalAngle, intensity);
                detonated = VehicleCookoffEffects.Present(vehicle, cooking, cooking.Tactical.CookoffStage, cooking.Tactical.CookoffAge, true);
            }
            else
            {
                detonated = intensity == 2 && validPos && VehicleFx.Particles != null;
                if (detonated) ExplosionEffect.Detonation(null, position, Vector2.UnitY, Vector2.UnitX, IsSubmerged(null, position));
            }
            if (detonated)
            {
                ApplyCameraShake(position, VehicleCosmeticEventKind.Destruction, 1f, byte.MaxValue);
                VehicleConcussion.Record(position, VehicleCosmeticEventKind.Destruction, 1f);
            }
            return;
        }

        if (kind == VehicleCosmeticEventKind.Smoke)
        {
            VehicleSmokeSystem.Record(position, vehicle?.ID ?? 0);
            if (VehicleFx.Particles != null && validPos)
            {
                FxSpectacle.SmokeLaunch(VehicleFx.Emitter, position, 1f);
                AddFlash(position, 220f, new Color(255, 215, 160), .055f);
                VehicleImpactAudio.PlaySmokeLaunch(position);
            }
            return;
        }

        bool burst = kind == VehicleCosmeticEventKind.ShellBurst;
        byte weight = burst ? (byte)(VehicleBurstSignature.Strength(intensity) * 255f) : kind == VehicleCosmeticEventKind.Destruction ? byte.MaxValue : intensity;
        VehicleCrewFeedback.Record(vehicle, position, kind, weight);
        if (kind == VehicleCosmeticEventKind.Shot && vehicle != null) VehicleOptics.NotifyShot(vehicle.ID);
        if (!validPos || VehicleFx.Particles == null) return;

        float strength = Math.Clamp(weight * (1f / 255f), .1f, 1f);
        float angle = normalAngle * (MathHelper.TwoPi / 254f) - MathF.PI;
        (float sinA, float cosA) = MathF.SinCos(angle);
        Vector2 normal = new(cosA, sinA);

        switch (kind)
        {
            case VehicleCosmeticEventKind.Shot:
                CannonBlastEffect.Play(vehicle, position, normal, VehicleShotSignature.Type(intensity), VehicleShotSignature.Scale(intensity), IsSubmerged(vehicle, position));
                break;
            case VehicleCosmeticEventKind.Explosion:
                ExplosionEffect.Blast(position, .7f + strength * .6f, IsSubmerged(vehicle, position));
                break;
            case VehicleCosmeticEventKind.Intercept:
                {
                    Vector2 launcher = vehicle?.body != null ? Core.VehicleGeometry.For(vehicle).Gun.WorldMountPivot(vehicle) : position - normal * 300f;
                    FxSpectacle.Intercept(VehicleFx.Emitter, launcher, position, intensity == VehicleActiveProtection.DestroyedIntensity);
                    AddFlash(position, 1300f, new Color(255, 205, 150), .08f);
                    break;
                }
            case VehicleCosmeticEventKind.Eject:
                {
                    Vector2 carrier = vehicle?.body != null ? ConvertUnits.ToDisplayUnits(vehicle.body.LinearVelocity) : Vector2.Zero;
                    if (intensity == AircraftEjection.BladesEvent)
                    {
                        float radius = vehicle?.GetComponent<VostokVehicleComponent>()?.Rotor?.Spec.Rotor.Radius ?? 7f;
                        FxSpectacle.BladeJettison(VehicleFx.Emitter, position, ConvertUnits.ToDisplayUnits(radius), carrier);
                        break;
                    }
                    FxSpectacle.SeatRocket(VehicleFx.Emitter, position, carrier);
                    AddFlash(position, 360f, new Color(255, 200, 130), .10f);
                    if (GameMain.NetworkMember != null) AircraftEjection.Deploy(VostokVehicleRiderComponent.Occupant(vehicle, normalAngle) ?? Nearest(position));
                    break;
                }
            case VehicleCosmeticEventKind.Launch:
                {
                    Vector2 launcher = CannonBlastEffect.PointVelocity(vehicle, position);
                    if ((intensity & VehicleMissileLauncher.GroundLaunch) != 0)
                    {
                        if (vehicle == null || Core.VehicleGeometry.For(vehicle).Launcher is not { } ground) break;
                        FxSpectacle.RocketLaunch(VehicleFx.Emitter, position, normal, launcher, ground.TubeLength * vehicle.Scale, true, (intensity & 0x40) != 0);
                        AddFlash(position, 420f, new Color(255, 190, 120), .12f);
                        break;
                    }
                    bool missile = intensity == (byte)Rotorcraft.StoreKind.Missiles;
                    float tube = vehicle?.GetComponent<VostokVehicleComponent>()?.Rotor?.Spec.Stores.TubeLength(missile ? Rotorcraft.StoreKind.Missiles : Rotorcraft.StoreKind.Rockets) ?? 2f;
                    FxSpectacle.RocketLaunch(VehicleFx.Emitter, position, normal, launcher, ConvertUnits.ToDisplayUnits(tube), missile);
                    AddFlash(position, missile ? 420f : 300f, new Color(255, 190, 120), missile ? .12f : .06f);
                    break;
                }
            case VehicleCosmeticEventKind.Repair:
                FxSpectacle.Weld(VehicleFx.Emitter, position, intensity is (byte)VehicleModuleId.LeftTrack or (byte)VehicleModuleId.RightTrack);
                AddFlash(position, 260f, new Color(190, 220, 255), .07f);
                break;
            case VehicleCosmeticEventKind.Destruction:
                VehicleDestructionEffects.Begin(vehicle, position, intensity, normalAngle);
                break;
            case VehicleCosmeticEventKind.ShellBurst:
                ExplosionEffect.ShellBurst(position, intensity, normalAngle, IsSubmerged(vehicle, position));
                break;
            case VehicleCosmeticEventKind.AmmunitionDetonation:
                ExplosionEffect.Ignition(vehicle, position);
                break;
            case VehicleCosmeticEventKind.BlowOut:
                ExplosionEffect.BlowOut(vehicle, position, strength);
                break;
            case VehicleCosmeticEventKind.Penetration:
                ImpactEffect.Armor(position, normal, intensity, true, in frame);
                break;
            case VehicleCosmeticEventKind.ArmorStop:
                ImpactEffect.Armor(position, normal, intensity, false, in frame);
                break;
            case VehicleCosmeticEventKind.Ricochet:
                ImpactEffect.Ricochet(position, normal, intensity, in frame);
                break;
            case VehicleCosmeticEventKind.AddOn:
                if (intensity == byte.MaxValue) ImpactEffect.ReactiveArmor(position, normal);
                else ImpactEffect.Panel(position, normal, intensity == Damage.ArmorStrike.ScreenIntensity);
                break;
            case VehicleCosmeticEventKind.Ram:
                {
                    float ramSpeed = 160f + strength * 260f;
                    for (int i = 0; i < 6; i++)
                    {
                        float spread = (i - 2.5f) * .22f + (VehicleFx.Random() - .5f) * .18f;
                        VehicleFx.Spawn(FxEffect.Debris, position, (normal + new Vector2(spread, .35f + VehicleFx.Random() * .65f)) * ramSpeed);
                    }
                    if (strength > .45f)
                    {
                        for (int i = 0; i < 4; i++)
                            VehicleFx.Spawn(FxEffect.ImpactSpark, position, (normal + new Vector2(VehicleFx.Random() - .5f, VehicleFx.Random() * .8f)) * (ramSpeed * 1.45f));
                        if (strength > .55f) AddFlash(position, 190f, new Color(255, 210, 150), .045f);
                    }
                    VehicleFx.Spawn(FxEffect.ArmorDust, position, normal * 60f, VehicleFx.Random() * MathHelper.TwoPi, 1.2f);
                    break;
                }
            case VehicleCosmeticEventKind.Crush:
                VehicleFx.Native("bloodsplash", position, normal * 90f, angle);
                if (strength > .65f) VehicleFx.Native("heavygib", position, normal * 100f + Vector2.UnitY * 30f, angle);
                for (int i = 0; i < 4; i++)
                {
                    float spread = angle + (i - 1.5f) * .52f + (VehicleFx.Random() - .5f) * .22f;
                    (float s, float c) = MathF.SinCos(spread);
                    VehicleFx.Native("blooddrop", position, new Vector2(c, s) * (70f + i * 24f + VehicleFx.Random() * 20f), spread);
                }
                break;
            case VehicleCosmeticEventKind.ModuleFire:
                VehicleFx.Spawn(FxEffect.ModuleFlame, position, Vector2.UnitY * 40f, MathF.PI * .5f);
                if (vehicle != null) SustainFireLight(vehicle, position, .55f, 1);
                break;
        }
        if (kind == VehicleCosmeticEventKind.Destruction && vehicle?.Prefab.Identifier == "bovc4310")
            VehicleOptics.Shock(position);
        else ApplyCameraShake(position, kind, strength, intensity);
        VehicleConcussion.Record(position, kind, strength);
    }

    private static void AdvanceCookoff(VostokVehicleComponent tracked, byte rounds, byte stage)
    {
        VehicleTacticalState state = tracked.Tactical;
        if (stage <= state.CookoffStage && state.CookoffAge >= 0f) return;
        state.CookoffRounds = Math.Max(state.CookoffRounds, rounds);
        state.CookoffStage = stage;
        state.CookoffAge = MathF.Max(state.CookoffAge, VehicleCookoff.StageSeconds(tracked.Spec.Geometry.Tactical, stage));
    }

    internal static void Update(float deltaTime)
    {
        if (!float.IsFinite(deltaTime) || deltaTime <= 0f) return;
        float dt = MathF.Min(deltaTime, .1f);
        VehicleFx.Update(deltaTime);
        DecoyEffects.Update(dt);
        VehicleDestructionEffects.Update(dt);
        VehicleConcussion.Update(dt);
        VehicleImpactAudio.Update();
        VehicleShellVoices.Update(dt);
        VehicleCabinAmbience.Update(dt);

        if (anyFlash)
        {
            bool alive = false;
            for (int i = 0; i < Flashes.Length; i++)
            {
                ref FlashLight slot = ref Flashes[i];
                if (slot.Source == null || slot.Remaining <= 0f) continue;
                slot.Remaining = MathF.Max(0f, slot.Remaining - dt);
                if (slot.Remaining <= 0f) { slot.Source.Enabled = false; continue; }
                alive = true;
                float fade = slot.Duration > 0f ? slot.Remaining / slot.Duration : 0f, inv = 1f - fade;
                byte r = slot.Warm ? slot.BaseR : (byte)(slot.BaseR * (1f - .35f * inv));
                byte g = (byte)(slot.BaseG * (1f - (slot.Warm ? .38f : .15f) * inv));
                byte b = slot.Warm ? (byte)(slot.BaseB * (1f - .68f * inv)) : slot.BaseB;
                byte a = (byte)Math.Clamp((int)MathF.Round(fade * fade * slot.BaseAlpha), 0, 255);
                slot.Source.Range = slot.BaseRange * (.42f + .58f * MathF.Sqrt(fade));
                slot.Source.Color = new Color(r, g, b, a);
                slot.Source.Enabled = true;
            }
            anyFlash = alive;
        }

        if (anyFire)
        {
            bool alive = false;
            float clock = (float)(Timing.TotalTime % 1000.0) * 7.5f;
            for (int i = 0; i < Fires.Length; i++)
            {
                ref FireLight slot = ref Fires[i];
                if (slot.Source == null || (slot.Owner == null && !slot.Source.Enabled)) continue;
                slot.Remaining = slot.Owner is { Removed: false, InWater: false } ? MathF.Max(0f, slot.Remaining - dt) : 0f;
                if (slot.Remaining <= 0f) { slot.Source.Enabled = false; slot.Owner = null; continue; }
                alive = true;
                float ph = clock + slot.Seed;
                float flicker = .86f + .09f * MathF.Sin(ph) + .05f * MathF.Sin(ph * 2.37f + 1.4f);
                float fade = Math.Clamp(slot.Remaining * (1f / .15f), 0f, 1f);
                float heat = Math.Clamp(.5f + (flicker - .86f) * 3.2f, 0f, 1f);
                slot.Source.Range = slot.BaseRange * (.92f + .10f * flicker);
                slot.Source.Color = new Color((byte)255, (byte)(102f + 46f * heat), (byte)(22f + 28f * heat), (byte)Math.Clamp((int)(slot.Alpha * fade * flicker), 0, 145));
                slot.Source.Enabled = true;
            }
            anyFire = alive;
        }
    }

    internal static void SustainFireLight(Item owner, Vector2 position, float strength, byte channel = 0)
    {
        if (owner is not { Removed: false, InWater: false } || VehicleFx.Quality == 0 || !float.IsFinite(position.X + position.Y + strength) || strength <= 0f) return;
        int selected = -1, lru = 0;
        float minRem = float.MaxValue;
        for (int i = 0; i < Fires.Length; i++)
        {
            if (ReferenceEquals(Fires[i].Owner, owner) && Fires[i].Channel == channel) { selected = i; break; }
            if (Fires[i].Owner == null && selected < 0) selected = i;
            if (Fires[i].Remaining < minRem) { minRem = Fires[i].Remaining; lru = i; }
        }
        if (selected < 0) selected = lru;

        ref FireLight slot = ref Fires[selected];
        float baseRange = 170f * strength;
        slot.Owner = owner;
        slot.Channel = channel;
        slot.Remaining = .25f;
        slot.BaseRange = baseRange;
        slot.Seed = (owner.ID * 1.37f + channel * 2.91f) % MathF.Tau;
        slot.Alpha = (byte)Math.Clamp((int)(82f * strength), 0, 130);
        slot.Source ??= new LightSource(position, baseRange, Color.Transparent, null) { CastShadows = false };
        slot.Source.Position = position;
        slot.Source.Range = baseRange;
        slot.Source.Color = new Color(255, 126, 38, (int)slot.Alpha);
        slot.Source.Enabled = true;
        anyFire = true;
    }

    internal static void AddFlash(Vector2 position, float range, Color color, float duration)
    {
        float flashStr = VehicleClientSettings.FlashStrength;
        if (flashStr <= 0f || (VehicleFx.Quality == 0 && duration < .1f) || !float.IsFinite(position.X + position.Y + range + duration) || range <= 0f || duration <= 0f) return;

        int picked = -1, weakest = 0;
        float weakestScore = float.MaxValue;
        for (int i = 0; i < Flashes.Length; i++)
        {
            if (Flashes[i].Remaining <= 0f) { picked = i; break; }
            float score = Flashes[i].Remaining * Flashes[i].BaseRange;
            if (score < weakestScore) { weakestScore = score; weakest = i; }
        }
        if (picked < 0)
        {
            if (duration * range < weakestScore * .5f) return;
            picked = weakest;
        }

        ref FlashLight slot = ref Flashes[picked];
        float scaledRange = range * (flashStr > 1f ? 1f + (flashStr - 1f) * .35f : .72f + .28f * flashStr);
        float baseAlpha = Math.Clamp(color.A * MathF.Min(flashStr, 1.35f), 0f, 255f);
        Color initial = new(color.R, color.G, color.B, (byte)MathF.Round(baseAlpha));

        if (slot.Source == null) slot.Source = new LightSource(position, scaledRange, initial, null) { CastShadows = false };
        else { slot.Source.Position = position; slot.Source.Range = scaledRange; slot.Source.Color = initial; slot.Source.Enabled = true; }

        slot.BaseR = color.R; slot.BaseG = color.G; slot.BaseB = color.B;
        slot.BaseAlpha = baseAlpha;
        slot.BaseRange = scaledRange;
        slot.Duration = duration;
        slot.Remaining = duration;
        slot.Warm = color.R >= color.B;
        anyFlash = true;
    }

    private static Character Nearest(Vector2 position)
    {
        Character best = null;
        float closest = 400f * 400f;
        foreach (Character c in Character.CharacterList)
        {
            if (c is not { Removed: false, IsHuman: true }) continue;
            float d = Vector2.DistanceSquared(c.WorldPosition, position);
            if (d < closest) { closest = d; best = c; }
        }
        return best;
    }

    private static void ApplyCameraShake(Vector2 position, VehicleCosmeticEventKind kind, float strength, byte intensity)
    {
        float shakeSetting = VehicleClientSettings.ShakeStrength;
        if (shakeSetting <= 0f || Character.Controlled is not { IsDead: false } controlled) return;

        float burstStr = kind == VehicleCosmeticEventKind.ShellBurst ? VehicleBurstSignature.Strength(intensity) : 0f;
        float shotScale = kind == VehicleCosmeticEventKind.Shot ? MathF.Min(2f, VehicleShotSignature.Scale(intensity)) : 0f;
        float range = kind switch
        {
            VehicleCosmeticEventKind.Destruction => 11000f,
            VehicleCosmeticEventKind.ShellBurst => 3500f + 7000f * burstStr,
            VehicleCosmeticEventKind.Explosion or VehicleCosmeticEventKind.AmmunitionDetonation => 7000f,
            VehicleCosmeticEventKind.Shot => 3200f + 1400f * shotScale,
            _ => 1800f
        };

        float distSq = Vector2.DistanceSquared(controlled.WorldPosition, position);
        if (distSq >= range * range) return;
        float falloff = VehicleBallistics.ExplosionFalloff(MathF.Sqrt(distSq), range);
        if (falloff <= 0f) return;

        float baseShake = kind switch
        {
            VehicleCosmeticEventKind.Destruction => 46f,
            VehicleCosmeticEventKind.AmmunitionDetonation => 42f,
            VehicleCosmeticEventKind.Explosion => 32f,
            VehicleCosmeticEventKind.Shot => 30f + 14f * shotScale,
            VehicleCosmeticEventKind.ShellBurst => 14f + 24f * burstStr,
            VehicleCosmeticEventKind.Penetration => 18f,
            VehicleCosmeticEventKind.Ram => 12f,
            _ => 6f
        };
        controlled.CameraShake = MathF.Min(50f, MathF.Max(controlled.CameraShake, baseShake * strength * falloff * shakeSetting));
    }

    internal static void ResetRound()
    {
        VehicleCrewFeedback.Reset();
        VehicleDestructionEffects.Reset();
        VehicleConcussion.Reset();
        VehicleFx.Reset();
        DecoyEffects.Reset();
        for (int i = 0; i < Flashes.Length; i++) { Flashes[i].Source?.Remove(); Flashes[i] = default; }
        for (int i = 0; i < Fires.Length; i++) { Fires[i].Source?.Remove(); Fires[i] = default; }
        anyFlash = anyFire = false;
    }

    internal static void Dispose()
    {
        ResetRound();
        VehicleDamageVisual.Dispose();
        VehicleFx.Dispose();
    }
}