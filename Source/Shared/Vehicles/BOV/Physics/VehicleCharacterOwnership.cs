#if SERVER
using System;
using Barotrauma;
using Barotrauma.Networking;

namespace Vostok.Vehicles.Physics;

internal static class VehicleCharacterOwnership
{
    internal static Client OwnerFor(Character worker)
    {
        if (GameMain.Server == null) return null;
        var clients = GameMain.Server.ConnectedClients;
        for (int i = 0; i < clients.Count; i++)
            if (clients[i].Character == worker) return clients[i];
        return null;
    }
    internal static bool StillControls(Client owner, Character worker)
    {
        if (owner.Connection == null || owner.Character != worker || GameMain.Server == null) return false;
        var clients = GameMain.Server.ConnectedClients;
        for (int i = 0; i < clients.Count; i++)
            if (ReferenceEquals(clients[i], owner)) return true;
        return false;
    }
}
#endif
