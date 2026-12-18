using System;
using Vostok.Vehicles.Core;
using Vostok.Weather;
using Vostok.Weather.Snow;

namespace Vostok.Vehicles.Physics;

internal struct TreadCell
{
    internal float Groove, Crown, Fracture;
    internal double Mass, Volume;
    internal float Stain;

    internal readonly SnowPayload Material() => new()
    {
        Mass = Mass, Volume = Volume, Stain = Stain
    };
}

internal readonly struct TreadRelease
{
    internal readonly float Angle, Thickness, Slip, Lateral;
    internal readonly bool IsSpray;
    internal readonly SnowPayload Payload;

    internal TreadRelease(float angle, float thickness, float slip, float lateral, bool isSpray, in SnowPayload payload)
    {
        Angle = angle; Thickness = thickness; Slip = slip; Lateral = lateral; IsSpray = isSpray; Payload = payload;
    }
}

internal sealed class TreadSnowState
{
    internal readonly TreadCell[] Cells = new TreadCell[WheeledSnow.Axles * TreadSnow.Cells];
    internal readonly float[] Phase = new float[WheeledSnow.Axles], PrevSpeed = new float[WheeledSnow.Axles];
    internal readonly float[] TireSnowLoad = new float[WheeledSnow.Axles];
    internal readonly SnowPayload[] Incoming = new SnowPayload[WheeledSnow.Axles];
    internal readonly SnowPayload[] Pending = new SnowPayload[WheeledSnow.Axles];
    internal bool Authoritative { get; set; }
    internal double TotalMass
    {
        get
        {
            double sum = 0.0;
            for (int i = 0; i < Cells.Length; i++) sum += Cells[i].Mass;
            for (int i = 0; i < Pending.Length; i++) sum += Pending[i].Mass + Incoming[i].Mass;
            return sum;
        }
    }

    internal void Reset()
    {
        Array.Clear(Cells);
        Array.Clear(Phase);
        Array.Clear(PrevSpeed);
        Array.Clear(TireSnowLoad);
        Array.Clear(Pending);
        Array.Clear(Incoming);
        Authoritative = false;
    }
}

internal static class TreadSnow
{
    internal const int AngularCells = 48, WidthBands = 4, Cells = AngularCells * WidthBands;
    internal const float PocketDepth = .024f, MaxCrown = .072f;
    private const float CellAngle = MathF.Tau / AngularCells;
    internal static readonly float[] CosTable = new float[AngularCells], SinTable = new float[AngularCells];

    static TreadSnow()
    {
        for (int i = 0; i < AngularCells; i++)
        {
            (float s, float c) = MathF.SinCos((i + .5f) * CellAngle);
            SinTable[i] = s;
            CosTable[i] = c;
        }
    }

    internal static float Load(ReadOnlySpan<TreadCell> cells, float radius)
    {
        double volume = 0;
        for (int i = 0; i < cells.Length; ++i) volume += cells[i].Volume;
        // A few millimetres of distributed powder cover the visible lugs.
        return Math.Clamp((float)(volume / (MathF.Tau * radius * PocketDepth * .23f)), 0f, 1f);
    }

    internal static float Step(Span<TreadCell> cells, Span<TreadRelease> releases, out int releaseCount,
        in SnowPayload pickup, out SnowPayload overflow, float phase, float angularAdvance, float immersion,
        float density, float cohesion, float load, float rimSpeed, float prevRimSpeed,
        float groundSpeed, float radius, float width, float dt)
    {
        if (cells.Length != Cells) throw new ArgumentException("A tread needs a 48x4 2D continuum.");
        releaseCount = 0;
        overflow = pickup;
        if (!(dt > 0f) || !float.IsFinite(dt + phase + angularAdvance + rimSpeed + prevRimSpeed + groundSpeed + immersion + density + cohesion + load) || !(radius > 0f) || !(width > 0f))
            return 0f;

        bool contact = immersion > 0f && load > 0f;
        float half = contact ? MathF.Acos(Math.Clamp(1f - immersion / radius, 0f, 1f)) : 0f;
        float speed = MathF.Abs(rimSpeed);
        float slip = rimSpeed - groundSpeed, slipMag = MathF.Abs(slip);
        float effDensity = density > 1f ? density : 220f;
        float lugInterlock = 105f + Math.Max(15f, cohesion * .75f);
        float bond = lugInterlock / (effDensity * PocketDepth);
        float bondG = bond * 1.15f;

        float arc = Math.Max(.015f, CellAngle * radius);
        float cellArea = arc * (width * (1f / WidthBands));
        double grooveVolCap = PocketDepth * .72 * cellArea;
        double crownVolCap = MaxCrown * .82 * cellArea;
        double totalVolCap = grooveVolCap + crownVolCap;

        float centrifugal = rimSpeed * rimSpeed / radius;
        float aTan = Math.Clamp((rimSpeed - prevRimSpeed) / dt, -45f, 45f);
        float squeezeRate = contact ? Math.Clamp(load * 1.4f, 0f, 1f) * Math.Clamp(dt * 2.4f, 0f, .35f) : 0f;

        Span<float> dutyArr = stackalloc float[AngularCells];
        Span<float> angleArr = stackalloc float[AngularCells];
        Span<float> aRadArr = stackalloc float[AngularCells];
        Span<float> aEffArr = stackalloc float[AngularCells];
        Span<float> peelShare = stackalloc float[Cells];
        peelShare.Clear();
        float totalShed = 0f;

        float weightSum = 0f;
        for (int t = 0; t < AngularCells; t++)
        {
            float theta = (t + .5f) * CellAngle;
            float at = theta - phase + MathF.PI * .5f;
            angleArr[t] = at;
            float d = contact ? ContactDuty(at, -angularAdvance, half) : 0f;
            dutyArr[t] = d;
            if (d > 0f) weightSum += d * 4f;
            float aRad = centrifugal + MathF.Max(0f, MathF.Cos(at)) * 9.81f;
            float aShear = MathF.Abs(aTan) + MathF.Abs(MathF.Sin(at)) * 9.81f;
            aRadArr[t] = aRad;
            aEffArr[t] = MathF.Sqrt(aRad * aRad + 1.44f * aShear * aShear);
        }

        if (overflow.Mass > 0 && overflow.Volume > 0 && weightSum > 1e-6f)
        {
            double freeCapSum = 0.0;
            for (int w = 0; w < WidthBands; w++)
            {
                float pressMul = (w is 1 or 2) ? 1.15f : .85f;
                int row = w * AngularCells;
                for (int t = 0; t < AngularCells; t++)
                {
                    float d = dutyArr[t];
                    if (d <= 0f) continue;
                    double freeV = Math.Max(0.0, totalVolCap - cells[row + t].Volume);
                    freeCapSum += freeV * d * pressMul;
                }
            }
            if (freeCapSum > 1e-12)
            {
                double intakeLimit = freeCapSum * Math.Clamp(.18 + Math.Min(1.0, (double)slipMag * .14), .16, .48);
                double takeRatio = Math.Min(1.0, intakeLimit / overflow.Volume);
                double takeVol = overflow.Volume * takeRatio;
                for (int w = 0; w < WidthBands && overflow.Mass > 0; w++)
                {
                    float pressMul = (w is 1 or 2) ? 1.15f : .85f;
                    int row = w * AngularCells;
                    for (int t = 0; t < AngularCells && overflow.Mass > 0; t++)
                    {
                        float d = dutyArr[t];
                        if (d <= 0f) continue;
                        ref TreadCell c = ref cells[row + t];
                        double freeV = Math.Max(0.0, totalVolCap - c.Volume);
                        if (freeV <= 1e-12) continue;
                        float lugMod = .58f + .42f * MathF.Sin(t * 2.617994f + w * 1.37f);
                        double want = Math.Min(freeV, takeVol * (freeV * d * pressMul * lugMod / freeCapSum));
                        SnowPayload part = overflow.TakeVolume(want);
                        if (part.Mass > 0)
                        {
                            AddToCell(ref c, in part, grooveVolCap, crownVolCap, totalVolCap);
                        }
                    }
                }
            }
        }

        if (contact && (slipMag > .02f || squeezeRate > 0f))
        {
            int shiftDir = slip >= 0f ? -1 : 1;
            for (int w = 0; w < WidthBands; w++)
            {
                int row = w * AngularCells;
                for (int stepPass = 0; stepPass < 2; stepPass++)
                {
                    int startT = stepPass;
                    for (int t = startT; t < AngularCells; t += 2)
                    {
                        float d = dutyArr[t];
                        if (d <= .05f) continue;
                        ref TreadCell src = ref cells[row + t];
                        double crownV = Math.Max(0.0, src.Volume - grooveVolCap);
                        if (crownV <= 1e-10) continue;
                        float flux = Math.Clamp(slipMag * dt / arc, 0f, .42f) * d;
                        int nxt = (t + shiftDir + AngularCells) % AngularCells;
                        ref TreadCell dst = ref cells[row + nxt];
                        double freeDst = Math.Max(0.0, totalVolCap - dst.Volume);
                        double moveV = Math.Min(freeDst, crownV * flux);
                        if (moveV > 1e-10) TransferCell(ref src, ref dst, moveV, grooveVolCap, crownVolCap, totalVolCap);
                    }
                }
            }

            if (squeezeRate > 0f)
            {
                for (int t = 0; t < AngularCells; t++)
                {
                    float d = dutyArr[t];
                    if (d <= .05f) continue;
                    float sq = squeezeRate * d;
                    SqueezePair(ref cells[AngularCells + t], ref cells[t], sq, grooveVolCap, crownVolCap, totalVolCap);
                    SqueezePair(ref cells[2 * AngularCells + t], ref cells[3 * AngularCells + t], sq, grooveVolCap, crownVolCap, totalVolCap);
                }
            }
        }

        SnowPayload pooledSpray = default;
        float pooledSprayAngle = 0f, pooledSprayLat = 0f;
        for (int w = 0; w < WidthBands; w++)
        {
            float bandBond = (w is 1 or 2) ? .92f : 1.12f;
            float lateral = (w - 1.5f) * (2f / 3f);
            int row = w * AngularCells;
            for (int t = 0; t < AngularCells; t++)
            {
                ref TreadCell c = ref cells[row + t];
                float d = dutyArr[t];
                float aRad = aRadArr[t], aEff = aEffArr[t];

                // Flexing on the exit arc loosens snow even below the
                // centrifugal threshold. Bare pavement scrubs residual grains.
                float exit = Math.Clamp(MathF.Sign(rimSpeed) * MathF.Sin(angleArr[t]), 0f, 1f);
                float radial = MathF.Max(0f, aRad - bondG * bandBond);
                float releaseRate = exit * (MathF.Sqrt(radial / PocketDepth) + .38f * MathF.Abs(aTan) + 1.8f * slipMag);
                if (!contact) releaseRate += speed / MathF.Max(.2f, MathF.Tau * radius);
                if (c.Mass > 0 && d < .75f && releaseRate > 0f)
                {
                    float gFrac = Math.Clamp(1f - MathF.Exp(-releaseRate * dt), 0f, .5f);
                    double gVol = c.Volume * gFrac;
                    if (gVol > 0)
                    {
                        SnowPayload spray = TakeFromCell(ref c, gVol, grooveVolCap, crownVolCap, totalVolCap);
                        if (spray.Mass > 0)
                        {
                            totalShed += (float)(spray.Volume / Math.Max(1e-8, grooveVolCap));
                            if (releaseCount < releases.Length && ((t + w) & 3) == 0)
                            {
                                if (pooledSpray.Mass > 0) { spray.Add(in pooledSpray); pooledSpray = default; }
                                releases[releaseCount++] = new TreadRelease(angleArr[t], (float)(spray.Volume / cellArea), slip, lateral, true, in spray);
                            }
                            else if (releaseCount > 0)
                            {
                                MergeSpray(ref releases, releaseCount, in spray);
                            }
                            else
                            {
                                pooledSpray.Add(in spray);
                                pooledSprayAngle = angleArr[t];
                                pooledSprayLat = lateral;
                            }
                        }
                    }
                }

                if (c.Crown > .04f && d < .35f && c.Mass > 0)
                {
                    double crownVol = Math.Max(0.0, c.Volume - grooveVolCap);
                    double cellDensity = c.Volume > 0 ? c.Mass / c.Volume : effDensity;
                    float slabMassPerArea = (float)(crownVol / cellArea * cellDensity);
                    float flexBoost = speed > .6f ? 1.0f + MathF.Min(1.8f, speed * .38f) : 1.0f;
                    float stress = slabMassPerArea * (aEff * flexBoost + speed * 2.2f);
                    float strength = (88f + 290f * SnowMaterial.CompactionMetric(c.Material().Density) + Math.Max(15f, cohesion * .75f)) * bandBond * (1f - .55f * c.Fracture);
                    if (stress > strength * .46f)
                    {
                        float over = (stress - strength * .46f) / MathF.Max(18f, strength);
                        c.Fracture = Math.Clamp(c.Fracture + over * dt * 6.5f, 0f, 1.4f);
                    }
                    else
                    {
                        c.Fracture = MathF.Max(0f, c.Fracture - dt * .35f);
                    }

                    if ((c.Fracture >= .88f || stress > strength * 1.15f) && c.Crown > .06f)
                    {
                        float hEq = MathF.Min(c.Crown, strength / MathF.Max(1e-3f, (float)cellDensity * MaxCrown * MathF.Max(aEff, 4f)));
                        float peel = MathF.Max(0f, (c.Crown - hEq * .78f) * Math.Clamp(dt * 11f, .24f, .80f));
                        if (peel > .018f)
                        {
                            c.Fracture *= .45f;
                            peelShare[row + t] = peel;
                            totalShed += peel * (MaxCrown / PocketDepth);
                        }
                    }
                }
                else if (c.Crown <= .04f)
                {
                    c.Fracture = MathF.Max(0f, c.Fracture - dt * 2f);
                }
            }
        }
        if (pooledSpray.Mass > 0)
        {
            if (releaseCount < releases.Length)
                releases[releaseCount++] = new TreadRelease(pooledSprayAngle, (float)(pooledSpray.Volume / cellArea), slip, pooledSprayLat, true, in pooledSpray);
            else if (releaseCount > 0)
                MergeSpray(ref releases, releaseCount, in pooledSpray);
            else
                overflow.Add(in pooledSpray);
        }

        Span<int> stack = stackalloc int[16];
        for (int w = 0; w < WidthBands; w++)
        {
            for (int t = 0; t < AngularCells; t++)
            {
                int seedIdx = w * AngularCells + t;
                if (peelShare[seedIdx] <= 0f) continue;

                SnowPayload chunkPayload = default;
                float sumP = 0f, sinAcc = 0f, cosAcc = 0f, latAcc = 0f;
                int top = 0;
                stack[top++] = seedIdx;
                while (top > 0)
                {
                    int cur = stack[--top];
                    float pw = peelShare[cur];
                    if (pw <= 0f) continue;
                    peelShare[cur] = 0f;

                    ref TreadCell cc = ref cells[cur];
                    double takeV = Math.Min(Math.Max(0.0, cc.Volume - grooveVolCap), pw * crownVolCap);
                    if (takeV <= 1e-10) continue;
                    SnowPayload part = TakeFromCell(ref cc, takeV, grooveVolCap, crownVolCap, totalVolCap);
                    chunkPayload.Add(in part);

                    int cw = cur / AngularCells;
                    int ct = cur - cw * AngularCells;
                    sumP += pw;
                    sinAcc += SinTable[ct] * pw;
                    cosAcc += CosTable[ct] * pw;
                    latAcc += (cw - 1.5f) * (2f / 3f) * pw;

                    if (sumP >= 2.8f) continue;
                    int tL = (ct - 1 + AngularCells) % AngularCells;
                    int tR = (ct + 1) % AngularCells;
                    if (top < stack.Length - 4)
                    {
                        if (peelShare[cw * AngularCells + tL] > 0f) stack[top++] = cw * AngularCells + tL;
                        if (peelShare[cw * AngularCells + tR] > 0f) stack[top++] = cw * AngularCells + tR;
                        if (cw > 0 && peelShare[(cw - 1) * AngularCells + ct] > 0f) stack[top++] = (cw - 1) * AngularCells + ct;
                        if (cw + 1 < WidthBands && peelShare[(cw + 1) * AngularCells + ct] > 0f) stack[top++] = (cw + 1) * AngularCells + ct;
                    }
                }

                if (chunkPayload.Mass > 0)
                {
                    if (releaseCount < releases.Length)
                    {
                        float avgAngle = MathF.Atan2(sinAcc, cosAcc) - phase + MathF.PI * .5f;
                        float eqThick = (float)(chunkPayload.Volume / Math.Max(1e-6, cellArea * 2.5));
                        releases[releaseCount++] = new TreadRelease(avgAngle, eqThick, slip, latAcc / MathF.Max(1e-4f, sumP), false, in chunkPayload);
                    }
                    else
                    {
                        overflow.Add(in chunkPayload);
                    }
                }
            }
        }

        return totalShed / Cells;
    }

    private static void MergeSpray(ref Span<TreadRelease> releases, int count, in SnowPayload extra)
    {
        for (int i = count - 1; i >= 0; i--)
        {
            if (releases[i].IsSpray)
            {
                SnowPayload merged = releases[i].Payload;
                merged.Add(in extra);
                releases[i] = new TreadRelease(releases[i].Angle, releases[i].Thickness, releases[i].Slip, releases[i].Lateral, true, in merged);
                return;
            }
        }
        if (count > 0)
        {
            SnowPayload merged = releases[0].Payload;
            merged.Add(in extra);
            releases[0] = new TreadRelease(releases[0].Angle, releases[0].Thickness, releases[0].Slip, releases[0].Lateral, releases[0].IsSpray, in merged);
        }
    }

    private static void AddToCell(ref TreadCell c, in SnowPayload p, double grooveVolCap, double crownVolCap, double totalVolCap)
    {
        if (!(p.Mass > 0)) return;
        double total = c.Mass + p.Mass, inv = 1.0 / total;

        c.Stain = (float)((c.Stain * c.Mass + p.Stain * p.Mass) * inv);



        c.Mass = total;
        c.Volume = Math.Min(totalVolCap, c.Volume + p.Volume);

        RefreshVisuals(ref c, grooveVolCap, crownVolCap);
    }

    private static SnowPayload TakeFromCell(ref TreadCell c, double vol, double grooveVolCap, double crownVolCap, double totalVolCap)
    {
        if (!(vol > 0) || !(c.Volume > 0)) return default;
        double share = Math.Min(1.0, vol / c.Volume);
        SnowPayload part = c.Material();
        part.Volume *= share;
        part.Mass *= share;

        c.Mass -= part.Mass;
        c.Volume -= part.Volume;

        if (c.Mass < 1e-12)
        {
            part.Mass += c.Mass; part.Volume += c.Volume;
            c = default;
            return part;
        }
        RefreshVisuals(ref c, grooveVolCap, crownVolCap);
        return part;
    }

    private static void TransferCell(ref TreadCell src, ref TreadCell dst, double moveVol, double grooveVolCap, double crownVolCap, double totalVolCap)
    {
        SnowPayload moved = TakeFromCell(ref src, moveVol, grooveVolCap, crownVolCap, totalVolCap);
        if (moved.Mass > 0) AddToCell(ref dst, in moved, grooveVolCap, crownVolCap, totalVolCap);
    }

    private static void SqueezePair(ref TreadCell center, ref TreadCell shoulder, float rate, double grooveVolCap, double crownVolCap, double totalVolCap)
    {
        double crownV = Math.Max(0.0, center.Volume - grooveVolCap);
        if (crownV <= 1e-10) return;
        double freeSh = Math.Max(0.0, totalVolCap - shoulder.Volume);
        double move = Math.Min(freeSh, crownV * rate);
        if (move > 1e-10) TransferCell(ref center, ref shoulder, move, grooveVolCap, crownVolCap, totalVolCap);
    }

    private static void RefreshVisuals(ref TreadCell c, double grooveVolCap, double crownVolCap)
    {
        c.Groove = Math.Clamp((float)(c.Volume / grooveVolCap), 0f, 1f);
        c.Crown = Math.Clamp((float)((c.Volume - grooveVolCap) / crownVolCap), 0f, 1f);
    }

    internal static float ContactDuty(float angle, float advance, float halfWidth)
    {
        if (halfWidth <= 0f) return 0f;
        if (MathF.Abs(advance) < 1e-5f)
        {
            float wrapped = angle - MathF.Tau * MathF.Floor((angle + MathF.PI) / MathF.Tau);
            return Math.Abs(wrapped) <= halfWidth ? 1f : 0f;
        }
        return Math.Clamp((WindowIntegral(angle + advance, halfWidth) - WindowIntegral(angle, halfWidth)) / advance, 0f, 1f);
    }

    private static float WindowIntegral(float angle, float halfWidth)
    {
        float x = angle + halfWidth, cycle = MathF.Floor(x / MathF.Tau);
        return cycle * (2f * halfWidth) + Math.Clamp(x - cycle * MathF.Tau, 0f, 2f * halfWidth);
    }
}
