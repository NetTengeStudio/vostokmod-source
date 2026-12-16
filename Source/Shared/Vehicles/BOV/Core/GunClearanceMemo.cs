namespace Vostok.Vehicles.Core;

internal struct GunClearanceMemo
{
    private object gun, hull;
    private float cosine, direction, elevation;

    internal readonly bool TryGet(object geometry, object fixtures, float bearingCosine, float facing, out float result)
    {
        result = elevation;
        return gun != null && ReferenceEquals(gun, geometry) && ReferenceEquals(hull, fixtures) && cosine == bearingCosine && direction == facing;
    }

    internal void Set(object geometry, object fixtures, float bearingCosine, float facing, float result)
    { gun = geometry; hull = fixtures; cosine = bearingCosine; direction = facing; elevation = result; }
}
