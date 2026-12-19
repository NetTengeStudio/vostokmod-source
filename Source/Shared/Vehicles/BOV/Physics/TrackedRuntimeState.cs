namespace Vostok.Vehicles.Physics;

internal struct TrackedDriveState
{
    internal float[] SurfaceGrip;
    internal float[] SurfaceRollingResistance;
    internal byte SurfaceContactMask;
    internal float BeltSpeed;
    internal float EngineRpm;
    internal float EnginePowerFraction;
    internal float FuelDemand;
    internal float LastTraction;
    internal float ShiftTimer;
    internal float GearHoldTime;
    internal sbyte PendingGear;
    internal float Clutch;
    internal sbyte Gear;
    internal float EngineTorque, ClutchTorque, AppliedBrake, FuelRack;
    internal Vostok.Vehicles.Core.WheelDriveBuffer Wheels;
    internal bool WheelsInitialized, LowRange;
    internal WheelContact[] WheelContacts;
    internal Vostok.Weather.Snow.TyreTrailBuffer TyreTrails;
    internal bool WheeledInitialized;
    internal float WheeledEmptyMass;
    internal Microsoft.Xna.Framework.Vector2 WheeledEmptyCenter;
    internal float BogieArticulation, BogieRate, DepthSpeed, CorneringForce;

    internal void Reset()
    {
        SurfaceGrip ??= new float[Vostok.Vehicles.Core.TrackedLayout.MaxRoadWheels];
        SurfaceRollingResistance ??= new float[Vostok.Vehicles.Core.TrackedLayout.MaxRoadWheels];
        System.Array.Fill(SurfaceGrip, 1f);
        System.Array.Fill(SurfaceRollingResistance, 1f);
        if (WheelContacts != null) System.Array.Clear(WheelContacts);
        SurfaceContactMask = 0;
        TyreTrails = default;
        BeltSpeed = 0f;
        EngineRpm = 0f;
        EnginePowerFraction = 0f;
        FuelDemand = 0f;
        LastTraction = 0f;
        ShiftTimer = 0f;
        GearHoldTime = 0f;
        PendingGear = 0;
        Clutch = 0f;
        Gear = 0;
        EngineTorque = ClutchTorque = AppliedBrake = FuelRack = 0;
        BogieArticulation = BogieRate = DepthSpeed = CorneringForce = 0f;
        WheeledInitialized = false;
        Wheels = default;
        WheelsInitialized = LowRange = false;
    }
}

internal struct VehicleTelemetry
{
    internal ulong WheelSnow;
    internal ulong WheelSpeeds;
    internal ushort Powertrain;
    internal float EngineTemperatureC, BarrelTemperatureC;
    internal uint PackedSurfaces;
    internal ulong PackedLoads;
    internal ulong PackedCompressions;
    internal byte ContactMask;
    internal byte ContactCount;
    internal sbyte Gear;
    internal float TotalLoad;
    internal float AverageGroundSpeed;
    internal float BeltSpeed;
    internal float EngineRpm;
    internal float Clutch;
    internal float Brake;
    internal float DriveSlip;
    internal float TotalTraction;
    internal float EngineLoad;
    internal byte FuelPercent;

    internal void Clear()
    {
        WheelSnow = 0;
        WheelSpeeds = 0;
        Powertrain = 0;
        EngineTemperatureC = BarrelTemperatureC = 10f;
        PackedSurfaces = 0;
        PackedLoads = 0;
        PackedCompressions = 0;
        ContactMask = 0;
        ContactCount = 0;
        Gear = 0;
        TotalLoad = 0f;
        AverageGroundSpeed = 0f;
        BeltSpeed = 0f;
        EngineRpm = 0f;
        Clutch = 0f;
        Brake = 0f;
        DriveSlip = 0f;
        TotalTraction = 0f;
        EngineLoad = 0f;
        FuelPercent = byte.MaxValue;
    }
}
