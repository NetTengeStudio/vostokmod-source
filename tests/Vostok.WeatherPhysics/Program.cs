using System;
using System.Globalization;
using Vostok.Core;
using Vostok.Weather;
using Vostok.Weather.Snow;

internal static class Program
{
    private const int Capacity = 4096;
    private static readonly WeatherRect View = new(-15, -10, 15, 10);
    private static readonly WeatherState Storm = new()
    {
        Snowfall = .85f, Drifting = .6f, WindSpeed = 17, Wind = new Vec2(17, -.4f),
        Gustiness = .68f, Temperature = -33, Humidity = .72f, Cloud = .86f
    };

    private static int passed;
    private static void Expect(bool ok, string why)
    {
        if (!ok) throw new InvalidOperationException(why);
    }

    private static void Pass(string result)
    {
        passed++;
        Console.WriteLine($"PASS {passed:00}  {result}");
    }

    private static void Main()
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        Clock();
        Camera();
        DriftThroughView();
        Shelter();
        Quality();
        Transfer();
        HotPath();
        Console.WriteLine($"PASS {passed} production-kernel scenarios. No game or graphics device invoked.");
    }

    private static (int Count, SnowParticle[] Data) Sample(SnowVolume volume, in WeatherRect view)
    {
        var data = new SnowParticle[volume.Capacity];
        int n = volume.Collect(view, data);
        Expect(n > 80 && n <= volume.Capacity, "Unexpected number of visible samples.");
        return (n, data);
    }

    private static void Clock()
    {
        (int Count, SnowParticle[] Data) reference = default;
        float maxError = 0;
        foreach (int hz in new[] { 30, 60, 120, 144 })
        {
            var volume = new SnowVolume(Capacity, 42);
            for (int i = 0; i < hz * 4; i++)
            {
                var state = Storm;
                if (i >= hz * 2) state.Wind = new Vec2(-11, .33f);
                volume.Advance(state, 1f / hz, Capacity, View, null);
            }
            var frame = Sample(volume, View);
            if (hz == 30) { reference = frame; continue; }
            Expect(frame.Count == reference.Count, "Frame partition changed sample count.");
            for (int i = 0; i < frame.Count; i++)
            {
                Expect(frame.Data[i].Slot == reference.Data[i].Slot, "Frame partition changed identities.");
                maxError = MathF.Max(maxError, Vec2.Distance(frame.Data[i].Position, reference.Data[i].Position));
            }
        }
        Expect(maxError < .0001f, "Frame partition changed a trajectory.");
        Pass($"4 s wind reversal at 30/60/120/144 Hz: {reference.Count} shared slots, max error {maxError:G4} m");

        var v = new SnowVolume(Capacity, 52);
        v.Advance(Storm, 1f, Capacity, View, null);
        v.Present(.006f);
        var before = Sample(v, View);
        double time = v.Time;
        for (int i = 0; i < 10; i++)
        {
            v.Advance(Storm, 0, Capacity, View, null);
            v.Present(0);
        }
        var after = Sample(v, View);
        Expect(time == v.Time && before.Count == after.Count, "A frozen/redrawn sample moved.");
        for (int i = 0; i < before.Count; i++)
            Expect(before.Data[i].Position == after.Data[i].Position, "Repeated presentation moved a slot.");
        Pass("Freeze, repeated presentation and sub-tick lead retained positions");
    }

    private static void Camera()
    {
        var v = new SnowVolume(Capacity, 73);
        v.Advance(Storm, .2f, Capacity, View, null);
        var a = Sample(v, View);
        var b = Sample(v, new WeatherRect(View.Left + 1, View.Bottom, View.Right + 1, View.Top));
        var lookup = new SnowParticle[Capacity];
        foreach (ref readonly var p in a.Data.AsSpan(0, a.Count)) lookup[p.Slot] = p;
        Span<int> common = stackalloc int[4];
        common.Clear();
        foreach (ref readonly var p in b.Data.AsSpan(0, b.Count))
        {
            ref readonly var before = ref lookup[p.Slot];
            if (before.Alpha < .06f || p.Alpha < .06f) continue;
            float expected = p.Layer == 1 ? 1f - SnowVolume.FarParallax : p.Layer == 3 ? 1f - SnowVolume.NearParallax : 0;
            Expect(MathF.Abs(p.Position.X - before.Position.X - expected) < .0001f &&
                MathF.Abs(p.Position.Y - before.Position.Y) < .0001f, "A pan moved an unrelated particle.");
            common[p.Layer]++;
        }
        Expect(common[0] > 30 && common[1] > 30 && common[3] > 20, "Missing parallax stratum.");
        Pass($"1 m pan, verified near/mid/far slots: {common[3]}/{common[0]}/{common[1]}");

        var left = Sample(v, new WeatherRect(-15.999f, -9, 15.999f, 9));
        var right = Sample(v, new WeatherRect(-16.001f, -9, 16.001f, 9));
        Array.Clear(lookup);
        foreach (ref readonly var p in left.Data.AsSpan(0, left.Count)) lookup[p.Slot] = p;
        int matched = 0;
        foreach (ref readonly var p in right.Data.AsSpan(0, right.Count))
        {
            if (p.Alpha < .06f) continue;
            Expect(Vec2.Distance(p.Position, lookup[p.Slot].Position) < .0001f, "An active LOD changed its period.");
            matched++;
        }
        Expect(matched > 40, "No overlap at an octave boundary.");
        Pass($"Zoom crossed a torus period boundary, {matched} visible trajectories unchanged");
    }

    private static void DriftThroughView()
    {
        var volume = new SnowVolume(1024, 88);
        var current = new SnowParticle[volume.Capacity];
        var previous = new SnowParticle[volume.Capacity];
        var lastSeen = new int[volume.Capacity];
        int pairs = 0;
        float maxTravel = 0, maxShutter = 0;
        for (int frame = 1; frame <= 60 * 36; frame++)
        {
            float cx = frame * .043f, cy = 1.8f * MathF.Sin(frame * .021f);
            float w = 17 + 5.4f * MathF.Cos(frame * .008f);
            var view = new WeatherRect(cx - w, cy - w * .6f, cx + w, cy + w * .6f);
            var state = Storm;
            if (frame % 600 > 300) state.Wind = new Vec2(-21, .22f);
            volume.Advance(state, 1f / 60, volume.Capacity, view, null);
            int n = volume.Collect(view, current);
            Expect(n > 15, "A wind or zoom transition extinguished all particles.");
            foreach (ref readonly var p in current.AsSpan(0, n))
            {
                Expect(view.Contains(p.Position.X, p.Position.Y) && p.Alpha > 0 && p.Alpha <= 1, "Invalid optical sample.");
                maxShutter = MathF.Max(maxShutter, Vec2.Distance(p.Position, p.Previous));
                if (lastSeen[p.Slot] == frame - 1 && p.Alpha > .01f && previous[p.Slot].Alpha > .01f)
                {
                    float d = Vec2.Distance(p.Position, previous[p.Slot].Position);
                    maxTravel = MathF.Max(maxTravel, d);
                    Expect(d < .7f, "Visible slot jumped to another periodic image.");
                    pairs++;
                }
                previous[p.Slot] = p;
                lastSeen[p.Slot] = frame;
            }
        }
        Expect(maxShutter < .25f && pairs > 50000, "Invalid shutter segment or insufficient overlap.");
        Pass($"36 s continuous pan/zoom and gusts: {pairs} adjacent pairs, max motion {maxTravel:F3} m, shutter {maxShutter:F3} m");

        var remote = new WeatherRect(23000, -8000, 23030, -7980);
        var far = Sample(volume, remote);
        foreach (ref readonly var p in far.Data.AsSpan(0, far.Count))
            Expect(Vec2.Distance(p.Position, p.Previous) < .25f && remote.Contains(p.Position.X, p.Position.Y),
                "Teleport connected two periodic images.");
        Pass($"23 km camera cut, {far.Count} samples and no cross-map streak");
    }

    private static void Shelter()
    {
        var grid = new WeatherGrid(new WeatherRect(-18, -12, 18, 12), .2f, 200000);
        grid.Paint(new WeatherRect(-3, -2, 3, 2), false, true);
        grid.Paint(new WeatherRect(-3.3f, -2.3f, -3, 2.3f), true, false);
        grid.Paint(new WeatherRect(3, -2.3f, 3.3f, 2.3f), true, false);
        grid.Paint(new WeatherRect(-3, -2.3f, 3, -2), true, false);
        grid.Paint(new WeatherRect(-3, 2, -1.5f, 2.3f), true, false);
        grid.Paint(new WeatherRect(1.5f, 2, 3, 2.3f), true, false);
        int gate = grid.AddGate(new WeatherRect(-1.5f, 2, 1.5f, 2.3f));
        grid.Seal();
        int centre = grid.Index(0, 0);
        var location = new Vec2(0, 0);
        float closed = grid.LightExposureAt(location.X, location.Y);
        Expect(grid.IsInterior(centre) && grid.SnowHulls.Length == 1 && closed == 0, "Closed room leaks sky.");
        grid.SetGate(gate, 1f, false, true);
        grid.RefreshGates();
        float opened = grid.LightExposureAt(location.X, location.Y);
        Expect(opened > closed && opened < 1 && grid.SnowHulls.Length == 1, "Aperture was not distinct from room identity.");
        grid.SetGate(gate, 0f, true, true);
        grid.RefreshGates();
        Expect(grid.LightExposureAt(location.X, location.Y) == closed, "Closing a hatch retained the previous light.");
        Pass($"32-ray sky visibility at room centre: {closed:F3} -> {opened:F3} -> {closed:F3}; room identity retained");

        var porch = new WeatherGrid(new WeatherRect(-18, -12, 18, 12), .2f, 200000);
        var deck = new WeatherRect(-3, -2, 3, 2);
        porch.Paint(deck, false, true);
        porch.Paint(new WeatherRect(-3, -2.3f, 3, -2), true, false);
        porch.Seal();
        Expect(grid.HasRoomAir(deck) && !porch.HasRoomAir(deck), "A pressure hull was mistaken for a sealed room.");
        Pass("Closed-gate room mask excludes an open-air deck with identical hull bounds");

        var wind = new WeatherAirflow();
        wind.Place(grid, Vec2.Zero, Storm.Wind);
        wind.Step(Storm.Wind, 1f / 30);
        Expect(wind.Sample(location).Length() < .01f && wind.Sample(new Vec2(0, 6)).Length() > 1, "Shelter wind mask failed.");
        var sheltered = new SnowVolume(Capacity, 25);
        var open = new SnowVolume(Capacity, 25);
        sheltered.Advance(Storm, .2f, Capacity, View, wind);
        open.Advance(Storm, .2f, Capacity, View, null);
        var a = Sample(sheltered, View);
        var b = Sample(open, View);
        var bySlot = new SnowParticle[Capacity];
        foreach (ref readonly var p in b.Data.AsSpan(0, b.Count)) bySlot[p.Slot] = p;
        int influenced = 0;
        foreach (ref readonly var p in a.Data.AsSpan(0, a.Count))
            if (bySlot[p.Slot].Alpha > .01f && Vec2.Distance(p.Position, bySlot[p.Slot].Position) > .02f) influenced++;
        Expect(influenced > 15, "The volume ignored its local flow field.");
        Pass($"Shelter and wind field influence: {influenced} overlapping slots diverged from free flow");
    }

    private static void Quality()
    {
        var volume = new SnowVolume(Capacity, 42);
        volume.Advance(Storm, .2f, Capacity, View, null);
        var before = Sample(volume, View);
        volume.Advance(Storm, 1f / 60, Capacity / 4, View, null);
        var first = Sample(volume, View);
        volume.Advance(Storm, 1f, Capacity / 4, View, null);
        var after = Sample(volume, View);
        Expect(first.Count > .75f * before.Count && after.Count < .45f * before.Count, "Quality snapped or did not converge.");
        var clear = new WeatherState();
        volume.Advance(clear, 1f, Capacity, View, null);
        volume.Advance(clear, 1f, Capacity, View, null);
        volume.Advance(clear, 1f, Capacity, View, null);
        Expect(volume.Collect(View, after.Data) == 0, "Clear air retained precipitation.");
        Pass($"Quarter budget: {before.Count} -> {first.Count} -> {after.Count} samples; clear air faded to zero");
    }

    private static void Transfer()
    {
        var same = SnowSectionFlux.Transfer(0, .04f, 1, .04f, 1, .4f, .4f, .4f, .08f, 1, 2, 2);
        var packed = SnowSectionFlux.Transfer(.30f, .04f, 1, .04f, 1, .4f, .4f, .1f, .02f, 1, 5, 0);
        var cap = SnowSectionFlux.Transfer(.30f, .04f, 1, .04f, 1, .4f, .4f, .1f, .02f, .1f, 2, 2);
        Expect(same.Mass == 0 && packed.Mass == 0 && cap.Mass == 0, "An unloaded tread or a blocked pair moved snow.");
        Pass("Tread-only step, packed donor and full receiver all produce zero mass flux");

        double maxError = 0;
        for (int trial = 0; trial < 4000; trial++)
        {
            float slope = (.291f + trial % 117 * .0017f);
            float fromInv = 1 / MathF.Cos(slope), toInv = 1 / MathF.Cos(.32f);
            float wa = .04f * fromInv, wb = (.02f + trial % 33 * .001f) * toInv;
            float a = .35f + .2f * (trial % 29 / 29f), b = .14f;
            float ta = a, tb = .045f;
            double initialVolume = .5 * (wa * (a + ta) + wb * (b + tb));
            double mass = 136 * wa * a;
            var flux = SnowSectionFlux.Transfer(.11f, wa, fromInv, wb, toInv, a, ta, b, tb, .20f, mass, .13);
            Expect(flux.Mass > 0 && flux.Mass <= .13 && flux.BackTo <= .2f, "Donor availability or receiver cap exceeded.");
            double finalVolume = .5 * (wa * (flux.BackFrom + flux.TreadFrom) + wb * (flux.BackTo + flux.TreadTo));
            maxError = Math.Max(maxError, Math.Abs(initialVolume - finalVolume));
            Expect(Math.Abs((flux.BackTo - flux.TreadTo) - (b - tb)) < 2e-6f, "Incoming snow flattened the rut bevel.");
            Expect((flux.BackTo - b) * wb <= flux.Mass / 136 + 1e-8, "Rise exceeded imported volume.");
        }
        Expect(maxError < 1e-8, "Unequal-width flux did not conserve area.");
        Pass($"4000 sloped unequal-width transfers: max area drift {maxError:G4} m², preserved rut bevel");
    }

    private static void HotPath()
    {
        var cloud = new SnowVolume(Capacity, 77);
        var samples = new SnowParticle[Capacity];
        int sum = 0;
        for (int i = -10; i < 0; i++)
        {
            cloud.Advance(Storm, 1f / 60, Capacity, View, null);
            sum += cloud.Collect(View, samples);
        }
        long start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 240; i++)
        {
            var view = new WeatherRect(i * .05f - 18, -12, i * .05f + 18, 12);
            cloud.Advance(Storm, 1f / 60, i < 120 ? Capacity : Capacity / 2, view, null);
            cloud.Present(.004f);
            sum += cloud.Collect(view, samples);
        }
        long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
        Expect(bytes == 0 && sum > 10000, "Pooled hot path allocated memory.");
        Pass($"SnowVolume Advance + Present + Collect: {bytes} B on current thread for 240 warmed steps");
    }
}
