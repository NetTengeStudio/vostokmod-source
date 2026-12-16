using System;
using System.IO;
using Barotrauma;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Physics;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace Vostok.Vehicles;

internal sealed class AtlasVehicleVisuals
{
    private readonly VehicleGeometry geometry;
    private float RoadWheelRadius => geometry.WheelRadius;
    internal AtlasVehicleVisuals(VehicleGeometry geometry) { this.geometry = geometry; }
    private float EndWheelRadius => geometry.EndWheelRadius;
    private sealed class Side
    {
        internal Sprite BackHull, Hull, Turret, Cradle, Tube, Idler, Sprocket, ReturnRoller, Link, Belt, Wreck;
        internal readonly Sprite[] Wheels = new Sprite[TrackedLayout.MaxRoadWheels];
        internal void Add(string name, Sprite sprite)
        {
            switch (name)
            {
                case "backhull": BackHull = sprite; break;
                case "hull": Hull = sprite; break;
                case "turret": Turret = sprite; break;
                case "cradle": Cradle = sprite; break;
                case "tube": Tube = sprite; break;
                case "idler": Idler = sprite; break;
                case "sprocket": Sprocket = sprite; break;
                case "returnroller": ReturnRoller = sprite; break;
                case "link": Link = sprite; break;
                case "belt": Belt = sprite; break;
                case "wreck": Wreck = sprite; break;
                default: Wheels[int.Parse(name.AsSpan(5)) - 1] = sprite; break;
            }
        }
        internal void Remove()
        {
            BackHull?.Remove(); Hull?.Remove(); Turret?.Remove(); Cradle?.Remove(); Tube?.Remove();
            Idler?.Remove(); Sprocket?.Remove(); ReturnRoller?.Remove(); Link?.Remove(); Belt?.Remove(); Wreck?.Remove();
            foreach (Sprite wheel in Wheels) wheel?.Remove();
        }
    }
    private Side left, right;
    internal void Initialize(string packageDirectory)
    {
        if (left != null) return;
        Side nextLeft = new(), nextRight = new();
        try
        {
            foreach (VehicleAtlasRegion region in geometry.AtlasRegions)
            {
                string path = region.Texture;
                if (!File.Exists(path)) throw new FileNotFoundException("Vehicle atlas is missing", path);
                Sprite sprite = new(path, region.Rect, Vector2.Zero);
                sprite.Origin = region.Origin;
                (region.RightSide ? nextRight : nextLeft).Add(region.Part, sprite);
            }
            left = nextLeft; right = nextRight;
        }
        catch { nextLeft.Remove(); nextRight.Remove(); throw; }
    }
    private readonly struct Pose
    {
        internal readonly Vector2 Center, Scale;
        internal readonly float Angle, Direction;
        internal readonly bool Mirrored;
        internal Pose(Vector2 center, float angle, bool mirrored, float scale, float projection = 1)
        { Center = center; Angle = angle; Mirrored = mirrored; Direction = mirrored ? -1 : 1; Scale = new(scale * projection, scale); }
        internal Vector2 Point(Vector2 local)
        {
            local *= Scale; local.X *= Direction;
            float c = MathF.Cos(Angle), s = MathF.Sin(Angle);
            return Center + new Vector2(local.X * c - local.Y * s, local.X * s + local.Y * c);
        }
        internal void Draw(SpriteBatch sb, Sprite sprite, Vector2 local, Color color, float depth, float rotation = 0)
        {
            Vector2 origin = sprite.Origin;
            if (Mirrored) origin.X = sprite.SourceRect.Width - origin.X;
            sprite.Draw(sb, Point(local), color, origin, Angle + Direction * rotation, Scale,
                Mirrored ? SpriteEffects.FlipHorizontally : SpriteEffects.None, depth);
        }
    }
    internal void FitHudBounds(Vector2 topLeft, Vector2 size, float direction, out Vector2 center, out float scale)
    {
        Vector4 bounds = geometry.ViewBounds;
        scale = MathF.Min(size.X / (bounds.Z - bounds.X), size.Y / (bounds.W - bounds.Y));
        Vector2 midpoint = new((bounds.X + bounds.Z) * .5f * (direction < 0 ? -1 : 1), (bounds.Y + bounds.W) * .5f);
        center = topLeft + size * .5f - midpoint * scale;
    }
    private static VehicleModuleState Modules(Item item)
    {
        VehicleModuleState state;
        if (GameMain.NetworkMember != null) VehicleModuleChannel.TryGet(item.ID, out state);
        else Plugin.TryGetVehicleModules(item.ID, out state);
        return state;
    }
    internal void Draw(SpriteBatch sb, Item item, in TrackVisualMotion motion, float itemDepth, Color color)
    {
        if (left == null || item.body == null) return;
        bool mirrored = item.body.Dir < 0;
        Side assets = mirrored ? right : left;
        VehicleSteeringState steering = item.GetComponent<VostokVehicleComponent>()?.Steering;
        Pose pose = new(new(item.body.DrawPosition.X, -item.body.DrawPosition.Y),
            -item.body.DrawRotation + motion.Lean * (mirrored ? -1 : 1), mirrored, item.Scale, steering?.DrawProjection ?? 1);
        float depth = itemDepth < 0 ? item.GetDrawDepth() : itemDepth;
        VehicleModuleState modules = Modules(item);
        float trackHealth = modules == null ? 1 : MathF.Min(modules.Health(VehicleModuleId.LeftTrack), modules.Health(VehicleModuleId.RightTrack));
        float wheelHealth = modules?.Health(VehicleModuleId.RoadWheels) ?? 1;
        pose.Draw(sb, assets.BackHull, Vector2.Zero, color, depth + .001f);

        Color trackColor = new((byte)(color.R * .67f), (byte)(color.G * .67f), (byte)(color.B * .67f), color.A);
        Span<TrackSegment> segments = stackalloc TrackSegment[TrackGeometry.MaxSegmentCount];
        int count = TrackGeometry.Build(geometry, motion.WheelOffsets, motion.InterWheelOffsets,
            8 * (1 - motion.TrackTension) + (trackHealth < .15f ? 8 : 0), segments, out float length, mirrored);
        float pitch = length / geometry.LinkCount;
        float phase = trackHealth < .15f ? 0 : motion.Phase * pitch / geometry.LinkPitch;
        for (int i = 0; i < geometry.LinkCount; i++)
        {
            TrackGeometry.Evaluate(segments, count, length, (i * pitch + phase) % length, out Vector2 point, out float angle);
            if (trackHealth < .15f && MathF.Abs(point.X - geometry.Wheel(1,mirrored).X) < pitch && point.Y > 0) continue;
            pose.Draw(sb, assets.Link, point, trackColor * (.55f + .45f * trackHealth), depth - .001f, angle);
        }
        Vector2[] wheels = mirrored ? geometry.RightWheels : geometry.LeftWheels;
        Vector2[] rollers = mirrored ? geometry.RightRollers : geometry.LeftRollers;
        foreach (Vector2 point in rollers) pose.Draw(sb, assets.ReturnRoller, point, color, depth - .0015f, motion.WheelAngle * RoadWheelRadius / MathF.Max(1, geometry.ReturnRadius));
        for (int i = 0; i < wheels.Length; i++)
        {
            Vector2 point = wheels[i];
            if (motion.WheelOffsets.Length == wheels.Length) point.Y += motion.WheelOffsets[i];
            pose.Draw(sb, assets.Wheels[i], point, color * (.65f + .35f * wheelHealth), depth - .002f, motion.WheelAngle);
        }
        pose.Draw(sb, assets.Idler, geometry.Idler, color, depth - .002f, motion.SprocketAngle * EndWheelRadius / geometry.IdlerRadius);
        pose.Draw(sb, assets.Sprocket, geometry.Sprocket, color, depth - .002f, motion.SprocketAngle);
        if (item.GetComponent<VostokVehicleComponent>()?.TurretDetached != true)
            DrawTurret(sb, assets, in pose, motion.GunElevation, VehicleRecoil.Tube(item), color, color, depth - .004f);

        pose.Draw(sb, assets.Hull, Vector2.Zero, color, depth - .0045f);
        DrawDamageLayers(sb, item, assets.Hull, in pose, modules, depth - .005f);
    }
    private void DrawTurret(SpriteBatch sb, Side assets, in Pose pose, float elevation, float recoil, Color tubeColor, Color turretColor, float depth, bool detached = false)
    {
        float rotation = elevation;
        Vector2 displacement = new(MathF.Cos(rotation) * recoil, MathF.Sin(rotation) * recoil);
        pose.Draw(sb, assets.Cradle, new Vector2(geometry.Gun.TrunnionX, -geometry.Gun.TrunnionHeight), turretColor, depth, rotation);
        pose.Draw(sb, assets.Tube, new Vector2(geometry.Gun.TrunnionX, -geometry.Gun.TrunnionHeight) + displacement, tubeColor, depth - .0001f, rotation);
        pose.Draw(sb, detached ? assets.Wreck : assets.Turret, new Vector2(geometry.Gun.MountX, -geometry.Gun.MountHeight), turretColor, depth - .0002f);
    }
    private static void Crop(SpriteBatch sb, Sprite sprite, in Pose pose, Rectangle local, Color color, float depth)
    {
        Rectangle source = sprite.SourceRect;
        Rectangle crop = Rectangle.Intersect(source, new Rectangle(source.X + (int)sprite.Origin.X + local.X,
            source.Y + (int)sprite.Origin.Y + local.Y, local.Width, local.Height));
        if (crop.Width <= 0 || crop.Height <= 0) return;
        Vector2 origin = sprite.Origin - new Vector2(crop.X - source.X, crop.Y - source.Y);
        if (pose.Mirrored) origin.X = crop.Width - origin.X;
        sb.Draw(sprite.Texture, pose.Center, crop, color, pose.Angle, origin, pose.Scale,
            pose.Mirrored ? SpriteEffects.FlipHorizontally : SpriteEffects.None, depth);
    }
    private static void DrawDamageLayers(SpriteBatch sb, Item item, Sprite hull, in Pose pose, VehicleModuleState modules, float depth)
    {
        if (modules == null || !VehicleProjectileCatalog.TryGetVehicle(item.Prefab.Identifier.ToString(), out VehicleBodyDefinition definition)) return;
        foreach (VehicleHitZone zone in definition.Zones)
        {
            if (zone.Module is VehicleModuleId.Driver or VehicleModuleId.Gunner or VehicleModuleId.Commander or VehicleModuleId.LeftTrack or VehicleModuleId.RightTrack or
                VehicleModuleId.RoadWheels or VehicleModuleId.GunBarrel or VehicleModuleId.GunMantlet or VehicleModuleId.Turret) continue;
            float loss = 1 - modules.Health(zone.Module);
            if (loss < .05f) continue;
            Crop(sb, hull, in pose, new(-zone.Bounds.Right, zone.Bounds.Top, zone.Bounds.Width, zone.Bounds.Height), new Color(58, 48, 40) * (loss * .65f), depth);
        }
    }
    internal void DrawHeatMask(SpriteBatch sb, Item item, in TrackVisualMotion motion, float engineTemperature, float barrelTemperature)
    {
        if (left == null || item.body == null) return;
        Draw(sb, item, in motion, -1, VehicleThermalMask.HeatColor(10 + (engineTemperature - 10) * .12f));
        bool mirrored = item.body.Dir < 0;
        Side assets = mirrored ? right : left;
        Pose pose = new(new(item.body.DrawPosition.X, -item.body.DrawPosition.Y), -item.body.DrawRotation, mirrored, item.Scale,
            item.GetComponent<VostokVehicleComponent>()?.Steering?.DrawProjection ?? 1);
        if (VehicleProjectileCatalog.TryGetVehicle(item.Prefab.Identifier.ToString(), out VehicleBodyDefinition definition))
            foreach (VehicleHitZone zone in definition.Zones)
                if (zone.Module == VehicleModuleId.Engine)
                { Crop(sb, assets.Hull, in pose, new(-zone.Bounds.Right, zone.Bounds.Top, zone.Bounds.Width, zone.Bounds.Height), VehicleThermalMask.HeatColor(engineTemperature), 0); break; }
        if (item.GetComponent<VostokVehicleComponent>()?.TurretDetached != true)
            DrawTurret(sb, assets, in pose, motion.GunElevation, VehicleRecoil.Tube(item),
                VehicleThermalMask.HeatColor(barrelTemperature), VehicleThermalMask.HeatColor(15), 0);
    }
    internal void DrawHudSilhouette(SpriteBatch sb, Vector2 center, float scale, float direction, float elevation,
        Color color, VehicleHudAnimation animation = null, bool turretDetached = false)
    {
        if (left == null) return;
        bool mirrored = direction < 0;
        Side assets = mirrored ? right : left;
        Pose pose = new(center, 0, mirrored, scale);
        Color tracks = Wear(color, animation, VehicleModuleId.LeftTrack, VehicleModuleId.RightTrack);
        Color hull = Wear(color, animation, VehicleModuleId.Engine, VehicleModuleId.Transmission);
        pose.Draw(sb, assets.BackHull, Vector2.Zero, hull, .001f);
        pose.Draw(sb, assets.Belt, Vector2.Zero, tracks, 0);
        Vector2[] wheels = mirrored ? geometry.RightWheels : geometry.LeftWheels;
        Vector2[] rollers = mirrored ? geometry.RightRollers : geometry.LeftRollers;
        foreach (Vector2 point in rollers) pose.Draw(sb, assets.ReturnRoller, point, tracks, 0);
        for (int i = 0; i < wheels.Length; i++) pose.Draw(sb, assets.Wheels[i], wheels[i], tracks, 0);
        pose.Draw(sb, assets.Idler, geometry.Idler, tracks, 0);
        pose.Draw(sb, assets.Sprocket, geometry.Sprocket, tracks, 0);
        if (!turretDetached) DrawTurret(sb, assets, in pose, elevation, 0, Wear(color, animation, VehicleModuleId.GunBarrel, VehicleModuleId.GunMantlet),
            Wear(color, animation, VehicleModuleId.Turret, VehicleModuleId.Optics), -.002f);
        pose.Draw(sb, assets.Hull, Vector2.Zero, hull, -.003f);
    }
    private static Color Wear(Color color, VehicleHudAnimation animation, VehicleModuleId a, VehicleModuleId b)
    {
        if (animation == null) return color;
        float loss = 1 - MathF.Min(animation.ModuleHealth(a), animation.ModuleHealth(b));
        return Color.Lerp(color, new Color(255, 48, 38, (int)color.A), loss * (.55f + .12f * MathF.Sin((float)Timing.TotalTime * 4.2f)));
    }
    internal void DrawDetachedTurret(SpriteBatch sb, Item item, float itemDepth, Color color)
    {
        if (left == null || item.body == null) return;
        bool mirrored = item.body.Dir < 0;
        Pose origin = new(new(item.body.DrawPosition.X, -item.body.DrawPosition.Y), -item.body.DrawRotation, mirrored, item.Scale);
        Pose pose = new(origin.Center - (origin.Point(new Vector2(geometry.Gun.MountX, -geometry.Gun.MountHeight)) - origin.Center), origin.Angle, mirrored, item.Scale);
        DrawTurret(sb, mirrored ? right : left, in pose, 0, 0, color, color, itemDepth < 0 ? item.GetDrawDepth() : itemDepth, detached: true);
    }
    internal void Dispose()
    { left?.Remove(); right?.Remove(); left = null; right = null; }
}
