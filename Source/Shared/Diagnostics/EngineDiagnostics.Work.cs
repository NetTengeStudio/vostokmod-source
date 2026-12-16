using System;
using Vostok.Weather;
using Vostok.Weather.Snow;

namespace Vostok.Diagnostics;

public sealed partial class EngineDiagnostics
{
    private static readonly long[] workPrevious = new long[PerformanceCapture.Counters];
    private static SnowField workPack;
#if CLIENT
    private static WeatherViewField workField;
    private static WeatherPainter workPainter;
#endif
    private static void WorkBaseline() { Array.Clear(workPrevious); SampleWork(true); }
    private static void WorkRelease() { workPack = null;
#if CLIENT
        workField = null; workPainter = null;
#endif
        Array.Clear(workPrevious);
    }
    private static void Difference(PerformanceCounter counter, long value, bool baseline, bool ownerChanged = false)
    {
        int index = (int)counter; long previous = ownerChanged ? 0 : workPrevious[index];
        if (!baseline && value > previous) Performance.Count(counter, value - previous);
        workPrevious[index] = value;
    }
    private static void SampleWork(bool baseline = false)
    {
        SnowField snow = SnowRuntime.Field;
        bool changed = !ReferenceEquals(workPack, snow); workPack = snow;
        Difference(PerformanceCounter.MaterialWrites, snow?.Revision ?? 0, baseline, changed);
        Difference(PerformanceCounter.ProfileKnots, snow?.Count ?? 0, baseline, changed);
#if CLIENT
        Difference(PerformanceCounter.MeshSections, WeatherClient.Painter?.SnowSectionsBuilt ?? 0, baseline, changed);
        Difference(PerformanceCounter.MeshSlices, WeatherClient.Painter?.SnowSlicesBuilt ?? 0, baseline, changed);
#endif
        Difference(PerformanceCounter.SnowCells, snow?.Count ?? 0, baseline, changed);
        Difference(PerformanceCounter.SettlingVisits, snow?.SlumpVisits ?? 0, baseline, changed);
        Difference(PerformanceCounter.SettlingTransfers, snow?.SlumpTransfers ?? 0, baseline, changed);
        Difference(PerformanceCounter.SupportChunks, SnowContacts.SupportBuilds, baseline, changed);
        if (!baseline && snow != null) {
            Performance.Count(PerformanceCounter.ActiveFlights, snow.Flights.Count - snow.Flights.Resting);
            Performance.Count(PerformanceCounter.RestingDeposits, snow.Flights.Resting);
        }
        WeatherNetwork.Diagnostics(out int pending, out long retries);
        Difference(PerformanceCounter.Retries, retries, baseline);
        if (!baseline) Performance.Count(PerformanceCounter.PendingBlocks, pending);
#if CLIENT
        WeatherViewField field = WeatherClient.PreparedField;
        bool fieldChanged = !ReferenceEquals(workField, field); workField = field;
        Difference(PerformanceCounter.FieldPixels, field?.PixelsProcessed ?? 0, baseline, fieldChanged);
        Difference(PerformanceCounter.FieldColumns, field?.ColumnsProcessed ?? 0, baseline, fieldChanged);
        Difference(PerformanceCounter.ExposurePixels, field?.ExposureSamples ?? 0, baseline, fieldChanged);
        Difference(PerformanceCounter.GroundQueries, field?.GroundQueries ?? 0, baseline, fieldChanged);
        Difference(PerformanceCounter.GustSamples, field?.GustSamples ?? 0, baseline, fieldChanged);
        WeatherPainter painter = WeatherClient.Painter; bool painterChanged = !ReferenceEquals(workPainter, painter); workPainter = painter;
        Difference(PerformanceCounter.TextureBytes, painter?.UploadedBytes ?? 0, baseline, painterChanged);
        Difference(PerformanceCounter.VertexBytes, painter?.VertexBytes ?? 0, baseline, painterChanged);
        Difference(PerformanceCounter.SkyUpdates, painter?.SkyUpdates ?? 0, baseline, painterChanged);
        Difference(PerformanceCounter.AtmosphereUpdates, painter?.AtmosphereUpdates ?? 0, baseline, painterChanged);
#endif
    }
}
