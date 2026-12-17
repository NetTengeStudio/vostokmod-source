using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Loader;
using System.Security.Cryptography;
using HarmonyLib;
using Cecil = Mono.Cecil;
using Il = Mono.Cecil.Cil;

// Offline: call the production transpilers with Harmony's original instruction streams.
// Do NOT install patches, initialize GameMain, execute a frame, or touch a game install.
if (args.Length != 2) throw new ArgumentException("Expected full client and server compile-check DLL paths.");
var game = Assembly.Load("Barotrauma");
var mod = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.GetFullPath(args[0]));
var gameRef = mod.GetReferencedAssemblies().Single(a => a.Name == "Barotrauma");
Require(gameRef.Version == game.GetName().Version, "Wrong game reference for this client");
var draw = Find(game, "Barotrauma.GameScreen", "DrawMap");
var render = Find(game, "Barotrauma.Lights.LightManager", "RenderLightMap");
var weather = Find(mod, "Vostok.Weather.WeatherScenePipeline", "Inject");
var vehicle = Find(mod, "Vostok.Vehicles.VehicleScenePostProcess", "Rewire");
var backdrop = Find(mod, "Vostok.Weather.WeatherBackdropContract", "Inject");
Console.WriteLine($"Windows {game.GetName().Version}; HarmonyX {typeof(Harmony).Assembly.GetName().Version}");
Console.WriteLine($"Native IL: DrawMap={HashBody(draw)} RenderLightMap={HashBody(render)}");
string[]? firstOrder = null;
foreach (var order in new [] {new[] {weather, vehicle}, new[] {vehicle, weather}})
{
    var code = PatchProcessor.GetOriginalInstructions(draw);
    var original = code.Select(Key).ToArray();
    int light = code.FindIndex(i => Is(i,"LightManager","get_LightMap"));
    int los = code.FindIndex(i => i.opcode == OpCodes.Ldstr && Equals(i.operand,"LosShader"));
    int losEnd = code.FindIndex(los, i => Is(i,"GraphicsQuad","Render"));
    Require(light > 0 && los > light && losEnd > los && Is(code[light+1],"GraphicsQuad","UseBasicEffect")
        && Is(code[light+2],"GraphicsQuad","Render"),"Unexpected map/LOS sequence");
    var labels = code[light+3].labels.ToArray();
    Require(labels.Length > 0 && code.Take(light).Any(i => (i.opcode == OpCodes.Brfalse || i.opcode == OpCodes.Brfalse_S)
        && i.operand is Label branch && labels.Contains(branch)), "Missing lighting-disabled branch");
    foreach (var t in order) code = Run(t,code);
    var actual = code.Select(Key).ToArray();
    Require(code.Count == original.Length + 2, "Unexpected DrawMap instruction delta");
    Require(Is(code[light+1],"WeatherClient","ApplyLightMap") && Is(code[light+2],"GraphicsQuad","Render")
        && code[light+3].opcode == OpCodes.Ldarg_2 && Is(code[light+4],"WeatherClient","DrawLitAtmosphere"), "Incorrect atmosphere site");
    Require(code[light+3].labels.SequenceEqual(labels) && code[light+5].labels.Count == 0, "Disabled lighting skips atmosphere");
    Require(code.Count(i => Is(i,"WeatherClient","DrawLitAtmosphere")) == 1
        && code.Count(i => Is(i,"WeatherClient","ApplyLightMap")) == 1, "Duplicate weather hook");
    Require(code.Count(i => Is(i,"VehicleScenePostProcess","Compose")) == 2
        && code.Count(i => Is(i,"VehicleScenePostProcess","Present")) == 1, "Wrong presentation branches");
    Require(actual.AsSpan(los+2,losEnd-los+1).SequenceEqual(original.AsSpan(los,losEnd-los+1)), "Native LOS changed");
    Require(firstOrder is null || firstOrder.SequenceEqual(actual),"Transpiler order changes the result");
    firstOrder = actual;
    Console.WriteLine($"PASS {order[0].Name}/{order[1].Name}: {original.Length}->{code.Count} IL, atmosphere=1, apply=1, native LOS unchanged ({losEnd-los+1} IL), disabled branch preserved, Compose=2 Present=1");
}
// The backdrop adapter must prove that it paints into the actual early
// background RT. It must not move any vanilla instruction or touch the post-LOS draw.
var backdropSrc = PatchProcessor.GetOriginalInstructions(draw);
var backdropBefore = backdropSrc.Select(InstructionKey).ToArray();
var backdropApplied = Run(backdrop, backdropSrc);
int activate = backdropApplied.FindIndex(i => Is(i, "WeatherClient", "ActivateBackdrop"));
Require(activate >= 3 && backdropApplied.Count == backdropBefore.Length + 4
    && backdropApplied.Count(i => Is(i, "WeatherClient", "ActivateBackdrop")) == 1, "Expected one early backdrop hook");
Require(backdropApplied[activate - 3].opcode == OpCodes.Ldarg_2 &&
    backdropApplied[activate - 2].opcode == OpCodes.Ldarg_0 &&
    backdropApplied[activate - 1].opcode == OpCodes.Ldfld &&
    backdropApplied[activate - 1].operand is FieldInfo {Name:"renderTargetBackground",DeclaringType.Name:"GameScreen"},
    "Backdrop has no safe background RT");
Require(backdropApplied.Skip(activate + 1).Take(12).Any(i => Is(i,"Submarine","DrawBack")),
    "Backdrop is not anchored to native foreground-safe DrawBack");
Require(backdropApplied.Take(activate - 3).Concat(backdropApplied.Skip(activate + 1))
    .Select(InstructionKey).SequenceEqual(backdropBefore), "Backdrop changes native instructions");
Console.WriteLine("PASS early backdrop: one background RT hook, original instruction sequence still intact");

var owners = mod.GetType("Vostok.Weather.WeatherLight", true)!;
Require(!owners.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
    .Any(m => m.Name is "InsertComposite" or "CollectVolume" or "IgnoreNativeGapGlow"),
    "WeatherLight must not suppress or replace native lamps");
var renderOriginal = PatchProcessor.GetOriginalInstructions(render);
Require(renderOriginal.Count(i => Is(i,"LightSource","DrawLightVolume")) == 2,
    "Native LightManager layout changed; confirm both volume paths");
Console.WriteLine("PASS native RenderLightMap: two native light volumes, no mod transpiler suppressing them");
// The local road-camera adapter may observe the current vanilla target and
// bias only the follow term. No new game state write, external simulation or
// damage path is exercised by this IL compatibility check.
var camMethod = Find(game, "Barotrauma.Camera", "MoveCamera");
var roadBind = Find(mod, "Vostok.Vehicles.TruckRoadCamera", "Bind");
var camCode = PatchProcessor.GetOriginalInstructions(camMethod);
var camOld = camCode.Select(Key).ToArray();
var afterCam = Run(roadBind,camCode);
int observe = afterCam.FindIndex(i=>Is(i,"TruckRoadCamera","Observe"));
int bias = afterCam.FindIndex(i=>Is(i,"TruckRoadCamera","Bias"));
Require(observe>=4 && bias>observe && afterCam.Count==camOld.Length+7 &&
    afterCam.Count(i=>Is(i,"TruckRoadCamera","Observe"))==1 && afterCam.Count(i=>Is(i,"TruckRoadCamera","Bias"))==1,
    "civilian camera adapter missing/duplicate");
var filtered=afterCam.Where((_,index)=>!(index>=observe-4 && index<=observe || index>=bias-1 && index<=bias));
Require(filtered.Select(Key).SequenceEqual(camOld),"camera adapter changed an existing native instruction");
Console.WriteLine($"PASS camera MoveCamera {camCode.Count}->{afterCam.Count} IL: one sample and one follow bias; all native instructions, labels and blocks retained.");
CheckStep(game.Location,args[0]);
CheckStep(Path.Combine(AppContext.BaseDirectory, "DedicatedServer.dll"),args[1]);

static string HashBody(MethodInfo method) => Convert.ToHexString(SHA256.HashData(method.GetMethodBody()!.GetILAsByteArray()!));
static void Require(bool ok, string error) { if (!ok) throw new InvalidOperationException(error); }
static MethodInfo Find(Assembly a,string t,string n) => a.GetType(t,true)!.GetMethods(BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Static|BindingFlags.Instance).Single(m=>m.Name==n);
static List<CodeInstruction> Run(MethodInfo method,List<CodeInstruction> input) => ((IEnumerable<CodeInstruction>) method.Invoke(null,[input])!).ToList();
static bool Is(CodeInstruction i,string type,string method) => i.operand is MethodInfo m && m.Name == method && m.DeclaringType?.Name == type
    && (i.opcode == OpCodes.Call || i.opcode == OpCodes.Callvirt);
// Compare opcodes and operands without labels: the real adapter may move
// entrance labels to its own prefix in order to preserve vanilla branching.
static string InstructionKey(CodeInstruction i) => Key(new CodeInstruction(i.opcode, i.operand));
static string Key(CodeInstruction i)
{
    string? operand = i.operand switch {
        MemberInfo m => $"{m.Module.ModuleVersionId}/{m.MetadataToken}/{m.DeclaringType}/{m}",
        Label l => l.GetHashCode().ToString(),
        Label[] a => string.Join(',',a.Select(l => l.GetHashCode())),
        LocalBuilder b => $"{b.LocalIndex}/{b.LocalType}",
        _ => i.operand?.ToString()
    };
    return $"{i.opcode.Value}:{operand}/{string.Join(',',i.labels.Select(l=>l.GetHashCode()))}/{string.Join(',',i.blocks.Select(b=>$"{b.blockType}:{b.catchType}"))}";
}

static void CheckStep(string nativePath, string path)
{
    // Metadata inspection only. These checks do not claim a runtime ordering for equal-priority postfixes.
    using var native = Cecil.ModuleDefinition.ReadModule(nativePath);
    using var module = Cecil.ModuleDefinition.ReadModule(path);
    var name = native.Assembly.Name;
    Require(module.AssemblyReferences.Any(r => r.Name == name.Name && r.Version == name.Version), "Wrong game version");
    var update = Method(native,"Barotrauma.GameScreen","Update");
    var step = Call(update,"World","Step");
    var after = Call(update,"Character","UpdateAnimAllAfterPhysicsStep");
    Require(step.Offset < after.Offset && step.Previous.Operand is float dt && dt == 1f/60, "Unexpected engine timestep/order");
    var steps = module.GetTypes().SelectMany(t=>t.Methods).Where(m=>m.HasBody)
        .SelectMany(m=>m.Body.Instructions.Where(i=>i.Operand is Cecil.MethodReference
            {Name:"Step", DeclaringType.FullName:"FarseerPhysics.Dynamics.World"}).Select(i=>(m,i))).ToArray();
    // Existing offline RotorcraftSandbox owns a different world. Verify its actual receiver,
    // instead of permitting any call made from any other mod function.
    foreach (var (method,instr) in steps)
        Require(method.FullName.Contains("Vostok.Vehicles.Rotorcraft.RotorcraftSandbox::Advance(", StringComparison.Ordinal)
            && instr.Previous.Previous.Operand is Cecil.FieldReference {Name:"World",DeclaringType.FullName:"Vostok.Vehicles.Rotorcraft.RotorcraftSandbox"},
            $"Direct game world step in {method.FullName}");
    Console.WriteLine($"Mod World.Step sites={steps.Length}; all receivers are separate offline sandbox world fields.");
    var plugin = "Vostok.Vehicles.Plugin";
    var registration = Method(module,plugin,"PreInitPatching");
    var weather = Method(module,"Vostok.Weather.WeatherModule","Attach");
    var cinema = Method(module,"Vostok.Cinematics.CinematicModule","Attach");
    Require(Registered(registration,"WorldStepPrefix") && Registered(registration,"WorldStepPostfix")
        && Registered(weather,"ResolveContacts") && Registered(cinema,"PhysicsStep"), "Missing world hook registration");
    Require(HasPriority(weather,Priority.First+100) && HasPriority(cinema,Priority.First)
        && !registration.Body.Instructions.Any(i=>i.Operand is Cecil.FieldReference {Name:"priority",DeclaringType.Name:"HarmonyMethod"}),
        "Review hook priorities");
    var prep = Method(module,"Vostok.Weather.WeatherModule","Step");
    Require(Call(prep,"WeatherService","Step").Offset < Call(prep,"SnowContacts","BeginNativeStep").Offset,"Snow prep order changed");
    var prefix = Method(module,plugin,"WorldStepPrefix");
    Require(Call(prefix,"VehicleFleet","Step").Offset < Call(prefix,"VehicleTowService","Step").Offset,"Fleet/tow order changed");
    Call(Method(module,"Vostok.Vehicles.Physics.VehicleFleet","Step"),"WheeledDynamics","Step");
    Call(Method(module,plugin,"WorldStepPostfix"),"VehicleBodySystem","AfterPhysics");
    Call(Method(module,"Vostok.Weather.WeatherModule","ResolveContacts"),"WeatherService","ResolveContacts");
    Console.WriteLine($"PASS {name.Name} {name.Version} MVID={native.Mvid} mod={module.Mvid}: GameScreen.Update one World.Step(1/60) before UpdateAnimAllAfterPhysicsStep; no mod re-step. Weather > cinematics > fleet then tow; both post hooks present.");
}
static Cecil.MethodDefinition Method(Cecil.ModuleDefinition module,string type,string name) =>
    module.GetType(type).Methods.Single(m => m.Name == name);
static Il.Instruction Call(Cecil.MethodDefinition method,string owner,string name) => method.Body.Instructions.Single(i =>
    i.OpCode.Code is Il.Code.Call or Il.Code.Callvirt && i.Operand is Cecil.MethodReference r && r.Name == name && r.DeclaringType.Name == owner);
static bool Registered(Cecil.MethodDefinition method,string hook) => method.Body.Instructions.Any(i => i.OpCode.Code == Il.Code.Ldstr && Equals(i.Operand,hook));
static bool HasPriority(Cecil.MethodDefinition method,int priority) => method.Body.Instructions.Any(i => i.Operand is Cecil.FieldReference
    {Name:"priority",DeclaringType.Name:"HarmonyMethod"} && Equals(i.Previous.Operand,priority));
