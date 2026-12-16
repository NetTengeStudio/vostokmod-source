using System;
using Barotrauma;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Input;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

internal sealed class VehicleTacticalState
{
    internal bool HatchOpen;
    internal float HatchFraction, MachineGunHeat, MachineGunCooldown, MachineGunReload;
    internal float MachineGunBloom, AutomaticBloom;
    internal float CommanderAim, WreckAge;
    internal bool DestructionReported;
    internal float MachineGunYaw, MachineGunPitch, MachineGunRate;
    internal float MachineGunClimb;
    internal readonly VehicleRecoil Recoil;

    internal void KickMachineGun(float strength)
    {
        Recoil.Fire(RecoilStation.Commander, strength);
        MachineGunClimb = MathF.Min(.045f, MachineGunClimb + .0026f * strength);
        MachineGunBloom = VehicleBulletDispersion.Grow(MachineGunBloom);
    }
    internal ushort MachineGunShotSequence;
    internal float WorldMachineGunYaw => WorldTurretYaw + MachineGunYaw;
    internal float CookoffAge = -1;
    internal int CookoffStage, CookoffRounds, PresentedCookoffStage;
    internal bool TurretRetained;
    internal int ProtectionCharges;
    internal readonly int[] SectorCharges = new int[2];
    internal readonly float[] SectorRearm = new float[2];
    internal readonly OwnerStateStore<Item, DetectionTrack> ProtectionTracks = new();
    internal Combat.LauncherState Launcher;
    internal float TurretYaw, TurretTarget, TurretRate;
    internal TraverseServo.Correction TurretCorrection, MachineGunYawCorrection, MachineGunPitchCorrection;
    internal float WorldTurretYaw => tracked.Steering.Heading + TurretYaw;
    internal bool GunAligned
    {
        get
        {
            if (tracked.Rotor is not { } rotor)
                return MathF.Abs(MathF.Sin(WorldTurretYaw)) < .03f && MathF.Abs(MathHelper.WrapAngle(TurretTarget-TurretYaw)) < .025f;
            Vector3 axis=rotor.State.Attitude.ToWorld(tracked.Spec.Geometry.Gun.BodyDirection(TurretYaw,Plugin.GetLocalGunElevation(owner.ID)));
            return MathF.Abs(axis.Z)<=MathF.Max(1e-6f, MathF.Sin(rotor.Spec.GunAzimuth)) && axis.X*axis.X+axis.Y*axis.Y>.01f;
        }
    }
    internal int MachineGunRounds = 150, MachineGunReserve = 450, SmokeRounds = 6;
    internal byte RadioMode, RadioChannel = 1;
    internal uint Revision;
    private OwnerSnapshotClock snapshotClock;
    internal uint Epoch => snapshotClock.Epoch;
    internal bool HasSnapshot => snapshotClock.Initialized;
    internal VehicleLaserQuery MachineGunQuery;
    private readonly OwnerStateStore<Character, CommandSequenceState> receipts = new();
    internal float HatchCooldown, SmokeCooldown, RadioCooldown;
    internal const float TriggerLease = .35f;
    internal readonly float[] TriggerHeld = new float[VehicleAutomaticStations.Count];
    internal readonly float[] Concussion = new float[VehicleSeats.Max];
    private readonly Item owner;
    private readonly VostokVehicleComponent tracked;
    private VehicleAutomaticMount[] automatic;
    internal VehicleTacticalState(Item owner, VostokVehicleComponent tracked)
    {
        this.owner = owner;
        this.tracked = tracked;
        Recoil = new VehicleRecoil(VehicleGeometry.For(owner).Tactical);
        RearmProtection();
    }

    internal VehicleAutomaticMount Automatic(VehicleAutomaticStation station)
    {
        if (automatic == null)
        {
            VehicleGeometry geometry = VehicleGeometry.For(owner);
            automatic = new VehicleAutomaticMount[VehicleAutomaticStations.Count];
            for (int i = 0; i < automatic.Length; i++)
                if (geometry.Automatic[i] is { } spec) automatic[i] = new VehicleAutomaticMount((VehicleAutomaticStation)i, spec);
        }
        return automatic[(int)station];
    }

    internal bool HasAutomaticRounds =>
        Automatic(VehicleAutomaticStation.Main)?.HasRounds == true || Automatic(VehicleAutomaticStation.Coaxial)?.HasRounds == true;

    internal void EmptyAutomaticBelts()
    {
        Automatic(VehicleAutomaticStation.Main)?.Empty();
        Automatic(VehicleAutomaticStation.Coaxial)?.Empty();
    }
    internal void ResetSnapshot() { snapshotClock = default; TurretCorrection = MachineGunYawCorrection = MachineGunPitchCorrection = default; }
    internal bool AcceptSnapshot(uint epoch, uint sequence) => snapshotClock.Accept(epoch, sequence);
    internal bool AcceptSequence(Character character, uint sequence, VehicleTacticalCommand command, object authority, out bool updateAim)
    {
        updateAim = false;
        if (character == null) return false;
        ref CommandSequenceState state = ref receipts.GetOrAdd(character);
        if (!state.Accept(authority, sequence, (byte)VehicleTacticalCommands.SequenceLane(command))) return false;
        if (command == VehicleTacticalCommand.MachineGun)
            updateAim = state.Accept(authority, sequence, (byte)VehicleTacticalSequenceLane.CommanderAim);
        return true;
    }
    internal void Concuss(int seat, float amount)
    {
        if ((uint)seat >= (uint)VehicleGeometry.For(owner).SeatCount || !float.IsFinite(amount) || amount <= 0) return;
        Concussion[seat] = Math.Clamp(Concussion[seat] + amount, 0, 3);
        Character occupant = VostokVehicleRiderComponent.Occupant(owner, seat);
        occupant?.SetStun(MathF.Min(1.5f, Concussion[seat] * .6f));
        Revision++;
    }
    internal void Step(float dt)
    {
        if (!float.IsFinite(dt) || dt <= 0) return;
        dt = MathF.Min(dt, .1f);
        VehicleTacticalSpec spec = VehicleGeometry.For(owner).Tactical;
        HatchCooldown = MathF.Max(0, HatchCooldown - dt);
        SmokeCooldown = MathF.Max(0, SmokeCooldown - dt);
        RadioCooldown = MathF.Max(0, RadioCooldown - dt);
        HatchFraction = Math.Clamp(HatchFraction + (HatchOpen ? dt : -dt) / spec.HatchSeconds, 0, 1);
        AdvanceTraverse(dt, spec);
        AdvanceMachineGun(dt, spec);
        MachineGunCooldown = MathF.Max(0, MachineGunCooldown - dt);
        MachineGunHeat = MathF.Max(0, MachineGunHeat - dt * spec.GunCooling);
        AutomaticBloom = VehicleBulletDispersion.Recover(AutomaticBloom, dt);
        if (MachineGunReload > 0)
        {
            MachineGunReload = MathF.Max(0, MachineGunReload - dt);
            if (MachineGunReload == 0)
            {
                int count = Math.Max(0, Math.Min(spec.GunCapacity - MachineGunRounds, MachineGunReserve));
                MachineGunRounds += count; MachineGunReserve -= count; Revision++;
            }
        }
        for (int station = 0; station < VehicleAutomaticStations.Count; station++)
        {
            Automatic((VehicleAutomaticStation)station)?.Step(dt, TriggerHeld[station] > 0f);
            TriggerHeld[station] = MathF.Max(0, TriggerHeld[station] - dt);
        }
        for (int seat = 0; seat < Concussion.Length; seat++) Concussion[seat] = MathF.Max(0, Concussion[seat] - dt * spec.ConcussionRecovery);
        WreckAge = KnockedOut() ? WreckAge + dt : 0;
        VehicleCookoff.Step(owner, tracked, dt);
        VehicleMissileLauncher.Step(owner, tracked, dt);
        for (int i = receipts.Count - 1; i >= 0; i--) if (receipts.OwnerAt(i).Removed) receipts.RemoveAt(i);
        if (ProtectionCharges <= 0 || tracked == null || !tracked.IgnitionOn &&
            tracked.Modules.Health(VehicleModuleId.Electrical) <= .2f) ProtectionTracks.Clear();
        else
            for (int i = ProtectionTracks.Count - 1; i >= 0; i--)
                if (ProtectionTracks.OwnerAt(i) is not { Removed: false, HiddenInGame: false }) ProtectionTracks.RemoveAt(i);
        SectorRearm[0] = MathF.Max(0f, SectorRearm[0] - dt);
        SectorRearm[1] = MathF.Max(0f, SectorRearm[1] - dt);
    }
    internal int ProtectionMissing
    {
        get
        {
            if (VehicleGeometry.For(owner).Tactical.ActiveProtection == VehicleActiveProtectionKind.None) return 0;
            return ActiveProtectionSpec.Arena.Charges - SectorCharges[0] - SectorCharges[1];
        }
    }

    internal void ReloadProtection(int launchers)
    {
        if (launchers <= 0 || ProtectionMissing <= 0) return;
        ActiveProtectionSpec spec = ActiveProtectionSpec.Arena;
        for (int sector = 0; sector < 2 && launchers > 0; sector++)
        {
            int room = spec.ChargesIn((ActiveProtectionSector)sector) - SectorCharges[sector];
            int fill = Math.Min(room, launchers);
            SectorCharges[sector] += fill; launchers -= fill;
        }
        ProtectionCharges = SectorCharges[0] + SectorCharges[1];
        Revision++;
    }

    internal void RearmProtection()
    {
        bool fitted = VehicleGeometry.For(owner).Tactical.ActiveProtection != VehicleActiveProtectionKind.None;
        ActiveProtectionSpec spec = ActiveProtectionSpec.Arena;
        SectorCharges[0] = fitted ? spec.FrontCharges : 0;
        SectorCharges[1] = fitted ? spec.RearCharges : 0;
        ProtectionCharges = SectorCharges[0] + SectorCharges[1];
        ProtectionTracks.Clear();
    }

    private bool KnockedOut()
    {
        if (owner.Condition <= 0) return true;
        if (owner.Condition > owner.MaxCondition * .5f) return false;
        for (int seat = 0; seat < VehicleSeats.Stations; seat++)
            if (VostokVehicleRiderComponent.Occupant(owner, seat) is { IsDead: false }) return false;
        return true;
    }
    internal void PredictPose(float dt)
    {
        if (!float.IsFinite(dt) || dt <= 0) return;
        VehicleTacticalSpec spec = VehicleGeometry.For(owner).Tactical;
        dt = MathF.Min(dt, .1f);
        HatchFraction = Math.Clamp(HatchFraction + (HatchOpen ? dt : -dt) / spec.HatchSeconds, 0, 1);
        AdvanceTraverse(dt, spec);
        AdvanceMachineGun(dt, spec);
        TurretYaw = TraverseServo.Wrap(TurretYaw + TurretCorrection.Take(dt));
        MachineGunYaw = TraverseServo.Wrap(MachineGunYaw + MachineGunYawCorrection.Take(dt));
        MachineGunPitch += MachineGunPitchCorrection.Take(dt);
        MachineGunReload = MathF.Max(0, MachineGunReload - dt);
        for (int station = 0; station < VehicleAutomaticStations.Count; station++)
            Automatic((VehicleAutomaticStation)station)?.Predict(dt);
    }
    internal bool TraverseEnabled
    {
        get
        {
            VehicleTacticalSpec spec = tracked.Spec.Geometry.Tactical;
            return owner.Condition > 0 && !tracked.TurretDetached &&
                tracked.Modules.Health(VehicleModuleId.Turret) > .1f &&
                TraverseServo.DriveEnabled(spec.TraverseRequiresPower,
                    !spec.TraverseRequiresPower || VehicleSensorSystem.Supply(owner, tracked, out _), tracked.Modules.Health(spec.TraverseModule)) &&
                VehicleBoardingService.HatchOpening(owner, 1) <= 0 && VehicleBoardingService.HatchOpening(owner, 2) <= 0;
        }
    }
    private void AdvanceTraverse(float dt, VehicleTacticalSpec spec)
    {
        if (tracked.Spec.Geometry.Gun.Fixed) { TurretTarget = TurretYaw = TurretRate = 0f; TurretCorrection = default; return; }
        if (tracked.Interaction.HasTraversal) { TurretRate = 0; return; }
        float drive = tracked.Modules.Health(spec.TraverseModule);
        TraverseServo.Step(ref TurretYaw, ref TurretRate, TurretTarget, spec.TraverseSpeed * drive, spec.TraverseAcceleration, dt, TraverseEnabled);
    }
    internal void MachineGunTarget(out float yaw, out float pitch) => MachineGunTarget(CommanderAim, out yaw, out pitch);
    internal void MachineGunTarget(float aim, out float yaw, out float pitch)
    {
        Vector2 local = Vector2.TransformNormal(new Vector2(MathF.Cos(aim), MathF.Sin(aim)),
            Matrix.CreateRotationZ(-owner.body.Rotation));
        yaw = MathHelper.WrapAngle((local.X <= 0 ? 0 : MathF.PI) - WorldTurretYaw);
        VehicleTacticalSpec spec = VehicleGeometry.For(owner).Tactical;
        pitch = Math.Clamp(MathF.Atan2(local.Y, MathF.Abs(local.X)), -spec.MachineGunDepression, spec.MachineGunElevation);
    }
    internal bool MachineGunEnabled
    {
        get
        {
            VehicleTacticalSpec spec = tracked.Spec.Geometry.Tactical;
            return spec.CommanderGun && owner is { Removed: false, Condition: > 0, body: { Enabled: true } } &&
                !tracked.TurretDetached && !tracked.Interaction.HasTraversal &&
                TraverseServo.DriveEnabled(spec.MachineGunRequiresPower,
                    !spec.MachineGunRequiresPower || VehicleSensorSystem.Supply(owner, tracked, out _),
                    spec.MachineGunModule is { } module ? tracked.Modules.Health(module) : 1f);
        }
    }
    private void AdvanceMachineGun(float dt, VehicleTacticalSpec spec)
    {
        MachineGunClimb *= MathF.Exp(-4.2f * dt);
        MachineGunBloom = VehicleBulletDispersion.Recover(MachineGunBloom, dt);
        if (!MachineGunEnabled) { MachineGunRate = 0; return; }
        MachineGunTarget(out float target, out float pitch);
        if (!HatchOpen && !spec.RemoteMount || MachineGunReload > 0) { target = 0; pitch = 0; }
        float error = MathHelper.WrapAngle(target - MachineGunYaw);
        float rate = MathF.Sign(error) * MathF.Min(spec.MachineGunTraverseSpeed,
            MathF.Sqrt(2 * spec.MachineGunTraverseAcceleration * MathF.Abs(error)));
        MachineGunRate += Math.Clamp(rate - MachineGunRate, -spec.MachineGunTraverseAcceleration * dt, spec.MachineGunTraverseAcceleration * dt);
        float step = MachineGunRate * dt;
        if (MathF.Abs(step) >= MathF.Abs(error)) { MachineGunYaw = target; MachineGunRate = 0; }
        else MachineGunYaw = MathHelper.WrapAngle(MachineGunYaw + step);
        MachineGunPitch += Math.Clamp(pitch - MachineGunPitch, -spec.MachineGunElevationSpeed * dt, spec.MachineGunElevationSpeed * dt);
    }
}
