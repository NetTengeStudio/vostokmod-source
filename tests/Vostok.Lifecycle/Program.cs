using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Barotrauma;
using Barotrauma.Plugins;
using HarmonyLib;
using Mono.Cecil;
using Vostok.Vehicles;
#if SERVER
using Barotrauma.Networking;
using Vostok.People;
using Vostok.Pc;
#endif

namespace Vostok.Core;

internal static class LifecycleChecks
{
    private static readonly List<Delegate> hooks = new();
    private static readonly Dictionary<string, IDebugConsole.OnCommandExecutedDelegate> commands = new(StringComparer.OrdinalIgnoreCase);
    private static readonly List<string> events = new();
    private static readonly List<string> logged = new();
    private static readonly HashSet<string> owners = new();
    private static readonly MethodInfo target = AccessTools.Method(typeof(LifecycleChecks), nameof(Ping));
    private static readonly ChannelRouter routes = (ChannelRouter)AccessTools.Field(typeof(VostokNet), "router").GetValue(null);
    private static ModuleSpec[] fixture;
    private static bool failHook, failContent;
    private static int calls;

    public class Service : DispatchProxy
    {
        protected override object Invoke(MethodInfo method, object[] args)
        {
            switch (method.Name)
            {
                case "RegisterHook":
                    hooks.Add((Delegate)args[0]);
                    if (failHook && args[0] is PluginRoundEndedDelegate) throw new InvalidOperationException("hook fault");
                    break;
                case "DeregisterHook": hooks.Remove((Delegate)args[0]); break;
                case "RegisterCommand":
                    commands.Add((string)args[0], (IDebugConsole.OnCommandExecutedDelegate)args[3]);
                    if ((string)args[0] == "console.fault") throw new InvalidOperationException("command fault");
                    break;
                case "DeregisterCommand": commands.Remove((string)args[0]); break;
                case "ThrowError": logged.Add("ERROR: " + args[0]); break;
                case "AddWarning": logged.Add("WARN: " + args[0]); break;
            }
            return null;
        }
    }

    private static bool Mount()
    {
        AccessTools.Property(typeof(VostokServices), "Hooks").SetValue(null, DispatchProxy.Create<ISimpleHookService, Service>());
        AccessTools.Property(typeof(VostokServices), "Console").SetValue(null, DispatchProxy.Create<IDebugConsole, Service>());
        return false;
    }

    private static bool Catalog(ref ModuleSpec[] __result)
    {
        __result = ModuleCatalog.Sort(fixture);
        return false;
    }

    private static void Content()
    {
        if (failContent) throw new InvalidOperationException("content barrier fault");
    }

    private static void Require(bool ok, string description)
    {
        if (!ok) throw new InvalidOperationException(description);
    }

    private static void Reject(Action operation, string reason)
    {
        try { operation(); }
        catch (InvalidOperationException error) when (error.Message.Contains(reason, StringComparison.Ordinal)) { return; }
        throw new InvalidOperationException("expected failure: " + reason);
    }

    private static void Plans()
    {
        var plan = ModuleCatalog.Build();
        var expected = plan.Select(s => s.Id).ToArray();
        int Index(string id) => Array.IndexOf(expected, id);
#if CLIENT
#if SNOW_RD
        Require(plan.Length == 36 && Index("inspect") >= 0, "debug-only inspector missing");
#else
        Require(plan.Length == 35 && Index("inspect") == -1, "inspector leaked into retail client");
#endif
        Require(Index("menu") > Index("assets") && Index("assets") >= 0, "client plan");
        var wrong = ModuleSide.Server;
#else
        Require(plan.Length == 26 && Index("menu") == -1 && Index("assets") == -1 && Index("inspect") == -1, "server plan");
        var wrong = ModuleSide.Client;
#endif
        Require(Index("documents") < Index("paper") && Index("documents") < Index("computer") &&
            Index("vehicles.physics") < Index("weather") && Index("weather") < Index("thermal") &&
            Index("cinematics") < Index("intro"), "production dependencies");
        var random = new Random(425);
        for (int i = 0; i < 100; i++)
        {
            random.Shuffle(plan);
            Require(ModuleCatalog.Sort(plan).Select(s => s.Id).SequenceEqual(expected), "deterministic order");
        }
        var a = plan[0] with { Id = "a", Requires = null, After = null };
        var b = plan[1] with { Id = "b", Requires = null, After = null };
        Reject(() => ModuleCatalog.Sort([a, b with { Id = "a" }]), "duplicate");
        Reject(() => ModuleCatalog.Sort([a, a with { Id = "b" }]), "duplicate");
        Reject(() => ModuleCatalog.Sort([a with { Requires = ["absent"] }]), "missing");
        Reject(() => ModuleCatalog.Sort([a with { After = ["b"] }, b with { Requires = ["a"] }]), "cyclic");
        Reject(() => ModuleCatalog.Sort([a with { Side = wrong }]), "wrong side");
        Reject(() => ModuleCatalog.Sort([a with { Id = "host" }]), "invalid");
        Console.WriteLine($"PASS {ModuleCatalog.Target} plan count={plan.Length} shuffles=100 invalid=6");
    }

    private static void Boundaries()
    {
        using var native = ModuleDefinition.ReadModule(typeof(GameMain).Assembly.Location);
        using var plugin = ModuleDefinition.ReadModule(typeof(VostokPlugin).Assembly.Location);
        var all = native.GetTypes().SelectMany(t => t.Methods).Where(m => m.HasBody).ToArray();
        static IEnumerable<int> Calls(MethodDefinition method, string token) =>
            method.Body.Instructions.Where(i => i.Operand is MethodReference call && call.FullName.Contains(token, StringComparison.Ordinal)).Select(i => i.Offset);
        var load = all.Single(m => m.Name == "TryLoadPlugin" && Calls(m, "PluginLoader::UnloadPlugin(").Any());
        var finish = all.Single(m => m.Name == "FinalizePluginLoad" && m.DeclaringType.Name == "PluginLoader");
        Require(Calls(load, "OnPluginThrowUnhandledException").Any() && Calls(finish, "OnPluginThrowUnhandledException").Any() &&
            !Calls(finish, "PluginLoader::UnloadPlugin(").Any(), "loader failure contract");
        var end = all.Single(m => m.Name == "EndRound" && m.DeclaringType.Name == "GameSession");
        Require(Calls(end, "GameSession::set_IsRunning").First() < Calls(end, "PluginRoundEndedDelegate::Invoke").Single(), "end boundary");
#if SERVER
        var start = all.Single(m => m.DeclaringType.Name.StartsWith("<StartGame>") && m.DeclaringType.DeclaringType.Name == "GameServer" && m.Name == "MoveNext");
        int before = Calls(start, "Character::Create(Barotrauma.CharacterInfo,").Max();
#else
        var start = all.Single(m => m.DeclaringType.Name == "GameSession" && m.Name == "StartRound" && m.FullName.Contains("::StartRound(Barotrauma.LevelData,"));
        int before = Calls(start, "GameSession::InitializeLevel(").Single();
#endif
        int invoke = Calls(start, "PluginRoundStartedDelegate::Invoke").Single();
        Require(before < invoke, "start boundary");
        var methods = plugin.GetTypes().SelectMany(t => t.Methods).Where(m => m.HasBody).ToArray();
        var registrations = (from method in methods
            from i in method.Body.Instructions
            where i.Operand is GenericInstanceMethod call && call.Name == "RegisterHook" &&
                call.GenericArguments[0].Name is "PluginRoundStartedDelegate" or "PluginRoundEndedDelegate"
            select method).ToArray();
        Require(registrations.Length == 2 && registrations.All(m => m.DeclaringType.Name == "RoundBinding"), "extra round owners");
        foreach (string op in new[] { "OnRoundStart", "OnRoundEnd" })
        {
            var callers = methods.Where(m => Calls(m, "Vostok.Vehicles.Plugin::" + op + "(").Any()).ToArray();
            Require(callers.Length == 1 && callers[0].DeclaringType.Name == nameof(VehiclesModule), "direct vehicle lifecycle path");
        }
        Require(methods.Where(m => m.DeclaringType.FullName is "Vostok.Vehicles.Plugin" or "Vostok.Menu.MenuRuntime")
            .All(m => !Calls(m, "HarmonyLib.Harmony::.ctor").Any() && !Calls(m, "HarmonyLib.Harmony::UnpatchSelf").Any()), "foreign Harmony owner");
        Console.WriteLine($"PASS engine IL start {before:x4} -> {invoke:x4}; init/content failure split, end ordering, one Vostok round hook pair");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Later(int x) => x + 1;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Ping(int x) => x + 1;
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Prefix(ref int __0)
    {
        if (__0 < 0) throw new InvalidOperationException("ambiguous prefix");
        __0++;
    }

    private static void SharedGuard()
    {
        int initial = PatchGuard.Tripped;
        for (int i = 0; i < FaultPolicy.TripLimit; i++)
        {
            int value = -1;
            try { Prefix(ref value); }
            catch (Exception error) { Require(ReferenceEquals(PatchGuard.Contain(error, target),error),"observer swallowed or replaced exception"); }
        }
        for (int i = 0; i < FaultPolicy.TripLimit; i++)
        {
            try { _ = Array.Empty<int>().Single(); } // originating throw site is framework code, not this assembly
            catch (Exception error) { Require(ReferenceEquals(PatchGuard.Contain(error, target),error),"observer swallowed or replaced exception"); }
        }
        Require(PatchGuard.Tripped == initial + 1, "observer ignored a local failure or attributed a foreign exception to the mod");
    }

    private static void Register(string name)
    {
        int count = routes.RegisteredChannelCount;
        ModCommands.Register(name, "fixture", _ => calls++);
#if CLIENT
        VostokNet.Receive(name + ".word", 8, _ => calls++);
        VostokNet.ReceiveSpan(name + ".span", 8, _ => calls++);
        VostokNet.ReceiveBytes(name + ".bytes", 8, _ => calls++);
        VostokNet.ReceiveFrame(name + ".frame", _ => calls++);
#else
        VostokNet.Receive(name + ".word", 8, (_, _) => calls++);
        VostokNet.ReceiveSpan(name + ".span", 8, (_, _, _, _) => calls++);
        VostokNet.ReceiveBytes(name + ".bytes", 8, (_, _, _, _) => calls++);
        VostokNet.ReceiveFrame(name + ".frame", (_, _) => calls++);
#endif
        Require(routes.RegisteredChannelCount == count, "partial routes visible");
        int before = calls;
        commands[name]([]);
        Require(calls == before, "command active before commit");
    }

    private sealed class Probe<T>(string name, string fault = "") : IModule, IContentModule, IRoundEnd
    {
        internal object Lease;
        internal bool Active;
        public void Attach(Harmony owner)
        {
            Lease = ModuleHost.Registration;
            owners.Add(owner.Id);
            events.Add("attach " + name);
            owner.Patch(target, prefix: new HarmonyMethod(typeof(LifecycleChecks), nameof(Prefix)));
            Register(name);
            if (fault == "collision") VostokNet.ReceiveFrame("a.frame",
#if CLIENT
                _ => { }
#else
                (_, _) => { }
#endif
            );
            if (fault == "command") ModCommands.Register("A", "fixture", _ => { });
            if (fault == "attach") throw new InvalidOperationException(fault);
        }

        public void OnContentLoaded(Harmony owner)
        {
            events.Add("content " + name);
            if (fault != "content") return;
            owner.Patch(AccessTools.Method(typeof(LifecycleChecks), nameof(Later)), prefix: new HarmonyMethod(typeof(LifecycleChecks), nameof(Prefix)));
            Register(name + ".later");
            throw new InvalidOperationException(fault);
        }

        public void RoundStart()
        {
            events.Add("start " + name);
            Active = true;
            if (fault == "start") throw new InvalidOperationException(fault);
        }

        public void RoundEnd()
        {
            events.Add("end " + name);
            Active = false;
            if (fault == "end") throw new InvalidOperationException(fault);
        }

        public void Release()
        {
            events.Add("release " + name);
            if (fault == "release") throw new InvalidOperationException(fault);
        }
    }

    private static void Published(params string[] names)
    {
        Require(ModuleHost.AttachedCount == names.Length && routes.RegisteredChannelCount == 4 * names.Length, "unexpected route count");
        var table = routes.Current;
        foreach (string name in names)
        {
            Require(table.TryGetWord(VostokNet.HashChannel(name + ".word"), out _) &&
                table.TryGetPayload(VostokNet.HashChannel(name + ".span"), out _) &&
                table.TryGetPayload(VostokNet.HashChannel(name + ".bytes"), out _) &&
                table.TryGetFrame(VostokNet.HashChannel(name + ".frame"), out _), "missing route: " + name);
            int before = calls;
            commands[name]([]);
            Require(calls == before + 1, "command lost: " + name);
        }
        var info = Harmony.GetPatchInfo(target);
        int actual = Ping(0);
        Require(actual == names.Length + 1 && info.Prefixes.Count == names.Length && info.Finalizers.Count == 0 &&
            names.All(n => info.Prefixes.Any(p => p.owner == "vostok." + n)), "wrong patch owners");
        Console.WriteLine($"PASS committed owners={names.Length} prefixes={actual-1} guards={info.Finalizers.Count} routes={routes.RegisteredChannelCount}");
    }

    private static GameSession Session(bool running)
    {
        var session = (GameSession)RuntimeHelpers.GetUninitializedObject(typeof(GameSession));
        session.IsRunning = running;
#if CLIENT
        GameMain.gameSession = session;
#else
        GameMain.GameSession = session;
#endif
        return session;
    }

    private static void Empty()
    {
        Require(routes.RegisteredChannelCount == 0 && ModuleHost.AttachedCount == 0 && hooks.Count == 0 && commands.Count == 0, "leaked registrations");
        Require(owners.All(id => !Harmony.HasAnyPatches(id)) && !Harmony.HasAnyPatches("vostok.host") &&
            Ping(0) == 1 && PatchGuard.Covered == 0 && VostokServices.Hooks == null, "leaked patches/services");
    }

#if SERVER
    private static bool NoStorage() => false;

    private static void Profiles()
    {
        static T Blank<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
        static void Set(object target, string field, object value) => AccessTools.Field(target.GetType(), field).SetValue(target, value);
        var clients = new List<Client>();
        var server = Blank<GameServer>();
        Set(server, "connectedClients", clients);
        GameMain.Server = server;
        var store = (ProfileStore)AccessTools.Field(typeof(PeopleHost), "store").GetValue(null);
        int Subjects() => ((IReadOnlyList<(string, string)>)AccessTools.Method(typeof(PcHost), "Subjects").Invoke(null, null)).Count;
        Character Spawn(ushort id)
        {
            var identity = Blank<CharacterInfo>();
            var character = Blank<Character>();
            Set(character, "ID", id);
            var remote = Blank<Client>();
            Set(remote, "characterInfo", identity);
            clients.Add(remote);
            Require(store.Create(Access.Id(remote), "Fixture Human", "", 0, out _) == PeopleError.Ok, "profile setup");
            PeopleHost.CreatePrefix(identity);
            PeopleHost.CreatePostfix(character, identity);
            Set(remote, "character", character);
            Set(remote, "CharacterID", id);
            Require(PeopleHost.Of(character) != null, "profile binding before start");
            return character;
        }

        using var root = new VostokPlugin();
        fixture = [new(0, "people", new PeopleModule())];
        var session = Session(false);
        root.Init();
        root.OnContentLoaded();
        var start = hooks.OfType<PluginRoundStartedDelegate>().Single();
        var end = hooks.OfType<PluginRoundEndedDelegate>().Single();
        bool passed = true;
        foreach (int n in new[] { 2, 16 })
        {
            clients.Clear();
            session.IsRunning = true;
            var first = Spawn(1);
            for (ushort i = 2; i <= n; i++) Spawn(i);
            var second = clients[1].Character;
            Require(Subjects() == n && PeopleHost.Introduce(first, second), "initial subjects and introduction");
            var gone = Spawn(51);
            clients.RemoveAt(n);
            var replaced = Spawn(52);
            Set(clients[n], "character", Blank<Character>());
            start(session);
            start(session);
            int after = PeopleHost.Live.Count;
            for (int tick = 0; tick < 4; tick++) { Timing.TotalTime += 0.5; PeopleHost.ServerUpdatePostfix(); }
            int subjects = Subjects();
            bool linked = PeopleHost.Of(first) is { } record && record.Account == Access.Id(clients[0]) &&
                (bool)AccessTools.Method(typeof(PeopleHost), "InUse").Invoke(null, [record.Account, record.Profile]);
            bool introduced = PeopleHost.Introduce(second, first);
            var late = Spawn((ushort)(n + 1));
            int total = PeopleHost.Live.Count;
            passed &= after == n && subjects == n && linked && introduced && total == n + 1 && PeopleHost.Of(late) != null &&
                PeopleHost.Of(gone) == null && PeopleHost.Of(replaced) == null;
            session.IsRunning = false;
            end(session);
            end(session);
            Require(PeopleHost.Live.Count == 0 && PeopleHost.Of(first) == null && Subjects() == 0, "previous round retained");
            Console.WriteLine($"profiles expected={n} after={after} pc={subjects} inUse={linked} rp={introduced} late={total} end={PeopleHost.Live.Count}");
        }
        Require(passed, "spawned profile lifecycle");
        clients.Clear();
        session.IsRunning = true;
        var old = Spawn(1);
        start(session);
        var replacement = Session(true);
        clients.Clear();
        var next = Spawn(1);
        start(replacement);
        Require(PeopleHost.Of(old) == null && PeopleHost.Of(next) != null && Subjects() == 1, "new spawn lost during late old teardown");
        replacement.IsRunning = false;
        end(replacement);
        root.Dispose();
        Empty();
        GameMain.Server = null;
        Console.WriteLine("PASS 2 and 16 players, late join, disconnected and replaced body excluded, session swap with reused id");
    }
#endif

    private sealed class Nested : IModule
    {
        internal bool failParent;
        public void Attach(Harmony parent)
        {
            ModCommands.Register("outer", "fixture", _ => calls++);
            ModuleHost.AttachOptional(parent, "bad", child => {
                ModuleHost.Patch(child, target, prefix: new HarmonyMethod(typeof(LifecycleChecks), nameof(Prefix)));
                ModCommands.Register("bad.inner", "fixture", _ => calls++);
                throw new InvalidOperationException("unknown map test layout");
            });
            ModuleHost.AttachOptional(parent, "good", child => {
                ModuleHost.Patch(child, AccessTools.Method(typeof(LifecycleChecks), nameof(Later)),
                    prefix: new HarmonyMethod(typeof(LifecycleChecks), nameof(Prefix)));
                ModCommands.Register("good.inner", "fixture", _ => calls++);
            });
            int before = calls;
            commands["good.inner"]([]);
            Require(calls == before && !commands.ContainsKey("bad.inner"), "child active before outer publication");
            if (failParent) throw new InvalidOperationException("parent rollback after accepted child");
        }
        public void RoundStart() { }
        public void Release() { }
    }

    private static void Optional()
    {
        logged.Clear();
        var foreign = new Harmony("fixture.foreign");
        foreign.Patch(target, prefix: new HarmonyMethod(typeof(LifecycleChecks), nameof(Prefix)));
        using var root = new VostokPlugin();
        var nest = new Nested(); fixture = [new(0, "nest", nest)];
        try {
            root.Init();
            Require(logged.Count(line => line.Contains("unknown map test layout")) == 1 &&
                logged.Single(line => line.Contains("unknown map test layout")).StartsWith("WARN:"), "optional not one warning");
            Require(!Harmony.HasAnyPatches("vostok.nest.bad") && Harmony.HasAnyPatches("vostok.nest.good") &&
                Harmony.HasAnyPatches("fixture.foreign") && Ping(0) == 2 && Later(0) == 2, "wrong patch retained/removed");
            int before=calls; commands["good.inner"]([]); commands["outer"]([]); Require(calls==before+2,"nested commands not committed");
            root.Dispose();
            Require(!commands.ContainsKey("good.inner") && !Harmony.HasAnyPatches("vostok.nest.good") && Ping(0) == 2 && Later(0)==1,"nested cleanup");
            nest.failParent = true; root.Init();
            Require(!commands.ContainsKey("outer") && !commands.ContainsKey("good.inner") && !Harmony.HasAnyPatches("vostok.nest.good"), "parent rollback leaks child");
            root.Dispose();
            try { throw new Exception("native failure"); }
            catch(Exception original) {Require(ReferenceEquals(PatchGuard.Contain(original,target),original), "exception silently swallowed");}
        } finally { foreign.UnpatchSelf(); root.Dispose(); }
        Console.WriteLine("PASS child unpublished until parent commit, own rollback on unsupported layout, one nonmodal warning, parent-fault cleanup, foreign patch retained, exception identity");
    }

#if CLIENT && SNOW_RD
    private sealed class SceneOnly : IModule
    {
        public void Attach(Harmony owner) => Vostok.Weather.WeatherClient.Attach(owner);
        public void RoundStart() { }
        public void Release() { }
    }
    private static IEnumerable<CodeInstruction> DifferentScene(IEnumerable<CodeInstruction> source)
    {
        foreach (var original in source) {
            if (original.opcode==System.Reflection.Emit.OpCodes.Ldstr && Equals(original.operand,"LosShader"))
                yield return new CodeInstruction(original) { operand="Fixture.Unknown.Scene" };
            else yield return original;
        }
    }

    private static void NativeSceneLease()
    {
        var drawMap = AccessTools.DeclaredMethod(typeof(GameScreen), nameof(GameScreen.DrawMap));
        using var root = new VostokPlugin();
        fixture = [new(0, "testbed", new SceneOnly())];
        root.Init();
        Require(Harmony.HasAnyPatches("vostok.testbed.scene") && commands.ContainsKey("vostok_snow_draw"), "actual weather scene refused: "+string.Join(";",ModuleHost.Failures));
        root.Dispose(); Empty(); Require(!Harmony.HasAnyPatches("vostok.testbed.scene"),"actual scene lease leaked");
        var other = new Harmony("fixture.other.scene");
        try {
            other.Patch(drawMap, transpiler: new HarmonyMethod(typeof(LifecycleChecks),nameof(DifferentScene)));
            logged.Clear(); root.Init();
            Require(ModuleHost.AttachedCount==1 && ModuleHost.Failures.Single().Contains("testbed.scene"), "unexpected failure scope: "+string.Join(";",ModuleHost.Failures));
            Require(logged.Count(line=>line.StartsWith("WARN: testbed.scene"))==1 && !commands.ContainsKey("vostok_snow_draw") &&
                    !Harmony.HasAnyPatches("vostok.testbed.scene") && Harmony.HasAnyPatches("fixture.other.scene"),"rejected actual scene leaked/removed foreign owner");
            root.Dispose(); Empty(); Require(Harmony.HasAnyPatches("fixture.other.scene"),"foreign world hook removed");
        } finally { other.UnpatchSelf(); root.Dispose(); }
        Console.WriteLine("PASS actual optional WeatherClient.Install -> two render adapters with native Harmony JIT and complete owned teardown; unknown foreign layout -> one optional warning, parent and foreign owner retained");
    }

    private static void Inspect()
    {
        fixture = [new(0, "inspect", new Vostok.Diagnostics.InspectorModule())];
        using var root = new VostokPlugin();
        root.Init();
        Require(commands.ContainsKey("vostok_inspect") && Harmony.HasAnyPatches("vostok.inspect"),"Inspector not installed: "+string.Join(";",ModuleHost.Failures));
        var draw = AccessTools.DeclaredMethod(typeof(GameScreen), nameof(GameScreen.Draw));
        var map = AccessTools.DeclaredMethod(typeof(GameScreen), nameof(GameScreen.DrawMap));
        Require(Harmony.GetPatchInfo(draw)?.Owners.Contains("vostok.inspect") == true && Harmony.GetPatchInfo(map)?.Owners.Contains("vostok.inspect") == true,"HUD/map not both owned");
        var before = Vostok.Contracts.SceneInspection.Sink;
        commands["vostok_inspect"](["on"]);
        Require(before==null && Vostok.Contracts.SceneInspection.Sink==null,"out-of-round sink was exposed");
        root.Dispose(); Empty();
        Require(!Harmony.HasAnyPatches("vostok.inspect"), "inspector patch remains");
        bool key=false;
        Require(Vostok.Diagnostics.InspectorModule.KeyEdge(ref key,true) && !Vostok.Diagnostics.InspectorModule.KeyEdge(ref key,true) &&
                !Vostok.Diagnostics.InspectorModule.KeyEdge(ref key,false) && Vostok.Diagnostics.InspectorModule.KeyEdge(ref key,true),"F8 not edge triggered");
        var l = new Microsoft.Xna.Framework.Vector2(-20,10); var r = new Microsoft.Xna.Framework.Vector2(80,10);
        Require(Vostok.Diagnostics.InspectorRenderer.Clip(ref l,ref r,20,20) && l.X==0 && r.X==19, "viewport clipping");
        Console.WriteLine("PASS debug command + real native JIT patch/unpatch, local out-of-round rejection, F8 edges, viewport clipping. Separate InspectAcceptance exercises frame/metrics/allocation.");
    }
#endif

    private static void Occupied()
    {
        fixture = [new(0, "a", new Probe<int>("a"))];
        var prior = new Harmony("vostok.a");
        prior.Patch(target, prefix: new HarmonyMethod(typeof(LifecycleChecks), nameof(Prefix)));
        try
        {
            using var root = new VostokPlugin();
            bool refused = false;
            try { root.Init(); }
            catch (InvalidOperationException error) when (error.Message.Contains("occupied", StringComparison.Ordinal)) { refused = true; }
            root.Dispose();
            int retained = Ping(0) - 1;
            Console.WriteLine($"occupied owner refused={refused} retained={retained}");
            Require(refused && retained == 1 && hooks.Count == 0 && commands.Count == 0 && !events.Contains("attach a"), "occupied Harmony owner replaced");
        }
        finally { prior.Unpatch(target, HarmonyPatchType.All, prior.Id); }
    }

    private static void Exercise()
    {
        using var root = new VostokPlugin();
        root.OnContentLoaded();
        failHook = true;
        fixture = [];
        Reject(root.Init, "hook fault");
        failHook = false;
        Empty();
        var anchor = new Probe<int>("a");
        var broken = new Probe<decimal>("r", "start");
        fixture = [
            new(0, "a", anchor),
            new(1, "b", new Probe<byte>("b", "attach")),
            new(2, "c", new Probe<sbyte>("c"), Requires: ["b"]),
            new(3, "d", new Probe<short>("d", "content")),
            new(4, "e", new Probe<ushort>("e"), Requires: ["d"]),
            new(5, "f", new Probe<uint>("f"), Requires: ["e"]),
            new(6, "r", broken),
            new(7, "s", new Probe<char>("s"), Requires: ["r"]),
            new(8, "z", new Probe<long>("z"), After: ["b", "d", "r"]),
            new(9, "collision", new Probe<float>("collision", "collision")),
            new(10, "duplicate", new Probe<double>("duplicate", "command")),
            new(11, "console", new Probe<bool>("console.fault")),
            new(12, "end", new Probe<ulong>("end", "end"))
        ];
        var session = Session(true);
        root.Init();
        root.Init();
        using var other = new VostokPlugin();
        Reject(other.Init, "already active");
        other.Dispose();
        var start = hooks.OfType<PluginRoundStartedDelegate>().Single();
        var stop = hooks.OfType<PluginRoundEndedDelegate>().Single();
        SharedGuard();
        Published("a", "d", "e", "f", "r", "s", "z", "end");
        Require(!commands.ContainsKey("b") && !commands.ContainsKey("console.fault") && !events.Contains("attach c"), "attach rollback");
        ulong baseline = ModuleHost.RoundGeneration;
        start(session);
        start(session);
        Require(ModuleHost.RoundGeneration == baseline && !anchor.Active, "premature start");
        session.IsRunning = false;
        stop(session);
        root.OnContentLoaded();
        root.OnContentLoaded();
        Require(!anchor.Active && ModuleHost.RoundGeneration == baseline, "resurrected session");
        Published("a", "r", "s", "z", "end");
        Require(Later(0) == 1 && !commands.ContainsKey("d.later") && !events.Contains("content e") &&
            events.IndexOf("release f") < events.IndexOf("release e") && events.IndexOf("release e") < events.IndexOf("release d"), "content cascade");
        var stale = commands["a"];
        session.IsRunning = true;
        start(session);
        start(session);
        stop(session);
        Published("a", "z", "end");
        Require(anchor.Active && !broken.Active && !events.Contains("start s") &&
            events.Count(e => e == "end r") == 1 && ModuleHost.RoundGeneration == baseline + 1, "round rollback");
        session.IsRunning = false;
        stop(session);
        stop(session);
        Published("a", "z");
        Require(!anchor.Active && events.Count(e => e == "end a") == 1, "duplicate end");
        session.IsRunning = true;
        start(session);
        session.Level = (Level)RuntimeHelpers.GetUninitializedObject(typeof(Level));
        start(session);
        var next = Session(true);
        start(next);
        session.IsRunning = false;
        stop(session);
        start(session);
        Require(ModuleHost.RoundGeneration == baseline + 4 && anchor.Active, "reused and stale session");
        root.Dispose();
        root.Dispose();
        Empty();
        int before = calls;
        stale([]);
        Require(calls == before && events.TakeLast(4).SequenceEqual(["end z", "end a", "release z", "release a"]), "stale command or teardown order");
        Console.WriteLine("PASS init/attach/content/start/end faults, hard vs order-only dependencies, scoped command + word/span/bytes/frame rollback, shared Harmony target");
        Console.WriteLine("PASS pre-content start/end, duplicate, level change, session replacement, stale end, reverse teardown");

        var current = new Probe<int>("a");
        fixture = [new(0, "a", current)];
        root.Init();
        var newStart = hooks.OfType<PluginRoundStartedDelegate>().Single();
        newStart(next);
        root.OnContentLoaded();
        root.OnContentLoaded();
        Require(ModuleHost.RoundGeneration == baseline + 5 && current.Active, "missed hot content");
        VostokNet.RemoveRoutes(anchor.Lease);
        ModCommands.Remove(anchor.Lease);
        next.IsRunning = false;
        stop(next);
        next.IsRunning = true;
        start(next);
        Require(current.Active && ModuleHost.RoundGeneration == baseline + 5, "old hooks escaped");
        Published("a");
        root.Dispose();
        Empty();

        root.Init();
        failContent = true;
        Reject(root.OnContentLoaded, "content barrier fault");
        failContent = false;
        root.OnContentLoaded();
        Empty();
        root.Init();
        root.OnContentLoaded();
        Require(current.Active && ModuleHost.RoundGeneration == baseline + 6, "hot content without event");
        root.Dispose();
        Empty();
        Console.WriteLine("PASS hot catch-up, stale owner rejection, fatal content cleanup, clean reattach");
        fixture = [new(0, "a", current), new(1, "z", new Probe<byte>("z", "release"))];
        root.Init();
        root.Dispose();
        Empty();
        Require(ModuleHost.RestartRequired, "cleanup failure not latched");
        Reject(root.Init, "restart required");
        Console.WriteLine("PASS failing release did not interrupt remaining cleanup; reattach refused");
    }

    public static int Main()
    {
        Environment.SetEnvironmentVariable("VOSTOK_DIAG_READONLY_PREFS", "1");
        var harness = new Harmony("fixture.lifecycle");
        try
        {
            Console.WriteLine($"game={typeof(GameMain).Assembly.GetName().Version} mvid={typeof(GameMain).Module.ModuleVersionId}");
            Boundaries();
            Plans();
            void Patch(Type type, string name, string prefix) => harness.Patch(AccessTools.Method(type, name), prefix: new HarmonyMethod(typeof(LifecycleChecks), prefix));
            Patch(typeof(VostokServices), "Mount", nameof(Mount));
            Patch(typeof(ModuleCatalog), "Build", nameof(Catalog));
            Patch(typeof(ModuleHost), "ContentLoaded", nameof(Content));
#if SERVER
            Patch(typeof(PeopleHost), "Attach", nameof(NoStorage));
            Profiles();
#endif
            Optional();
#if CLIENT && SNOW_RD
            NativeSceneLease();
            Inspect();
#endif
            Occupied();
            Exercise();
            Console.WriteLine("PASS isolated host lifecycle; no live game, storage or network");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            Console.Error.WriteLine("events: " + string.Join(", ", events));
            Console.Error.WriteLine("log: " + string.Join(", ", logged));
            return 2;
        }
        finally { harness.UnpatchSelf(); }
    }
}
