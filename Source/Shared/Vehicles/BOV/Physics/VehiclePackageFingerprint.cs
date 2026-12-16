using System.Security.Cryptography;
namespace Vostok.Vehicles.Physics;

internal static class VehiclePackageFingerprint
{
    internal static void Append(IncrementalHash digest, string directory)
        => Core.VehicleModelCatalog.AppendFingerprint(digest);
}
