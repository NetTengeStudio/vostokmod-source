using System;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Vostok.Vehicles;

[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal readonly struct SightLine
{
    internal readonly float X1;
    internal readonly float Y1;
    internal readonly float X2;
    internal readonly float Y2;
    internal readonly byte Move;

    internal SightLine(float x1, float y1, float x2, float y2, bool move)
    {
        X1 = x1;
        Y1 = y1;
        X2 = x2;
        Y2 = y2;
        Move = move ? (byte)1 : (byte)0;
    }

    internal bool IsMoving => Move != 0;
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal readonly struct SightCircle
{
    internal readonly float SegmentMin;
    internal readonly float SegmentMax;
    internal readonly float PosX;
    internal readonly float PosY;
    internal readonly float Diameter;
    internal readonly float Size;
    internal readonly byte Move;

    internal SightCircle(float segmentMin, float segmentMax, float posX, float posY, float diameter, float size, bool move)
    {
        SegmentMin = segmentMin;
        SegmentMax = segmentMax;
        PosX = posX;
        PosY = posY;
        Diameter = diameter;
        Size = size;
        Move = move ? (byte)1 : (byte)0;
    }

    internal bool IsMoving => Move != 0;
}

internal sealed class SightReticleData
{
    internal const int MaxLines = 128;
    internal const int MaxCircles = 16;

    internal readonly SightLine[] Lines = new SightLine[MaxLines];
    internal readonly SightCircle[] Circles = new SightCircle[MaxCircles];
    internal int LineCount;
    internal int CircleCount;
    internal float DistHorSizeMain = 0.03f;
    internal float DistHorSizeAdditional = 0.02f;

    internal void Clear()
    {
        LineCount = 0;
        CircleCount = 0;
        DistHorSizeMain = 0.03f;
        DistHorSizeAdditional = 0.02f;
    }

    internal void AddLine(float x1, float y1, float x2, float y2, bool move)
    {
        if (LineCount < MaxLines)
        {
            Lines[LineCount++] = new SightLine(x1, y1, x2, y2, move);
        }
    }

    internal void AddCircle(float segMin, float segMax, float posX, float posY, float diameter, float size, bool move)
    {
        if (CircleCount < MaxCircles)
        {
            Circles[CircleCount++] = new SightCircle(segMin, segMax, posX, posY, diameter, size, move);
        }
    }
}

internal static class SightReticleBlkParser
{
    internal static bool Parse(ReadOnlySpan<char> text, SightReticleData target)
    {
        if (target == null) { return false; }
        target.Clear();

        int index = 0;
        int length = text.Length;
        while (index < length)
        {
            SkipWhitespace(text, ref index);
            if (index >= length) { break; }

            if (TryMatchKeyword(text, ref index, "crosshairDistHorSize:p2"))
            {
                SkipUntilChar(text, ref index, '=');
                if (index < length && text[index] == '=')
                {
                    index++;
                    if (TryParseFloatPair(text, ref index, out float a, out float b))
                    {
                        target.DistHorSizeMain = a;
                        target.DistHorSizeAdditional = b;
                    }
                }
                continue;
            }

            if (TryMatchKeyword(text, ref index, "line"))
            {
                SkipWhitespace(text, ref index);
                if (index < length && text[index] == '{')
                {
                    index++;
                    ParseLineBlock(text, ref index, target);
                    continue;
                }
            }

            if (TryMatchKeyword(text, ref index, "circle"))
            {
                SkipWhitespace(text, ref index);
                if (index < length && text[index] == '{')
                {
                    index++;
                    ParseCircleBlock(text, ref index, target);
                    continue;
                }
            }

            index++;
        }

        return target.LineCount > 0 || target.CircleCount > 0;
    }

    internal static SightReticleData CreateDefaultTpdk1()
    {
        SightReticleData data = new();
        PopulateDefaultTpdk1(data);
        return data;
    }

    internal static void PopulateDefaultTpdk1(SightReticleData data)
    {
        data.Clear();
        data.AddLine(0.0f, 0.0f, -0.0035f, 0.0065f, false);
        data.AddLine(0.0f, 0.0f, 0.0035f, 0.0065f, false);
        data.AddLine(0.0f, 0.0065f, 0.0f, 0.036f, false);
        data.AddLine(-0.042f, 0.0f, -0.006f, 0.0f, false);
        data.AddLine(0.006f, 0.0f, 0.042f, 0.0f, false);

        for (int mil = 1; mil <= 8; mil++)
        {
            float x = mil * 0.005f;
            float tickH = (mil & 1) == 0 ? 0.0032f : 0.0018f;
            data.AddLine(-x, -tickH * 0.5f, -x, tickH * 0.5f, false);
            data.AddLine(x, -tickH * 0.5f, x, tickH * 0.5f, false);
        }

        data.AddLine(-0.008f, 0.010f, 0.008f, 0.010f, true);
        data.AddLine(-0.006f, 0.018f, 0.006f, 0.018f, true);
        data.AddLine(-0.010f, 0.026f, 0.010f, 0.026f, true);
        data.AddLine(-0.005f, 0.034f, 0.005f, 0.034f, true);

        data.AddLine(0.012f, 0.028f, 0.042f, 0.028f, false);
        data.AddLine(0.015f, 0.0212f, 0.021f, 0.0226f, false);
        data.AddLine(0.021f, 0.0226f, 0.028f, 0.0241f, false);
        data.AddLine(0.028f, 0.0241f, 0.035f, 0.0253f, false);
        data.AddLine(0.035f, 0.0253f, 0.042f, 0.0261f, false);

        data.AddCircle(0f, 360f, 0f, 0f, 0.0016f, 1.5f, false);
        data.AddCircle(20f, 70f, 0f, 0f, 0.092f, 1.4f, false);
        data.AddCircle(110f, 160f, 0f, 0f, 0.092f, 1.4f, false);
        data.AddCircle(200f, 250f, 0f, 0f, 0.092f, 1.4f, false);
        data.AddCircle(290f, 340f, 0f, 0f, 0.092f, 1.4f, false);
    }

    private static void ParseLineBlock(ReadOnlySpan<char> text, ref int index, SightReticleData target)
    {
        float x1 = 0f;
        float y1 = 0f;
        float x2 = 0f;
        float y2 = 0f;
        bool hasCoords = false;
        bool move = false;
        bool thousandth = false;
        int length = text.Length;

        while (index < length)
        {
            SkipWhitespace(text, ref index);
            if (index >= length) { break; }
            if (text[index] == '}')
            {
                index++;
                break;
            }

            if (TryMatchKeyword(text, ref index, "line:p4"))
            {
                SkipUntilChar(text, ref index, '=');
                if (index < length && text[index] == '=')
                {
                    index++;
                    hasCoords = TryParseFloatQuad(text, ref index, out x1, out y1, out x2, out y2);
                }
                continue;
            }

            if (TryMatchKeyword(text, ref index, "move:b"))
            {
                SkipUntilChar(text, ref index, '=');
                if (index < length && text[index] == '=')
                {
                    index++;
                    move = ParseBoolToken(text, ref index);
                }
                continue;
            }

            if (TryMatchKeyword(text, ref index, "thousandth:b"))
            {
                SkipUntilChar(text, ref index, '=');
                if (index < length && text[index] == '=')
                {
                    index++;
                    thousandth = ParseBoolToken(text, ref index);
                }
                continue;
            }

            index++;
        }

        if (hasCoords)
        {
            if (thousandth)
            {
                const float MilToScreen = 0.001f;
                x1 *= MilToScreen;
                y1 *= MilToScreen;
                x2 *= MilToScreen;
                y2 *= MilToScreen;
            }
            target.AddLine(x1, y1, x2, y2, move);
        }
    }

    private static void ParseCircleBlock(ReadOnlySpan<char> text, ref int index, SightReticleData target)
    {
        float segMin = 0f;
        float segMax = 360f;
        float posX = 0f;
        float posY = 0f;
        float diameter = 0f;
        float size = 1.5f;
        bool move = false;
        bool thousandth = false;
        bool hasDiameter = false;
        int length = text.Length;

        while (index < length)
        {
            SkipWhitespace(text, ref index);
            if (index >= length) { break; }
            if (text[index] == '}')
            {
                index++;
                break;
            }

            if (TryMatchKeyword(text, ref index, "segment:p2"))
            {
                SkipUntilChar(text, ref index, '=');
                if (index < length && text[index] == '=')
                {
                    index++;
                    TryParseFloatPair(text, ref index, out segMin, out segMax);
                }
                continue;
            }

            if (TryMatchKeyword(text, ref index, "pos:p2"))
            {
                SkipUntilChar(text, ref index, '=');
                if (index < length && text[index] == '=')
                {
                    index++;
                    TryParseFloatPair(text, ref index, out posX, out posY);
                }
                continue;
            }

            if (TryMatchKeyword(text, ref index, "diameter:r"))
            {
                SkipUntilChar(text, ref index, '=');
                if (index < length && text[index] == '=')
                {
                    index++;
                    hasDiameter = TryParseFloat(text, ref index, out diameter);
                }
                continue;
            }

            if (TryMatchKeyword(text, ref index, "size:r"))
            {
                SkipUntilChar(text, ref index, '=');
                if (index < length && text[index] == '=')
                {
                    index++;
                    TryParseFloat(text, ref index, out size);
                }
                continue;
            }

            if (TryMatchKeyword(text, ref index, "move:b"))
            {
                SkipUntilChar(text, ref index, '=');
                if (index < length && text[index] == '=')
                {
                    index++;
                    move = ParseBoolToken(text, ref index);
                }
                continue;
            }

            if (TryMatchKeyword(text, ref index, "thousandth:b"))
            {
                SkipUntilChar(text, ref index, '=');
                if (index < length && text[index] == '=')
                {
                    index++;
                    thousandth = ParseBoolToken(text, ref index);
                }
                continue;
            }

            index++;
        }

        if (hasDiameter && diameter > 0f)
        {
            if (thousandth)
            {
                const float MilToScreen = 0.001f;
                posX *= MilToScreen;
                posY *= MilToScreen;
                diameter *= MilToScreen;
            }
            target.AddCircle(segMin, segMax, posX, posY, diameter, size, move);
        }
    }

    private static void SkipWhitespace(ReadOnlySpan<char> text, ref int index)
    {
        while (index < text.Length && char.IsWhiteSpace(text[index]))
        {
            index++;
        }
    }

    private static void SkipUntilChar(ReadOnlySpan<char> text, ref int index, char target)
    {
        while (index < text.Length && text[index] != target && text[index] != '\n' && text[index] != '}')
        {
            index++;
        }
    }

    private static bool TryMatchKeyword(ReadOnlySpan<char> text, ref int index, string keyword)
    {
        if (index + keyword.Length > text.Length) { return false; }
        if (!text.Slice(index, keyword.Length).Equals(keyword.AsSpan(), StringComparison.Ordinal))
        {
            return false;
        }
        int after = index + keyword.Length;
        if (after < text.Length)
        {
            char c = text[after];
            if (char.IsLetterOrDigit(c) || c == '_' || c == ':') { return false; }
        }
        index = after;
        return true;
    }

    private static bool ParseBoolToken(ReadOnlySpan<char> text, ref int index)
    {
        SkipWhitespace(text, ref index);
        int start = index;
        while (index < text.Length && char.IsLetter(text[index]))
        {
            index++;
        }
        ReadOnlySpan<char> token = text.Slice(start, index - start);
        return token.Equals("yes".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
               token.Equals("true".AsSpan(), StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryParseFloat(ReadOnlySpan<char> text, ref int index, out float value)
    {
        SkipWhitespace(text, ref index);
        int start = index;
        while (index < text.Length)
        {
            char c = text[index];
            if ((c >= '0' && c <= '9') || c == '-' || c == '+' || c == '.' || c == 'e' || c == 'E')
            {
                index++;
            }
            else
            {
                break;
            }
        }
        if (index <= start)
        {
            value = 0f;
            return false;
        }
        return float.TryParse(text.Slice(start, index - start), NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }

    private static bool TryParseFloatPair(ReadOnlySpan<char> text, ref int index, out float a, out float b)
    {
        a = 0f;
        b = 0f;
        if (!TryParseFloat(text, ref index, out a)) { return false; }
        SkipUntilChar(text, ref index, ',');
        if (index < text.Length && text[index] == ',') { index++; }
        return TryParseFloat(text, ref index, out b);
    }

    private static bool TryParseFloatQuad(ReadOnlySpan<char> text, ref int index, out float x1, out float y1, out float x2, out float y2)
    {
        x1 = 0f;
        y1 = 0f;
        x2 = 0f;
        y2 = 0f;
        if (!TryParseFloat(text, ref index, out x1)) { return false; }
        SkipUntilChar(text, ref index, ',');
        if (index < text.Length && text[index] == ',') { index++; }
        if (!TryParseFloat(text, ref index, out y1)) { return false; }
        SkipUntilChar(text, ref index, ',');
        if (index < text.Length && text[index] == ',') { index++; }
        if (!TryParseFloat(text, ref index, out x2)) { return false; }
        SkipUntilChar(text, ref index, ',');
        if (index < text.Length && text[index] == ',') { index++; }
        return TryParseFloat(text, ref index, out y2);
    }
}
