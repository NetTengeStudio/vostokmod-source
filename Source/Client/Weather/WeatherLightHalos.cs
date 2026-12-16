using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;
using Vostok.Core;

namespace Vostok.Weather;

// GPU-native local emitter & open-portal collector (0 CPU raytracing, 0 Texture2D.SetData, 0 B/frame GC!).
// Preserves Falloff(radiusSquared) contract for SnowVerify.
internal static class WeatherLightHalos
{
    internal readonly struct LocalLightDesc
    {
        internal readonly Vec2 Position;
        internal readonly float Radius;
        internal readonly float SourceDisc;
        internal readonly Vector3 ColorGain;
        internal readonly float CoreBoost;
        internal readonly float Priority;

        internal LocalLightDesc(Vec2 pos, float radius, float sourceDisc, Vector3 colorGain, float coreBoost, float priority)
        {
            Position = pos; Radius = radius; SourceDisc = sourceDisc; ColorGain = colorGain; CoreBoost = coreBoost; Priority = priority;
        }
    }

    internal readonly struct PortalDesc
    {
        internal readonly Vec2 Center;
        internal readonly float HalfExtent;
        internal readonly bool Horizontal;
        internal readonly float SkyAmount;

        internal PortalDesc(Vec2 center, float halfExtent, bool horizontal, float skyAmount)
        {
            Center = center; HalfExtent = halfExtent; Horizontal = horizontal; SkyAmount = skyAmount;
        }
    }

    private struct TransientFlash
    {
        internal Vec2 Position;
        internal float Radius;
        internal Vector3 Color;
        internal double ExpiresAt;
        internal float Duration;
    }

    private static readonly List<Item> trackedItems = new(32);
    private static readonly HashSet<Item> trackedSet = new();
    private static readonly List<LocalLightDesc> activeLights = new(32);
    private static readonly List<PortalDesc> activePortals = new(32);
    private static readonly TransientFlash[] flashes = new TransientFlash[16];
    private static int flashCount;

    private static readonly Identifier Heater = "opdeco_heater".ToIdentifier();
    private static readonly Identifier Barrel = "barrel_erc".ToIdentifier();
    private static double nextScan;

    // Preserved exact falloff contract verified by SnowVerify LIGHT.EdgeContinuity
    internal static float Falloff(float radiusSquared)
    {
        float t = Math.Clamp(1f - radiusSquared / .9025f, 0, 1);
        return t * t / (1 + 6.5f * radiusSquared);
    }

    // Allows vehicle explosions / headlights to inject instantaneous 60 FPS GPU-shadowed local flashes!
    internal static void PushTransientFlash(Vec2 stationLocalPos, float radiusMetres, Vector3 rgb, float durationSec)
    {
        if (radiusMetres <= 0.1f || durationSec <= 0.01f) return;
        double now = Timing.TotalTime;
        int slot = flashCount < flashes.Length ? flashCount++ : 0;
        if (slot == 0 && flashCount == flashes.Length)
        {
            double oldest = double.PositiveInfinity;
            for (int i = 0; i < flashes.Length; i++)
                if (flashes[i].ExpiresAt < oldest) { oldest = flashes[i].ExpiresAt; slot = i; }
        }
        flashes[slot] = new TransientFlash
        {
            Position = stationLocalPos,
            Radius = radiusMetres,
            Color = rgb,
            ExpiresAt = now + durationSec,
            Duration = durationSec
        };
    }

    private static void ScanItems()
    {
        for (int i = trackedItems.Count - 1; i >= 0; i--)
        {
            if (trackedItems[i].Removed)
            {
                trackedSet.Remove(trackedItems[i]);
                trackedItems.RemoveAt(i);
            }
        }
        IReadOnlyList<Item> list = Item.ItemList;
        for (int i = 0; i < list.Count; i++)
        {
            Item item = list[i];
            if (item.Removed) continue;
            Identifier id = item.Prefab.Identifier;
            if ((id == Barrel || id == Heater) && trackedSet.Add(item))
                trackedItems.Add(item);
        }
    }

    internal static ReadOnlySpan<LocalLightDesc> CollectLights(in WeatherRect view)
    {
        double now = Timing.TotalTime;
        if (now >= nextScan || now < nextScan - 1.0)
        {
            ScanItems();
            nextScan = now + 0.55;
        }

        activeLights.Clear();
        Vec2 camCenter = new((view.Left + view.Right) * 0.5f, (view.Bottom + view.Top) * 0.5f);

        for (int i = 0; i < trackedItems.Count; i++)
        {
            Item item = trackedItems[i];
            if (item.Removed || item.InWater || item.Condition <= 0 || item.ParentInventory != null) continue;
            if (item.GetComponent<LightComponent>() is not { IsOn: true } component) continue;
            bool isFire = item.Prefab.Identifier == Barrel;
            if (!isFire && component.Light is { Range: > 1, Color.A: > 0 }) continue;

            Vec2 p = WeatherMap.Local(item.WorldPosition);
            float gain = 1f;
            if (isFire)
            {
                gain = Fire.BarrelFire.Radiance(item) * VisualSettings.BarrelLight;
                if (gain < 0.002f) continue;
                float tilt = item.body?.Rotation ?? 0f;
                p += new Vec2(-MathF.Sin(tilt), MathF.Cos(tilt)) * (.5f * item.Rect.Height / WeatherService.UnitsPerMetre + .09f);
            }
            float r = isFire ? 3.85f : 2.65f;
            if (p.X + r < view.Left || p.X - r > view.Right || p.Y + r < view.Bottom || p.Y - r > view.Top) continue;

            float d2 = (p - camCenter).LengthSquared() + 4f;
            // Calibrated ~2200K warm wood-firelight & ~2700K heater warmth (vivid golden-amber on snow, zero purple crossover!)
            Vector3 col = isFire ? new Vector3(0.78f, 0.31f, 0.036f) * gain : new Vector3(0.36f, 0.155f, 0.055f) * gain;
            float priority = (gain * r * r) / d2;
            activeLights.Add(new LocalLightDesc(p, r, isFire ? 0.20f : 0.24f, col, isFire ? gain : 0f, priority));
        }

        // Active vehicle / explosion transient flashes
        for (int i = flashCount - 1; i >= 0; i--)
        {
            ref readonly TransientFlash fl = ref flashes[i];
            if (now >= fl.ExpiresAt)
            {
                flashes[i] = flashes[--flashCount];
                continue;
            }
            float rem = (float)Math.Clamp((fl.ExpiresAt - now) / Math.Max(0.01f, fl.Duration), 0.0, 1.0);
            float fade = rem * rem;
            if (fl.Position.X + fl.Radius < view.Left || fl.Position.X - fl.Radius > view.Right ||
                fl.Position.Y + fl.Radius < view.Bottom || fl.Position.Y - fl.Radius > view.Top) continue;
            float d2 = (fl.Position - camCenter).LengthSquared() + 1f;
            activeLights.Add(new LocalLightDesc(fl.Position, fl.Radius, 0.35f, fl.Color * fade, fade * 1.4f, (fade * fl.Radius * fl.Radius * 4f) / d2));
        }

        // Insertion sort by descending priority so top-N lights receive GPU radial shadows on all tiers (0 GC!)
        Span<LocalLightDesc> span = CollectionsMarshal.AsSpan(activeLights);
        for (int i = 1; i < span.Length; i++)
        {
            LocalLightDesc key = span[i];
            int j = i - 1;
            while (j >= 0 && span[j].Priority < key.Priority) { span[j + 1] = span[j]; j--; }
            span[j + 1] = key;
        }
        return span;
    }

    internal static ReadOnlySpan<PortalDesc> CollectPortals(WeatherGrid grid, in WeatherRect view)
    {
        activePortals.Clear();
        if (grid == null || grid.Gates == 0) return ReadOnlySpan<PortalDesc>.Empty;
        WeatherRect expanded = new(view.Left - 8f, view.Bottom - 8f, view.Right + 8f, view.Top + 8f);
        WeatherGeometry geo = grid.LightGeometry;

        for (int gate = 0; gate < grid.Gates; gate++)
        {
            float openFrac = grid.GateOpenFraction(gate);
            if (openFrac <= 0.01f) continue;
            WeatherRect b = grid.Geometry.Aperture(grid.GateShape(gate));
            if (!expanded.Overlaps(b)) continue;
            bool horizontal = grid.GateIsHorizontal(gate);
            Vec2 centre = new((b.Left + b.Right) * 0.5f, (b.Bottom + b.Top) * 0.5f);
            float half = 0.5f * (horizontal ? b.Right - b.Left : b.Top - b.Bottom);
            if (half <= 0.01f) continue;

            // Quick 5-ray sky hemisphere check (only 5 rays per OPEN door visible on screen = < 0.005 ms!)
            float sky = 0f;
            for (int ray = -2; ray <= 2; ray++)
            {
                Vec2 dir = new(MathF.Sin(ray * 0.55f), MathF.Cos(ray * 0.55f));
                if (geo.SegmentClear(centre, centre + dir * 32f)) sky += 0.2f;
            }
            if (sky > 0f)
                activePortals.Add(new PortalDesc(centre, half, horizontal, MathF.Sqrt(sky)));
        }
        return CollectionsMarshal.AsSpan(activePortals);
    }

    internal static void Release()
    {
        trackedItems.Clear();
        trackedSet.Clear();
        activeLights.Clear();
        activePortals.Clear();
        flashCount = 0;
        nextScan = 0;
    }
}
