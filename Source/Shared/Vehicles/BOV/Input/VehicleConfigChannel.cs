using Vostok.Core;
using System;
using Barotrauma;
using Barotrauma.Networking;
using Vostok.Vehicles.Physics;

namespace Vostok.Vehicles.Input;

internal static class VehicleConfigChannel
{
    private const string NetworkId = "vostok.vehicles.config.v1";
    private const byte Version = 43;
    private static bool active;
    private static byte[] hash;
    private static string loadedHash;
#if SERVER
    private static readonly Client[] Clients = new Client[64];
    private static readonly bool[] Verified = new bool[64];
    private static readonly double[] NextSend = new double[64];
    private static double nextUpdate;
#else
    private static bool pending;
    internal static bool IsReady { get; private set; }
    private static readonly byte[] Expected = new byte[32];
#endif

    internal static void Initialize()
    {
        active = true;
        ResetConnection();
        VostokNet.ReceiveFrame(NetworkId, Receive);
    }

    internal static void ResetConnection()
    {
        hash = null;
        loadedHash = null;
#if SERVER
        Array.Clear(Clients, 0, Clients.Length);
        Array.Clear(Verified, 0, Verified.Length);
        Array.Clear(NextSend, 0, NextSend.Length);
        nextUpdate = 0;
#else
        pending = false;
        IsReady = false;
#endif
    }

    internal static void Dispose()
    {
        active = false;
        ResetConnection();
    }

    private static bool PrepareHash()
    {
        string value = VehicleProjectileCatalog.LoadedSha256;
        if (value == null || value.Length != 64) return false;
        if (hash != null && string.Equals(loadedHash, value, StringComparison.Ordinal)) return true;
#if SERVER
        Array.Clear(Verified, 0, Verified.Length);
        Array.Clear(NextSend, 0, NextSend.Length);
        nextUpdate = 0;
#else
        if (hash != null) { IsReady = false; pending = true; }
#endif
        hash = Convert.FromHexString(value);
        loadedHash = value;
        return true;
    }

    internal static void Update()
    {
        if (!active || !PrepareHash()) return;
#if SERVER
        if (GameMain.Server == null) return;
        if (Timing.TotalTime < nextUpdate) return;
        nextUpdate = Timing.TotalTime + .25;
        var connected = GameMain.Server.ConnectedClients;
        for (int i = 0; i < Clients.Length; i++)
        {
            if (Clients[i] == null) continue;
            bool present = false;
            for (int c = 0; c < connected.Count; c++)
                if (ReferenceEquals(Clients[i], connected[c])) { present = true; break; }
            if (present) continue;
            Clients[i] = null;
            Verified[i] = false;
            NextSend[i] = 0;
        }
        for (int c = 0; c < connected.Count; c++)
        {
            Client client = connected[c];
            if (client?.Connection == null) continue;
            int slot = -1;
            for (int i = 0; i < Clients.Length; i++)
                if (ReferenceEquals(Clients[i], client)) { slot = i; break; }
            if (slot < 0)
                for (int i = 0; i < Clients.Length; i++)
                    if (Clients[i] == null) { slot = i; Clients[i] = client; break; }
            if (slot < 0 || Verified[slot] || Timing.TotalTime < NextSend[slot]) continue;
            NextSend[slot] = Timing.TotalTime + .5;
            IWriteMessage message = VostokNet.StartFrame();
            message.WriteByte(Version);
            message.WriteBytes(hash, 0, hash.Length);
            VostokNet.SendFrame(NetworkId, message, client.Connection);
        }
#else
        if (!pending || !VostokNet.IsClientConnected) return;
        pending = false;
        IWriteMessage message = VostokNet.StartFrame();
        message.WriteByte(Version);
        message.WriteBytes(hash, 0, hash.Length);
        VostokNet.SendFrame(NetworkId, message);
#endif
    }

#if SERVER
    internal static bool IsVerified(Client client)
    {
        for (int i = 0; i < Clients.Length; i++)
            if (ReferenceEquals(Clients[i], client)) return active && Verified[i];
        return false;
    }

    private static void Receive(IReadMessage message, Client client)
    {
        if (!active || client?.Connection == null || !PrepareHash() ||
            message.BitPosition < 0 || message.LengthBits - message.BitPosition != 264) return;
        bool matches = message.ReadByte() == Version;
        for (int i = 0; i < 32; i++) matches &= message.ReadByte() == hash[i];
        for (int i = 0; i < Clients.Length; i++)
        {
            if (!ReferenceEquals(Clients[i], client)) continue;
            Verified[i] = matches;
            if (matches)
            {
                IWriteMessage reply = VostokNet.StartFrame();
                reply.WriteByte(Version);
                VostokNet.SendFrame(NetworkId, reply, client.Connection);
            }
            else
                GameMain.Server.KickClient(client,
                    "Black October Vehicles: incompatible mod protocol or vehicle configuration. Install the same mod version, vehicle packages and configuration as the server.");
            return;
        }
    }
#else
    private static void Receive(IReadMessage message)
    {
        if (!active || message.BitPosition < 0) return;
        int bits = message.LengthBits - message.BitPosition;
        if (bits == 8)
        {
            IsReady = message.ReadByte() == Version && PrepareHash();
            if (IsReady)
                for (int i = 0; i < Expected.Length; i++) IsReady &= Expected[i] == hash[i];
            if (IsReady) VehicleSeatChannel.FlushPending();
            return;
        }
        if (bits != 264) return;
        IsReady = false;
        byte version = message.ReadByte();
        for (int i = 0; i < Expected.Length; i++) Expected[i] = message.ReadByte();
        pending = version == Version;
        if (!pending) Vostok.Core.ModLog.Error("Black October Vehicles: incompatible network protocol. Install the same mod version as the server.");
        Update();
    }
#endif
}
