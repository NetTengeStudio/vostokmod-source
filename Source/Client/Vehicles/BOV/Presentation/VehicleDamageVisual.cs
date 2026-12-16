using System;
using Barotrauma;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Physics;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace Vostok.Vehicles;

internal struct VehicleDamageVisual
{
    private static Texture2D scorch, hole, glow;

    private static VehicleModuleState Modules(Item item)
    {
        if (GameMain.NetworkMember != null) return VehicleModuleChannel.TryGet(item.ID, out VehicleModuleState remote) ? remote : null;
        Plugin.TryGetVehicleModules(item.ID, out VehicleModuleState local); return local;
    }

    internal void Draw(SpriteBatch sb, Item item, float depth)
    {
        if (item.body == null || item.GetComponent<VostokVehicleComponent>() is not { } tracked) return;
        ReadOnlySpan<VehicleDamageMark> marks = tracked.Decals.Marks;
        if (marks.Length == 0) return;
        Initialize(sb.GraphicsDevice);
        VehicleModuleState modules = Modules(item);
        float c = MathF.Cos(item.body.DrawRotation), s = MathF.Sin(item.body.DrawRotation);
        float dir = item.body.Dir < 0 ? -1 : 1;
        float projection = tracked.Steering.DrawProjection, barrelProjection = MathF.Max(.02f, tracked.Steering.Projection);
        Vector2 center = new(item.body.DrawPosition.X, -item.body.DrawPosition.Y);
        for (int i = 0; i < marks.Length; i++)
        {
            ref readonly VehicleDamageMark mark = ref marks[i];
            if (tracked.TurretDetached && VehicleCrewModules.TurretMounted(tracked.Spec.Geometry, mark.Module)) continue;
            float age = (float)(Timing.TotalTime - mark.Created);
            float health = modules?.Health(mark.Module) ?? mark.Health;
            float repairFade = mark.Health >= 1 ? 1 : Math.Clamp((1 - health) / MathF.Max(1f / ushort.MaxValue, 1 - mark.Health), 0, 1);
            float fade = repairFade * MathHelper.Lerp(1, .45f, Math.Clamp(age / 600f, 0, 1));
            if (fade <= 0) continue;
            Vector2 local = new(-mark.Local.X * dir * item.Scale * projection, mark.Local.Y * item.Scale);
            Vector2 position = center + new Vector2(local.X * c + local.Y * s, -local.X * s + local.Y * c);
            float rotation = MathF.Atan2(MathF.Sin(mark.Angle), -dir * MathF.Cos(mark.Angle)) - item.body.DrawRotation;
            if (mark.GunAttached)
            {
                if (tracked.TurretDetached) continue;
                float elevation = item.GetComponent<VostokVehicleWeaponComponent>()?.GunElevation ?? 0;
                Vector2 axisWorld = Core.VehicleGeometry.For(item).Gun.BarrelDirection(item.body.DrawRotation, dir, elevation);
                Vector2 axis = new(axisWorld.X, -axisWorld.Y), across = new(-axisWorld.Y * dir, -axisWorld.X * dir);
                Vector2 pivot = Core.VehicleGeometry.For(item).Gun.DrawTrunnionPivot(center, -item.body.DrawRotation, dir < 0, item.Scale);
                pivot = center + Project(pivot - center, new Vector2(c, -s), projection);
                float stroke = mark.Module == VehicleModuleId.GunBarrel ? VehicleRecoil.Tube(item) : 0;
                position = pivot + (axis * ((mark.Local.X - stroke) * barrelProjection) + across * mark.Local.Y) * item.Scale;
                Vector2 orientation = axis * MathF.Cos(mark.Angle) + across * MathF.Sin(mark.Angle);
                rotation = MathF.Atan2(orientation.Y, orientation.X);
            }
            Vector2 scale = new(mark.Size / 32f * item.Scale * (mark.GunAttached ? barrelProjection : projection), mark.Size / 32f * item.Scale * (mark.Penetration ? .75f : .35f));
            sb.Draw(scorch, position, null, Color.White * fade, rotation,
                new Vector2(32), scale, SpriteEffects.None, depth - .005f);
            if (mark.Penetration)
            {
                sb.Draw(hole, position, null, Color.White * repairFade, rotation, new Vector2(16),
                    scale * .55f, SpriteEffects.None, depth - .0052f);
                float heat = Math.Clamp(1 - age / 10f, 0, 1);
                float emberGain = Vostok.Core.VisualSettings.VehicleGlowBloom;
                if (heat > 0 && emberGain > 0.001f)
                {
                    float flicker = .85f + .15f * MathF.Sin((float)Timing.TotalTime * 17f + i * 2.3f);
                    sb.Draw(glow, position, null, new Color(255, (int)(150 * heat), (int)(40 * heat * heat), 0) * Math.Clamp(heat * heat * flicker * repairFade * emberGain, 0f, 1f), rotation,
                        new Vector2(16), scale * 1.25f, SpriteEffects.None, depth - .0053f);
                }
            }
        }
    }

    internal static bool TryMarkWorld(Item item, VostokVehicleComponent tracked, in VehicleDamageMark mark, out Vector2 world)
    {
        world = default;
        if (item?.body == null || mark.GunAttached) return false;
        float c = MathF.Cos(item.body.DrawRotation), s = MathF.Sin(item.body.DrawRotation);
        float dir = item.body.Dir < 0 ? -1 : 1;
        Vector2 local = new(-mark.Local.X * dir * item.Scale * tracked.Steering.DrawProjection, mark.Local.Y * item.Scale);
        Vector2 centre = new(item.body.DrawPosition.X, -item.body.DrawPosition.Y);
        Vector2 point = centre + new Vector2(local.X * c + local.Y * s, -local.X * s + local.Y * c);
        world = new Vector2(point.X, -point.Y);
        return float.IsFinite(world.X) && float.IsFinite(world.Y);
    }

    private static Vector2 Project(Vector2 value, Vector2 axis, float scale)
        => value + axis * (Vector2.Dot(value, axis) * (scale - 1));

    internal static void Initialize(GraphicsDevice graphics)
    {
        if (scorch == null)
        {
            scorch = new Texture2D(graphics, 64, 64);
            Color[] pixels = new Color[64 * 64];
            for (int y = 0; y < 64; y++) for (int x = 0; x < 64; x++)
            {
                float dx = x - 31.5f, dy = y - 31.5f;
                float radius = MathF.Sqrt(dx * dx + dy * dy);
                float noise = .85f + .15f * MathF.Sin(x * 2.1f + y * 3.7f);
                byte a = (byte)(210 * Math.Clamp((30f - radius) / 16f, 0, 1) * noise);
                pixels[y * 64 + x] = new Color((byte)(a * .22f), (byte)(a * .18f), (byte)(a * .14f), a);
            }
            scorch.SetData(pixels);
            hole = new Texture2D(graphics, 32, 32);
            Color[] metal = new Color[32 * 32];
            for (int y = 0; y < 32; y++) for (int x = 0; x < 32; x++)
            {
                float dx = x - 15.5f, dy = y - 15.5f;
                float radius = MathF.Sqrt(dx * dx + dy * dy);
                float edge = 10.5f + MathF.Sin(MathF.Atan2(dy, dx) * 7f) * 1.3f;
                float alpha = Math.Clamp(edge + 2 - radius, 0, 1);
                bool rim = radius > edge - 2.2f;
                metal[y * 32 + x] = (rim ? new Color(136, 124, 102) : new Color(13, 12, 10)) * alpha;
            }
            hole.SetData(metal);
            glow = new Texture2D(graphics, 32, 32);
            Color[] ember = new Color[32 * 32];
            for (int y = 0; y < 32; y++) for (int x = 0; x < 32; x++)
            {
                float radius = MathF.Sqrt((x - 15.5f) * (x - 15.5f) + (y - 15.5f) * (y - 15.5f)) / 15.5f;
                float level = Math.Clamp(1 - radius, 0, 1);
                level *= level;
                ember[y * 32 + x] = new Color((byte)(255 * level), (byte)(255 * level), (byte)(255 * level), (byte)0);
            }
            glow.SetData(ember);
        }
    }

    internal static void Dispose() { scorch?.Dispose(); hole?.Dispose(); glow?.Dispose(); scorch = hole = glow = null; }
}
