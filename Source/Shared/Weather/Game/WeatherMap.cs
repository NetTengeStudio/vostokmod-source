using System;
using System.Collections.Generic;
using Barotrauma;
using Voronoi2;
using FarseerPhysics;
using FarseerPhysics.Dynamics;
using FarseerPhysics.Collision.Shapes;
using Vostok.Core;
using Vector2 = Microsoft.Xna.Framework.Vector2;

namespace Vostok.Weather {
    internal static class WeatherMap {
        internal static bool IsDirty { get; private set; }
        internal static bool RebuildDue => IsDirty;
        internal static uint Revision { get; private set; }
        internal static ulong Fingerprint { get; private set; }
        private static Vector2 anchor;

        private static float translationClearance;
        private static bool TracksStation => translationClearance > 0 || SnowRuntime.Topology?.StationOnly == true;
        internal static Vector2 Frame { get; private set; }
        internal static Vector2 FrameVelocity => TracksStation && Submarine.MainSub is { } station ? station.Velocity : Vector2.Zero;
        internal static Vec2 FrameMetres => new Vec2(Frame.X, Frame.Y) / WeatherService.UnitsPerMetre;
        internal static Vec2 Local(Vector2 world) => new Vec2(world.X - Frame.X, world.Y - Frame.Y) / WeatherService.UnitsPerMetre;
        internal static Vector2 World(Vec2 point) => new Vector2(point.X, point.Y) * WeatherService.UnitsPerMetre + Frame;
#if CLIENT
        internal static Vector2 DrawFrame => TracksStation && Submarine.MainSub is { } station
            ? Frame + (station.DrawPosition - station.Position) : Frame;
        internal static Microsoft.Xna.Framework.Matrix DrawTransform(Microsoft.Xna.Framework.Matrix world) =>
            Microsoft.Xna.Framework.Matrix.CreateTranslation(DrawFrame.X, -DrawFrame.Y, 0) * world;
#endif
        internal static void CheckMoved() {
            if (Submarine.MainSub is { } station) {
                Vector2 position = station.Position, travel = position - anchor;
                if (TracksStation && position != Frame) {
                    Vec2 delta = Local(position);
                    if (WeatherService.Authority) SnowRuntime.Field?.TranslateAir(-delta);
                    Frame = position;
                }
                if (translationClearance > 0 ? MathF.Max(MathF.Abs(travel.X), MathF.Abs(travel.Y)) >= translationClearance
                    : travel.LengthSquared() > 100 * 100) IsDirty = true;
            }
            foreach (Gap gap in gates) if (gap.Removed || gap.ConnectedDoor == null) { IsDirty = true; break; }
        }
        internal static void Dirty() { if (WeatherService.Active) IsDirty = true; }
        private static readonly List<Gap> gates = new List<Gap>();
        private static readonly Dictionary<VoronoiCell, ulong> terrainSnowIds = new();
        private static readonly List<byte> gateStates = new List<byte>();
        private static readonly List<float> gateOpenFractions = new List<float>();
        private static readonly List<bool> gateHorizontals = new List<bool>();
        private static readonly List<int> pendingGates = new List<int>();
        internal static void Reset() { IsDirty = true; Revision = 0; Fingerprint = 0; Frame = anchor = default; translationClearance = 0; gates.Clear(); gateStates.Clear(); gateOpenFractions.Clear(); gateHorizontals.Clear(); pendingGates.Clear(); terrainSnowIds.Clear(); }
        private static bool GateOpen(Gap gap) => gap.Open > .1f;
        private static bool GateFlipped(Gap gap) => gap.ConnectedDoor.IsHorizontal ? gap.ConnectedDoor.Item.FlippedX : gap.ConnectedDoor.Item.FlippedY;
        private static float GateOpenFraction(Gap gap) => gap.ConnectedDoor.IsBroken ? 1f :
            Math.Clamp(gap.ConnectedDoor.OpenState, 0f, 1f);
        private static bool SupportsSnow(Gap gap) => GateOpenFraction(gap) < 1f;
        private static byte GateState(Gap gap) => (byte)((GateOpen(gap) ? 1 : 0) | (SupportsSnow(gap) ? 2 : 0));
        internal static WeatherRect Rect(Microsoft.Xna.Framework.Rectangle r) => Rect(r, -Frame);
        private static WeatherRect Rect(Microsoft.Xna.Framework.Rectangle r, Vector2 offset) =>
            new WeatherRect((r.X + offset.X) / 100f, (r.Y - r.Height + offset.Y) / 100f, (r.X + r.Width + offset.X) / 100f, (r.Y + offset.Y) / 100f);
        private static Vec2[] outline = new Vec2[32];
        private static bool Physical(Body body) => body.Enabled && (body.CollisionCategories & (Physics.CollisionWall | Physics.CollisionPlatform | Physics.CollisionStairs)) != 0;
        private static void WallGeometry(Structure wall, WeatherGrid grid, Vector2 frame, ref float clearance, ref float left, ref float right, ref float bottom, ref float top) {
            if (wall.Bodies == null) return;
            Vector2 offset = (wall.Submarine?.Position ?? Vector2.Zero) - frame;
            for (int b = 0; b < wall.Bodies.Count; b++) {
                Body body = wall.Bodies[b]; if (!Physical(body)) continue;
                for (int f = 0; f < body.FixtureList.Count; f++) {
                    Fixture fixture = body.FixtureList[f];
                    if (fixture.IsSensor || fixture.Shape is not PolygonShape polygon || polygon.Vertices.Count < 3) continue;
                    int count = polygon.Vertices.Count; if (outline.Length < count) outline = new Vec2[count * 2];
                    float minX = float.PositiveInfinity, maxX = float.NegativeInfinity, minY = float.PositiveInfinity, maxY = float.NegativeInfinity;
                    for (int i = 0; i < count; i++) {
                        Microsoft.Xna.Framework.Vector2 p = (ConvertUnits.ToDisplayUnits(body.GetWorldPoint(polygon.Vertices[i])) + offset) / WeatherService.UnitsPerMetre;
                        outline[i] = new Vec2(p.X, p.Y);
                        minX = MathF.Min(minX, p.X); maxX = MathF.Max(maxX, p.X); minY = MathF.Min(minY, p.Y); maxY = MathF.Max(maxY, p.Y);
                    }
                    left = MathF.Min(left, minX); right = MathF.Max(right, maxX); bottom = MathF.Min(bottom, minY); top = MathF.Max(top, maxY);
                    if (grid != null) {
                        var bounds = new WeatherRect(minX, minY, maxX, maxY);
                        bool station = wall.Submarine == Submarine.MainSub;
                        if (!station) clearance = MathF.Min(clearance, wall.Submarine != null ? 0 : Separation(bounds, grid.Bounds));
                        if (bounds.Overlaps(grid.Bounds))
                        {
                            int shape = grid.Geometry.Count;
                            string kind = wall.Prefab.Identifier.Value;
                            bool isTransparent = kind.Contains("window", StringComparison.OrdinalIgnoreCase) ||
                                kind.Contains("glass", StringComparison.OrdinalIgnoreCase) ||
                                kind.Contains("catwalk", StringComparison.OrdinalIgnoreCase) ||
                                kind.Contains("grate", StringComparison.OrdinalIgnoreCase) ||
                                kind.Contains("ladder", StringComparison.OrdinalIgnoreCase);
                            // Any opaque solid wall/deck/roof (horizontal, vertical, or angled) blocks sky & sun
                            // even when map authors cleared CastShadow for vanilla performance.
                            bool opaqueWall = wall.StairDirection == Direction.None && !wall.IsPlatform &&
                                (body.CollisionCategories & Physics.CollisionWall) != 0 && !isTransparent;
                            grid.PaintConvex(outline.AsSpan(0, count), wall.CastShadow || opaqueWall, true,
                                WallSnowId(wall, b, f), true, station ? -wall.ID : wall.ID);
                            grid.Geometry.MarkSnowFoundation(shape, kind);
                            if (wall.IsPlatform || (body.CollisionCategories & Physics.CollisionPlatform) != 0 ||
                                kind.Contains("catwalk", StringComparison.OrdinalIgnoreCase) ||
                                kind.Contains("grate", StringComparison.OrdinalIgnoreCase) ||
                                kind.Contains("ladder", StringComparison.OrdinalIgnoreCase))
                                grid.Geometry.MarkSnowPlatform(shape);
                            if (wall.StairDirection != Direction.None) grid.Geometry.MarkSnowStairs(shape);
                        }
                    }
                }
            }
        }
        private static ulong WallSnowId(Structure wall, int body, int fixture) =>
            (ulong)wall.ID << 32 | (ulong)(uint)body << 16 | (uint)fixture | 1UL << 63;

        private static ulong GateSnowId(Gap gap) => ((ulong)gap.ID << 32) | (1UL << 62);

        // These are the same source IDs painted into WeatherGeometry, not
        // spatial guesses. Native terrain may share a body; the fixture's cell
        // identifies the actual polygon, not the last cell attached to the body.
        internal static bool SnowBedId(Fixture fixture, out ulong id) {
            id = 0;
            if (fixture?.Body is not { } body) return false;
            if (fixture.UserData is VoronoiCell cell) return terrainSnowIds.TryGetValue(cell, out id);
            object owner = body.UserData is PhysicsBody physics ? physics.UserData : body.UserData;
            if (owner is Structure wall && wall.Bodies is { } bodies) {
                int b = bodies.IndexOf(body);
                if (b < 0) return false;
                for (int f = 0; f < body.FixtureList.Count; ++f)
                    if (ReferenceEquals(body.FixtureList[f], fixture)) { id = WallSnowId(wall, b, f); return true; }
            }
            else if (owner is Item item) {
                foreach (Gap gap in gates)
                    if (ReferenceEquals(gap.ConnectedDoor?.Item, item)) { id = GateSnowId(gap); return true; }
            }
            return false;
        }

        private static float Separation(in WeatherRect a, in WeatherRect b) =>
            MathF.Max(0, MathF.Max(MathF.Max(a.Left - b.Right, b.Left - a.Right), MathF.Max(a.Bottom - b.Top, b.Bottom - a.Top)));

        private static void PaintTerrain(WeatherGrid grid, Vector2 frame, ref float clearance, in WeatherRect stationBounds, float structureTop) {
            terrainSnowIds.Clear();
            if (Level.Loaded == null) return;
            WeatherRect zone = grid.Bounds;
            // Barotrauma's procedural underwater levels wrap custom surface maps in cavernous ceiling rock walls
            // extending hundreds of metres overhead. Exclude overhead cavern ceilings and procedural cave rocks
            // intersecting large open-air surface stations so they never black out Antarctic skylight or spawn phantom roof snow.
            bool surfaceStation = (stationBounds.Right - stationBounds.Left) >= 120f;
            float maxTerrainTop = MathF.Min(zone.Top, (float.IsFinite(structureTop) ? structureTop : stationBounds.Top) + 2f);
            int owner = 65536;
            foreach (VoronoiCell cell in Level.Loaded.GetAllCells()) {
                owner++;
                if (cell.CellType != CellType.Solid || cell.BodyVertices.Count < 3) continue;
                int n = cell.BodyVertices.Count; if (outline.Length < n) outline = new Vec2[n * 2];
                float left = float.PositiveInfinity, right = float.NegativeInfinity, bottom = float.PositiveInfinity, top = float.NegativeInfinity;
                for (int i = 0; i < n; i++) {
                    Vector2 v = (cell.BodyVertices[i] + (cell.Translation - frame)) / WeatherService.UnitsPerMetre;
                    outline[i] = new Vec2(v.X, v.Y);
                    left = MathF.Min(left, v.X); right = MathF.Max(right, v.X); bottom = MathF.Min(bottom, v.Y); top = MathF.Max(top, v.Y);
                }
                if (top > maxTerrainTop) continue;
                var bounds = new WeatherRect(left, bottom, right, top);
                if (surfaceStation && bounds.Overlaps(stationBounds)) continue;
                float gap = Separation(bounds, zone);
                clearance = MathF.Min(clearance, gap);
                if (gap > 0) continue;
                terrainSnowIds[cell] = (uint)owner;
                grid.PaintConvex(new ReadOnlySpan<Vec2>(outline, 0, n), snowSurfaceId: (uint)owner, snowOwner: owner);
            }
        }
        internal static void Rebuild() {
            if (!WeatherService.Active || Submarine.MainSub == null) return;
            WeatherConfig config = WeatherService.Config;
            Vector2 position = Submarine.MainSub.Position;
            Vec2 rebase = Revision == 0 ? default : -Local(position);
            float clearance = float.PositiveInfinity;
            float left = float.PositiveInfinity, right = float.NegativeInfinity, bottom = float.PositiveInfinity, top = float.NegativeInfinity;
            foreach (Structure wall in Structure.WallList) {
                if (wall.Removed || !wall.HasBody || wall.Submarine != Submarine.MainSub) continue;
                WallGeometry(wall, null, position, ref clearance, ref left, ref right, ref bottom, ref top);
            }
            float structureTop = top;
            foreach (Hull hull in Hull.HullList) {
                if (hull.Removed || hull.Submarine != Submarine.MainSub) continue;
                WeatherRect r = Rect(hull.Rect, Vector2.Zero); left = MathF.Min(left, r.Left); right = MathF.Max(right, r.Right); bottom = MathF.Min(bottom, r.Bottom); top = MathF.Max(top, r.Top);
            }
            if (!float.IsFinite(left)) throw new InvalidOperationException("Vostok has no station geometry");
            var stationBounds = new WeatherRect(left, bottom, right, top);
            float margin = config.MarginMetres;
            var grid = new WeatherGrid(new WeatherRect(left - margin, bottom - margin, right + margin, top + margin), WeatherGrid.FitCell(new WeatherRect(left - margin, bottom - margin, right + margin, top + margin), config.CellMetres, config.MaximumCells), config.MaximumCells) { DoorSeconds = WeatherGrid.DoorTravelSeconds };
            foreach (Hull hull in Hull.HullList) if (!hull.Removed && hull.Submarine == Submarine.MainSub) grid.Paint(Rect(hull.Rect, Vector2.Zero), false, true);
            foreach (Structure wall in Structure.WallList) {
                if (wall.Removed || !wall.HasBody || (wall.Submarine != null && wall.Submarine != Submarine.MainSub)) continue;
                WallGeometry(wall, grid, position, ref clearance, ref left, ref right, ref bottom, ref top);
            }
            PaintTerrain(grid, position, ref clearance, in stationBounds, structureTop);
            gates.Clear(); gateStates.Clear(); gateOpenFractions.Clear(); gateHorizontals.Clear(); pendingGates.Clear();
            foreach (Gap gap in Gap.GapList) {
                if (gap.Removed || gap.Submarine != Submarine.MainSub || gap.ConnectedDoor == null) continue;
                WeatherRect bounds = Rect(gap.Rect, Vector2.Zero);
                grid.AddGate(bounds, GateSnowId(gap), -(65536 + gap.ID));
                byte state = GateState(gap);
                float openFrac = GateOpenFraction(gap);
                bool isHorizontal = gap.ConnectedDoor.IsHorizontal;
                gates.Add(gap); gateStates.Add(state); gateOpenFractions.Add(openFrac); gateHorizontals.Add(isHorizontal);
            }
            // Build the same resting layout for the server and late joiners, regardless of door prediction.
            for (int id = 0; id < gates.Count; id++)
                grid.SetGate(id, 0f, true, gateHorizontals[id], GateFlipped(gates[id]));
            grid.Seal(); grid.SetPenetration(WeatherGrid.PenetrationLength(WeatherService.Current.WindSpeed));
            ulong hash = 14695981039346656037;
            hash = (hash ^ WeatherNoise.Seed(Submarine.MainSub?.Info?.Name)) * 1099511628211;
            hash = (hash ^ WeatherNoise.Seed(Level.Loaded?.Seed)) * 1099511628211;
            WeatherService.Grid = grid; Frame = position; bool sameLayout = SnowRuntime.Bind(config, grid, rebase);
            for (int id = 0; id < gates.Count; id++)
                grid.SetGate(id, gateOpenFractions[id], (gateStates[id] & 2) != 0, gateHorizontals[id], GateFlipped(gates[id]));
            grid.RefreshGates();
            SnowRuntime.Field?.RefreshGateFrontMasks();
            translationClearance = MathF.Max(0, clearance * WeatherService.UnitsPerMetre - 1);
            Fingerprint = (hash ^ (SnowRuntime.Topology?.LayoutHash ?? 0UL)) * 1099511628211; Revision++; anchor = position; IsDirty = false;
            WeatherNetwork.TerrainChanged(sameLayout);
        }
        internal static void Refresh(in WeatherState weather, float dt = 1f / 60f) {
            WeatherGrid grid = WeatherService.Grid; if (grid == null) return;
            grid.SetPenetration(WeatherGrid.PenetrationLength(weather.WindSpeed));
            Span<float> gateArgs = stackalloc float[6];
            Span<float> vertArgs = stackalloc float[4];
            for (int id = 0; id < gates.Count; id++) {
                byte state = GateState(gates[id]);
                float openFrac = GateOpenFraction(gates[id]);
                float prevOpen = gateOpenFractions[id];
                bool changed = gateStates[id] != state || openFrac != prevOpen;
                if (changed) {
                    gateStates[id] = state;
                    gateOpenFractions[id] = openFrac;
                    var bounds = grid.GateBounds(id);
                    gateArgs[0] = id; gateArgs[1] = openFrac; gateArgs[2] = prevOpen;
                    gateArgs[3] = (state & 2) != 0 ? 1f : 0f; gateArgs[4] = gateHorizontals[id] ? 1f : 0f; gateArgs[5] = GateFlipped(gates[id]) ? 1f : 0f;
                    using var gateEvent = SnowRuntime.Field?.Journal?.Capture(Snow.SnowOp.Gate,
                        new Vec2((bounds.Left+bounds.Right)*.5f,bounds.Top), (bounds.Right-bounds.Left)*.5f,
                        openFrac>prevOpen ? .025f : 0f, gateArgs);
                    grid.SetGate(id, openFrac, (state & 2) != 0, gateHorizontals[id], GateFlipped(gates[id]));
                    if (WeatherService.Authority && !gateHorizontals[id] && openFrac > prevOpen)
                        SnowRuntime.Field?.SpillThroughVerticalDoor(grid.GateBounds(id), openFrac - prevOpen, openFrac, GateFlipped(gates[id]));
                    pendingGates.Add(id);
                }
                if (WeatherService.Authority && !gateHorizontals[id] && openFrac > .15f)
                {
                    vertArgs[0] = id; vertArgs[1] = openFrac; vertArgs[2] = GateFlipped(gates[id]) ? 1f : 0f; vertArgs[3] = dt;
                    using var verticalEvent = SnowRuntime.Field?.Journal?.Capture(Snow.SnowOp.Vertical,
                        default,0,0,vertArgs);
                    SnowRuntime.Field?.SlumpOpenVerticalDoor(grid.GateBounds(id), openFrac, GateFlipped(gates[id]), dt);
                }
            }
            grid.RefreshGates();
            if (pendingGates.Count > 0) SnowRuntime.Field?.RefreshGateFrontMasks();
            pendingGates.Clear();
        }
    }
}
