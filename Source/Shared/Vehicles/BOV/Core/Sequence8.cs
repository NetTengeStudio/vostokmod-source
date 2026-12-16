namespace Vostok.Vehicles.Core;

internal static class Sequence8
{
    internal static bool IsNewer(byte candidate, byte current)
        => unchecked((sbyte)(candidate - current)) > 0;
}

internal struct OwnedSequence8
{
    private ushort itemId;
    private ushort characterId;
    private byte value;
    private bool hasOwner;

    internal byte Next(ushort nextItemId, ushort nextCharacterId)
    {
        if (!hasOwner || itemId != nextItemId || characterId != nextCharacterId)
        {
            itemId = nextItemId;
            characterId = nextCharacterId;
            value = 0;
            hasOwner = true;
        }

        value = unchecked((byte)(value + 1));
        return value;
    }

    internal void Reset()
    {
        itemId = 0;
        characterId = 0;
        value = 0;
        hasOwner = false;
    }
}
