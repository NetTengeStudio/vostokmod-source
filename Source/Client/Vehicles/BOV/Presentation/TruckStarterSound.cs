using System;
using System.IO;
using System.Security.Cryptography;
using Barotrauma;
using Barotrauma.Sounds;
using OpenAL;

namespace Vostok.Vehicles;

internal sealed class TruckStarterSound : Sound
{
    private const string Recording = "818ca72290b02d40765cf2952910abf2a7d1f6bf4f8a8cdc675fbdf5b4c99af0";
    private readonly short[] samples, muffled;
    private readonly float[] levels;
    public override double? DurationSeconds => (double)samples.Length / SampleRate;

    internal static void Load(string path, out Sound crank, out Sound catchSound)
    {
        crank = catchSound = null;
        try
        {
            if (!File.Exists(path)) throw new FileNotFoundException("starter recording missing");
            using (var file = File.OpenRead(path))
                if (!SHA256.HashData(file).AsSpan().SequenceEqual(Convert.FromHexString(Recording)))
                    throw new InvalidDataException("unknown starter recording, check cue points");
            using Sound source = GameMain.SoundManager.LoadSound(path, true);
            short[] take = new short[115200];
            if (source == null || source.SampleRate != 48000 || source.ALFormat != Al.FormatMono16 ||
                source.FillStreamBuffer(0, take) != take.Length) throw new InvalidDataException("incomplete starter recording");
            crank = new TruckStarterSound(source, take.AsSpan(1390 * 48, 480 * 48), 32);
            catchSound = new TruckStarterSound(source, take.AsSpan(1870 * 48), 1);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            crank?.Dispose(); crank = null;
            Vostok.Core.ModLog.Warning("c4310 starter unavailable: " + ex.Message);
        }
    }

    private TruckStarterSound(Sound original, ReadOnlySpan<short> take, float gain)
        : base(original.Owner, original.Filename, false, true, original.XElement, false)
    {
        SampleRate = original.SampleRate; ALFormat = original.ALFormat;
        samples = new short[take.Length]; muffled = new short[take.Length];
        levels = new float[(take.Length + 4409) / 4410];
        float[] pcm = new float[take.Length];
        for (int i = 0; i < take.Length; i++)
        {
            float fade = MathF.Min(1, Math.Min(i, take.Length - 1 - i) / 240f);
            pcm[i] = Math.Clamp(take[i] * (gain / 32768f) * fade, -1, 1);
            levels[i / 4410] = MathF.Max(levels[i / 4410], MathF.Abs(pcm[i]));
        }
        CastBuffer(pcm, samples, pcm.Length);
        new LowpassFilter(SampleRate, 600).Process(pcm);
        CastBuffer(pcm, muffled, pcm.Length);
        lock (Owner.loadedSounds) Owner.loadedSounds.Add(this);
    }

    public override int FillStreamBuffer(int samplePos, short[] buffer)
    {
        int start = Math.Clamp(samplePos / sizeof(short), 0, samples.Length);
        int count = Math.Min(buffer.Length, samples.Length - start);
        samples.AsSpan(start, count).CopyTo(buffer);
        return count;
    }

    public override float GetAmplitudeAtPlaybackPos(int samplePos) =>
        (uint)samplePos < (uint)samples.Length ? levels[samplePos / 4410] : 0;

    public override void InitializeAlBuffers() { if (buffers != null) FillAlBuffers(); }
    public override void FillAlBuffers()
    {
        buffers ??= new SoundBuffers(this);
        if (!buffers.RequestAlBuffers()) return;
        Al.BufferData(buffers.AlBuffer, ALFormat, samples, samples.Length * sizeof(short), SampleRate);
        Al.BufferData(buffers.AlMuffledBuffer, ALFormat, muffled, muffled.Length * sizeof(short), SampleRate);
        if (Al.GetError() != Al.NoError) Vostok.Core.ModLog.Once("c4310 starter buffer upload failed");
    }
}
