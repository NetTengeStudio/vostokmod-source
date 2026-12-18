#if SNOW_RD && VOSTOK_DIAG
using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using Barotrauma;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Vostok.Core;
using Vostok.Weather;

namespace Vostok.Diagnostics;

internal static partial class InEngineDiagHost
{
    // One writer on the game thread. Time-only runs never read GPU memory.
    // Raw crop capture and measurement are separate modes. File I/O is deferred.
    internal static class SnowSeries
    {
        private const int Channels = 8, MaxFrames = 16384;
        private struct Row
        {
            public double Ms, Game, Weather;
            public float Back, Tread, DisplayBack, DisplayTread, Zoom, X, Y, Phase;
            public int Dialogs, Image;
            public float BladeX, BladeY;
            public bool BladeDrawn;
        }
        private static readonly Row[] rows = new Row[MaxFrames];
        private static readonly uint[] hashes = new uint[MaxFrames * Channels];
        private static int frame, width, height, samples, node;
        private static float seconds, period, pan, phase;
        private static long first;
        private static string path;
        private static TimeSpan idleSleep;
        private static Color[][] pixels;
        private static readonly double[] holds = { 0, .5, 2, 5, 15, 30 };

        internal static (int,string) Start(JsonElement root)
        {
            if (path != null || SnowRuntime.Field == null) return (409, "{}");
            seconds = Math.Clamp(GetFloat(root,"seconds",5), .1f, 32f);
            period = Math.Clamp(GetFloat(root,"period",0), 0f, 10f);
            pan = Math.Clamp(GetFloat(root,"pan",0),0f,200f);
            node = GetInt(root,"node",-1);
            width = Math.Clamp(GetInt(root,"width",0),0,GameMain.GraphicsWidth);
            height = Math.Clamp(GetInt(root,"height",0),0,GameMain.GraphicsHeight);
            int count = period > 0 ? 1 + (int)(seconds / period) : holds.Length;
            if (width == 0 || height == 0) count = 0;
            if (count > 160 || (long)width * height * count > 48000000) return (400, "{}");
            pixels = new Color[count][];
            for (int i=0; i<count; i++) pixels[i] = new Color[width * height];
            Array.Clear(hashes);
            first = frame = samples = 0;
            phase = 0; bladeDrawn = false;
            Directory.CreateDirectory(CapturesRoot);
            // Optional foreground-equivalent scheduling for an isolated hidden
            // client. Preserve both the original throttle and the control trace.
            idleSleep = GameMain.Instance.InactiveSleepTime;
            if (GetBool(root,"foreground",false)) GameMain.Instance.InactiveSleepTime = TimeSpan.Zero;
            FrameCosts.Clear();
            WeatherClient.ResetTimingWindow();
            path = Path.Combine(CapturesRoot, "snow_" + Sanitize(GetStr(root,"tag","run")));
            return (200, "{\"ok\":true}");
        }

        internal static void Pan(ref Vector2 pos, ref float zoom)
        {
            if (path == null || pan == 0 || first == 0) return;
            float t = (float)Stopwatch.GetElapsedTime(first).TotalSeconds / seconds;
            float u = .5f - .5f * MathF.Cos(MathF.Tau * MathF.Min(1,t));
            pos += new Vector2(pan, .13f * pan) * u;
            zoom *= 1f + .38f * u;
        }

        private static bool bladeDrawn;
        private static Vector2 bladePoint;
        internal static void Blade(Vec2 pos, float progress) { phase = progress; Point(7,pos); }
        internal static void BladeDraw(Item item, float distance)
        {
            if (path == null || item.ParentInventory?.Owner != Character.Controlled) return;
            (float s, float c) = MathF.SinCos(item.body.DrawRotation);
            bladePoint = item.body.DrawPosition + new Vector2(c,s) * (distance * item.body.Dir);
            bladeDrawn = true;
        }
        internal static void Flakes(ReadOnlySpan<SnowParticle> flakes)
        {
            if (path == null) return;
            foreach (ref readonly var p in flakes) Point(p.Layer == 2 ? 1 : 0,p.Position);
        }

        internal static void Point(int channel, Vec2 p)
        {
            if (path == null) return;
            ref uint h = ref hashes[frame * Channels + channel];
            h = unchecked(((h ^ BitConverter.SingleToUInt32Bits(p.X)) * 16777619u ^
                BitConverter.SingleToUInt32Bits(p.Y)) * 16777619u);
        }

        internal static void Record(Texture2D target)
        {
            if (path == null) return;
            long now = Stopwatch.GetTimestamp();
            if (first == 0) first = now;
            double t = (now - first) / (double)Stopwatch.Frequency;
            ref Row row = ref rows[frame++];
            var transform = WeatherMap.DrawTransform(GameMain.GameScreen.Cam.Transform);
            row = new Row { Ms=t*1000, Game=Timing.TotalTime, Weather=WeatherService.Clock.Seconds,
                X=transform.M41, Y=transform.M42, Zoom=transform.M11, Image=-1, Phase=phase,
                BladeDrawn=bladeDrawn, BladeX=bladePoint.X, BladeY=bladePoint.Y };
            bladeDrawn = false;
            foreach (var component in GUIMessageBox.MessageBoxes)
                if (component is GUIMessageBox box && !box.Closed) row.Dialogs++;
            if (SnowRuntime.Field is { } field && (uint)node < (uint)field.Count)
            {
                row.Back = field.HBack[node]; row.Tread = field.HTread[node];
                row.DisplayBack = field.DisplayHeight(node,false);
                row.DisplayTread = field.DisplayHeight(node,true);
            }
            if (samples < pixels.Length && t >= (period > 0 ? samples * period : holds[samples]))
            {
                var rect = new Rectangle((target.Width-width)/2,(target.Height-height)/2,width,height);
                target.GetData(0,rect,pixels[samples],0,width*height);
                row.Image = samples++;
            }
            if (t < seconds && frame < MaxFrames) return;
            string output = path;
            path = null;
            var sleepMs = GameMain.Instance.InactiveSleepTime.TotalMilliseconds;
            GameMain.Instance.InactiveSleepTime = idleSleep;
            var options = new JsonSerializerOptions { IncludeFields=true };
            using (var stream = File.Create(output+".rgba"))
                for (int i=0;i<samples;i++) stream.Write(MemoryMarshal.AsBytes(pixels[i].AsSpan()));
            pixels = null;
            File.WriteAllText(output+".json", JsonSerializer.Serialize(new {
                width,height,node,samples,sleepMs,frames=rows[..frame], signatures=hashes[..(frame*Channels)],
                costs=FrameCosts.Snapshot(), draw=WeatherClient.GetTimingSnapshot()
            },options));
        }
    }
}
#endif
