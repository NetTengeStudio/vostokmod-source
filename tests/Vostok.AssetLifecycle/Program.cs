using System.Xml;
using System.Xml.Linq;
using Mono.Cecil;
using Vostok.Assets;
using Vostok.Intro;

int checks = 0;
void Check(bool expected, string title)
{
    if (!expected) throw new InvalidOperationException(title);
    checks++;
}

void Reject<T>(Action action, string title) where T : Exception
{
    try { action(); }
    catch (T) { checks++; return; }
    throw new InvalidOperationException(title);
}

void TestCycle()
{
    var gate = new AssetCycle();
    Check(!gate.Begin(out _) && !gate.Relaunch(0), "offline");
    gate.Request();
    int revision = gate.Revision;
    gate.Request();
    Check(gate.Revision == revision && gate.Phase == AssetPhase.Pending, "coalesced activation");
    Check(gate.Begin(out int stale) && !gate.Begin(out _), "single transaction");
    gate.Request();
    Check(!gate.Complete(stale, true), "obsolete transaction");
    Check(gate.Begin(out int current) && gate.Complete(current, false), "failed transaction");
    Check(!gate.Relaunch(stale) && gate.Relaunch(current) && !gate.Relaunch(current), "one click launch");
    gate.Request();
    Check(gate.Phase == AssetPhase.Relaunching, "uninterruptible launch");
    gate.CancelRelaunch();
    Check(gate.Phase == AssetPhase.Blocked, "failed launch does not unlock");
    gate.Request();
    Check(gate.Begin(out stale), "retry");
    gate.Stop();
    Check(!gate.Complete(stale, true) && gate.Phase == AssetPhase.Offline, "disable during activation");
    Check(Toggle(ref gate), "warm cycle");
    long begin = GC.GetAllocatedBytesForCurrentThread();
    for (int i = 0; i < 10_000; i++) if (!Toggle(ref gate)) throw new InvalidOperationException("toggle");
    long bytes = GC.GetAllocatedBytesForCurrentThread() - begin;
    Check(bytes == 0, "ticket path allocations");
    Console.WriteLine($"10000 activation gate cycles: {bytes} B (pure gate, not game UI)");
}

static bool Toggle(ref AssetCycle gate)
{
    gate.Request();
    gate.Request();
    if (!gate.Begin(out int ticket) || !gate.Complete(ticket, true) || gate.Relaunch(ticket)) return false;
    gate.Stop();
    return gate.Phase == AssetPhase.Offline;
}

void TestReadiness()
{
    AssetCycle cycle = default;
    Check(cycle.Read(false, true).Phase == AssetPhase.Offline, "unloaded cannot signal pending");
    cycle.Request();
    Check(cycle.Read(true, false).Pending && !cycle.Read(true, false).Ready, "manual activation requested");
    Check(cycle.Begin(out var manual) && cycle.Complete(manual, true), "manual commit");
    Check(cycle.Read(true, false) is { Ready: true, Pending: false, Blocked: false, RestartRequired: false }, "manual access");
    Check(cycle.Read(true, true).Pending, "server reorder invalidates immediately");
    cycle.Request();
    Check(cycle.Begin(out var sync), "server enable starts");
    Check(cycle.Read(true, false).Pending, "server activation is not a permanent failure");
    cycle.Request();
    Check(!cycle.Complete(sync, true), "old asynchronous completion ignored");
    Check(cycle.Begin(out sync) && cycle.Complete(sync, false), "corrupt asset");
    Check(cycle.Read(true, false) is { Blocked: true, RestartRequired: false }, "repair instead of launch");
    cycle.Request();
    Check(cycle.Begin(out sync) && cycle.Complete(sync, false, true), "engine restart required");
    var fault = cycle.Read(true, false);
    Check(fault.RestartRequired && !fault.Ready && !fault.Pending && fault.Revision == sync, "explicit restart");
    Check(cycle.Relaunch(sync) && !cycle.Read(true, false).RestartRequired && !cycle.Relaunch(sync), "no repeated click");
    cycle.CancelRelaunch();
    Check(cycle.Read(true, false).RestartRequired, "failed launch keeps gate");
    cycle.Request();
    Check(cycle.Begin(out sync) && cycle.Complete(sync, true) && !cycle.Relaunch(fault.Revision), "retry discards old dialog");
    int total = 0;
    long before = GC.GetAllocatedBytesForCurrentThread();
    for (int i = 0; i < 250000; i++)
    {
        var state = cycle.Read(true, false);
        if (state.Ready && !state.Blocked && !state.RestartRequired && !state.Pending && state.Revision == sync) total++;
    }
    long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
    Check(bytes == 0 && total == 250000, "read-only snapshot allocations");
    cycle.Stop();
    Check(!cycle.Read(false, false).Ready && !cycle.Complete(sync, true), "no obsolete commit after unload");
    Console.WriteLine($"250000 readiness snapshots: {bytes} B");
}

void TestRecovery(string dir)
{
    const string server = "192.0.2.3:27123";
    string[] options = ["-skipintro", "-username", "Тест \"А & Б\""];
    string[] current = ["-connect", "Vostok", server, ..options];
    Check(RelaunchPlan.Compose(options, server).SequenceEqual(current), "menu join prefixed for native parser");
    Check(RelaunchPlan.Compose(["-connect", "Старый", "127.0.0.1:1234", ..options], server).SequenceEqual(current), "live peer wins over old argv");
    Check(RelaunchPlan.Compose(["+connect_lobby", "123", ..options], server).SequenceEqual(current), "lobby to direct");
    Check(RelaunchPlan.Compose(current, lobby: 456).SequenceEqual(["+connect_lobby", "456", ..options]), "direct to Steam lobby");
    Check(RelaunchPlan.Compose(current).SequenceEqual(options), "do not rejoin stale server in manual flow");
    Check(RelaunchPlan.Compose([], "[2001:db8::1]:27015")[2] == "[2001:db8::1]:27015", "IPv6 endpoint");
    Check(RelaunchPlan.Compose([], "76561198000000000,76561198000000001")[2].Contains(','), "preserve endpoint list");
    foreach (string[] invalid in new string[][] {
        ["-connect"], ["+connect_lobby", "0"], ["-skipintro", "-connect", "late", server],
        ["-connect", "test", server, "+connect_lobby", "1"], ["-auth_password=private"],
        ["-password", "private"], ["-ownerkey", "0"], ["-username", "-password"], ["-username"],
        ["-ticket", "value"], ["--access-token=private"], ["-lenienthandshake"], ["-skipintro", "unknown"] })
        Reject<InvalidDataException>(() => RelaunchPlan.Compose(invalid, server), "ambiguous or sensitive replay");
    foreach (string invalid in new[] { "", "-password", "user:pass@server", "ab\n-c", "server?token=t", "a,,b" })
        Reject<InvalidDataException>(() => RelaunchPlan.Compose([], invalid), "invalid endpoint");
    Reject<InvalidDataException>(() => RelaunchPlan.Compose([], server, 33), "conflicting endpoints");
    string config = Path.Combine(dir, "rollback.xml");
    string[] packages = ["LocalMods/Vostok/filelist.xml", "WorkshopMods/Pack/filelist.xml"];
    const string core = "Vanilla.xml";
    File.WriteAllText(config, "<config language='Русский'>\r\n<!--preserve--><player name='A'/><contentpackages><corepackage path='old'/><regularpackages/></contentpackages></config>");
    var original = File.ReadAllBytes(config);
    Reject<IOException>(() => RelaunchPlan.SaveAndLaunch(config, core, packages, () =>
    {
        Check(RelaunchPlan.Matches(RelaunchPlan.Read(config), core, packages), "order committed before launch");
        throw new IOException();
    }), "simulated process failure");
    Check(original.SequenceEqual(File.ReadAllBytes(config)), "byte-identical failed-launch rollback");
    Reject<IOException>(() => RelaunchPlan.SaveAndLaunch(config, core, packages, () =>
    {
        File.WriteAllText(config, "<config newer='true'/>");
        throw new IOException();
    }), "race with external config writer");
    Check(File.ReadAllText(config) == "<config newer='true'/>", "preserve external changes");
    Reject<InvalidDataException>(() => RelaunchPlan.Save(config, core, [packages[0], packages[0].ToUpperInvariant()]), "duplicate path");
    File.WriteAllText(config, "<config><contentpackages/><ContentPackages/></config>");
    Reject<InvalidDataException>(() => RelaunchPlan.Save(config, core, packages), "native case-insensitive duplicate");
    Check(!Directory.EnumerateFiles(dir, "*.tmp").Any(), "no leftover rollback files");
}

void TestIntro(string dir)
{
    Check(IntroReadiness.Boarding(0, true, false) == BoardingStep.Wait, "empty crew");
    Check(IntroReadiness.Boarding(0, true, true) == BoardingStep.Try, "available");
    Check(IntroReadiness.Boarding(IntroReadiness.HardFallbackSec - 0.01f, false, true) == BoardingStep.Wait, "sync grace");
    Check(IntroReadiness.Boarding(IntroReadiness.HardFallbackSec, false, true) == BoardingStep.Try, "hard fallback");
    Check(IntroReadiness.ReadyToStart(IntroReadiness.BarrierTimeoutSec - 0.01f, 1, 2, true) == BoardingStep.Wait, "barrier wait");
    Check(IntroReadiness.ReadyToStart(IntroReadiness.BarrierTimeoutSec, 1, 2, true) == BoardingStep.Try, "barrier partial release");
    Check(IntroReadiness.Boarding(IntroReadiness.ExpireSec, true, false) == BoardingStep.Wait, "recoverable delay");
    Check(IntroReadiness.Boarding(IntroReadiness.ExpireSec + 0.01f, true, true) == BoardingStep.Expired, "hard deadline");
    bool notified = false;
    Check(IntroReadiness.AwaitWeather(24.99, 25, ref notified, out bool warn) && !warn, "warmup");
    Check(!IntroReadiness.AwaitWeather(25, 25, ref notified, out warn) && warn, "one warning");
    Check(!IntroReadiness.AwaitWeather(26, 25, ref notified, out warn) && !warn, "no repeat");
    int loads = 0;
    string Resolve(string path) => Path.Combine(dir, path);
    string Load(string name) { loads++; return name; }
    string Select() => IntroResources.Optional(IntroResources.PrimaryClick, Resolve, Load) ??
        IntroResources.Optional(IntroResources.LocalClick, Resolve, Load);
    Check(Select() == null && loads == 0, "no decoder on absent candidates");
    foreach (string candidate in new[] { IntroResources.LocalClick, IntroResources.PrimaryClick })
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Resolve(candidate)));
        File.WriteAllBytes(Resolve(candidate), Array.Empty<byte>());
        Check(Select() == candidate, "optional precedence");
    }
    Check(loads == 2, "one candidate per successful lookup");
}

void TestRestart(string dir)
{
    string config = Path.Combine(dir, "config_player.xml");
    const string core = "Content/Core/filelist.xml";
    string[] list = ["LocalMods/Восток 10/filelist.xml", "WorkshopMods/A & B/filelist.xml"];
    File.WriteAllText(config, "<config language='Русский'><controls><key id='tab'/></controls><contentpackages><corepackage path='old'/><regularpackages/></contentpackages></config>");
    var old = RelaunchPlan.Read(config);
    RelaunchPlan.Save(config, core, list);
    var doc = RelaunchPlan.Read(config);
    Check(RelaunchPlan.Matches(doc, core, list), "exact content order");
    Check(!RelaunchPlan.Matches(doc, "Other", list), "core mismatch");
    Check(!RelaunchPlan.Matches(doc, core, list.Reverse().ToArray()), "order matters");
    Check(!RelaunchPlan.Matches(doc, core, list[..1]), "package count");
    Check(XNode.DeepEquals(doc.Root.Element("controls"), old.Root.Element("controls")) &&
        (string)doc.Root.Attribute("language") == "Русский", "preserve settings");
    var bytes = File.ReadAllBytes(config);
    RelaunchPlan.Save(config, core, list);
    Check(bytes.SequenceEqual(File.ReadAllBytes(config)), "idempotent save");
    Reject<InvalidDataException>(() => RelaunchPlan.Save(config, "", list), "empty core");
    Check(bytes.SequenceEqual(File.ReadAllBytes(config)), "invalid save leaves config untouched");
    File.WriteAllText(config, "<!DOCTYPE config><config/>");
    Reject<XmlException>(() => RelaunchPlan.Save(config, core, list), "no DTD");
    File.WriteAllText(config, "<config><contentpackages/><contentpackages/></config>");
    Reject<InvalidDataException>(() => RelaunchPlan.Save(config, core, list), "ambiguous config");
    Check(!Directory.EnumerateFiles(dir, "*.tmp").Any(), "no temporary files");
    var approvals = XDocument.Parse("<ApprovedAssemblies><ApprovedAssembly filePath='client' hash='00ab'/></ApprovedAssemblies>");
    Check(RelaunchPlan.Approved(approvals, "client", "00AB"), "persisted approval");
    Check(!RelaunchPlan.Approved(approvals, "client", "11ab") && !RelaunchPlan.Approved(approvals, "server", "00ab"), "changed assembly/path");
    approvals.Root.Add(new XElement(approvals.Root.Element("ApprovedAssembly")));
    Check(!RelaunchPlan.Approved(approvals, "client", "00ab"), "ambiguous approval");
    string app = Path.Combine(dir, "Barotrauma.exe");
    string dll = Path.Combine(dir, "Barotrauma.dll");
    string host = Path.Combine(dir, "dotnet");
    string unknown = Path.Combine(dir, "unknown");
    foreach (string name in new[] { app, dll, host, unknown }) File.WriteAllText(name, "");
    string[] argv = ["-nocrashreport", "а б", "", "a\"b", "&()", "c:\\folder\\", "-connect", "localhost:1234"];
    var native = RelaunchPlan.Create(app, dll, argv);
    Check(!native.UseShellExecute && native.WorkingDirectory == dir && native.FileName == app &&
        native.ArgumentList.SequenceEqual(argv), "native argv");
    var managed = RelaunchPlan.Create(host, dll, argv);
    Check(!managed.UseShellExecute && managed.ArgumentList.SequenceEqual(argv.Prepend(dll)), "dotnet argv");
    Reject<IOException>(() => RelaunchPlan.Create(unknown, dll, argv), "unknown host");
    Reject<IOException>(() => RelaunchPlan.Create("Barotrauma.exe", dll, argv), "relative host");
    Reject<IOException>(() => RelaunchPlan.Create(app, unknown, argv), "unexpected entry assembly");
}

void Inspect(string platform)
{
    string path = Path.Combine(AppContext.BaseDirectory, platform);
    using var client = ModuleDefinition.ReadModule(Path.Combine(path, "Barotrauma.dll"));
    using var core = ModuleDefinition.ReadModule(Path.Combine(path, "BarotraumaCore.dll"));
    var types = client.GetTypes().Concat(core.GetTypes()).ToLookup(t => t.FullName);
    TypeDefinition Type(string name) => types["Barotrauma." + name].First();
    MethodDefinition Method(string owner, string name, params string[] parameters) =>
        Type(owner).Methods.Single(m => m.Name == name && m.Parameters.Select(p => p.ParameterType.Name).SequenceEqual(parameters));
    Check(Method("ContentPackageManager/EnabledPackages", "SortContent").IsStatic, "sort hook");
    Check(Method("Networking.GameClient", "StartGame", "IReadMessage").ReturnType.FullName.Contains("IEnumerable") &&
        Method("Networking.GameClient", "SendStartGameResponse", "Boolean").ReturnType.Name == "Void" &&
        Method("Networking.GameClient", "SendJoinOngoingRequest", "GUIButton").ReturnType.Name == "Boolean", "native lobby gates");
    var activate = Type("ModDownloadScreen").NestedTypes.SelectMany(t => t.Methods)
        .Where(m => m.HasBody).Select(m => m.Body.Instructions.Where(i => i.Operand is MethodReference)
            .Select(i => ((MethodReference)i.Operand).Name).ToList()).Where(calls => calls.Contains("RefreshAndSelectLobby")).ToArray();
    Check(activate.Length >= 2 && activate.All(calls => calls.IndexOf("BackUp") >= 0 &&
        calls.IndexOf("BackUp") < calls.IndexOf("SetCore") && calls.IndexOf("SetCore") < calls.IndexOf("SetRegular") &&
        calls.IndexOf("SetRegular") < calls.IndexOf("RefreshAndSelectLobby")), "active package order before lobby");
    Check(Method("Networking.GameClient", "OnClientPeerDisconnect", "PeerDisconnectPacket").Body.Instructions.Any(i =>
        i.Operand is MethodReference m && m.Name == "Restore"), "native package restore on disconnect");
    Check(Method("GameMain", "OnExiting", "Object", "EventArgs").Body.Instructions.Any(i =>
        i.Operand is MethodReference m && m.Name == "Quit"), "native orderly quit");
    Check(!Method("MainMenuScreen", "SelectTab", "Tab").IsStatic && !Method("GameMain", "Update", "GameTime").IsStatic, "menu and update hooks");
    Check(Type("GameMain").Fields.Any(f => !f.IsStatic && f.Name == "ConnectCommand" && !f.IsInitOnly) &&
        Type("GameMain").Fields.Any(f => f.Name == "ConsoleArguments" && f.IsInitOnly), "mutable queue and immutable original argv");
    var update = Method("GameMain", "Update", "GameTime").Body.Instructions;
    int command = update.First(i => i.Operand is FieldReference f && f.Name == "ConnectCommand").Offset;
    int screen = update.First(i => i.Operand is MethodReference m && m.Name == "Update" && m.DeclaringType.Name == "Screen").Offset;
    Check(command < screen, "autojoin precedes normal menu input");
    Check(Method("Inventory", "get_SlotSpriteSmall").Body.Instructions.Any(i => i.Operand is MethodReference m && m.Name == "get_SlotSpriteSmall"), "recursive lazy sprite getter");
    Check(Type("Inventory").Fields.Any(f => f.IsStatic && f.Name == "slotSpriteSmall") &&
        Type("CharacterInventory").Fields.Any(f => f.IsStatic && f.Name == "limbSlotIcons"), "native leases");
    Check(Type("ContentPackageManager").Fields.Any(f => f.Name == "ApprovedAssembliesFilePath"), "native approval path");
    Check(Type("TextureLoader").Methods.Any(m => m.Name == "FromStream" && m.Parameters.Any(p => p.Name == "handleExceptions")), "local decode path");
    Check(Type("DebugConsole").Methods.Where(m => m.Name == "ThrowError" && m.HasBody).Any(m =>
        m.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "isOpen")), "native error opens console");
    Console.WriteLine($"{platform} {client.Assembly.Name.Version} native lifecycle IL verified");
}

string directory = Directory.CreateTempSubdirectory("vostok ui ").FullName;
try
{
    TestCycle();
    TestReadiness();
    TestRecovery(directory);
    TestIntro(directory);
    TestRestart(directory);
    Inspect("Windows");
    Inspect("Linux");
    Console.WriteLine($"PASS {checks} checks");
}
finally { Directory.Delete(directory, recursive: true); }
