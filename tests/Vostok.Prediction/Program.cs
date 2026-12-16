using System;
using System.Globalization;
using Vostok.Core;
using Vostok.Weather;
using Vostok.Weather.Snow;
using Vostok.Vehicles.Physics;

// No GameMain or socket. Exercise two real fields under the same externally
// prescribed normal load until the next journal boundary. No contact mocks.
internal static class PredictionChecks
{
    private const float Radius = .596f, Width = .72f, Dt = 1f / 60, Force = 31392f;
    private const float MaxStaticError = .0015f;
    private const float MaxMovingError = SnowTopology.NodeSpacing * .25f;
    private const double MaxMassError = 1e-6;

    private static void Main()
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        int failed = 0;
        foreach (float grade in new[] {0, 16.7f, -16.7f, 28.3f, -28.3f})
        {
            var slope = MathF.Tan(grade * MathF.PI / 180);
            var grid = new WeatherGrid(new WeatherRect(-12, -10, 12, 10), .12f, 100000);
            grid.PaintConvex([new Vec2(-10, -8),new Vec2(10, -8),
                new Vec2(10, 10 * slope),new Vec2(-10, -10 * slope)], snowSurfaceId: 1);
            grid.Seal();
            var topology = SnowTopology.Build(grid);
            if (!Underbody(topology, grade)) ++failed;
            foreach (float speed in new[] {0, 2.5f, -2.5f})
            {
                var authority = new SnowField(topology);
                var predicted = new SnowField(topology);
                authority.Initialize(.4f, 160);
                predicted.Initialize(.4f, 160);
                var state = predicted.ComputeStateChecksum();
                var wire = predicted.ComputeWireChecksum();
                double initialMass = Mass(predicted), carried = 0;
                float high = 0, first = 0, auth = 0, pred = 0;
                for (int tick = 0; tick < SnowJournal.Interval; tick++)
                {
                    float x = speed * Dt * tick / MathF.Sqrt(1 + slope * slope);
                    var bed = new Vec2(x, slope * x);
                    predicted.StepClientPredictionDecay(Dt);
                    auth = Stamp(authority, false, bed, slope, speed, out var lifted);
                    pred = Stamp(predicted, true, bed, slope, speed, out var visual);
                    carried += lifted.Mass;
                    if (tick == 0) first = auth;
                    high = MathF.Max(high, MathF.Abs(auth - pred));
                    if (visual.Mass != 0 || state != predicted.ComputeStateChecksum()
                        || wire != predicted.ComputeWireChecksum() || Mass(predicted) != initialMass)
                        throw new InvalidOperationException("Prediction mutated authoritative field or inventory.");
                }
                double massError = Math.Abs(Mass(authority) + carried - initialMass);
                if (!double.IsFinite(massError) || massError > MaxMassError) throw new InvalidOperationException($"Mass error {massError} kg/m.");
                // Limit moving error to a quarter of the 4 cm terrain spacing.
                // Exact parity is not expected: the server transports real grains.
                float tolerance = speed == 0 ? MaxStaticError : MaxMovingError;
                bool mismatch = !float.IsFinite(high) || high > tolerance;
                if (mismatch) ++failed;
                string verdict = mismatch ? "FAIL" : "PASS";
                Console.WriteLine($"{verdict} slope={grade:F1}deg speed={speed:F1}m/s first={first*1000:F3}mm authority={auth*1000:F3}mm predicted={pred*1000:F3}mm peakDiff={high*1000:F3}mm massError={massError:G3}kg/m");
            }
        }
        if (failed != 0) throw new InvalidOperationException($"{failed} cases exceeded static {MaxStaticError*1000} mm, moving {MaxMovingError*1000} mm or belly {MaxBellyError} N over {SnowJournal.Interval} ticks");
        Console.WriteLine($"PASS static threshold {MaxStaticError*1000}mm, moving threshold {MaxMovingError*1000}mm, belly threshold {MaxBellyError}N, per-tick prediction isolation, mass conservation, {SnowJournal.Interval} ticks/run.");
    }

    private const float MaxBellyError = 1;

    // Matching the imprinted outline alone is insufficient: the next normal
    // reaction depends on density after irreversible compression.
    private static bool Underbody(SnowTopology topology, float grade)
    {
        var authority = new SnowField(topology);
        var predicted = new SnowField(topology);
        authority.Initialize(.4f, 160);
        predicted.Initialize(.4f, 160);
        var state = predicted.ComputeStateChecksum();
        var wire = predicted.ComputeWireChecksum();
        var point = new Vec2(0, .27f);
        double initial = Mass(predicted);
        float max = 0, auth = 0, pred = 0;
        for (int tick = 0; tick < SnowJournal.Interval; tick++)
        {
            predicted.StepClientPredictionDecay(Dt);
            if (!authority.ReadBelly(point, false, out var a) || !predicted.ReadBelly(point, true, out var p))
                throw new InvalidOperationException("Missing stationary underbody contact.");
            auth = a.Reaction(1.2f, 0, 1f / 9600, Dt);
            pred = p.Reaction(1.2f, 0, 1f / 9600, Dt);
            if (!(auth > 0) || !(pred > 0) || !float.IsFinite(auth + pred))
                throw new InvalidOperationException("Invalid underbody reaction.");
            max = MathF.Max(max, MathF.Abs(auth - pred));
            float cut = authority.StampBelly(point, .35f, point.Y, 0, Dt, false);
            float visual = predicted.StampBelly(point, .35f, point.Y, 0, Dt, true);
            if (tick == 0 && (!(cut > 0) || !(visual > 0)))
                throw new InvalidOperationException("Underbody did not compact the surface.");
            if (state != predicted.ComputeStateChecksum() || wire != predicted.ComputeWireChecksum()
                || Mass(predicted) != initial || Math.Abs(Mass(authority) - initial) > MaxMassError)
                throw new InvalidOperationException("Static underbody changed canonical prediction or lost mass.");
        }
        string verdict = max <= MaxBellyError ? "PASS" : "FAIL";
        Console.WriteLine($"{verdict} belly slope={grade:F1}deg authority={auth:F3}N predicted={pred:F3}N peakDiff={max:F3}N");
        return max <= MaxBellyError;
    }

    private static double Mass(SnowField field)
    {
        double sum = 0;
        for (int i = 0; i < field.Count; ++i) sum += field.Mass(i);
        return sum;
    }

    private static float Stamp(SnowField field, bool predicted, Vec2 bed, float slope, float speed, out SnowPayload pickup)
    {
        Span<TyreColumn> columns = stackalloc TyreColumn[TyreColumn.Capacity];
        int n = field.ReadTyre(bed, Radius, predicted, columns);
        if (n <= 0) throw new InvalidOperationException("Missing snow contact.");
        Span<WheelSpring> springs = stackalloc WheelSpring[1];
        springs[0] = new WheelSpring { Length = .1f, Rest = .5f, MaxTravel = .65f, BumpLength = .05f,
            Rate = 1e6f, Support = 1, Width = Width, TravelX = speed, Maximum = Force, ColumnCount = n };
        Span<WheelSupport> result = stackalloc WheelSupport[1];
        WheelSupportSolver.Solve(springs, [0f], columns, result, Dt);
        var contact = result[0];
        if (!float.IsFinite(contact.Height) || !(contact.SnowLoad > 0) || !(contact.HalfLength > 0))
            throw new InvalidOperationException("Invalid solved support.");
        var normal = new Vec2(-slope, 1) / MathF.Sqrt(1 + slope * slope);
        float slip = MathF.Sign(speed) * .6f;
        var patch = new WheelSnowLoad(contact.HalfLength, Width, contact.SnowLoad, Dt, contact.Sinkage, slip,
            speed == 0 ? 0 : 65f, speed * Dt, speed == 0 ? 0 : 35f, normal, normal.Y, true, Radius);
        SnowContacts.RollVehicleWheel(field, bed, in patch, predicted, out pickup);
        return contact.Height;
    }
}
