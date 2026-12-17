using System;
using System.IO;
using Barotrauma;
using Barotrauma.Sounds;
using Vostok.Vehicles.Core;
namespace Vostok.Vehicles;

internal sealed class VehicleEngineSoundBank : IDisposable
{
    internal readonly Sound[] Loops = new Sound[VehicleAudioProfile.LoopCount];
    internal readonly Sound Crank, StartExterior, StartInterior, TyreSlip;
    internal readonly float TyreSlipRange;
    internal readonly EngineRpmBand[] EngineBands;
    internal readonly Sound[] EngineTonal, EngineTexture;
    private readonly System.Collections.Generic.Dictionary<string, Sound[]> oneShots = new(StringComparer.Ordinal);
    private uint pick = 0x9e3779b9;
    internal VehicleEngineSoundBank(VehicleAudioProfile profile, bool truck = false)
    {
        EngineBands = profile.EngineBands;
        EngineTonal = new Sound[EngineBands.Length]; EngineTexture = new Sound[EngineBands.Length];
        try
        {
            for (int i = 0; i < EngineBands.Length; i++)
            { EngineTonal[i] = Load(profile.EngineTonal[i]); EngineTexture[i] = Load(profile.EngineTexture[i]); }
            for (int i = 0; i < Loops.Length; i++) Loops[i] = Load(profile.Loops[i]);
            if (truck) TruckStarterSound.Load(profile.StartExterior, out Crank, out StartExterior);
            else StartExterior = Load(profile.StartExterior);
            StartInterior = Load(profile.StartInterior);
            TyreSlip = Load(profile.TyreSlip);
            TyreSlipRange = profile.TyreSlipRange;
            foreach (string name in VehicleAudioProfile.OneShotNames)
                if (profile.OneShot(name) is { } paths) oneShots.Add(name, Array.ConvertAll(paths, Load));
        }
        catch { Dispose(); throw; }
    }
    internal bool HasOneShot(string name) => oneShots.TryGetValue(name, out Sound[] sounds) && sounds != null;
    internal Sound OneShot(string name)
    {
        if (!oneShots.TryGetValue(name, out Sound[] sounds) || sounds == null) return null;
        if (sounds.Length == 1) return sounds[0];
        pick ^= pick << 13; pick ^= pick >> 17; pick ^= pick << 5;
        return sounds[pick % (uint)sounds.Length];
    }
    private static Sound Load(string path)
    {
        if (path == null) return null;
        if (!File.Exists(path)) throw new FileNotFoundException("Vehicle audio resource is missing", path);
        return GameMain.SoundManager.LoadSound(path);
    }
    public void Dispose()
    {
        foreach (Sound sound in Loops) sound?.Dispose();
        foreach (Sound sound in EngineTonal) sound?.Dispose();
        foreach (Sound sound in EngineTexture) sound?.Dispose();
        Crank?.Dispose(); StartExterior?.Dispose(); StartInterior?.Dispose(); TyreSlip?.Dispose();
        foreach (Sound[] sounds in oneShots.Values) foreach (Sound sound in sounds) sound?.Dispose();
        oneShots.Clear();
    }
}
