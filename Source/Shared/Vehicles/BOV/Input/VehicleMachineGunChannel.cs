using Vostok.Core;
using System;
using Barotrauma;
using Barotrauma.Networking;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Physics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Input;

internal static class VehicleMachineGunChannel
{
    private const string NetworkId = "vostok.vehicles.machinegun.v4";
    private static bool active;
#if CLIENT
    private static readonly BulletEventIdentity[] Receipts = new BulletEventIdentity[128];
    private static int cursor;
#endif
    internal static void Initialize()
    {
        active = true;
#if SERVER
        VostokNet.ReceiveFrame(NetworkId, Ignore);
#else
        VostokNet.ReceiveFrame(NetworkId, Receive);
        Array.Clear(Receipts); cursor = 0;
#endif
    }
    internal static void Dispose() { active = false; }
    private const byte MaximumStation = VehicleAutomaticStations.Count;
    internal static void Shot(Item vehicle, Vector2 position, float angle, ushort sequence, byte station)
    {
        if (vehicle is not { Removed: false } || vehicle.GetComponent<VostokVehicleComponent>() is not { } tracked) return;
        float mass = station == VehicleMachineGunFlight.CommanderStation ? tracked.Spec.Geometry.Tactical.MachineGunBulletMass :
            tracked.Tactical.Automatic((VehicleAutomaticStation)(station - 1))?.Bullet.Mass ?? 0;
        Emit(vehicle.ID, Plugin.VehicleGeneration(vehicle.ID), mass, 0, position, angle, sequence, 0, station);
    }
    internal static void Impact(ushort carrier, uint epoch, float mass, byte contact, Vector2 position, float angle, ushort sequence, MachineGunImpact material, byte station)
        => Emit(carrier, epoch, mass, contact, position, angle, sequence, (byte)material, station);
    private static void Emit(ushort carrier, uint epoch, float mass, byte contact, Vector2 position, float angle, ushort sequence, byte kind, byte station)
    {
        if (!active || GameMain.NetworkMember?.IsClient == true || carrier == 0 || epoch == 0 || !float.IsFinite(mass) || mass <= 0 ||
            kind > (byte)MachineGunImpact.Last || station > MaximumStation) return;
#if SERVER
        if (GameMain.Server == null) return;
        foreach (Client client in GameMain.Server.ConnectedClients)
        {
            if (client.Connection == null || !VehicleConfigChannel.IsVerified(client)) continue;
            if (client.Character is not { IsDead: true })
            {
                float distanceSquared = VehicleViewChannel.InterestDistanceSquared(client, position);
                if (distanceSquared > 11000 * 11000) continue;
                if (kind == 0 && distanceSquared > 3000f * 3000f && sequence % (distanceSquared > 6000f * 6000f ? 4 : 2) != 0) continue;
            }
            IWriteMessage message = VostokNet.StartFrame();
            message.WriteByte((byte)(kind | station << 3)); message.WriteUInt16(carrier); message.WriteUInt32(epoch);
            message.WriteUInt16(sequence); message.WriteUInt16(VehicleTacticalChannel.Angle(angle));
            message.WriteSingle(position.X); message.WriteSingle(position.Y); message.WriteSingle(mass); message.WriteByte(contact);
            VostokNet.SendFrame(NetworkId, message, client.Connection);
        }
#else
        Present(Entity.FindEntityByID(carrier) as Item, position, angle, sequence, kind, station, mass);
#endif
    }
#if SERVER
    private static void Ignore(IReadMessage message, Client client) { }
#else
    private static void Receive(IReadMessage message)
    {
        if (!active || !VehicleConfigChannel.IsReady || message.BitPosition < 0 || message.LengthBits - message.BitPosition != 192) return;
        byte header = message.ReadByte(); ushort id = message.ReadUInt16(); uint epoch = message.ReadUInt32();
        byte kind = (byte)(header & 7), station = (byte)(header >> 3);
        ushort sequence = message.ReadUInt16(), packed = message.ReadUInt16();
        float x = message.ReadSingle(), y = message.ReadSingle(), mass = message.ReadSingle(); byte contact = message.ReadByte();
        if (station > MaximumStation || kind > (byte)MachineGunImpact.Last || id == 0 || epoch == 0 || !float.IsFinite(x) || !float.IsFinite(y) ||
            !float.IsFinite(mass) || mass is <= 0 or > 100 || contact > 5 || (kind == 0) != (contact == 0)) return;
        Item item = Entity.FindEntityByID(id) as Item;
        if (item?.GetComponent<VostokVehicleComponent>() is not { } tracked || !tracked.Tactical.HasSnapshot || tracked.Tactical.Epoch != epoch) item = null;
        if (kind == 0 && item == null) return;
        var identity = new BulletEventIdentity(id, epoch, sequence, header, contact);
        foreach (BulletEventIdentity receipt in Receipts) if (receipt == identity) return;
        Receipts[cursor] = identity;
        cursor = (cursor + 1) % Receipts.Length;
        Present(item, new Vector2(x, y), VehicleTacticalChannel.Angle(packed), sequence, kind, station, mass);
    }
    private static void Present(Item vehicle, Vector2 position, float angle, ushort sequence, byte kind, byte station, float mass)
    {
        if (kind != 0)
        {
            if (vehicle is { Removed: false }) VehicleTacticalVisuals.Impact(vehicle, position, sequence, station);
            VehicleMachineGunEffects.Impact(position, new Vector2(MathF.Cos(angle), MathF.Sin(angle)), (MachineGunImpact)kind, mass);
            return;
        }
        if (vehicle?.GetComponent<VostokVehicleComponent>() is not { } tracked) return;
        VehicleTacticalState tactical = tracked.Tactical;
        VehicleAutomaticMount mount = station == VehicleMachineGunFlight.CommanderStation ? null : tactical.Automatic((VehicleAutomaticStation)(station - 1));
        if (station != VehicleMachineGunFlight.CommanderStation && mount == null) return;
        if (kind == 0)
        {
            if (mount != null) tactical.Recoil.Fire(station == VehicleMachineGunFlight.StationOf(VehicleAutomaticStation.Main)
                ? RecoilStation.AutomaticMain : RecoilStation.AutomaticCoaxial, 1f);
            else tactical.KickMachineGun(1);
            VehicleTacticalVisuals.Shot(vehicle, position, angle, sequence, station);
            VehicleMachineGunEffects.Shot(vehicle, position, angle, mount?.Bullet.Mass ?? VehicleGeometry.For(vehicle).Tactical.MachineGunBulletMass, station);
        }

    }
#endif
}
