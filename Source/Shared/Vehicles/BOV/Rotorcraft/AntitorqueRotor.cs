using System;
using System.IO;
using System.Xml.Linq;
using Vostok.Vehicles.Core;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Rotorcraft;

internal sealed class AntitorqueRotorSpec
{
    internal readonly RotorSpec Rotor;
    internal readonly Vector3 Axis;
    internal readonly float DriveRatio, YawArm, PedalPitch;

    internal AntitorqueRotorSpec(XElement element, Vector3 centerOfMass, RotorSpec main)
    {
        Rotor = new RotorSpec(element, centerOfMass);
        if (Rotor.Arrangement != RotorArrangement.Conventional) throw new InvalidDataException("Tail rotor must have one disc");
        Axis = new Vector3(VehicleModelData.Number(element, "axisX", -1, 1), VehicleModelData.Number(element, "axisY", -1, 1),
            VehicleModelData.Number(element, "axisZ", -1, 1));
        float length = Axis.Length();
        if (length < .999f || length > 1.001f) throw new InvalidDataException("Tail rotor axis must be a unit vector");
        Axis /= length;
        YawArm = Vector3.Cross(Rotor.Hub, Axis).Y;
        if (MathF.Abs(YawArm) < Rotor.Radius) throw new InvalidDataException("Antitorque rotor has insufficient yaw lever arm");
        DriveRatio = Rotor.NominalSpeed / main.NominalSpeed;
        PedalPitch = VehicleModelData.Number(element, "pedalPitchDegrees", 1, 30) * MathF.PI / 180;
    }
}

internal static class AntitorqueRotor
{
    internal static void Solve(AntitorqueRotorSpec tail, RotorSpec main, in RotorFlow mainFlow, Vector3 mainAxis, Vector3 airBody, Vector3 angularVelocity,
        float rotorSpeed, float pedal, float density, float health, float blades, float dt, bool destroyed, ref float induced,
        out RotorFlow flow, out Vector3 force, out Vector3 moment)
    {
        RotorSpec rotor = tail.Rotor;
        float speed = rotorSpeed * tail.DriveRatio;
        Vector3 air = airBody + Vector3.Cross(angularVelocity, rotor.Hub);
        float axial = Vector3.Dot(air, tail.Axis);
        float inPlane = (air - tail.Axis * axial).Length();
        if (destroyed)
        {
            flow = RotorAerodynamics.Coast(rotor, speed, inPlane, density);
            induced = 0;
            force = -tail.Axis * (axial * MathF.Abs(axial) * .5f * density * rotor.Area * rotor.Solidity * blades * RotorcraftGroundSettling.FlatPlateDrag);
            moment = Vector3.Cross(rotor.Hub, force);
            flow.Power *= Math.Clamp(blades, 0, 1);
            return;
        }
        float balance = main.RotationDirection * mainFlow.Torque * mainAxis.Y / tail.YawArm;
        float sign = balance < 0 ? -1 : 1;
        float tipSpeed = speed * rotor.Radius;
        float inflow = tipSpeed > 1 ? (sign * axial + induced) / tipSpeed : 0;
        float pitch = sign * RotorAerodynamics.CollectiveForThrust(rotor, MathF.Abs(balance), tipSpeed, density,
            tipSpeed > 1 ? inPlane / tipSpeed : 0, inflow);
        pitch += pedal * tail.PedalPitch * MathF.Sign(tail.YawArm);
        pitch = Math.Clamp(pitch, rotor.CollectiveMinimum, rotor.CollectiveMaximum);
        sign = pitch < 0 ? -1 : 1;
        RotorAerodynamics.Solve(rotor, MathF.Abs(pitch), speed, inPlane, sign * axial, density, rotor.Radius * 5, dt, ref induced, out flow);
        flow.Thrust *= sign * RotorcraftFlightModel.RotorShare(health, blades);
        flow.Power *= Math.Clamp(blades, 0, 1) * (1 + 1.5f * (1 - Math.Clamp(health, 0, 1)));
        flow.Torque = speed > .5f ? flow.Power / speed : 0;
        force = tail.Axis * flow.Thrust;
        moment = Vector3.Cross(rotor.Hub, force) - tail.Axis * (rotor.RotationDirection * flow.Torque);
    }
}
