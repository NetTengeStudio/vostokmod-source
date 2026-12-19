using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Barotrauma;
using Barotrauma.Items.Components;
using Vostok.Vehicles.Input;
#if SERVER
using Barotrauma.Networking;
#endif
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Damage;
using FarseerPhysics;
using FarseerPhysics.Common;
using FarseerPhysics.Dynamics;
using FarseerPhysics.Dynamics.Contacts;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct HotVehicleStepState
{
    internal VehicleSpec Spec;
    internal VehicleTelemetry Telemetry;
    internal TrackedDriveState Drive;
    internal Vector2 OriginalLocalCenter;
    internal float OriginalMass;
    internal float OriginalInertia;
    internal float TrackPhase;
    internal float WeaponCooldown;
    internal float WeaponCycle;
    internal float TurretPitch;
    internal float TurretVelocity;
    internal ushort LastDriverId;
    internal ushort LastGunnerId;
    internal sbyte TurretTarget;
    internal byte QueuedWeaponMode;
    internal byte PendingWeaponFire;
    internal byte PendingWeaponSpawn;
    internal byte HasOriginalFixtures;
    internal byte LastPresentationSequence;
    internal byte TurretAimSequence;
    internal byte WeaponSequence;
    internal byte RangeSequence, HasRangeSequence;
    internal uint LastRangeCommandTick;
    internal float LastCondition;

    internal void ResetHotRuntime()
    {
        Drive.Reset();
        Telemetry.Clear();
        TrackPhase = 0f;
        WeaponCooldown = 0f; WeaponCycle = 0f;
        TurretPitch = 0f;
        TurretVelocity = 0f;
        LastDriverId = 0;
        LastGunnerId = 0;
        TurretTarget = 0;
        QueuedWeaponMode = 0;
        PendingWeaponFire = 0;
        PendingWeaponSpawn = 0;
        LastPresentationSequence = 0;
        TurretAimSequence = 0;
        WeaponSequence = 0;
        RangeSequence = HasRangeSequence = 0;
        LastRangeCommandTick = 0;
        LastCondition = 0f;
    }
}

[StructLayout(LayoutKind.Sequential)]
internal struct VehicleSlotRefs
{
    internal Item Item;
    internal Controller Driver;
    internal Controller Gunner;
    internal VostokVehicleFuelComponent Fuel;
    internal VostokVehicleWeaponComponent Weapon;
    internal VostokVehicleComponent Tracked;
    internal VehicleFireControl FireControl;
#if SERVER
    internal Client InputOwner;
#endif
#if CLIENT
    internal VehicleInputSender InputSender;
#endif
}

[StructLayout(LayoutKind.Sequential)]
internal struct ColdVehicleBindingState
{
    internal float CollisionDirection, CollisionScale, CollisionLongitudinal;
    internal Body GunBody;
    internal Fixture[] HullFixtures;
    internal ProjectedHull RotorHull;
    internal GroundVehiclePayload GroundPayload;
    internal GroundVehicleImpact GroundImpact;
    internal float[] WalkableTops;
    internal BodyType SavedBodyType;
    internal bool RemoteBody;
    internal bool TurretDetached;
    internal bool WreckCollision;
    internal float SavedMass, SavedGravityScale;
    internal float SavedInertia;
    internal Vector2 SavedLocalCenter;
    internal Fixture[] OriginalFixtures;
    internal Category OriginalCategories;
    internal Category OriginalCollisionMasks;
}
