// Inspects ACTUAL compiler outputs, then calls the source fallback atlas, shader ABI,
// part factories and Debug mailbox from the compiled diagnostic Client. Not a game.
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Xna.Framework;
using Mono.Cecil;
static void Must(bool b,string text) { if(!b)throw new Exception(text); }
if(args.Length==4 && args[0]=="--flake-mode"){
    var probe=AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.GetFullPath(args[1]));
    var getMode=probe.GetType("Vostok.Weather.WeatherPainter",true).GetMethod("LightingV2FlakeMaterialMode",BindingFlags.Static|BindingFlags.NonPublic);
    float no=(float)getMode.Invoke(null,new object[]{false}),yes=(float)getMode.Invoke(null,new object[]{true});
    if(no!=1 || yes!=int.Parse(args[2]))throw new Exception("compiled default/opt-in + certificate selector mismatch");
    File.WriteAllText(args[3],JsonSerializer.Serialize(new{without_certificate=no,with_certificate=yes,env=Environment.GetEnvironmentVariable("VOSTOK_EXPERIMENTAL_BACKLIT_FLAKES")}));
    Console.WriteLine($"PASS actual WeatherPainter mode: no certificate {no}, certified {yes}.");return;
}
if (args.Length != 5) throw new ArgumentException("scratch output dir, client retail, client debug, server retail, server debug");
string work=Path.GetFullPath(args[0]);Directory.CreateDirectory(work);
const string ns="Vostok.Rendering.LightingV2.";
var receipts=new List<object>();
var flags=BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Static|BindingFlags.Instance;
for(int r=1;r<=4;r++){
    string p=Path.GetFullPath(args[r]); using var a=AssemblyDefinition.ReadAssembly(p);
    bool client=r<=2, debug=r==2;
    var defined=a.MainModule.Types.Select(t=>t.FullName).ToHashSet();
    foreach(var n in new[]{"LightingParts","LightingShaderAbi","LightLimits"}) Must(defined.Contains(ns+n)==client,"retail/Server ABI boundary: "+n);
    foreach(var n in new[]{"LightingInspectorV2","LightingInspectorV2Hud","ILightInspectorV2","LightingInspectionV2"})
        Must(defined.Contains(ns+n)==debug,"inspection symbol leakage/missing: "+p+" "+n);
    Must(defined.Contains("Vostok.Diagnostics.InspectorModule")==debug,"unexpected InspectorModule");
    var refs=a.MainModule.AssemblyReferences.Where(x=>x.Name is "Barotrauma" or "BarotraumaCore" or "DedicatedServer").Select(x=>x.FullName).ToArray();
    receipts.Add(new {role=new[]{"client","client+SNOW_RD","server","server+SNOW_RD"}[r-1],mvid=a.MainModule.Mvid,sha256=Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(p))).ToLowerInvariant(),refs});
}
var mod=AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.GetFullPath(args[2]));
Type T(string name)=>mod.GetType(ns+name,true);
var fs=new Dictionary<string,string>();
foreach(string f in new[]{"Practical","Air","Shadow"}) {
  var obj=(IDisposable)T("LightingParts").GetMethod(f,flags).Invoke(null,null);
  Must(obj!=null,"missing production "+f+" factory"); fs[f]=obj.GetType().FullName;
  obj.Dispose();obj.Dispose();
}
var limits=new List<object>();var lt=T("LightLimits");
for(int i=0;i<4;i++){var q=Enum.ToObject(T("LightQuality"),i);var l=lt.GetMethod("For",flags).Invoke(null,new[]{q});int[] actual=new[]{"Lamps","AngularBins","PenumbraTaps","MarchSteps","BloomLevels"}.Select(n=>(int)lt.GetProperty(n,flags).GetValue(l)).ToArray();
  int[][] oracle={new[]{4,256,2,4,0},new[]{6,512,3,6,2},new[]{10,1024,5,8,3},new[]{16,2048,7,12,4}};
  Must(actual.SequenceEqual(oracle[i]),"wrong live limits: "+q); limits.Add(new{quality=q.ToString(),actual}); }
var mail=T("LightingInspectorV2");object inbox=Activator.CreateInstance(mail,true);
bool Wants(ulong serial)=>(bool)mail.GetMethod("Wants",flags).Invoke(inbox,new object[]{serial});
Must(!Wants(1),"inactive raw HUD sink");mail.GetMethod("Begin",flags).Invoke(inbox,new object[]{null});
Must(!Wants(0),"zero producer serial admitted");
mail.GetMethod("Buffer",flags).Invoke(inbox,new[]{(object)(ulong)2,Enum.ToObject(T("BufV2"),0),null,Enum.ToObject(T("LightPath"),0),Enum.ToObject(T("LightFeatures"),0)});
mail.GetMethod("Seal",flags).Invoke(inbox,null);Must(!(bool)mail.GetProperty("Completed",flags).GetValue(inbox),"forged frame accepted");
mail.GetMethod("Clear",flags).Invoke(inbox,null);Must(!Wants(2),"cleared raw sink admitted data");
var cols=(Color[])mod.GetType("Vostok.Weather.WeatherPainter",true).GetMethod("BuildFlakeAtlas",flags).Invoke(null,null);
Must(cols.Length==256*128,"wrong production flake atlas"); var bytes=new byte[cols.Length*4];
for(int j=0;j<cols.Length;j++){bytes[j*4]=cols[j].R;bytes[j*4+1]=cols[j].G;bytes[j*4+2]=cols[j].B;bytes[j*4+3]=cols[j].A;}
File.WriteAllBytes(Path.Combine(work,"flake-atlas.rgba"),bytes);
GeometryFixtures.Emit(mod,work);
var schema=new List<Dictionary<string,string>>();
var ex=T("LightingExtraBindings");var extend=ex.GetMethod("Extend",flags);
void Pass(object pass) {
   var t=pass.GetType();var d=new Dictionary<string,string>();
   foreach(var n in new[]{"Fx","Technique","Layout","Textures","Values"})d[n]=t.GetProperty(n,flags).GetValue(pass).ToString();
   schema.Add(d);
}
foreach(var pass in (Array)T("LightingShaderAbi").GetField("Passes",flags).GetValue(null))Pass(extend.Invoke(null,new[]{pass}));
foreach(var pass in (Array)ex.GetField("PrivatePasses",flags).GetValue(null))Pass(pass);
var api=T("LightingPipelineV2");Must(!(bool)api.GetMethod("IsCompleted",flags).Invoke(null,new object[]{(ulong)1}),"fresh pipe exposed a previous frame");
var flakeReady=T("LightingExtraBindings").GetMethod("FlakeReady",flags);Must(!(bool)flakeReady.Invoke(null,new object[]{null}),"absent legacy effect entered V2");
var data=new { host_effect_schema=schema, generation=LogicalHandle.Run(mod), compiled_flake_effect_absent_rejected=true, assemblies=receipts,factories=fs,limits,negative_sink_control="inactive/serial zero/null texture, NativeLdr rejected",atlas_sha256=Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),game_mvid=Assembly.Load("Barotrauma").ManifestModule.ModuleVersionId,domain="Windows reference assembly + managed execution, no game/MonoGame device" };
File.WriteAllText(Path.Combine(work,"managed.json"),JsonSerializer.Serialize(data,new JsonSerializerOptions{WriteIndented=true}));
Console.WriteLine("PASS 4 assembly symbol fences, 3 real factories/repeated Dispose, all quality limits, mailbox guards, production flake-atlas export.");
