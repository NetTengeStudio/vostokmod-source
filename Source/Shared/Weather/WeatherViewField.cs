using System;
using Vostok.Core;
using Vostok.Weather.Snow;

namespace Vostok.Weather;

internal sealed class WeatherViewField
{
    internal const int MaximumSide = 512, GustStride = 4;
    internal const int MaximumGustSide = MaximumSide / GustStride + 1;
    private const int Border = 8, TilePixels = 16, MaxFacesPerColumn = 64;
    internal const float FineOpticalShare = .46f;
    private struct Column { internal int First, Count, FirstDrift, EndDrift; internal float Ceiling; internal ulong Stamp; }
    private struct Surface { internal int Id; internal float Floor, Top, Air; internal bool Active; }

    // Only the active Width x Height prefix is uploaded. None of these
    // allocations depends on camera angle, aspect, zoom or position.
    private const int Capacity = MaximumSide * MaximumSide;
    private readonly WeatherExposure exposureSampler = new(MaximumSide);
    private readonly Surface[] surfaces = new Surface[MaximumSide * MaxFacesPerColumn];
    private readonly Column[] columns = new Column[MaximumSide];
    private SnowField source;
    private SnowTopology topology;
    private WeatherGrid grid;
    private WeatherAirflow observedFlow;
    private WeatherGrid roomOwner;
    private uint roomReset;
    private byte[] roomFlags=Array.Empty<byte>();
    internal bool CurrentFor(WeatherGrid owner, WeatherAirflow flow) =>
        owner != null && flow != null && ReferenceEquals(grid,owner) && ReferenceEquals(observedFlow,flow) &&
        geometryRevision == grid.Geometry.Revision && exposureRevision == grid.AirRevision && Width > 0 && GustWidth > 0;
    private float texel;
    private readonly float[] exposure = new float[Capacity];
    private readonly uint[] rawPixels = new uint[Capacity];
    private readonly float[] driftScratch = new float[Capacity];
    private readonly float[] fineScratch = new float[Capacity];
    private readonly bool[] exposureColumns = new bool[MaximumSide];
    private uint geometryRevision, exposureRevision, flowRevision, airborneRevision, sourceRevision;
    private ulong surfaceStamp;
    private ulong uploadedRevision;
    private int dirtyLeft, dirtyTop, dirtyRight, dirtyBottom;
    private float wind = float.NaN;
    internal WeatherRect Bounds { get; private set; }
    internal WeatherRect GustBounds { get; private set; }
    internal int Width { get; private set; }
    internal int Height { get; private set; }
    internal int GustWidth { get; private set; }
    internal int GustHeight { get; private set; }
    internal uint[] Pixels { get; } = new uint[Capacity];
    internal float[] GustPixels { get; } = new float[MaximumGustSide * MaximumGustSide];
    internal ulong Revision { get; private set; }
    internal ulong GustRevision { get; private set; }
    internal long GroundBuilds { get; private set; }
    internal long ExposureBuilds { get; private set; }
    internal long ExposureSamples { get; private set; }
    internal long PixelsProcessed { get; private set; }
    internal long ColumnsProcessed { get; private set; }
    internal long GroundQueries { get; private set; }
    internal long GustSamples { get; private set; }

    internal void Prepare(SnowField snow, in WeatherRect view, int targetWidth, in WeatherState weather, WeatherAirflow air)
    {
        bool placed = Place(snow, view, targetWidth);
        bool terrainChanged = placed || geometryRevision != grid.Geometry.Revision;
        bool exposureChanged = terrainChanged || exposureRevision != grid.AirRevision;
        bool flowChanged = placed || !ReferenceEquals(observedFlow,air) || flowRevision != (air?.Revision ?? 0);
        ulong nextSurface = placed || terrainChanged || sourceRevision != snow.Revision ? snow.SurfaceStamp(Bounds.Left, Bounds.Right) : surfaceStamp;
        bool materialChanged = placed || surfaceStamp != nextSurface;
        bool airChanged = placed || airborneRevision != snow.AirRevision;
        bool windChanged = wind != weather.Wind.X;
        if (flowChanged) Gusts(air, placed);
        flowRevision = air?.Revision ?? 0; observedFlow = air;
        sourceRevision = snow.Revision;
        if (!(terrainChanged || exposureChanged || materialChanged || airChanged || windChanged)) return;
        if (placed || terrainChanged) Ground(snow);
        Array.Clear(exposureColumns);
        int dLeft = Width, dTop = Height, dRight = 0, dBottom = 0;
        if (placed) { dLeft = 0; dTop = 0; dRight = Width; dBottom = Height; }
        bool changed = placed || (wind < 0) != (weather.Wind.X < 0);
        if (exposureChanged)
        {
            PrepareRoomDomains();
            for (int y = 0; y < Height; y += TilePixels)
            {
                int bottom = Math.Min(Height, y + TilePixels);
                for (int x = 0; x < Width;)
                {
                    if (!terrainChanged && !ExposureTileChanged(x, y)) { x += TilePixels; continue; }
                    int end = Math.Min(Width, x + TilePixels);
                    while (end < Width && (terrainChanged || ExposureTileChanged(end, y))) end = Math.Min(Width, end + TilePixels);
                    if (RasterExposure(x, y, end, bottom))
                    {
                        changed = true;
                        if (x < dLeft) dLeft = x;
                        if (y < dTop) dTop = y;
                        if (end > dRight) dRight = end;
                        if (bottom > dBottom) dBottom = bottom;
                    }
                    x = end;
                }
            }
            exposureRevision = grid.AirRevision; ExposureBuilds++;
        }
        float saltation = SnowPhysics.SaltationTop(weather.Wind.X), rouse = SnowPhysics.RouseNumber(weather.Wind.X);
        float fineRouse = rouse * (SnowPhysics.FineSettling / SnowPhysics.GrainSettling);
        float reach = snow.MaximumDepth + 4 + grid.Cell;
        float gridBottom = grid.Origin.Y, gridTop = gridBottom + grid.Height * grid.Cell;
        Span<Surface> observed = surfaces;
        for (int x = 0; x < Width; x++)
        {
            ref Column column = ref columns[x];
            float wx = Bounds.Left + (x + .5f) * texel;
            ulong stamp = materialChanged || terrainChanged ? snow.SurfaceStamp(wx - texel, wx + texel) : column.Stamp;
            bool surfaceChanged = terrainChanged || stamp != column.Stamp;
            bool driftChanged = surfaceChanged || windChanged || exposureColumns[x];
            if (surfaceChanged || airChanged)
            {
                for (int i = column.First, end = i + column.Count; i < end; i++)
                {
                    ref Surface sample = ref observed[i];
                    if (surfaceChanged) { sample.Active = snow.Supported(sample.Id); sample.Top = sample.Active ? snow.TopAt(sample.Id, wx, includePrediction: true) : 0; }
                    float fraction = sample.Active ? snow.AirborneFraction(sample.Id) : 0;
                    if (sample.Air != fraction) { sample.Air = fraction; driftChanged = true; }
                }
            }
            column.Stamp = stamp;
            if (!driftChanged) continue;
            int first = Height, endDrift = 0, last = column.First + column.Count;
            float higher = column.Ceiling;
            for (int i = column.First; i < last; i++)
            {
                ref readonly Surface sample = ref observed[i];
                if (!sample.Active) continue;
                float bottom = MathF.Max(sample.Top, MathF.Max(gridBottom, sample.Floor - grid.Cell));
                float top = MathF.Min(higher, MathF.Min(gridTop, sample.Floor + reach - grid.Cell));
                higher = MathF.Min(higher, sample.Floor - grid.Cell);
                if (sample.Air < 1f / 255 || !(top >= bottom)) continue;
                float fade = saltation * (MathF.Exp(MathF.Log(sample.Air * 255) / rouse) - 1);
                float fine = sample.Air * (FineOpticalShare * 255f);
                if (fine > 1f) fade = MathF.Max(fade, MathF.Min(SnowPhysics.SuspensionCeiling,
                    saltation * (MathF.Exp(MathF.Log(fine) / fineRouse) - 1f)));
                top = MathF.Min(top, sample.Top + fade);
                if (top < bottom) continue;
                first = Math.Min(first, Math.Max(0, (int)MathF.Floor((Bounds.Top - top) / texel) - 1));
                endDrift = Math.Max(endDrift, Math.Min(Height, (int)MathF.Ceiling((Bounds.Top - bottom) / texel) + 1));
            }
            int from = Math.Min(first, column.FirstDrift), to = Math.Max(endDrift, column.EndDrift);
            column.FirstDrift = first; column.EndDrift = endDrift;
            if (from >= to) continue;
            ColumnsProcessed++; PixelsProcessed += to - from;
            int current = column.First;
            for (int y = from, at = from * Width + x; y < to; y++, at += Width)
            {
                float wy = Bounds.Top - (y + .5f) * texel;
                while (current < last && (!observed[current].Active || observed[current].Floor > wy + grid.Cell)) current++;
                uint pixel = rawPixels[at], e = pixel & 255, drift = 0, fine = 0;
                if (y >= first && y < endDrift && e > 0 && current < last && wy <= column.Ceiling && observed[current].Floor >= wy + grid.Cell - reach && wy >= gridBottom && wy < gridTop)
                {
                    ref readonly Surface sample = ref observed[current];
                    float height = wy - sample.Top;
                    if (sample.Air >= 1f / 255 && height >= 0f)
                    {
                        float relative = 1f + height / saltation;
                        drift = Byte(sample.Air * MathF.Pow(relative, -rouse));
                        if (height < SnowPhysics.SuspensionCeiling)
                        {
                            float t = height / SnowPhysics.SuspensionCeiling;
                            float ceiling = 1f - t * t * (3f - 2f * t);
                            fine = Byte(sample.Air * FineOpticalShare * ceiling * MathF.Pow(relative, -fineRouse));
                        }
                    }
                }
                uint next = e | fine << 8 | drift << 16;
                if (pixel != next)
                {
                    rawPixels[at] = next;
                    changed = true;
                    if (x < dLeft) dLeft = x;
                    if (y < dTop) dTop = y;
                    if (x + 1 > dRight) dRight = x + 1;
                    if (y + 1 > dBottom) dBottom = y + 1;
                }
            }
        }
        if (changed)
        {
            if (windChanged) { dLeft = 0; dTop = 0; dRight = Width; dBottom = Height; }
            if (dLeft < dRight && dTop < dBottom) DiffuseDrift(weather.Wind.X, dLeft, dTop, dRight, dBottom);
            Revision++;
        }
        geometryRevision = grid.Geometry.Revision;
        surfaceStamp = nextSurface; airborneRevision = snow.AirRevision; wind = weather.Wind.X;
    }

    private void DiffuseDrift(float windX, int left, int top, int right, int bottom)
    {
        int w = Width, h = Height, n = w * h;
        if (w < 3 || h < 3 || n == 0) return;
        int sx0 = Math.Max(0, left - 3), sx1 = Math.Min(w, right + 3);
        int sy0 = Math.Max(0, top - 3), sy1 = Math.Min(h, bottom + 3);
        int ox0 = Math.Max(0, left - 2), ox1 = Math.Min(w, right + 2);
        int oy0 = Math.Max(0, top - 2), oy1 = Math.Min(h, bottom + 2);
        int dir = windX >= 0f ? 1 : -1;
        const float wUp = .34f, wSelf = .46f, wDown = .20f;
        for (int y = sy0; y < sy1; y++)
        {
            int row = y * w;
            for (int x = sx0; x < sx1; x++)
            {
                int at = row + x;
                uint p = rawPixels[at];
                if ((p & 255u) == 0u) { driftScratch[at] = 0f; fineScratch[at] = 0f; continue; }
                int xl = Math.Clamp(x - dir, 0, w - 1), xr = Math.Clamp(x + dir, 0, w - 1);
                uint pl = rawPixels[row + xl], pr = rawPixels[row + xr];
                float el = (pl & 255u) * (1f / 255f), es = (p & 255u) * (1f / 255f), er = (pr & 255u) * (1f / 255f);
                float nl = wUp * el, ns = wSelf * es, nr = wDown * er;
                float norm = nl + ns + nr;
                if (norm <= 1e-4f) { driftScratch[at] = 0f; fineScratch[at] = 0f; continue; }
                float inv = 1f / norm;
                fineScratch[at] = (((pl >> 8) & 255u) * nl + ((p >> 8) & 255u) * ns + ((pr >> 8) & 255u) * nr) * inv;
                driftScratch[at] = (((pl >> 16) & 255u) * nl + ((p >> 16) & 255u) * ns + ((pr >> 16) & 255u) * nr) * inv;
            }
        }
        for (int y = oy0; y < oy1; y++)
        {
            int row = y * w, upRow = Math.Max(0, y - 1) * w, dnRow = Math.Min(h - 1, y + 1) * w;
            for (int x = ox0; x < ox1; x++)
            {
                int at = row + x;
                uint raw = rawPixels[at], e = raw & 255u;
                uint next;
                if (e == 0u) next = 0u;
                else
                {
                    int xl = Math.Max(0, x - 1), xr = Math.Min(w - 1, x + 1);
                    float f = fineScratch[at] * .44f + (fineScratch[row + xl] + fineScratch[row + xr]) * .16f + (fineScratch[upRow + x] + fineScratch[dnRow + x]) * .12f;
                    float d = driftScratch[at] * .44f + (driftScratch[row + xl] + driftScratch[row + xr]) * .16f + (driftScratch[upRow + x] + driftScratch[dnRow + x]) * .12f;
                    next = e | ((uint)Math.Clamp((int)(f + .5f), 0, 255) << 8) | ((uint)Math.Clamp((int)(d + .5f), 0, 255) << 16);
                }
                if (Pixels[at] != next) { Pixels[at] = next; Dirty(x, y); }
            }
        }
    }

    private bool ExposureTileChanged(int x, int y)
    {
        var area = new WeatherRect(Bounds.Left + x * texel, Bounds.Top - (y + TilePixels) * texel,
            Bounds.Left + (x + TilePixels) * texel, Bounds.Top - y * texel);
        return grid.AirChanged(exposureRevision, area);
    }

    // Room membership is authored/closed-door topology, not a changing density value.
    // Cache the potentially large sealed-hull walk per actual grid generation, rather than
    // repeating it for each dirty optical tile. Portal OPEN state is refreshed separately.
    private void PrepareRoomDomains()
    {
        var rooms=grid.SnowHulls;
        bool layout=!ReferenceEquals(roomOwner,grid) || roomReset!=grid.AirResetRevision || roomFlags.Length<rooms.Length;
        if (roomFlags.Length<rooms.Length) Array.Resize(ref roomFlags,Math.Max(rooms.Length,2*roomFlags.Length));
        for (int i=0;i<rooms.Length;i++) {
            bool enclosed=layout?grid.HasRoomAir(rooms[i]):(roomFlags[i]&1)!=0;
            roomFlags[i]=(byte)(enclosed?(grid.HasOpenPortal(rooms[i])?3:1):0);
        }
        roomOwner=grid; roomReset=grid.AirResetRevision;
    }

    private bool RasterExposure(int left, int top, int right, int bottom)
    {
        exposureSampler.Rasterize(grid, Bounds, Width, Height, exposure, left, top, right, bottom);
        int count = (right - left) * (bottom - top);
        // A padded scan range selects WORK, not a physical opaque area. Classify each
        // actual centre against the authored room in metres. In particular do not zero
        // an exterior ring of texels when the room happens to share a discretized cell.
        var rooms=grid.SnowHulls;
        for(int roomIndex=0;roomIndex<rooms.Length;roomIndex++)
        {
            if ((roomFlags[roomIndex]&1)==0) continue;
            ref readonly var room=ref rooms[roomIndex];
            float reach = grid.Cell * 1.5f;
            var span = new WeatherRect(room.Left-reach,room.Bottom-reach,room.Right+reach,room.Top+reach);
            if (!span.Overlaps(Bounds)) continue;
            // Small exterior pressure hulls can be an open porch, not a meteorological barrier.
            // HasRoomAir is the sealed-door topology classification, not the current fog intensity.
            bool aperture = (roomFlags[roomIndex]&2)!=0;
            int x0=Math.Max(left,(int)MathF.Floor((span.Left-Bounds.Left)/texel));
            int x1=Math.Min(right,(int)MathF.Ceiling((span.Right-Bounds.Left)/texel));
            int y0=Math.Max(top,(int)MathF.Floor((Bounds.Top-span.Top)/texel));
            int y1=Math.Min(bottom,(int)MathF.Ceiling((Bounds.Top-span.Bottom)/texel));
            for (int y=y0; y<y1; y++)
            for (int x=x0; x<x1; x++)
            {
                int i=y*Width+x;
                if (exposure[i]<0) continue; // An overlapping sealed room cannot be reopened.
                var p=new Vec2(Bounds.Left+(x+.5f)*texel,Bounds.Top-(y+.5f)*texel);
                bool inside=room.Contains(p.X,p.Y);
                if (inside) {
                    int pCell=grid.Index(p.X,p.Y);
                    if (pCell>=0 && grid.OpenSky(pCell)) continue;
                }
                if (inside && !aperture) { exposure[i]=-1; continue; }
                if (!inside || MathF.Min(MathF.Min(p.X-room.Left,room.Right-p.X),
                    MathF.Min(p.Y-room.Bottom,room.Top-p.Y))<reach)
                    exposure[i]=ReconstructOpen(grid,p,room,inside);
            }
        }
        ExposureSamples += count; PixelsProcessed += count;
        bool changed = false;
        for (int y = top; y < bottom; y++)
            for (int x = left, at = y * Width + left; x < right; x++, at++)
            {
                // The smoothing kernel borrows air from both sides of cells.
                // A shutter/gate is an impermeable boundary, not a fog pixel.
                float wx = Bounds.Left + (x + .5f) * texel, wy = Bounds.Top - (y + .5f) * texel;
                int cell = grid.Index(wx, wy);
                // This atlas describes the authored air volume, not weather on
                // neighbouring maps. Guard texels outside its grid are neutral.
                float open=exposure[at];
                if (cell<0 || open<0 || !grid.Bounds.Contains(wx,wy)) open=0;
                else if (grid.Wall(cell)) {
                    var p=new Vec2(wx,wy);
                    // A wall cell can also contain exterior space on its other side.
                    open=grid.SegmentClear(p,p)?ReconstructOpen(grid,p,default,false):0;
                }
                uint pixel = rawPixels[at], next = (pixel & ~255u) | Byte(open);
                if (pixel == next) continue;
                rawPixels[at] = next; changed = true;
                if (((pixel & 255) == 0) != ((next & 255) == 0)) exposureColumns[x] = true;
            }
        return changed;
    }

    // Side-constrained, normalized bilinear reconstruction of continuous meteorological
    // exposure. No min with the centre cell's magnitude: a shallow ramp remains continuous.
    // Impenetrability is a separate geometric/topological test. No solver state is modified.
    internal static float ReconstructOpen(WeatherGrid grid,Vec2 p,in WeatherRect room,bool inside)
    {
        float gx=(p.X-grid.Origin.X)/grid.Cell-.5f,gy=(p.Y-grid.Origin.Y)/grid.Cell-.5f;
        int x0=(int)MathF.Floor(gx),y0=(int)MathF.Floor(gy);
        float fx=gx-x0,fy=gy-y0,total=0,value=0;
        bool hasRoom=room.Left<room.Right && room.Bottom<room.Top;
        for(int j=0;j<2;j++) for(int i=0;i<2;i++)
        {
            int x=x0+i,y=y0+j;
            if ((uint)x>=(uint)grid.Width || (uint)y>=(uint)grid.Height) continue;
            int at=y*grid.Width+x;
            var sample=new Vec2(grid.Origin.X+(x+.5f)*grid.Cell,grid.Origin.Y+(y+.5f)*grid.Cell);
            if (grid.Wall(at) || (hasRoom && room.Contains(sample.X,sample.Y)!=inside) || !grid.SegmentClear(p,sample)) continue;
            float w=(i==0?1-fx:fx)*(j==0?1-fy:fy);
            total+=w; value+=w*grid.ExposureShown(at);
        }
        if (total>1e-6f) return value/total;
        // A narrow bevel can occupy both nearest COARSE cells even though the optical
        // point is outside its true polygon. Search ONE extra ring for the nearest certified
        // same-side sample with a clear physical segment. With no certificate, remain dry.
        float best=6.26f*grid.Cell*grid.Cell, nearest=0;
        for(int j=-1;j<=2;j++) for(int i=-1;i<=2;i++)
        {
            if ((uint)i<2 && (uint)j<2) continue;
            int x=x0+i,y=y0+j;
            if ((uint)x>=(uint)grid.Width || (uint)y>=(uint)grid.Height) continue;
            int at=y*grid.Width+x;
            var sample=new Vec2(grid.Origin.X+(x+.5f)*grid.Cell,grid.Origin.Y+(y+.5f)*grid.Cell);
            float dx=sample.X-p.X,dy=sample.Y-p.Y,d2=dx*dx+dy*dy;
            if (d2>=best || grid.Wall(at) || (hasRoom && room.Contains(sample.X,sample.Y)!=inside) ||
                !grid.SegmentClear(p,sample)) continue;
            best=d2; nearest=grid.ExposureShown(at);
        }
        return nearest;
    }

    private bool Place(SnowField snow, in WeatherRect view, int targetWidth)
    {
        float width = view.Right - view.Left, height = view.Top - view.Bottom;
        if (!(width > 0 && height > 0) || !float.IsFinite(width + height) || targetWidth <= 0) throw new ArgumentOutOfRangeException(nameof(view));
        bool sameGrid = ReferenceEquals(source, snow) && ReferenceEquals(topology, snow.Topology) && ReferenceEquals(grid, snow.Grid);
        float nextTexel = OpticalTexel(snow.Grid.Cell, width, height, targetWidth, sameGrid ? texel : 0);
        if (sameGrid && texel == nextTexel &&
            view.Left >= Bounds.Left + texel * 2 && view.Right <= Bounds.Right - texel * 2 &&
            view.Bottom >= Bounds.Bottom + texel * 2 && view.Top <= Bounds.Top - texel * 2) return false;
        texel = nextTexel; source = snow; topology = snow.Topology; grid = snow.Grid;
        int firstX = checked((int)MathF.Floor(view.Left / texel)) - Border;
        int firstY = checked((int)MathF.Floor(view.Bottom / texel)) - Border;
        Width = Align(checked((int)MathF.Ceiling(view.Right / texel)) + Border - firstX);
        Height = Align(checked((int)MathF.Ceiling(view.Top / texel)) + Border - firstY);
        Bounds = new WeatherRect(firstX * texel, firstY * texel, (firstX + Width) * texel, (firstY + Height) * texel);
        int count = checked(Width * Height);
        Array.Clear(Pixels, 0, count); Array.Clear(rawPixels, 0, count);
        for (int i = 0; i < Width; i++) { columns[i].FirstDrift = Height; columns[i].EndDrift = 0; }
        dirtyLeft = dirtyTop = 0; dirtyRight = Width; dirtyBottom = Height;
        return true;
    }

    // Fixed world lattice with a dead band when zoom or dynamic resolution
    // hovers near a power of two. This is presentation only, never snow mass.
    internal static float OpticalTexel(float cell, float width, float height, int targetWidth, float previous)
    {
        float axis = MathF.Max(width, height);
        float desired = MathF.Max(.5f * cell, MathF.Max(width / targetWidth,
            axis / (MaximumSide - 2 * Border - 2)));
        float step = previous > 0 && desired >= .45f * previous && desired <= 1.12f * previous
            ? previous : cell * MathF.Pow(2, MathF.Ceiling(MathF.Log2(desired / cell)));
        while (MathF.Ceiling(axis / step) + 2 * Border + 2 > MaximumSide) step *= 2;
        return step;
    }

    private void Dirty(int x, int y)
    {
        dirtyLeft = Math.Min(dirtyLeft, x); dirtyTop = Math.Min(dirtyTop, y);
        dirtyRight = Math.Max(dirtyRight, x + 1); dirtyBottom = Math.Max(dirtyBottom, y + 1);
    }

    internal bool DirtyRegion(ulong since, out int left, out int top, out int width, out int height)
    {
        left = dirtyLeft; top = dirtyTop; width = dirtyRight - dirtyLeft; height = dirtyBottom - dirtyTop;
        return since >= uploadedRevision && width > 0 && height > 0;
    }

    internal void Uploaded()
    {
        uploadedRevision = Revision;
        dirtyLeft = Width; dirtyTop = Height; dirtyRight = dirtyBottom = 0;
    }

    private static int Align(int count) => Math.Clamp((count + 15) / 16 * 16, 16, MaximumSide);
    private static uint Byte(float value) => (uint)Math.Clamp((int)(value * 255), 0, 255);

    private void Ground(SnowField snow)
    {
        float reach = snow.MaximumDepth + 4 + grid.Cell;
        Span<int> hits = stackalloc int[MaxFacesPerColumn];
        for (int x = 0; x < Width; x++)
        {
            ref Column column = ref columns[x];
            column.First = x * MaxFacesPerColumn;
            column.Count = 0;
            float wx = Bounds.Left + (x + .5f) * texel;
            int highest = grid.HighestSurface(grid.Index(wx, (grid.Bounds.Bottom + grid.Bounds.Top) * .5f));
            int chainCount = snow.Topology.QueryChainsX(wx - 0.08f, wx + 0.08f, hits);
            for (int i = 0; i < chainCount; i++)
            {
                ref readonly SnowChain ch = ref snow.Topology.Chains[hits[i]];
                if (wx < ch.Bounds.Left - 0.04f || wx > ch.Bounds.Right + 0.04f) continue;
                int local = snow.Topology.BinarySearchChainX(in ch, wx);
                int id = ch.NodeStart + local;
                ref readonly SnowTopologyNode ground = ref snow.Topology.Nodes[id];
                GroundQueries++;
                if (wx < ground.LeftX - 0.04f || wx > ground.RightX + 0.04f) continue;
                float floor = ground.GroundAt(wx);
                if (floor > Bounds.Top + grid.Cell || floor < Bounds.Bottom + grid.Cell - reach) continue;
                // Stable insertion by height, preserving QueryChainsX tie order.
                int k = column.First + column.Count++;
                while (k > column.First && surfaces[k - 1].Floor < floor)
                {
                    surfaces[k] = surfaces[k - 1];
                    k--;
                }
                surfaces[k] = new Surface { Id = id, Floor = floor };
            }
            column.Ceiling = highest < 0 ? float.NegativeInfinity : grid.SurfaceY(highest) + reach;
        }
        GroundBuilds++;
    }

    private void Gusts(WeatherAirflow air, bool placed)
    {
        GustWidth = (Width + GustStride - 1) / GustStride + 1;
        GustHeight = (Height + GustStride - 1) / GustStride + 1;
        int count = GustWidth * GustHeight;
        float spacing = texel * GustStride, left = Bounds.Left + texel * .5f - spacing * .5f, top = Bounds.Top - texel * .5f + spacing * .5f;
        GustBounds = new WeatherRect(left, top - GustHeight * spacing, left + GustWidth * spacing, top);
        bool changed = placed;
        for (int y = 0; y < GustHeight; y++) for (int x = 0; x < GustWidth; x++)
        {
            var world = new Vec2(Bounds.Left + (x * GustStride + .5f) * texel, Bounds.Top - (y * GustStride + .5f) * texel);
            float value = air == null ? .5f : Math.Clamp(air.SpeedRatio(world) * .5f, 0, 1);
            int at = y * GustWidth + x;
            if (value != GustPixels[at]) { GustPixels[at] = value; changed = true; }
        }
        GustSamples += count;
        if (changed) GustRevision++;
    }
}
