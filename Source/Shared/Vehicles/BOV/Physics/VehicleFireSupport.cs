using System;
using System.Collections.Generic;
using Barotrauma;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Input;
using FarseerPhysics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

internal readonly struct VehicleMissionStatus
{
    internal readonly bool HasSolution, Laid, GunnerPresent;
    internal readonly float ReloadSeconds, Elevation, Pitch;
    internal readonly int RoundsReady;
    internal readonly byte Mode;
    internal VehicleMissionStatus(bool solution, bool laid, float reload, int rounds, byte mode, bool gunner, float elevation, float pitch)
    { HasSolution = solution; Laid = laid; ReloadSeconds = reload; RoundsReady = rounds; Mode = mode; GunnerPresent = gunner; Elevation = elevation; Pitch = pitch; }
}

internal static class VehicleFireSupport
{
    internal static readonly FireMissionBook Book = new();
    internal static readonly VehicleMetBook Met = new();

    internal const float DesignatorRealMetres = 6500f;
    private const float ObserverMinimumGapSeconds = .8f;

    internal static bool Authoritative => GameMain.NetworkMember == null || GameMain.NetworkMember.IsServer;

    private static VehicleMeteoState air = VehicleMeteoState.Standard;
    private static VehicleAir airFlight = VehicleAir.Standard;
    private static double airStamp = double.NegativeInfinity;
    private static string seedSource;
    private static uint seed;
    private static readonly Dictionary<ushort, float> lastLaid = new();
    private static readonly Dictionary<ushort, double> lastCall = new();
    private static readonly HashSet<ushort> driven = new();
    private static readonly HashSet<ushort> stillDriven = new();
    private static double nextHousekeeping;
    private static VehicleLaserQuery laser;

    internal static double RoundSeconds => GameMain.GameSession?.RoundDuration ?? 0;

    internal static VehicleMeteoState Air
    {
        get
        {
            if (WeatherBridge.TryRead(out VehicleMeteoState supplied)) return supplied;
            double now = Timing.TotalTime;
            if (now - airStamp < .2) return air;
            string source = Level.Loaded?.Seed;
            if (!ReferenceEquals(source, seedSource)) { seedSource = source; seed = VehicleMeteo.SeedOf(source); }
            air = VehicleMeteo.At(seed, RoundSeconds);
            airFlight = air.Flight;
            airStamp = now;
            return air;
        }
    }

    internal static VehicleAir AirFlight { get { if (WeatherBridge.TryRead(out VehicleMeteoState supplied)) return supplied.Flight; _ = Air; return airFlight; } }

    internal static void ResetRound()
    {
        Book.Clear(); Met.Clear(); lastLaid.Clear(); lastCall.Clear(); driven.Clear(); stillDriven.Clear();
        airStamp = double.NegativeInfinity; nextHousekeeping = 0;
        VehicleFireSupportChannel.MarkDirty();
    }

    private static bool Throttled(Character who)
    {
        double now = Timing.TotalTime;
        if (lastCall.TryGetValue(who.ID, out double last) && now - last < ObserverMinimumGapSeconds) return true;
        lastCall[who.ID] = now;
        return false;
    }

    internal static FireMission Lase(Character observer, Item designator, Vector2 cursorWorld, float rangeMetres)
    {
        if (!Authoritative || observer is not { IsDead: false, Removed: false } || designator == null || !Finite(cursorWorld) || Throttled(observer)) return null;
        Vector2 origin = EyePosition(observer);
        Vector2 toward = cursorWorld - origin;
        if (toward.LengthSquared() < 25f) return null;
        toward.Normalize();
        laser ??= new VehicleLaserQuery(null, null, hitCharacters: false);
        float rangeSim = ConvertUnits.ToSimUnits(rangeMetres * 100f);
        if (!laser.Measure(ConvertUnits.ToSimUnits(origin), toward, rangeSim, out Vector2 spot, out _)) return null;
        Vector2 target = ConvertUnits.ToDisplayUnits(spot);
        float realKilometres = Vector2.Distance(origin, target) / 100f / VehicleWorldScale.Range / 1000f;
        float accuracy = (1f + 1.2f * realKilometres) * 100f;
        return Create(FireMissionKind.Laser, observer.ID, target, accuracy);
    }

    internal static FireMission Flare(Item flare, ushort thrower)
    {
        if (!Authoritative || flare is not { Removed: false }) return null;
        return Create(FireMissionKind.Flare, thrower, flare.WorldPosition, 300f);
    }

    internal static FireMission MapCall(Character caller, Vector2 worldPoint)
    {
        if (!Authoritative || caller is not { IsDead: false, Removed: false } || !Finite(worldPoint) || Throttled(caller)) return null;
        if (!Crew(caller, out Item vehicle, out _) || VehicleGeometry.For(vehicle).Artillery == null) return null;
        return Create(FireMissionKind.Map, caller.ID, worldPoint, 2500f);
    }

    private static FireMission Create(FireMissionKind kind, ushort observer, Vector2 target, float accuracy)
    {
        FireMission mission = Book.Create(kind, observer, target, accuracy, Timing.TotalTime);
        if (mission != null) VehicleFireSupportChannel.MarkDirty();
        return mission;
    }

    internal static bool Crew(Character who, out Item vehicle, out int seat)
    {
        vehicle = null; seat = -1;
        if (who is not { IsDead: false, Removed: false } || !VostokVehicleRiderComponent.TryGetSeat(who, out vehicle, out seat)) return false;
        VehicleSeatRole role = VehicleGeometry.For(vehicle).Seats[seat].Role;
        return role is VehicleSeatRole.Gunner or VehicleSeatRole.Commander;
    }

    private static bool Battery(Character who, out Item vehicle) =>
        Crew(who, out vehicle, out _) && VehicleGeometry.For(vehicle).Artillery != null;

    internal static bool Accept(Character who, ushort missionId, ushort vehicleId)
    {
        if (!Authoritative || !Battery(who, out Item vehicle) || vehicle.ID != vehicleId) return false;
        bool done = Book.Accept(missionId, vehicleId, Timing.TotalTime);
        if (done) VehicleFireSupportChannel.MarkDirty();
        return done;
    }

    internal static bool Cancel(Character who, ushort missionId)
    {
        FireMission mission = Book.Find(missionId);
        if (!Authoritative || mission == null || !Owns(who, mission)) return false;
        bool done = Book.Cancel(missionId, Timing.TotalTime);
        if (done) VehicleFireSupportChannel.MarkDirty();
        return done;
    }

    internal static bool Release(Character who, ushort missionId)
    {
        FireMission mission = Book.Find(missionId);
        if (!Authoritative || mission == null || !Battery(who, out Item vehicle) || mission.Vehicle != vehicle.ID) return false;
        bool done = Book.Release(mission, Timing.TotalTime);
        if (done) VehicleFireSupportChannel.MarkDirty();
        return done;
    }

    internal static bool Correct(Character who, ushort missionId, Vector2 shift)
    {
        FireMission mission = Book.Find(missionId);
        if (!Authoritative || mission == null || !Owns(who, mission)) return false;
        bool done = Book.Correct(missionId, shift, Timing.TotalTime);
        if (done) VehicleFireSupportChannel.MarkDirty();
        return done;
    }

    internal static bool Rounds(Character who, ushort missionId, int rounds)
    {
        FireMission mission = Book.Find(missionId);
        if (!Authoritative || mission == null || !Owns(who, mission)) return false;
        bool done = Book.SetRounds(missionId, rounds, Timing.TotalTime);
        if (done) VehicleFireSupportChannel.MarkDirty();
        return done;
    }

    internal static bool Auto(Character who, ushort missionId, bool lay, bool fire)
    {
        FireMission mission = Book.Find(missionId);
        if (!Authoritative || mission == null || !Battery(who, out Item vehicle) || mission.Vehicle != vehicle.ID) return false;
        bool done = Book.SetAuto(missionId, lay, fire, Timing.TotalTime);
        if (done) VehicleFireSupportChannel.MarkDirty();
        return done;
    }

    internal static bool TakeMet(Character who)
    {
        if (!Authoritative || !Battery(who, out Item vehicle)) return false;
        Met.Take(vehicle.ID, Air, Timing.TotalTime, (uint)(Timing.TotalTime * 1000) ^ vehicle.ID);
        VehicleFireSupportChannel.MarkDirty();
        return true;
    }

    private static bool Owns(Character who, FireMission mission)
    {
        if (who is not { IsDead: false, Removed: false }) return false;
        if (mission.Observer == who.ID) return true;
        return mission.Vehicle != 0 && Battery(who, out Item vehicle) && vehicle.ID == mission.Vehicle;
    }

    internal static void OnShot(Item vehicle)
    {
        if (!Authoritative || vehicle == null) return;
        Book.RecordShot(vehicle.ID, Timing.TotalTime);
        VehicleFireSupportChannel.MarkDirty();
    }

    internal static void OnImpact(Item launcher, Vector2 impactWorld)
    {
        if (!Authoritative || launcher == null) return;
        Book.RecordImpact(launcher.ID, impactWorld, Timing.TotalTime);
        VehicleFireSupportChannel.MarkDirty();
    }

    internal static void Step(float dt)
    {
        if (!Authoritative || Plugin.VehicleSlotCount == 0 && Book.Missions.Count == 0) return;
        double now = Timing.TotalTime;
        if (now >= nextHousekeeping)
        {
            nextHousekeeping = now + 1;
            uint before = Book.Revision;
            Book.Expire(now);
            Book.Orphan(id => Entity.FindEntityByID(id) is Item { Removed: false }, now);
            if (Book.Revision != before) VehicleFireSupportChannel.MarkDirty();
        }
        stillDriven.Clear();
        foreach (ushort id in driven) stillDriven.Add(id);
        foreach (FireMission mission in Book.Missions)
        {
            if (!mission.Open || mission.Vehicle == 0 || mission.State == FireMissionState.Requested) continue;
            if (Entity.FindEntityByID(mission.Vehicle) is not Item { Removed: false, Condition: > 0 } vehicle ||
                vehicle.GetComponent<VostokVehicleComponent>() is not { TurretDetached: false } tracked)
            { Book.Release(mission, now); VehicleFireSupportChannel.MarkDirty(); continue; }
            driven.Add(vehicle.ID);
            stillDriven.Remove(vehicle.ID);
            VehicleMeteoState assumed = Met.Assumed(vehicle.ID);
            Plugin.SetMissionTarget(vehicle.ID, mission.LaidOn, in assumed);
            if (mission.AutoLay) Traverse(mission, vehicle, tracked);
            if (Plugin.TryGetMissionStatus(vehicle.ID, out VehicleMissionStatus status))
            {
                uint before = Book.Revision;
                Book.SetLaid(vehicle.ID, status.Laid, now);
                if (mission.AutoFire && status.Laid && status.RoundsReady > 0 && status.ReloadSeconds <= 0 && mission.Fired < mission.Rounds &&
                    Plugin.TryFireMission(vehicle.ID)) { }
                if (Book.Revision != before) VehicleFireSupportChannel.MarkDirty();
            }
        }
        foreach (ushort id in stillDriven)
        {
            VehicleMeteoState assumed = VehicleMeteoState.Standard;
            Plugin.SetMissionTarget(id, null, in assumed);
            driven.Remove(id); lastLaid.Remove(id);
        }
    }

    private static void Traverse(FireMission mission, Item vehicle, VostokVehicleComponent tracked)
    {
        VehicleTacticalState tactical = tracked.Tactical;
        if (lastLaid.TryGetValue(vehicle.ID, out float previous) &&
            MathF.Abs(MathHelper.WrapAngle(tactical.TurretTarget - previous)) > .002f)
        {
            Book.SetAuto(mission.Id, false, false, Timing.TotalTime);
            VehicleFireSupportChannel.MarkDirty();
            lastLaid.Remove(vehicle.ID);
            return;
        }
        Vector2 pivot = VehicleGeometry.For(vehicle).Gun.WorldMountPivot(vehicle);
        float worldYaw = mission.LaidOn.X < pivot.X ? 0f : MathF.PI;
        float wanted = MathHelper.WrapAngle(worldYaw - tracked.Steering.Heading);
        if (MathF.Abs(MathHelper.WrapAngle(tactical.TurretTarget - wanted)) > .0005f)
        { tactical.TurretTarget = wanted; tactical.Revision++; }
        lastLaid[vehicle.ID] = tactical.TurretTarget;
    }

    private static Vector2 EyePosition(Character who)
    {
        Limb head = who.AnimController?.GetLimb(LimbType.Head);
        return head?.WorldPosition ?? who.WorldPosition;
    }

    private static bool Finite(Vector2 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && MathF.Abs(v.X) < 1e8f && MathF.Abs(v.Y) < 1e8f;
}
