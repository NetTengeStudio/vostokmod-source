using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace VostokSnowVerify;

/// <summary>
/// Computer-vision quality analyzer and 4x macro-cropper for rendered snow frames
/// (works on both offline DX11 scenes and live in-game Barotrauma PNG captures).
/// Measures real optical, geometric, and particle quality metrics instead of rubber-stamp PASS checks.
/// </summary>
internal static class SnowPhotoAnalyzer
{
    public sealed class ImageBuffer
    {
        public int Width;
        public int Height;
        public byte[] Rgba; // Row-major top-down RGBA8
    }

    public sealed class PhotoMetrics
    {
        public string Name;
        public int Width;
        public int Height;
        public int SnowColumns;
        public float MeanTopEdgeJitterPx;     // Organic micro-grain edge roughness (0 = sterile Flash vector, 0.35..1.8 = crisp organic snow)
        public float EdgeHighFreqEnergy;      // 2nd derivative energy along snow silhouette
        public float DarkRimRatio;            // Fraction of columns with dark outline on top edge (target <= 0.04)
        public float WorstRimDrop;            // Worst luma drop at top edge vs 3px inside snow (target >= 0.88)
        public float InteriorLumaMean;        // Mean brightness inside snowpack
        public float InteriorLumaStdDev;      // 3D shading / tonal depth inside snow (target >= 0.028; < 0.015 = flat cardboard!)
        public float ShadowBlueChromaShift;   // (B - R) in deeper/shaded snow vs bright sunlit top crest (polar Rayleigh scattering!)
        public float BrightTopLumaP90;        // 90th percentile brightness of sunlit snow crests
        public float DeepShadowLumaP10;       // 10th percentile brightness of shadowed pockets/deep firn
        public float DynamicRangeRatio;       // BrightTopLumaP90 / max(DeepShadowLumaP10, 0.05)
        public int IsolatedDotNoiseCount;     // Hard 1-2px "dandruff / dead-pixel" white dots floating in air above snow
        public int SharpCrestSpikeCount;      // Shark-fin / fang spikes (|dy/dx| flip > 2.2 over 4px)
        public int VNotchCount;               // Deep narrow V-seam cracks on continuous snow
        public float MaxSingleStepPx;         // Largest single-column silhouette jump (excluding vertical wall ends)
        public float OverallQualityScore;     // Composite 0..100 objective optical realism score
        public List<string> Warnings = new();
    }

    public static ImageBuffer LoadPng(string path)
    {
        byte[] file = File.ReadAllBytes(path);
        if (file.Length < 33 || file[0] != 0x89 || file[1] != 0x50 || file[2] != 0x4E || file[3] != 0x47)
            throw new InvalidDataException($"Not a valid PNG: {path}");

        int pos = 8;
        int w = 0, h = 0, bitDepth = 0, colorType = 0;
        using var idat = new MemoryStream();
        while (pos + 12 <= file.Length)
        {
            uint len = BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(pos, 4));
            string type = Encoding.ASCII.GetString(file, pos + 4, 4);
            int dataStart = pos + 8;
            if (dataStart + len > file.Length) break;
            if (type == "IHDR")
            {
                w = (int)BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(dataStart, 4));
                h = (int)BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(dataStart + 4, 4));
                bitDepth = file[dataStart + 8];
                colorType = file[dataStart + 9];
            }
            else if (type == "IDAT")
            {
                idat.Write(file, dataStart, (int)len);
            }
            else if (type == "IEND") break;
            pos = dataStart + (int)len + 4;
        }
        if (w <= 0 || h <= 0 || bitDepth != 8 || (colorType != 2 && colorType != 6))
            throw new NotSupportedException($"Unsupported PNG format {w}x{h} depth={bitDepth} type={colorType} in {path}");

        int bpp = colorType == 6 ? 4 : 3;
        int stride = w * bpp;
        byte[] raw = new byte[h * (stride + 1)];
        idat.Position = 0;
        using (var zs = new ZLibStream(idat, CompressionMode.Decompress))
        {
            int off = 0;
            while (off < raw.Length)
            {
                int read = zs.Read(raw, off, raw.Length - off);
                if (read <= 0) break;
                off += read;
            }
        }

        byte[] recon = new byte[h * stride];
        for (int y = 0; y < h; y++)
        {
            byte filter = raw[y * (stride + 1)];
            int srcRow = y * (stride + 1) + 1;
            int dstRow = y * stride;
            int prevRow = (y - 1) * stride;
            for (int i = 0; i < stride; i++)
            {
                byte x = raw[srcRow + i];
                byte a = i >= bpp ? recon[dstRow + i - bpp] : (byte)0;
                byte b = y > 0 ? recon[prevRow + i] : (byte)0;
                byte c = (y > 0 && i >= bpp) ? recon[prevRow + i - bpp] : (byte)0;
                byte val = filter switch
                {
                    0 => x,
                    1 => (byte)(x + a),
                    2 => (byte)(x + b),
                    3 => (byte)(x + ((a + b) >> 1)),
                    4 => (byte)(x + Paeth(a, b, c)),
                    _ => x
                };
                recon[dstRow + i] = val;
            }
        }

        byte[] rgba = new byte[w * h * 4];
        if (bpp == 4)
        {
            Buffer.BlockCopy(recon, 0, rgba, 0, rgba.Length);
        }
        else
        {
            for (int p = 0; p < w * h; p++)
            {
                rgba[p * 4 + 0] = recon[p * 3 + 0];
                rgba[p * 4 + 1] = recon[p * 3 + 1];
                rgba[p * 4 + 2] = recon[p * 3 + 2];
                rgba[p * 4 + 3] = 255;
            }
        }
        return new ImageBuffer { Width = w, Height = h, Rgba = rgba };
    }

    private static byte Paeth(byte a, byte b, byte c)
    {
        int p = a + b - c;
        int pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
        if (pa <= pb && pa <= pc) return a;
        return pb <= pc ? b : c;
    }

    public static void SavePng(string path, int w, int h, byte[] rgba)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path) ?? ".");
        using var fs = File.Create(path);
        fs.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });

        byte[] ihdr = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(0, 4), (uint)w);
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(4, 4), (uint)h);
        ihdr[8] = 8; ihdr[9] = 6; ihdr[10] = 0; ihdr[11] = 0; ihdr[12] = 0;
        WriteChunk(fs, "IHDR", ihdr);

        byte[] raw = new byte[h * (w * 4 + 1)];
        for (int y = 0; y < h; y++)
        {
            raw[y * (w * 4 + 1)] = 0;
            Buffer.BlockCopy(rgba, y * w * 4, raw, y * (w * 4 + 1) + 1, w * 4);
        }
        using var ms = new MemoryStream();
        using (var zs = new ZLibStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            zs.Write(raw, 0, raw.Length);
        WriteChunk(fs, "IDAT", ms.ToArray());
        WriteChunk(fs, "IEND", Array.Empty<byte>());
    }

    private static void WriteChunk(Stream s, string type, byte[] data)
    {
        byte[] hdr = new byte[8];
        BinaryPrimitives.WriteUInt32BigEndian(hdr.AsSpan(0, 4), (uint)data.Length);
        Encoding.ASCII.GetBytes(type, 0, 4, hdr, 4);
        s.Write(hdr);
        if (data.Length > 0) s.Write(data);
        uint crc = Crc32(hdr.AsSpan(4, 4), data);
        byte[] cb = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(cb, crc);
        s.Write(cb);
    }

    private static uint Crc32(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        uint crc = 0xFFFFFFFFu;
        for (int i = 0; i < a.Length; i++) crc = CrcStep(crc, a[i]);
        for (int i = 0; i < b.Length; i++) crc = CrcStep(crc, b[i]);
        return ~crc;
    }

    private static uint CrcStep(uint crc, byte v)
    {
        crc ^= v;
        for (int k = 0; k < 8; k++)
            crc = (crc & 1u) != 0 ? (crc >> 1) ^ 0xEDB88320u : (crc >> 1);
        return crc;
    }

    /// <summary>
    /// Extracts a 4x nearest-neighbor macro crop with subtle pixel-grid reference tick marks
    /// so visual defects (edge aliasing, dark rims, dandruff particles, shark-fins) are unmistakably visible.
    /// </summary>
    public static void SaveMacroCrop(ImageBuffer src, string outPath, int cx, int cy, int cropW, int cropH, int scale = 4)
    {
        int x0 = Math.Clamp(cx - cropW / 2, 0, Math.Max(0, src.Width - cropW));
        int y0 = Math.Clamp(cy - cropH / 2, 0, Math.Max(0, src.Height - cropH));
        int cw = Math.Min(cropW, src.Width - x0);
        int ch = Math.Min(cropH, src.Height - y0);
        int ow = cw * scale;
        int oh = ch * scale;
        byte[] dst = new byte[ow * oh * 4];

        for (int y = 0; y < ch; y++)
        {
            for (int x = 0; x < cw; x++)
            {
                int si = ((y0 + y) * src.Width + (x0 + x)) * 4;
                byte r = src.Rgba[si], g = src.Rgba[si + 1], b = src.Rgba[si + 2], a = src.Rgba[si + 3];
                for (int sy = 0; sy < scale; sy++)
                {
                    int dy = y * scale + sy;
                    int row = dy * ow * 4;
                    for (int sx = 0; sx < scale; sx++)
                    {
                        int di = row + (x * scale + sx) * 4;
                        dst[di] = r; dst[di + 1] = g; dst[di + 2] = b; dst[di + 3] = a;
                    }
                }
            }
        }

        // Thin 1px cyan border + 20-source-pixel ruler ticks along top/left edges for exact scale reading
        for (int x = 0; x < ow; x++)
        {
            bool tick = (x % (20 * scale)) < 2;
            SetPx(dst, ow, oh, x, 0, tick ? (byte)255 : (byte)45, tick ? (byte)220 : (byte)155, tick ? (byte)60 : (byte)215);
            SetPx(dst, ow, oh, x, oh - 1, 45, 155, 215);
        }
        for (int y = 0; y < oh; y++)
        {
            bool tick = (y % (20 * scale)) < 2;
            SetPx(dst, ow, oh, 0, y, tick ? (byte)255 : (byte)45, tick ? (byte)220 : (byte)155, tick ? (byte)60 : (byte)215);
            SetPx(dst, ow, oh, ow - 1, y, 45, 155, 215);
        }

        SavePng(outPath, ow, oh, dst);
    }

    private static void SetPx(byte[] buf, int w, int h, int x, int y, byte r, byte g, byte b)
    {
        if ((uint)x >= (uint)w || (uint)y >= (uint)h) return;
        int i = (y * w + x) * 4;
        buf[i] = r; buf[i + 1] = g; buf[i + 2] = b; buf[i + 3] = 255;
    }

    /// <summary>
    /// Runs full optical + silhouette + particle noise analysis on a snow band region [yStart..yEnd].
    /// </summary>
    public static PhotoMetrics AnalyzeRegion(ImageBuffer img, string name, int xStart, int xEnd, int yStart, int yEnd, bool isNight = false)
    {
        var m = new PhotoMetrics { Name = name, Width = img.Width, Height = img.Height };
        xStart = Math.Clamp(xStart, 2, img.Width - 3);
        xEnd = Math.Clamp(xEnd, xStart + 4, img.Width - 3);
        yStart = Math.Clamp(yStart, 2, img.Height - 3);
        yEnd = Math.Clamp(yEnd, yStart + 8, img.Height - 3);

        // Estimate sky/background brightness from top 6 rows of region
        double bgSum = 0;
        int bgCnt = 0;
        for (int y = yStart; y < Math.Min(yEnd, yStart + 6); y++)
        {
            for (int x = xStart; x < xEnd; x += 2)
            {
                bgSum += LumaAt(img, x, y);
                bgCnt++;
            }
        }
        float bgLuma = bgCnt > 0 ? (float)(bgSum / bgCnt) : 0.25f;
        float snowThresh = isNight ? MathF.Max(bgLuma + 0.055f, 0.14f) : MathF.Max(bgLuma + 0.11f, 0.52f);

        int span = xEnd - xStart;
        int[] topY = new int[span];
        Array.Fill(topY, -1);

        var interiorLumas = new List<float>(4096);
        var topCrestLumas = new List<float>(span);
        var topChroma = new List<float>(span);
        var deepChroma = new List<float>(4096);

        int darkRimCols = 0;
        float worstDrop = 1.0f;

        for (int xi = 0; xi < span; xi++)
        {
            int x = xStart + xi;
            // Find continuous snow column (>= 6 consecutive bright neutral/cool pixels to ignore flying flakes & characters)
            int run = 0;
            int foundTop = -1;
            for (int y = yStart; y < yEnd; y++)
            {
                if (IsSnowPixel(img, x, y, snowThresh, isNight))
                {
                    run++;
                    if (run == 6) { foundTop = y - 5; break; }
                }
                else
                {
                    run = 0;
                }
            }
            if (foundTop < 0 || foundTop + 8 >= yEnd) continue;
            topY[xi] = foundTop;
            m.SnowColumns++;

            // Top crest vs interior (dark-rim detector + sunlit crest luma)
            float edgeL = MathF.Max(LumaAt(img, x, foundTop), LumaAt(img, x, foundTop + 1));
            float insideL = LumaAt(img, x, foundTop + 4);
            if (insideL > 0.20f)
            {
                float ratio = edgeL / insideL;
                if (ratio < worstDrop) worstDrop = ratio;
                if (ratio < 0.87f) darkRimCols++;
            }
            topCrestLumas.Add(LumaAt(img, x, foundTop + 1));
            topChroma.Add(BlueMinusRed(img, x, foundTop + 1));

            // Sample interior snow body down to steel/floor
            for (int y = foundTop + 2; y < yEnd; y++)
            {
                if (!IsSnowPixel(img, x, y, snowThresh * 0.72f, isNight)) break;
                float l = LumaAt(img, x, y);
                interiorLumas.Add(l);
                if (y >= foundTop + 6)
                    deepChroma.Add(BlueMinusRed(img, x, y));
            }
        }

        // Silhouette roughness, spikes, V-notches
        double sumAbsDy = 0, sumCurv = 0;
        int dyCount = 0, curvCount = 0;
        for (int xi = 1; xi < span - 1; xi++)
        {
            if (topY[xi - 1] < 0 || topY[xi] < 0 || topY[xi + 1] < 0) continue;
            int d1 = topY[xi] - topY[xi - 1];
            int d2 = topY[xi + 1] - topY[xi];
            float step = MathF.Abs(d1);
            if (step < 14f)
            {
                if (step > m.MaxSingleStepPx) m.MaxSingleStepPx = step;
                sumAbsDy += step;
                dyCount++;
            }
            if (MathF.Abs(d1) < 12f && MathF.Abs(d2) < 12f)
            {
                float dd = MathF.Abs(d2 - d1);
                sumCurv += dd;
                curvCount++;
            }
            // Detect sharp upward shark-fin spike over +-3px window
            if (xi >= 3 && xi < span - 3 && topY[xi - 3] >= 0 && topY[xi + 3] >= 0)
            {
                float sL = (topY[xi - 3] - topY[xi]) / 3f; // > 0 means rising sharply to peak
                float sR = (topY[xi + 3] - topY[xi]) / 3f; // > 0 means dropping sharply after peak
                if (sL > 1.45f && sR > 1.45f)
                    m.SharpCrestSpikeCount++;
                // Deep narrow V-notch (valley dropping sharply below both neighbors)
                if (sL < -2.2f && sR < -2.2f && MathF.Min(-sL, -sR) * 3f >= 8f)
                    m.VNotchCount++;
            }
        }

        // Isolated 1-2px "dandruff" white dot detector in the air zone above snow
        for (int xi = 2; xi < span - 2; xi++)
        {
            int limitY = topY[xi] > 0 ? topY[xi] - 4 : yEnd - 4;
            if (limitY <= yStart + 4) continue;
            int x = xStart + xi;
            for (int y = yStart + 2; y < limitY; y++)
            {
                float c = LumaAt(img, x, y);
                if (c < bgLuma + 0.18f) continue;
                // Count how many 8-neighbors are also bright; an isolated 1-2px crisp white dot has <= 2 bright neighbors
                // and steep drop-off to background right next to it
                int brightN = 0;
                float ringSum = 0;
                for (int oy = -2; oy <= 2; oy++)
                {
                    for (int ox = -2; ox <= 2; ox++)
                    {
                        if (ox == 0 && oy == 0) continue;
                        float nl = LumaAt(img, x + ox, y + oy);
                        if (Math.Abs(ox) <= 1 && Math.Abs(oy) <= 1 && nl > bgLuma + 0.11f) brightN++;
                        if (Math.Abs(ox) == 2 || Math.Abs(oy) == 2) ringSum += nl;
                    }
                }
                float ringAvg = ringSum / 16f;
                if (brightN <= 2 && c - ringAvg > 0.22f)
                    m.IsolatedDotNoiseCount++;
            }
        }

        m.MeanTopEdgeJitterPx = dyCount > 0 ? (float)(sumAbsDy / dyCount) : 0f;
        m.EdgeHighFreqEnergy = curvCount > 0 ? (float)(sumCurv / curvCount) : 0f;
        m.DarkRimRatio = m.SnowColumns > 0 ? (float)darkRimCols / m.SnowColumns : 0f;
        m.WorstRimDrop = worstDrop;

        if (interiorLumas.Count > 16)
        {
            double sum = 0;
            for (int i = 0; i < interiorLumas.Count; i++) sum += interiorLumas[i];
            float mean = (float)(sum / interiorLumas.Count);
            double varSum = 0;
            for (int i = 0; i < interiorLumas.Count; i++)
            {
                double d = interiorLumas[i] - mean;
                varSum += d * d;
            }
            m.InteriorLumaMean = mean;
            m.InteriorLumaStdDev = (float)Math.Sqrt(varSum / interiorLumas.Count);
            interiorLumas.Sort();
            m.DeepShadowLumaP10 = interiorLumas[(int)(interiorLumas.Count * 0.10)];
        }
        if (topCrestLumas.Count > 8)
        {
            topCrestLumas.Sort();
            m.BrightTopLumaP90 = topCrestLumas[(int)(topCrestLumas.Count * 0.90)];
        }
        m.DynamicRangeRatio = m.DeepShadowLumaP10 > 0.02f ? m.BrightTopLumaP90 / m.DeepShadowLumaP10 : 1f;

        float meanTopChroma = Mean(topChroma);
        float meanDeepChroma = Mean(deepChroma);
        m.ShadowBlueChromaShift = meanDeepChroma - meanTopChroma;

        // Objective Warnings & Composite Quality Score (0..100)
        float score = 100f;
        if (m.DarkRimRatio > 0.05f)
        {
            m.Warnings.Add($"DARK_TOP_RIM ({m.DarkRimRatio * 100f:F1}%, worst={m.WorstRimDrop:F2})");
            score -= MathF.Min(30f, m.DarkRimRatio * 180f);
        }
        if (!isNight && m.InteriorLumaStdDev < 0.024f)
        {
            m.Warnings.Add($"FLAT_CARDBOARD_SNOW (lumaStd={m.InteriorLumaStdDev:F4} < 0.024)");
            score -= (0.024f - m.InteriorLumaStdDev) * 900f;
        }
        if (!isNight && m.ShadowBlueChromaShift < 0.008f)
        {
            m.Warnings.Add($"LOW_BLUE_SCATTER_DEPTH (chromaShift={m.ShadowBlueChromaShift:F4})");
            score -= 8f;
        }
        if (m.EdgeHighFreqEnergy < 0.12f && m.SnowColumns > 100)
        {
            m.Warnings.Add($"STERILE_VECTOR_EDGE (hfEnergy={m.EdgeHighFreqEnergy:F3})");
            score -= 10f;
        }
        if (m.IsolatedDotNoiseCount > 25)
        {
            m.Warnings.Add($"DANDRUFF_PARTICLE_NOISE (dots={m.IsolatedDotNoiseCount})");
            score -= MathF.Min(25f, (m.IsolatedDotNoiseCount - 25) * 0.18f);
        }
        if (m.SharpCrestSpikeCount > 4)
        {
            m.Warnings.Add($"SHARK_FIN_SPIKES (count={m.SharpCrestSpikeCount})");
            score -= MathF.Min(20f, m.SharpCrestSpikeCount * 2.0f);
        }
        if (m.VNotchCount > 0)
        {
            m.Warnings.Add($"V_SEAM_NOTCH (count={m.VNotchCount})");
            score -= MathF.Min(25f, m.VNotchCount * 12f);
        }
        m.OverallQualityScore = Math.Clamp(score, 0f, 100f);
        return m;
    }

    private static float Mean(List<float> list)
    {
        if (list.Count == 0) return 0f;
        double s = 0;
        for (int i = 0; i < list.Count; i++) s += list[i];
        return (float)(s / list.Count);
    }

    private static bool IsSnowPixel(ImageBuffer img, int x, int y, float thresh, bool isNight)
    {
        int i = (y * img.Width + x) * 4;
        float r = img.Rgba[i] * (1f / 255f);
        float g = img.Rgba[i + 1] * (1f / 255f);
        float b = img.Rgba[i + 2] * (1f / 255f);
        float l = 0.299f * r + 0.587f * g + 0.114f * b;
        if (l < thresh) return false;
        // Snow is neutral-to-cool white/blue (never brown wood/skin/green jacket!)
        if (!isNight && r > b + 0.08f) return false;
        if (b - r > 0.28f) return false; // Exclude deep saturated blue sky
        return true;
    }

    private static float LumaAt(ImageBuffer img, int x, int y)
    {
        int i = (y * img.Width + x) * 4;
        return (0.299f * img.Rgba[i] + 0.587f * img.Rgba[i + 1] + 0.114f * img.Rgba[i + 2]) * (1f / 255f);
    }

    private static float BlueMinusRed(ImageBuffer img, int x, int y)
    {
        int i = (y * img.Width + x) * 4;
        return (img.Rgba[i + 2] - img.Rgba[i]) * (1f / 255f);
    }
}
