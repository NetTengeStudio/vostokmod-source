using System;
using System.Collections.Generic;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Lidgren.Network;

namespace Vostok.Net;

// NetPeer.FlushSendQueue is peer-wide and is not a datagram boundary.
// Let Lidgren do all framing, ordering and socket I/O on its own network thread.
internal static class SnowDatagrams
{
    [ThreadStatic] internal static bool SendingHot;
    private static readonly ConditionalWeakTable<NetOutgoingMessage, object> marked = new();
    private static readonly object token = new();

    internal static void Attach(Harmony harmony)
    {
        harmony.Patch(AccessTools.Method(typeof(NetConnection), "QueueSendMessage"),
            transpiler: new HarmonyMethod(typeof(SnowDatagrams), nameof(Boundary)));
        harmony.Patch(AccessTools.Method(typeof(NetPeer), nameof(NetPeer.SendMessage),
            new[] {typeof(NetOutgoingMessage), typeof(NetConnection), typeof(NetDeliveryMethod), typeof(int)}),
            prefix: new HarmonyMethod(typeof(SnowDatagrams), nameof(Identify)));
    }

    private static void Identify(NetOutgoingMessage __0, NetDeliveryMethod __2)
    {
        if (__0 == null) return;
        // A dropped send may subsequently reuse the same pooled object.
        marked.Remove(__0);
        if (SendingHot && __2 == NetDeliveryMethod.Unreliable) marked.Add(__0, token);
    }

    private static int SendLimit(int original, NetOutgoingMessage message) =>
        marked.Remove(message) ? 0 : original;

    private static IEnumerable<CodeInstruction> Boundary(IEnumerable<CodeInstruction> instructions)
    {
        var mtu = AccessTools.Field(typeof(NetConnection), "m_currentMTU");
        var encode = AccessTools.Method(typeof(NetOutgoingMessage), "Encode");
        bool encoded = false, patched = false;
        foreach (var instruction in instructions)
        {
            yield return instruction;
            if (instruction.Calls(encode)) encoded = true;
            if (!encoded || !instruction.LoadsField(mtu)) continue;
            if (patched) throw new InvalidOperationException("Unexpected Lidgren send path");
            patched = true;
            // Only the post-encode comparison. The actual MTU and preflight check stay intact.
            yield return new CodeInstruction(OpCodes.Ldarg_1);
            yield return CodeInstruction.Call(typeof(SnowDatagrams), nameof(SendLimit));
        }
        if (!patched) throw new InvalidOperationException("Unknown Lidgren datagram boundary");
    }
}
