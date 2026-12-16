using System;
using System.Buffers;
using System.Collections.Generic;
using Barotrauma;
using FarseerPhysics;
using FarseerPhysics.Dynamics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

internal static class VehicleBlastField
{
    private static readonly Identifier GunshotId = "gunshotwound".ToIdentifier();
    private const float GroundConcentration = 1.7f, GroundReflection = 1.8f;
    private const float FragmentRange = VehicleBlastMath.FragmentRange;
    private static readonly Identifier ConcussionId = "concussion".ToIdentifier();
    private static readonly Func<Fixture, Vector2, Vector2, float, float> passer = OnObstacle;
    private static float transmitted;
    private static Submarine queryFrame;
    private static Item internalCarrier;
    private static readonly HashSet<Body> crossed = new(ReferenceEqualityComparer.Instance);

    private static float OnObstacle(Fixture fixture, Vector2 point, Vector2 normal, float fraction)
    {
        if (fixture == null || fixture.IsSensor || !fixture.Body.Enabled) return 1f;
        object owner = VehicleCollisionPolicy.Owner(fixture.Body.UserData);
        if (internalCarrier != null && ReferenceEquals(owner, internalCarrier)) return 1f;
        Submarine frame = owner switch { Item item => item.Submarine, Structure structure => structure.Submarine, _ => null };
        if (frame != queryFrame) return 1f;
        Vector2 worldPoint = ConvertUnits.ToDisplayUnits(point + (frame?.SimPosition ?? Vector2.Zero));
        float share = ShareThrough(fixture, worldPoint);
        if (share >= 1f) return 1f;
        if (!crossed.Add(fixture.Body)) return 1f;
        transmitted *= share;
        return transmitted < .001f ? 0f : 1f;
    }

    private static float ShareThrough(Fixture fixture, Vector2 worldPoint)
    {
        switch (VehicleCollisionPolicy.Owner(fixture.Body.UserData))
        {
            case Structure structure:
                if (structure.IsPlatform || !structure.HasBody) return 1f;
                int section = structure.FindSectionIndex(worldPoint, world: true, clamp: true);
                if (section >= 0 && structure.SectionBodyDisabled(section)) return 1f;
                return section >= 0 && structure.SectionIsLeaking(section) ? VehicleBlastMath.BreachedWall : VehicleBlastMath.SolidWall;
            case Item item:
                if (item.HasTag(Plugin.VehicleTagId)) return VehicleBlastMath.VehicleHull;
                if (item.GetComponent<Barotrauma.Items.Components.Door>() is { } door)
                    return door.IsBroken || door.OpenState >= 1f ? 1f : VehicleBlastMath.ClosedDoor;
                return (fixture.CollisionCategories & Barotrauma.Physics.CollisionWall) != 0 ? VehicleBlastMath.OtherSolid : 1f;
            case Hull or Submarine or Character or Limb:
                return 1f;
            default:
                return (fixture.CollisionCategories & Barotrauma.Physics.CollisionLevel) != 0 ? VehicleBlastMath.Rock : 1f;
        }
    }

    internal static float Transmission(Vector2 fromDisplay, Vector2 toDisplay, Item interior = null)
    {
        if (GameMain.World == null) return 1f;
        transmitted = 1f; crossed.Clear();
        Vector2 from = ConvertUnits.ToSimUnits(fromDisplay), to = ConvertUnits.ToSimUnits(toDisplay);
        if (Vector2.DistanceSquared(from, to) < 1e-6f) return 1f;
        internalCarrier = interior;
        try
        {
            for (int i = -1; i < Submarine.Loaded.Count && transmitted >= .001f; i++)
            {
                if (i >= 0 && !VehicleFrames.Reaches(i, from, to)) continue;
                queryFrame = i < 0 ? null : Submarine.Loaded[i];
                Vector2 offset = queryFrame?.SimPosition ?? Vector2.Zero;
                GameMain.World.RayCast(passer, from - offset, to - offset);
            }
            return transmitted;
        }
        finally { crossed.Clear(); queryFrame = null; internalCarrier = null; }
    }

    internal static bool Blocked(Vector2 fromDisplay, Vector2 toDisplay) => Transmission(fromDisplay, toDisplay) < VehicleBlastMath.FragmentCover;

    internal const float StandOffDisplay = 12f;

    internal static Vector2 StandOff(Vector2 impactDisplay, Vector2 travel)
    {
        float length = travel.Length();
        return length > 1e-4f ? impactDisplay - travel / length * StandOffDisplay : impactDisplay;
    }

    internal static uint SeedOf(Vector2 position, byte signature)
    {
        uint h = (uint)BitConverter.SingleToInt32Bits(position.X) * 73856093u ^ (uint)BitConverter.SingleToInt32Bits(position.Y) * 19349663u ^ signature * 83492791u;
        h ^= h >> 15; h *= 2246822519u; h ^= h >> 13;
        return h == 0 ? 1u : h;
    }

    internal static float Overpressure(float scaledDistance) => VehicleBlastMath.Overpressure(scaledDistance);
    internal static float ExpectedHits(float pieces, float distanceMetres, float concentration) => VehicleBlastMath.ExpectedHits(pieces, distanceMetres, concentration);

    internal static void Burst(Vector2 centre, float tntKilograms, float casingKilograms, bool surfaceBurst, Character attacker, uint seed,
        Item internalVehicle = null)
    {
        if (GameMain.NetworkMember?.IsClient == true || tntKilograms <= 0 || !float.IsFinite(tntKilograms) || !float.IsFinite(casingKilograms) || casingKilograms < 0f || !float.IsFinite(centre.X) || !float.IsFinite(centre.Y)) return;
        float equivalent = tntKilograms * VehicleBlastMath.TntEquivalence * (surfaceBurst ? GroundReflection : 1f);
        if (!float.IsFinite(equivalent)) return;
        float cube = MathF.Cbrt(equivalent);
        float pieces = MathF.Min(6000f, casingKilograms * 1000f / 8f * .6f);
        float concentration = surfaceBurst ? GroundConcentration : 1f;
        float reachMetres = MathF.Max(cube * 14f, pieces > 0 ? FragmentRange * 1.8f : 0f);
        int count = Character.CharacterList.Count;
        if (count == 0) return;
        Character[] targets = ArrayPool<Character>.Shared.Rent(count);
        try
        {
            Character.CharacterList.CopyTo(targets, 0);
            for (int i = 0; i < count; i++)
            {
                Character character = targets[i];
                if (character == null || character.Removed || character.IsDead) continue;
                Item interior = VostokVehicleRiderComponent.TryGetSeat(character, out Item carrier, out _) &&
                    (ReferenceEquals(carrier, internalVehicle) || InternalBurst(carrier, centre)) ? carrier : null;
                if (VostokVehicleRiderComponent.Enclosed(character) && interior == null) continue;
                Vector2 target = VostokVehicleRiderComponent.Exposed(character) && character.AnimController?.GetLimb(LimbType.Head) is { } head
                    ? head.WorldPosition : character.WorldPosition;
                float metres = Vector2.Distance(centre, target) / 100f;
                if (metres > reachMetres) continue;
                float share = Transmission(centre, target, interior);
                if (share >= .002f) Wave(character, centre, metres, cube, share, attacker);
                if (pieces > 0 && !character.Removed && !character.IsDead) Fragments(character, centre, metres, pieces, concentration, attacker, seed, interior);
            }
        }
        finally { ArrayPool<Character>.Shared.Return(targets, clearArray: true); }
    }

    internal static bool InternalBurst(Item vehicle, Vector2 centre)
    {
        if (vehicle?.body?.FarseerBody is not { Enabled: true } body || !float.IsFinite(centre.X) || !float.IsFinite(centre.Y)) return false;
        Vector2 point = ConvertUnits.ToSimUnits(centre) - (vehicle.Submarine?.SimPosition ?? Vector2.Zero);
        for (int i = 0; i < body.FixtureList.Count; i++)
        {
            Fixture fixture = body.FixtureList[i];
            if (fixture.IsSensor || fixture.UserData is VehicleFixtureRole.Track or VehicleFixtureRole.Gun) continue;
            if (fixture.TestPoint(ref point)) return true;
        }
        return false;
    }

    private static void Wave(Character character, Vector2 centre, float metres, float cube, float share, Character attacker)
    {
        float kilopascals = Overpressure(MathF.Max(.3f, metres) / cube) * share;
        Limb torso = character.AnimController?.GetLimb(LimbType.Torso) ?? character.AnimController?.MainLimb;
        if (torso is not { Removed: false, IsSevered: false, body: not null }) return;
        float concussion = VehicleBlastMath.Concussion(kilopascals);
        if (concussion > .1f && AfflictionPrefab.Prefabs.TryGet(ConcussionId, out AfflictionPrefab concussed))
        {
            float held = character.CharacterHealth.GetAfflictionStrengthByIdentifier(ConcussionId);
            if (concussion > held)
            {
                Limb head = character.AnimController.GetLimb(LimbType.Head);
                if (head is not { Removed: false, IsSevered: false, body: not null }) head = torso;
                character.DamageLimb(head.WorldPosition, head, new[] { concussed.Instantiate(concussion - held) }, 0f, false, Vector2.Zero, attacker);
            }
        }
        if (character.Removed || character.AnimController == null || kilopascals < 12f) return;
        float stun = VehicleBlastMath.Stun(kilopascals);
        if (stun > .15f) character.SetStun(MathF.Max(character.Stun, stun));
        float internalDamage = Math.Clamp((kilopascals - VehicleBlastMath.InjuryPressureKilopascals) * 1.15f, 0f, 320f);
        if (internalDamage > 1f && !torso.Removed && !torso.IsSevered)
            character.DamageLimb(torso.WorldPosition, torso, new[] { AfflictionPrefab.InternalDamage.Instantiate(internalDamage) }, 0f, false, Vector2.Zero, attacker);
        if (character.Removed || character.AnimController == null) return;
        Vector2 away = character.WorldPosition - centre;
        if (away.LengthSquared() < 1f) away = Vector2.UnitY;
        away = Vector2.Normalize(away) + new Vector2(0, .35f);
        float push = Math.Clamp(kilopascals / 14f, 0f, 9f);
        foreach (Limb limb in character.AnimController.Limbs)
            if (limb is { Removed: false, IsSevered: false, body: { PhysEnabled: true } }) limb.body.ApplyLinearImpulse(Vector2.Normalize(away) * push * limb.Mass * .55f);
    }

    private struct FragmentProbe(Character character, Character attacker, Item interior) : IVehicleFragmentProbe
    {
        private readonly Limb[] limbs = character.AnimController?.Limbs ?? Array.Empty<Limb>();
        private readonly AfflictionPrefab wound = AfflictionPrefab.Prefabs.TryGet(GunshotId, out AfflictionPrefab gunshot) ? gunshot : AfflictionPrefab.InternalDamage;
        public int LimbCount => limbs.Length;
        public bool TryGetPoint(int index, out Vector2 position)
        {
            Limb limb = limbs[index];
            position = default;
            if (character.Removed || character.IsDead || limb is not { Removed: false, IsSevered: false, body: not null }) return false;
            position = limb.WorldPosition;
            return true;
        }
        public float Transmission(Vector2 source, Vector2 target) => VehicleBlastField.Transmission(source, target, interior);
        public void Hit(int index, Vector2 direction, float strength)
        {
            Limb limb = limbs[index];
            if (character.Removed || limb is not { Removed: false, IsSevered: false, body: not null }) return;
            character.DamageLimb(limb.WorldPosition, limb,
                new[] { wound.Instantiate(strength), AfflictionPrefab.Bleeding.Instantiate(strength * .3f) },
                .1f, true, direction * .08f, attacker);
        }
    }

    private static void Fragments(Character character, Vector2 centre, float metres, float pieces, float concentration, Character attacker, uint seed, Item interior)
    {
        FragmentProbe probe = new(character, attacker, interior);
        VehicleFragmentField.Trace(centre, metres, pieces, concentration, seed, character.ID, ref probe);
    }
}
