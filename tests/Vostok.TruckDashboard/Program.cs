using System.Buffers.Binary;
using Vostok.Vehicles;
using static Vostok.Vehicles.TruckDashboardCalibration;

int assertions = 0;
void Check(bool ok, string why)
{
    if (!ok) throw new InvalidOperationException(why);
    assertions++;
}
void Near(float actual, float expected, string why) => Check(MathF.Abs(actual - expected) < .001f, why);

// Independent landmark angles in the original shipping artwork.
for (int i = 0; i <= 24; i++)
    Near(Speed(i * 5), i <= 4 ? 152 + 6.5f * i : 178 + 11.5f * (i - 4), "12.3802 division");
for (int i = 0; i <= 40; i++)
    Near(Rpm(i * 100), i <= 5 ? 163 + 3.4f * i : 180f + 6f * (i - 5), "251.3813 division");
for (int i = 0; i <= 4; i++)
{
    Near(Fuel(i * .25f), 229.5f + i * 20, "fuel mark");
    Near(Temperature(40 + i * 20), 229.5f + i * 20, "temperature mark");
}
Near(Speed(-1), 152, "lower speed stop");
Near(Speed(130), 408, "upper speed stop");
Near(Rpm(5600), 390, "upper tachometer stop");
Near(Temperature(-45), 229.5f, "cold stop");
Near(Temperature(135), 309.5f, "hot stop");
Near(Night(false, -1), 0, "missing weather");
Near(Night(true, -4 * Radians), 1, "night");
Near(Night(true, 3 * Radians), .5f, "twilight");
Near(Night(true, 10 * Radians), 0, "day");

Near(LeftAir(0),135,"receiver zero");
Near(LeftAir(6),405,"receiver full");
Near(BrakeCircuitTop(10),360,"primary full");
Near(BrakeCircuitBottom(10),0,"secondary full");
Near(Amps(0),269.5f,"zero current");
Near(Oil(10),309.5f,"oil stop");
Near(DashboardFilament.Step(0,true,false,.1f),.9502f,"rise");
Near(DashboardFilament.Step(1,false,false,.18f),.05f,"afterglow");
Near(DashboardFilament.Step(1,true,true,1),.78f,"starter voltage drop");
foreach (int hz in new[] { 30, 60, 90, 120, 144, 240 })
{
    DashboardToggle lever = default;
    lever.Step(false, 0, out _);
    foreach (bool on in new[] {true,false})
    {
        float peak = 0;
        int clicks = 0;
        for (int i=1;i<=hz/2;i++)
        {
            float x=lever.Step(on, 1f/hz, out bool click);
            if (click) clicks++;
            float progress=on?x:1-x;
            if (i/(float)hz < .055f) Check(progress < .5f, "toggle resistance");
            if (i/(float)hz > .15f) Check(Math.Abs(1-progress)<.01f, "toggle settles within 150 ms");
            peak=Math.Max(peak,progress);
        }
        Check(peak>1 && peak<1.064f && clicks==1, "one mechanical snap and bounded rebound");
    }
}
var full = Truck4310Signals.Create(-38, true, 1840, 3, true, true, 1, 81, false, false, false);
Check(full is { Speed: 38, Fuel: 1, Rpm: 1840, Gear: 3, Brake: true, LowFuel: false, Hot: false }, "fresh reverse");
var stale = Truck4310Signals.Create(38, false, 0, 0, true, false, 1, null, false, false, true);
Check(stale is { Speed: 38, Rpm: null, Fuel: null, Temperature: null, Gear: null, Brake: false, LowFuel: false, Stale: true }, "stale remote");
var invalid = Truck4310Signals.Create(float.NaN, true, float.PositiveInfinity, 2, false, true, -1, float.NaN, false, false, false);
Check(invalid is { Speed: null, Rpm: null, Fuel: null, Temperature: null, Gear: 2, Hot: false, LowFuel: false }, "invalid measurements");
var empty = Truck4310Signals.Create(0, true, 0, 0, false, true, 0f, 98, false, false, false);
Check(empty is { Speed: 0, Rpm: 0, Gear: 0, Fuel: 0, LowFuel: true, Hot: false }, "legitimate zero");
var threshold = Truck4310Signals.Create(2, true, 600, 1, false, true, .125f, 98.01f, true, true, false);
Check(threshold is { LowFuel: true, Hot: true, Engine: true, Fire: true }, "warning thresholds");
var motion = new Truck4310Motion();
Check(motion.Sample(in full, 0).Rpm == 1840, "first frame");
var damped = motion.Sample(in threshold, .01);
Check(damped is { Fuel: > .125f, Temperature: < 98f } && threshold.LowFuel && threshold.Hot, "unfiltered alarm source");
Check(motion.Sample(in stale, .02) is { Rpm: null, Fuel: null, Temperature: null, Gear: null }, "lost packet");
Check(motion.Sample(in threshold, .03).Rpm == 600, "immediate reacquisition");
Check(motion.Sample(in full, 1.1).Fuel == 1, "resume from gap");
for (int fps = 30; fps <= 240; fps += 30)
{
    motion = default;
    motion.Sample(in empty, 0);
    float previous = 0;
    for (int i = 1; i <= fps; i++)
    {
        float v = motion.Sample(in full, i / (double)fps).Speed!.Value;
        Check(v >= previous && v <= 38.001f, "needle overshoot");
        previous = v;
    }
    Near(previous, 38, "60/120/240 Hz convergence");
}

foreach (var (w,h) in new[] { (1024,576),(1280,720),(1366,768),(1600,900),(1920,1080),(2560,1440),(3440,1440),(3840,2160) })
foreach (float scale in new[] { .5f,.6f,.75f,1f,1.25f,1.5f,1.75f,2f,3f })
foreach (float frac in new[] { 0f,.65f,.85f,.95f,1f })
{
    int top = (int)(h * frac);
    var d = Dock(w, h, scale, top);
    Check(d.X >= 0 && d.Y >= 0 && d.Width > 0 && d.Height > 0 && d.X + d.Width <= w, "viewport");
    Check(Math.Abs(d.X * 2 + d.Width - w) <= 1, "centre");
    Check(d.Y + d.Height <= (top == 0 ? h : top) - 8, "inventory");
    Check(Math.Abs(d.Height - d.Width * (496f / 1280f)) <= .51f, "no stretch");
    int floor = d.Y + d.Height + (int)MathF.Round(d.Height * .115f);
    Check(floor == (top is 0 || top == h ? h : top - 8), "mount anchored");
    Check(d.X >= MathF.Round(d.Width * .23f), "ducts fit");
    Check(d.Width * 2 <= 4096 && d.Height * 2 <= 4096, "supersampled target");
}
Check(Dock(1920,1080,float.NaN,900) == default && Dock(0,0,1,0) == default, "bad viewport");

string assets = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../Content/Vehicles/UI/Truck"));
void Header(string file, int w, int h, int type = 6)
{
    using var f = File.OpenRead(Path.Combine(assets,file));
    Span<byte> data = stackalloc byte[26];
    f.ReadExactly(data);
    Check(data[0]==137 && data[1..4].SequenceEqual("PNG"u8) &&
        BinaryPrimitives.ReadInt32BigEndian(data[16..])==w && BinaryPrimitives.ReadInt32BigEndian(data[20..])==h &&
        data[24]==8 && data[25]==type, file);
}
Header("c4310.png",2048,992);
Header("Dashboard3D/cabin.png",2048,1024,2);
Header("Dashboard3D/finish.png",2048,1024,2);
foreach (var map in new[] { "enamel", "surface", "tangent", "edge_wear" })
    Header($"Dashboard3D/{map}.png",2048,2048,2);
using (var reader = new BinaryReader(File.OpenRead(Path.Combine(assets,"Dashboard3D/panel.bovmesh"))))
{
    Check(reader.ReadInt32()==0x334f5642 && reader.ReadInt32()==1 && reader.ReadInt32()==42, "BOV3 header");
    (float X, float Y)[] pivots = [(640,248),(SpeedX,MainY),(RpmX,MainY),(LeftAirX,LeftAirY),
        (RightAirX,TopY),(RightAirX,BottomY),(OilX,OilY+SmallPivot),(FuelX,FuelY+SmallPivot),
        (AmpX,AmpY+SmallPivot),(TemperatureX,TemperatureY+SmallPivot),
        (587,369),(718,369),(325,365),(941,365),(157,121),(901,121),(267,217)];
    for (int i=0;i<42;i++)
    {
        reader.ReadBytes(reader.ReadInt32());
        Check(reader.ReadInt32()==0 && reader.ReadInt32()==i, "BOV node order");
        float x=640+reader.ReadSingle()*1000, y=248-reader.ReadSingle()*1000;
        if (i<pivots.Length) { Near(x,pivots[i].X,"bearing X"); Near(y,pivots[i].Y,"bearing Y"); }
        if (i is >=17 and <=28) {
            Near(x,(i<23?197:941)+40*((i-17)%6),"bulb X");
            Near(y,121,"bulb Y");
        }
        reader.ReadSingle(); reader.ReadSingle();
        int n=reader.ReadInt32();
        Check(n>0 && n%3==0,"triangles");
        if (i<32 || i>=40) { reader.BaseStream.Position+=36*n; continue; }
        for (int v=0;v<n;v++)
        {
            float px=640+reader.ReadSingle()*1000, py=248-reader.ReadSingle()*1000;
            reader.BaseStream.Position+=16;
            Near(reader.ReadSingle()*2048, px, "native scale U");
            Near(reader.ReadSingle()*992, py, "native scale V");
            reader.ReadUInt32();
        }
    }
    Check(reader.BaseStream.Position==reader.BaseStream.Length, "BOV length");
}
motion = default;
for (int i = 0; i < 2048; i++) motion.Sample(in full, i / 60d);
long before = GC.GetAllocatedBytesForCurrentThread();
float sum = 0;
for (int i = 2048; i < 102048; i++)
{
    var raw = (i & 1) == 0 ? full : threshold;
    var v = motion.Sample(in raw, i / 60d);
    sum += Speed(v.Speed!.Value) + Rpm(v.Rpm!.Value) + Fuel(v.Fuel!.Value) + Temperature(v.Temperature!.Value);
}
long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
Check(float.IsFinite(sum) && sum > 0 && allocated == 0, "steady-state motion and dial geometry");
Console.WriteLine($"PASS {assertions} checks; {allocated} B / 100000 warm motion samples, BOV pivots and UV checks.");
