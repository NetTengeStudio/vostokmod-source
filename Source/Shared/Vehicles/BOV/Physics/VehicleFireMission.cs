using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

internal enum FireMissionKind : byte { Map, Laser, Flare }

internal enum FireMissionState : byte { Requested, Accepted, Laid, Firing, Complete, Cancelled }

internal sealed class FireMission
{
    internal ushort Id, Observer, Vehicle;
    internal FireMissionKind Kind;
    internal FireMissionState State;
    internal Vector2 Target;
    internal Vector2 Correction;
    internal float Accuracy;
    internal byte Rounds, Fired;
    internal bool AutoLay;
    internal bool AutoFire;
    internal Vector2 Error;
    internal Vector2 LastImpact;
    internal bool HasImpact;
    internal double Created, Changed;

    internal Vector2 Aim => Target + Correction;
    internal Vector2 LaidOn => Target + Correction + Error;
    internal bool Open => State is not (FireMissionState.Complete or FireMissionState.Cancelled);

    internal float LastMiss(float directionX) => HasImpact ? (LastImpact.X - Aim.X) * (directionX < 0 ? -1 : 1) : 0;
}

internal sealed class FireMissionBook
{
    internal const int Capacity = 16;
    internal const double RequestLifetime = 900, FinishedLifetime = 45;
    private readonly List<FireMission> missions = new(Capacity);
    private ushort nextId = 1;
    internal uint Revision { get; private set; }
    internal IReadOnlyList<FireMission> Missions => missions;

    internal FireMission Find(ushort id)
    {
        for (int i = 0; i < missions.Count; i++) if (missions[i].Id == id) return missions[i];
        return null;
    }

    internal FireMission ForVehicle(ushort vehicle)
    {
        for (int i = 0; i < missions.Count; i++)
            if (missions[i].Vehicle == vehicle && missions[i].Open && missions[i].State != FireMissionState.Requested) return missions[i];
        return null;
    }

    internal FireMission Create(FireMissionKind kind, ushort observer, Vector2 target, float accuracy, double now)
    {
        if (!Finite(target) || !float.IsFinite(accuracy)) return null;
        if (missions.Count >= Capacity && !Evict(now)) return null;
        foreach (FireMission existing in missions)
            if (existing.Open && existing.Observer == observer && existing.Kind == kind && existing.State == FireMissionState.Requested &&
                Vector2.DistanceSquared(existing.Target, target) < 300f * 300f)
            { existing.Target = target; existing.Accuracy = accuracy; existing.Changed = now; Revision++; return existing; }
        var mission = new FireMission { Id = nextId++, Kind = kind, Observer = observer, Target = target, Accuracy = MathF.Max(0, accuracy),
            State = FireMissionState.Requested, Rounds = 3, Created = now, Changed = now };
        uint noise = (uint)(mission.Id * 2654435761u ^ (uint)(target.X * 7.1f) * 40503u ^ (uint)(target.Y * 3.3f));
        noise ^= noise << 13; noise ^= noise >> 17; noise ^= noise << 5;
        float u = ((noise & 0xffff) + 1) / 65537f, v = ((noise >> 16) + 1) / 65537f;
        mission.Error = new Vector2(MathF.Sqrt(-2 * MathF.Log(u)) * MathF.Cos(MathF.Tau * v) * mission.Accuracy, 0);
        if (nextId == 0) nextId = 1;
        missions.Add(mission);
        Revision++;
        return mission;
    }

    internal bool Accept(ushort id, ushort vehicle, double now)
    {
        FireMission mission = Find(id);
        if (mission == null || !mission.Open || mission.State != FireMissionState.Requested && mission.Vehicle != vehicle) return false;
        FireMission previous = ForVehicle(vehicle);
        if (previous != null && previous != mission) Release(previous, now);
        mission.Vehicle = vehicle; mission.State = FireMissionState.Accepted; mission.Changed = now; mission.Fired = 0; mission.AutoLay = true;
        Revision++;
        return true;
    }

    internal bool Release(FireMission mission, double now)
    {
        if (mission == null || !mission.Open) return false;
        mission.Vehicle = 0; mission.State = FireMissionState.Requested; mission.Changed = now; mission.AutoLay = mission.AutoFire = false; Revision++;
        return true;
    }

    internal bool Cancel(ushort id, double now)
    {
        FireMission mission = Find(id);
        if (mission == null || !mission.Open) return false;
        mission.State = FireMissionState.Cancelled; mission.Changed = now; Revision++;
        return true;
    }

    internal bool Correct(ushort id, Vector2 shift, double now)
    {
        FireMission mission = Find(id);
        if (mission == null || !mission.Open || !Finite(shift)) return false;
        Vector2 total = mission.Correction + shift;
        if (total.Length() > 20000) return false;
        mission.Correction = total; mission.Changed = now;
        if (mission.State is FireMissionState.Laid or FireMissionState.Firing) mission.State = FireMissionState.Accepted;
        mission.HasImpact = false;
        Revision++;
        return true;
    }

    internal bool SetAuto(ushort id, bool lay, bool fire, double now)
    {
        FireMission mission = Find(id);
        if (mission == null || !mission.Open || mission.Vehicle == 0) return false;
        mission.AutoLay = lay; mission.AutoFire = fire && lay; mission.Changed = now; Revision++;
        return true;
    }

    internal bool SetRounds(ushort id, int rounds, double now)
    {
        FireMission mission = Find(id);
        if (mission == null || !mission.Open || rounds is < 1 or > 12) return false;
        mission.Rounds = (byte)rounds; mission.Changed = now; Revision++;
        return true;
    }

    internal void SetLaid(ushort vehicle, bool laid, double now)
    {
        FireMission mission = ForVehicle(vehicle);
        if (mission == null) return;
        FireMissionState wanted = mission.State is FireMissionState.Firing ? FireMissionState.Firing :
            laid ? FireMissionState.Laid : FireMissionState.Accepted;
        if (mission.State == wanted) return;
        mission.State = wanted; mission.Changed = now; Revision++;
    }

    internal void RecordShot(ushort vehicle, double now)
    {
        FireMission mission = ForVehicle(vehicle);
        if (mission == null) return;
        mission.Fired = (byte)Math.Min(255, mission.Fired + 1); mission.State = FireMissionState.Firing; mission.Changed = now;
        if (mission.Fired >= mission.Rounds) { mission.State = FireMissionState.Firing; }
        Revision++;
    }

    internal void RecordImpact(ushort vehicle, Vector2 impact, double now)
    {
        FireMission mission = ForVehicle(vehicle);
        if (mission == null || !Finite(impact)) return;
        mission.LastImpact = impact; mission.HasImpact = true; mission.Changed = now;
        if (mission.Fired >= mission.Rounds) mission.State = FireMissionState.Complete;
        Revision++;
    }

    internal void Expire(double now)
    {
        for (int i = missions.Count - 1; i >= 0; i--)
        {
            FireMission mission = missions[i];
            bool stale = mission.State == FireMissionState.Requested && now - mission.Changed > RequestLifetime ||
                !mission.Open && now - mission.Changed > FinishedLifetime;
            if (!stale) continue;
            missions.RemoveAt(i); Revision++;
        }
    }

    internal void Orphan(Func<ushort, bool> exists, double now)
    {
        foreach (FireMission mission in missions)
            if (mission.Vehicle != 0 && mission.Open && !exists(mission.Vehicle)) Release(mission, now);
    }

    private bool Evict(double now)
    {
        for (int i = 0; i < missions.Count; i++)
            if (!missions[i].Open) { missions.RemoveAt(i); return true; }
        FireMission oldest = null;
        foreach (FireMission mission in missions)
            if (mission.State == FireMissionState.Requested && (oldest == null || mission.Changed < oldest.Changed)) oldest = mission;
        if (oldest == null) return false;
        missions.Remove(oldest); Revision++;
        return true;
    }

    internal void Replace(IEnumerable<FireMission> snapshot, uint revision)
    {
        missions.Clear();
        foreach (FireMission mission in snapshot) if (missions.Count < Capacity) missions.Add(mission);
        Revision = revision;
    }

    internal void Clear() { missions.Clear(); nextId = 1; Revision++; }

    private static bool Finite(Vector2 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && MathF.Abs(v.X) < 1e8f && MathF.Abs(v.Y) < 1e8f;
}

internal sealed class VehicleMetBook
{
    internal readonly struct Message
    {
        internal readonly VehicleMeteoState State;
        internal readonly double Taken;
        internal Message(VehicleMeteoState state, double taken) { State = state; Taken = taken; }
    }
    private readonly Dictionary<ushort, Message> messages = new();
    internal uint Revision { get; private set; }

    internal void Take(ushort vehicle, VehicleMeteoState truth, double now, uint noise)
    {
        float error(int salt) => ((VehicleMeteoHash(noise, salt) & 0xffff) / 32767.5f - 1) * .5f;
        var measured = new VehicleMeteoState(truth.TemperatureC + error(1), truth.PressureHectopascal + error(2) * 2f,
            truth.Wind + new Vector2(error(3) * 1.2f, error(4) * .4f));
        messages[vehicle] = new Message(measured, now);
        Revision++;
    }

    internal void Set(ushort vehicle, VehicleMeteoState state, double taken) { messages[vehicle] = new Message(state, taken); Revision++; }

    internal void Replace(IEnumerable<(ushort Vehicle, VehicleMeteoState State, double Taken)> snapshot)
    {
        messages.Clear();
        foreach (var entry in snapshot) messages[entry.Vehicle] = new Message(entry.State, entry.Taken);
        Revision++;
    }

    internal bool TryGet(ushort vehicle, out Message message) => messages.TryGetValue(vehicle, out message);

    internal VehicleMeteoState Assumed(ushort vehicle) => messages.TryGetValue(vehicle, out Message message) ? message.State : VehicleMeteoState.Standard;

    internal IEnumerable<KeyValuePair<ushort, Message>> All => messages;
    internal void Clear() { messages.Clear(); Revision++; }

    private static uint VehicleMeteoHash(uint seed, int salt)
    {
        uint v = seed * 2654435761u ^ (uint)salt * 0x9e3779b9u;
        v ^= v >> 16; v *= 0x7feb352du; v ^= v >> 15; v *= 0x846ca68bu; v ^= v >> 16;
        return v;
    }
}
