using System;
using System.Numerics;
using System.Collections.Generic;

namespace Vostok.Vehicles.Core;

internal sealed class VehicleStore
{
    internal const int InitialCapacity = 64, MaximumSlots = ushort.MaxValue;
    private const uint NetworkHoldTicks = 12u;
    private const uint NetworkBrakeRampTicks = 18u;
    private const uint NetworkResetTicks = 120u;
    private const float NetworkBrakeRampInv = 1f / NetworkBrakeRampTicks;

    private ushort[] itemIds = new ushort[InitialCapacity];
    private ushort[] generations = new ushort[InitialCapacity];
    private float[] throttle = new float[InitialCapacity];
    private float[] brake = new float[InitialCapacity];
    private float[] steering = new float[InitialCapacity];
    private byte[] sequence = new byte[InitialCapacity];
    private byte[] jitterTicks = new byte[InitialCapacity];
    private uint[] lastInputTick = new uint[InitialCapacity];
    private readonly ushort[] slotByItemId = new ushort[1 << 16];
    private readonly SlotMask networkInputMask = new();
    private readonly SlotMask directInputMask = new();
    private readonly SlotMask sequenceMask = new();
    private readonly SlotMask activeMask = new();
    private int highWater;
    private int activeCount, nextUnused;
    private readonly Stack<int> freeSlots = new();

    internal int SlotCount => highWater;
    internal bool IsActive(int index) => (uint)index < (uint)highWater && activeMask.Contains(index);
    internal bool HasDirectInput(int index) => IsActive(index) && directInputMask.Contains(index);

    internal uint Add(ushort itemId)
    {
        if (itemId == 0 || activeCount == MaximumSlots || slotByItemId[itemId] != 0) { return 0; }
        int index = freeSlots.Count > 0 ? freeSlots.Pop() : nextUnused++;
        VehicleStorage.Ensure(ref itemIds, index + 1);
        VehicleStorage.Ensure(ref generations, index + 1);
        VehicleStorage.Ensure(ref throttle, index + 1);
        VehicleStorage.Ensure(ref brake, index + 1);
        VehicleStorage.Ensure(ref steering, index + 1);
        VehicleStorage.Ensure(ref sequence, index + 1);
        VehicleStorage.Ensure(ref jitterTicks, index + 1);
        VehicleStorage.Ensure(ref lastInputTick, index + 1);
        activeMask.Add(index);
        activeCount++;
        if (index >= highWater) { highWater = index + 1; }
        itemIds[index] = itemId;
        slotByItemId[itemId] = (ushort)(index + 1);
        generations[index]++;
        if (generations[index] == 0) { generations[index] = 1; }
        throttle[index] = 0f;
        steering[index] = 0f;
        brake[index] = 1f;
        sequence[index] = 0;
        jitterTicks[index] = 0;
        lastInputTick[index] = 0;
        return ((uint)generations[index] << 16) | (uint)(index + 1);
    }

    internal ushort GetItemId(int index) => itemIds[index];

    internal bool Contains(ushort itemId)
    {
        if (itemId == 0) { return false; }
        int index = slotByItemId[itemId] - 1;
        return IsActive(index) && itemIds[index] == itemId;
    }

    internal bool TryGetHandle(ushort itemId, out uint handle)
    {
        if (itemId != 0)
        {
            int index = slotByItemId[itemId] - 1;
            if (IsActive(index) && itemIds[index] == itemId)
            {
                handle = HandleAt(index);
                return true;
            }
        }
        handle = 0;
        return false;
    }

    internal bool TryResolve(uint handle, out int index)
    {
        index = (int)(handle & 0xffff) - 1;
        return IsActive(index) && generations[index] == (ushort)(handle >> 16);
    }

    internal float GetThrottle(int index) => throttle[index];
    internal float GetBrake(int index) => brake[index];
    internal float GetSteering(int index) => steering[index];
    internal byte InputAck(int index) => sequence[index];

    internal bool SetInput(uint handle, float drive, float stop, float turn = 0)
    {
        if (!TryResolve(handle, out int index)) { return false; }
        if (!float.IsFinite(drive) || !float.IsFinite(stop) || !float.IsFinite(turn) || turn < -1 || turn > 2 || turn != MathF.Truncate(turn) || drive < -1f || drive > 1f || stop < 0f || stop > 1f) { return false; }
        throttle[index] = drive;
        brake[index] = stop;
        steering[index] = turn;
        directInputMask.Add(index);
        networkInputMask.Remove(index);
        sequenceMask.Remove(index);
        sequence[index] = 0;
        return true;
    }

    internal bool SetNetworkInput(uint handle, byte inputSequence, sbyte drive, bool stop, uint tick, sbyte turn = 0)
    {
        if (!TryResolve(handle, out int index) || drive < -63 || drive > 63 || turn is < -1 or > 2) { return false; }
        if (sequenceMask.Contains(index) && !Sequence8.IsNewer(inputSequence, sequence[index])) { return false; }
        if (lastInputTick[index] != 0u && tick >= lastInputTick[index])
        {
            uint dtTicks = Math.Min(30u, tick - lastInputTick[index]);
            uint excess = dtTicks > 3u ? dtTicks - 3u : 0u;
            int cur = jitterTicks[index];
            jitterTicks[index] = (byte)Math.Min(12, excess > cur ? ((cur * 3 + (int)excess + 3) >> 2) : ((cur * 3 + (int)excess) >> 2));
        }
        sequence[index] = inputSequence;
        lastInputTick[index] = tick;
        sequenceMask.Add(index);
        networkInputMask.Add(index);
        directInputMask.Remove(index);
        throttle[index] = drive * (1f / 63f);
        brake[index] = stop ? 1f : 0f;
        steering[index] = turn;
        return true;
    }

    internal void UpdateNetworkFailsafe(uint tick)
    {
        for (int word = 0; word < networkInputMask.WordCount; word++)
        {
            ulong pending = networkInputMask.Word(word);
            while (pending != 0)
            {
                int index = word * 64 + BitOperations.TrailingZeroCount(pending);
                pending &= pending - 1;
                uint hold = NetworkHoldTicks + Math.Min(12u, (uint)jitterTicks[index] * 2u);
                uint age = tick - lastInputTick[index];
                if (age <= hold) continue;
                throttle[index] = steering[index] = 0f;
                uint rampAge = age - hold;
                float failsafeBrake = MathF.Min(1f, rampAge * NetworkBrakeRampInv);
                brake[index] = MathF.Max(brake[index], failsafeBrake);
                if (age < NetworkResetTicks) continue;
                brake[index] = 1f;
                sequence[index] = 0;
                jitterTicks[index] = 0;
                networkInputMask.Remove(index);
                sequenceMask.Remove(index);
            }
        }
    }

    internal void ResetNetworkInput(int index)
    {
        if (!IsActive(index)) { return; }
        sequenceMask.Remove(index);
        networkInputMask.Remove(index);
        sequence[index] = 0;
        jitterTicks[index] = 0;
        lastInputTick[index] = 0;
        throttle[index] = 0f;
        steering[index] = 0f;
        brake[index] = 1f;
    }

    internal void ClearDirectInput(int index)
    {
        if (!IsActive(index)) { return; }
        directInputMask.Remove(index);
        throttle[index] = 0f;
        steering[index] = 0f;
        brake[index] = 1f;
    }

    internal uint HandleAt(int index) => ((uint)generations[index] << 16) | (uint)(index + 1);

    internal void RemoveAt(int index)
    {
        if (!IsActive(index)) { return; }
        ushort itemId = itemIds[index];
        activeMask.Remove(index);
        networkInputMask.Remove(index);
        directInputMask.Remove(index);
        sequenceMask.Remove(index);
        if (itemId != 0 && slotByItemId[itemId] == index + 1) { slotByItemId[itemId] = 0; }
        itemIds[index] = 0;
        throttle[index] = 0f;
        steering[index] = 0f;
        brake[index] = 1f;
        sequence[index] = 0;
        jitterTicks[index] = 0;
        lastInputTick[index] = 0;
        freeSlots.Push(index);
        activeCount--;
        while (highWater > 0 && !IsActive(highWater - 1)) { highWater--; }
    }

    internal void Clear()
    {
        for (int index = 0; index < highWater; index++)
        {
            if (!IsActive(index)) continue;
            ushort itemId = itemIds[index];
            if (itemId != 0) { slotByItemId[itemId] = 0; }
            itemIds[index] = 0;
            throttle[index] = steering[index] = 0f;
            brake[index] = 1f;
            sequence[index] = 0;
            jitterTicks[index] = 0;
            lastInputTick[index] = 0;
        }
        activeMask.Clear();
        highWater = 0;
        activeCount = nextUnused = 0;
        freeSlots.Clear();
        networkInputMask.Clear();
        directInputMask.Clear();
        sequenceMask.Clear();
    }
}
