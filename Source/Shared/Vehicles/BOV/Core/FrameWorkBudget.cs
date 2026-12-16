using System;

namespace Vostok.Vehicles.Core;

internal struct FrameWorkBudget
{
    private int next, count, remaining;

    internal void Begin(int candidates, int budget)
    {
        count = Math.Max(0, candidates);
        remaining = Math.Min(count, Math.Max(0, budget));
        next = count == 0 ? 0 : next % count;
    }

    internal bool Take(out int index)
    {
        index = next;
        if (remaining == 0) return false;
        remaining--;
        next = next + 1 == count ? 0 : next + 1;
        return true;
    }
}
