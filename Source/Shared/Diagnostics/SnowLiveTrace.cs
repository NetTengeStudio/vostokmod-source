using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using Barotrauma;
using Vostok.Core;
using Vostok.Weather;
#if CLIENT
using Microsoft.Xna.Framework.Graphics;
#endif

namespace Vostok.Diagnostics;

// Voluntary live capture. Keep all I/O out of the physics and drawing loops.
internal static class SnowLiveTrace
{
    private const int CharacterBudget = 2 * 1024 * 1024;
    private static StringBuilder rows;
    private static string folder;
    private static double deadline, nextFrame;
    private static int step, frame;
#if CLIENT
    private static double nextRenderState;
    private static bool sampleRenderState;
    private struct ContactTrace
    {
        internal int Id, Step, SurfaceFrame;
        internal Vec2 Position;
        internal long ContactTicks, DeformationTicks;
        internal bool IssuedVisual, IssuedDeformation;
    }

    private static readonly ContactTrace[] contacts = new ContactTrace[64];
    private static int contactSerial;
#endif
    internal static bool Active => rows != null;
    internal static bool SampleStep => Active && step % 4 == 0;
    internal static bool SampleFrame { get; private set; }
    internal static string Folder => folder;

    internal static string Start(float seconds)
    {
        Finish("restarted");
        string root = Environment.GetEnvironmentVariable("VOSTOK_SNOW_RECORD_DIR");
        if (string.IsNullOrWhiteSpace(root))
            root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Vostok", "SnowSessions");
        folder = Path.Combine(Path.GetFullPath(root), $"{DateTime.UtcNow:yyyyMMdd-HHmmss-fffffff}-{Environment.ProcessId}");
        Directory.CreateDirectory(folder);
        step = frame = 0;
#if CLIENT
        Array.Clear(contacts);
        nextRenderState = 0;
        sampleRenderState = false;
#endif
        SampleFrame = false;
        nextFrame = 0;
        deadline = Timing.TotalTime + seconds;
        rows = new StringBuilder(128 * 1024);
        rows.AppendLine("seconds\tstep\tframe\tstage\tvalues");
        Write("session", $"authority={WeatherService.Authority} game={GameMain.Version} gameMvid={typeof(GameMain).Module.ModuleVersionId} farseerMvid={typeof(FarseerPhysics.Dynamics.World).Module.ModuleVersionId} modMvid={typeof(SnowLiveTrace).Module.ModuleVersionId} mod={typeof(SnowLiveTrace).Assembly.Location} package={ModAssets.Root} map={Submarine.MainSub?.Info?.Name} epoch={WeatherService.Epoch} config={WeatherService.Config?.Fingerprint} pack={SnowRuntime.Topology?.LayoutHash} unitsPerMetre={WeatherService.UnitsPerMetre}");
        string loadedPath = typeof(SnowLiveTrace).Assembly.Location;
        if (!string.IsNullOrEmpty(loadedPath)) FileAsset(loadedPath);
        Asset("PluginInfo.xml");
        Asset("filelist.xml");
        Asset("Windows/Client/VostokModClient.dll");
        Asset("Windows/Server/VostokModServer.dll");
        Asset("Content/Weather/weather.xml");
        return folder;
    }

    internal static void Asset(string path)
    {
        if (!Active) return;
        try
        {
            FileAsset(ModAssets.Resolve(path));
        }
        catch (Exception error) { Write("asset.error", $"path={path} error={error.Message}"); }
    }

    private static void FileAsset(string path)
    {
        try
        {
            using FileStream asset = File.OpenRead(path);
            Write("asset", $"path={path} bytes={asset.Length} utc={File.GetLastWriteTimeUtc(path):O} sha256={Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(asset))}");
        }
        catch (Exception error) { Write("asset.error", $"path={path} error={error.Message}"); }
    }

    internal static void BeforeStep(float dt)
    {
        if (!Active) return;
        if (Timing.TotalTime >= deadline || rows.Length >= CharacterBudget)
        {
            Finish(rows.Length >= CharacterBudget ? "buffer limit" : "duration reached");
            return;
        }
        step++;
        if (SampleStep)
            Write("World.Step.before", $"dt={dt:F4} active={WeatherService.Active} synchronized={WeatherService.Synchronized} ready={SnowRuntime.Ready} frameX={WeatherMap.Frame.X:F2} frameY={WeatherMap.Frame.Y:F2}");
    }

    internal static void BeginFrame()
    {
        if (Active) frame++;
#if CLIENT
        sampleRenderState = Active && Timing.TotalTime >= nextRenderState;
        if (sampleRenderState) nextRenderState = Timing.TotalTime + .5;
#endif
        SampleFrame = Active && Timing.TotalTime >= nextFrame;
        if (!SampleFrame) return;
        if (Timing.TotalTime >= deadline || rows.Length >= CharacterBudget)
        {
            Finish(rows.Length >= CharacterBudget ? "buffer limit" : "duration reached");
            return;
        }
        nextFrame = Timing.TotalTime + .12;
    }

#if CLIENT
    internal static void RenderState(string stage, GraphicsDevice device)
    {
        if (!Active || !sampleRenderState) return;
        var viewport = device.Viewport;
        var bindings = device.GetRenderTargets();
        string targets = bindings.Length == 0 ? "backbuffer" : string.Join(",", Array.ConvertAll(bindings, binding =>
            binding.RenderTarget is RenderTarget2D rt ? $"{GraphicsId(rt)}:{rt.Width}x{rt.Height}:{rt.RenderTargetUsage}" : GraphicsId(binding.RenderTarget)));
        var blend = device.BlendState;
        Write("render.state", $"pass={stage} targets={targets} viewport={viewport.X},{viewport.Y},{viewport.Width},{viewport.Height},{viewport.MinDepth},{viewport.MaxDepth} scissor={device.ScissorRectangle} blend={blend?.ColorSourceBlend}/{blend?.ColorDestinationBlend}/{blend?.AlphaSourceBlend}/{blend?.AlphaDestinationBlend} blendFactor={device.BlendFactor} depth={device.DepthStencilState?.DepthBufferEnable}/{device.DepthStencilState?.DepthBufferWriteEnable}/{device.DepthStencilState?.StencilEnable} raster={device.RasterizerState?.CullMode}/{device.RasterizerState?.ScissorTestEnable} s0={Sampler(device.SamplerStates[0])} s1={Sampler(device.SamplerStates[1])} t0={GraphicsId(device.Textures[0])} t1={GraphicsId(device.Textures[1])} indices={GraphicsId(device.Indices)} revision={SnowRuntime.Field?.Revision} preview={(SnowRuntime.Field?.HasActivePrediction == true ? 1 : 0)}");
    }

    private static string GraphicsId(GraphicsResource resource) =>
        resource == null ? "none" : $"{resource.Name ?? resource.GetType().Name}@{System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(resource):x}";

    private static string Sampler(SamplerState sampler) =>
        sampler == null ? "none" : $"{sampler.Filter}/{sampler.AddressU}/{sampler.AddressV}";

    internal static int Contact(int actor, LimbType limb, Vec2 point)
    {
        if (!Active) return 0;
        int id = ++contactSerial;
        ref ContactTrace contact = ref contacts[id & (contacts.Length - 1)];
        contact = new ContactTrace { Id = id, Step = step, Position = point, ContactTicks = Stopwatch.GetTimestamp() };
        Write("contact.observed", $"id={id} actor={actor} limb={limb} x={point.X:F4} y={point.Y:F4}");
        return id;
    }

    internal static void ContactLoaded(int id, float force)
    {
        ref ContactTrace contact = ref contacts[id & (contacts.Length - 1)];
        if (!Active || id == 0 || contact.Id != id) return;
        Write("contact.confirmed", $"id={id} forceN={force:F2} elapsedMs={Milliseconds(contact.ContactTicks):F3}");
    }

    internal static void Deformation(int id, float volume, ulong authority, ulong prediction)
    {
        ref ContactTrace contact = ref contacts[id & (contacts.Length - 1)];
        if (!Active || contact.Id != id || contact.DeformationTicks != 0) return;
        contact.DeformationTicks = Stopwatch.GetTimestamp();
        Write("contact.deformed", $"id={id} volume={volume:F7} auth={authority} preview={prediction} elapsedMs={Milliseconds(contact.ContactTicks):F3}");
    }

    internal static void Emission(int id, int count)
    {
        ref ContactTrace contact = ref contacts[id & (contacts.Length - 1)];
        if (!Active || contact.Id != id) return;
        Write("contact.emitted", $"id={id} count={count} elapsedMs={Milliseconds(contact.ContactTicks):F3}");
    }

    internal static void SurfaceSubmitted(in WeatherRect view, int section, ulong authority, ulong prediction)
    {
        if (!Active) return;
        foreach (ref ContactTrace contact in contacts.AsSpan())
        {
            if (contact.Id == 0 || step - contact.Step > 45 || contact.SurfaceFrame == frame ||
                !view.Contains(contact.Position.X, contact.Position.Y) ||
                section != (int)MathF.Floor(contact.Position.X / 4f)) continue;
            bool hasDeformation = contact.DeformationTicks != 0;
            if (contact.IssuedVisual && (!hasDeformation || contact.IssuedDeformation)) continue;
            contact.SurfaceFrame = frame;
            contact.IssuedVisual = true;
            contact.IssuedDeformation = hasDeformation;
            Write("contact.surface_submitted", $"id={contact.Id} section={section} authStamp={authority} previewStamp={prediction} deformed={hasDeformation} elapsedMs={Milliseconds(contact.ContactTicks):F3}");
        }
    }

    private static double Milliseconds(long start) => (Stopwatch.GetTimestamp() - start) * 1000d / Stopwatch.Frequency;
#endif

    internal static void Write(string stage, FormattableString values)
    {
        if (rows == null || rows.Length >= CharacterBudget) return;
        rows.Append(Timing.TotalTime.ToString("F4", CultureInfo.InvariantCulture)).Append('\t')
            .Append(step).Append('\t').Append(frame).Append('\t').Append(stage).Append('\t')
            .AppendLine(values.ToString(CultureInfo.InvariantCulture).Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' '));
    }

    internal static void Finish(string reason)
    {
        if (rows == null) return;
        StringBuilder saved = rows;
        string target = folder;
        Write("end", $"reason={reason}");
        rows = null;
        folder = null;
        SampleFrame = false;
        try
        {
            File.WriteAllText(Path.Combine(target, "live.tsv"), saved.ToString(), new UTF8Encoding(false));
            ModLog.Message("Snow live trace saved: " + target);
        }
        catch (Exception error) { ModLog.Error("Snow live trace could not save: " + error.Message); }
    }
}
