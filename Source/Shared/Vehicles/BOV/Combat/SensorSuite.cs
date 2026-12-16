using System;
using System.IO;
using System.Xml.Linq;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Physics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Combat;

internal enum SensorMount : byte { Hull, Turret }

internal sealed class SensorSuiteSpec
{
    internal static readonly SensorSuiteSpec None = new();
    internal readonly SightSpec Sight;
    internal readonly TrackerSpec Tracker;
    internal readonly RadarSpec Radar;
    internal readonly WarningSpec Warning;
    internal readonly SensorMount SightMount, RadarMount;
    internal readonly VehicleModuleId SightModule, RadarModule, WarningModule;
    internal readonly float CueSeconds, CueScanSeconds;

    private SensorSuiteSpec() { }

    internal SensorSuiteSpec(XElement e)
    {
        if (e == null) return;
        if (e.Element("Sight") is { } sight)
        {
            Sight = new SightSpec(sight);
            SightMount = Mount(sight);
            SightModule = Module(sight, VehicleModuleId.Optics);
            if (e.Element("Tracker") is { } tracker) Tracker = new TrackerSpec(tracker);
        }
        else if (e.Element("Tracker") != null) throw new InvalidDataException("An optical tracker needs a sight");
        if (e.Element("Radar") is { } radar)
        {
            Radar = new RadarSpec(radar);
            RadarMount = Mount(radar);
            RadarModule = Module(radar, VehicleModuleId.Radar);
        }
        if (e.Element("Warning") is { } warning)
        {
            Warning = new WarningSpec(warning);
            WarningModule = Module(warning, VehicleModuleId.WarningReceiver);
        }
        if (e.Element("RadarCue") is { } cue)
        {
            if (Radar == null || Sight == null || Tracker == null) throw new InvalidDataException("Radar cueing requires a radar and an optical tracker");
            CueSeconds = VehicleModelData.Number(cue, "timeoutSeconds", .5f, 30f);
            CueScanSeconds = VehicleModelData.Number(cue, "scanSeconds", .1f, CueSeconds);
        }
    }

    internal bool Any => Sight != null || Radar != null || Warning != null;

    internal bool Uses(VehicleModuleId module) =>
        Sight != null && SightModule == module || Radar != null && RadarModule == module || Warning != null && WarningModule == module;

    private static SensorMount Mount(XElement e) => ((string)e.Attribute("mount") ?? "hull") switch
    {
        "hull" => SensorMount.Hull,
        "turret" => SensorMount.Turret,
        _ => throw new InvalidDataException("Unknown sensor mount")
    };

    private static VehicleModuleId Module(XElement e, VehicleModuleId fallback)
    {
        string name = (string)e.Attribute("module");
        if (name == null) return fallback;
        if (!Enum.TryParse(name, out VehicleModuleId module) || module >= VehicleModuleId.Count) throw new InvalidDataException("Unknown sensor module " + name);
        return module;
    }
}

internal sealed class SensorSuite
{
    internal readonly SensorSuiteSpec Spec;
    internal SightState Sight;
    internal TrackState Track;
    internal readonly RadarState Radar = new();
    internal readonly WarningState Warnings = new();
    internal EmitterFlags Emitting;
    internal uint EmitterTarget, Revision;
    internal float SightHealth = 1f, RadarHealth = 1f, WarningHealth = 1f;
    internal bool Powered = true, RadarEnabled;
    internal int BeamHolders;
    internal int DesignatorHolders;
    internal ushort CuedTrack;

    internal SensorSuite(SensorSuiteSpec spec)
    {
        Spec = spec ?? SensorSuiteSpec.None;
        if (Spec.Sight != null) Sight.Zoom = Spec.Sight.OpticalZoom;
        RadarEnabled = Spec.Radar?.Active ?? false;
    }

    internal void Reset()
    {
        Sight = default;
        if (Spec.Sight != null) Sight.Zoom = Spec.Sight.OpticalZoom;
        Track = default; Radar.Clear(); Warnings.Clear(); Emitting = EmitterFlags.None; EmitterTarget = 0; BeamHolders = 0; DesignatorHolders = 0; CuedTrack = 0;
        RadarEnabled = Spec.Radar?.Active ?? false; Revision++;
    }
}
