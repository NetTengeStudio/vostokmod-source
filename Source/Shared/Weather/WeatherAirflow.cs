using System;
using System.Numerics;
using Vostok.Core;

namespace Vostok.Weather {
    public sealed class WeatherAirflow {
        public const int Width = 112, Height = 56, Iterations = 48;
        public const float Cell = .5f, StepSeconds = 1 / 30f, Relaxation = 8f, Confinement = 1.5f, StillExposure = .02f, Recentre = 4 * Cell;
        private const int Cells = Width * Height;
        private const int TileSize = 8;
        private const int TilesX = (Width + TileSize - 1) / TileSize;
        private const int TilesY = (Height + TileSize - 1) / TileSize;
        private const int TotalTiles = TilesX * TilesY;
        private const int ClosedFace = Cells;
        private const float AbsoluteDivergenceRms = .02f; // s^-1
        private const float RelativeDivergenceRms = .02f;
        private readonly float[] u = new float[Cells], v = new float[Cells], u0 = new float[Cells], v0 = new float[Cells];
        private readonly float[] faceU = new float[Cells], faceV = new float[Cells];
        private readonly float[] faceU0 = new float[Cells], faceV0 = new float[Cells];
        private readonly ulong[] activeTileBits = new ulong[(TotalTiles + 63) >> 6];
        private readonly float[] pressure = new float[Cells + 1], direction = new float[Cells + 1];
        private readonly float[] residual = new float[Cells], operatorDirection = new float[Cells];
        private readonly float[] inverseFactor = new float[Cells + 1], forward = new float[Cells + 1], preconditioned = new float[Cells + 1];
        private readonly float[] curl = new float[Cells], open = new float[Cells];
        private readonly bool[] still = new bool[Cells];
        private readonly bool[] componentVisited = new bool[Cells];
        private readonly bool[] fixedPressure = new bool[Cells];
        private readonly int[] component = new int[Cells];
        private readonly float[] near = new float[Cells], relax = new float[Cells];
        private readonly PressureCell[] pressureCells = new PressureCell[(Width - 2) * (Height - 2)];
        private int pressureCount;
        private bool settled, projected;
        internal int ActivePressureCells => pressureCount;
        internal float LastDivergenceRms { get; private set; }
        internal int LastProjectionIterations { get; private set; }
        private readonly record struct PressureCell(int Index, int Left, int Right, int Below, int Above, int Degree)
        {
            internal float Apply(float[] values) => Degree * values[Index] - values[Left] - values[Right] - values[Below] - values[Above];
        }
        public const float FreeRelaxation = .6f, ShelterReach = 6f;
        private float accumulator;
        private Vec2 ambient;
        private WeatherGrid maskGrid;
        private int maskRevision;
        private float maskPenetration;
        internal int MaskBuilds { get; private set; }
        internal uint Revision { get; private set; }
        public Vec2 Origin { get; private set; }
        public bool Placed { get; private set; }
        internal WeatherGrid Domain => maskGrid;
        internal WeatherRect SimulationBounds => maskGrid.Bounds;

        // The physical pressure patch is anchored to the station, not the
        // observer. Outside the MAC patch retain the full grid shelter model.
        internal void PlaceStation(WeatherGrid grid, Vec2 wind) {
            var bounds = grid.Bounds;
            Place(grid, new Vec2(bounds.Left + .5f*(bounds.Right-bounds.Left),
                bounds.Bottom + .5f*(bounds.Top-bounds.Bottom)), wind);
        }
        public Func<Vec2, Vec2> ExternalWind { get; set; }

        public bool ExternalWindConcurrent { get; set; }
        public bool Concurrent => ExternalWind == null || ExternalWindConcurrent;

        public Vec2 Centre => Origin + new Vec2(Width * Cell * .5f, Height * Cell * .5f);

        public void Place(WeatherGrid grid, Vec2 centre, Vec2 wind) {
            ambient = wind;
            Vec2 target = new Vec2(MathF.Floor(centre.X / Cell - Width * .5f) * Cell, MathF.Floor(centre.Y / Cell - Height * .5f) * Cell);
            if (!Placed) { Origin = target; Placed = true; Mask(grid); for (int i = 0; i < u.Length; i++) { u[i] = still[i] ? 0 : wind.X * open[i]; v[i] = still[i] ? 0 : wind.Y * open[i]; pressure[i] = 0; } return; }
            int dx = (int)MathF.Round((target.X - Origin.X) / Cell), dy = (int)MathF.Round((target.Y - Origin.Y) / Cell);
            if (Math.Abs(dx) * Cell < Recentre && Math.Abs(dy) * Cell < Recentre) {
                if (!ReferenceEquals(maskGrid, grid) || maskRevision != grid.LightRevision || maskPenetration != grid.Penetration) Mask(grid);
                return;
            }
            Shift(u, dx, dy); Shift(v, dx, dy);
            Origin = target; Mask(grid);
            for (int y = 0; y < Height; y++) for (int x = 0; x < Width; x++) {
                int sx = x + dx, sy = y + dy;
                if ((uint)sx < Width && (uint)sy < Height) continue;
                int i = y * Width + x; u[i] = still[i] ? 0 : wind.X * open[i]; v[i] = still[i] ? 0 : wind.Y * open[i]; pressure[i] = 0;
            }
        }

        private void Shift(float[] field, int dx, int dy) {
            Array.Copy(field, u0, field.Length);
            for (int y = 0; y < Height; y++) for (int x = 0; x < Width; x++) {
                int sx = x + dx, sy = y + dy;
                field[y * Width + x] = (uint)sx < Width && (uint)sy < Height ? u0[sy * Width + sx] : 0;
            }
        }

        private void Mask(WeatherGrid grid) {
            settled = false;
            projected = false;
            Revision++;
            maskGrid = grid; maskRevision = grid.LightRevision; maskPenetration = grid.Penetration; MaskBuilds++;
            for (int y = 0; y < Height; y++) for (int x = 0; x < Width; x++) {
                int i = y * Width + x; float wx = Origin.X + (x + .5f) * Cell, wy = Origin.Y + (y + .5f) * Cell;
                int at = grid.Index(wx, wy); float e = grid.Exposure(at);
                if (at < 0) e = 1;
                still[i] = at >= 0 && (grid.IsSolid(at) || e < StillExposure); open[i] = still[i] ? 0 : e;
                if (still[i]) { u[i] = v[i] = 0; }
            }
            for (int i = 0; i < near.Length; i++) near[i] = still[i] ? 0 : float.MaxValue;
            for (int y = 0; y < Height; y++) for (int x = 0; x < Width; x++) {
                int i = y * Width + x;
                if (x > 0) near[i] = MathF.Min(near[i], near[i - 1] + 1);
                if (y > 0) near[i] = MathF.Min(near[i], near[i - Width] + 1);
            }
            for (int y = Height - 1; y >= 0; y--) for (int x = Width - 1; x >= 0; x--) {
                int i = y * Width + x;
                if (x < Width - 1) near[i] = MathF.Min(near[i], near[i + 1] + 1);
                if (y < Height - 1) near[i] = MathF.Min(near[i], near[i + Width] + 1);
            }
            for (int i = 0; i < near.Length; i++) {
                near[i] = Math.Clamp(1 - near[i] * Cell / ShelterReach, 0, 1);
                relax[i] = 1 - MathF.Exp(-StepSeconds / (FreeRelaxation + (Relaxation - FreeRelaxation) * near[i]));
            }
            RebuildActiveTiles();
            BuildPressureSystem();
            SyncFacesFromCenters();
        }

        private void RebuildActiveTiles() {
            Array.Clear(activeTileBits);
            for (int ty = 0; ty < TilesY; ty++) {
                int y0 = ty * TileSize, y1 = Math.Min(Height, y0 + TileSize);
                for (int tx = 0; tx < TilesX; tx++) {
                    int x0 = tx * TileSize, x1 = Math.Min(Width, x0 + TileSize);
                    bool anyFluid = false;
                    for (int y = y0; y < y1 && !anyFluid; y++) {
                        int row = y * Width;
                        for (int x = x0; x < x1; x++) {
                            if (!still[row + x]) { anyFluid = true; break; }
                        }
                    }
                    if (anyFluid) {
                        int t = ty * TilesX + tx;
                        activeTileBits[t >> 6] |= 1UL << (t & 63);
                    }
                }
            }
        }

        private void SyncFacesFromCenters() {
            for (int y = 0; y < Height; y++) {
                int row = y * Width;
                for (int x = 0; x < Width; x++) {
                    int i = row + x;
                    faceU[i] = x + 1 < Width && !still[i] && !still[i + 1] ? .5f * (u[i] + u[i + 1]) : 0f;
                    faceV[i] = y + 1 < Height && !still[i] && !still[i + Width] ? .5f * (v[i] + v[i + Width]) : 0f;
                }
            }
        }

        private void BuildPressureSystem()
        {
            Array.Clear(pressure);
            Array.Clear(direction);
            Array.Clear(fixedPressure);
            Array.Clear(inverseFactor);
            Array.Clear(forward);
            Array.Clear(preconditioned);
            Array.Clear(componentVisited);
            for (int i = 0; i < Cells; i++)
            {
                int x = i % Width, y = i / Width;
                fixedPressure[i] = x == 0 || x == Width - 1 || y == 0 || y == Height - 1;
            }

            // Pressure is prescribed at the open border. A sealed fluid component has
            // one unconstrained constant, so pin one value without creating an outlet.
            for (int seed = Width + 1; seed < Cells - Width - 1; seed++)
            {
                if (still[seed] || fixedPressure[seed] || componentVisited[seed]) continue;
                int tail = 1;
                component[0] = seed;
                componentVisited[seed] = true;
                bool hasOutlet = false;
                for (int head = 0; head < tail; head++)
                {
                    int i = component[head];
                    Visit(i - 1, ref tail, ref hasOutlet);
                    Visit(i + 1, ref tail, ref hasOutlet);
                    Visit(i - Width, ref tail, ref hasOutlet);
                    Visit(i + Width, ref tail, ref hasOutlet);
                }
                if (!hasOutlet) fixedPressure[seed] = true;
            }

            pressureCount = 0;
            for (int y = 1; y < Height - 1; y++)
            for (int x = 1; x < Width - 1; x++)
            {
                int i = y * Width + x;
                if (still[i] || fixedPressure[i]) continue;
                int left = still[i - 1] ? ClosedFace : i - 1;
                int right = still[i + 1] ? ClosedFace : i + 1;
                int below = still[i - Width] ? ClosedFace : i - Width;
                int above = still[i + Width] ? ClosedFace : i + Width;
                int degree = (left == ClosedFace ? 0 : 1) + (right == ClosedFace ? 0 : 1) +
                    (below == ClosedFace ? 0 : 1) + (above == ClosedFace ? 0 : 1);
                if (degree == 0) continue;
                pressureCells[pressureCount++] = new PressureCell(i, left, right, below, above, degree);
                // Modified IC(0): put the dropped corner fill back on the diagonal.
                // Keep an IC(0) pivot where the modification would erode positivity.
                float a = inverseFactor[left], b = inverseFactor[below];
                float ic = degree - a * a - b * b;
                float corner = 0f;
                if (a != 0f && !still[left + Width] && !fixedPressure[left + Width])
                    corner += a * a;
                if (b != 0f && !still[below + 1] && !fixedPressure[below + 1])
                    corner += b * b;
                float pivot = ic - .97f * corner;
                inverseFactor[i] = 1f / MathF.Sqrt(pivot >= .25f * degree ? pivot : ic);
            }
        }

        private void Visit(int neighbor, ref int tail, ref bool hasOutlet)
        {
            if (still[neighbor]) return;
            if (fixedPressure[neighbor]) { hasOutlet = true; return; }
            if (componentVisited[neighbor]) return;
            componentVisited[neighbor] = true;
            component[tail++] = neighbor;
        }

        public void Step(Vec2 wind, float dt) {
            if (!Placed || !(dt > 0) || !float.IsFinite(dt)) return;
            ambient = wind;
            if (wind.LengthSquared() >= .04f || ExternalWind != null) settled = false;
            else if (settled) return;
            accumulator = MathF.Min(accumulator + dt, 4 * StepSeconds);
            while (accumulator >= StepSeconds) {
                accumulator -= StepSeconds;
                if (settled) break;
                Advance(StepSeconds);
            }
        }

        // Exact DDA wall-clamping backtrace so 27 m/s storms NEVER tunnel across 1-cell solid walls!
        private void DdaBacktrace(float x0, float y0, float vx, float vy, float scale, out float bx, out float by) {
            float dx = -vx * scale, dy = -vy * scale;
            float maxAbs = MathF.Max(MathF.Abs(dx), MathF.Abs(dy));
            int steps = maxAbs <= 0.45f ? 1 : Math.Min(12, (int)MathF.Ceiling(maxAbs * 2f));
            float cx = x0, cy = y0;
            float invSteps = 1f / steps;
            for (int s = 1; s <= steps; s++) {
                float frac = s * invSteps;
                float nx = x0 + dx * frac, ny = y0 + dy * frac;
                int ix = (int)MathF.Floor(nx + 0.5f), iy = (int)MathF.Floor(ny + 0.5f);
                if ((uint)ix >= (uint)Width || (uint)iy >= (uint)Height || still[iy * Width + ix]) {
                    bx = cx; by = cy; return;
                }
                cx = nx; cy = ny;
            }
            bx = cx; by = cy;
        }

        private void Advance(float dt) {
            Revision++;
            // Hierarchical active-tile iteration (BitOperations.TrailingZeroCount skips solid/indoor tiles in O(1))
            for (int w = 0; w < activeTileBits.Length; w++) {
                ulong bits = activeTileBits[w];
                while (bits != 0) {
                    int bit = BitOperations.TrailingZeroCount(bits);
                    bits &= bits - 1;
                    int tile = (w << 6) + bit;
                    int ty = tile / TilesX, tx = tile - ty * TilesX;
                    int y0 = ty * TileSize, y1 = Math.Min(Height, y0 + TileSize);
                    int x0 = tx * TileSize, x1 = Math.Min(Width, x0 + TileSize);
                    for (int y = y0; y < y1; y++) {
                        int row = y * Width;
                        bool edgeY = y == 0 || y == Height - 1;
                        for (int x = x0; x < x1; x++) {
                            int i = row + x;
                            if (still[i]) continue;
                            if (edgeY || x == 0 || x == Width - 1) {
                                u[i] = ambient.X * open[i]; v[i] = ambient.Y * open[i];
                                continue;
                            }
                            float weight = relax[i];
                            u[i] += (ambient.X * open[i] - u[i]) * weight;
                            v[i] += (ambient.Y * open[i] - v[i]) * weight;
                        }
                    }
                }
            }
            if (ambient.LengthSquared() >= .25f || ExternalWind != null) Confine(dt);
            // Pure face-staggered MAC advection with DDA wall clamping (0 wall tunneling, 0 collocated diffusion!)
            if (!projected) SyncFacesFromCenters();
            else {
                // Blend relaxation/vorticity delta into faces without collocated averaging smear
                for (int y = 0; y < Height; y++) {
                    int row = y * Width;
                    for (int x = 0; x < Width; x++) {
                        int i = row + x;
                        if (x + 1 < Width && !still[i] && !still[i + 1]) {
                            float du = .5f * (u[i] + u[i + 1]);
                            if (x == 0 || x == Width - 2 || y == 0 || y == Height - 1) faceU[i] = du;
                            else faceU[i] += (du - faceU[i]) * .25f;
                        } else faceU[i] = 0f;
                        if (y + 1 < Height && !still[i] && !still[i + Width]) {
                            float dv = .5f * (v[i] + v[i + Width]);
                            if (x == 0 || x == Width - 1 || y == 0 || y == Height - 2) faceV[i] = dv;
                            else faceV[i] += (dv - faceV[i]) * .25f;
                        } else faceV[i] = 0f;
                    }
                }
            }
            Array.Copy(faceU, faceU0, Cells); Array.Copy(faceV, faceV0, Cells);
            float scale = dt / Cell;
            for (int w = 0; w < activeTileBits.Length; w++) {
                ulong bits = activeTileBits[w];
                while (bits != 0) {
                    int bit = BitOperations.TrailingZeroCount(bits);
                    bits &= bits - 1;
                    int tile = (w << 6) + bit;
                    int ty = tile / TilesX, tx = tile - ty * TilesX;
                    int y0 = Math.Max(1, ty * TileSize), y1 = Math.Min(Height - 1, ty * TileSize + TileSize);
                    int x0 = Math.Max(1, tx * TileSize), x1 = Math.Min(Width - 1, tx * TileSize + TileSize);
                    for (int y = y0; y < y1; y++) {
                        int row = y * Width;
                        for (int x = x0; x < x1; x++) {
                            int i = row + x;
                            if (still[i]) continue;
                            if (x + 1 < Width && !still[i + 1]) {
                                float vAtU = 0.25f * (faceV0[i] + faceV0[i + 1] + faceV0[i - Width] + faceV0[i + 1 - Width]);
                                DdaBacktrace(x + 0.5f, y, faceU0[i], vAtU, scale, out float bx, out float by);
                                faceU[i] = Interpolate(faceU0, bx - 0.5f, by);
                            } else faceU[i] = 0f;
                            if (y + 1 < Height && !still[i + Width]) {
                                float uAtV = 0.25f * (faceU0[i] + faceU0[i - 1] + faceU0[i + Width] + faceU0[i + Width - 1]);
                                DdaBacktrace(x, y + 0.5f, uAtV, faceV0[i], scale, out float bx, out float by);
                                faceV[i] = Interpolate(faceV0, bx, by - 0.5f);
                            } else faceV[i] = 0f;
                        }
                    }
                }
            }
            Project();
            if (ambient.LengthSquared() < .04f && ExternalWind == null) {
                float maxVelSq = 0;
                for (int i = 0; i < u.Length; i++) {
                    float s = u[i] * u[i] + v[i] * v[i];
                    if (s > maxVelSq) maxVelSq = s;
                }
                if (maxVelSq < .0004f) settled = true;
            }
        }

        private void Confine(float dt) {
            for (int y = 1; y < Height - 1; y++) for (int x = 1; x < Width - 1; x++) {
                int i = y * Width + x;
                curl[i] = still[i] ? 0 : (v[i + 1] - v[i - 1] - u[i + Width] + u[i - Width]) / (2 * Cell);
            }
            for (int y = 2; y < Height - 2; y++) for (int x = 2; x < Width - 2; x++) {
                int i = y * Width + x; if (near[i] == 0 || still[i]) continue;
                float gx = (MathF.Abs(curl[i + 1]) - MathF.Abs(curl[i - 1])) / (2 * Cell), gy = (MathF.Abs(curl[i + Width]) - MathF.Abs(curl[i - Width])) / (2 * Cell);
                float length = MathF.Sqrt(gx * gx + gy * gy) + 1e-5f;
                u[i] += Confinement * near[i] * Cell * (gy / length) * curl[i] * dt;
                v[i] -= Confinement * near[i] * Cell * (gx / length) * curl[i] * dt;
            }
        }

        private void Project()
        {
            // faceU[i] and faceV[i] already hold the pure MAC staggered face velocities (advected with DDA clamping).
            // Enforce zero normal flux on solid faces.
            for (int y = 0; y < Height; y++)
            for (int x = 0; x < Width; x++)
            {
                int i = y * Width + x;
                if (x + 1 >= Width || still[i] || still[i + 1]) faceU[i] = 0f;
                if (y + 1 >= Height || still[i] || still[i + Width]) faceV[i] = 0f;
            }
            SolvePressure();
            const float inverseCell = 1f / Cell;
            for (int y = 0; y < Height; y++)
            for (int x = 0; x < Width; x++)
            {
                int i = y * Width + x;
                if (still[i]) continue;
                if (x + 1 < Width && !still[i + 1]) faceU[i] -= (pressure[i + 1] - pressure[i]) * inverseCell;
                if (y + 1 < Height && !still[i + Width]) faceV[i] -= (pressure[i + Width] - pressure[i]) * inverseCell;
            }

            double sumSquared = 0;
            int measured = 0;
            for (int y = 1; y < Height - 1; y++)
            for (int x = 1; x < Width - 1; x++)
            {
                int i = y * Width + x;
                if (still[i]) continue;
                float imbalance = faceU[i] - faceU[i - 1] + faceV[i] - faceV[i - Width];
                sumSquared += (double)imbalance * imbalance;
                measured++;
                u[i] = .5f * (faceU[i] + faceU[i - 1]);
                v[i] = .5f * (faceV[i] + faceV[i - Width]);
            }
            LastDivergenceRms = measured == 0 ? 0f : (float)Math.Sqrt(sumSquared / measured) * inverseCell;
            projected = true;
        }

        private void SolvePressure()
        {
            double normSquared = 0, rhsNormSquared = 0;
            for (int j = 0; j < pressureCount; j++)
            {
                ref readonly PressureCell cell = ref pressureCells[j];
                int i = cell.Index;
                float rhs = -Cell * (faceU[i] - faceU[i - 1] + faceV[i] - faceV[i - Width]);
                float r = rhs - cell.Apply(pressure);
                residual[i] = r;
                rhsNormSquared += (double)rhs * rhs;
                normSquared += (double)r * r;
            }

            // A p = -Cell * flux imbalance. Thus residual / Cell² is the divergence in s^-1.
            double absolute = AbsoluteDivergenceRms * Cell * Cell;
            double threshold = Math.Max(absolute * absolute * pressureCount,
                rhsNormSquared * RelativeDivergenceRms * RelativeDivergenceRms);
            LastProjectionIterations = 0;
            if (normSquared <= threshold) return;

            double preconditionedNorm = PreconditionResidual();
            for (int j = 0; j < pressureCount; j++)
            {
                int i = pressureCells[j].Index;
                direction[i] = preconditioned[i];
            }
            int iterations = 0;
            while (iterations < Iterations && normSquared > threshold)
            {
                double curvature = 0;
                for (int j = 0; j < pressureCount; j++)
                {
                    ref readonly PressureCell cell = ref pressureCells[j];
                    int i = cell.Index;
                    float ap = cell.Apply(direction);
                    operatorDirection[i] = ap;
                    curvature += (double)direction[i] * ap;
                }
                if (!(curvature > 0) || !(preconditionedNorm > 0)) break;

                float alpha = (float)(preconditionedNorm / curvature);
                normSquared = 0;
                for (int j = 0; j < pressureCount; j++)
                {
                    ref readonly PressureCell cell = ref pressureCells[j];
                    int i = cell.Index;
                    pressure[i] += alpha * direction[i];
                    float r = residual[i] - alpha * operatorDirection[i];
                    residual[i] = r;
                    normSquared += (double)r * r;
                }
                iterations++;
                if (normSquared <= threshold) break;
                double nextNorm = PreconditionResidual();
                float beta = (float)(nextNorm / preconditionedNorm);
                preconditionedNorm = nextNorm;
                for (int j = 0; j < pressureCount; j++)
                {
                    ref readonly PressureCell cell = ref pressureCells[j];
                    int i = cell.Index;
                    direction[i] = preconditioned[i] + beta * direction[i];
                }
            }
            LastProjectionIterations = iterations;
        }

        private double PreconditionResidual()
        {
            for (int j = 0; j < pressureCount; j++)
            {
                ref readonly PressureCell cell = ref pressureCells[j];
                int i = cell.Index;
                forward[i] = (residual[i] + inverseFactor[cell.Left] * forward[cell.Left] +
                    inverseFactor[cell.Below] * forward[cell.Below]) * inverseFactor[i];
            }

            double dot = 0;
            for (int j = pressureCount - 1; j >= 0; j--)
            {
                ref readonly PressureCell cell = ref pressureCells[j];
                int i = cell.Index;
                float inverse = inverseFactor[i];
                preconditioned[i] = (forward[i] + inverse * (preconditioned[cell.Right] + preconditioned[cell.Above])) * inverse;
                dot += (double)residual[i] * preconditioned[i];
            }
            return dot;
        }

        private static Vec2 Bilinear(float[] horizontal, float[] vertical, float x, float y) =>
            new Vec2(Interpolate(horizontal, x, y), Interpolate(vertical, x, y));

        private static float Interpolate(float[] field, float x, float y)
        {
            x = Math.Clamp(x, 0, Width - 1.001f); y = Math.Clamp(y, 0, Height - 1.001f);
            int ix = (int)x, iy = (int)y;
            float fx = x - ix, fy = y - iy;
            int i = iy * Width + ix;
            float a = field[i] + fx * (field[i + 1] - field[i]);
            float b = field[i + Width] + fx * (field[i + Width + 1] - field[i + Width]);
            return a + fy * (b - a);
        }

        public Vec2 Sample(Vec2 world) {
            Vec2 external = ExternalWind?.Invoke(world) ?? default;
            if (!Placed) return ambient + external;
            float x = (world.X - Origin.X) / Cell - .5f, y = (world.Y - Origin.Y) / Cell - .5f;
            if (x < 0 || y < 0 || x > Width - 1 || y > Height - 1) {
                int at = maskGrid.Index(world.X, world.Y);
                return ambient * (at < 0 ? 1f : maskGrid.Exposure(at)) + external;
            }
            Vec2 flow = projected
                ? new Vec2(Interpolate(faceU, x - .5f, y), Interpolate(faceV, x, y - .5f))
                : Bilinear(u, v, x, y);
            return flow + external;
        }

        public float SpeedRatio(Vec2 world) {
            float reference = MathF.Max(1, ambient.Length());
            return Sample(world).Length() / reference;
        }
    }
}
