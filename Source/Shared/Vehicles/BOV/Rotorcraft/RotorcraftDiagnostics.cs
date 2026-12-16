using System.Globalization;
using System.Text;

namespace Vostok.Vehicles.Rotorcraft;

internal readonly record struct RotorcraftBodyReading(float X, float Y, float VelocityX, float VelocityY, float Rotation, float AngularVelocity, bool Awake,
    float GearHealth, float HydraulicsHealth, float UpperRotorHealth, float LowerRotorHealth, bool Master, int HullContacts);

internal static class RotorcraftDiagnostics
{
    internal static bool Streaming;

    internal static string Describe(int id, RotorcraftRuntime runtime, in RotorcraftBodyReading body)
    {
        var text = new StringBuilder();
        RotorcraftState state = runtime.State;
        RotorcraftReport report = runtime.Report;
        string F(float value) => value.ToString("0.###", CultureInfo.InvariantCulture);
        text.Append("rotorcraft ").Append(id).Append(": pos ").Append(F(body.X)).Append(',').Append(F(body.Y)).Append(" vel ").Append(F(body.VelocityX)).Append(',').Append(F(body.VelocityY))
            .Append(" tilt ").Append(F(body.Rotation)).Append(" rad rate ").Append(F(body.AngularVelocity)).Append(" rad/s awake ").Append(body.Awake).Append(" hullContacts ").Append(body.HullContacts).AppendLine();
        text.Append("  master ").Append(body.Master).Append(" engines ").Append(state.Power.Engine0.Mode).Append('/').Append(state.Power.Engine1.Mode).Append(" aux ").Append(F(state.Power.Auxiliary))
            .Append(" rotor ").Append(F(state.Power.RotorSpeed / runtime.Spec.Rotor.NominalSpeed * 100f)).Append("% clearance ").Append(F(report.Coaxial.Clearance)).Append(" m of ").Append(F(runtime.Spec.Rotor.Separation)).AppendLine();
        text.Append("  weightOnWheels ").Append(report.WeightOnWheels).Append(" gearLoad ").Append(F(report.GearLoad)).Append(" N gearDamage ").Append(F(report.GearDamage)).Append(" resonance ").Append(F(report.Resonance))
            .Append(" pressure ").Append(F(state.Gear.Pressure)).Append(" selector ").Append(state.Gear.Selector).Append(" gearDown ").Append(runtime.GearDown).AppendLine();
        text.Append("  modules: gear ").Append(F(body.GearHealth)).Append(" hydraulics ").Append(F(body.HydraulicsHealth)).Append(" upper ").Append(F(body.UpperRotorHealth)).Append(" lower ").Append(F(body.LowerRotorHealth)).AppendLine();
        for (int i = 0; i < runtime.Spec.Gear.Length; i++)
        {
            GearLegState leg = state.Gear.Legs[i];
            text.Append("  leg ").Append(i).Append(": position ").Append(F(leg.Position)).Append(" stroke ").Append(F(leg.Stroke)).Append('/').Append(F(runtime.Spec.Gear[i].Strut.Travel)).Append(" load ").Append(F(leg.Load))
                .Append(" ultimate ").Append(F(runtime.Spec.Gear[i].Strut.UltimateLoad)).Append(" locks ").Append(leg.Locks).Append(" faults ").Append(leg.Faults)
                .Append(" force ").Append(F(report.GearForces[i].X)).Append(',').Append(F(report.GearForces[i].Y)).AppendLine();
        }
        return text.ToString();
    }
}
