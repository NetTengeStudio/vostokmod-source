using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using Barotrauma;
using Barotrauma.Plugins;
using HarmonyLib;
#if SERVER
using Barotrauma.Networking;
#endif

namespace Vostok.Core;

// Read-only one-shot for comparing the first entity generation on the two native peers.
internal sealed class EntityStartupDiagnostics : IModule, IRoundReady, IRoundEnd
{
    private const string DoorName = "ekdockyard_vanillafix_door";
    private const ushort ReportedEntity = 926;
#if SERVER
    private const string Role = "server";
#else
    private const string Role = "client";
#endif
    private static readonly Identifier Door = DoorName.ToIdentifier();
    private static readonly Identifier ObserverId = "vostok.entitydiag.console".ToIdentifier();
    private Capture capture;

    public void Attach(Harmony harmony)
    {
        const string help = "Capture one upcoming round locally (arm in lobby on server and client). No gameplay changes.";
#if SERVER
        // Explicitly do not offer a remote trigger for this local disk/log diagnostic.
        ModCommands.Register("vostok_entity_diag", help, CommandFlags.None, Arm, remote: static (_, _, _) => { });
#else
        ModCommands.Register("vostok_entity_diag", help, Arm);
#endif
    }

    private void Arm(string[] args)
    {
        if (args.Length != 0) { ModLog.Message("Usage: vostok_entity_diag"); return; }
        if (capture != null) { ModLog.Message("Entity diagnostic already armed."); return; }
        if (VostokServices.Hooks is not { } hooks) { ModLog.Message("Entity diagnostic unavailable: update hooks missing."); return; }

        var pending = new Capture(this, hooks);
        capture = pending;
        try { pending.Begin(); }
        catch (Exception error) when (!FaultPolicy.IsFatal(error))
        {
            Finish("arm-failed");
            ModLog.Message("Entity diagnostic could not arm (" + error.GetType().Name + ").");
        }
    }

    public void RoundStart() => capture?.RoundStart(GameMain.GameSession);
    public void OnRoundReady(RoundContext context) => capture?.Ready(context.Generation);
    public void RoundEnd() { if (capture?.Started == true) Finish("round-ended"); }
    public void Release() => Finish("plugin-unloading");

    private void Finish(string reason)
    {
        var current = capture;
        if (current == null) return;
        capture = null;
        current.Stop(reason);
    }

    private sealed class Capture(EntityStartupDiagnostics owner, ISimpleHookService hooks)
    {
        private const int PendingLimit = 32;
        private const double WaitSeconds = 300;
        private const double AfterStartSeconds = 30;
        private readonly object gate = new();
        private readonly Mark[] waiting = new Mark[PendingLimit];
        private readonly Mark[] drain = new Mark[PendingLimit];
        private readonly long armedAt = Stopwatch.GetTimestamp();
        private readonly GameSession previousSession = GameMain.GameSession;
        private readonly string label = "[VOSTOK_ENTITY] role=" + Role + " armedUtc=" + DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        private PluginOnPostUpdateDelegate update;
        private GameSession sampledSession;
        private long startedAt;
        private int queued, recorded, overflow;
        private bool listening, closed;

        internal bool Started => startedAt != 0;

        internal void Begin()
        {
            DebugConsole.MessageHandler.Register(ObserverId, Observe);
            listening = true;
            update = Pulse;
            hooks.RegisterHook(update);
            var active = typeof(VostokPlugin).Assembly;
            var package = ModAssets.Package;
            string selectedSource = package == null ? "missing" : PackageSource(package);
            Write($"phase=armed game={GameMain.Version} modversion={SafeLabel(package?.ModVersion)} manifestGame={package?.GameVersion} packageSource={selectedSource} packageHash={package?.Hash?.StringRepresentation ?? "none"} loadedMvid={active.ManifestModule.ModuleVersionId} startLimitSec={WaitSeconds} postStartLimitSec={AfterStartSeconds}");
            if (package != null)
            {
                DescribeAssembly(package.Dir, "Client");
                DescribeAssembly(package.Dir, "Server");
            }
            int order = 0;
            foreach (var enabled in ContentPackageManager.EnabledPackages.All)
            {
                Write($"phase=package index={order++} name=\"{SafeLabel(enabled.Name)}\" source={PackageSource(enabled)} modversion={SafeLabel(enabled.ModVersion)} hash={enabled.Hash?.StringRepresentation ?? "none"}");
            }
        }

        // NamedEvent can run on a logging producer. No file IO, engine query or logging on this callback.
        private void Observe(ColoredText entry)
        {
            if (entry.IsCommand || !TryClassify(entry.Text, out Mark mark)) return;
            lock (gate)
            {
                if (closed) return;
                if (recorded >= PendingLimit) { overflow++; return; }
                recorded++;
                waiting[queued++] = mark with { Stamp = Stopwatch.GetTimestamp() };
            }
        }

        private void Drain()
        {
            int length;
            lock (gate)
            {
                length = queued;
                Array.Copy(waiting, drain, length);
                queued = 0;
            }
            for (int i = 0; i < length; i++)
            {
                var mark = drain[i];
                Write($"phase=native stage={mark.Kind} eventId={mark.EventId} entityId={mark.EntityId} targetPrefab={mark.Target} reportedIdMatch={mark.EntityId == ReportedEntity} observedMs={(long)Stopwatch.GetElapsedTime(armedAt, mark.Stamp).TotalMilliseconds}");
            }
        }

        private void Pulse(float _)
        {
            if (!ReferenceEquals(owner.capture, this)) return;
            try { PulseActive(); }
            catch (Exception error) when (!FaultPolicy.IsFatal(error))
            {
                Write("phase=observer-failed kind=" + error.GetType().Name);
                owner.Finish("observer-failed");
            }
        }

        private void PulseActive()
        {
            Drain();
            var session = GameMain.GameSession;
            if (!Started && session != null && !ReferenceEquals(session, previousSession) && !ReferenceEquals(session, sampledSession))
            {
                sampledSession = session;
                DescribeSubmarine("session-selected", session.SubmarineInfo);
            }
            if (Started ? Stopwatch.GetElapsedTime(startedAt).TotalSeconds >= AfterStartSeconds
                        : Stopwatch.GetElapsedTime(armedAt).TotalSeconds >= WaitSeconds)
            {
                owner.Finish(Started ? "capture-complete" : "no-round-start");
            }
        }

        internal void RoundStart(GameSession session)
        {
            if (Started) return;
            startedAt = Stopwatch.GetTimestamp();
            Drain();
            DescribeSubmarine("native-round-start", session?.Submarine?.Info ?? session?.SubmarineInfo);
            bool registered = ItemPrefab.Prefabs.TryGet(Door, out _);
            int matchingItems = 0;
            ushort firstMatchingId = 0;
            foreach (var item in Item.ItemList)
            {
                if (item.Removed || item.Prefab.Identifier != Door) continue;
                if (matchingItems++ == 0) firstMatchingId = item.ID;
            }
            var reported = Entity.FindEntityByID(ReportedEntity);
            string occupant = reported switch
            {
                null => "absent",
                Item item when item.Prefab.Identifier == Door => "target",
                Item => "other-item",
                _ => "other-entity"
            };
            Write($"phase=entity-snapshot prefab={DoorName} prefabRegistered={registered} loadedCount={matchingItems} firstLoadedId={firstMatchingId} reportedId={ReportedEntity} reportedIdOccupant={occupant}");
        }

        internal void Ready(ulong epoch) => Write($"phase=modules-ready epoch={epoch}");

        internal void Stop(string reason)
        {
            int dropped;
            lock (gate) { closed = true; dropped = overflow; }
            if (listening) DebugConsole.MessageHandler.Deregister(ObserverId);
            if (update != null) ModuleHost.Cleanup("entity diagnostic update", () => hooks.DeregisterHook(update));
            Drain();
            Write($"phase=end reason={reason} droppedNativeMarks={dropped}");
        }

        private void DescribeSubmarine(string stage, SubmarineInfo info)
        {
            // Do not open the submarine path or use SubmarineInfo.MD5Hash, whose getter can load the file.
            Write($"phase={stage} sub=\"{SafeLabel(info?.Name)}\" subType={info?.Type} saveEquality={info?.EqualityCheckVal}");
        }

        private void DescribeAssembly(string modRoot, string side)
        {
            var path = Path.Combine(modRoot, "Windows", side, "VostokMod" + side + ".dll");
            try
            {
                using var stream = File.OpenRead(path);
                if (stream.Length > 64L * 1024 * 1024)
                {
                    Write($"phase=package-binary side={side} status=unavailable error=oversize");
                    return;
                }
                string sha = Convert.ToHexString(SHA256.HashData(stream));
                stream.Position = 0;
                using var pe = new PEReader(stream);
                var md = pe.GetMetadataReader();
                Guid mvid = md.GetGuid(md.GetModuleDefinition().Mvid);
                string guid = "missing";
                foreach (var entry in pe.ReadDebugDirectory())
                {
                    if (entry.Type != DebugDirectoryEntryType.CodeView) continue;
                    guid = pe.ReadCodeViewDebugDirectoryData(entry).Guid.ToString("D");
                    break;
                }
                Write($"phase=package-binary side={side} sha256={sha} mvid={mvid} codeViewGuid={guid}");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or BadImageFormatException or InvalidOperationException)
            {
                // Exception messages can contain personal install paths.
                Write($"phase=package-binary side={side} status=unavailable error={error.GetType().Name}");
            }
        }

        private void Write(string detail)
        {
            string line = label + " " + detail;
#if SERVER
            // Write directly to the local log, not GameServer.Log (which also relays to permitted clients).
            if (GameMain.Server?.ServerSettings is { SaveServerLogs: true, ServerLog: { } local })
            {
                try { local.WriteLine(line, ServerLog.MessageType.ServerMessage); return; }
                catch (Exception error) when (!FaultPolicy.IsFatal(error))
                {
                    // Local log IO must not escape into the engine; never echo its exception text.
                }
            }
#endif
            try { ModLog.Message(line); }
            catch (Exception error) when (!FaultPolicy.IsFatal(error))
            {
                // Optional diagnostics must not interfere with game start.
            }
        }
    }

    private enum Stage
    {
        LevelIdentified, LevelGenerated, GeneratedPrematureEntityEvents, BadSubmarine,
        MissingPrefab, ClientMissingEntity, ServerMissingItem
    }

    private readonly record struct Mark(Stage Kind, ushort EventId = 0, ushort EntityId = 0, bool Target = false, long Stamp = 0);

    private static bool TryClassify(string text, out Mark mark)
    {
        mark = default;
        if (string.IsNullOrEmpty(text)) return false;
        if (text.StartsWith("Level identifier:", StringComparison.Ordinal)) mark = new(Stage.LevelIdentified);
        else if (text.StartsWith("Generated level with the seed ", StringComparison.Ordinal)) mark = new(Stage.LevelGenerated);
        else if (text.StartsWith("WARNING: Entity events have been created during level generation.", StringComparison.Ordinal)) mark = new(Stage.GeneratedPrematureEntityEvents);
        else if (text.StartsWith("Couldn't start game session,", StringComparison.Ordinal)) mark = new(Stage.BadSubmarine);
        else if (text.StartsWith("Error loading item - item prefab ", StringComparison.Ordinal) &&
                 text.Contains(" not found.", StringComparison.Ordinal))
            mark = new(Stage.MissingPrefab, Target: text.Contains("(identifier \"ekdockyard_vanillafix_door\")", StringComparison.OrdinalIgnoreCase));
        else if (text.StartsWith("Received msg ", StringComparison.Ordinal) && text.EndsWith(" not found", StringComparison.Ordinal) &&
                 TryIds(text, "Received msg ", ", entity ", " not found", out ushort clientEvent, out ushort clientEntity))
            mark = new(Stage.ClientMissingEntity, clientEvent, clientEntity);
        else if (text.Contains(" has reported an error: Missing item ", StringComparison.Ordinal) &&
                 TryIds(text, "(event id ", ", entity id ", ").", out ushort serverEvent, out ushort serverEntity))
            mark = new(Stage.ServerMissingItem, serverEvent, serverEntity, text.Contains(" (ekdockyard_vanillafix_door), sub:", StringComparison.OrdinalIgnoreCase));
        else return false;
        return true;
    }

    private static bool TryIds(string text, string first, string middle, string last, out ushort eventId, out ushort entityId)
    {
        eventId = entityId = 0;
        int begin = text.IndexOf(first, StringComparison.Ordinal);
        if (begin < 0) return false;
        begin += first.Length;
        int split = text.IndexOf(middle, begin, StringComparison.Ordinal);
        if (split < 0 || !ushort.TryParse(text.AsSpan(begin, split - begin), NumberStyles.None, CultureInfo.InvariantCulture, out eventId)) return false;
        split += middle.Length;
        int end = text.IndexOf(last, split, StringComparison.Ordinal);
        return end >= 0 && ushort.TryParse(text.AsSpan(split, end - split), NumberStyles.None, CultureInfo.InvariantCulture, out entityId);
    }

    private static string PackageSource(ContentPackage package) =>
        ContentPackageManager.LocalPackages.Contains(package) ? "local" :
        ContentPackageManager.WorkshopPackages.Contains(package) ? "workshop" : "core-or-other";

    private static string SafeLabel(string text)
    {
        if (string.IsNullOrEmpty(text)) return "none";
        if (text.IndexOfAny(['/', '\\', ':']) >= 0) return "redacted";
        Span<char> safe = stackalloc char[Math.Min(80, text.Length)];
        for (int i = 0; i < safe.Length; i++)
        {
            char c = text[i];
            safe[i] = char.IsLetterOrDigit(c) || c is ' ' or '-' or '_' or '.' or '(' or ')' ? c : '_';
        }
        return new string(safe);
    }
}
