using Vostok.Core;
using System;
using System.Collections.Generic;
using Barotrauma;
using Barotrauma.Networking;
using Vostok.Vehicles.Physics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Input;

internal static class VehicleFireSupportChannel
{
    private const string StateId = "vostok.vehicles.firesupport.state.v1", CommandId = "vostok.vehicles.firesupport.command.v1";
    private const int MissionBits = 8 * 50, MetBits = 8 * 22;
    private static bool active;
#if SERVER
    private static bool dirty = true;
    private static double nextSend;
#endif
    private static uint sequence;

    internal enum Command : byte { MapCall = 1, Accept, Cancel, Correct, Rounds, Auto, Met, Release, Last = Release }

    internal static void MarkDirty()
    {
#if SERVER
        dirty = true;
#endif
    }

    internal static void Initialize()
    {
        active = true; sequence = 0;
#if SERVER
        dirty = true;
        VostokNet.ReceiveFrame(CommandId, ReceiveCommand);
#else
        VostokNet.ReceiveFrame(StateId, ReceiveState);
#endif
    }

    internal static void Dispose() { active = false; ResetConnection(); }

    internal static void ResetConnection()
    {
        sequence = 0;
#if SERVER
        dirty = true; nextSend = 0;
#endif
        VehicleFireSupport.Book.Clear(); VehicleFireSupport.Met.Clear();
    }

#if SERVER
    internal static void Update()
    {
        if (!active || GameMain.Server == null) return;
        double now = Timing.TotalTime;
        if (!dirty && now < nextSend) return;
        dirty = false; nextSend = now + 3;
        uint tick = ++sequence;
        foreach (Client client in GameMain.Server.ConnectedClients)
        {
            if (client.Connection == null || !VehicleConfigChannel.IsVerified(client)) continue;
            IWriteMessage message = VostokNet.StartFrame();
            Write(message, tick, now);
            VostokNet.SendFrame(StateId, message, client.Connection);
        }
    }

    private static void Write(IWriteMessage message, uint tick, double now)
    {
        IReadOnlyList<FireMission> missions = VehicleFireSupport.Book.Missions;
        int count = Math.Min(FireMissionBook.Capacity, missions.Count);
        message.WriteUInt32(tick); message.WriteByte((byte)count);
        for (int i = 0; i < count; i++)
        {
            FireMission m = missions[i];
            message.WriteUInt16(m.Id); message.WriteByte((byte)((byte)m.Kind | (byte)m.State << 2));
            message.WriteByte((byte)((m.AutoLay ? 1 : 0) | (m.AutoFire ? 2 : 0) | (m.HasImpact ? 4 : 0)));
            message.WriteUInt16(m.Vehicle); message.WriteUInt16(m.Observer);
            message.WriteSingle(m.Target.X); message.WriteSingle(m.Target.Y); message.WriteSingle(m.Correction.X); message.WriteSingle(m.Correction.Y);
            message.WriteSingle(m.Accuracy); message.WriteByte(m.Rounds); message.WriteByte(m.Fired);
            message.WriteSingle(m.LastImpact.X); message.WriteSingle(m.LastImpact.Y);
            message.WriteSingle((float)Math.Max(0, now - m.Created)); message.WriteSingle((float)Math.Max(0, now - m.Changed));
            message.WriteUInt16(0); message.WriteUInt16(0);
        }
        var met = new List<KeyValuePair<ushort, VehicleMetBook.Message>>(VehicleFireSupport.Met.All);
        int metCount = Math.Min(24, met.Count);
        message.WriteByte((byte)metCount);
        for (int i = 0; i < metCount; i++)
        {
            VehicleMetBook.Message m = met[i].Value;
            message.WriteUInt16(met[i].Key);
            message.WriteSingle(m.State.TemperatureC); message.WriteSingle(m.State.PressureHectopascal);
            message.WriteSingle(m.State.Wind.X); message.WriteSingle(m.State.Wind.Y);
            message.WriteSingle((float)Math.Max(0, now - m.Taken));
        }
    }

    private static void ReceiveCommand(IReadMessage message, Client client)
    {
        if (!active || !VehicleConfigChannel.IsVerified(client) || client.Character is not { IsDead: false } who || message.BitPosition < 0 ||
            message.LengthBits - message.BitPosition < 8) return;
        Command command = (Command)message.ReadByte();
        int remaining = message.LengthBits - message.BitPosition;
        switch (command)
        {
            case Command.MapCall when remaining == 64:
                VehicleFireSupport.MapCall(who, new Vector2(message.ReadSingle(), message.ReadSingle())); break;
            case Command.Accept when remaining == 32:
                VehicleFireSupport.Accept(who, message.ReadUInt16(), message.ReadUInt16()); break;
            case Command.Cancel when remaining == 16:
                VehicleFireSupport.Cancel(who, message.ReadUInt16()); break;
            case Command.Release when remaining == 16:
                VehicleFireSupport.Release(who, message.ReadUInt16()); break;
            case Command.Correct when remaining == 80:
                VehicleFireSupport.Correct(who, message.ReadUInt16(), new Vector2(message.ReadSingle(), message.ReadSingle())); break;
            case Command.Rounds when remaining == 24:
                VehicleFireSupport.Rounds(who, message.ReadUInt16(), message.ReadByte()); break;
            case Command.Auto when remaining == 24:
                {
                    ushort id = message.ReadUInt16(); byte flags = message.ReadByte();
                    VehicleFireSupport.Auto(who, id, (flags & 1) != 0, (flags & 2) != 0);
                    break;
                }
            case Command.Met when remaining == 0:
                VehicleFireSupport.TakeMet(who); break;
        }
    }
#else
    internal static void Update() { }

    internal static event Action<FireMission> CallReceived;

    private static void ReceiveState(IReadMessage message)
    {
        if (!active || !VehicleConfigChannel.IsReady || message.BitPosition < 0 || message.LengthBits - message.BitPosition < 40) return;
        uint tick = message.ReadUInt32(); int count = message.ReadByte();
        if (count > FireMissionBook.Capacity || message.LengthBits - message.BitPosition < count * MissionBits + 8 || unchecked((int)(tick - sequence)) <= 0) return;
        double now = Timing.TotalTime;
        var received = new List<FireMission>(count);
        for (int i = 0; i < count; i++)
        {
            ushort id = message.ReadUInt16(); byte kindState = message.ReadByte(), flags = message.ReadByte();
            ushort vehicle = message.ReadUInt16(), observer = message.ReadUInt16();
            float tx = message.ReadSingle(), ty = message.ReadSingle(), cx = message.ReadSingle(), cy = message.ReadSingle(), accuracy = message.ReadSingle();
            byte rounds = message.ReadByte(), fired = message.ReadByte();
            float ix = message.ReadSingle(), iy = message.ReadSingle(), createdAge = message.ReadSingle(), changedAge = message.ReadSingle();
            message.ReadUInt16(); message.ReadUInt16();
            int kind = kindState & 3, state = kindState >> 2;
            if (id == 0 || kind > (int)FireMissionKind.Flare || state > (int)FireMissionState.Cancelled || rounds is < 1 or > 12 ||
                !Finite(tx, ty, cx, cy, ix, iy, accuracy, createdAge, changedAge)) return;
            received.Add(new FireMission { Id = id, Kind = (FireMissionKind)kind, State = (FireMissionState)state, Vehicle = vehicle, Observer = observer,
                Target = new Vector2(tx, ty), Correction = new Vector2(cx, cy), Accuracy = accuracy, Rounds = rounds, Fired = fired,
                AutoLay = (flags & 1) != 0, AutoFire = (flags & 2) != 0, HasImpact = (flags & 4) != 0, LastImpact = new Vector2(ix, iy),
                Created = now - createdAge, Changed = now - changedAge });
        }
        int metCount = message.ReadByte();
        if (metCount > 24 || message.LengthBits - message.BitPosition != metCount * MetBits) return;
        var met = new List<(ushort, VehicleMeteoState, double)>(metCount);
        for (int i = 0; i < metCount; i++)
        {
            ushort vehicle = message.ReadUInt16();
            float temperature = message.ReadSingle(), pressure = message.ReadSingle(), wx = message.ReadSingle(), wy = message.ReadSingle(), age = message.ReadSingle();
            if (!Finite(temperature, pressure, wx, wy, age, 0, 0, 0, 0) || pressure is < 700 or > 1200) return;
            met.Add((vehicle, new VehicleMeteoState(temperature, pressure, new Vector2(wx, wy)), now - age));
        }
        sequence = tick;
        var known = new HashSet<ushort>();
        foreach (FireMission existing in VehicleFireSupport.Book.Missions) known.Add(existing.Id);
        VehicleFireSupport.Book.Replace(received, tick);
        VehicleFireSupport.Met.Replace(met);
        foreach (FireMission mission in received) if (!known.Contains(mission.Id) && mission.State == FireMissionState.Requested) CallReceived?.Invoke(mission);
    }

    private static bool Finite(params float[] values)
    {
        foreach (float v in values) if (!float.IsFinite(v) || MathF.Abs(v) > 1e8f) return false;
        return true;
    }

    private static bool CanSend => active && VehicleConfigChannel.IsReady && VostokNet.IsClientConnected;

    private static IWriteMessage Begin(Command command)
    {
        IWriteMessage message = VostokNet.StartFrame();
        message.WriteByte((byte)command);
        return message;
    }

    private static void Send(IWriteMessage message) => VostokNet.SendFrame(CommandId, message);

    internal static void MapCall(Vector2 world)
    {
        if (GameMain.NetworkMember == null) { VehicleFireSupport.MapCall(Character.Controlled, world); return; }
        if (!CanSend) return;
        IWriteMessage message = Begin(Command.MapCall); message.WriteSingle(world.X); message.WriteSingle(world.Y); Send(message);
    }

    internal static void Accept(ushort mission, ushort vehicle)
    {
        if (GameMain.NetworkMember == null) { VehicleFireSupport.Accept(Character.Controlled, mission, vehicle); return; }
        if (!CanSend) return;
        IWriteMessage message = Begin(Command.Accept); message.WriteUInt16(mission); message.WriteUInt16(vehicle); Send(message);
    }

    internal static void Cancel(ushort mission)
    {
        if (GameMain.NetworkMember == null) { VehicleFireSupport.Cancel(Character.Controlled, mission); return; }
        if (!CanSend) return;
        IWriteMessage message = Begin(Command.Cancel); message.WriteUInt16(mission); Send(message);
    }

    internal static void Release(ushort mission)
    {
        if (GameMain.NetworkMember == null) { VehicleFireSupport.Release(Character.Controlled, mission); return; }
        if (!CanSend) return;
        IWriteMessage message = Begin(Command.Release); message.WriteUInt16(mission); Send(message);
    }

    internal static void Correct(ushort mission, Vector2 shift)
    {
        if (GameMain.NetworkMember == null) { VehicleFireSupport.Correct(Character.Controlled, mission, shift); return; }
        if (!CanSend) return;
        IWriteMessage message = Begin(Command.Correct); message.WriteUInt16(mission); message.WriteSingle(shift.X); message.WriteSingle(shift.Y); Send(message);
    }

    internal static void Rounds(ushort mission, int rounds)
    {
        if (GameMain.NetworkMember == null) { VehicleFireSupport.Rounds(Character.Controlled, mission, rounds); return; }
        if (!CanSend) return;
        IWriteMessage message = Begin(Command.Rounds); message.WriteUInt16(mission); message.WriteByte((byte)Math.Clamp(rounds, 1, 12)); Send(message);
    }

    internal static void Auto(ushort mission, bool lay, bool fire)
    {
        if (GameMain.NetworkMember == null) { VehicleFireSupport.Auto(Character.Controlled, mission, lay, fire); return; }
        if (!CanSend) return;
        IWriteMessage message = Begin(Command.Auto); message.WriteUInt16(mission); message.WriteByte((byte)((lay ? 1 : 0) | (fire ? 2 : 0))); Send(message);
    }

    internal static void Met()
    {
        if (GameMain.NetworkMember == null) { VehicleFireSupport.TakeMet(Character.Controlled); return; }
        if (!CanSend) return;
        Send(Begin(Command.Met));
    }
#endif
}
