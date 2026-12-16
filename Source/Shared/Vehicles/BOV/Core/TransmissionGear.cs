using System;

namespace Vostok.Vehicles.Core;

internal static class TransmissionGear
{
    internal static int Pack(sbyte gear, bool pending = false) => gear < -1
        ? Math.Clamp(-gear, 2, DrivetrainSpec.MaximumReverseGears) + 8
        : gear == -1 ? pending ? 1 : 0 : gear == 0 ? pending ? 0 : 1 : Math.Clamp(gear + 1, 2, DrivetrainSpec.MaximumForwardGears + 1);

    internal static sbyte Unpack(int code, bool pending = false) => code >= 10 ? (sbyte)(8 - code)
        : code == 0 ? pending ? (sbyte)0 : (sbyte)-1 : code == 1 ? pending ? (sbyte)-1 : (sbyte)0 : (sbyte)(code - 1);
}
