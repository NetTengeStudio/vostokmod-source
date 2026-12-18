using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;
using Vostok.Core;

namespace Vostok.Weather;

// Supplemental emitters that have no native light volume.
internal static class WeatherLightHalos
{
    private struct TransientFlash
    {
        internal Vec2 Position;
        internal float Radius;
        internal Vector3 Color;
        internal double ExpiresAt;
        internal float Duration;
    }

    private static readonly List<Item> trackedItems = new(256);
    private static readonly HashSet<Item> trackedSet = new(256);
    private static readonly Identifier Truck = "bovc4310".ToIdentifier();
    private static readonly List<Item> trucks = new(32);
    internal static ReadOnlySpan<Item> Trucks => CollectionsMarshal.AsSpan(trucks);
    private static readonly TransientFlash[] flashes = new TransientFlash[16];
    private static int flashCount;

    private static readonly Identifier Heater = "opdeco_heater".ToIdentifier();
    private static readonly Identifier Barrel = "barrel_erc".ToIdentifier();
    private static double nextScan;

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
            if ((id == Barrel || id == Heater || id == Truck) && trackedSet.Add(item))
                trackedItems.Add(item);
        }
    }

    // Only count a native light as owning room illumination if it actually emits radial light (Range > 1 and Alpha > 0).
    // Vanilla opdeco_heater has a sprite-only LightComponent (range=0, alpha=0) and must receive warm room lighting here!
    internal static bool NativeOwns(Item item, out bool requested)
    {
        requested = false;
        var components = item.Components;
        for (int i = 0; i < components.Count; i++)
        {
            if (components[i] is not LightComponent light) continue;
            requested |= light.IsOn;
            if (light.Light != null && light.Light.Range > 1f && light.Light.Color.A > 0) return true;
        }
        return false;
    }

    internal static void Collect(StationLights lights)
    {
        double now = Timing.TotalTime;
        if (now >= nextScan || now < nextScan - 1.0) {
            ScanItems();
            nextScan = now + .55;
        }
        trucks.Clear();
        for (int i = 0; i < trackedItems.Count; i++) {
            Item item = trackedItems[i];
            if (item.Removed || item.ParentInventory != null) continue;
            if (item.Prefab.Identifier == Truck) {
                if (item.body != null) trucks.Add(item);
                continue;
            }
            bool fire = item.Prefab.Identifier == Barrel;
            if (fire) {
                float radiance = Fire.BarrelFire.Radiance(item);
                if (radiance <= 0.01f && !item.InWater && item.Condition > 0) {
                    var lightComp = item.GetComponent<LightComponent>();
                    var decon = item.GetComponent<Deconstructor>();
                    if ((lightComp != null && lightComp.IsOn) || (decon != null && decon.IsActive))
                        radiance = 0.85f + 0.12f * MathF.Sin((float)now * 6.3f + item.ID * 2.1f);
                }
                if (item.InWater || item.Condition <= 0 || radiance <= 0.01f) continue;
                Vector2 metres = (item.DrawPosition - WeatherMap.DrawFrame) / WeatherService.UnitsPerMetre;
                Vec2 p = new(metres.X, metres.Y);
                float tilt = item.body?.DrawRotation ?? 0;
                p += new Vec2(-MathF.Sin(tilt), MathF.Cos(tilt)) * (.5f * item.Rect.Height / WeatherService.UnitsPerMetre + .14f);
                lights.Emit(p, 4.6f, new Vector3(0.82f, .36f, .10f) * (radiance * VisualSettings.BarrelLight));
                continue;
            }
            if (item.InWater || item.Condition <= 0 || NativeOwns(item, out bool requested) || !requested) continue;
            {
                Vector2 metres = (item.DrawPosition - WeatherMap.DrawFrame) / WeatherService.UnitsPerMetre;
                Vec2 p = new(metres.X, metres.Y);
                float pulse = 0.95f + 0.05f * MathF.Sin((float)now * 1.25f + item.ID * 1.7f);
                lights.Emit(p, 3.6f, new Vector3(0.50f, 0.22f, 0.075f) * pulse);
            }
        }
        for (int i = flashCount - 1; i >= 0; i--) {
            ref readonly TransientFlash fl = ref flashes[i];
            if (now >= fl.ExpiresAt) {
                flashes[i] = flashes[--flashCount];
                continue;
            }
            float rem = (float)Math.Clamp((fl.ExpiresAt - now) / fl.Duration, 0, 1);
            lights.Emit(fl.Position, fl.Radius, fl.Color * (rem * rem));
        }
    }

    internal static void Release()
    {
        trackedItems.Clear();
        trackedSet.Clear();
        trucks.Clear();
        flashCount = 0;
        nextScan = 0;
    }
}
