using System;
using System.Collections.Generic;
using System.Threading;
using Barotrauma;
using Barotrauma.Networking;

namespace Vostok.Core;

internal enum ChannelKind : byte
{
    Word = 0,
    Bytes = 1,
    Frame = 2
}

internal enum ChannelDirection : byte
{
    Bidirectional = 0,
    ClientToServer = 1,
    ServerToClient = 2
}

internal enum RoundScope : byte
{
    Any = 0,
    Session = 1,
    ActiveRound = 2
}

internal enum SendResult : byte
{
    Sent = 0,
    Offline = 1,
    Closing = 2,
    NotReady = 3,
    Oversized = 4,
    Invalid = 5,
    Faulted = 6,
    ProtocolMismatch = 7
}

internal readonly record struct ChannelContract(
    string Id,
    ChannelKind Kind,
    ChannelDirection Direction,
    int MaxClientReceiveBytes,
    int MaxServerReceiveBytes,
    RoundScope Scope,
    DeliveryMethod DefaultDelivery,
    bool Critical = false)
{
    internal ushort Key => VostokNetProtocol.HashChannel(Id);

    internal int MaxBytesForSide(bool isClient) => isClient ? MaxClientReceiveBytes : MaxServerReceiveBytes;
}

/// <summary>
/// Single source of truth for VostokMod channel identities, kinds, payload caps, round scopes and delivery defaults.
/// Also exposes ProtocolVersion and a deterministic 64-bit ManifestHash verified during session handshake.
/// </summary>
internal static class ChannelRegistry
{
    internal const uint ProtocolVersion = 3;

    internal const string HandshakeChannel = "vostok.handshake.v1";
    internal const string WeatherChannel = "vostok.weather.v19";
    internal const string SnowStateChannel = "vostok.snow.cmd.v1";
    internal const string SnowHotChannel = "vostok.snow.hot.v1";
    internal const string ShovelChannel = "vostok.shovel.v1";
    internal const string IntroChannel = "vostok.intro";
    internal const string CinematicChannel = "vostok.cinematic.v3";
    internal const string PeopleChannel = "vostok.people";
    internal const string DocsChannel = "vostok.docs";

    /// <summary>
    /// Hard upper bound for a single Barotrauma PeerPacketMessage buffer (NetworkPeerStructs.cs:74 ArrayMaxSize = ushort.MaxValue = 65535).
    /// Leaving safety headroom for PeerPacketHeaders + VostokNet envelope headers + varint length.
    /// </summary>
    internal const int PeerPacketHardLimit = ushort.MaxValue;
    internal const int MaxSingleWirePayloadBytes = 49_152;
    /// <summary>
    /// Safe upper bound for unreliable packets to stay strictly below Steam P2P MessageFragment.MaxSize (1100 B)
    /// and Lidgren default MTU (1408 B), preventing unreliable fragmentation leaks and forced reliable upgrades.
    /// </summary>
    internal const int MaxUnreliableWirePayloadBytes = 1_040;
    internal const int MaxPayloadBytes = VostokNetProtocol.MaxPayloadBytes;

    private static readonly ChannelContract[] all =
    [
        new(HandshakeChannel, ChannelKind.Bytes, ChannelDirection.Bidirectional, 128, 128, RoundScope.Any, DeliveryMethod.Reliable, Critical: true),
        new(WeatherChannel, ChannelKind.Bytes, ChannelDirection.Bidirectional, 49_152, 2_048, RoundScope.ActiveRound, DeliveryMethod.Reliable, Critical: true),
        // Authoritative snow state (Snapshot, Log, Leaves, Fix, Reset, Ready) rides ReliableOrdered via paced chunks (<= 1024 B).
        new(SnowStateChannel, ChannelKind.Bytes, ChannelDirection.Bidirectional, MaxSingleWirePayloadBytes, 4_096, RoundScope.ActiveRound, DeliveryMethod.Reliable, Critical: true),
        // High-frequency cosmetic snow impulses ride Unreliable separately with strict MTU cap and zero authority over state.
        new(SnowHotChannel, ChannelKind.Bytes, ChannelDirection.ServerToClient, 1_024, 0, RoundScope.ActiveRound, DeliveryMethod.Unreliable),
        new(ShovelChannel, ChannelKind.Bytes, ChannelDirection.ServerToClient, 1_024, 0, RoundScope.ActiveRound, DeliveryMethod.Unreliable),
        new(IntroChannel, ChannelKind.Bytes, ChannelDirection.Bidirectional, 208, 208, RoundScope.ActiveRound, DeliveryMethod.Reliable),
        new(CinematicChannel, ChannelKind.Bytes, ChannelDirection.Bidirectional, 8_192, 2_048, RoundScope.ActiveRound, DeliveryMethod.Reliable),
        new(PeopleChannel, ChannelKind.Bytes, ChannelDirection.Bidirectional, 49_152, 8_192, RoundScope.Session, DeliveryMethod.Reliable),
        // DocNet chunks replies > 8 KiB into paced ordered frames so no single packet can exceed PeerPacketMessage's 65535 B ceiling or stall channel 0.
        new(DocsChannel, ChannelKind.Bytes, ChannelDirection.Bidirectional, MaxSingleWirePayloadBytes, 32 * 1024, RoundScope.Session, DeliveryMethod.Reliable),
        new("vostok.swipe", ChannelKind.Bytes, ChannelDirection.Bidirectional, 4_096, 4_096, RoundScope.ActiveRound, DeliveryMethod.Reliable),
        new("vostok.life", ChannelKind.Bytes, ChannelDirection.Bidirectional, 16, 16, RoundScope.ActiveRound, DeliveryMethod.Reliable),
        new("vostok.med", ChannelKind.Bytes, ChannelDirection.ServerToClient, 4_096, 0, RoundScope.ActiveRound, DeliveryMethod.Reliable),
        new("vostok.meteo.v1", ChannelKind.Bytes, ChannelDirection.Bidirectional, 8_192, 512, RoundScope.ActiveRound, DeliveryMethod.Reliable),
        new("vostok.paper", ChannelKind.Bytes, ChannelDirection.Bidirectional, MaxSingleWirePayloadBytes, 16_384, RoundScope.ActiveRound, DeliveryMethod.Reliable),
        new("vostok.pc", ChannelKind.Bytes, ChannelDirection.Bidirectional, MaxSingleWirePayloadBytes, 16_384, RoundScope.ActiveRound, DeliveryMethod.Reliable),
        new("vostok.pc.display", ChannelKind.Bytes, ChannelDirection.ServerToClient, 16_384, 0, RoundScope.ActiveRound, DeliveryMethod.Reliable),
        new("vostok.pc.durak", ChannelKind.Bytes, ChannelDirection.Bidirectional, 12_288, 1_024, RoundScope.ActiveRound, DeliveryMethod.Reliable),
        new("vostok.chess", ChannelKind.Bytes, ChannelDirection.Bidirectional, 4_096, 32, RoundScope.ActiveRound, DeliveryMethod.Reliable),
        new("vostok.pool", ChannelKind.Bytes, ChannelDirection.Bidirectional, 16_384, 1_024, RoundScope.ActiveRound, DeliveryMethod.Reliable),
        new("vostok.rec", ChannelKind.Bytes, ChannelDirection.Bidirectional, MaxSingleWirePayloadBytes, 4_096, RoundScope.ActiveRound, DeliveryMethod.Reliable),
        new("vostok.rp", ChannelKind.Bytes, ChannelDirection.Bidirectional, 4_096, 4_096, RoundScope.ActiveRound, DeliveryMethod.Reliable),
        new("vostok.bath", ChannelKind.Bytes, ChannelDirection.ServerToClient, 1_024, 0, RoundScope.ActiveRound, DeliveryMethod.Reliable),
        new("vostok.invcheck", ChannelKind.Bytes, ChannelDirection.Bidirectional, MaxSingleWirePayloadBytes, MaxSingleWirePayloadBytes, RoundScope.ActiveRound, DeliveryMethod.Reliable),
        new("vostok.gunfire.v2", ChannelKind.Bytes, ChannelDirection.ServerToClient, 1_024, 0, RoundScope.ActiveRound, DeliveryMethod.Unreliable),
        new("vostok.performance.v1", ChannelKind.Bytes, ChannelDirection.Bidirectional, 16_384, 64, RoundScope.Any, DeliveryMethod.Reliable),
        // Thermal & character word channels
        new("vostok.thermal.v3", ChannelKind.Bytes, ChannelDirection.Bidirectional, 1_024, 64, RoundScope.ActiveRound, DeliveryMethod.Unreliable),
        new("vostok.thermal.field.v1", ChannelKind.Bytes, ChannelDirection.ServerToClient, 1_024, 0, RoundScope.ActiveRound, DeliveryMethod.Unreliable),
        new("vostok.blink.state", ChannelKind.Word, ChannelDirection.ServerToClient, 4, 0, RoundScope.ActiveRound, DeliveryMethod.Unreliable),
        new("vostok.blink.force", ChannelKind.Word, ChannelDirection.ClientToServer, 0, 1, RoundScope.ActiveRound, DeliveryMethod.Reliable),
        new("vostok.stamina", ChannelKind.Word, ChannelDirection.ServerToClient, 2, 0, RoundScope.ActiveRound, DeliveryMethod.Unreliable),
        // Vehicle BitFrame channels
        new("vostok.vehicles.config.v1", ChannelKind.Frame, ChannelDirection.Bidirectional, 1_024, 1_024, RoundScope.Session, DeliveryMethod.Reliable, Critical: true),
        new("vostok.vehicles.c4310.cabin.v2", ChannelKind.Frame, ChannelDirection.Bidirectional, 1_024, 1_024, RoundScope.ActiveRound, DeliveryMethod.Reliable),
        new("vostok.vehicles.crew.v2", ChannelKind.Frame, ChannelDirection.ServerToClient, 4_096, 0, RoundScope.ActiveRound, DeliveryMethod.Reliable),
        new("vostok.vehicles.debris.state.v4", ChannelKind.Frame, ChannelDirection.ServerToClient, 4_096, 0, RoundScope.ActiveRound, DeliveryMethod.Unreliable),
        new("vostok.vehicles.decoys.v1", ChannelKind.Frame, ChannelDirection.ServerToClient, 2_048, 0, RoundScope.ActiveRound, DeliveryMethod.Reliable),
        new("vostok.vehicles.range.request.v2", ChannelKind.Frame, ChannelDirection.ClientToServer, 0, 256, RoundScope.ActiveRound, DeliveryMethod.Reliable),
        new("vostok.vehicles.range.state.v2", ChannelKind.Frame, ChannelDirection.ServerToClient, 1_024, 0, RoundScope.ActiveRound, DeliveryMethod.Reliable),
        new("vostok.vehicles.firesupport.command.v1", ChannelKind.Frame, ChannelDirection.ClientToServer, 0, 256, RoundScope.ActiveRound, DeliveryMethod.Reliable),
        new("vostok.vehicles.firesupport.state.v1", ChannelKind.Frame, ChannelDirection.ServerToClient, 4_096, 0, RoundScope.ActiveRound, DeliveryMethod.Reliable),
        new("vostok.vehicles.input.v4", ChannelKind.Frame, ChannelDirection.ClientToServer, 0, 256, RoundScope.ActiveRound, DeliveryMethod.Unreliable),
        new("vostok.vehicles.machinegun.v4", ChannelKind.Frame, ChannelDirection.ServerToClient, 4_096, 0, RoundScope.ActiveRound, DeliveryMethod.Reliable),
        new("vostok.vehicles.rotorinput.v4", ChannelKind.Frame, ChannelDirection.ClientToServer, 0, 256, RoundScope.ActiveRound, DeliveryMethod.Unreliable),
        new("vostok.vehicles.rotor.v14", ChannelKind.Frame, ChannelDirection.ServerToClient, 4_096, 0, RoundScope.ActiveRound, DeliveryMethod.Unreliable),
        new("vostok.vehicles.seat.v5", ChannelKind.Frame, ChannelDirection.Bidirectional, 2_048, 256, RoundScope.ActiveRound, DeliveryMethod.Reliable),
        new("vostok.vehicles.sensors.v4", ChannelKind.Frame, ChannelDirection.ServerToClient, 8_192, 0, RoundScope.ActiveRound, DeliveryMethod.Unreliable),
        new("vostok.vehicles.smoke.volumes.v2", ChannelKind.Frame, ChannelDirection.ServerToClient, 4_096, 0, RoundScope.ActiveRound, DeliveryMethod.Reliable),
        new("vostok.vehicles.tactical.command.v8", ChannelKind.Frame, ChannelDirection.ClientToServer, 0, 512, RoundScope.ActiveRound, DeliveryMethod.Reliable),
        new("vostok.vehicles.tactical.state.v6", ChannelKind.Frame, ChannelDirection.ServerToClient, 8_192, 0, RoundScope.ActiveRound, DeliveryMethod.Reliable),
        new("vostok.vehicles.tow.command.v2", ChannelKind.Frame, ChannelDirection.ClientToServer, 0, 256, RoundScope.ActiveRound, DeliveryMethod.Reliable),
        new("vostok.vehicles.tow.state.v3", ChannelKind.Frame, ChannelDirection.ServerToClient, 4_096, 0, RoundScope.ActiveRound, DeliveryMethod.Reliable),
        new("vostok.vehicles.turret.v1", ChannelKind.Frame, ChannelDirection.ClientToServer, 0, 256, RoundScope.ActiveRound, DeliveryMethod.Unreliable),
        new("vostok.vehicles.view.v1", ChannelKind.Frame, ChannelDirection.ClientToServer, 0, 256, RoundScope.ActiveRound, DeliveryMethod.Unreliable),
        new("vostok.vehicles.weapon.v2", ChannelKind.Frame, ChannelDirection.ClientToServer, 0, 256, RoundScope.ActiveRound, DeliveryMethod.Reliable),
        new("vostok.vehicles.approach.v1", ChannelKind.Frame, ChannelDirection.ServerToClient, 2_048, 0, RoundScope.ActiveRound, DeliveryMethod.Reliable),
        new("vostok.vehicles.boarding.v9", ChannelKind.Frame, ChannelDirection.ServerToClient, 2_048, 0, RoundScope.ActiveRound, DeliveryMethod.Reliable),
        new("vostok.vehicles.decals.v2", ChannelKind.Frame, ChannelDirection.ServerToClient, 4_096, 0, RoundScope.ActiveRound, DeliveryMethod.Reliable),
        new("vostok.vehicles.ignition.v1", ChannelKind.Frame, ChannelDirection.Bidirectional, 1_024, 256, RoundScope.ActiveRound, DeliveryMethod.Reliable),
        new("vostok.vehicles.impact.v11", ChannelKind.Frame, ChannelDirection.ServerToClient, 4_096, 0, RoundScope.ActiveRound, DeliveryMethod.Reliable),
        new("vostok.vehicles.maintenance.v2", ChannelKind.Frame, ChannelDirection.Bidirectional, 2_048, 256, RoundScope.ActiveRound, DeliveryMethod.Reliable),
        new("vostok.vehicles.modules.v5", ChannelKind.Frame, ChannelDirection.ServerToClient, 8_192, 0, RoundScope.ActiveRound, DeliveryMethod.Reliable),
        new("vostok.vehicles.motion.v7", ChannelKind.Frame, ChannelDirection.ServerToClient, 1_040, 0, RoundScope.ActiveRound, DeliveryMethod.Unreliable),
        new("vostok.vehicles.nativebaseline.v1", ChannelKind.Bytes, ChannelDirection.Bidirectional, 22, 14, RoundScope.ActiveRound, DeliveryMethod.Reliable),
        new("vostok.vehicles.presentation.v18", ChannelKind.Frame, ChannelDirection.ServerToClient, 8_192, 0, RoundScope.ActiveRound, DeliveryMethod.Reliable),
        new("vostok.vehicles.flight.v3", ChannelKind.Frame, ChannelDirection.ServerToClient, 4_096, 0, RoundScope.ActiveRound, DeliveryMethod.Unreliable),
        new("vostok.vehicles.repairselection.v1", ChannelKind.Frame, ChannelDirection.ServerToClient, 2_048, 0, RoundScope.ActiveRound, DeliveryMethod.Reliable),
        new("vostok.vehicles.supply.v1", ChannelKind.Frame, ChannelDirection.Bidirectional, 2_048, 256, RoundScope.ActiveRound, DeliveryMethod.Reliable),
    ];

    private static readonly Dictionary<string, ChannelContract> byId = BuildById();
    private static readonly Dictionary<ushort, ChannelContract> byKey = BuildByKey();
    private static readonly ulong manifestHash = ComputeManifestHash();
    private static long validationPassed;

    internal static IReadOnlyList<ChannelContract> All => all;
    internal static ulong ManifestHash => manifestHash;
    internal static bool IsValidated => Volatile.Read(ref validationPassed) != 0;

    private static ulong ComputeManifestHash()
    {
        const ulong Offset = 14695981039346656037UL;
        const ulong Prime = 1099511628211UL;
        var sorted = (ChannelContract[])all.Clone();
        Array.Sort(sorted, static (a, b) => string.CompareOrdinal(a.Id, b.Id));
        ulong h = Offset;
        Mix(ref h, ProtocolVersion);
        foreach (var c in sorted)
        {
            for (int i = 0; i < c.Id.Length; i++) Mix(ref h, c.Id[i]);
            Mix(ref h, (ulong)c.Kind);
            Mix(ref h, (ulong)c.Direction);
            Mix(ref h, (ulong)c.MaxClientReceiveBytes);
            Mix(ref h, (ulong)c.MaxServerReceiveBytes);
            Mix(ref h, (ulong)c.Scope);
            Mix(ref h, (ulong)c.DefaultDelivery);
            Mix(ref h, c.Critical ? 1UL : 0UL);
        }
        return h == 0 ? 1UL : h;

        static void Mix(ref ulong hash, ulong v) { hash ^= v; hash *= Prime; }
    }

    private static Dictionary<string, ChannelContract> BuildById()
    {
        var map = new Dictionary<string, ChannelContract>(all.Length, StringComparer.Ordinal);
        foreach (var c in all)
            map[c.Id] = c;
        return map;
    }

    private static Dictionary<ushort, ChannelContract> BuildByKey()
    {
        var map = new Dictionary<ushort, ChannelContract>(all.Length);
        foreach (var c in all)
            map[c.Key] = c;
        return map;
    }

    internal static bool TryGet(string id, out ChannelContract contract)
    {
        if (string.IsNullOrEmpty(id)) { contract = default; return false; }
        return byId.TryGetValue(id, out contract);
    }

    internal static bool TryGetByKey(ushort key, out ChannelContract contract)
    {
        if (key == 0) { contract = default; return false; }
        return byKey.TryGetValue(key, out contract);
    }

    internal static RoundScope ScopeOf(ushort key) =>
        byKey.TryGetValue(key, out var c) ? c.Scope : RoundScope.ActiveRound;

    internal static int ClampMaxBytes(string id, int requested, bool isClient)
    {
        int cap = Math.Min(requested, MaxPayloadBytes);
        if (byId.TryGetValue(id, out var contract))
        {
            int manifestCap = contract.MaxBytesForSide(isClient);
            if (manifestCap > 0)
            {
                if (requested > manifestCap)
                {
                    ModLog.RateLimited("net.maxbytes." + id,
                        $"channel {id} requested maxBytes={requested} exceeding manifest cap={manifestCap}; clamping");
                }
                cap = Math.Min(cap, manifestCap);
            }
        }
        return cap;
    }

    internal static void Validate()
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var keys = new Dictionary<ushort, string>();
        foreach (var c in all)
        {
            if (string.IsNullOrWhiteSpace(c.Id))
                throw new InvalidOperationException("channel contract has empty id");
            if (!ids.Add(c.Id))
                throw new InvalidOperationException($"duplicate channel contract id: {c.Id}");
            ushort key = c.Key;
            if (key == 0)
                throw new InvalidOperationException($"channel contract hashes to reserved key 0: {c.Id}");
            if (keys.TryGetValue(key, out string other))
                throw new InvalidOperationException($"channel hash collision between {other} and {c.Id} (key={key})");
            keys[key] = c.Id;
            if (c.MaxClientReceiveBytes < 0 || c.MaxClientReceiveBytes > MaxSingleWirePayloadBytes)
                throw new InvalidOperationException($"channel {c.Id} client maxBytes {c.MaxClientReceiveBytes} exceeds PeerPacketMessage safe cap {MaxSingleWirePayloadBytes}");
            if (c.MaxServerReceiveBytes < 0 || c.MaxServerReceiveBytes > MaxSingleWirePayloadBytes)
                throw new InvalidOperationException($"channel {c.Id} server maxBytes {c.MaxServerReceiveBytes} exceeds PeerPacketMessage safe cap {MaxSingleWirePayloadBytes}");
            if (c.Direction == ChannelDirection.Bidirectional && (c.MaxClientReceiveBytes == 0 || c.MaxServerReceiveBytes == 0))
                throw new InvalidOperationException($"bidirectional channel {c.Id} must allow non-zero payload on both sides");
            if (c.Direction == ChannelDirection.ServerToClient && c.MaxClientReceiveBytes == 0)
                throw new InvalidOperationException($"S->C channel {c.Id} must allow non-zero client receive bytes");
            if (c.Direction == ChannelDirection.ClientToServer && c.MaxServerReceiveBytes == 0)
                throw new InvalidOperationException($"C->S channel {c.Id} must allow non-zero server receive bytes");
        }
        Volatile.Write(ref validationPassed, 1);
    }

    internal static void ValidateRegistration(string id, ChannelKind kind, int maxBytes, bool isClient)
    {
        if (maxBytes > MaxPayloadBytes)
            throw new InvalidOperationException($"channel {id} maxBytes {maxBytes} exceeds protocol limit {MaxPayloadBytes}");
        if (!byId.TryGetValue(id, out var contract)) return;
        if (contract.Kind != kind)
            throw new InvalidOperationException($"channel {id} registered as {kind}, manifest requires {contract.Kind}");
        int allowed = contract.MaxBytesForSide(isClient);
        if (allowed == 0)
            throw new InvalidOperationException($"channel {id} registered on disallowed receive side (isClient={isClient})");
    }
}
