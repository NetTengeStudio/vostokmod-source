using System;
using Barotrauma;
using Barotrauma.Networking;
using HarmonyLib;

namespace Vostok.Vehicles.Physics;

internal static class VehicleRadio
{
    internal const float RangeDisplay = 600000;
    internal static bool Route(Character sender, Character recipient, out bool handled, out float distance)
    {
        handled = false; distance = 0;
        if (!VostokVehicleRiderComponent.TryGetSeat(sender, out Item source, out _)) return false;
        handled = true;
        if (sender is not { Removed: false, IsDead: false } || sender.SpeechImpediment >= 100 || source.Condition <= 0 ||
            !VostokVehicleRiderComponent.TryGetSeat(recipient, out Item target, out _) || recipient.IsDead || recipient.Removed) return false;
        if (source == target) return true;
        var a = source.GetComponent<VostokVehicleComponent>(); var b = target.GetComponent<VostokVehicleComponent>();
        if (a.Tactical.RadioMode != 1 || b.Tactical.RadioMode != 1 || a.Tactical.RadioChannel != b.Tactical.RadioChannel ||
            sender.TeamID != recipient.TeamID || a.Modules.Health(VehicleModuleId.Radio) <= .1f ||
            b.Modules.Health(VehicleModuleId.Radio) <= .1f || a.Modules.Health(VehicleModuleId.Electrical) <= .1f ||
            b.Modules.Health(VehicleModuleId.Electrical) <= .1f) return false;
        distance = Microsoft.Xna.Framework.Vector2.Distance(source.WorldPosition, target.WorldPosition) / RangeDisplay;
        return distance < 1;
    }
    internal static void Install(Harmony harmony)
    {
#if SERVER
        harmony.Patch(AccessTools.Method(typeof(VoipServer), "CanReceive"), prefix: new HarmonyMethod(typeof(VehicleRadio), nameof(Voice)));
        harmony.Patch(AccessTools.Method(typeof(GameServer), nameof(GameServer.SendChatMessage), new[] {
            typeof(string), typeof(ChatMessageType?), typeof(Client), typeof(Character), typeof(PlayerConnectionChangeType), typeof(ChatMode), typeof(Client) }),
            prefix: new HarmonyMethod(typeof(VehicleRadio), nameof(Text)));
#endif
    }
#if SERVER
    private static bool Voice(Client sender, Client recipient, ref float distanceFactor, ref bool isRadio, ref bool __result)
    {
        if (Screen.Selected != GameMain.GameScreen || sender?.Character == null || sender.Character.IsDead ||
            sender.Muted || recipient?.Character == null || recipient.Character.IsDead) return true;
        if (sender.VoipQueue.ForceLocal && VostokVehicleRiderComponent.TryGetSeat(sender.Character, out Item source, out _) &&
            (!VostokVehicleRiderComponent.TryGetSeat(recipient.Character, out Item target, out _) || source != target)) return true;
        bool allowed = Route(sender.Character, recipient.Character, out bool handled, out float distance);
        if (!handled) return true;
        distanceFactor = Math.Clamp(distance, 0, 1); isRadio = true; __result = allowed; return false;
    }
    private static bool Text(GameServer __instance, string message, ChatMessageType? type, Client senderClient, ChatMode chatMode)
    {
        if (!__instance.GameStarted || senderClient?.Character is not { Removed: false, IsDead: false } sender ||
            senderClient.Muted || sender.SpeechImpediment >= 100 || !VostokVehicleRiderComponent.TryGetSeat(sender, out Item source, out _)) return true;
        string command = ChatMessage.GetChatMessageCommand(message, out string body);
        bool radio = type == ChatMessageType.Radio || type == null &&
            (chatMode == ChatMode.Radio || command.Equals("r", StringComparison.OrdinalIgnoreCase) || command.Equals("radio", StringComparison.OrdinalIgnoreCase));
        if (!radio || command.Length > 0 && !command.Equals("r", StringComparison.OrdinalIgnoreCase) && !command.Equals("radio", StringComparison.OrdinalIgnoreCase)) return true;
        if (string.IsNullOrWhiteSpace(body)) return false;
        VehicleTacticalState s = source.GetComponent<VostokVehicleComponent>().Tactical;
        string text = (s.RadioMode == 0 ? "[INTERCOM] " : "[CH " + s.RadioChannel + "] ") + body;
        foreach (Client recipient in __instance.ConnectedClients)
        {
            if (recipient.Connection == null || recipient != senderClient && !Route(sender, recipient.Character, out _, out _)) continue;
            __instance.SendDirectChatMessage(ChatMessage.Create(sender.DisplayName, text, ChatMessageType.Radio, sender, senderClient), recipient);
        }
        return false;
    }
#endif
}
