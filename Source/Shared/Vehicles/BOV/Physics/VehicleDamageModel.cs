using System;
using Barotrauma;

namespace Vostok.Vehicles.Physics;

internal readonly struct VehicleDamageState
{
    internal readonly float EngineOutput;
    internal readonly float TransmissionEfficiency;
    internal readonly float SuspensionStiffness;
    internal readonly float TrackGrip;
    internal readonly float BrakeCapacity;
    internal readonly float FrontTyres, MiddleTyres, RearTyres;
    internal float Tyres(int axle) => axle == 0 ? FrontTyres : axle == 1 ? MiddleTyres : RearTyres;

    internal VehicleDamageState(float engineOutput, float transmissionEfficiency,
        float suspensionStiffness, float trackGrip, float brakeCapacity,
        float frontTyres = 1, float middleTyres = 1, float rearTyres = 1)
    {
        EngineOutput = engineOutput;
        TransmissionEfficiency = transmissionEfficiency;
        SuspensionStiffness = suspensionStiffness;
        TrackGrip = trackGrip;
        BrakeCapacity = brakeCapacity;
        FrontTyres = frontTyres; MiddleTyres = middleTyres; RearTyres = rearTyres;
    }
}

internal static class VehicleDamageModel
{
    internal static VehicleDamageState Resolve(Item item)
    {
        if (item == null || item.Removed || item.MaxCondition <= 0f || !float.IsFinite(item.Condition))
        {
            return default;
        }
        return ResolveNormalized(item.Condition / item.MaxCondition);
    }

    internal static VehicleDamageState Resolve(Item item, VehicleModuleState modules)
    {
        VehicleDamageState structure = Resolve(item);
        if (modules == null) { return structure; }
        if (item is not { Removed: false, Condition: > 0 } || !float.IsFinite(item.Condition)) return default;
        VehicleModulePerformance module = modules.ResolvePerformance();
        if (item.GetComponent<VostokVehicleComponent>()?.Spec.Wheeled != null)
            return new VehicleDamageState(module.EngineOutput, module.TransmissionEfficiency,
                structure.SuspensionStiffness, 1, structure.BrakeCapacity,
                modules.Health(VehicleModuleId.LeftTrack), modules.Health(VehicleModuleId.RightTrack), modules.Health(VehicleModuleId.RoadWheels));
        float track = MathF.Min(module.LeftTrackGrip, module.RightTrackGrip);
        float wheels = modules.Health(VehicleModuleId.RoadWheels);

        float push = Clamp(track * 4f, 0f, 1f);
        return new VehicleDamageState(
            module.EngineOutput * push,
            module.TransmissionEfficiency,
            .35f + .65f * wheels,
            MathF.Max(.3f, track * (.4f + .6f * wheels)),
            MathF.Max(.7f, (.65f + .35f * module.TransmissionEfficiency) * (.25f + .75f * track)));
    }

    internal static VehicleDamageState ResolveNormalized(float normalizedCondition)
    {
        if (!float.IsFinite(normalizedCondition)) { return default; }
        float condition = Clamp(normalizedCondition, 0f, 1f);
        if (condition <= 0.015f)
        {
            return new VehicleDamageState(0f, 0.25f, 0.58f, 0.42f, 0.65f);
        }

        float mobility = Smooth01(Clamp((condition - 0.03f) * (1f / 0.67f), 0f, 1f));
        float structure = Smooth01(condition);
        return new VehicleDamageState(
            mobility,
            0.35f + 0.65f * mobility,
            0.62f + 0.38f * structure,
            0.5f + 0.5f * structure,
            0.7f + 0.3f * structure);
    }

    private static float Smooth01(float value) => value * value * (3f - 2f * value);

    private static float Clamp(float value, float minimum, float maximum)
        => value < minimum ? minimum : value > maximum ? maximum : value;
}
