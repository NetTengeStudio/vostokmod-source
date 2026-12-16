using System;
using System.IO;
using System.Xml.Linq;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Rotorcraft;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Combat;

internal enum LauncherMount : byte { Bore, Erecting, Elevating }

internal enum LaunchSignature : byte { Gun, Backblast, Cold }

internal enum LaunchBlock : byte { None, Stowed, Deploying, Moving, Empty, Reloading, Cooldown, Unpowered, DriveFailed, Elevation, Crew, Guiding, Alignment, Tracking }

internal sealed class LauncherSpec
{
    internal const int MaximumTubes = 8;
    internal readonly string Name, NameRu, Ammunition;
    internal readonly LauncherMount Mount;
    internal readonly LaunchSignature Signature;
    internal readonly bool Turret;
    internal readonly Vector3 Pivot;
    internal readonly Vector3[] Tubes;
    internal readonly float DeploySeconds, StowedElevation, DeployedElevation, MinimumElevation, MaximumElevation, ElevationRate;
    internal readonly float ReloadSeconds, IntervalSeconds, LaunchSpeed, ReloadSpeed, TubeLength;
    internal readonly int Guided;
    internal readonly bool ReloadStowed, RequireTrack, FollowSight;
    internal readonly float LaunchAlignment;

    internal LauncherSpec(XElement e)
    {
        Name = VehicleModelData.Text(e, "name"); NameRu = VehicleModelData.Text(e, "nameRu"); Ammunition = VehicleModelData.Text(e, "ammunition");
        Mount = ((string)e.Attribute("mount") ?? "bore") switch
        {
            "bore" => LauncherMount.Bore, "erecting" => LauncherMount.Erecting, "elevating" => LauncherMount.Elevating,
            _ => throw new InvalidDataException("Unknown launcher mount")
        };
        Signature = ((string)e.Attribute("signature") ?? "backblast") switch
        {
            "gun" => LaunchSignature.Gun, "backblast" => LaunchSignature.Backblast, "cold" => LaunchSignature.Cold,
            _ => throw new InvalidDataException("Unknown launch signature")
        };
        Turret = ((string)e.Attribute("on") ?? "turret") switch { "turret" => true, "hull" => false, _ => throw new InvalidDataException("Unknown launcher base") };
        Pivot = new Vector3(VehicleModelData.Number(e, "x", -2000f, 2000f), VehicleModelData.Number(e, "y", -2000f, 2000f), VehicleModelData.Number(e, "z", -2000f, 2000f));
        var tubes = new System.Collections.Generic.List<Vector3>();
        foreach (XElement tube in e.Elements("Tube"))
            tubes.Add(new Vector3(VehicleModelData.Number(tube, "x", -2000f, 2000f), VehicleModelData.Number(tube, "y", -2000f, 2000f), VehicleModelData.Number(tube, "z", -2000f, 2000f)));
        if (tubes.Count is < 1 or > MaximumTubes) throw new InvalidDataException("A launcher needs one to eight tubes");
        Tubes = tubes.ToArray();
        DeploySeconds = VehicleModelData.Number(e, "deploySeconds", 0f, 60f);
        StowedElevation = Radians(e, "stowedDegrees", -30f, 90f);
        DeployedElevation = Radians(e, "deployedDegrees", -30f, 90f);
        MinimumElevation = Radians(e, "minimumDegrees", -30f, 90f);
        MaximumElevation = Radians(e, "maximumDegrees", -30f, 90f);
        ElevationRate = Radians(e, "elevationDegreesPerSecond", 0f, 180f);
        ReloadSeconds = VehicleModelData.Number(e, "reloadSeconds", 1f, 600f);
        IntervalSeconds = VehicleModelData.Number(e, "intervalSeconds", 0f, 30f);
        LaunchSpeed = VehicleModelData.Number(e, "launchSpeedMetres", 0f, 40f);
        ReloadSpeed = VehicleModelData.Number(e, "reloadSpeedMetres", 0f, 40f);
        ReloadStowed = (bool?)e.Attribute("reloadStowed") ?? true;
        RequireTrack = (bool?)e.Attribute("requireTrack") ?? false;
        FollowSight = (bool?)e.Attribute("followSight") ?? false;
        LaunchAlignment = e.Attribute("launchAlignmentDegrees") == null ? .5f * MathF.PI / 180f : Radians(e, "launchAlignmentDegrees", .05f, 15f);
        Guided = VehicleModelData.Integer(e, "guided", 0, MaximumTubes);
        TubeLength = VehicleModelData.Number(e, "tubeLength", 10f, 2000f);
        if (MinimumElevation > MaximumElevation || Mount == LauncherMount.Elevating && !(ElevationRate > 0f) ||
            FollowSight && (!Turret || Mount != LauncherMount.Elevating))
            throw new InvalidDataException("Launcher elevation limits are inverted or the drive has no rate");
    }

    internal int Count => Tubes.Length;

    private static float Radians(XElement e, string name, float min, float max) => VehicleModelData.Number(e, name, min, max) * MathF.PI / 180f;
}

internal struct LauncherState
{
    internal float Deploy, Elevation, ElevationCommand, Reload, Cooldown;
    internal byte Ready;
    internal bool Commanded, Initialised;

    internal readonly int ReadyCount => System.Numerics.BitOperations.PopCount(Ready);
}

internal struct LauncherInput
{
    internal int Stock, Guiding;
    internal float Speed, DriveHealth, Dt;
    internal bool Powered, Crew, Tracking;
}

internal static class MissileLauncher
{
    internal const float WorkingDrive = .25f;

    internal static float AimElevation(in Attitude mount, Vector3 line) =>
        MathF.Atan2(Vector3.Dot(line, mount.Up), Vector3.Dot(line, mount.Forward));

    internal static float AimAzimuth(in Attitude hull, Vector3 line) =>
        MathF.Atan2(Vector3.Dot(line, hull.Left), Vector3.Dot(line, hull.Forward));

    internal static bool Aligned(in Attitude mount, float elevation, Vector3 line, float tolerance)
    {
        float length = line.LengthSquared();
        if (!mount.IsFinite || !float.IsFinite(elevation) || !float.IsFinite(length) || !(length > 1e-8f)) return false;
        Vector3 axis = mount.Forward * MathF.Cos(elevation) + mount.Up * MathF.Sin(elevation);
        return Vector3.Dot(axis, line) >= MathF.Sqrt(length) * MathF.Cos(tolerance);
    }

    internal static byte Full(LauncherSpec spec) => (byte)((1 << spec.Count) - 1);

    internal static bool Step(LauncherSpec spec, ref LauncherState state, in LauncherInput input)
    {
        if (!(input.Dt > 0f) || !float.IsFinite(input.Dt)) return false;
        bool changed = false;
        if (!state.Initialised)
        {
            state.Initialised = true;
            state.Ready = Load(spec, 0, input.Stock);
            state.Elevation = state.ElevationCommand = spec.StowedElevation;
            changed = true;
        }
        state.Cooldown = MathF.Max(0f, state.Cooldown - input.Dt);
        bool driven = input.Powered && input.DriveHealth >= WorkingDrive;
        if (state.Ready == 0 && state.Commanded && input.Stock > 0 && spec.ReloadStowed) { state.Commanded = false; changed = true; }
        float before = state.Deploy;
        if (spec.Mount == LauncherMount.Bore) state.Deploy = 1f;
        else if (spec.DeploySeconds <= 0f) { if (driven) state.Deploy = state.Commanded ? 1f : 0f; }
        else if (driven)
        {
            float rate = input.Dt / spec.DeploySeconds * Math.Clamp(input.DriveHealth, 0f, 1f);
            state.Deploy = Math.Clamp(state.Deploy + (state.Commanded ? rate : -rate), 0f, 1f);
        }
        changed |= (before < 1f) != (state.Deploy < 1f) || (before > 0f) != (state.Deploy > 0f);
        float previous = state.Elevation;
        state.Elevation = spec.Mount switch
        {
            LauncherMount.Erecting => MathHelper.Lerp(spec.StowedElevation, spec.DeployedElevation, state.Deploy),
            LauncherMount.Elevating => Drive(spec, state, input, driven),
            _ => state.Elevation
        };
        changed |= MathF.Abs(state.Elevation - previous) > .01f;
        changed |= Reload(spec, ref state, in input);
        return changed;
    }

    private static float Drive(LauncherSpec spec, in LauncherState state, in LauncherInput input, bool driven)
    {
        if (!driven) return state.Elevation;
        float target = state.Deploy >= 1f && state.Commanded ? Math.Clamp(state.ElevationCommand, spec.MinimumElevation, spec.MaximumElevation) : spec.StowedElevation;
        float step = spec.ElevationRate * Math.Clamp(input.DriveHealth, 0f, 1f) * input.Dt;
        return state.Elevation + Math.Clamp(target - state.Elevation, -step, step);
    }

    private static bool Reload(LauncherSpec spec, ref LauncherState state, in LauncherInput input)
    {
        int ready = state.ReadyCount;
        bool possible = ready < spec.Count && input.Stock > ready && input.Crew && input.Speed <= spec.ReloadSpeed &&
            (!spec.ReloadStowed || state.Deploy <= 0f && !state.Commanded && (spec.Mount != LauncherMount.Elevating || MathF.Abs(state.Elevation - spec.StowedElevation) < .02f));
        if (!possible)
        {
            if (state.Reload <= 0f) return false;
            state.Reload = 0f;
            return true;
        }
        bool started = state.Reload <= 0f;
        if (started) state.Reload = 1f;
        float before = state.Reload;
        state.Reload = MathF.Max(0f, state.Reload - input.Dt / spec.ReloadSeconds);
        if (state.Reload > 0f) return started || (int)(before * 20f) != (int)(state.Reload * 20f);
        state.Ready = Load(spec, state.Ready, Math.Min(input.Stock, ready + 1));
        return true;
    }

    private static byte Load(LauncherSpec spec, byte ready, int rounds)
    {
        for (int tube = 0; tube < spec.Count && System.Numerics.BitOperations.PopCount(ready) < rounds; tube++) ready |= (byte)(1 << tube);
        return ready;
    }

    internal static LaunchBlock Block(LauncherSpec spec, in LauncherState state, in LauncherInput input, float aimElevation)
    {
        if (!input.Crew) return LaunchBlock.Crew;
        if (spec.Mount != LauncherMount.Bore && !state.Commanded) return LaunchBlock.Stowed;
        if (state.Deploy < 1f) return LaunchBlock.Deploying;
        if (state.Ready == 0) return state.Reload > 0f ? LaunchBlock.Reloading : LaunchBlock.Empty;
        if (state.Cooldown > 0f) return LaunchBlock.Cooldown;
        if (!input.Powered) return LaunchBlock.Unpowered;
        if (input.DriveHealth < WorkingDrive && spec.Mount != LauncherMount.Bore) return LaunchBlock.DriveFailed;
        if (input.Speed > spec.LaunchSpeed) return LaunchBlock.Moving;
        if (spec.Guided > 0 && input.Guiding >= spec.Guided) return LaunchBlock.Guiding;
        if (spec.RequireTrack && !input.Tracking) return LaunchBlock.Tracking;
        if (spec.Mount != LauncherMount.Bore && (aimElevation < spec.MinimumElevation - .02f || aimElevation > spec.MaximumElevation + .02f)) return LaunchBlock.Elevation;
        if (spec.Mount == LauncherMount.Elevating && MathF.Abs(state.Elevation - aimElevation) > spec.LaunchAlignment) return LaunchBlock.Alignment;
        return LaunchBlock.None;
    }

    internal static int Take(LauncherSpec spec, ref LauncherState state)
    {
        for (int tube = 0; tube < spec.Count; tube++)
        {
            byte bit = (byte)(1 << tube);
            if ((state.Ready & bit) == 0) continue;
            state.Ready &= (byte)~bit;
            state.Cooldown = spec.IntervalSeconds;
            return tube;
        }
        return -1;
    }

    internal static void Lose(ref LauncherState state, int stock)
    {
        while (state.ReadyCount > Math.Max(0, stock))
            state.Ready &= (byte)(state.Ready - 1);
    }
}
