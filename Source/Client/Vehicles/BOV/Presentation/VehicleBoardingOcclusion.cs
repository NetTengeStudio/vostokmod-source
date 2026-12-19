using System;
using System.Collections.Generic;
using Barotrauma;
using Vostok.Vehicles.Animation;
using Vostok.Vehicles.Physics;
using Vostok.Weather;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace Vostok.Vehicles;

internal static class VehicleBoardingOcclusion
{
    private struct Context
    {
        internal bool Active;
        internal Vector2 Origin, Normal;
        internal bool Behind, Cabin;
        internal int Band;
        internal float VehicleDepth, CabShade, CabWarmth;
    }

    private static bool reentry;
    private static bool drawingCabinPass;
    private static Context current, cabinContext;
    private static Character cabinActor;
    private static readonly HashSet<Character> DrawnInCabinPass = new();
    private static readonly VertexPositionColorTexture[] Output = new VertexPositionColorTexture[12];

    internal static void Install(Harmony harmony)
    {
        harmony.Patch(AccessTools.Method(typeof(Character), nameof(Character.Draw),
            [typeof(SpriteBatch), typeof(Camera)]),
            prefix: new HarmonyMethod(typeof(VehicleBoardingOcclusion), nameof(SkipDrawnCharacter)) { priority = Priority.First });
        harmony.Patch(AccessTools.Method(typeof(Limb), nameof(Limb.Draw),
            [typeof(SpriteBatch), typeof(Camera), typeof(Color?), typeof(bool)]),
            prefix: new HarmonyMethod(typeof(VehicleBoardingOcclusion), nameof(BeginLimb)),
            finalizer: new HarmonyMethod(typeof(VehicleBoardingOcclusion), nameof(EndLimb)));
        harmony.Patch(AccessTools.Method(typeof(Item), nameof(Item.Draw),
            [typeof(SpriteBatch), typeof(bool), typeof(bool), typeof(Color?), typeof(float?), typeof(float?)]),
            prefix: new HarmonyMethod(typeof(VehicleBoardingOcclusion), nameof(BeginItem)),
            finalizer: new HarmonyMethod(typeof(VehicleBoardingOcclusion), nameof(EndLimb)));
        harmony.Patch(AccessTools.Method(typeof(SpriteBatch), nameof(SpriteBatch.Draw),
            [typeof(Texture2D), typeof(Vector2), typeof(Rectangle?), typeof(Color), typeof(float), typeof(Vector2),
                typeof(Vector2), typeof(SpriteEffects), typeof(float)]),
            prefix: new HarmonyMethod(typeof(VehicleBoardingOcclusion), nameof(ClipSprite)));
        harmony.Patch(AccessTools.Method(typeof(SpriteBatch), nameof(SpriteBatch.Draw),
            [typeof(Texture2D), typeof(Vector2), typeof(Rectangle?), typeof(Color), typeof(float), typeof(Vector2),
                typeof(float), typeof(SpriteEffects), typeof(float)]),
            prefix: new HarmonyMethod(typeof(VehicleBoardingOcclusion), nameof(ClipSpriteUniform)));
    }

    internal static void BeginFrame() => DrawnInCabinPass.Clear();

    internal static void DrawCabinCharacters(SpriteBatch spriteBatch, Camera cam)
    {
        if (cam == null) return;
        drawingCabinPass = true;
        try
        {
            for (int i = Character.CharacterList.Count - 1; i >= 0; i--)
            {
                Character c = Character.CharacterList[i];
                if (c is not { IsVisible: true, Removed: false } || DrawnInCabinPass.Contains(c)) continue;
                Context ctx = ForCharacter(c);
                if (!ctx.Cabin) continue;
                cabinActor = c;
                cabinContext = ctx;
                c.Draw(spriteBatch, cam);
                DrawnInCabinPass.Add(c);
            }
        }
        finally { drawingCabinPass = false; cabinActor = null; cabinContext = default; }
    }

    private static bool SkipDrawnCharacter(Character __instance)
    {
        if (drawingCabinPass) return true;
        return !DrawnInCabinPass.Contains(__instance);
    }

    private static void BeginLimb(Limb __instance, ref bool disableDeformations, out Context __state)
    {
        __state = current;
        current = __instance.IsSevered ? default : ForCharacter(__instance.character);
        if (current.Active || current.Behind || current.Cabin) disableDeformations = true;
    }

    private static void BeginItem(Item __instance, out Context __state)
    {
        __state = current;
        object owner = __instance.ParentInventory?.Owner;
        while (owner is Item container) owner = container.ParentInventory?.Owner;
        current = owner is Character holder ? ForCharacter(holder) : default;
    }

    private static float Interior(Character actor)
        => VehicleBoardingService.TruckPath(actor, out float seconds, out bool exit)
            ? C4310Transit.Interior(seconds, exit) : 1f;

    // Slice in the same model space as the articulated door. The shell itself,
    // including the rotated leaf, glass and posts, masks the moving actor.
    internal static Vector3 TruckPlane(Item item, Character actor, int seat, Vector3 seated)
    {
        float inside = Interior(actor);
        if (inside >= 1f) return seated;
        int leaf = Core.C4310Leaf.Side(seat, item.body.Dir < 0);
        var door = Core.C4310Leaf.At(leaf);
        float side = MathF.Sign(door.Shape.Pivot.Z);
        float opening = C4310Hatches.For(item)?.Opening(leaf) ?? 0;
        float swing = Core.MeshArticulation.HatchSwing(opening);
        Vector3 outside = new(door.Centre.X, door.Centre.Y, door.Shape.Pivot.Z + side * (.48f - .29f * swing));
        return Vector3.Lerp(outside, seated, inside);
    }

    private static Context TruckContext(Item vehicle, Character actor, int seat)
    {
        int band = VehicleMeshRenderer.CabinBand(vehicle, seat);
        if (band < 0) return default;
        float inside = Interior(actor);
        var body = vehicle.body;
        // Already in draw space. Never transform this plane from the simulation frame again.
        body.UpdateDrawPosition();
        Matrix orientation = VehicleMeshRenderer.Orientation(vehicle, vehicle.GetComponent<VostokVehicleComponent>(), null);
        int leaf = Core.C4310Leaf.Side(seat, orientation.M33 < 0);
        var door = Core.C4310Leaf.At(leaf);
        var doors = C4310Hatches.For(vehicle);
        float opening = doors?.Opening(leaf) ?? 0;
        Matrix rotation = Core.MeshArticulation.Hatch(in door.Shape, opening, Core.HatchHinge.Leaf);
        Vector3 arm = Vector3.UnitX * (door.Shape.Max.X - door.Shape.Min.X);
        Vector3 shut = Vector3.TransformNormal(arm, orientation);
        Vector3 open = Vector3.TransformNormal(arm, rotation * orientation);
        float aperture = Math.Clamp(MathF.Abs(open.X - shut.X) / MathF.Max(.15f, arm.X), 0f, 1f);
        float night = TruckDashboardCalibration.Night(WeatherService.Active, WeatherService.Sun.Altitude);
        float shade = MathHelper.Lerp(.78f, .29f, night) + aperture * (.10f + .12f * night);
        float sill = MathHelper.Lerp(1.519f, C4310CabMotion.Sill.Y, aperture);
        float height = MathHelper.Lerp(-2f, sill, ProceduralCurves.MinimumJerk(inside));
        Vector2 up = VehicleCrewPoses.Up(body.DrawRotation);
        Vector2 edge = body.DrawPosition + up * (height * C4310CabMotion.Units * vehicle.Scale);
        return new Context
        {
            Active = seat < 2 && inside > 0f, Behind = seat >= 2 || inside <= 0f,
            Origin = new Vector2(edge.X, -edge.Y), Normal = new Vector2(up.X, -up.Y),
            Cabin = true, Band = band, VehicleDepth = VehicleMeshRenderer.CabinSpriteDepth(vehicle),
            CabShade = MathHelper.Lerp(1f, shade, inside),
            CabWarmth = seat < 2 ? inside * (doors?.Cabin?.DashboardLight ?? 0f) : 0f
        };
    }

    private static Context ForCharacter(Character character)
    {
        if (character == null) return default;
        if (character == cabinActor) return cabinContext;
        bool seated = VostokVehicleRiderComponent.TryGetSeat(character, out Item vehicle, out int seat);
        if ((seated || VehicleBoardingService.TryGetVehicle(character, out vehicle)) && C4310Passage.IsTruck(vehicle))
        {
            if (!seated && !VehicleBoardingService.TryGetSeat(character, out seat)) return default;
            return TruckContext(vehicle, character, seat);
        }
        bool exitingCabin = VehicleBoardingService.IsEmerging(character)
            && VehicleBoardingService.TryGetVehicle(character, out vehicle)
            && Core.VehicleGeometry.For(vehicle).IsRotorcraft;
        if (exitingCabin)
        {
            if (!VehicleBoardingService.DoorOccupied(character)) return default;
            if (!HumanoidPoseDriver.TryGetClipPlane(character, out _, out _))
                return new Context { Behind = true, VehicleDepth = vehicle.GetDrawDepth(), CabShade = 1f };
        }
        if (HumanoidPoseDriver.TryGetClipPlane(character, out Vector2 world, out Vector2 normal))
        {
            var clip = new Context { Active = true, Origin = new Vector2(world.X, -world.Y), Normal = new Vector2(normal.X, -normal.Y), CabShade = 1f };
            if (!seated && !VehicleBoardingService.TryGetVehicle(character, out vehicle) || vehicle == null || !Core.VehicleGeometry.For(vehicle).CrewVisibleSeated) return clip;
            clip.VehicleDepth = vehicle.GetDrawDepth();
            if (!seated) VehicleBoardingService.TryGetSeat(character, out seat);
            clip.Band = VehicleMeshRenderer.CabinBand(vehicle, seat);
            if (clip.Band < 0) return new Context { Behind = true, VehicleDepth = clip.VehicleDepth, CabShade = 1f };
            clip.Cabin = true;
            return clip;
        }
        if ((seated ||
            HumanoidPoseDriver.DrawsBehindVehicle(character) && VehicleBoardingService.TryGetVehicle(character, out vehicle)) && vehicle != null)
            return new Context { Behind = true, VehicleDepth = vehicle.GetDrawDepth(), CabShade = 1f };
        return default;
    }

    private static Color ApplyCabLighting(Color color, float shade, float warmth)
    {
        float s = shade > 0f && shade < 0.999f ? shade : 1f;
        float r = color.R * s;
        float g = color.G * s;
        float b = color.B * s;
        if (warmth > 0.01f)
        {
            float night = TruckDashboardCalibration.Night(WeatherService.Active, WeatherService.Sun.Altitude);
            float glow = warmth * (0.38f + 0.62f * night) * (color.A / 255f);
            r += 54f * glow;
            g += 33f * glow;
            b += 14f * glow;
        }
        return new Color((byte)Math.Clamp((int)r, 0, 255), (byte)Math.Clamp((int)g, 0, 255), (byte)Math.Clamp((int)b, 0, 255), color.A);
    }

    private static void EndLimb(Context __state) => current = __state;

    private static bool ClipSpriteUniform(SpriteBatch __instance, Texture2D texture, Vector2 position, Rectangle? sourceRectangle,
        Color color, float rotation, Vector2 origin, float scale, SpriteEffects effects, float layerDepth)
    {
        if (!current.Behind && !current.Active) return true;
        return ClipSprite(__instance, texture, position, sourceRectangle, color, rotation, origin, new Vector2(scale), effects, layerDepth);
    }

    private static bool ClipSprite(SpriteBatch __instance, Texture2D texture, Vector2 position, Rectangle? sourceRectangle,
        Color color, float rotation, Vector2 origin, Vector2 scale, SpriteEffects effects, float layerDepth)
    {
        if (current.Behind && !reentry && texture != null)
        {
            reentry = true;
            try
            {
                Color lit = current.Cabin ? ApplyCabLighting(color, current.CabShade, current.CabWarmth) : color;
                __instance.Draw(texture, position, sourceRectangle, lit, rotation, origin, scale, effects,
                    current.Cabin ? VehicleDrawLayers.Cabin(current.VehicleDepth, current.Band, layerDepth)
                                  : VehicleDrawLayers.Behind(current.VehicleDepth, layerDepth));
            }
            finally { reentry = false; }
            return false;
        }
        if (!current.Active || texture == null) return true;
        if (current.Cabin) color = ApplyCabLighting(color, current.CabShade, current.CabWarmth);
        Rectangle source = sourceRectangle ?? new Rectangle(0, 0, texture.Width, texture.Height);
        float c = MathF.Cos(rotation), s = MathF.Sin(rotation);
        Vector2 dx = new(c * source.Width * scale.X, s * source.Width * scale.X);
        Vector2 dy = new(-s * source.Height * scale.Y, c * source.Height * scale.Y);
        position -= new Vector2(c * origin.X * scale.X - s * origin.Y * scale.Y, s * origin.X * scale.X + c * origin.Y * scale.Y);
        float u0 = source.Left / (float)texture.Width, u1 = source.Right / (float)texture.Width;
        float v0 = source.Top / (float)texture.Height, v1 = source.Bottom / (float)texture.Height;
        if ((effects & SpriteEffects.FlipHorizontally) != 0) (u0, u1) = (u1, u0);
        if ((effects & SpriteEffects.FlipVertically) != 0) (v0, v1) = (v1, v0);
        Span<VertexPositionColorTexture> polygon = stackalloc VertexPositionColorTexture[4];
        polygon[0] = Vertex(position, u0, v0, color);
        polygon[1] = Vertex(position + dx, u1, v0, color);
        polygon[2] = Vertex(position + dx + dy, u1, v1, color);
        polygon[3] = Vertex(position + dy, u0, v1, color);
        Span<VertexPositionColorTexture> clipped = stackalloc VertexPositionColorTexture[6];
        int count = 0;
        VertexPositionColorTexture previous = polygon[3]; float before = Distance(previous);
        for (int i = 0; i < 4; i++)
        {
            VertexPositionColorTexture vertex = polygon[i]; float after = Distance(vertex);
            if ((before >= 0) != (after >= 0))
            {
                float t = before / (before - after);
                clipped[count++] = new VertexPositionColorTexture(Vector3.Lerp(previous.Position, vertex.Position, t),
                    Color.Lerp(previous.Color, vertex.Color, t), Vector2.Lerp(previous.TextureCoordinate, vertex.TextureCoordinate, t));
            }
            if (after >= 0) clipped[count++] = vertex;
            previous = vertex; before = after;
        }
        if (count < 3) return false;
        int triangles = count - 2;
        for (int i = 0; i < triangles; i++)
        { Output[i * 4] = clipped[0]; Output[i * 4 + 1] = clipped[i + 1]; Output[i * 4 + 2] = Output[i * 4 + 3] = clipped[i + 2]; }
        __instance.Draw(texture, Output, current.Cabin ? VehicleDrawLayers.Cabin(current.VehicleDepth, current.Band, layerDepth) : layerDepth, triangles);
        return false;
    }
    private static VertexPositionColorTexture Vertex(Vector2 p, float u, float v, Color color)
        => new(new Vector3(p, 0), color, new Vector2(u, v));
    private static float Distance(VertexPositionColorTexture v)
        => Vector2.Dot(new Vector2(v.Position.X, v.Position.Y) - current.Origin, current.Normal);
}
