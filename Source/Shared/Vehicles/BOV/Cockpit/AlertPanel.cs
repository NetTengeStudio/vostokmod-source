using System;
using System.Numerics;

namespace Vostok.Vehicles.Cockpit;

internal enum AlertLevel : byte { Advisory, Caution, Warning }

internal readonly struct AlertSpec
{
    internal readonly AlertLevel Level;
    internal readonly byte Cue;
    internal readonly bool Latched;
    internal readonly float Repeat;

    internal AlertSpec(AlertLevel level, byte cue = 0, bool latched = false, float repeat = float.NaN)
    {
        Level = level; Cue = cue; Latched = latched;
        Repeat = float.IsNaN(repeat) ? level == AlertLevel.Warning ? CockpitTokens.WarningRepeatSeconds : 0f : MathF.Max(0f, repeat);
    }
}

internal sealed class AlertPanel
{
    private readonly AlertSpec[] specs;
    private readonly double[] spoken;
    private readonly ulong[] byLevel = new ulong[3];
    private readonly ulong latchedMask, voicedMask;
    private ulong active, fresh, pending;
    private double voiceFree;

    internal AlertPanel(ReadOnlySpan<AlertSpec> table)
    {
        if (table.Length is 0 or > 64) throw new ArgumentOutOfRangeException(nameof(table));
        specs = table.ToArray();
        spoken = new double[specs.Length];
        Array.Fill(spoken, double.NegativeInfinity);
        for (int i = 0; i < specs.Length; i++)
        {
            ulong bit = 1ul << i;
            byLevel[(int)specs[i].Level] |= bit;
            if (specs[i].Latched) latchedMask |= bit;
            if (specs[i].Cue != 0) voicedMask |= bit;
        }
    }

    internal int Count => specs.Length;
    internal ulong Active => active;
    internal ulong Unacknowledged => fresh;
    internal ulong Lit => active | fresh & latchedMask;
    internal bool MasterWarning => (fresh & byLevel[(int)AlertLevel.Warning]) != 0;
    internal bool MasterCaution => (fresh & byLevel[(int)AlertLevel.Caution]) != 0;
    internal ref readonly AlertSpec Spec(int alert) => ref specs[alert];

    internal void Update(ulong conditions, double clock)
    {
        ulong mask = specs.Length == 64 ? ulong.MaxValue : (1ul << specs.Length) - 1;
        conditions &= mask;
        ulong rising = conditions & ~active;
        ulong noted = rising & ~byLevel[(int)AlertLevel.Advisory];
        fresh |= noted;
        fresh &= conditions | latchedMask;
        pending |= rising & voicedMask;
        pending &= conditions;
        active = conditions;
        ulong repeat = active & fresh & voicedMask & ~pending;
        while (repeat != 0)
        {
            int i = BitOperations.TrailingZeroCount(repeat);
            repeat &= repeat - 1;
            if (specs[i].Repeat > 0f && clock - spoken[i] >= specs[i].Repeat) pending |= 1ul << i;
        }
    }

    internal void Acknowledge()
    {
        fresh = 0;
        pending = 0;
    }

    internal void Clear()
    {
        active = fresh = pending = 0;
        voiceFree = 0;
        Array.Fill(spoken, double.NegativeInfinity);
    }

    internal bool NextVoice(double clock, out int alert)
    {
        alert = -1;
        if (clock < voiceFree || pending == 0) return false;
        alert = Highest(pending);
        return alert >= 0;
    }

    internal void Spoken(int alert, double clock, float duration)
    {
        pending &= ~(1ul << alert);
        spoken[alert] = clock;
        voiceFree = clock + MathF.Max(0f, duration) + CockpitTokens.VoiceGapSeconds;
    }

    internal int Ordered(Span<byte> output)
    {
        int count = 0;
        ulong lit = Lit;
        for (int level = 2; level >= 0 && count < output.Length; level--)
        {
            ulong bits = lit & byLevel[level];
            while (bits != 0 && count < output.Length)
            {
                output[count++] = (byte)BitOperations.TrailingZeroCount(bits);
                bits &= bits - 1;
            }
        }
        return count;
    }

    private int Highest(ulong bits)
    {
        for (int level = 2; level >= 0; level--)
        {
            ulong candidates = bits & byLevel[level];
            if (candidates != 0) return BitOperations.TrailingZeroCount(candidates);
        }
        return -1;
    }
}
