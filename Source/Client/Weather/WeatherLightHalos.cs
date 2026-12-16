using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Barotrauma;
using Barotrauma.Lights;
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
    private static readonly HashSet<LightSource> burners = new(256);
    private static readonly List<Item> trucks = new(32);
    internal static ReadOnlySpan<Item> Trucks => CollectionsMarshal.AsSpan(trucks);
    internal static bool IsBurner(LightSource source) => burners.Contains(source);
    private static readonly TransientFlash[] flashes = new TransientFlash[16];
    private static int flashCount;

    private static readonly Identifier Heater = "opdeco_heater".ToIdentifier();
    private static readonly Identifier Barrel = "barrel_erc".ToIdentifier();
    private static double nextScan;

    // Same compact radial kernel as the local-light shader.
    internal static float Falloff(float radiusSquared)
    {
        float t = Math.Clamp(1f - radiusSquared, 0, 1);
        return t / MathF.Sqrt(1 + 9f * radiusSquared);
    }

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

    internal static void Collect(StationLights lights)
    {
        double now = Timing.TotalTime;
        if (now >= nextScan || now < nextScan - 1.0) {
            ScanItems();
            nextScan = now + .55;
        }
        burners.Clear();
        trucks.Clear();
        for (int i = 0; i < trackedItems.Count; i++) {
            Item item = trackedItems[i];
            if (item.Removed || item.ParentInventory != null) continue;
            if (item.Prefab.Identifier == Truck) {
                if (item.body != null) trucks.Add(item);
                continue;
            }
            if (item.GetComponent<LightComponent>() is not { } component) continue;
            bool fire = item.Prefab.Identifier == Barrel;
            if (!component.IsOn || item.InWater || item.Condition <= 0 ||
                (!fire && component.Light is { Range: > 1, Color.A: > 0 })) continue;
            Vec2 p = WeatherMap.Local(item.WorldPosition);
            if (fire) {
                float tilt = item.body?.DrawRotation ?? 0;
                p += new Vec2(-MathF.Sin(tilt), MathF.Cos(tilt)) * (.5f * item.Rect.Height / WeatherService.UnitsPerMetre + .09f);
                // Only suppress the matching native lamp once its replacement
                // has actually entered this frame's finite emitter batch.
                LightSource source = component.Light;
                if (source != null && !lights.CanReplace(p.X, p.Y,
                    MathF.Max(3.85f, MathF.Max(source.TextureRange, source.Range) / WeatherService.UnitsPerMetre))) continue;
                if (lights.Emit(p, 3.85f, new Vector3(.84f, .34f, .068f) * (Fire.BarrelFire.Radiance(item) * VisualSettings.BarrelLight))
                    && source != null) burners.Add(source);
            } else lights.Emit(p, 2.65f, new Vector3(.40f, .18f, .072f));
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
        burners.Clear();
        flashCount = 0;
        nextScan = 0;
    }
}
