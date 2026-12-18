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
    internal enum TetherTargetKind : byte { Carried = 0, Vehicle = 1, Item = 2, StaticWorld = 3 }

    internal const float BuiltInMaxLength = 20f, BuiltInMinLength = 2.0f;
    private const float BuiltInStiffness = 220000f, BuiltInDamping = 26000f, BuiltInBreakingForce = 280000f;
    private const float BuiltInWinchPullForce = 118000f, BuiltInReelSpeed = 1.65f, BuiltInPayOutSpeed = 2.25f;

    internal struct Tether
    {
        internal Item Cable, A, B;
        internal Vector2 AnchorA, AnchorB;
        internal uint GenerationA, GenerationB;
        internal float Length, MaxLength, Tension, BreakDamage;
        internal ushort Worker;
        internal uint CommandSequence;
        internal bool HasCommand, BuiltIn;
        internal TetherTargetKind TargetKind;
        internal sbyte WinchDrive;
        internal ushort WinchOperator;
        internal double WinchLeaseUntil;
    }
    internal static Tether[] Tethers = new Tether[16];
    internal static bool HasBuiltInWinch(Item vehicle)
    {
        if (vehicle == null) return false;
        for (int i = 0; i < Tethers.Length; i++)
            if (Tethers[i].BuiltIn && Tethers[i].A == vehicle) return true;
        return false;
    }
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
            if (!Tethers[i].BuiltIn && Tethers[i].Cable == cable) { slot = i; break; }
            if (Tethers[i].Cable == null && !Tethers[i].BuiltIn && empty < 0) empty = i;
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
                MaxLength = spec.LengthMetres, TargetKind = TetherTargetKind.Carried,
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
        tether.TargetKind = TetherTargetKind.Vehicle; tether.MaxLength = spec.LengthMetres;
        tether.Length = MathF.Min(spec.LengthMetres, MathF.Max(2, distance + .35f)); tether.Worker = worker.ID; tether.CommandSequence = sequence; tether.HasCommand = true;
        spec.SaveConnection(in tether);
        cable.Drop(worker);
        return true;
    }

    internal static bool ToggleWinch(Character driver, Item vehicle, Vector2 aimWorldDisplay, uint sequence)
    {
        if (GameMain.NetworkMember?.IsClient == true) return false;
        if (driver is not { Removed: false, IsDead: false, AllowInput: true } || vehicle is not { Removed: false, body: { Enabled: true } } ||
            vehicle.GetComponent<VostokVehicleComponent>() is not { Spec.Wheeled: not null } ||
            VostokVehicleRiderComponent.Occupant(vehicle, 0) != driver)
            return false;

        int existing = -1, empty = -1;
        for (int i = 0; i < Tethers.Length; i++)
        {
            if (Tethers[i].BuiltIn && Tethers[i].A == vehicle) { existing = i; break; }
            if (Tethers[i].Cable == null && !Tethers[i].BuiltIn && empty < 0) empty = i;
        }
        if (existing >= 0)
        {
            if (Tethers[existing].Worker == driver.ID && Tethers[existing].HasCommand && unchecked((int)(sequence - Tethers[existing].CommandSequence)) <= 0)
                return false;
            Clear(ref Tethers[existing]);
            return true;
        }

        VehicleGeometry geometry = VehicleGeometry.For(vehicle);
        Vector2 localAim = VehicleAccessGeometry.Local(vehicle, aimWorldDisplay);
        bool frontHook = localAim.X < (geometry.FrontExtent + geometry.RearExtent) * 0.5f;
        Vector2 anchorA = new(frontHook ? geometry.FrontExtent + 18f : geometry.RearExtent - 18f, geometry.HullHeight * 0.16f);
        Vector2 worldA = VehicleAccessGeometry.World(vehicle, anchorA);
        Vector2 toAim = aimWorldDisplay - worldA;
        float aimDist = toAim.Length();
        Vector2 aimDir = aimDist > 1f
            ? toAim / aimDist
            : new Vector2(frontHook ? -vehicle.body.Dir : vehicle.body.Dir, -0.05f);
        aimDir = Vector2.Normalize(aimDir);

        // 1. Prefer another vehicle near the aim point within winch range.
        Item bestVehicle = null;
        float bestVehicleScore = float.MaxValue;
        Vector2 bestVehicleAnchor = default;
        foreach (Item candidate in Item.ItemList)
        {
            if (candidate == vehicle || candidate.Removed || candidate.body is not { Enabled: true } || !candidate.HasTag(Plugin.VehicleTagId)) continue;
            if (Connected(vehicle, candidate)) continue;
            VehicleGeometry otherGeo = VehicleGeometry.For(candidate);
            Vector2 otherAnchor = new(VehicleTowAnchor.EndX(otherGeo.FrontExtent, otherGeo.RearExtent, VehicleAccessGeometry.Local(candidate, worldA).X), otherGeo.HullHeight * 0.28f);
            Vector2 otherWorld = VehicleAccessGeometry.World(candidate, otherAnchor);
            float distM = Vector2.Distance(worldA, otherWorld) * 0.01f;
            if (distM < BuiltInMinLength * 0.6f || distM > BuiltInMaxLength) continue;
            float cursorDistM = Vector2.Distance(aimWorldDisplay, otherWorld) * 0.01f;
            float centerCursorDistM = Vector2.Distance(aimWorldDisplay, candidate.WorldPosition) * 0.01f;
            float hitCursor = MathF.Min(cursorDistM, centerCursorDistM);
            if (hitCursor > 4.5f) continue;
            if (hitCursor < bestVehicleScore)
            {
                bestVehicleScore = hitCursor;
                bestVehicle = candidate;
                bestVehicleAnchor = otherAnchor;
            }
        }

        TetherTargetKind kind = TetherTargetKind.Carried;
        Item targetItem = null;
        Vector2 anchorB = default;
        float attachDistM = 0f;

        if (bestVehicle != null)
        {
            Vector2 worldB = VehicleAccessGeometry.World(bestVehicle, bestVehicleAnchor);
            attachDistM = Vector2.Distance(worldA, worldB) * 0.01f;
            kind = TetherTargetKind.Vehicle;
            targetItem = bestVehicle;
            anchorB = bestVehicleAnchor;
        }
        else
        {
            // 2. Check heavy dynamic cargo / objects near cursor.
            Item bestCargo = null;
            float bestCargoScore = float.MaxValue;
            foreach (Item candidate in Item.ItemList)
            {
                if (candidate == vehicle || candidate.Removed || candidate.ParentInventory != null || candidate.body is not { Enabled: true } cb) continue;
                if (cb.FarseerBody == null || cb.FarseerBody.BodyType != FarseerPhysics.BodyType.Dynamic || cb.FarseerBody.Mass < 6f) continue;
                float distM = Vector2.Distance(worldA, candidate.WorldPosition) * 0.01f;
                if (distM < 1.2f || distM > BuiltInMaxLength) continue;
                float cursorM = Vector2.Distance(aimWorldDisplay, candidate.WorldPosition) * 0.01f;
                if (cursorM > 3.2f) continue;
                if (cursorM < bestCargoScore) { bestCargoScore = cursorM; bestCargo = candidate; }
            }

            if (bestCargo != null)
            {
                attachDistM = Vector2.Distance(worldA, bestCargo.WorldPosition) * 0.01f;
                kind = TetherTargetKind.Item;
                targetItem = bestCargo;
                anchorB = Vector2.Zero;
            }
            else
            {
                // 3. Raycast solid terrain / wall / rock anchor for self-winching.
                var query = new VehicleLaserQuery(vehicle);
                Vector2 originSim = ConvertUnits.ToSimUnits(worldA);
                bool hit = TryFindStaticAnchor(query, originSim, aimDir, out Vector2 hitSim, out attachDistM);
                if (!hit)
                {
                    // Gentle fallback fan along hook axis so pressing G in deep snow easily anchors ahead.
                    float rot = vehicle.body.Rotation;
                    Vector2 hookAxis = new((frontHook ? -1f : 1f) * vehicle.body.Dir * MathF.Cos(rot),
                                           (frontHook ? -1f : 1f) * vehicle.body.Dir * MathF.Sin(rot));
                    float[] angles = [0f, -0.18f, 0.18f, -0.35f, 0.35f];
                    for (int a = 0; a < angles.Length && !hit; a++)
                    {
                        (float s, float c) = MathF.SinCos(angles[a]);
                        Vector2 dir = new(hookAxis.X * c - hookAxis.Y * s, hookAxis.X * s + hookAxis.Y * c);
                        hit = TryFindStaticAnchor(query, originSim, dir, out hitSim, out attachDistM);
                    }
                }
                if (!hit) return Deny(driver, "winch-no-anchor", "Winch: no anchor point in range (20 m) / Лебёдка: нет опоры в радиусе 20 м");
                kind = TetherTargetKind.StaticWorld;
                anchorB = ConvertUnits.ToDisplayUnits(hitSim);
            }
        }

        int slot = empty >= 0 ? empty : Tethers.Length;
        VehicleStorage.Ensure(ref Tethers, slot + 1);
        Tethers[slot] = new Tether
        {
            BuiltIn = true,
            TargetKind = kind,
            A = vehicle,
            B = targetItem,
            AnchorA = anchorA,
            AnchorB = anchorB,
            GenerationA = Plugin.VehicleGeneration(vehicle.ID),
            GenerationB = kind == TetherTargetKind.Vehicle && targetItem != null ? Plugin.VehicleGeneration(targetItem.ID) : 0u,
            Length = Math.Clamp(attachDistM + 0.20f, BuiltInMinLength, BuiltInMaxLength),
            MaxLength = BuiltInMaxLength,
            Worker = driver.ID,
            CommandSequence = sequence,
            HasCommand = true
        };
        return true;
    }

    private static bool TryFindStaticAnchor(VehicleLaserQuery query, Vector2 originSim, Vector2 dir, out Vector2 hitSim, out float distM)
    {
        hitSim = default; distM = 0f;
        if (!query.Measure(originSim, dir, BuiltInMaxLength, out Vector2 pt, out _)) return false;
        float d = Vector2.Distance(originSim, pt);
        if (d < 1.5f || d > BuiltInMaxLength) return false;
        hitSim = pt;
        distM = d;
        return true;
    }

    internal static void SetWinchDrive(Character driver, Item vehicle, sbyte drive)
    {
        if (GameMain.NetworkMember?.IsClient == true || driver == null || vehicle == null) return;
        if (VostokVehicleRiderComponent.Occupant(vehicle, 0) != driver ||
            driver is not { CanInteract: true, IsRagdolled: false } || vehicle.Condition <= 0) return;
        sbyte clamped = (sbyte)Math.Clamp((int)drive, -1, 1);
        for (int i = 0; i < Tethers.Length; i++)
        {
            if (Tethers[i].BuiltIn && Tethers[i].A == vehicle)
            {
                Tethers[i].WinchOperator = driver.ID;
                Tethers[i].WinchDrive = clamped;
                Tethers[i].WinchLeaseUntil = clamped != 0 ? Timing.TotalTime + 0.35 : 0;
                return;
            }
        }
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
                GenerationA = Plugin.VehicleGeneration(a.ID), GenerationB = Plugin.VehicleGeneration(b.ID), Length = spec.TowLength,
                MaxLength = spec.LengthMetres, TargetKind = TetherTargetKind.Vehicle };
        }
    }
    private static bool Intact(in Tether rope)
    {
        if (rope.A is not { Removed: false, body.Enabled: true } || Plugin.VehicleGeneration(rope.A.ID) != rope.GenerationA) return false;
        if (!rope.BuiltIn && rope.Cable is not { Removed: false, Condition: > 0 }) return false;
        return rope.TargetKind switch
        {
            TetherTargetKind.Carried => !rope.BuiltIn,
            TetherTargetKind.Vehicle => rope.B is { Removed: false, body.Enabled: true } && Plugin.VehicleGeneration(rope.B.ID) == rope.GenerationB,
            TetherTargetKind.Item => rope.B is { Removed: false, ParentInventory: null, body.Enabled: true },
            TetherTargetKind.StaticWorld => float.IsFinite(rope.AnchorB.X + rope.AnchorB.Y),
            _ => false
        };
    }

    internal static float UnoccupiedBrake(Item vehicle, ref TrackedDriveState drive)
    {
        WheeledDrive.Neutral(ref drive);
        foreach (ref readonly Tether rope in Tethers.AsSpan())
        {
            if (rope.TargetKind != TetherTargetKind.Vehicle) continue;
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
        double now = Timing.TotalTime;
        for (int i = 0; i < Tethers.Length; i++)
        {
            ref Tether rope = ref Tethers[i];
            if (rope.Cable == null && !rope.BuiltIn) continue;
            if (!Intact(in rope)) { Clear(ref rope); continue; }
            if (rope.TargetKind == TetherTargetKind.Carried) continue;

            Vector2 worldA = VehicleAccessGeometry.World(rope.A, rope.AnchorA);
            Vector2 worldB = rope.TargetKind switch
            {
                TetherTargetKind.Vehicle => VehicleAccessGeometry.World(rope.B, rope.AnchorB),
                TetherTargetKind.Item => rope.B.WorldPosition,
                _ => rope.AnchorB
            };
            Vector2 delta = ConvertUnits.ToSimUnits(worldB - worldA);
            float distance = delta.Length();

            if (rope.BuiltIn)
            {
                if (rope.WinchDrive != 0 && (now > rope.WinchLeaseUntil || rope.A.Condition <= 0 ||
                    VostokVehicleRiderComponent.Occupant(rope.A, 0) is not { CanInteract: true, IsRagdolled: false } driver ||
                    driver.ID != rope.WinchOperator))
                    rope.WinchDrive = 0;
                if (rope.WinchDrive > 0)
                {
                    bool engineRunning = rope.A.GetComponent<VostokVehicleComponent>()?.Ignition.State == VehicleIgnitionState.Running;
                    float pullCap = engineRunning ? BuiltInWinchPullForce : BuiltInWinchPullForce * 0.55f;
                    float loadRatio = Math.Clamp(rope.Tension * (BuiltInBreakingForce / pullCap), 0f, 1f);
                    float reelRate = BuiltInReelSpeed * MathF.Max(0f, 1f - loadRatio * 0.90f);
                    float maxLen = MathF.Min(rope.Length, distance + 0.14f);
                    rope.Length = MathF.Max(BuiltInMinLength, maxLen - reelRate * dt);
                }
                else if (rope.WinchDrive < 0)
                {
                    rope.Length = MathF.Min(rope.MaxLength, rope.Length + BuiltInPayOutSpeed * dt);
                }
            }

            if (distance <= rope.Length || distance < .001f)
            {
                rope.Tension = 0;
                rope.BreakDamage = MathF.Max(0f, rope.BreakDamage - dt * 0.4f);
                continue;
            }

            Vector2 direction = delta / distance;
            var a = rope.A.body.FarseerBody;
            Vector2 pa = ConvertUnits.ToSimUnits(worldA) - (rope.A.Submarine?.SimPosition ?? Vector2.Zero);
            Vector2 velA = a.GetLinearVelocityFromWorldPoint(pa) + (rope.A.Submarine?.Velocity ?? Vector2.Zero);

            bool dynamicB = rope.TargetKind is TetherTargetKind.Vehicle or TetherTargetKind.Item && rope.B?.body?.FarseerBody is { BodyType: FarseerPhysics.BodyType.Dynamic };
            FarseerPhysics.Dynamics.Body b = dynamicB ? rope.B.body.FarseerBody : null;
            Vector2 pb = dynamicB ? ConvertUnits.ToSimUnits(worldB) - (rope.B.Submarine?.SimPosition ?? Vector2.Zero) : Vector2.Zero;
            Vector2 velB = dynamicB ? b.GetLinearVelocityFromWorldPoint(pb) + (rope.B.Submarine?.Velocity ?? Vector2.Zero) : Vector2.Zero;

            Vector2 velocity = velB - velA;
            float stiffness, damping, breakingForce;
            VostokVehicleTowCableComponent spec = rope.BuiltIn ? null : rope.Cable.GetComponent<VostokVehicleTowCableComponent>();
            if (rope.BuiltIn)
            {
                stiffness = BuiltInStiffness; damping = BuiltInDamping; breakingForce = BuiltInBreakingForce;
            }
            else
            {
                stiffness = spec.Stiffness; damping = spec.Damping; breakingForce = spec.BreakingForce;
            }

            float stretch = distance - rope.Length;
            float relVel = Vector2.Dot(velocity, direction);
            float tension = MathF.Max(0, stiffness * stretch + damping * relVel);
            rope.Tension = Math.Clamp(tension / breakingForce, 0, 1);

            float snapLimit = rope.BuiltIn ? rope.MaxLength * 1.45f : rope.Length * 1.75f;
            if (!float.IsFinite(tension) || distance > snapLimit)
            {
                if (!rope.BuiltIn) rope.Cable.Condition = 0;
                Clear(ref rope);
                continue;
            }
            if (tension > breakingForce)
            {
                float over = (tension / breakingForce - 1f) * dt;
                if (rope.BuiltIn)
                {
                    rope.BreakDamage += over * 1.25f;
                    if (rope.BreakDamage >= 1f) { Clear(ref rope); continue; }
                }
                else
                {
                    rope.Cable.Condition = MathF.Max(0, rope.Cable.Condition - over * 100f);
                    if (rope.Cable.Condition <= 0) { Clear(ref rope); continue; }
                }
            }

            // Effective inverse mass including hook lever arm (applies honest pitch torque to suspension).
            Vector2 ra = pa - a.WorldCenter;
            float rCrossA = ra.X * direction.Y - ra.Y * direction.X;
            float invEff = 1f / MathF.Max(a.Mass, 1f) + (a.Inertia > 1f ? rCrossA * rCrossA / a.Inertia : 0f);
            if (dynamicB)
            {
                Vector2 rb = pb - b.WorldCenter;
                float rCrossB = rb.X * direction.Y - rb.Y * direction.X;
                invEff += 1f / MathF.Max(b.Mass, 1f) + (b.Inertia > 1f ? rCrossB * rCrossB / b.Inertia : 0f);
            }
            float impulse = MathF.Min(MathF.Min(tension, breakingForce) * dt,
                MathF.Max(0, relVel + stretch / dt) / MathF.Max(1e-5f, invEff));
            if (impulse > 0f)
            {
                a.Awake = true;
                a.ApplyLinearImpulse(direction * impulse, pa);
                if (dynamicB)
                {
                    b.Awake = true;
                    b.ApplyLinearImpulse(-direction * impulse, pb);
                }
            }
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
