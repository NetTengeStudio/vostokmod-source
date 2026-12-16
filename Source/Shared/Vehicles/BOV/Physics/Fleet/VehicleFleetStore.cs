using System;
using System.Runtime.CompilerServices;
using Barotrauma;
using Vostok.Vehicles.Core;

namespace Vostok.Vehicles.Physics;

internal sealed class VehicleFleetStore
{
    internal readonly VehicleStore Vehicles = new();
    internal HotVehicleStepState[] Hot = new HotVehicleStepState[VehicleStore.InitialCapacity];
    internal VehicleSlotRefs[] Refs = new VehicleSlotRefs[VehicleStore.InitialCapacity];
    internal ColdVehicleBindingState[] Cold = new ColdVehicleBindingState[VehicleStore.InitialCapacity];
    internal VehicleModuleState[] Modules = new VehicleModuleState[VehicleStore.InitialCapacity];
    internal readonly GroundProbe GroundProbe = new();
    internal uint Tick;
#if CLIENT
    internal readonly SlotMask PresentationMask = new();
#endif

    internal static bool IsAuthoritative
    {
        get
        {
#if SERVER
            return true;
#else
            return GameMain.NetworkMember == null;
#endif
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int SlotFromHandle(uint handle) => (int)(handle & 0xffff) - 1;

    internal void EnsureCapacity()
    {
        int count = Vehicles.SlotCount;
        VehicleStorage.Ensure(ref Hot, count);
        VehicleStorage.Ensure(ref Refs, count);
        VehicleStorage.Ensure(ref Cold, count);
        VehicleStorage.Ensure(ref Modules, count);
    }

    internal void Clear()
    {
        Vehicles.Clear();
        Array.Clear(Hot);
        Array.Clear(Refs);
        Array.Clear(Cold);
        Array.Clear(Modules);
        Tick = 0u;
#if CLIENT
        PresentationMask.Clear();
#endif
        GroundProbe.Clear();
    }
}
