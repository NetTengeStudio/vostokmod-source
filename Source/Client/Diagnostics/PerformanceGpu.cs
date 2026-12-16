using System;
using System.Reflection;
using Barotrauma;
using Microsoft.Xna.Framework.Graphics;
using SharpDX.Direct3D11;

namespace Vostok.Diagnostics;

internal static class PerformanceGpu
{
    private sealed class Sample : IDisposable
    {
        internal readonly Query Disjoint, Begin, End;
        internal long Frame;
        internal bool Pending;
        internal Sample(Device device)
        {
            try
            {
                Disjoint = new Query(device, new QueryDescription { Type = QueryType.TimestampDisjoint });
                Begin = new Query(device, new QueryDescription { Type = QueryType.Timestamp });
                End = new Query(device, new QueryDescription { Type = QueryType.Timestamp });
            }
            catch { Dispose(); throw; }
        }
        public void Dispose() { Disjoint?.Dispose(); Begin?.Dispose(); End?.Dispose(); }
    }
    private static GraphicsDevice graphics;
    private static DeviceContext context;
    private static Sample[] samples;
    private static Sample active;
    private static bool enabled = true, unavailable;
    internal static string Status { get; private set; } = "ожидание D3D11";
    internal static long Skipped { get; private set; }
    internal static void Enable(bool value)
    { Release(); enabled = value; unavailable = false; Status = value ? "ожидание D3D11" : "выключен"; }
    private static bool Prepare()
    {
        if (!enabled || unavailable) return false;
        GraphicsDevice current = GameMain.Instance?.GraphicsDevice;
        if (current == null) return false;
        if (ReferenceEquals(current, graphics) && samples != null) return true;
        Release();
        try
        {
            // The Linux/OpenGL MonoGame assembly doesn't declare the D3D fields.
            // Query only on Windows and only during a device transition, never per sample.
            if (!OperatingSystem.IsWindows()) {
                unavailable = true; Status = "таймер D3D11 недоступен на OpenGL"; return false;
            }
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            var device = typeof(GraphicsDevice).GetField("_d3dDevice", flags)?.GetValue(current) as Device;
            context = typeof(GraphicsDevice).GetField("_d3dContext", flags)?.GetValue(current) as DeviceContext;
            if (device == null || context == null) {
                context = null; unavailable = true; Status = "нет D3D11; GPU не измеряется"; return false;
            }
            samples = new Sample[8]; for (int i = 0; i < samples.Length; i++) samples[i] = new Sample(device);
            graphics = current; graphics.DeviceResetting += Reset; Status = "D3D11, асинхронные timestamp";
            return true;
        }
        catch (Exception error) { Release(); unavailable = true; Status = "GPU недоступен: " + error.GetType().Name; return false; }
    }
    internal static void Begin(PerformanceCapture capture)
    {
        if (active != null || !Prepare()) return;
        try
        {
            Collect(capture);
            for (int i = 0; i < samples.Length; i++)
            {
                Sample sample = samples[i]; if (sample.Pending) continue;
                sample.Frame = capture.NextFrame; active = sample;
                context.Begin(sample.Disjoint); context.End(sample.Begin); return;
            }
            Skipped++;
        }
        catch (Exception error) { Release(); unavailable = true; Status = "GPU query: " + error.GetType().Name; }
    }
    internal static void End(PerformanceCapture capture)
    {
        if (active == null) return;
        try
        {
            context.End(active.End); context.End(active.Disjoint); active.Pending = true; active = null;
        }
        catch (Exception error) { Release(); unavailable = true; Status = "GPU query: " + error.GetType().Name; }
    }
    private static void Collect(PerformanceCapture capture)
    {
        for (int i = 0; i < samples.Length; i++)
        {
            Sample sample = samples[i];
            if (!sample.Pending || !context.GetData(sample.Disjoint, AsynchronousFlags.DoNotFlush, out QueryDataTimestampDisjoint data)) continue;
            if (!context.GetData(sample.Begin, AsynchronousFlags.DoNotFlush, out long begin) || !context.GetData(sample.End, AsynchronousFlags.DoNotFlush, out long end)) continue;
            sample.Pending = false;
            if (!data.Disjoint && data.Frequency > 0 && end >= begin) capture.Gpu(sample.Frame, (end - begin) * 1000d / data.Frequency);
            else Skipped++;
        }
    }
    private static void Reset(object sender, EventArgs args) { Release(); unavailable = false; Status = "сброс устройства; ожидание"; }
    internal static void Release()
    {
        if (graphics != null) graphics.DeviceResetting -= Reset;
        graphics = null; active = null;
        if (samples != null) { for (int i = 0; i < samples.Length; i++) samples[i]?.Dispose(); samples = null; }
        context = null;
    }
}
