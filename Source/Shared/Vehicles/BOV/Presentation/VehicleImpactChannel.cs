using Vostok.Core;
using System;
using Barotrauma;
using Barotrauma.Networking;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Input;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles;

internal enum VehicleCosmeticEventKind : byte
{
    Ricochet = 0,
    Penetration = 1,
    ArmorStop = 2,
    Explosion = 3,
    Shot = 4,
    Ram = 5,
    ModuleFire = 6,
    AmmunitionDetonation = 7,
    Crush = 8,
    MachineGun = 9,
    Smoke = 10,
    AddOn = 11,
    BlowOut = 12,
    ShellBurst = 13,
    Destruction = 14,
    Repair = 15,
    Launch = 16,
    Eject = 17,
    Cookoff = 18,
    Intercept = 19,
    Last = Intercept
}

internal static class VehicleImpactChannel
{
    internal static byte PackAngle(Vector2 normal)
    {
        if (!float.IsFinite(normal.X) || !float.IsFinite(normal.Y) || normal.LengthSquared() < 0.0001f) return 0;
        float angle = System.MathF.Atan2(normal.Y, normal.X);
        return (byte)System.Math.Clamp((int)System.MathF.Round((angle + System.MathF.PI) * (254f / (2f * System.MathF.PI))), 0, 254);
    }

    private const string NetworkId = "vostok.vehicles.impact.v11";
    private static bool active;
    private static ulong nextEventKey;
    internal static ulong EventClock => nextEventKey = Math.Max(nextEventKey, (ulong)DateTime.UtcNow.Ticks);
#if !SERVER
    private const int DedupCapacity = 64;
    private static readonly ulong[] RecentEventIds = new ulong[DedupCapacity];
    private static readonly ushort[] RecentItemIds = new ushort[DedupCapacity];
    private static int recentCursor;
#endif

    internal static void Initialize()
    {
        active = true;
        nextEventKey = EventClock;
#if SERVER
        VostokNet.ReceiveFrame(NetworkId, ReceiveDummy);
#else
        Array.Clear(RecentEventIds, 0, RecentEventIds.Length);
        Array.Clear(RecentItemIds, 0, RecentItemIds.Length);
        recentCursor = 0;
        VostokNet.ReceiveFrame(NetworkId, Receive);
#endif
    }

    internal static void Dispose() { active = false; }

    internal static bool Repetitive(VehicleCosmeticEventKind kind) =>
        kind is VehicleCosmeticEventKind.MachineGun or VehicleCosmeticEventKind.Repair or VehicleCosmeticEventKind.Crush or VehicleCosmeticEventKind.Ram;

    private static void FireRecoil(Item item, byte intensity) =>
        Vostok.Vehicles.Physics.VehicleRecoil.Of(item)?.Fire(Vostok.Vehicles.Physics.RecoilStation.MainGun, Math.Clamp(intensity / 255f, .7f, 1f));

    internal static void Emit(ushort itemId, Vector2 position, VehicleCosmeticEventKind kind,
        byte normalAngle, byte intensity, in ImpactFrame frame = default)
    {
        if (!active || GameMain.NetworkMember?.IsClient == true || kind > VehicleCosmeticEventKind.Last ||
            !float.IsFinite(position.X) || !float.IsFinite(position.Y) || !frame.Valid) return;
        ulong eventKey = nextEventKey = Math.Max(nextEventKey + 1, (ulong)DateTime.UtcNow.Ticks);
        if (kind == VehicleCosmeticEventKind.Shot) FireRecoil(Entity.FindEntityByID(itemId) as Item, intensity);
        if (active && GameMain.NetworkMember?.IsClient != true)
            Vostok.Vehicles.Physics.VehicleDamageDecalState.Record(Entity.FindEntityByID(itemId) as Item, position, kind, normalAngle, intensity, eventKey);
#if SERVER
        Send(itemId, position, kind, normalAngle, intensity, eventKey, in frame);
#else

        if (!active || GameMain.NetworkMember != null ||
            kind > VehicleCosmeticEventKind.Last ||
            !float.IsFinite(position.X) || !float.IsFinite(position.Y))
        {
            return;
        }
        Item item = Entity.FindEntityByID(itemId) as Item;
        VehicleImpactAudio.Play(position, kind, intensity, item, normalAngle);
        VehicleVfx.Play(item, position, kind, normalAngle, intensity, eventKey, in frame);
#if CLIENT
        if (kind == VehicleCosmeticEventKind.Ricochet)
        {
            VehicleOptics.NotifyRicochet(itemId);
        }
#endif
#endif
    }

#if SERVER
    private static void ReceiveDummy(IReadMessage message, Client client) { }

    internal static void Send(ushort itemId, Vector2 position, VehicleCosmeticEventKind kind,
        byte normalAngle, byte intensity, ulong eventKey, in ImpactFrame frame = default)
    {
        if (!active || GameMain.Server == null || kind > VehicleCosmeticEventKind.Last ||
            !float.IsFinite(position.X) || !float.IsFinite(position.Y) || !frame.Valid) { return; }
        var clients = GameMain.Server.ConnectedClients;
        for (int i = 0; i < clients.Count; i++)
        {
            Client client = clients[i];
            if (client?.Connection == null || !VehicleConfigChannel.IsVerified(client)) { continue; }
            Character character = client.Character;

            float range = kind switch
            {
                VehicleCosmeticEventKind.Shot => MathF.Max(60000f, AcousticReach.Reach(AcousticReach.MuzzleBlastKilograms)),
                VehicleCosmeticEventKind.ShellBurst => AcousticReach.Reach(VehicleBurstSignature.Kilograms(intensity)),
                VehicleCosmeticEventKind.Explosion or VehicleCosmeticEventKind.AmmunitionDetonation or VehicleCosmeticEventKind.Cookoff or VehicleCosmeticEventKind.Intercept => AcousticReach.Reach(AcousticReach.ExplosionKilograms),
                VehicleCosmeticEventKind.Destruction => AcousticReach.Reach(AcousticReach.DestructionKilograms),
                VehicleCosmeticEventKind.Repair => 2500f,
                VehicleCosmeticEventKind.Ricochet or VehicleCosmeticEventKind.Penetration => 5500f,
                VehicleCosmeticEventKind.ArmorStop => 5000f,
                VehicleCosmeticEventKind.Ram => 4500f,
                VehicleCosmeticEventKind.Crush => 1800f,
                _ => 6000f
            };
            if (character is not { IsDead: true } && Input.VehicleViewChannel.InterestDistanceSquared(client, position) > range * range) { continue; }
            IWriteMessage message = VostokNet.StartFrame();
            message.WriteUInt64(eventKey);
            message.WriteUInt16(itemId);
            message.WriteUInt32(Plugin.VehicleGeneration(itemId));
            message.WriteSingle(position.X);
            message.WriteSingle(position.Y);
            message.WriteByte((byte)kind);
            message.WriteByte(normalAngle);
            message.WriteByte(intensity);
            message.WriteSingle(frame.Carried.X); message.WriteSingle(frame.Carried.Y); message.WriteByte(frame.PackedTravel);
            VostokNet.SendFrame(NetworkId, message, client.Connection);
        }
    }
#else
    private static void Receive(IReadMessage message)
    {
        if (!active || !VehicleConfigChannel.IsReady || message.BitPosition < 0 || message.LengthBits - message.BitPosition != 272) { return; }
        ulong eventId = message.ReadUInt64();
        ushort itemId = message.ReadUInt16();
        uint epoch = message.ReadUInt32();
        float x = message.ReadSingle();
        float y = message.ReadSingle();
        byte rawKind = message.ReadByte();
        byte normalAngle = message.ReadByte();
        byte intensity = message.ReadByte();
        ImpactFrame frame = ImpactFrame.Read(new Vector2(message.ReadSingle(), message.ReadSingle()), message.ReadByte());
        if (eventId == 0 || rawKind > (byte)VehicleCosmeticEventKind.Last ||
            !float.IsFinite(x) || !float.IsFinite(y) || !frame.Valid || Seen(eventId, itemId)) { return; }
        Item item = Entity.FindEntityByID(itemId) as Item;
        if (item?.GetComponent<Vostok.Vehicles.Physics.VostokVehicleComponent>() is { } tracked &&
            tracked.Tactical.HasSnapshot && tracked.Tactical.Epoch != epoch) item = null;
        Vector2 position = new(x, y);
        Remember(eventId, itemId);
        VehicleCosmeticEventKind kind = (VehicleCosmeticEventKind)rawKind;
        if (kind == VehicleCosmeticEventKind.Shot) FireRecoil(item, intensity);
        Vostok.Vehicles.Physics.VehicleDamageDecalState.Record(item, position, kind, normalAngle, intensity, eventId);
        VehicleImpactAudio.Play(position, kind, intensity, item, normalAngle);
        VehicleVfx.Play(item, position, kind, normalAngle, intensity, eventId, in frame);
        if (kind == VehicleCosmeticEventKind.Ricochet)
        {
            VehicleOptics.NotifyRicochet(itemId);
        }
    }

    private static bool Seen(ulong eventId, ushort itemId)
    {
        for (int i = 0; i < DedupCapacity; i++)
        {
            if (RecentEventIds[i] == eventId && RecentItemIds[i] == itemId) { return true; }
        }
        return false;
    }

    private static void Remember(ulong eventId, ushort itemId)
    {
        RecentEventIds[recentCursor] = eventId;
        RecentItemIds[recentCursor] = itemId;
        recentCursor = (recentCursor + 1) & (DedupCapacity - 1);
    }
#endif
}
