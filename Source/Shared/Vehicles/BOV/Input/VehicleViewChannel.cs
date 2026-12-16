using Vostok.Core;
using System;
using Barotrauma;
using Barotrauma.Networking;
using Vostok.Vehicles.Core;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Input;

internal static class VehicleViewChannel
{
    private const string NetworkId = "vostok.vehicles.view.v1";
    private const int PayloadBits = 96;
    private static bool active;

    internal static void Initialize()
    {
        active = true;
#if SERVER
        Array.Clear(Views);
        VostokNet.ReceiveFrame(NetworkId, Receive);
#else
        lastSent = double.NegativeInfinity;
        VostokNet.ReceiveFrame(NetworkId, ReceiveDummy);
#endif
    }

    internal static void Dispose()
    {
        active = false;
#if SERVER
        Array.Clear(Views);
#endif
    }

#if SERVER
    private const double ViewLifetime = 2.0;
    private struct View { internal Client Client; internal Vector2 Centre; internal float Radius; internal double ReceivedAt; }
    private static readonly View[] Views = new View[64];

    private static void Receive(IReadMessage message, Client client)
    {
        if (!active || !VehicleConfigChannel.IsVerified(client) || message.BitPosition < 0 || message.LengthBits - message.BitPosition != PayloadBits) return;
        Vector2 centre = new(message.ReadSingle(), message.ReadSingle());
        float radius = message.ReadSingle();
        if (!float.IsFinite(centre.X) || !float.IsFinite(centre.Y) || !float.IsFinite(radius) || radius < 0) return;
        int slot = -1;
        for (int i = 0; i < Views.Length; i++)
        {
            if (ReferenceEquals(Views[i].Client, client)) { slot = i; break; }
            if (slot < 0 && (Views[i].Client == null || Timing.TotalTime - Views[i].ReceivedAt > ViewLifetime * 4)) slot = i;
        }
        if (slot < 0) return;
        Views[slot] = new View { Client = client, Centre = centre, Radius = MathF.Min(radius, ViewInterest.MaximumViewRadius), ReceivedAt = Timing.TotalTime };
    }

    internal static bool TryGet(Client client, out Vector2 centre, out float radius)
    {
        for (int i = 0; i < Views.Length; i++)
            if (ReferenceEquals(Views[i].Client, client) && Timing.TotalTime - Views[i].ReceivedAt <= ViewLifetime)
            { centre = Views[i].Centre; radius = Views[i].Radius; return true; }
        centre = default; radius = 0;
        return false;
    }

    internal static float InterestDistanceSquared(Client client, Vector2 world)
    {
        bool hasView = TryGet(client, out Vector2 centre, out float radius);
        return ViewInterest.DistanceSquared(client?.Character?.WorldPosition ?? client?.SpectatePos, hasView, centre, radius, world);
    }
#else
    private static void ReceiveDummy(IReadMessage message) { }
    private static double lastSent;
    private static Vector2 lastCentre;
    private static float lastRadius;

    internal static void Update()
    {
        if (!active || !VehicleConfigChannel.IsReady || !VostokNet.IsClientConnected ||
            GameMain.GameScreen?.Cam is not { } cam || Screen.Selected is not GameScreen) return;
        double now = Timing.TotalTime;
        if (now - lastSent < .25) return;
        Rectangle view = cam.WorldView;
        Vector2 centre = cam.WorldViewCenter;
        float radius = .5f * MathF.Sqrt((float)view.Width * view.Width + (float)view.Height * view.Height);
        if (now - lastSent < 1 && Vector2.DistanceSquared(centre, lastCentre) < 200f * 200f && MathF.Abs(radius - lastRadius) < 200f) return;
        lastSent = now; lastCentre = centre; lastRadius = radius;
        IWriteMessage message = VostokNet.StartFrame();
        message.WriteSingle(centre.X); message.WriteSingle(centre.Y); message.WriteSingle(radius);
        VostokNet.SendFrame(NetworkId, message, DeliveryMethod.Unreliable);
    }
#endif
}
