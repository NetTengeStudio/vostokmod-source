using System;
using System.Globalization;
using System.Diagnostics;
using System.IO;
using Barotrauma;
using Vostok.Core;
using Vostok.Weather;
using Vostok.Weather.Snow;

namespace Vostok.Diagnostics;

internal static class SnowSessionRecording
{
    private const int ByteBudget = 32 * 1024 * 1024;
    private static Session current;
    internal static bool IsActive => current != null;
    internal static string ActiveFolder => current?.Folder;

    internal static void Command(string[] args)
    {
        if (args.Length == 0 || args[0] == "status")
        {
            ModLog.Message(current == null && !SnowLiveTrace.Active ? "Snow recording inactive" : $"Snow recording active: {SnowLiveTrace.Folder ?? current?.Folder}");
            return;
        }
        if (args[0] == "stop") { Finish("manual"); return; }
        if ((args[0] != "start" && args[0] != "trace") || args.Length > 2)
        {
            ModLog.Message("Usage: vostok_snow_record start [seconds] | trace [seconds] | stop | status");
            return;
        }
        float duration = 45;
        if (args.Length == 2 && (!float.TryParse(args[1], NumberStyles.Float, CultureInfo.InvariantCulture, out duration) ||
            !float.IsFinite(duration) || duration < 1 || duration > 180))
        {
            ModLog.Message("Snow recording duration must be 1–180 seconds");
            return;
        }
        Finish("restarted");
        try
        {
            string folder = SnowLiveTrace.Start(duration);
            WeatherModule.DescribeHooks();
#if CLIENT
            WeatherClient.TraceAssets();
#endif
            SnowField snow = SnowRuntime.Field;
            ModLog.Message("Snow live trace started: " + folder);
            if (args[0] == "trace" || !WeatherService.Active || !WeatherService.Authority || snow == null)
                return;
            GeometryDiagnostics.Write(folder);
            File.Copy(ModAssets.Resolve("Content/Weather/weather.xml"), Path.Combine(folder, "weather.xml"));
            current = new Session(folder, snow, duration);
            ModLog.Message("Snow recording started: " + folder);
        }
        catch (Exception error)
        {
            ModLog.Error("Snow recording could not start: " + error.Message);
        }
    }

    internal static void BeginStep(float dt)
    {
        Session session = current;
        if (session == null) return;
        if (!ReferenceEquals(SnowRuntime.Field, session.Snow))
        {
            Finish("topology changed");
            return;
        }
        if (session.Elapsed >= session.Duration || session.LimitReached)
        {
            Finish(session.LimitReached ? "buffer limit" : "duration reached");
            return;
        }
        session.StartTicks = Stopwatch.GetTimestamp();
        session.Elapsed += dt;
        session.Step(dt);
    }

    internal static void EndStep() => current?.EndStep();

    internal static void Finish(string reason)
    {
        SnowLiveTrace.Finish(reason);
        Session session = current;
        if (session == null) return;
        current = null;
        session.Snow.NodeChanged -= session.NodeChanged;
        try
        {
            session.Save(reason);
            ModLog.Message("Snow recording saved: " + session.Folder + " (" + reason + ")");
        }
        catch (Exception error)
        {
            ModLog.Error("Snow recording could not save: " + error.Message);
        }
    }

    private sealed class Session
    {
        internal readonly string Folder;
        internal readonly SnowField Snow;
        internal readonly float Duration;
        internal float Elapsed;
        internal bool LimitReached;
        private readonly MemoryStream stream = new();
        private readonly BinaryWriter writer;
        private int step;
        internal long StartTicks;

        internal Session(string folder, SnowField snow, float duration)
        {
            Folder = folder;
            Snow = snow;
            Duration = duration;
            int count = snow.Count;
            if (count * 32L > ByteBudget / 2) throw new InvalidOperationException("SnowField is too large for recording buffer");
            writer = new BinaryWriter(stream);
            writer.Write(0x52534F56u); // VOSR
            writer.Write(6); // VOSR v6: unified SnowTopology + SnowField recording
            writer.Write(typeof(SnowSessionRecording).Module.ModuleVersionId.ToByteArray());
            writer.Write(Submarine.MainSub?.Info?.Name ?? "");
            writer.Write(Level.Loaded?.Seed ?? "");
            writer.Write(WeatherService.Director.Seed);
            writer.Write(WeatherService.Epoch);
            writer.Write(WeatherService.Config.Fingerprint);
            writer.Write(snow.Topology.LayoutHash);
            writer.Write(WeatherService.Clock.Seconds);
            writer.Write(WeatherService.Clock.Frozen);
            writer.Write(count);
            for (int id = 0; id < count; id++)
            {
                ref readonly var nd = ref snow.Topology.Nodes[id];
                writer.Write(nd.X); writer.Write(nd.GroundY); writer.Write(nd.NormalX); writer.Write(nd.NormalY);
                writer.Write(snow.HBack[id]); writer.Write(snow.HTread[id]);
                writer.Write(snow.Density[id]); writer.Write(snow.Crust[id]); writer.Write(snow.Stain[id]);
            }
            Snow.NodeChanged += NodeChanged;
        }

        private bool Reserve(long bytes)
        {
            if (!LimitReached && stream.Length + bytes < ByteBudget - 512) return true;
            LimitReached = true;
            return false;
        }

        internal void Step(float dt)
        {
            if (!Reserve(96)) return;
            writer.Write((byte)1);
            writer.Write(++step); writer.Write(dt);
            writer.Write(WeatherService.Clock.Seconds); writer.Write(WeatherService.Clock.Frozen);
            writer.Write(Snow.Revision); writer.Write(Snow.Flights.Count);
            var weather = WeatherService.Current;
            writer.Write(weather.Wind.X); writer.Write(weather.Wind.Y);
            writer.Write(weather.Snowfall); writer.Write(weather.Drifting);
        }

        internal void EndStep()
        {
            if (StartTicks == 0) return;
            long ticks = Stopwatch.GetTimestamp() - StartTicks;
            StartTicks = 0;
            if (!Reserve(48)) return;
            writer.Write((byte)9);
            writer.Write(step);
            writer.Write(ticks / (double)Stopwatch.Frequency);
            writer.Write(Snow.ComputeStateChecksum());
            writer.Write(Snow.TotalMass);
            writer.Write(Snow.Flights.Count);
            writer.Write(Snow.Flights.Mass);
        }

        internal void NodeChanged(int id, bool contact)
        {
            if (!Reserve(28)) return;
            writer.Write((byte)2);
            writer.Write(id); writer.Write(contact);
            writer.Write(Snow.HBack[id]); writer.Write(Snow.HTread[id]);
            writer.Write(Snow.Density[id]); writer.Write(Snow.Crust[id]); writer.Write(Snow.Stain[id]);
        }

        internal void Save(string reason)
        {
            writer.Write((byte)255);
            writer.Write(reason);
            writer.Flush();
            File.WriteAllBytes(Path.Combine(Folder, "session.vosr"), stream.ToArray());
            stream.Dispose();
        }
    }
}
