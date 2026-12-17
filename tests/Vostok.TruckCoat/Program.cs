using System;
using Microsoft.Xna.Framework;
using Vostok.Vehicles;
using System.Globalization;
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
int count = 0;
void Check(bool ok, string detail)
{
    if (!ok) throw new InvalidOperationException(detail);
    count++;
}
static void Step(ref TruckSnowCoat c, int hz, int seconds, float speed = 0f, float air = 16f,
    float sky = 1f, float snow = .93f, float drift = .84f, float frost = 0f, float temp = -19f, float humidity = 0f)
{
    for (int i = 0; i < hz * seconds; i++)
        c.Update(1f / hz, speed, air - speed, sky, snow, drift, frost, temp, humidity);
}
TruckSnowCoat c = default;
Step(ref c, 60, 120, snow: 0f, drift: 0f, frost: 1f);
Check(c.Ready && c.Material.X == 0f && c.Rime == 0f, "dry cold");
c = default;
Step(ref c, 60, 120, sky: 0f, frost: 1f, humidity: 1f);
Check(c.Material.X == 0f && c.Rime == 0f, "shelter");
Step(ref c, 60, 120, snow: 0f, drift: 0f, frost: 1f, humidity: 1f);
Check(c.Material.X == 0f && c.Rime > .5f, "cold fog");
Step(ref c, 60, 120, temp: 8f);
Check(c.Material.X == 0f && c.Rime < .001f, "warm air");
Vector4 reference = default;
foreach (int hz in new[] {60, 30, 120, 144})
{
    c = default;
    c.Update(float.NaN, 0, 0, 1, 1, 1, 1, -19, 1);
    c.Update(-.001f, 0, 0, 1, 1, 1, 1, -19, 1);
    Check(!c.Ready && c.Material == Vector4.Zero, "bad step");
    Step(ref c, hz, 5);
    float early = c.Material.X;
    Step(ref c, hz, 55);
    Vector4 parked = c.Material;
    Step(ref c, hz, 3, speed: 9);
    float start = c.Material.X;
    Step(ref c, hz, 12, speed: 17);
    Vector4 drive = c.Material;
    Check(early > 0 && early < parked.X && parked.X > start && start > drive.X, "phase order");
    Check(drive.X - drive.W < .08f * (parked.X - parked.W), "powder");
    Check(drive.W > .9f * parked.W && drive.W <= drive.X, "residue");
    if (hz == 60) reference = drive;
    Check(Vector4.Distance(drive,reference) < .0015f, "time step sensitivity");
    Step(ref c, hz, 90, temp: 8f);
    Check(c.Material.X < .001f && c.Material.W < .001f && c.Rime < .001f, "thaw");
    Console.WriteLine($"hz {hz} early {early:f5} parked {parked.X:f5} start {start:f5} drive {drive.X:f5} bonded {drive.W:f5} thaw {c.Material.X:f7}");
}
c = default;
Step(ref c,60,10);
long allocated = GC.GetAllocatedBytesForCurrentThread();
Step(ref c,60,2000);
allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
Check(allocated == 0 && c.Material.X <= .921f && c.Material.W <= c.Material.X, "bounded allocation free");
var roof = new TruckSnowRoof(new(-4,0,-1.5f), new(4,3,1.5f));
Vector3 a = new(-2,2,-1), b = new(2,2,-1), d = new(-2,2,1), e = new(2,2,1);
roof.Cover(a,b,d);
roof.Cover(b,d,e);
roof.Cover(a,a,a);
Check(roof.Encode(new(0,2,0)) < -1.99f, "roof");
Check(roof.Encode(new(0,1.5f,0)) == -1, "overhang");
Check(roof.Encode(new(2,2,0)) > -1.3f, "eave");
Check(roof.Encode(new(3,2,0)) == -1, "off mesh");
Check(TruckSnowRoof.Receives("trucks_c4310__d.png",1) && TruckSnowRoof.Receives("trucks_kraz_utility__d.png",1), "paint");
foreach (string name in new[] { "trucks_c4310_glass__d_a.png", "trucks_kamaz6520_glass__d_a.png", "trucks_kamaz_wheel_offroad__d_a.png", "trucks_ural_exhaust__d.png", "env_shaft__d.png", "@solid", "unknown" })
    Check(!TruckSnowRoof.Receives(name, 1), "excluded material");
Console.WriteLine($"pass {count} checks, {allocated} allocated bytes in 120000 warmed updates");
