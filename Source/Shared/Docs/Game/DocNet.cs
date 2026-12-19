using System;
using System.Collections.Generic;
using Barotrauma;
using Barotrauma.Networking;
using HarmonyLib;
using Vostok.Core;
using Vostok.Net;

namespace Vostok.Docs {
    public sealed class DocNet : IModule, IRoundEnd {
        public const string Channel = ChannelRegistry.DocsChannel;
        public const int MaxReplyBytes = VostokNetProtocol.MaxPayloadBytes;
        internal const int ChunkPayloadBytes = 16 * 1024;
        internal const int MaxChunksPerTick = 2;
        internal const double PendingChunkTtlSec = 30.0;
        internal const byte ChunkFrameMarker = 0xFE;
        private const int ChunkHeaderBytes = 9; // [marker:1][transferId:4][chunkIdx:2][chunkCount:2]

        internal static List<byte[]> SplitForWire(ReadOnlySpan<byte> payload, uint transferId) {
            var frames = new List<byte[]>();
            if (payload.Length <= ChunkPayloadBytes) {
                frames.Add(payload.ToArray());
                return frames;
            }
            int chunkCount = (payload.Length + ChunkPayloadBytes - 1) / ChunkPayloadBytes;
            if (chunkCount > ushort.MaxValue)
                throw new InvalidOperationException($"DocNet payload too large for chunking: {payload.Length}");
            for (int i = 0; i < chunkCount; i++) {
                int off = i * ChunkPayloadBytes;
                int len = Math.Min(ChunkPayloadBytes, payload.Length - off);
                byte[] frame = new byte[ChunkHeaderBytes + len];
                frame[0] = ChunkFrameMarker;
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(1, 4), transferId);
                System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(5, 2), (ushort)i);
                System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(7, 2), (ushort)chunkCount);
                payload.Slice(off, len).CopyTo(frame.AsSpan(ChunkHeaderBytes));
                frames.Add(frame);
            }
            return frames;
        }

#if SERVER
        private static readonly List<DocType> registered = new List<DocType>();

        public static void Register(DocType type) {
            if (type == null || registered.Exists(t => t.Id == type.Id)) { return; }
            registered.Add(type);
        }

        private static readonly string File = "docs.bin";

        internal readonly record struct StorageScope(SaveUtil.SaveType SaveType, string SaveFolder, string FileName) {
            internal bool IsBound => !string.IsNullOrWhiteSpace(SaveFolder) && !string.IsNullOrWhiteSpace(FileName);
            internal bool Matches(in StorageScope other) =>
                IsBound && other.IsBound && SaveType == other.SaveType &&
                string.Equals(System.IO.Path.GetFullPath(SaveFolder).TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar),
                    System.IO.Path.GetFullPath(other.SaveFolder).TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar),
                    StringComparison.OrdinalIgnoreCase) &&
                string.Equals(FileName, other.FileName, StringComparison.OrdinalIgnoreCase);
        }

        private static StorageScope activeScope;
        internal static StorageScope ActiveStorageScope => activeScope;

        internal static StorageScope ResolveStorageScope(Func<SaveUtil.SaveType, string> folderResolver, string fileName, bool isDedicatedServerHost = true) {
            ArgumentNullException.ThrowIfNull(folderResolver);
            if (string.IsNullOrWhiteSpace(fileName)) { throw new ArgumentException("Document file name is required", nameof(fileName)); }
            // Dedicated server host (VostokModServer.dll) is structurally always Multiplayer,
            // even during GameMain.Init() before StartServer() assigns GameMain.NetworkMember.
            SaveUtil.SaveType saveType = isDedicatedServerHost ? SaveUtil.SaveType.Multiplayer : SaveUtil.SaveType.Singleplayer;
            string folder = folderResolver(saveType);
            if (string.IsNullOrWhiteSpace(folder)) { throw new InvalidOperationException($"Resolved empty save folder for {saveType}"); }
            return new StorageScope(saveType, folder, fileName);
        }

        private static void BindStorageScope(StorageScope scope) {
            if (!scope.IsBound) { throw new InvalidOperationException("Cannot bind uninitialized DocNet StorageScope"); }
            if (activeScope.IsBound && !activeScope.Matches(in scope)) {
                throw new InvalidOperationException($"Refusing to switch DocNet StorageScope mid-session ({activeScope.SaveType}:{activeScope.SaveFolder} -> {scope.SaveType}:{scope.SaveFolder})");
            }
            activeScope = scope;
        }

        internal static void ResetStorageScopeForTest() => activeScope = default;
        internal static void BindStorageScopeForTest(in StorageScope scope) { activeScope = default; BindStorageScope(scope); }
        internal static bool WriteToScopeForTest(in StorageScope targetScope, ReadOnlySpan<byte> data, out string error) {
            if (!activeScope.IsBound) { error = "DocNet StorageScope is not initialized"; return false; }
            if (!activeScope.Matches(in targetScope)) {
                error = $"StorageScope mismatch ({activeScope.SaveType}:{activeScope.SaveFolder} != {targetScope.SaveType}:{targetScope.SaveFolder})";
                return false;
            }
            DocFile.WriteStored(ModStorage.For(activeScope.SaveFolder), activeScope.FileName, data, () => 0.0);
            error = null;
            return true;
        }

        private static DocStore store;
        private static bool frozen;
        private static DocServer server;
        private static readonly WireWriter reply = new WireWriter(1024);
        private static readonly WireWriter disk = new WireWriter(1 << 16);
        private static readonly List<DocPush> pushes = new List<DocPush>();
        private static double nextPrune;
        private static uint nextTransferId;

        private sealed class OutgoingChunk {
            internal readonly NetworkConnection Connection;
            internal readonly byte[] Data;
            internal OutgoingChunk(NetworkConnection connection, byte[] data) { Connection = connection; Data = data; }
        }
        internal const int MaxOutgoingChunkQueue = 256;
        internal const int MaxOutgoingChunkBytes = 2 * 1024 * 1024;
        internal const int MaxOutgoingBytesPerConnection = 1024 * 1024;
        private static readonly Queue<OutgoingChunk> outgoingChunks = new Queue<OutgoingChunk>();
        private static int outgoingChunkBytes;
        private static PluginClientDisconnectedDelegate disconnectHook;
        internal static int PendingOutgoingChunks => outgoingChunks.Count;
        internal static int PendingOutgoingChunkBytes => outgoingChunkBytes;

        private static bool HasPendingChunksFor(NetworkConnection conn) {
            if (conn == null || outgoingChunks.Count == 0) return false;
            foreach (var chunk in outgoingChunks) {
                if (ReferenceEquals(chunk.Connection, conn)) return true;
            }
            return false;
        }

        private static bool IsConnectionAlive(NetworkConnection conn) {
            if (conn == null || GameMain.Server == null) return false;
            var clients = GameMain.Server.ConnectedClients;
            for (int i = 0; i < clients.Count; i++) {
                if (ReferenceEquals(clients[i].Connection, conn)) return true;
            }
            return false;
        }

        private static void DropOutgoingFor(NetworkConnection conn) {
            if (conn == null || outgoingChunks.Count == 0) return;
            int remaining = outgoingChunks.Count;
            for (int i = 0; i < remaining; i++) {
                var item = outgoingChunks.Dequeue();
                if (ReferenceEquals(item.Connection, conn)) {
                    outgoingChunkBytes -= item.Data.Length;
                } else {
                    outgoingChunks.Enqueue(item);
                }
            }
            if (outgoingChunkBytes < 0) outgoingChunkBytes = 0;
        }

        private static void OnClientDisconnected(Client client) {
            if (client == null) return;
            server?.Drop(client);
            DropOutgoingFor(client.Connection);
        }

        private static bool EnqueueFrames(NetworkConnection conn, List<byte[]> frames) {
            int addedBytes = 0;
            for (int i = 0; i < frames.Count; i++) addedBytes += frames[i].Length;
            if (conn != null) {
                int connBytes = 0;
                foreach (var queued in outgoingChunks) {
                    if (ReferenceEquals(queued.Connection, conn)) connBytes += queued.Data.Length;
                }
                if (connBytes + addedBytes > MaxOutgoingBytesPerConnection) {
                    ModLog.RateLimited("docs.tx.peer_overflow",
                        $"DocNet per-connection outgoing chunk cap hit (bytes={connBytes}+{addedBytes}/{MaxOutgoingBytesPerConnection}); dropping transfer",
                        error: true);
                    return false;
                }
            }
            if (outgoingChunks.Count + frames.Count > MaxOutgoingChunkQueue ||
                outgoingChunkBytes + addedBytes > MaxOutgoingChunkBytes) {
                ModLog.RateLimited("docs.tx.overflow",
                    $"DocNet outgoing chunk queue full (count={outgoingChunks.Count}+{frames.Count}/{MaxOutgoingChunkQueue}, bytes={outgoingChunkBytes}+{addedBytes}/{MaxOutgoingChunkBytes}); dropping transfer",
                    error: true);
                return false;
            }
            for (int i = 0; i < frames.Count; i++) {
                outgoingChunks.Enqueue(new OutgoingChunk(conn, frames[i]));
                outgoingChunkBytes += frames[i].Length;
            }
            return true;
        }

        private static void SendChunked(NetworkConnection conn, ReadOnlySpan<byte> payload) {
            bool queuedAhead = HasPendingChunksFor(conn);
            if (payload.Length <= ChunkPayloadBytes && !queuedAhead) {
                VostokNet.SendBytes(Channel, conn, payload, DeliveryMethod.Reliable);
                return;
            }
            uint tid = unchecked(++nextTransferId);
            if (tid == 0) tid = ++nextTransferId;
            var frames = SplitForWire(payload, tid);
            if (!EnqueueFrames(conn, frames)) return;
            if (!queuedAhead) DrainOutgoingChunks(1);
        }

        internal static int DrainOutgoingChunks(int maxChunks = MaxChunksPerTick, Action<NetworkConnection, byte[]> sender = null) {
            int sent = 0;
            while (sent < maxChunks && outgoingChunks.TryDequeue(out var chunk)) {
                outgoingChunkBytes = Math.Max(0, outgoingChunkBytes - chunk.Data.Length);
                if (sender != null) {
                    sender(chunk.Connection, chunk.Data);
                    sent++;
                } else if (chunk.Connection != null && IsConnectionAlive(chunk.Connection)) {
                    VostokNet.SendBytes(Channel, chunk.Connection, chunk.Data, DeliveryMethod.Reliable);
                    sent++;
                }
            }
            return sent;
        }

        internal static bool EnqueueOutgoingForTest(ReadOnlySpan<byte> payload, uint transferId, NetworkConnection conn = null) {
            var frames = SplitForWire(payload, transferId);
            return EnqueueFrames(conn, frames);
        }

        internal static bool SendWithFifoForTest(NetworkConnection conn, ReadOnlySpan<byte> payload, Action<NetworkConnection, byte[]> immediateSender) {
            if (payload.Length <= ChunkPayloadBytes && !HasPendingChunksFor(conn)) {
                immediateSender(conn, payload.ToArray());
                return true;
            }
            uint tid = unchecked(++nextTransferId);
            if (tid == 0) tid = ++nextTransferId;
            var frames = SplitForWire(payload, tid);
            return EnqueueFrames(conn, frames);
        }

        internal static void ClearOutgoingForTest() {
            outgoingChunks.Clear();
            outgoingChunkBytes = 0;
        }

        public static DocStore Store => store;
        internal static bool Writable => store != null && !frozen;

        public void Attach(Harmony harmony) {
            frozen = false;
            BindStorageScope(ResolveStorageScope(SaveUtil.GetSaveFolder, File, isDedicatedServerHost: true));
            store = new DocStore();
            for (int i = 0; i < registered.Count; i++) { store.Register(registered[i]); }
            Load();
            server = new DocServer(store);
            nextPrune = 0;
            VostokNet.ReceiveBytes(Channel, DocServer.MaxRequest, OnRequest);
            HotDispatchHubs.SubscribeServerUpdate("docs.pace", Priority.Normal, _ => DrainOutgoingChunks());
            disconnectHook = OnClientDisconnected;
            VostokServices.Hooks?.RegisterHook(disconnectHook);
        }

        public void RoundStart() {
            server?.Clear();
            outgoingChunks.Clear();
            outgoingChunkBytes = 0;
            nextPrune = 0;
        }

        public void Release() {
            if (disconnectHook != null) {
                VostokServices.Hooks?.DeregisterHook(disconnectHook);
                disconnectHook = null;
            }
            Flush();
            server = null;
            store = null;
            activeScope = default;
            pushes.Clear();
            outgoingChunks.Clear();
            outgoingChunkBytes = 0;
        }

        public void RoundEnd() { Flush(); server?.Clear(); pushes.Clear(); outgoingChunks.Clear(); outgoingChunkBytes = 0; }

        private static bool IsConnected(object session) {
            if (session is not Client client || client.Connection == null || GameMain.Server == null) { return false; }
            var clients = GameMain.Server.ConnectedClients;
            for (int i = 0; i < clients.Count; i++) {
                if (ReferenceEquals(clients[i], client)) { return true; }
            }
            return false;
        }

        private static Actor CurrentActor(object session) {
            if (!IsConnected(session)) { return default; }
            Client client = (Client)session;
            return new Actor(Access.Id(client), Access.Roles(client), Access.Gm(client));
        }

        private static void OnRequest(Client sender, uint nonce, uint seq, byte[] payload) {
            if (server == null || payload == null || !IsConnected(sender)) { return; }
            double now = Timing.TotalTime;
            if (now >= nextPrune) {
                nextPrune = now + 30.0;
                server.Prune(IsConnected);
            }
            var actor = CurrentActor(sender);
            try {
                if (!server.Handle(actor, sender, nonce, seq, payload, now, CurrentActor, reply, pushes)) { return; }
                if (reply.Length > MaxReplyBytes) {
                    ModLog.RateLimited("docs.reply.oversized", $"documents reply exceeded protocol cap ({reply.Length} > {MaxReplyBytes})", error: true);
                    var reqReader = new WireReader(payload);
                    byte reqProto = reqReader.U8();
                    byte reqOp = reqReader.U8();
                    ulong reqId = reqReader.Var();
                    reply.Clear();
                    reply.U8(DocServer.Proto);
                    reply.Var(!reqReader.Failed && reqProto == DocServer.Proto ? reqId : 0UL);
                    reply.U8(!reqReader.Failed && reqProto == DocServer.Proto ? reqOp : (byte)DocOp.Read);
                    reply.U8((byte)DocError.TooLarge);
                }
                SendChunked(sender.Connection, reply.Span);
                if (pushes.Count == 0 || GameMain.Server == null) { return; }
                var clients = GameMain.Server.ConnectedClients;
                for (int p = 0; p < pushes.Count; p++) {
                    if (pushes[p].Payload.Length > MaxReplyBytes) {
                        ModLog.RateLimited("docs.push.oversized", $"documents push exceeded protocol cap ({pushes[p].Payload.Length} > {MaxReplyBytes})", error: true);
                        continue;
                    }
                    for (int c = 0; c < clients.Count; c++) {
                        if (!ReferenceEquals(clients[c], pushes[p].Session) || clients[c].Connection == null) { continue; }
                        SendChunked(clients[c].Connection, pushes[p].Payload);
                        break;
                    }
                }
            } finally {
                // Always clear push queue even when GameMain.Server is null or a send fails.
                pushes.Clear();
            }
        }

        private static string Path() {
            if (!activeScope.IsBound) { throw new InvalidOperationException("DocNet StorageScope is not initialized"); }
            return ModStorage.ReadPath(activeScope.SaveFolder, activeScope.FileName);
        }

        private static void Load() {
            string path = Path();
            int orphans = 0;
            DocStore loaded = null;
            string used = DocFile.Read(path, data => {
                var fresh = new DocStore();
                for (int i = 0; i < registered.Count; i++) { fresh.Register(registered[i]); }
                DocError result = fresh.Load(data, out orphans);
                if (result == DocError.Ok) { loaded = fresh; }
                return result;
            }, out DocError last);
            if (used != null) {
                store = loaded;
                if (used != path) { ModLog.Error($"documents: main file rejected, loaded the backup {used}"); }
                if (orphans > 0) { ModLog.Message($"documents: {orphans} kept without a registered type"); }
                return;
            }
            if (System.IO.File.Exists(path) || System.IO.File.Exists(path + ".bak")) {
                frozen = true;
                ModLog.Error($"documents: {path} cannot be loaded ({last}); saving is disabled to keep it");
            }
        }

        public static bool Flush() {
            if (!Writable) { return false; }
            if (!activeScope.IsBound) {
                ModLog.Error("documents cannot be saved: StorageScope is not initialized");
                return false;
            }
            try {
                store.Save(disk);
                string root = DocFile.WriteStored(ModStorage.For(activeScope.SaveFolder), activeScope.FileName, disk.Span, () => Timing.TotalTime);
                if (ModStorage.Moved(root)) { ModLog.Error($"{activeScope.FileName}: the usual folder refuses writes, saving to {root}"); }
                return true;
            } catch (Exception error) {
                ModLog.Error($"documents cannot be saved: {error.Message}");
                return false;
            }
        }
#else
        public delegate void Answer(DocError result, byte[] payload);

        private static readonly Dictionary<ulong, Answer> waiting = new Dictionary<ulong, Answer>();
        private const int MaxWaiting = 128;

        private static readonly WireWriter request = new WireWriter(256);
        private static readonly List<ulong> stale = new List<ulong>();
        private static ulong nextReq;

        private sealed class ChunkAssembly {
            internal byte[][] Parts;
            internal int Received;
            internal int TotalBytes;
            internal long CreatedAt;
        }
        private static readonly Dictionary<uint, ChunkAssembly> pendingChunks = new Dictionary<uint, ChunkAssembly>();
        private static readonly List<uint> expiredChunks = new List<uint>();
        private const int MaxPendingChunkTransfers = 8;
        internal const int MaxChunkCount = 64;
        internal static int PendingChunkCount => pendingChunks.Count;
        internal static int EvictedChunkTransfers { get; private set; }
        private static long nextClientPruneTicks;
        private static bool sawConnected;
        internal static void ResetPendingChunksForTest() { pendingChunks.Clear(); EvictedChunkTransfers = 0; nextClientPruneTicks = 0; sawConnected = false; }
        internal static void PruneExpiredChunksForTest(long nowTicks) => PruneExpiredChunks(nowTicks);

        private static void FailWaitingCallbacks() {
            if (waiting.Count == 0) return;
            var callbacks = new List<Answer>(waiting.Values);
            waiting.Clear();
            for (int i = 0; i < callbacks.Count; i++) callbacks[i](DocError.Unknown, Array.Empty<byte>());
        }

        private static void PruneClientTick() {
            if (sawConnected && !VostokNet.IsClientConnected) {
                sawConnected = false;
                pendingChunks.Clear();
                FailWaitingCallbacks();
                return;
            }
            if (pendingChunks.Count == 0) return;
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (now < nextClientPruneTicks) return;
            nextClientPruneTicks = now + System.Diagnostics.Stopwatch.Frequency;
            PruneExpiredChunks(now);
        }

        private static void PruneExpiredChunks(long nowTicks) {
            long ttlTicks = (long)(PendingChunkTtlSec * System.Diagnostics.Stopwatch.Frequency);
            expiredChunks.Clear();
            foreach (var pair in pendingChunks) {
                if (nowTicks - pair.Value.CreatedAt >= ttlTicks) expiredChunks.Add(pair.Key);
            }
            for (int i = 0; i < expiredChunks.Count; i++) {
                pendingChunks.Remove(expiredChunks[i]);
                EvictedChunkTransfers++;
            }
            if (expiredChunks.Count > 0)
                ModLog.RateLimited("docs.chunk.ttl", $"DocNet evicted {expiredChunks.Count} expired incomplete transfers (total={EvictedChunkTransfers})");
        }

        public static event Action<DocError, byte[]> Pushed;

        public void Attach(Harmony harmony) {
            VostokNet.ReceiveBytes(Channel, ChannelRegistry.MaxSingleWirePayloadBytes, OnReply);
            HotDispatchHubs.SubscribeGameUpdate("docs.prune", Priority.Low, _ => PruneClientTick());
        }

        public void RoundStart() { waiting.Clear(); pendingChunks.Clear(); nextClientPruneTicks = 0; sawConnected = false; }

        public void Release() {
            waiting.Clear();
            pendingChunks.Clear();
            nextClientPruneTicks = 0;
            sawConnected = false;
            Pushed = null;
        }

        public void RoundEnd() { waiting.Clear(); pendingChunks.Clear(); nextClientPruneTicks = 0; sawConnected = false; }

        public static void Send(DocOp op, Action<WireWriter> body, Answer answer) {
            if (pendingChunks.Count > 0) { PruneExpiredChunks(System.Diagnostics.Stopwatch.GetTimestamp()); }
            request.Clear();
            request.U8(DocServer.Proto);
            request.U8((byte)op);
            ulong req = ++nextReq;
            request.Var(req);
            body?.Invoke(request);
            if (answer != null) {
                if (waiting.Count >= MaxWaiting) { Forget(req); }
                waiting[req] = answer;
            }
            var sendResult = VostokNet.TrySendBytesResult(Channel, request.Span, DeliveryMethod.Reliable, out _, out _);
            if (sendResult == SendResult.Sent) sawConnected = true;
            if (sendResult != SendResult.Sent && answer != null && waiting.Remove(req, out Answer failed)) {
                failed(sendResult == SendResult.Oversized ? DocError.TooLarge : DocError.Unknown, Array.Empty<byte>());
            }
        }

        private static void Forget(ulong req) {
            stale.Clear();
            foreach (ulong key in waiting.Keys) {
                if (key + MaxWaiting / 2 < req) { stale.Add(key); }
            }
            List<Answer> evicted = null;
            for (int i = 0; i < stale.Count; i++) {
                if (waiting.Remove(stale[i], out Answer ans)) {
                    evicted ??= new List<Answer>();
                    evicted.Add(ans);
                }
            }
            if (evicted != null) {
                for (int i = 0; i < evicted.Count; i++) evicted[i](DocError.Unknown, Array.Empty<byte>());
            }
        }

        internal static byte[] TryReassembleChunk(byte[] payload, long? nowTicksOverride = null) {
            if (payload == null) return null;
            if (payload.Length < ChunkHeaderBytes || payload[0] != ChunkFrameMarker) return payload;
            long nowTicks = nowTicksOverride ?? System.Diagnostics.Stopwatch.GetTimestamp();
            PruneExpiredChunks(nowTicks);
            uint tid = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(1, 4));
            int idx = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(5, 2));
            int count = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(7, 2));
            int partLen = payload.Length - ChunkHeaderBytes;
            if (tid == 0 || count <= 1 || count > MaxChunkCount || idx >= count || partLen <= 0) return null;
            if (!pendingChunks.TryGetValue(tid, out var asm)) {
                if (pendingChunks.Count >= MaxPendingChunkTransfers) {
                    ModLog.RateLimited("docs.chunk.overflow", "DocNet pending chunk table full; dropping transfer");
                    return null;
                }
                asm = new ChunkAssembly { Parts = new byte[count][], CreatedAt = nowTicks };
                pendingChunks[tid] = asm;
            }
            if (asm.Parts.Length != count || asm.Parts[idx] != null) return null;
            if (asm.TotalBytes + partLen > MaxReplyBytes) {
                pendingChunks.Remove(tid);
                ModLog.RateLimited("docs.chunk.oversized", "DocNet reassembled reply exceeded MaxReplyBytes");
                return null;
            }
            byte[] part = new byte[partLen];
            Buffer.BlockCopy(payload, ChunkHeaderBytes, part, 0, partLen);
            asm.Parts[idx] = part;
            asm.TotalBytes += partLen;
            if (++asm.Received < count) return null;
            pendingChunks.Remove(tid);
            byte[] full = new byte[asm.TotalBytes];
            int pos = 0;
            for (int i = 0; i < count; i++) {
                Buffer.BlockCopy(asm.Parts[i], 0, full, pos, asm.Parts[i].Length);
                pos += asm.Parts[i].Length;
            }
            return full;
        }

        private static void OnReply(byte[] payload) {
            if (payload == null) return;
            sawConnected = VostokNet.IsClientConnected;
            if (payload.Length > 0 && payload[0] == ChunkFrameMarker) {
                payload = TryReassembleChunk(payload);
                if (payload == null) return;
            }
            var reader = new WireReader(payload);
            if (reader.U8() != DocServer.Proto) { return; }
            ulong req = reader.Var();
            reader.U8();
            var result = (DocError)reader.U8();
            if (reader.Failed) { return; }
            int header = payload.Length - reader.Remaining;
            byte[] body = payload.AsSpan(header).ToArray();
            if (req == 0) {
                Pushed?.Invoke(result, body);
                return;
            }
            if (waiting.Remove(req, out Answer answer)) { answer(result, body); }
        }
#endif
    }
}
