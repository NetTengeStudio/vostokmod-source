using Vostok.Core;
using System;
using Barotrauma;
using Barotrauma.Networking;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Physics;

namespace Vostok.Vehicles.Input;

internal enum VehicleTacticalCommand : byte { Hatch, MachineGun, ReloadMachineGun, Smoke, RadioMode, RadioChannel, TurretYaw, CommanderAim, Automatic, Coaxial, SelectBelt, Launcher, Eject, SensorAim, SelectStore, StoreTrigger, Flare, Chaff, TargetLock, TargetRelease, SensorZoom, Radar, Last = Radar }
internal enum VehicleTacticalSequenceLane : byte { Discrete, MachineGun, Automatic, StoreTrigger, Coaxial, TurretYaw, CommanderAim, SensorAim }

internal static class VehicleTacticalCommands
{
    internal static bool SelectionBound(VehicleTacticalCommand command) => command is VehicleTacticalCommand.SelectStore or
        VehicleTacticalCommand.Automatic or VehicleTacticalCommand.Launcher or VehicleTacticalCommand.StoreTrigger or VehicleTacticalCommand.SelectBelt;
    internal static VehicleTacticalSequenceLane SequenceLane(VehicleTacticalCommand command) => command switch
    {
        VehicleTacticalCommand.MachineGun => VehicleTacticalSequenceLane.MachineGun,
        VehicleTacticalCommand.Automatic => VehicleTacticalSequenceLane.Automatic,
        VehicleTacticalCommand.StoreTrigger => VehicleTacticalSequenceLane.StoreTrigger,
        VehicleTacticalCommand.Coaxial => VehicleTacticalSequenceLane.Coaxial,
        VehicleTacticalCommand.TurretYaw => VehicleTacticalSequenceLane.TurretYaw,
        VehicleTacticalCommand.CommanderAim => VehicleTacticalSequenceLane.CommanderAim,
        VehicleTacticalCommand.SensorAim => VehicleTacticalSequenceLane.SensorAim,
        _ => VehicleTacticalSequenceLane.Discrete
    };
    internal static bool Continuous(VehicleTacticalCommand command) => SequenceLane(command) != VehicleTacticalSequenceLane.Discrete;
}

internal static class VehicleTacticalChannel
{
    private const string CommandId = "vostok.vehicles.tactical.command.v8";
    private const string StateId = "vostok.vehicles.tactical.state.v6";
    private static bool active;
#if SERVER
    private static double nextSend;
#endif
    private static uint sequence;
    internal static void Initialize()
    {
        active = true; sequence = 0;
#if SERVER
        nextSend = 0; Array.Clear(Recipients); Array.Clear(Hashes);
        VostokNet.ReceiveFrame(CommandId, ReceiveCommand);
        VostokNet.ReceiveFrame(StateId, Ignore);
#else
        VostokNet.ReceiveFrame(CommandId, Ignore);
        VostokNet.ReceiveFrame(StateId, ReceiveState);
#endif
    }
    internal static void Dispose()
    {
        active = false; sequence = 0;
#if SERVER
        nextSend = 0; Array.Clear(Recipients); Array.Clear(Hashes);
#endif
    }
    internal static void Update()
    {
#if SERVER
        if (!active || GameMain.Server == null || Timing.TotalTime < nextSend) return;
        nextSend = Timing.TotalTime + .1;
        uint tick = ++sequence;
        VehicleStorage.Ensure(ref Hashes, Plugin.VehicleSlotCount);
        Present.Clear(); Changed.Clear();
        for (int i = 0; i < Plugin.VehicleSlotCount; i++)
        {
            if (Plugin.VehicleAt(i) is not { } item) { Hashes[i] = 0; continue; }
            Present.Add(i);
            ulong hash = Hash(item);
            if (hash != Hashes[i] || (tick + (uint)i) % KeyframeSends == 0) Changed.Add(i);
            Hashes[i] = hash;
        }
        var clients = GameMain.Server.ConnectedClients;
        for (int r = 0; r < Recipients.Length; r++)
            if (Recipients[r].Client != null && !ContainsClient(clients, Recipients[r].Client)) Recipients[r] = default;
        foreach (Client client in clients)
        {
            if (client.Connection == null || !VehicleConfigChannel.IsVerified(client)) continue;
            int recipient = -1;
            for (int r = 0; r < Recipients.Length && recipient < 0; r++) if (Recipients[r].Client == client) recipient = r;
            for (int r = 0; r < Recipients.Length && recipient < 0; r++) if (Recipients[r].Client == null) { recipient = r; Recipients[r] = new Recipient { Client = client, Known = new SlotMask() }; }
            for (int first = 0; first < Plugin.VehicleSlotCount; first += 64)
            {
                ulong send = 0;
                for (int i = first; i < Math.Min(first + 64, Plugin.VehicleSlotCount); i++)
                {
                    bool present = Present.Contains(i);
                    if (present && (recipient < 0 || Changed.Contains(i) || !Recipients[recipient].Known.Contains(i))) send |= 1UL << (i - first);
                    if (recipient >= 0)
                    {
                        if (present) Recipients[recipient].Known.Add(i); else Recipients[recipient].Known.Remove(i);
                    }
                }
                while (send != 0)
                {
                    int count = Math.Min(VehiclesPerPacket, System.Numerics.BitOperations.PopCount(send));
                    IWriteMessage message = VostokNet.StartFrame();
                    message.WriteByte((byte)count); message.WriteUInt32(tick);
                    for (int n = 0; n < count; n++)
                    {
                        int i = first + System.Numerics.BitOperations.TrailingZeroCount(send); send &= send - 1;
                        Write(message, Plugin.VehicleAt(i));
                    }
                    VostokNet.SendFrame(StateId, message, client.Connection);
                }
            }
        }
#endif
    }
#if SERVER
    private const int VehiclesPerPacket = 14;
    private const uint KeyframeSends = 30;
    private static bool ContainsClient(System.Collections.Generic.IReadOnlyList<Client> clients, Client target)
    {
        for (int i = 0; i < clients.Count; i++) if (ReferenceEquals(clients[i], target)) return true;
        return false;
    }
    private struct Recipient { internal Client Client; internal SlotMask Known; }
    private static readonly Recipient[] Recipients = new Recipient[64];
    private static readonly SlotMask Present = new(), Changed = new();
    private static ulong[] Hashes = new ulong[Core.VehicleStore.InitialCapacity];

    private static ulong Hash(Item item)
    {
        VehicleTacticalState s = item.GetComponent<VostokVehicleComponent>().Tactical;
        ulong h = 14695981039346656037UL;
        void Mix(ulong value) { h = (h ^ value) * 1099511628211UL; }
        Mix(item.ID); Mix(Plugin.VehicleGeneration(item.ID)); Mix((ulong)item.GetComponent<VostokVehicleComponent>().VehicleTeam);
        Mix(s.HatchOpen ? 1UL : 0); Mix(Unit(s.HatchFraction)); Mix((ulong)s.MachineGunRounds); Mix((ulong)s.MachineGunReserve);
        Mix(Unit(s.MachineGunHeat)); Mix(Angle(s.CommanderAim)); Mix((ulong)s.SmokeRounds); Mix(s.RadioMode); Mix(s.RadioChannel);
        for (int seat = 0; seat < VehicleSeats.Max; seat++) Mix(Unit(s.Concussion[seat] / 3));
        Mix((ulong)Math.Clamp((int)s.WreckAge, 0, ushort.MaxValue));
        Mix(Unit(s.MachineGunReload / Core.VehicleGeometry.For(item).Tactical.ReloadSeconds));
        Mix(Angle(s.TurretYaw)); Mix(Angle(s.TurretTarget)); Mix((ulong)(ushort)Rate(s.TurretRate)); Mix(Angle(s.MachineGunYaw)); Mix(Angle(s.MachineGunPitch));
        Mix(s.MachineGunShotSequence); Mix((ulong)Math.Clamp((int)((s.CookoffAge + 1) * 100), 0, 6100));
        Mix((ulong)s.CookoffStage); Mix((ulong)Math.Clamp(s.CookoffRounds, 0, 255));
        Mix((ulong)(byte)Math.Clamp(s.ProtectionCharges, 0, 255) | (ulong)s.Launcher.Ready << 8 | (ulong)Unit(s.Launcher.Deploy) << 16 | (ulong)Unit(s.Launcher.Reload) << 24 |
            (ulong)Angle(s.Launcher.Elevation) << 32 | (s.Launcher.Commanded ? 1UL << 48 : 0));
        for (int station = 0; station < VehicleAutomaticStations.Count; station++)
        {
            if (s.Automatic((VehicleAutomaticStation)station) is not { } m) { Mix(0); continue; }
            Mix((ulong)m.Belt | (ulong)m.PendingBelt << 8); Mix((uint)m.Ready[0] | (ulong)(uint)m.Ready[1] << 16 | (ulong)(uint)m.Reserve[0] << 32 | (ulong)(uint)m.Reserve[1] << 48);
            Mix(Unit(m.Heat)); Mix(Unit(m.Reload / m.Spec.ReloadSeconds)); Mix(m.Switch > 0 ? 1UL : 0); Mix(m.ShotSequence);
        }
        return h == 0 ? 1 : h;
    }

    private static void Write(IWriteMessage message, Item item)
    {
        VehicleTacticalState s = item.GetComponent<VostokVehicleComponent>().Tactical;
        message.WriteUInt16(item.ID); message.WriteUInt32(Plugin.VehicleGeneration(item.ID));
        message.WriteByte((byte)item.GetComponent<VostokVehicleComponent>().VehicleTeam);
        message.WriteByte(s.HatchOpen ? (byte)1 : (byte)0); message.WriteByte(Unit(s.HatchFraction));
        message.WriteUInt16((ushort)s.MachineGunRounds); message.WriteUInt16((ushort)s.MachineGunReserve);
        message.WriteByte(Unit(s.MachineGunHeat)); message.WriteUInt16(Angle(s.CommanderAim));
        message.WriteByte((byte)s.SmokeRounds); message.WriteByte(s.RadioMode); message.WriteByte(s.RadioChannel);
        for (int seat = 0; seat < VehicleSeats.Max; seat++) message.WriteByte(Unit(s.Concussion[seat] / 3));
        message.WriteUInt16((ushort)Math.Clamp((int)s.WreckAge, 0, ushort.MaxValue));
        message.WriteByte(Unit(s.MachineGunReload / Core.VehicleGeometry.For(item).Tactical.ReloadSeconds));
        message.WriteUInt16(Angle(s.TurretYaw)); message.WriteUInt16(Angle(s.TurretTarget)); message.WriteInt16(Rate(s.TurretRate));
        message.WriteUInt16(Angle(s.MachineGunYaw)); message.WriteUInt16(Angle(s.MachineGunPitch));
        message.WriteUInt16(s.MachineGunShotSequence);
        message.WriteUInt16((ushort)Math.Clamp((int)((s.CookoffAge + 1) * 100), 0, 6100));
        message.WriteByte((byte)s.CookoffStage); message.WriteByte((byte)Math.Clamp(s.CookoffRounds, 0, 255));
        message.WriteByte((byte)Math.Clamp(s.ProtectionCharges, 0, 255)); message.WriteByte(s.Launcher.Ready);
        message.WriteByte(Unit(s.Launcher.Deploy)); message.WriteByte(Unit(s.Launcher.Reload));
        message.WriteUInt16(Angle(s.Launcher.Elevation)); message.WriteByte(s.Launcher.Commanded ? (byte)1 : (byte)0);
        for (int station = 0; station < VehicleAutomaticStations.Count; station++)
        {
            VehicleAutomaticMount m = s.Automatic((VehicleAutomaticStation)station);
            message.WriteByte(m == null ? (byte)0 : (byte)(MountPresent | m.Belt | (m.Switch > 0 ? m.PendingBelt << 1 | (int)MountSwitching : 0)));
            message.WriteUInt16((ushort)(m?.Ready[0] ?? 0)); message.WriteUInt16((ushort)(m?.Ready[1] ?? 0));
            message.WriteUInt16((ushort)(m?.Reserve[0] ?? 0)); message.WriteUInt16((ushort)(m?.Reserve[1] ?? 0));
            message.WriteByte(Unit(m?.Heat ?? 0)); message.WriteByte(m == null ? (byte)0 : Unit(m.Reload / m.Spec.ReloadSeconds));
            message.WriteByte(m == null || m.Spec.SwitchSeconds <= 0 ? (byte)0 : Unit(m.Switch / m.Spec.SwitchSeconds));
            message.WriteUInt16(m?.ShotSequence ?? 0);
        }
    }
#endif
    private const byte MountPresent = 128, MountSwitching = 64;
    private static byte Unit(float value) => (byte)Math.Clamp((int)MathF.Round(value * 255), 0, 255);
    internal static ushort Angle(float angle) => (ushort)Math.Clamp((int)MathF.Round((Microsoft.Xna.Framework.MathHelper.WrapAngle(angle) + MathF.PI) * (65535 / (2 * MathF.PI))), 0, 65535);
    internal static float Angle(ushort value) => value * (2 * MathF.PI / 65535) - MathF.PI;
    private const float RateStep = 1f / 8192;
    private static short Rate(float rate) => (short)Math.Clamp((int)MathF.Round(rate / RateStep), short.MinValue, short.MaxValue);
#if SERVER
    private static void Ignore(IReadMessage message, Client client) { }
    private static void ReceiveCommand(IReadMessage message, Client client)
    {
        if (!active || !VehicleConfigChannel.IsVerified(client) || message.BitPosition < 0 || message.LengthBits - message.BitPosition != 192) return;
        ushort id = message.ReadUInt16(); uint epoch = message.ReadUInt32(), commandSequence = message.ReadUInt32();
        byte action = message.ReadByte(); ushort angle = message.ReadUInt16();
        byte choice = message.ReadByte(); uint selectionSequence = message.ReadUInt32();
        ushort actor = message.ReadUInt16(); uint selectionEpoch = message.ReadUInt32();
        if (actor == 0 || client.Character?.ID != actor || epoch == 0 || epoch != Plugin.VehicleGeneration(id) ||
            action > (byte)VehicleTacticalCommand.Last || Entity.FindEntityByID(id) is not Item item) return;
        VehicleTacticalActions.Execute(client.Character, item, (VehicleTacticalCommand)action, commandSequence, Angle(angle), client, choice, selectionSequence, selectionEpoch);
    }
#else
    private static void Ignore(IReadMessage message) { }
    private struct Snapshot
    {
        internal ushort Id, Rounds, Reserve, Aim, Age, Yaw, Target, GunYaw, GunPitch, ShotSequence, CookoffAge;
        internal short Rate;
        internal uint Epoch;
        internal Concussions Concussion;
        internal Mounts Automatic;
        internal byte Team, Flags, Hatch, Heat, Smoke, Mode, Channel, Reload, CookoffStage, CookoffRounds, Protection, LauncherReady, LauncherRaise, LauncherReload, LauncherCommanded;
        internal ushort LauncherElevation;
    }
    [System.Runtime.CompilerServices.InlineArray(VehicleSeats.Max)]
    private struct Concussions { private byte element; }
    private struct Mount { internal byte Flags, Heat, Reload, Switch; internal ushort Ready0, Ready1, Reserve0, Reserve1, Shot; }
    [System.Runtime.CompilerServices.InlineArray(VehicleAutomaticStations.Count)]
    private struct Mounts { private Mount element; }
    private const int MountBits = 14 * 8;
    private const int RecordBits = 384 + (VehicleSeats.Max - 3) * 8 + VehicleAutomaticStations.Count * MountBits;
    private static void ApplyLauncher(ref Combat.LauncherState launcher, in Snapshot v)
    {
        launcher.Initialised = true;
        launcher.Ready = v.LauncherReady; launcher.Deploy = v.LauncherRaise / 255f; launcher.Reload = v.LauncherReload / 255f;
        launcher.Elevation = Angle(v.LauncherElevation);
        launcher.Commanded = v.LauncherCommanded != 0;
    }

    private static void ReceiveState(IReadMessage message)
    {
        if (!active || !VehicleConfigChannel.IsReady || message.BitPosition < 0 || message.LengthBits - message.BitPosition < 40) return;
        int count = message.ReadByte(); uint tick = message.ReadUInt32();
        if (count is < 1 or > 64 || message.LengthBits - message.BitPosition != count * RecordBits) return;
        Span<Snapshot> snapshots = stackalloc Snapshot[64];
        for (int i = 0; i < count; i++)
        {
            snapshots[i] = new Snapshot { Id = message.ReadUInt16(), Epoch = message.ReadUInt32(), Team = message.ReadByte(), Flags = message.ReadByte(), Hatch = message.ReadByte(), Rounds = message.ReadUInt16(), Reserve = message.ReadUInt16(), Heat = message.ReadByte(), Aim = message.ReadUInt16(), Smoke = message.ReadByte(), Mode = message.ReadByte(), Channel = message.ReadByte() };
            ref Snapshot v = ref snapshots[i];
            for (int seat = 0; seat < VehicleSeats.Max; seat++) v.Concussion[seat] = message.ReadByte();
            v.Age = message.ReadUInt16(); v.Reload = message.ReadByte();
            v.Yaw = message.ReadUInt16(); v.Target = message.ReadUInt16(); v.Rate = message.ReadInt16();
            v.GunYaw = message.ReadUInt16(); v.GunPitch = message.ReadUInt16(); v.ShotSequence = message.ReadUInt16();
            v.CookoffAge = message.ReadUInt16(); v.CookoffStage = message.ReadByte(); v.CookoffRounds = message.ReadByte();
            v.Protection = message.ReadByte(); v.LauncherReady = message.ReadByte(); v.LauncherRaise = message.ReadByte(); v.LauncherReload = message.ReadByte();
            v.LauncherElevation = message.ReadUInt16(); v.LauncherCommanded = message.ReadByte();
            for (int station = 0; station < VehicleAutomaticStations.Count; station++)
                v.Automatic[station] = new Mount { Flags = message.ReadByte(), Ready0 = message.ReadUInt16(), Ready1 = message.ReadUInt16(),
                    Reserve0 = message.ReadUInt16(), Reserve1 = message.ReadUInt16(), Heat = message.ReadByte(), Reload = message.ReadByte(),
                    Switch = message.ReadByte(), Shot = message.ReadUInt16() };
            if (v.CookoffAge > 6100 || v.CookoffStage > 5 || v.LauncherCommanded > 1 || Angle(v.GunPitch) < -.601f || Angle(v.GunPitch) > 1.501f) return;
            if (v.Id == 0 || v.Epoch == 0 || v.Team > 2 || v.Flags > 1 || v.Rounds > 150 || v.Reserve > 1500 || v.Smoke > 24 || v.Mode > 1 || v.Channel is < 1 or > 16) return;
            for (int j = 0; j < i; j++) if (snapshots[j].Id == v.Id) return;
        }
        float age = VehicleNetworkTiming.OneWayDelay;
        for (int i = 0; i < count; i++)
        {
            ref Snapshot v = ref snapshots[i];
            if (Entity.FindEntityByID(v.Id) is not Item item || item.GetComponent<VostokVehicleComponent>() is not { } tracked) continue;
            VehicleTacticalState s = tracked.Tactical;
            if (!s.AcceptSnapshot(v.Epoch, tick)) continue;
            VehicleModuleChannel.TryGet(v.Id, out _);
            int localSeat = VostokVehicleRiderComponent.TryGetSeat(Character.Controlled, out Item ridden, out int seat) && ridden == item ? seat : -1;
            tracked.VehicleTeam = (CharacterTeamType)v.Team;
            s.HatchOpen = v.Flags != 0; s.HatchFraction = v.Hatch / 255f; s.MachineGunRounds = v.Rounds; s.MachineGunReserve = v.Reserve;
            s.MachineGunHeat = v.Heat / 255f; if (localSeat != 2) s.CommanderAim = Angle(v.Aim); s.SmokeRounds = v.Smoke; s.RadioMode = v.Mode; s.RadioChannel = v.Channel;
            for (int occupant = 0; occupant < VehicleSeats.Max; occupant++) s.Concussion[occupant] = v.Concussion[occupant] * (3 / 255f);
            s.WreckAge = v.Age; s.MachineGunReload = v.Reload * (Core.VehicleGeometry.For(item).Tactical.ReloadSeconds / 255f);
            ReconcileTraverse(item, tracked, in v, localSeat, age);
            s.MachineGunShotSequence = v.ShotSequence;
            s.CookoffAge = v.CookoffAge * .01f - 1; s.CookoffStage = v.CookoffStage; s.CookoffRounds = v.CookoffRounds;
            s.ProtectionCharges = v.Protection;
            ApplyLauncher(ref s.Launcher, in v);
            for (int station = 0; station < VehicleAutomaticStations.Count; station++)
                ApplyMount(s.Automatic((VehicleAutomaticStation)station), in v.Automatic[station]);
        }
    }

    private static void ApplyMount(VehicleAutomaticMount m, in Mount v)
    {
        if (m == null || (v.Flags & MountPresent) == 0) return;
        byte belt = (byte)(v.Flags & 1), pending = (byte)(v.Flags >> 1 & 1);
        int belts = m.Spec.Belts.Length;
        if (belt >= belts || pending >= belts || v.Ready0 > m.Spec.Box || v.Ready1 > m.Spec.Box || v.Reserve0 > m.Spec.Reserve || v.Reserve1 > m.Spec.Reserve) return;
        m.Belt = belt; m.PendingBelt = (v.Flags & MountSwitching) != 0 ? pending : belt;
        m.Ready[0] = v.Ready0; m.Ready[1] = belts > 1 ? v.Ready1 : 0;
        m.Reserve[0] = v.Reserve0; m.Reserve[1] = belts > 1 ? v.Reserve1 : 0;
        m.Heat = v.Heat / 255f; m.Reload = v.Reload * (m.Spec.ReloadSeconds / 255f); m.Switch = v.Switch * (m.Spec.SwitchSeconds / 255f);
        m.ShotSequence = v.Shot;
    }
    private static void ReconcileTraverse(Item item, VostokVehicleComponent tracked, in Snapshot v, int localSeat, float age)
    {
        VehicleTacticalState s = tracked.Tactical;
        Core.VehicleTacticalSpec spec = Core.VehicleGeometry.For(item).Tactical;
        bool ownTurret = localSeat == 1 && VehicleFireSupport.Book.ForVehicle(item.ID) is not { AutoLay: true };
        TraverseServo.Reconcile(ref s.TurretYaw, ref s.TurretRate, ref s.TurretTarget, ref s.TurretCorrection, Angle(v.Yaw), v.Rate * RateStep,
            Angle(v.Target), age, ownTurret, spec.TraverseSpeed * tracked.Modules.Health(spec.TraverseModule), spec.TraverseAcceleration,
            s.TraverseEnabled && !tracked.Interaction.HasTraversal);
        bool ownGun = localSeat == 2;
        s.MachineGunYawCorrection.Observe(ref s.MachineGunYaw, Angle(v.GunYaw), ownGun ? MathF.Abs(s.MachineGunRate) * age : 0);
        s.MachineGunPitchCorrection.Observe(ref s.MachineGunPitch, Angle(v.GunPitch), ownGun ? spec.MachineGunElevationSpeed * age : 0, false);
    }

    internal static void Send(Item item, VehicleTacticalCommand command, float aim = 0)
        => TrySend(item, command, aim, out _);

    internal static bool TrySend(Item item, VehicleTacticalCommand command, float aim, out uint sentSequence)
    {
        sentSequence = 0;
        if (item?.GetComponent<VostokVehicleComponent>() is not { } tracked) return false;
        if (GameMain.NetworkMember == null) { sentSequence = ++sequence; return VehicleTacticalActions.Execute(Character.Controlled, item, command, sentSequence, aim); }
        if (!active || !VehicleConfigChannel.IsReady || !tracked.Tactical.HasSnapshot || !VostokNet.IsClientConnected) return false;
        sentSequence = ++sequence;
        IWriteMessage message = VostokNet.StartFrame();
        message.WriteUInt16(item.ID); message.WriteUInt32(tracked.Tactical.Epoch); message.WriteUInt32(sentSequence); message.WriteByte((byte)command); message.WriteUInt16(Angle(aim));
        byte choice = byte.MaxValue; uint choiceSequence = 0;
        if (tracked.Rotor is { } rotor && command is VehicleTacticalCommand.Automatic or VehicleTacticalCommand.Launcher or VehicleTacticalCommand.StoreTrigger)
        {
            choice = (byte)rotor.Stores.DisplayedSelection;
            choiceSequence = rotor.Stores.SelectionChoice.Pending || rotor.Stores.SelectionOwner == Character.Controlled.ID ? rotor.Stores.SelectionChoice.Sequence : 0;
        }
        message.WriteByte(choice); message.WriteUInt32(choiceSequence);
        message.WriteUInt16(Character.Controlled.ID); message.WriteUInt32(tracked.Rotor?.Stores.SelectionEpoch ?? 0);
        VostokNet.SendFrame(CommandId, message);
        if (command == VehicleTacticalCommand.TurretYaw) tracked.Tactical.TurretTarget = TraverseServo.Wrap(aim);
        else if (command == VehicleTacticalCommand.CommanderAim) tracked.Tactical.CommanderAim = TraverseServo.Wrap(aim);
        return true;
    }
#endif
}
