using System;

namespace Vostok.Weather.Snow;

public sealed partial class SnowField
{
    // Removing support from the side of a loaded section releases loose grains
    // during the cut, not only after the blade leaves. Close that local failure
    // within the same excavation transaction. This is the ordinary conservative
    // face operator, with the same material law; no elapsed weather, gravity,
    // support, flight or journal clocks are consumed here.
    private void SettleExcavation(in SnowChain chain, int first, int last, float maxCut)
    {
        if (first < 0 || last < first || last >= chain.NodeCount || !(maxCut > SnowConservativeFlux.ReposeDeadband))
            return;

        int start = chain.NodeStart;
        var nodes = Topology.Nodes;
        float firstX = nodes[start + first].X, lastX = nodes[start + last].X;
        float repose = Math.Clamp(Config?.Repose ?? SnowMaterial.ReposeTangent, .42f, .62f);

        // A wall of the cut's measured height can affect its shoulders over
        // approximately that height divided by the material's tangent of
        // repose. Construct the local closure on the same supported chain, not
        // a fixed number of cells or across a hatch onto a lower floor.
        float verticalCut = maxCut;
        for (int k = first; k <= last; k++)
            verticalCut = MathF.Max(verticalCut, maxCut * nodes[start + k].InvNormalY);
        float reach = verticalCut / repose;
        int left = first, right = last;
        while (left > 0 && firstX - nodes[start + left].X < reach && Supported(start + left - 1))
            left--;
        while (right + 1 < chain.NodeCount && nodes[start + right].X - lastX < reach && Supported(start + right + 1))
            right++;

        int count = right - left;
        // Bound synchronous work for broad mechanical/debug cuts. If a truly
        // unsupported or unsettled face remains, normal queued repose and
        // free-flight processing still own it; never freeze or clear its work.
        const int maxLocalFaces = 256;
        if (count < 1 || count > maxLocalFaces) return;
        Span<byte> active = stackalloc byte[count];
        active.Clear();
        int contactLeft = Math.Max(0, first - left - 1);
        int contactRight = Math.Min(count, last - left + 1);
        active[contactLeft..contactRight].Fill(1);

        // Only a committed parcel may wake the next face. Merely falling
        // inside the geometric scratch extent cannot disturb another bank.
        int maxSweeps = Math.Min(96, 2 * count + 4);
        for (int pass = 0; pass < maxSweeps; pass++)
        {
            bool moved = false;
            for (int color = 0; color < 2; color++)
            {
                int parity = (pass & 1) ^ color;
                for (int k = parity; k < count; k += 2)
                {
                    if (active[k] == 0) continue;
                    active[k] = 0;
                    if (!YieldSection(start + left + k, body: true)) continue;
                    moved = true;
                    active[k] = 1;
                    if (k > 0) active[k - 1] = 1;
                    if (k + 1 < count) active[k + 1] = 1;
                }
            }
            if (!moved) break;
        }
    }
}
