namespace Vostok.Vehicles.Core;

internal readonly record struct BulletEventIdentity(ushort Carrier, uint Epoch, ushort Shot, byte Header, byte Contact);
