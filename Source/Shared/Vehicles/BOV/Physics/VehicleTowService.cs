using System;
using System.Collections.Generic;
using Barotrauma;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Service;
using FarseerPhysics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

internal static class VehicleTowService
{
    internal struct Tether
    {
        internal Item Cable, A, B;
        internal Vector2 AnchorA, AnchorB;
        internal uint GenerationA, GenerationB;
        internal float Length, Tension;
        internal ushort Worker;
        internal uint CommandSequence;
        internal bool HasCommand;
    }
    internal static Tether[] Tethers = new Tether[16];
    internal static Item InHand(Character character)
    {
        Item left = character?.Inventory?.GetItemInLimbSlot(InvSlotType.LeftHand);
        if (left?.GetComponent<VostokVehicleTowCableComponent>() != null) return left;
        Item right = character?.Inventory?.GetItemInLimbSlot(InvSlotType.RightHand);
        return right?.GetComponent<VostokVehicleTowCableComponent>() != null ? right : null;
    }
    private static bool Deny(Character worker, string reason, string text)
    {
        VehicleServiceTrace.Denied(worker, "TOW", reason, text);
        return false;
    }
    internal static bool Select(Character worker, Item vehicle, Item cable, uint sequence)
    {
        if (GameMain.NetworkMember?.IsClient == true) return false;
        if (worker is not { Removed: false, IsDead: false, AllowInput: true } || vehicle is not { Removed: false, body: { Enabled: true } } ||
            !vehicle.HasTag(Plugin.VehicleTagId) || InHand(worker) != cable || cable.Condition <= 0 ||
            cable.GetComponent<VostokVehicleTowCableComponent>() is not { } spec) return Deny(worker, "unavailable", "Tow cable: unavailable / Трос недоступен");
        if (!worker.CanInteractWith(vehicle)) return Deny(worker, "reach", "Tow cable: too far from the vehicle / Слишком далеко от техники");
        if (VostokVehicleRiderComponent.IsSeated(worker) || VehicleBoardingService.IsBoarding(worker)) return Deny(worker, "seated", "Tow cable: leave the vehicle first / Сначала покиньте технику");
        int slot = -1, empty = -1;
        for (int i = 0; i < Tethers.Length; i++)
        {
            if (Tethers[i].Cable == cable) { slot = i; break; }
            if (Tethers[i].Cable == null && empty < 0) empty = i;
        }
        if (slot < 0) slot = empty;
        if (slot < 0) { slot = Tethers.Length; VehicleStorage.Ensure(ref Tethers, slot + 1); }
        ref Tether tether = ref Tethers[slot];
        if (tether.Cable != null && tether.Worker == worker.ID && tether.HasCommand && unchecked((int)(sequence - tether.CommandSequence)) <= 0) return false;
        if (tether.B != null || tether.A == vehicle)
        {
            if (tether.A != vehicle && tether.B != vehicle) return Deny(worker, "foreign", "Tow cable: already connected to other vehicles / Трос уже подключён к другой технике");
            spec.ClearConnection(); tether = default; return true;
        }
        VehicleGeometry geometry = VehicleGeometry.For(vehicle);
        Vector2 workerLocal = VehicleAccessGeometry.Local(vehicle, worker.WorldPosition);
        if (tether.A == null)
        {
            Vector2 first = new(VehicleTowAnchor.EndX(geometry.FrontExtent, geometry.RearExtent, workerLocal.X), geometry.HullHeight * .35f);
            tether = new Tether { Cable = cable, A = vehicle, AnchorA = first, GenerationA = Plugin.VehicleGeneration(vehicle.ID),
                Worker = worker.ID, CommandSequence = sequence, HasCommand = true };
            return true;
        }
        if (tether.A.Removed || tether.A.body is not { Enabled: true }) { tether = default; return Deny(worker, "lost", "Tow cable: first vehicle is gone / Первая техника потеряна"); }
        if (Connected(tether.A, vehicle)) return Deny(worker, "linked", "Tow cable: vehicles are already linked / Техника уже связана");
        Vector2 a = VehicleAccessGeometry.World(tether.A, tether.AnchorA);
        Vector2 anchor = new(VehicleTowAnchor.EndX(geometry.FrontExtent, geometry.RearExtent, VehicleAccessGeometry.Local(vehicle, a).X), geometry.HullHeight * .35f);
        Vector2 b = VehicleAccessGeometry.World(vehicle, anchor);
        float distance = Vector2.Distance(a, b) / 100;
        if (distance > spec.LengthMetres) return Deny(worker, "length", $"Tow cable: vehicles are {distance:0.0} m apart, the cable is {spec.LengthMetres:0} m / Слишком далеко: {distance:0.0} м при тросе {spec.LengthMetres:0} м");
        if (distance < .01f) return Deny(worker, "same-point", "Tow cable: anchors coincide / Точки крепления совпадают");
        var clearance = new VehicleLaserQuery(tether.A, vehicle);
        if (clearance.Measure(ConvertUnits.ToSimUnits(a), Vector2.Normalize(b - a), distance, out Vector2 obstruction, out _) &&
            Vector2.Distance(ConvertUnits.ToSimUnits(a), obstruction) < distance - .05f)
            return Deny(worker, "obstructed", "Tow cable: something blocks the line between the vehicles / Путь троса перекрыт");
        tether.B = vehicle; tether.AnchorB = anchor; tether.GenerationB = Plugin.VehicleGeneration(vehicle.ID);
        tether.Length = MathF.Min(spec.LengthMetres, MathF.Max(2, distance + .35f)); tether.Worker = worker.ID; tether.CommandSequence = sequence; tether.HasCommand = true;
        spec.SaveConnection(in tether);
        cable.Drop(worker);
        return true;
    }
    private static bool Connected(Item a, Item b)
    {
        int count = 1; ConnectedQueue[0] = a;
        for (int at = 0; at < count; at++)
            for (int i = 0; i < Tethers.Length; i++)
            {
                ref Tether rope = ref Tethers[i];
                Item next = rope.A == ConnectedQueue[at] ? rope.B : rope.B == ConnectedQueue[at] ? rope.A : null;
                if (next == null) continue;
                if (next == b) { Array.Clear(ConnectedQueue); return true; }
                bool duplicate = false; for (int n = 0; n < count; n++) if (ConnectedQueue[n] == next) duplicate = true;
                if (!duplicate)
                { VehicleStorage.Ensure(ref ConnectedQueue, count + 1); ConnectedQueue[count++] = next; }
            }
        Array.Clear(ConnectedQueue); return false;
    }
    private static Item[] ConnectedQueue = new Item[32];

    internal static void Train(Item vehicle, List<Item> vehicles, List<Item> cables)
    {
        vehicles.Add(vehicle);
        for (int at = 0; at < vehicles.Count; at++)
            for (int i = 0; i < Tethers.Length; i++)
            {
                ref Tether rope = ref Tethers[i];
                if (rope.B == null) continue;
                Item next = rope.A == vehicles[at] ? rope.B : rope.B == vehicles[at] ? rope.A : null;
                if (next == null) continue;
                if (!cables.Contains(rope.Cable)) cables.Add(rope.Cable);
                if (!vehicles.Contains(next)) vehicles.Add(next);
            }
    }
    internal static void RestoreConnections()
    {
        if (GameMain.NetworkMember?.IsClient == true) return;
        int slot = 0;
        foreach (Item cable in Item.ItemList)
        {
            if (cable.Removed || cable.GetComponent<VostokVehicleTowCableComponent>() is not { TowAttached: true } spec) continue;
            Item a = null, b = null;
            foreach (MapEntity link in cable.linkedTo)
                if (link is Item vehicle && vehicle.HasTag(Plugin.VehicleTagId))
                { if (a == null) a = vehicle; else if (b == null) b = vehicle; }
            if (a is not { Removed: false, body: { Enabled: true } } || b is not { Removed: false, body: { Enabled: true } } ||
                a == b || cable.Condition <= 0 || spec.TowLength < 2 || spec.TowLength > spec.LengthMetres ||
                Plugin.VehicleGeneration(a.ID) == 0 || Plugin.VehicleGeneration(b.ID) == 0 || Connected(a, b))
            { spec.ClearConnection(); continue; }
            Vector2 from = VehicleAccessGeometry.World(a, spec.TowAnchorA), to = VehicleAccessGeometry.World(b, spec.TowAnchorB);
            if (Vector2.Distance(from, to) / 100 > spec.TowLength * 1.75f) { spec.ClearConnection(); continue; }
            VehicleStorage.Ensure(ref Tethers, slot + 1);
            Tethers[slot++] = new Tether { Cable = cable, A = a, B = b, AnchorA = spec.TowAnchorA, AnchorB = spec.TowAnchorB,
                GenerationA = Plugin.VehicleGeneration(a.ID), GenerationB = Plugin.VehicleGeneration(b.ID), Length = spec.TowLength };
        }
    }
    private static bool Intact(in Tether rope) =>
        rope.Cable is { Removed: false, Condition: > 0 } && rope.A is { Removed: false, body.Enabled: true } &&
        Plugin.VehicleGeneration(rope.A.ID) == rope.GenerationA && (rope.B == null ||
        rope.B is { Removed: false, body.Enabled: true } && Plugin.VehicleGeneration(rope.B.ID) == rope.GenerationB);

    internal static float UnoccupiedBrake(Item vehicle, ref TrackedDriveState drive)
    {
        WheeledDrive.Neutral(ref drive);
        foreach (ref readonly Tether rope in Tethers.AsSpan())
        {
            Item other = rope.A == vehicle ? rope.B : rope.B == vehicle ? rope.A : null;
            if (other == null || rope.B == null || rope.GenerationA == 0 || rope.GenerationB == 0 || !Intact(in rope) ||
                VostokVehicleRiderComponent.Occupant(other, 0) is not { IsIncapacitated: false }) continue;
            Vector2 a = VehicleAccessGeometry.World(rope.A, rope.AnchorA), b = VehicleAccessGeometry.World(rope.B, rope.AnchorB);
            float span = ConvertUnits.ToSimUnits(Vector2.Distance(a, b));
            if (span <= rope.Length * 1.75f && (span > rope.Length ||
                Vector2.Dot(vehicle.body.LinearVelocity, other.body.LinearVelocity) > .01f)) return 0;
        }
        return 1;
    }

    internal static void Step(float dt)
    {
        if (GameMain.NetworkMember?.IsClient == true || Screen.Selected is not GameScreen ||
            GameMain.GameSession?.GameMode?.Paused == true || !float.IsFinite(dt) || dt <= 0) return;
        dt = MathF.Min(dt, .05f);
        for (int i = 0; i < Tethers.Length; i++)
        {
            ref Tether rope = ref Tethers[i];
            if (rope.Cable == null) continue;
            if (!Intact(in rope)) { Clear(ref rope); continue; }
            if (rope.B == null) continue;
            Vector2 worldA = VehicleAccessGeometry.World(rope.A, rope.AnchorA), worldB = VehicleAccessGeometry.World(rope.B, rope.AnchorB);
            Vector2 delta = ConvertUnits.ToSimUnits(worldB - worldA);
            float distance = delta.Length(); if (distance <= rope.Length || distance < .001f) { rope.Tension = 0; continue; }
            Vector2 direction = delta / distance;
            var a = rope.A.body.FarseerBody; var b = rope.B.body.FarseerBody;
            Vector2 pa = ConvertUnits.ToSimUnits(worldA) - (rope.A.Submarine?.SimPosition ?? Vector2.Zero);
            Vector2 pb = ConvertUnits.ToSimUnits(worldB) - (rope.B.Submarine?.SimPosition ?? Vector2.Zero);
            Vector2 velocity = b.GetLinearVelocityFromWorldPoint(pb) + (rope.B.Submarine?.Velocity ?? Vector2.Zero) -
                a.GetLinearVelocityFromWorldPoint(pa) - (rope.A.Submarine?.Velocity ?? Vector2.Zero);
            var spec = rope.Cable.GetComponent<VostokVehicleTowCableComponent>();
            float tension = MathF.Max(0, spec.Stiffness * (distance - rope.Length) + spec.Damping * Vector2.Dot(velocity, direction));
            rope.Tension = Math.Clamp(tension / spec.BreakingForce, 0, 1);
            if (!float.IsFinite(tension) || distance > rope.Length * 1.75f) { rope.Cable.Condition = 0; Clear(ref rope); continue; }
            if (tension > spec.BreakingForce) rope.Cable.Condition = MathF.Max(0, rope.Cable.Condition - (tension / spec.BreakingForce - 1) * dt * 100);
            if (rope.Cable.Condition <= 0) { Clear(ref rope); continue; }
            float inverseMass = 1 / MathF.Max(a.Mass, 1) + 1 / MathF.Max(b.Mass, 1);
            float impulse = MathF.Min(MathF.Min(tension, spec.BreakingForce) * dt,
                MathF.Max(0, Vector2.Dot(velocity, direction) + (distance - rope.Length) / dt) / inverseMass);
            a.ApplyLinearImpulse(direction * impulse, pa); b.ApplyLinearImpulse(-direction * impulse, pb);
        }
    }
    internal static void Remove(ushort id)
    { for (int i = 0; i < Tethers.Length; i++) if (Tethers[i].A?.ID == id || Tethers[i].B?.ID == id || Tethers[i].Cable?.ID == id) Clear(ref Tethers[i]); }
    private static void Clear(ref Tether tether)
    {
        if (GameMain.NetworkMember?.IsClient != true) tether.Cable?.GetComponent<VostokVehicleTowCableComponent>()?.ClearConnection();
        tether = default;
    }
    internal static void Reset() { Array.Clear(Tethers); Array.Clear(ConnectedQueue); }
}
