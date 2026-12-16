using Barotrauma;
using Vostok.Vehicles.Core;

namespace Vostok.Vehicles.Physics;

internal enum RecoilStation : byte { MainGun, Commander, AutomaticMain, AutomaticCoaxial, Count }

internal sealed class VehicleRecoil
{
    internal const float PintleStrokeMetres = .012f;
    private readonly RecoilChannel[] channels = new RecoilChannel[(int)RecoilStation.Count];
    private readonly RecoilSpec cannon;
    private readonly float strokeDisplay;

    internal VehicleRecoil(VehicleTacticalSpec spec)
    {
        cannon = RecoilSpec.Cannon(spec.RecoilFrequency);
        strokeDisplay = spec.RecoilStroke;
    }

    private RecoilSpec Spec(RecoilStation station) => station switch
    {
        RecoilStation.MainGun => cannon,
        RecoilStation.Commander => RecoilSpec.Pintle,
        _ => RecoilSpec.Automatic
    };

    internal void Fire(RecoilStation station, float impulse) =>
        channels[(int)station].Kick(Timing.TotalTime, Spec(station), impulse);

    internal float Fraction(RecoilStation station) => channels[(int)station].Displacement(Timing.TotalTime, Spec(station));

    internal float TubeDisplay(bool automaticMain) =>
        Fraction(automaticMain ? RecoilStation.AutomaticMain : RecoilStation.MainGun) * strokeDisplay;

    internal void Clear()
    {
        for (int i = 0; i < channels.Length; i++) channels[i].Clear();
    }

    internal static VehicleRecoil Of(Item item) => item?.GetComponent<VostokVehicleComponent>()?.Tactical.Recoil;

    internal static float Tube(Item item) =>
        item?.GetComponent<VostokVehicleComponent>() is { } tracked
            ? tracked.Tactical.Recoil.TubeDisplay(tracked.Tactical.Automatic(VehicleAutomaticStation.Main) != null) : 0f;
}
