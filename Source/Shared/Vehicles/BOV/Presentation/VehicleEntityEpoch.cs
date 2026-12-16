using System;
using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using Barotrauma;

namespace Vostok.Vehicles;

internal static class VehicleEntityEpoch
{
    internal static ulong Read(Item item, string prefix)
    {
        foreach (Identifier tag in item.GetTags())
        {
            string value = tag.Value;
            if (value.StartsWith(prefix, StringComparison.Ordinal) &&
                ulong.TryParse(value.AsSpan(prefix.Length), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong epoch) && epoch != 0)
                return epoch;
        }
        return 0;
    }

    internal static ulong Ensure(Item item, string prefix)
    {
        ulong epoch = Read(item, prefix);
        if (epoch != 0 || GameMain.NetworkMember?.IsClient == true) return epoch;
        Span<byte> bytes = stackalloc byte[8];
        RandomNumberGenerator.Fill(bytes);
        epoch = BinaryPrimitives.ReadUInt64LittleEndian(bytes) | 1UL;
        item.AddTag(prefix + epoch.ToString("x16", CultureInfo.InvariantCulture));
        return epoch;
    }
}
