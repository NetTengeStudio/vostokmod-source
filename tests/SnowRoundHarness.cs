using System;
using System.IO;
using System.Reflection;
using Vostok.Weather;
using Vostok.Weather.Snow;

// Offline only: stand in for the engine's round-start hook, not the material
// publisher. Begin/stage/commit and all reads after setup are production calls.
internal static class SnowRoundHarness
{
    private const BindingFlags Flags = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
    internal static void Start(uint epoch)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Content/Weather/weather.xml"))) dir = dir.Parent;
        if (dir == null) throw new InvalidOperationException("missing repository Weather assets");
        var root = Path.Combine(dir.FullName, "Content/Weather");
        var config = WeatherConfig.Load(Path.Combine(root, "weather.xml"), Path.Combine(root, "weather.xsd"));
        typeof(WeatherService).GetField("runtime", Flags)!.SetValue(null, new WeatherRuntime(config, 911, epoch, false));
        typeof(WeatherService).GetProperty("Active", Flags)!.SetValue(null, true);
    }
    internal static SnowField Publish(SnowField source)
    {
        typeof(SnowRuntime).GetProperty("Field", Flags)!.SetValue(null, source);
        typeof(SnowRuntime).GetProperty("Topology", Flags)!.SetValue(null, source.Topology);
        var candidate = SnowRuntime.BeginReplica();
        candidate.TransferFrom(source, default);
        if (!SnowRuntime.CommitReplica(candidate)) throw new InvalidOperationException("initial publication failed");
        return candidate;
    }
}
