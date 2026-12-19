using System;
using System.Buffers;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Vostok.Core;

namespace Vostok.Weather
{
    [StructLayout(LayoutKind.Sequential)]
    public readonly struct WeatherRect
    {
        public readonly float Left, Bottom, Right, Top;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public WeatherRect(float left, float bottom, float right, float top) { Left = left; Bottom = bottom; Right = right; Top = top; }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Contains(float x, float y) => x >= Left && x <= Right && y >= Bottom && y <= Top;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Overlaps(in WeatherRect other) => Left < other.Right && other.Left < Right && Bottom < other.Top && other.Bottom < Top;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public WeatherRect Intersect(in WeatherRect other) => new WeatherRect(MathF.Max(Left, other.Left), MathF.Max(Bottom, other.Bottom), MathF.Min(Right, other.Right), MathF.Min(Top, other.Top));
    }

    public sealed class WeatherGrid
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct CellSolid
        {
            public ushort FillQ, BaseQ;
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public CellSolid(ushort fillQ, ushort baseQ) { FillQ = fillQ; BaseQ = baseQ; }
        }

        private const byte Solid = 1, Hull = 2, Sky = 4, Gate = 8, GateOpen = 16, Fading = 32, Exterior = 64, DistanceEdited = 128;
        public const int DistanceUnits = 5, Far = 255;
        private const int Orthogonal = 5, Diagonal = 7, AirTileCells = 8;
        private const ushort EmptyFaceSpan = 0x00FF;
        private const float Inv65535 = 1f / 65535f;

        private readonly byte[] flags, distance, previousDistance;
        private readonly ushort[] faceSpan, airExposure, shownExposure;
        private readonly CellSolid[] cellSolid;
        private readonly Dictionary<int,(int Gate,int Slot)> cellGates = new(256);
        private int[] gateSlots = new int[256];
        private ushort[] gateClosedCounts = new ushort[256];
        private int[] fadePages = Array.Empty<int>(), fadeSlots = Array.Empty<int>();
        private readonly int[] surfaceSlots, surfaceRows, topSurfaces, columnStarts;
        private readonly float[] columnCeiling;
        private readonly float[] lut = new float[Far + 1];
        private readonly ushort[] lutQ = new ushort[Far + 1];
        private const int PageSize = 64, PageStride = PageSize + 1;
        private readonly int[] head = new int[Far+1], tail = new int[Far+1];
        private int[] pages = new int[(Far+1)*PageStride];
        private int pageEnd, freePage = -1;
        private bool building;
        private readonly int[] bucketCount = new int[Far + 1];
        private readonly ulong[] gateDirtyBits, listedBits, boundaryBits, queuedBits;
        private int[] editedPaths = Array.Empty<int>();
        private int editedCount;
        private readonly List<WeatherRect> hullRects = new();
        private readonly List<WeatherRect> roomRects = new();
        private readonly List<WeatherRect> opticalRooms = new();
        internal ReadOnlySpan<WeatherRect> OpticalRooms => CollectionsMarshal.AsSpan(opticalRooms);
        internal ReadOnlySpan<WeatherRect> SnowHulls => CollectionsMarshal.AsSpan(roomRects);
        private readonly uint[] airTiles;
        private readonly int[] attenuatedTiles;
        private readonly int airTilesWide;
        private readonly float invCell, halfCell, cellOver255, cellOver65535, quantCell;

        private ulong bucketBits0, bucketBits1, bucketBits2, bucketBits3;
        private SkyVisibility skyVisibility;
        public WeatherGeometry Geometry { get; } = new WeatherGeometry();
        public WeatherGeometry LightGeometry { get; } = new WeatherGeometry();

        private int[] gateShapes = new int[16], gateLightShapes = new int[16], gateStart = new int[16], gateCells = new int[256];
        private bool[] gateOpened = new bool[16], gateHorizontal = new bool[16];
        private float[] gateOpenFractions = new float[16];
        private WeatherRect[] gateRects = new WeatherRect[16];
        private int[] dirtyGateCells = new int[256], boundaryCells = new int[256];
        private int dirtyGateCount, boundaryCount, gateCellCount, gateCount;
        private bool gatesDirty;

        private float[] surfaceHeight = Array.Empty<float>(), surfaceCeiling = Array.Empty<float>(), surfaceBottom = Array.Empty<float>();
        private int[] surfaces = Array.Empty<int>(), columnSlots = Array.Empty<int>();

        private int[] fadeCell = new int[256];
        private float[] fadeValue = new float[256];
        private int fadeCount;

        private uint attenuationRevision, airReset;
        private float penetration = -1f;

        public const float DoorTravelSeconds = .6f;
        public float DoorSeconds { get; set; }
        public int Easing => fadeCount;
        public int Width { get; }
        public int Height { get; }
        public float Cell { get; }
        public Vec2 Origin { get; }
        public WeatherRect Bounds { get; }
        public int Cells => flags.Length;
        public int SurfaceCount { get; private set; }
        public int LightRevision { get; private set; }
        internal event Action<int> AirPathChanged;
        public uint AirRevision { get; private set; }
        public uint AirResetRevision => airReset;
        public uint GateAirRevision { get; private set; }
        public WeatherRect LastGateChangeBounds { get; private set; }
        private bool hasPendingGateBounds;
        private WeatherRect pendingGateBounds;
        public int Gates => gateCount;
        public float Penetration => penetration;

        internal bool SameSnowDomain(WeatherGrid other)
        {
            if (ReferenceEquals(this, other)) return true;
            if (Width != other.Width || Height != other.Height || Origin != other.Origin ||
                Cell != other.Cell || !Geometry.SameSnowSolids(other.Geometry)) return false;
            for (int i = 0; i < flags.Length; i++)
                if (((flags[i] ^ other.flags[i]) & (Hull | Gate)) != 0 ||
                    cellSolid[i].BaseQ != other.cellSolid[i].BaseQ) return false;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float PenetrationLength(float wind) => Math.Clamp(.6f + .2f * MathF.Abs(wind), .6f, 6f);

        public static float FitCell(WeatherRect bounds, float cell, int maximumCells)
        {
            if (!float.IsFinite(cell) || cell <= 0) return cell;
            for (int attempt = 0; attempt < 8; attempt++)
            {
                double width = Math.Ceiling((bounds.Right - Math.Floor(bounds.Left / cell) * cell) / cell) + 1;
                double height = Math.Ceiling((bounds.Top - Math.Floor(bounds.Bottom / cell) * cell) / cell) + 1;
                double cells = width * height;
                if (cells <= maximumCells * .98) return cell;
                cell *= (float)Math.Sqrt(cells / (maximumCells * .98)) * 1.01f;
            }
            return cell;
        }

        // All gate and air mutations performed by replay are private. Terrain
        // arrays that cannot change after Seal are shared until the next Bind.
        internal WeatherGrid(WeatherGrid live) : this(live.Bounds,live.Cell,live.Cells)
        {
            Geometry=live.Geometry.SnowReplayCopy();
            LightGeometry=live.LightGeometry.SnowReplayCopy();
            flags=(byte[])live.flags.Clone();
            distance=(byte[])live.distance.Clone();
            previousDistance=(byte[])live.previousDistance.Clone();
            faceSpan=live.faceSpan;
            cellSolid=live.cellSolid;
            gateShapes=live.gateShapes;
            gateLightShapes=live.gateLightShapes;
            gateStart=live.gateStart;
            gateCells=live.gateCells;
            gateRects=live.gateRects;
            gateCount=live.gateCount; gateCellCount=live.gateCellCount;
            gateSlots = live.gateSlots;
            gateClosedCounts = (ushort[])live.gateClosedCounts.Clone();
            fadePages = live.fadePages;
            fadeSlots = new int[live.fadeSlots.Length];
            cellGates=live.cellGates;
            gateHorizontal=(bool[])live.gateHorizontal.Clone();
            gateOpened=(bool[])live.gateOpened.Clone();
            gateOpenFractions=(float[])live.gateOpenFractions.Clone();
            ReserveGateWork(live.editedPaths.Length);
            Array.Copy(live.attenuatedTiles,attenuatedTiles,attenuatedTiles.Length);
            penetration=-1;
            SetPenetration(live.Penetration);
        }

        public WeatherGrid(WeatherRect bounds, float cell, int maximumCells)
        {
            if (!float.IsFinite(cell) || cell <= 0 || !float.IsFinite(bounds.Right - bounds.Left) || !float.IsFinite(bounds.Top - bounds.Bottom))
                throw new ArgumentException("Invalid weather grid bounds");
            Bounds = bounds;
            Cell = cell;
            invCell = 1f / cell;
            halfCell = .5f * cell;
            cellOver255 = cell * (1f / 255f);
            cellOver65535 = cell * Inv65535;
            quantCell = 65535f * invCell;
            Origin = new Vec2(MathF.Floor(bounds.Left * invCell) * cell, MathF.Floor(bounds.Bottom * invCell) * cell);
            Width = checked((int)MathF.Ceiling((bounds.Right - Origin.X) * invCell));
            Height = checked((int)MathF.Ceiling((bounds.Top - Origin.Y) * invCell));
            long cells = (long)Width * Height;
            if (Width <= 0 || Height <= 0 || cells > maximumCells)
                throw new InvalidOperationException("Weather geometry exceeds configured cell budget: " + cells);

            int n = (int)cells;
            flags = new byte[n];
            distance = new byte[n];
            previousDistance = new byte[n];
            faceSpan = new ushort[n];
            cellSolid = new CellSolid[n];
            surfaceSlots = new int[n];
            airExposure = new ushort[n];
            shownExposure = new ushort[n];

            int bitWords = (n + 63) >> 6;
            gateDirtyBits = new ulong[bitWords];
            listedBits = new ulong[bitWords];
            boundaryBits = new ulong[bitWords];
            queuedBits = new ulong[bitWords];

            Array.Fill(cellSolid, new CellSolid(0, ushort.MaxValue));
            Array.Fill(faceSpan, EmptyFaceSpan);
            Array.Fill(distance, (byte)Far);
            Array.Fill(surfaceSlots, -1);

            airTilesWide = (Width + AirTileCells - 1) / AirTileCells;
            airTiles = new uint[airTilesWide * ((Height + AirTileCells - 1) / AirTileCells)];
            attenuatedTiles = new int[airTiles.Length];
            surfaceRows = new int[Height + 1];
            topSurfaces = new int[Width];
            Array.Fill(topSurfaces, -1);
            columnStarts = new int[Width + 1];
            columnCeiling = new float[Width];
            SetPenetration(PenetrationLength(0));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private ushort QuantizeHeight(float meters) => (ushort)Math.Clamp((int)MathF.Round(meters * quantCell), 0, 65535);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ushort QuantizeUnit(float value) => (ushort)Math.Clamp((int)(value * 65535f + 0.5f), 0, 65535);

        public void ClearGeometry()
        {
            Geometry.Clear();
            LightGeometry.Clear();
            LightRevision++;
            airReset = ++AirRevision;
            Array.Clear(flags);
            Array.Fill(faceSpan, EmptyFaceSpan);
            Array.Clear(gateClosedCounts);
            cellGates.Clear();
            Array.Clear(fadeSlots);
            Array.Fill(distance, (byte)Far);
            Array.Fill(cellSolid, new CellSolid(0, ushort.MaxValue));
            Array.Fill(surfaceSlots, -1);
            Array.Clear(surfaceRows);
            Array.Clear(columnStarts);
            Array.Fill(topSurfaces, -1);
            Array.Clear(airExposure);
            Array.Clear(shownExposure);
            Array.Clear(gateDirtyBits);
            Array.Clear(listedBits);
            Array.Clear(boundaryBits);
            Array.Clear(queuedBits);
            Array.Clear(bucketCount);
            freePage = -1;
            pageEnd = 0;
            bucketBits0 = bucketBits1 = bucketBits2 = bucketBits3 = 0;
            SurfaceCount = gateCellCount = gateCount = dirtyGateCount = boundaryCount = fadeCount = 0;
            editedCount = 0;
            hullRects.Clear();
            roomRects.Clear();
            opticalRooms.Clear();
            gatesDirty = false;
            Array.Clear(gateOpened);
        }

        public void Paint(in WeatherRect r, bool solid, bool interior, bool clearSolid = false)
        {
            if (interior) hullRects.Add(r);
            if (clearSolid) { Geometry.Remove(r); LightGeometry.Remove(r); }
            if (solid) { Geometry.Add(r); LightGeometry.Add(r); }
            LightRevision++;
            airReset = ++AirRevision;
            int x0 = Math.Max(0, (int)MathF.Floor((r.Left - Origin.X) * invCell));
            int y0 = Math.Max(0, (int)MathF.Floor((r.Bottom - Origin.Y) * invCell));
            int x1 = Math.Min(Width - 1, (int)MathF.Ceiling((r.Right - Origin.X) * invCell) - 1);
            int y1 = Math.Min(Height - 1, (int)MathF.Ceiling((r.Top - Origin.Y) * invCell) - 1);
            byte set = (byte)((solid ? Solid : 0) | (interior ? Hull : 0));
            for (int y = y0; y <= y1; y++)
            {
                int row = y * Width;
                float cellBottom = Origin.Y + y * Cell;
                ushort clampedTopQ = QuantizeHeight(Math.Clamp(r.Top - cellBottom, 0f, Cell));
                ushort clampedBottomQ = QuantizeHeight(Math.Clamp(r.Bottom - cellBottom, 0f, Cell));
                for (int x = x0; x <= x1; x++)
                {
                    int at = row + x;
                    flags[at] = (byte)((clearSolid ? flags[at] & ~Solid : flags[at]) | set);
                    if (clearSolid) cellSolid[at] = new CellSolid(0, ushort.MaxValue);
                    if (!solid) continue;
                    CoverColumn(at, x, r.Left, r.Right);
                    ref CellSolid s = ref cellSolid[at];
                    if (clearSolid) s.FillQ = clampedTopQ;
                    else if (clampedTopQ > s.FillQ) s.FillQ = clampedTopQ;
                    if (clampedBottomQ < s.BaseQ) s.BaseQ = clampedBottomQ;
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void CoverColumn(int at, int x, float left, float right)
        {
            float origin = Origin.X + x * Cell;
            int l = (int)MathF.Floor(Math.Clamp((left - origin) * invCell, 0f, 1f) * 255f);
            int r = (int)MathF.Ceiling(Math.Clamp((right - origin) * invCell, 0f, 1f) * 255f);
            if (r <= l) return;
            int span = faceSpan[at], curL = span & 0xFF, curR = span >> 8;
            if (l < curL) curL = l;
            if (r > curR) curR = r;
            faceSpan[at] = (ushort)((curR << 8) | curL);
        }

        public float Face(int at, bool right)
        {
            if ((flags[at] & Gate) != 0 && cellGates.TryGetValue(at, out var g))
                return right ? gateRects[g.Gate].Right : gateRects[g.Gate].Left;
            Math.DivRem(at, Width, out int x);
            float origin = Origin.X + x * Cell;
            int span = faceSpan[at], l = span & 0xFF, r = span >> 8;
            return r <= l ? (right ? origin + Cell : origin) : origin + (right ? r : l) * cellOver255;
        }

        private static bool Across(ReadOnlySpan<Vec2> polygon, float y, out float left, out float right)
        {
            left = float.PositiveInfinity;
            right = float.NegativeInfinity;
            Vec2 a = polygon[polygon.Length - 1];
            for (int i = 0; i < polygon.Length; i++)
            {
                Vec2 b = polygon[i];
                if ((a.Y > y) != (b.Y > y))
                {
                    float x = a.X + (b.X - a.X) * ((y - a.Y) / (b.Y - a.Y));
                    if (x < left) left = x;
                    if (x > right) right = x;
                }
                a = b;
            }
            return right > left;
        }

        private static void Span(ReadOnlySpan<Vec2> polygon, float x0, float x1, out float low, out float high)
        {
            low = float.PositiveInfinity;
            high = float.NegativeInfinity;
            Vec2 a = polygon[polygon.Length - 1];
            for (int i = 0; i < polygon.Length; i++)
            {
                Vec2 b = polygon[i];
                float left = MathF.Max(x0, MathF.Min(a.X, b.X));
                float right = MathF.Min(x1, MathF.Max(a.X, b.X));
                if (left <= right)
                {
                    if (a.X == b.X)
                    {
                        low = MathF.Min(low, MathF.Min(a.Y, b.Y));
                        high = MathF.Max(high, MathF.Max(a.Y, b.Y));
                    }
                    else
                    {
                        float invDx = (b.Y - a.Y) / (b.X - a.X);
                        float ya = a.Y + (left - a.X) * invDx;
                        float yb = a.Y + (right - a.X) * invDx;
                        low = MathF.Min(low, MathF.Min(ya, yb));
                        high = MathF.Max(high, MathF.Max(ya, yb));
                    }
                }
                a = b;
            }
        }

        public void PaintConvex(ReadOnlySpan<Vec2> polygon, bool castsShadow = true, bool frontSurface = false, ulong snowSurfaceId = 0, bool supportsSnow = true, int snowOwner = 0)
        {
            LightRevision++;
            airReset = ++AirRevision;
            if (polygon.Length < 3) return;
            Geometry.Add(polygon, snowSurfaceId: snowSurfaceId, supportsSnow: supportsSnow, snowOwner: snowOwner);
            if (castsShadow) LightGeometry.Add(polygon, frontSurface);

            float minX = float.PositiveInfinity, maxX = float.NegativeInfinity;
            float minY = float.PositiveInfinity, maxY = float.NegativeInfinity;
            for (int i = 0; i < polygon.Length; i++)
            {
                Vec2 v = polygon[i];
                if (v.X < minX) minX = v.X;
                if (v.X > maxX) maxX = v.X;
                if (v.Y < minY) minY = v.Y;
                if (v.Y > maxY) maxY = v.Y;
            }

            int firstX = Math.Max(0, (int)MathF.Floor((minX - Origin.X) * invCell));
            int lastX = Math.Min(Width - 1, (int)MathF.Floor((maxX - Origin.X) * invCell));
            int firstY = Math.Max(0, (int)MathF.Floor((minY - Origin.Y) * invCell));
            int lastY = Math.Min(Height - 1, (int)MathF.Ceiling((maxY - Origin.Y) * invCell) - 1);
            if (firstX > lastX || firstY > lastY) return;

            int rowSpan = lastY - firstY + 1;
            float[] rented = rowSpan > 256 ? ArrayPool<float>.Shared.Rent(rowSpan * 2) : null;
            Span<float> rowFaces = rented != null ? rented.AsSpan(0, rowSpan * 2) : stackalloc float[rowSpan * 2];
            try
            {
                for (int y = firstY; y <= lastY; y++)
                {
                    int idx = (y - firstY) << 1;
                    if (Across(polygon, Origin.Y + y * Cell + halfCell, out float fa, out float fb))
                    {
                        rowFaces[idx] = fa;
                        rowFaces[idx + 1] = fb;
                    }
                    else
                    {
                        rowFaces[idx] = float.NaN;
                    }
                }

                for (int x = firstX; x <= lastX; x++)
                {
                    float left = Origin.X + x * Cell;
                    Span(polygon, left + halfCell, left + halfCell, out float low, out float high);
                    if (!(high > low))
                    {
                        Span(polygon, left, left + Cell, out low, out high);
                        if (!(high > low)) continue;
                    }
                    int y0 = Math.Max(firstY, (int)MathF.Floor((low - Origin.Y) * invCell));
                    int y1 = Math.Min(lastY, (int)MathF.Ceiling((high - Origin.Y) * invCell) - 1);
                    float fallbackA = MathF.Max(left, minX), fallbackB = MathF.Min(left + Cell, maxX);
                    for (int y = y0; y <= y1; y++)
                    {
                        int at = y * Width + x;
                        flags[at] |= Solid;
                        int idx = (y - firstY) << 1;
                        float fa = rowFaces[idx];
                        if (!float.IsNaN(fa)) CoverColumn(at, x, fa, rowFaces[idx + 1]);
                        else CoverColumn(at, x, fallbackA, fallbackB);

                        float cellBottom = Origin.Y + y * Cell;
                        ushort coveredQ = y == y1 ? QuantizeHeight(Math.Clamp(high - cellBottom, 0f, Cell)) : ushort.MaxValue;
                        ref CellSolid s = ref cellSolid[at];
                        if (coveredQ > s.FillQ) s.FillQ = coveredQ;
                        ushort baseQ = QuantizeHeight(Math.Clamp(low - cellBottom, 0f, Cell));
                        if (baseQ < s.BaseQ) s.BaseQ = baseQ;
                    }
                }
            }
            finally
            {
                if (rented != null) ArrayPool<float>.Shared.Return(rented);
            }
        }

        public int AddGate(in WeatherRect r, ulong snowSurfaceId = 0, int snowOwner = 0)
        {
            int x0 = Math.Max(0, (int)MathF.Ceiling((r.Left - Origin.X) * invCell - .5f));
            int y0 = Math.Max(0, (int)MathF.Floor((r.Bottom - Origin.Y) * invCell));
            int x1 = Math.Min(Width - 1, (int)MathF.Floor((r.Right - Origin.X) * invCell - .5f));
            int y1 = Math.Min(Height - 1, (int)MathF.Ceiling((r.Top - Origin.Y) * invCell) - 1);
            if (x1 < x0) x0 = x1 = Math.Clamp((int)MathF.Floor(((r.Left + r.Right) * .5f - Origin.X) * invCell), 0, Width - 1);
            if (gateCount + 2 > gateStart.Length)
            {
                Array.Resize(ref gateStart, gateStart.Length * 2);
                Array.Resize(ref gateRects, gateStart.Length);
            }
            if (gateShapes.Length <= gateCount)
            {
                Array.Resize(ref gateShapes, gateShapes.Length * 2);
                Array.Resize(ref gateLightShapes, gateShapes.Length);
                Array.Resize(ref gateOpened, gateShapes.Length);
                Array.Resize(ref gateHorizontal, gateShapes.Length);
                Array.Resize(ref gateOpenFractions, gateShapes.Length);
            }
            gateShapes[gateCount] = Geometry.AddGate(r, snowSurfaceId, snowOwner);
            gateLightShapes[gateCount] = LightGeometry.AddGate(r);
            gateHorizontal[gateCount] = (r.Right - r.Left) > (r.Top - r.Bottom);
            gateOpenFractions[gateCount] = 0f;
            gateRects[gateCount] = r;
            gateStart[gateCount] = gateCellCount;
            for (int y = y0; y <= y1; y++)
            {
                int row = y * Width;
                for (int x = x0; x <= x1; x++)
                {
                    int at = row + x;
                    if ((flags[at] & Solid) != 0) continue;
                    if (gateCellCount == gateCells.Length)
                    {
                        Array.Resize(ref gateCells, gateCells.Length*2);
                        Array.Resize(ref gateSlots, gateCells.Length);
                        Array.Resize(ref gateClosedCounts, gateCells.Length);
                        Array.Resize(ref dirtyGateCells, gateCells.Length);
                    }
                    if (!cellGates.TryGetValue(at,out var entry))
                    {
                        entry = (gateCount,cellGates.Count);
                        cellGates.Add(at,entry);
                    }
                    gateSlots[gateCellCount] = entry.Slot;
                    gateClosedCounts[entry.Slot]++;
                    flags[at] |= Gate;
                    gateCells[gateCellCount++] = at;
                }
            }
            gateStart[++gateCount] = gateCellCount;
            return gateCount - 1;
        }

        internal bool HasOpenPortal(in WeatherRect room)
        {
            // Door gaps can end flush against the Hull rather than overlap it.
            var expanded = new WeatherRect(room.Left - .035f, room.Bottom - .035f, room.Right + .035f, room.Top + .035f);
            for (int i = 0; i < gateCount; i++)
                if (gateOpened[i] && gateRects[i].Overlaps(expanded)) return true;
            return false;
        }

        internal WeatherRect GateBounds(int gate) => gateRects[gate];
        internal int GateShape(int gate) => gateShapes[gate];
        public float GateOpenFraction(int gate) => gateOpenFractions[gate];
        public bool GateIsHorizontal(int gate) => gateHorizontal[gate];
        public bool GateOpened(int gate) => gateOpened[gate];
        public void SetGate(int gate, bool open) => SetGate(gate, open ? 1f : 0f, !open, gateHorizontal[gate]);

        internal void SetGate(int gate, bool open, bool supportsSnow) =>
            SetGate(gate, open ? 1f : 0f, supportsSnow, gateHorizontal[gate]);

        public void SetGate(int gate, float openFraction, bool supportsSnow, bool isHorizontal, bool flipped = false)
        {
            if ((uint)gate >= (uint)gateCount) throw new ArgumentOutOfRangeException(nameof(gate));
            float clamped = Math.Clamp(openFraction, 0f, 1f);
            gateOpenFractions[gate] = clamped;
            gateHorizontal[gate] = isHorizontal;
            Geometry.SetGateState(gateShapes[gate], clamped, supportsSnow, isHorizontal, flipped);
            LightGeometry.SetLightGate(gateLightShapes[gate], clamped, isHorizontal, flipped);
            bool open = clamped > 0.10f;
            if (gateOpened[gate] == open) return;
            gateOpened[gate] = open;
            Geometry.Enable(gateShapes[gate], !open);
            int delta = open ? -1 : 1;
            for (int i = gateStart[gate], end = gateStart[gate + 1]; i < end; i++)
            {
                int at = gateCells[i];
                bool wasOpen = (flags[at] & GateOpen) != 0;
                ref ushort closed = ref gateClosedCounts[gateSlots[i]];
                closed = (ushort)Math.Max(0,closed+delta);
                bool nowOpen = closed == 0;
                if (wasOpen == nowOpen) continue;
                flags[at] = (byte)(nowOpen ? flags[at] | GateOpen : flags[at] & ~GateOpen);
                UpdateAirCellAndNeighbors(at, false);
                UpdateAirCellAndNeighbors(at, true);
                int word = at >> 6;
                ulong mask = 1UL << at;
                gateDirtyBits[word] ^= mask;
                if ((listedBits[word] & mask) != 0) continue;
                listedBits[word] |= mask;
                dirtyGateCells[dirtyGateCount++] = at;
            }
            gatesDirty = true;
            WeatherRect gb = gateRects[gate];
            pendingGateBounds = hasPendingGateBounds
                ? new WeatherRect(
                    MathF.Min(pendingGateBounds.Left, gb.Left),
                    MathF.Min(pendingGateBounds.Bottom, gb.Bottom),
                    MathF.Max(pendingGateBounds.Right, gb.Right),
                    MathF.Max(pendingGateBounds.Top, gb.Top))
                : gb;
            hasPendingGateBounds = true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Blocked(int at) => at >= 0 && (flags[at] & (Gate | GateOpen)) == Gate;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Gated(int at) => at >= 0 && (flags[at] & Gate) != 0;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool OpenGate(int at) => at >= 0 && (flags[at] & (Gate | GateOpen)) == (Gate | GateOpen);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Wall(int at) => at >= 0 && ((flags[at] & Solid) != 0 || (flags[at] & (Gate | GateOpen)) == Gate);

        public void SetPenetration(float metres)
        {
            if (!float.IsFinite(metres) || metres <= 0) throw new ArgumentOutOfRangeException(nameof(metres));
            if (MathF.Abs(metres - penetration) <= penetration * .01f) return;
            bool first = penetration <= 0f;
            penetration = metres;
            Fill(lut, metres);
            attenuationRevision = ++AirRevision;
            if (first) RebuildAirCache();
            else RebuildAttenuatedAirCache();
        }

        private void Fill(float[] table, float metres)
        {
            float unit = Cell / DistanceUnits;
            const float invRange = 1f / (Far - 1);
            for (int d = 0; d < Far; d++)
            {
                float t = d * invRange;
                float val = MathF.Exp(-d * unit / metres) * (1f - WeatherNoise.Smooth((t - .75f) * 4f));
                table[d] = val;
                lutQ[d] = QuantizeUnit(val);
            }
            table[Far] = 0f;
            lutQ[Far] = 0;
        }

        // Surface stations use open air Hulls spanning entire streets. A large hangar is still a
        // room if its upper boundary has a physical ceiling. Ordinary room Hulls remain exact
        // even if a missing wall lets exterior flood fill into them. Roof polygons always cut.
        internal bool IsAtmosphereHull(in WeatherRect h)
        {
            float width = h.Right - h.Left;
            if (width < 32f || h.Top - h.Bottom < 5f) return false;
            const int samples = 17;
            int closed = 0;
            for (int i = 0; i < samples; i++)
            {
                float x = h.Left + (i + .5f) * width / samples;
                if (!Geometry.SnowSegmentClear(new Vec2(x, h.Top - .65f), new Vec2(x, Bounds.Top + .01f)) && ++closed >= 5) return false;
            }
            return true;
        }

        // A small outdoor pressure hull (walkway or porch) can survive
        // IsAtmosphereHull. Use the same sealed, closed-gate flood as
        // IsInterior rather than sparse screen samples or live zenith rays.
        internal bool HasRoomAir(in WeatherRect hull)
        {
            int left = Math.Max(0, (int)MathF.Floor((hull.Left - Origin.X) * invCell));
            int right = Math.Min(Width, (int)MathF.Ceiling((hull.Right - Origin.X) * invCell));
            int bottom = Math.Max(0, (int)MathF.Floor((hull.Bottom - Origin.Y) * invCell));
            int top = Math.Min(Height, (int)MathF.Ceiling((hull.Top - Origin.Y) * invCell));
            for (int y = bottom; y < top; y++)
                for (int x = left; x < right; x++)
                    if (IsInterior(y * Width + x)) return true;
            return false;
        }

        public void Seal()
        {
            for (int gate = 0; gate < gateCount; gate++)
                {
                    if (gateHorizontal[gate]) Geometry.CutHatchPlatform(gateRects[gate]);
                    // Split static casters once. The retracting leaf owns the opening thereafter.
                    LightGeometry.Remove(gateRects[gate]);
                }
            Geometry.Seal();
            LightGeometry.Seal();
            roomRects.Clear();
            foreach (var hull in hullRects) if (!IsAtmosphereHull(hull)) roomRects.Add(hull);
            LightRevision++;
            airReset = ++AirRevision;

            int count = 0;
            Array.Clear(topSurfaces);
            for (int y = Height - 1; y >= 0; y--)
            {
                int row = y * Width;
                for (int x = 0; x < Width; x++)
                {
                    int at = row + x;
                    byte f = (byte)(flags[at] & ~Sky);
                    if ((f & (Solid | Gate)) != 0) topSurfaces[x] = 1;
                    if (topSurfaces[x] == 0) f |= Sky;
                    flags[at] = f;
                    if (y > 0 && (f & Solid) == 0 && (flags[at - Width] & Solid) != 0) count++;
                }
            }

            if (surfaces.Length < count)
            {
                surfaces = new int[count];
                columnSlots = new int[count];
                surfaceHeight = new float[count];
                surfaceCeiling = new float[count];
                surfaceBottom = new float[count];
            }

            SurfaceCount = 0;
            Array.Fill(surfaceSlots, -1);
            Array.Clear(columnStarts);
            for (int y = 0; y < Height; y++)
            {
                surfaceRows[y] = SurfaceCount;
                if (y == 0) continue;
                int row = y * Width;
                float floorBase = Origin.Y + (y - 1) * Cell;
                for (int x = 0; x < Width; x++)
                {
                    int at = row + x, below = at - Width;
                    if ((flags[at] & Solid) != 0 || (flags[below] & Solid) == 0) continue;
                    ushort fillQ = cellSolid[below].FillQ;
                    surfaceHeight[SurfaceCount] = floorBase + (fillQ > 0 ? fillQ * cellOver65535 : Cell);
                    columnStarts[x + 1]++;
                    surfaces[SurfaceCount] = at;
                    surfaceSlots[at] = SurfaceCount++;
                }
            }
            surfaceRows[Height] = SurfaceCount;

            for (int x = 0; x < Width; x++)
            {
                columnStarts[x + 1] += columnStarts[x];
                topSurfaces[x] = columnStarts[x];
            }
            for (int i = 0; i < SurfaceCount; i++)
            {
                Math.DivRem(surfaces[i], Width, out int sx);
                columnSlots[topSurfaces[sx]++] = i;
            }

            Array.Fill(topSurfaces, -1);
            Array.Fill(columnCeiling, float.PositiveInfinity);
            for (int y = Height - 1; y >= 0; y--)
            {
                int row = y * Width;
                float cellBottom = Origin.Y + y * Cell;
                for (int x = 0; x < Width; x++)
                {
                    int at = row + x;
                    if ((flags[at] & Solid) == 0) continue;
                    int slot = y + 1 < Height ? surfaceSlots[at + Width] : -1;
                    if (slot >= 0)
                    {
                        topSurfaces[x] = slot;
                        surfaceCeiling[slot] = columnCeiling[x];
                    }
                    if (y > 0 && (flags[at - Width] & Solid) != 0) continue;
                    float bottom = cellBottom + cellSolid[at].BaseQ * cellOver65535;
                    if (topSurfaces[x] >= 0) surfaceBottom[topSurfaces[x]] = bottom;
                    columnCeiling[x] = bottom;
                    topSurfaces[x] = -1;
                }
            }
            for (int x = 0; x < Width; x++)
                topSurfaces[x] = columnStarts[x] < columnStarts[x + 1] ? columnSlots[columnStarts[x + 1] - 1] : -1;

            ClassifyRooms();
            BuildOpticalRooms();
            building = true;

            Array.Fill(distance, (byte)Far);
            for (int y = 0; y < Height; y++)
            {
                int row = y * Width;
                for (int x = 0; x < Width; x++)
                {
                    int at = row + x;
                    if ((flags[at] & (Sky | Solid | Gate)) != Sky) continue;
                    distance[at] = 0;
                    if (BordersShade(at, x, y)) Push(at, 0);
                }
            }
            Flood(false, false);
            building = false;
            ReserveGateWork(GateReach());

            Array.Clear(attenuatedTiles);
            for (int y = 0; y < Height; y++)
            {
                int row = y * Width, tileRow = (y / AirTileCells) * airTilesWide;
                for (int x = 0; x < Width; x++)
                {
                    int d = distance[row + x];
                    if (d > 0 && d < Far) attenuatedTiles[tileRow + x / AirTileCells]++;
                }
            }

            dirtyGateCount = 0;
            Array.Clear(gateDirtyBits);
            Array.Clear(listedBits);
            for (int i = 0; i < gateCellCount; i++)
            {
                int at = gateCells[i];
                if ((flags[at] & (Gate | GateOpen)) != (Gate | GateOpen)) continue;
                int word = at >> 6;
                ulong mask = 1UL << at;
                if ((gateDirtyBits[word] & mask) != 0) continue;
                gateDirtyBits[word] |= mask;
                listedBits[word] |= mask;
                dirtyGateCells[dirtyGateCount++] = at;
            }
            gatesDirty = true;
            RefreshGates();
            DropFades();
            RebuildAirCache();
        }

        // Pressure hulls may extend above a pitched roof or below an outdoor
        // ramp. Clip to the sealed topology once, before live gates update.
        // Merge equal horizontal runs vertically. Keep authored subcell edges.
        private void BuildOpticalRooms()
        {
            opticalRooms.Clear();
            // A run has a unique starting column within each row.
            var lastRun = new int[Width];
            foreach (var hull in roomRects)
            {
                int left = Math.Max(0, (int)MathF.Floor((hull.Left - Origin.X) * invCell));
                int right = Math.Min(Width, (int)MathF.Ceiling((hull.Right - Origin.X) * invCell));
                int bottom = Math.Max(0, (int)MathF.Floor((hull.Bottom - Origin.Y) * invCell));
                int top = Math.Min(Height, (int)MathF.Ceiling((hull.Top - Origin.Y) * invCell));
                int first = opticalRooms.Count;
                for (int y = bottom; y < top; y++)
                {
                    int row = y * Width;
                    for (int x = left; x < right;)
                    {
                        if (!IsRoomReceiver(row + x)) { x++; continue; }
                        int start = x++;
                        while (x < right && IsRoomReceiver(row + x)) x++;
                        float l = MathF.Max(hull.Left, Origin.X + start * Cell);
                        float r = MathF.Min(hull.Right, Origin.X + x * Cell);
                        float b = MathF.Max(hull.Bottom, Origin.Y + y * Cell);
                        float t = MathF.Min(hull.Top, Origin.Y + (y + 1) * Cell);
                        if (!(l < r && b < t)) continue;
                        int k = lastRun[start] - 1;
                        if (k >= first && opticalRooms[k].Top == b && opticalRooms[k].Right == r)
                            opticalRooms[k] = new WeatherRect(l, opticalRooms[k].Bottom, r, t);
                        else {
                            opticalRooms.Add(new WeatherRect(l, b, r, t));
                            lastRun[start] = opticalRooms.Count;
                        }
                    }
                }
            }
        }

        internal bool IsRoomReceiver(int at) => IsInterior(at) && !OpenSky(at);

        private void ClassifyRooms()
        {
            for (int i = 0; i < flags.Length; i++) flags[i] &= unchecked((byte)~Exterior);
            int[] queue = ArrayPool<int>.Shared.Rent(flags.Length);
            try
            {
                int read = 0, written = 0, topRow = (Height - 1) * Width;
                bool packCoords = (Width | Height) <= 0xFFFF;
                for (int x = 0; x < Width; x++)
                {
                    EnqueueExterior(x, x, 0, packCoords, queue, ref written);
                    EnqueueExterior(topRow + x, x, Height - 1, packCoords, queue, ref written);
                }
                for (int y = 1; y + 1 < Height; y++)
                {
                    int row = y * Width;
                    EnqueueExterior(row, 0, y, packCoords, queue, ref written);
                    EnqueueExterior(row + Width - 1, Width - 1, y, packCoords, queue, ref written);
                }
                while (read < written)
                {
                    int item = queue[read++];
                    int x, y, at;
                    if (packCoords)
                    {
                        x = item & 0xFFFF;
                        y = item >> 16;
                        at = y * Width + x;
                    }
                    else
                    {
                        at = item;
                        y = Math.DivRem(at, Width, out x);
                    }
                    if (x > 0) EnqueueExterior(at - 1, x - 1, y, packCoords, queue, ref written);
                    if (x + 1 < Width) EnqueueExterior(at + 1, x + 1, y, packCoords, queue, ref written);
                    if (y > 0) EnqueueExterior(at - Width, x, y - 1, packCoords, queue, ref written);
                    if (y + 1 < Height) EnqueueExterior(at + Width, x, y + 1, packCoords, queue, ref written);
                }
            }
            finally
            {
                ArrayPool<int>.Shared.Return(queue);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void EnqueueExterior(int at, int x, int y, bool packCoords, int[] queue, ref int written)
        {
            if ((flags[at] & (Solid | Gate | Exterior)) != 0) return;
            flags[at] |= Exterior;
            queue[written++] = packCoords ? (y << 16) | x : at;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool BordersShade(int at, int x, int y)
        {
            if ((uint)(x - 1) < (uint)(Width - 2) && (uint)(y - 1) < (uint)(Height - 2))
            {
                int r0 = at - Width, r2 = at + Width;
                return ((flags[r0 - 1] & (Sky | Solid)) == 0) | ((flags[r0] & (Sky | Solid)) == 0) | ((flags[r0 + 1] & (Sky | Solid)) == 0)
                     | ((flags[at - 1] & (Sky | Solid)) == 0) | ((flags[at + 1] & (Sky | Solid)) == 0)
                     | ((flags[r2 - 1] & (Sky | Solid)) == 0) | ((flags[r2] & (Sky | Solid)) == 0) | ((flags[r2 + 1] & (Sky | Solid)) == 0);
            }
            for (int dy = -1; dy <= 1; dy++)
            {
                int ny = y + dy;
                if ((uint)ny >= (uint)Height) continue;
                int row = ny * Width;
                for (int dx = -1; dx <= 1; dx++)
                {
                    int nx = x + dx;
                    if ((uint)nx < (uint)Width && (flags[row + nx] & (Sky | Solid)) == 0) return true;
                }
            }
            return false;
        }

        private int GateReach()
        {
            if (gateCellCount == 0) return 0;
            int[] queue = ArrayPool<int>.Shared.Rent(Cells);
            int next = 0, end = 0;
            try
            {
                for (int i = 0; i < gateCellCount; i++)
                {
                    int at = gateCells[i];
                    ulong mask = 1UL << at;
                    if ((boundaryBits[at >> 6] & mask) != 0) continue;
                    boundaryBits[at >> 6] |= mask;
                    queue[end++] = at;
                }
                const int horizon = (Far - 1) / Orthogonal + 2;
                for (int layer = 0; layer < horizon && next < end; layer++)
                {
                    int stop = end;
                    while (next < stop)
                    {
                        int at = queue[next++];
                        if ((flags[at] & Sky) != 0) continue;
                        int y = Math.DivRem(at, Width, out int x);
                        int left = Math.Max(0, x-1), right = Math.Min(Width-1, x+1);
                        for (int ny = Math.Max(0,y-1); ny <= y+1 && ny < Height; ny++)
                        {
                            int row = ny * Width;
                            for (int n = row+left; n <= row+right; n++)
                            {
                                ulong mask = 1UL << n;
                                if ((flags[n] & Solid) != 0 || (boundaryBits[n >> 6] & mask) != 0) continue;
                                boundaryBits[n >> 6] |= mask;
                                queue[end++] = n;
                            }
                        }
                    }
                }
                fadePages = new int[boundaryBits.Length];
                int slots = 0;
                for (int i = 0; i < boundaryBits.Length; i++)
                {
                    if (boundaryBits[i] == 0) continue;
                    fadePages[i] = slots;
                    slots += 64;
                }
                fadeSlots = new int[slots];
                return end;
            }
            finally
            {
                Array.Clear(boundaryBits);
                ArrayPool<int>.Shared.Return(queue);
            }
        }

        private void ReserveGateWork(int reach)
        {
            if (editedPaths.Length < reach) editedPaths = new int[reach];
            int doors = cellGates.Count;
            if (fadeCell.Length < reach)
            {
                Array.Resize(ref fadeCell,reach);
                Array.Resize(ref fadeValue,reach);
            }
            if (dirtyGateCells.Length < doors) dirtyGateCells = new int[doors];
            int boundary = Math.Min(Cells,checked(9*doors));
            if (boundaryCells.Length < boundary) boundaryCells = new int[boundary];
            int needed = checked((Far + 1 + (3*reach + PageSize-1)/PageSize) * PageStride);
            if (pages.Length < needed) pages = new int[needed];
            pageEnd = 0;
            freePage = -1;
        }

        private int NewPage()
        {
            if (freePage >= 0)
            {
                int page = freePage;
                freePage = pages[page+PageSize];
                return page;
            }
            if (pageEnd == pages.Length)
            {
                if (!building) throw new InvalidOperationException("Weather gate propagation exceeded its sealed horizon");
                Array.Resize(ref pages,checked(2*pages.Length));
            }
            int next = pageEnd;
            pageEnd += PageStride;
            return next;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int NextPage(int page)
        {
            int after = pages[page+PageSize];
            pages[page+PageSize] = freePage;
            freePage = page;
            return after;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void Push(int at, int d)
        {
            int c = bucketCount[d]++;
            int offset = c & (PageSize-1);
            if (offset == 0)
            {
                int page = NewPage();
                if (c == 0) head[d] = page;
                else pages[tail[d]+PageSize] = page;
                tail[d] = page;
            }
            pages[tail[d]+offset] = at;
            switch (d >> 6)
            {
                case 0: bucketBits0 |= 1UL << d; break;
                case 1: bucketBits1 |= 1UL << d; break;
                case 2: bucketBits2 |= 1UL << d; break;
                default: bucketBits3 |= 1UL << d; break;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void PushUnique(int at, int d)
        {
            int word = at >> 6;
            ulong mask = 1UL << at;
            if ((queuedBits[word] & mask) != 0) return;
            queuedBits[word] |= mask;
            Push(at, d);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool Passable(int at, bool overlay)
        {
            byte f = flags[at];
            if ((f & Solid) != 0) return false;
            return (f & Gate) == 0 || (overlay && (f & GateOpen) != 0);
        }

        private void Flood(bool gates, bool record)
        {
            int d = 0;
            while (true)
            {
                int w = d >> 6;
                ulong word = (w == 0 ? bucketBits0 : w == 1 ? bucketBits1 : w == 2 ? bucketBits2 : bucketBits3) & (~0UL << d);
                while (word == 0)
                {
                    if (++w >= 4) { bucketCount[Far] = 0; bucketBits3 &= ~(1UL << Far); return; }
                    word = w == 0 ? bucketBits0 : w == 1 ? bucketBits1 : w == 2 ? bucketBits2 : bucketBits3;
                }
                d = (w << 6) + BitOperations.TrailingZeroCount(word);
                if (d >= Far) { bucketCount[Far] = 0; bucketBits3 &= ~(1UL << Far); return; }
                switch (w)
                {
                    case 0: bucketBits0 &= ~(1UL << d); break;
                    case 1: bucketBits1 &= ~(1UL << d); break;
                    case 2: bucketBits2 &= ~(1UL << d); break;
                    default: bucketBits3 &= ~(1UL << d); break;
                }

                int count = bucketCount[d];
                int page = head[d];
                int dOrtho = d + Orthogonal, dDiag = d + Diagonal;
                for (int k = 0; k < count; k++)
                {
                    int offset = k & (PageSize-1);
                    if (k != 0 && offset == 0) page = NextPage(page);
                    int at = pages[page+offset];
                    if (record) queuedBits[at >> 6] &= ~(1UL << at);
                    if (distance[at] != d) continue;
                    int y = Math.DivRem(at, Width, out int x);
                    if ((uint)(x - 1) < (uint)(Width - 2) && (uint)(y - 1) < (uint)(Height - 2))
                    {
                        int nW = at - 1, nE = at + 1, nS = at - Width, nN = at + Width;
                        bool pW = Passable(nW, gates), pE = Passable(nE, gates), pS = Passable(nS, gates), pN = Passable(nN, gates);
                        if (pW && dOrtho < distance[nW]) Relax(nW, dOrtho, record);
                        if (pE && dOrtho < distance[nE]) Relax(nE, dOrtho, record);
                        if (pS && dOrtho < distance[nS]) Relax(nS, dOrtho, record);
                        if (pN && dOrtho < distance[nN]) Relax(nN, dOrtho, record);
                        if (dDiag < Far)
                        {
                            int nSW = nS - 1, nSE = nS + 1, nNW = nN - 1, nNE = nN + 1;
                            if (pS && pW && dDiag < distance[nSW] && Passable(nSW, gates)) Relax(nSW, dDiag, record);
                            if (pS && pE && dDiag < distance[nSE] && Passable(nSE, gates)) Relax(nSE, dDiag, record);
                            if (pN && pW && dDiag < distance[nNW] && Passable(nNW, gates)) Relax(nNW, dDiag, record);
                            if (pN && pE && dDiag < distance[nNE] && Passable(nNE, gates)) Relax(nNE, dDiag, record);
                        }
                    }
                    else
                    {
                        for (int dy = -1; dy <= 1; dy++)
                        {
                            int ny = y + dy;
                            if ((uint)ny >= (uint)Height) continue;
                            int row = ny * Width;
                            for (int dx = -1; dx <= 1; dx++)
                            {
                                if (dx == 0 && dy == 0) continue;
                                int nx = x + dx;
                                if ((uint)nx >= (uint)Width) continue;
                                int n = row + nx;
                                bool diag = dx != 0 && dy != 0;
                                int nd = diag ? dDiag : dOrtho;
                                if (nd >= distance[n] || !Passable(n, gates)) continue;
                                if (diag && (!Passable(at + dx, gates) || !Passable(at + dy * Width, gates))) continue;
                                Relax(n, nd, record);
                            }
                        }
                    }
                }
                NextPage(page);
                bucketCount[d++] = 0;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void Relax(int n, int nd, bool record)
        {
            if (record)
            {
                RememberDistance(n);
                distance[n] = (byte)nd;

                Push(n, nd);
            }
            else
            {
                distance[n] = (byte)nd;
                Push(n, nd);
            }
        }

        private bool HasShortestPredecessor(int at, int d)
        {
            if (!Passable(at, true)) return false;
            int y = Math.DivRem(at, Width, out int x);
            int reqOrtho = d - Orthogonal, reqDiag = d - Diagonal;
            if ((uint)(x - 1) < (uint)(Width - 2) && (uint)(y - 1) < (uint)(Height - 2))
            {
                int nW = at - 1, nE = at + 1, nS = at - Width, nN = at + Width;
                bool pW = Passable(nW, true), pE = Passable(nE, true), pS = Passable(nS, true), pN = Passable(nN, true);
                if ((pW && distance[nW] == reqOrtho) || (pE && distance[nE] == reqOrtho) ||
                    (pS && distance[nS] == reqOrtho) || (pN && distance[nN] == reqOrtho)) return true;
                if (reqDiag >= 0 && (
                    (pS && pW && distance[nS - 1] == reqDiag && Passable(nS - 1, true)) ||
                    (pS && pE && distance[nS + 1] == reqDiag && Passable(nS + 1, true)) ||
                    (pN && pW && distance[nN - 1] == reqDiag && Passable(nN - 1, true)) ||
                    (pN && pE && distance[nN + 1] == reqDiag && Passable(nN + 1, true)))) return true;
                return false;
            }
            for (int dy = -1; dy <= 1; dy++)
            {
                int ny = y + dy;
                if ((uint)ny >= (uint)Height) continue;
                int row = ny * Width;
                for (int dx = -1; dx <= 1; dx++)
                {
                    if (dx == 0 && dy == 0) continue;
                    int nx = x + dx;
                    if ((uint)nx >= (uint)Width) continue;
                    int n = row + nx;
                    bool diag = dx != 0 && dy != 0;
                    if (distance[n] + (diag ? Diagonal : Orthogonal) != d || !Passable(n, true)) continue;
                    if (!diag || (Passable(at + dx, true) && Passable(at + dy * Width, true))) return true;
                }
            }
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void MarkBoundaryCell(int cell)
        {
            int word = cell >> 6;
            ulong mask = 1UL << cell;
            if ((boundaryBits[word] & mask) != 0) return;
            boundaryBits[word] |= mask;
            boundaryCells[boundaryCount++] = cell;
        }

        private void AddBoundary(int at)
        {
            int y = Math.DivRem(at, Width, out int x);
            if ((uint)(x - 1) < (uint)(Width - 2) && (uint)(y - 1) < (uint)(Height - 2))
            {
                int r0 = at - Width, r2 = at + Width;
                MarkBoundaryCell(r0 - 1); MarkBoundaryCell(r0); MarkBoundaryCell(r0 + 1);
                MarkBoundaryCell(at - 1); MarkBoundaryCell(at); MarkBoundaryCell(at + 1);
                MarkBoundaryCell(r2 - 1); MarkBoundaryCell(r2); MarkBoundaryCell(r2 + 1);
                return;
            }
            for (int dy = -1; dy <= 1; dy++)
            {
                int ny = y + dy;
                if ((uint)ny >= (uint)Height) continue;
                int row = ny * Width;
                for (int dx = -1; dx <= 1; dx++)
                {
                    int nx = x + dx;
                    if ((uint)nx < (uint)Width) MarkBoundaryCell(row + nx);
                }
            }
        }

        public bool RefreshGates()
        {
            if (!gatesDirty) return false;
            gatesDirty = false;
            LightRevision++;
            AirRevision++;
            GateAirRevision++;
            if (hasPendingGateBounds)
            {
                LastGateChangeBounds = pendingGateBounds;
                hasPendingGateBounds = false;
            }
            boundaryCount = 0;
            bool closing = false;
            for (int i = 0; i < dirtyGateCount; i++)
            {
                int at = dirtyGateCells[i];
                int word = at >> 6;
                ulong mask = 1UL << at;
                listedBits[word] &= ~mask;
                if ((gateDirtyBits[word] & mask) == 0) continue;
                gateDirtyBits[word] &= ~mask;
                AddBoundary(at);
                closing |= (flags[at] & (Gate | GateOpen)) == Gate;
            }
            dirtyGateCount = 0;

            if (closing) InvalidatePaths();

            for (int i = 0; i < boundaryCount; i++)
            {
                int at = boundaryCells[i];
                int d = distance[at];
                if (d < Far && Passable(at, true)) PushUnique(at, d);
            }
            for (int i = 0; i < editedCount; i++) SeedNeighbors(editedPaths[i]);

            Flood(true, true);

            for (int i = 0; i < editedCount; i++)
            {
                int at = editedPaths[i];
                int before = previousDistance[at], after = distance[at];
                flags[at] &= unchecked((byte)~DistanceEdited);
                if (before == after) continue;
                int changed = (Attenuated(after) ? 1 : 0) - (Attenuated(before) ? 1 : 0);
                if (changed != 0) ChangeAttenuated(at, changed);
                MarkAir(at);
                if (DoorSeconds > 0) Hold(at, lut[before]);
                UpdateAirCellAndNeighbors(at, false);
                UpdateAirCellAndNeighbors(at, true);
                AirPathChanged?.Invoke(at);
            }
            for (int i = 0; i < boundaryCount; i++)
            {
                int at = boundaryCells[i];
                boundaryBits[at >> 6] &= ~(1UL << at);
            }
            boundaryCount = 0;
            editedCount = 0;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void RememberDistance(int at)
        {
            if ((flags[at] & DistanceEdited) != 0) return;
            flags[at] |= DistanceEdited;
            previousDistance[at] = distance[at];
            editedPaths[editedCount++] = at;
        }

        private void InvalidatePaths()
        {
            for (int i = 0; i < boundaryCount; i++)
            {
                int at = boundaryCells[i];
                int dist = distance[at];
                if (dist > 0 && dist < Far) PushUnique(at, dist);
            }
            int d = 1;
            while (true)
            {
                int w = d >> 6;
                ulong word = (w == 0 ? bucketBits0 : w == 1 ? bucketBits1 : w == 2 ? bucketBits2 : bucketBits3) & (~0UL << d);
                while (word == 0)
                {
                    if (++w >= 4) return;
                    word = w == 0 ? bucketBits0 : w == 1 ? bucketBits1 : w == 2 ? bucketBits2 : bucketBits3;
                }
                d = (w << 6) + BitOperations.TrailingZeroCount(word);
                if (d >= Far) return;
                switch (w)
                {
                    case 0: bucketBits0 &= ~(1UL << d); break;
                    case 1: bucketBits1 &= ~(1UL << d); break;
                    case 2: bucketBits2 &= ~(1UL << d); break;
                    default: bucketBits3 &= ~(1UL << d); break;
                }

                int count = bucketCount[d];
                int page = head[d];
                int sOrtho = d + Orthogonal, sDiag = d + Diagonal;
                for (int k = 0; k < count; k++)
                {
                    int offset = k & (PageSize-1);
                    if (k != 0 && offset == 0) page = NextPage(page);
                    int at = pages[page+offset];
                    queuedBits[at >> 6] &= ~(1UL << at);
                    if (distance[at] != d || HasShortestPredecessor(at, d)) continue;
                    RememberDistance(at);
                    distance[at] = Far;
                    int y = Math.DivRem(at, Width, out int x);
                    if ((uint)(x - 1) < (uint)(Width - 2) && (uint)(y - 1) < (uint)(Height - 2))
                    {
                        if (sOrtho < Far)
                        {
                            if (distance[at - 1] == sOrtho) PushUnique(at - 1, sOrtho);
                            if (distance[at + 1] == sOrtho) PushUnique(at + 1, sOrtho);
                            if (distance[at - Width] == sOrtho) PushUnique(at - Width, sOrtho);
                            if (distance[at + Width] == sOrtho) PushUnique(at + Width, sOrtho);
                        }
                        if (sDiag < Far)
                        {
                            int r0 = at - Width, r2 = at + Width;
                            if (distance[r0 - 1] == sDiag) PushUnique(r0 - 1, sDiag);
                            if (distance[r0 + 1] == sDiag) PushUnique(r0 + 1, sDiag);
                            if (distance[r2 - 1] == sDiag) PushUnique(r2 - 1, sDiag);
                            if (distance[r2 + 1] == sDiag) PushUnique(r2 + 1, sDiag);
                        }
                    }
                    else
                    {
                        for (int dy = -1; dy <= 1; dy++)
                        {
                            int ny = y + dy;
                            if ((uint)ny >= (uint)Height) continue;
                            int row = ny * Width;
                            for (int dx = -1; dx <= 1; dx++)
                            {
                                if (dx == 0 && dy == 0) continue;
                                int nx = x + dx;
                                if ((uint)nx >= (uint)Width) continue;
                                int n = row + nx;
                                int successor = (dx != 0 && dy != 0) ? sDiag : sOrtho;
                                if (successor < Far && distance[n] == successor) PushUnique(n, successor);
                            }
                        }
                    }
                }
                NextPage(page);
                bucketCount[d++] = 0;
            }
        }

        private void SeedNeighbors(int at)
        {
            int y = Math.DivRem(at, Width, out int x);
            if ((uint)(x - 1) < (uint)(Width - 2) && (uint)(y - 1) < (uint)(Height - 2))
            {
                int r0 = at - Width, r2 = at + Width;
                SeedCell(r0 - 1); SeedCell(r0); SeedCell(r0 + 1);
                SeedCell(at - 1); SeedCell(at + 1);
                SeedCell(r2 - 1); SeedCell(r2); SeedCell(r2 + 1);
                return;
            }
            for (int dy = -1; dy <= 1; dy++)
            {
                int ny = y + dy;
                if ((uint)ny >= (uint)Height) continue;
                int row = ny * Width;
                for (int dx = -1; dx <= 1; dx++)
                {
                    if (dx == 0 && dy == 0) continue;
                    int nx = x + dx;
                    if ((uint)nx < (uint)Width) SeedCell(row + nx);
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void SeedCell(int n)
        {
            int d = distance[n];
            if (d < Far && Passable(n, true)) PushUnique(n, d);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool Attenuated(int d) => d > 0 && d < Far;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ChangeAttenuated(int at, int delta)
        {
            int y = Math.DivRem(at, Width, out int x);
            attenuatedTiles[(y / AirTileCells) * airTilesWide + x / AirTileCells] += delta;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void MarkAir(int at)
        {
            int y = Math.DivRem(at, Width, out int x);
            int ty0 = Math.Max(0, y - 1) / AirTileCells, ty1 = Math.Min(Height - 1, y + 1) / AirTileCells;
            int tx0 = Math.Max(0, x - 1) / AirTileCells, tx1 = Math.Min(Width - 1, x + 1) / AirTileCells;
            for (int tileY = ty0; tileY <= ty1; tileY++)
            {
                int row = tileY * airTilesWide;
                for (int tileX = tx0; tileX <= tx1; tileX++)
                    airTiles[row + tileX] = AirRevision;
            }
        }

        internal bool AirChanged(uint since, in WeatherRect area)
        {
            if (since < airReset) return true;
            if (since == AirRevision) return false;
            bool attenuationChanged = attenuationRevision > since;
            int border = attenuationChanged ? 2 : 1;
            int x0 = Math.Max(0, (int)MathF.Floor((area.Left - Origin.X) * invCell) - border);
            int y0 = Math.Max(0, (int)MathF.Floor((area.Bottom - Origin.Y) * invCell) - border);
            int x1 = Math.Min(Width - 1, (int)MathF.Floor((area.Right - Origin.X) * invCell) + border);
            int y1 = Math.Min(Height - 1, (int)MathF.Floor((area.Top - Origin.Y) * invCell) + border);
            if (x0 > x1 || y0 > y1) return false;
            int tx0 = x0 / AirTileCells, tx1 = x1 / AirTileCells;
            for (int y = y0 / AirTileCells, ty1 = y1 / AirTileCells; y <= ty1; y++)
            {
                int row = y * airTilesWide;
                for (int x = tx0; x <= tx1; x++)
                {
                    int idx = row + x;
                    if (airTiles[idx] > since || (attenuationChanged && attenuatedTiles[idx] != 0)) return true;
                }
            }
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private ref int FadeSlot(int at) => ref fadeSlots[fadePages[at >> 6] + (at & 63)];

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool TryFade(int at, out int slot)
        {
            slot = FadeSlot(at)-1;
            return slot >= 0;
        }

        private void Hold(int at, float shown)
        {
            if ((flags[at] & Fading) != 0) return;
            fadeCell[fadeCount] = at;
            fadeValue[fadeCount] = shown;
            FadeSlot(at) = ++fadeCount;
            flags[at] |= Fading;
        }

        private void DropFades()
        {
            for (int i = 0; i < fadeCount; i++)
            {
                int at = fadeCell[i];
                flags[at] &= unchecked((byte)~Fading);
            }
            Array.Clear(fadeSlots);
            fadeCount = 0;
        }

        public bool Settle(float dt)
        {
            if (fadeCount == 0) return false;
            AirRevision++;
            float k = DoorSeconds > 0f ? 1f - MathF.Exp(-MathF.Max(0f, dt) / DoorSeconds) : 1f;
            for (int i = 0; i < fadeCount;)
            {
                int at = fadeCell[i];
                MarkAir(at);
                float target = lut[distance[at]];
                float v = fadeValue[i] + (target - fadeValue[i]) * k;
                if (MathF.Abs(target - v) > 1f / 512f)
                {
                    fadeValue[i++] = v;
                    UpdateAirCellAndNeighbors(at, true);
                    continue;
                }
                flags[at] &= unchecked((byte)~Fading);
                FadeSlot(at) = 0;
                UpdateAirCellAndNeighbors(at, true);
                int last = --fadeCount;
                if (i != last)
                {
                    int moved = fadeCell[last];
                    fadeCell[i] = moved;
                    fadeValue[i] = fadeValue[last];
                    FadeSlot(moved) = i+1;
                }
            }
            return fadeCount > 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private float ComputeCellLevel(int at, bool shown)
        {
            byte f = flags[at];
            if ((f & Solid) != 0 || (f & (Gate | GateOpen)) == Gate) return 0f;
            return shown && (f & Fading) != 0 && TryFade(at, out int slot) ? fadeValue[slot] : lut[distance[at]];
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private float ComputeCellAir(int at, bool shown)
        {
            byte f = flags[at];
            if ((f & Solid) == 0) return shown && (f & Fading) != 0 && TryFade(at, out int slot) ? fadeValue[slot] : lut[distance[at]];
            Math.DivRem(at, Width, out int x);
            float best = 0f;
            if (x > 0) best = MathF.Max(best, ComputeCellLevel(at - 1, shown));
            if (x + 1 < Width) best = MathF.Max(best, ComputeCellLevel(at + 1, shown));
            if (at >= Width) best = MathF.Max(best, ComputeCellLevel(at - Width, shown));
            if (at + Width < flags.Length) best = MathF.Max(best, ComputeCellLevel(at + Width, shown));
            return best;
        }

        private void UpdateAirCellAndNeighbors(int at, bool shown)
        {
            ushort[] dst = shown ? shownExposure : airExposure;
            dst[at] = QuantizeUnit(ComputeCellAir(at, shown));
            Math.DivRem(at, Width, out int x);
            if (x > 0 && (flags[at - 1] & Solid) != 0) dst[at - 1] = QuantizeUnit(ComputeCellAir(at - 1, shown));
            if (x + 1 < Width && (flags[at + 1] & Solid) != 0) dst[at + 1] = QuantizeUnit(ComputeCellAir(at + 1, shown));
            if (at >= Width && (flags[at - Width] & Solid) != 0) dst[at - Width] = QuantizeUnit(ComputeCellAir(at - Width, shown));
            if (at + Width < flags.Length && (flags[at + Width] & Solid) != 0) dst[at + Width] = QuantizeUnit(ComputeCellAir(at + Width, shown));
        }

        private void RebuildAirCache()
        {
            for (int y = 0; y < Height; y++)
            {
                int row = y * Width;
                for (int x = 0; x < Width; x++)
                    UpdateAirCacheCell(x, y, row + x);
            }
        }

        private void RebuildAttenuatedAirCache()
        {
            int tilesHigh = (Height + AirTileCells - 1) / AirTileCells;
            for (int ty = 0; ty < tilesHigh; ty++)
            {
                int tileRow = ty * airTilesWide;
                for (int tx = 0; tx < airTilesWide; tx++)
                {
                    if (attenuatedTiles[tileRow + tx] <= 0) continue;
                    int x0 = Math.Max(0, tx * AirTileCells - 1);
                    int x1 = Math.Min(Width - 1, (tx + 1) * AirTileCells);
                    int y0 = Math.Max(0, ty * AirTileCells - 1);
                    int y1 = Math.Min(Height - 1, (ty + 1) * AirTileCells);
                    for (int y = y0; y <= y1; y++)
                    {
                        int row = y * Width;
                        for (int x = x0; x <= x1; x++)
                            UpdateAirCacheCell(x, y, row + x);
                    }
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void UpdateAirCacheCell(int x, int y, int at)
        {
            byte f = flags[at];
            if ((f & Solid) == 0)
            {
                ushort baseQ = (f & (Gate | GateOpen)) == Gate ? (ushort)0 : lutQ[distance[at]];
                airExposure[at] = baseQ;
                shownExposure[at] = (f & Fading) != 0 && TryFade(at, out int slot) ? QuantizeUnit(fadeValue[slot]) : baseQ;
            }
            else
            {
                ushort bestAir = 0, bestShown = 0;
                if (x > 0) { AccumulateNeighborAir(at - 1, ref bestAir, ref bestShown); }
                if (x + 1 < Width) { AccumulateNeighborAir(at + 1, ref bestAir, ref bestShown); }
                if (y > 0) { AccumulateNeighborAir(at - Width, ref bestAir, ref bestShown); }
                if (y + 1 < Height) { AccumulateNeighborAir(at + Width, ref bestAir, ref bestShown); }
                airExposure[at] = bestAir;
                shownExposure[at] = bestShown;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void AccumulateNeighborAir(int at, ref ushort bestAir, ref ushort bestShown)
        {
            byte f = flags[at];
            if ((f & Solid) != 0 || (f & (Gate | GateOpen)) == Gate) return;
            ushort a = lutQ[distance[at]];
            if (a > bestAir) bestAir = a;
            ushort s = (f & Fading) != 0 && TryFade(at, out int slot) ? QuantizeUnit(fadeValue[slot]) : a;
            if (s > bestShown) bestShown = s;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Index(float x, float y)
        {
            int ix = (int)MathF.Floor((x - Origin.X) * invCell), iy = (int)MathF.Floor((y - Origin.Y) * invCell);
            return (uint)ix < (uint)Width && (uint)iy < (uint)Height ? iy * Width + ix : -1;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool IsSolid(int at) => at >= 0 && (flags[at] & Solid) != 0;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool IsInterior(int at) => at >= 0 && (flags[at] & (Solid | Hull | Exterior)) == Hull;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool OpenSky(int at) => at < 0 || (flags[at] & (Solid | Sky)) == Sky;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal int AirDistanceUnits(int at) => at < 0 || Wall(at) ? Far : distance[at];

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public float SkyDistance(int at)
        {
            int units = AirDistanceUnits(at);
            return units == Far ? float.PositiveInfinity : units * Cell * (1f / DistanceUnits);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public float Exposure(int at) => at < 0 || Wall(at) ? 0f : lut[distance[at]];

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public float ExposureShown(int at) => Level(at, true);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private float Level(int at, bool shown)
        {
            if (at < 0) return 0f;
            byte f = flags[at];
            if ((f & Solid) != 0 || (f & (Gate | GateOpen)) == Gate) return 0f;
            return shown && (f & Fading) != 0 && TryFade(at, out int slot) ? fadeValue[slot] : lut[distance[at]];
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public float AirExposure(int at) => (uint)at < (uint)airExposure.Length ? airExposure[at] * Inv65535 : 0f;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public float ExposureSmooth(float x, float y) => Smooth(x, y, false);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public float ExposureSmoothShown(float x, float y) => Smooth(x, y, true);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal float ShownAir(int x, int y) => (uint)x < (uint)Width && (uint)y < (uint)Height ? shownExposure[y * Width + x] * Inv65535 : 0f;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private float Smooth(float x, float y, bool shown)
        {
            float u = (x - Origin.X) * invCell, v = (y - Origin.Y) * invCell;
            int ix = (int)MathF.Floor(u), iy = (int)MathF.Floor(v);
            float fx = u - ix - .5f, fy = v - iy - .5f;
            float x0 = .5f * (.5f - fx) * (.5f - fx), x2 = .5f * (.5f + fx) * (.5f + fx), x1 = 1f - x0 - x2;
            float y0 = .5f * (.5f - fy) * (.5f - fy), y2 = .5f * (.5f + fy) * (.5f + fy), y1 = 1f - y0 - y2;
            ushort[] src = shown ? shownExposure : airExposure;
            if ((uint)(ix - 1) < (uint)(Width - 2) && (uint)(iy - 1) < (uint)(Height - 2))
            {
                int r1 = iy * Width + ix, r0 = r1 - Width, r2 = r1 + Width;
                return (x0 * (y0 * src[r0 - 1] + y1 * src[r1 - 1] + y2 * src[r2 - 1])
                      + x1 * (y0 * src[r0] + y1 * src[r1] + y2 * src[r2])
                      + x2 * (y0 * src[r0 + 1] + y1 * src[r1 + 1] + y2 * src[r2 + 1])) * Inv65535;
            }
            return (x0 * (y0 * SafeAir(src, ix - 1, iy - 1) + y1 * SafeAir(src, ix - 1, iy) + y2 * SafeAir(src, ix - 1, iy + 1))
                  + x1 * (y0 * SafeAir(src, ix, iy - 1) + y1 * SafeAir(src, ix, iy) + y2 * SafeAir(src, ix, iy + 1))
                  + x2 * (y0 * SafeAir(src, ix + 1, iy - 1) + y1 * SafeAir(src, ix + 1, iy) + y2 * SafeAir(src, ix + 1, iy + 1))) * Inv65535;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private float SafeAir(ushort[] src, int x, int y) => (uint)x < (uint)Width && (uint)y < (uint)Height ? src[y * Width + x] : 0f;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public float ExposureAt(float x, float y) => At(x, y, false);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public float ExposureShownAt(float x, float y) => At(x, y, true);

        public float LightExposure(int at) => (uint)at >= (uint)Cells ? 0f : (skyVisibility ??= new SkyVisibility(this)).Sample(at);
        public uint LightDirections(int at) => (uint)at >= (uint)Cells ? 0u : (skyVisibility ??= new SkyVisibility(this)).Mask(at);
        public uint LightDirectionsAt(float x, float y) => (skyVisibility ??= new SkyVisibility(this)).At(new Vec2(x, y));
        public float LightExposureAt(float x, float y) => BitOperations.PopCount(LightDirectionsAt(x, y)) * (1f / SkyVisibility.Directions);
        public void PrepareSkyLight(int x0, int y0, int width, int height) => (skyVisibility ??= new SkyVisibility(this)).Prepare(x0, y0, width, height);

        public void SkyLight(int x0, int y0, int width, int height, Span<float> output)
        {
            if (x0 < 0 || y0 < 0 || width < 0 || height < 0 || width > Width || height > Height
                || x0 > Width - width || y0 > Height - height || output.Length < checked(width * height))
                throw new ArgumentOutOfRangeException(nameof(output));
            PrepareSkyLight(x0, y0, width, height);
            SkyVisibility vis = skyVisibility;
            int index = 0;
            for (int y = y0, endY = y0 + height; y < endY; y++)
            {
                int row = y * Width;
                for (int x = x0, endX = x0 + width; x < endX; x++)
                    output[index++] = vis.Sample(row + x);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private float At(float x, float y, bool shown)
        {
            int ix = (int)MathF.Floor((x - Origin.X) * invCell), iy = (int)MathF.Floor((y - Origin.Y) * invCell);
            if ((uint)ix >= (uint)Width || (uint)iy >= (uint)Height) return 0f;
            int at = iy * Width + ix;
            if ((flags[at] & Solid) == 0) return Level(at, shown);
            float local = y - (Origin.Y + iy * Cell);
            CellSolid s = cellSolid[at];
            if (local > s.FillQ * cellOver65535) return iy + 1 < Height ? Level(at + Width, shown) : 1f;
            if (local < s.BaseQ * cellOver65535) return iy > 0 ? Level(at - Width, shown) : 0f;
            return 0f;
        }

        public float ExposureBox(float x, float y, float halfX, float halfY)
        {
            float ox = .5f * halfX, oy = .5f * halfY;
            return (At(x - ox, y - oy, false) + At(x + ox, y - oy, false) + At(x - ox, y + oy, false) + At(x + ox, y + oy, false)) * .25f;
        }

        public const int SkylineSamples = 121;
        public float Skyline(float x, float halfWidth)
        {
            Span<float> heights = stackalloc float[SkylineSamples];
            int count = 0, prevColumn = int.MinValue;
            float prevHeight = 0f;
            bool prevValid = false;
            float colStart = (x - halfWidth - Origin.X) * invCell;
            float colStep = (2f * halfWidth * (1f / (SkylineSamples - 1))) * invCell;
            for (int k = 0; k < SkylineSamples; k++)
            {
                int column = (int)MathF.Floor(colStart + colStep * k);
                if (column != prevColumn)
                {
                    prevColumn = column;
                    if ((uint)column < (uint)Width && topSurfaces[column] >= 0)
                    {
                        prevValid = true;
                        prevHeight = surfaceHeight[topSurfaces[column]];
                    }
                    else
                    {
                        prevValid = false;
                    }
                }
                if (prevValid) heights[count++] = prevHeight;
            }
            if (count == 0) return Origin.Y + Height * halfCell;
            heights.Slice(0, count).Sort();
            return heights[count >> 2];
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int SurfaceCell(int slot) => surfaces[slot];
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int HighestSurface(int cell) => cell >= 0 ? topSurfaces[cell % Width] : -1;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int SurfaceStart(int row) => surfaceRows[Math.Clamp(row, 0, Height)];

        public int SurfaceStart(int row, int column)
        {
            int lo = SurfaceStart(row), hi = SurfaceStart(row + 1), target = row * Width + column;
            while (lo < hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                if (surfaces[mid] < target) lo = mid + 1;
                else hi = mid;
            }
            return lo;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public float SurfaceY(int slot) => surfaceHeight[slot];
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public float Ceiling(int slot) => surfaceCeiling[slot];
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public float SolidBottom(int slot) => surfaceBottom[slot];
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int ColumnStart(int column) => columnStarts[column];
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int ColumnSlot(int index) => columnSlots[index];

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vec2 CellCenter(int cell)
        {
            int y = Math.DivRem(cell, Width, out int x);
            return new Vec2(Origin.X + x * Cell + halfCell, Origin.Y + y * Cell + halfCell);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vec2 Position(int cell)
        {
            int y = Math.DivRem(cell, Width, out int x);
            return new Vec2(Origin.X + x * Cell + halfCell, Origin.Y + y * Cell);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int SurfaceSlot(int cell) => (uint)cell < (uint)surfaceSlots.Length ? surfaceSlots[cell] : -1;

        public int Ground(float x, float y, int maximumSteps = 16)
        {
            int ix = (int)MathF.Floor((x - Origin.X) * invCell), iy = (int)MathF.Floor((y - Origin.Y) * invCell);
            if ((uint)ix >= (uint)Width || (uint)iy >= (uint)Height || maximumSteps <= 0) return -1;
            int at = iy * Width + ix;
            int lo = columnStarts[ix], hi = columnStarts[ix + 1], first = lo;
            while (lo < hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                if (surfaces[columnSlots[mid]] <= at) lo = mid + 1;
                else hi = mid;
            }
            if (lo == first) return -1;
            int slot = columnSlots[lo - 1];
            return (long)(at - surfaces[slot]) < (long)maximumSteps * Width ? slot : -1;
        }

        public float SolidTop(int cell)
        {
            Math.DivRem(cell, Width, out int x);
            int lo = columnStarts[x], hi = columnStarts[x + 1], end = hi;
            while (lo < hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                if (surfaces[columnSlots[mid]] <= cell) lo = mid + 1;
                else hi = mid;
            }
            return lo < end ? surfaceHeight[columnSlots[lo]] : Origin.Y + Height * Cell;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool SegmentClear(Vec2 a, Vec2 b) => Geometry.SegmentClear(a, b);
    }
}
