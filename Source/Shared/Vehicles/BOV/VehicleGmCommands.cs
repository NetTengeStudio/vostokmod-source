using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Plugins;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Physics;
using Microsoft.Xna.Framework;
using Vostok.Core;
#if SERVER
using Barotrauma.Networking;
#endif

namespace Vostok.Vehicles;

internal sealed class VehicleGmCommands
{
    private readonly Dictionary<object, Pending> pending = new();
    private readonly object localConsole = new();
    private sealed record Pending(bool Delete, Item[] Items, double Expires);
    internal const string TeleportCommand = "teleporttank", DiagnosticsCommand = "bovrotordiag", TruckDiagnosticsCommand = "bovtruckdiag";
    private static readonly Identifier VehicleTagId = Plugin.VehicleTag.ToIdentifier();

    internal VehicleGmCommands()
    {
        if (VostokServices.Console == null) return;
        Register("deletetank", true);
        Register("repairtank", false);
        ModCommands.Register("vostok_anim_debug", "К-4310 — активные переходы, фаза и счётчики поз.", _ => VehicleBoardingService.Diagnostics());
        ModCommands.Register("vostok_anim_speed", "К-4310 — темп следующих переходов [0.65..1.35]. В сети задаётся сервером.", args =>
        {
            if (args.Length != 0 && GameMain.NetworkMember?.IsClient == true)
            {
                ModLog.Message("Темп задаётся в консоли сервера.");
                return;
            }
            if (args.Length == 1 && float.TryParse(args[0].Replace(',', '.'), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out float value) && float.IsFinite(value))
                VehicleBoardingService.Tempo = Math.Clamp(value, .65f, 1.35f);
            ModLog.Message($"K4310 speed={VehicleBoardingService.Tempo:F2}");
        });
#if CLIENT
        ModCommands.Register(TeleportCommand, TeleportCommand + " [id]: перенести технику в точку курсора вместе с экипажем.", CommandFlags.IsCheat,
            args => Teleport(args, LocalCursor(), text => ModLog.Message(text, Color.Yellow)));
        ModCommands.Register(DiagnosticsCommand, DiagnosticsCommand + " [stream]: состояние шасси, ротора и двигателей всех вертолётов; stream включает и выключает запись раз в две секунды.", CommandFlags.DoNotRelayToServer,
            args => Diagnostics(args, text => ModLog.Message(text, Color.Yellow)), () => [["stream"]]);
        ModCommands.Register(TruckDiagnosticsCommand, "bovtruckdiag [stream|draw]: масса, центр масс, двигатель, сцепление и контакты грузовиков; draw показывает коллайдеры и ход подвески.", CommandFlags.DoNotRelayToServer,
            args => TruckDiagnostics(args), () => [["stream", "draw"]]);
        ModCommands.Register("spawntank", "spawntank [модель] [ally/enemy/neutral]: создать машину под курсором (" + string.Join("/", VehicleModelCatalog.Names()) + ").", CommandFlags.IsCheat,
            args => Spawn(args, LocalCursor(), Character.Controlled?.TeamID ?? CharacterTeamType.Team1, text => ModLog.Message(text, Color.Yellow)),
            () => [VehicleModelCatalog.Names(), ["ally", "enemy", "neutral"]]);
#else
        ModCommands.Register(TeleportCommand, TeleportCommand + " [id]: перенести технику в точку курсора вместе с экипажем.", CommandFlags.IsCheat,
            args => Teleport(args, LocalCursor(), text => ModLog.Message(text, Color.Yellow)),
            (client, cursor, args) => { if (!Permitted(client)) return; Teleport(args, cursor, text => GameMain.Server.SendConsoleMessage(text, client, Color.Yellow)); });
        ModCommands.Register(DiagnosticsCommand, DiagnosticsCommand + " [stream]: состояние шасси, ротора и двигателей всех вертолётов; stream включает и выключает запись раз в две секунды.", CommandFlags.None,
            args => Diagnostics(args, text => ModLog.Message(text, Color.Yellow)),
            (client, _, args) => { if (!Permitted(client)) return; Diagnostics(args, text => GameMain.Server.SendConsoleMessage(text, client, Color.Yellow)); },
            () => [["stream"]]);
        ModCommands.Register(TruckDiagnosticsCommand, "bovtruckdiag [stream|draw]: масса, центр масс, двигатель, сцепление и контакты грузовиков; draw показывает коллайдеры и ход подвески.", CommandFlags.None,
            args => TruckDiagnostics(args), null, () => [["stream", "draw"]]);
        ModCommands.Register("spawntank", "spawntank [модель] [ally/enemy/neutral]: создать машину под курсором (" + string.Join("/", VehicleModelCatalog.Names()) + ").", CommandFlags.IsCheat,
            args => Spawn(args, LocalCursor(), CharacterTeamType.Team1, text => ModLog.Message(text, Color.Yellow)),
            (client, cursor, args) => { if (!Permitted(client)) return; Spawn(args, cursor, client.Character?.TeamID ?? CharacterTeamType.Team1, text => GameMain.Server.SendConsoleMessage(text, client, Color.Yellow)); },
            () => [VehicleModelCatalog.Names(), ["ally", "enemy", "neutral"]]);
#endif
    }

    private static void TruckDiagnostics(string[] args)
    {
        if (args.Length > 0 && args[0] == "stream")
        {
            WheeledDiagnostics.Streaming = !WheeledDiagnostics.Streaming;
            ModLog.Message("BOV_TRUCK stream=" + WheeledDiagnostics.Streaming, Color.Yellow);
            return;
        }
        if (args.Length > 0 && args[0] == "draw")
        {
#if CLIENT && SNOW_RD
            WheeledDiagnostics.DrawEnabled = !WheeledDiagnostics.DrawEnabled;
            ModLog.Message("BOV_TRUCK draw=" + WheeledDiagnostics.DrawEnabled, Color.Yellow);
#else
            ModLog.Message("BOV_TRUCK draw requires a SNOW_RD client", Color.Yellow);
#endif
            return;
        }
        for (int i = 0; i < Plugin.VehicleSlotCount; i++)
            if (Plugin.VehicleAt(i) is { Removed: false } item && item.GetComponent<VostokVehicleComponent>()?.Spec.Wheeled != null &&
                Plugin.TryGetVehicleTelemetry(item.ID, out _))
                ModLog.Message(Plugin.DescribeTruck(item.ID), Color.Yellow);
    }

    internal static string DescribeRotorcraft(Item item)
    {
        if (item.GetComponent<VostokVehicleComponent>() is not { Rotor: { } runtime } tracked || item.body?.FarseerBody is not { } body) return null;
        Plugin.TryGetVehicleModules(item.ID, out VehicleModuleState modules);
        int contacts = 0;
        for (var edge = body.ContactList; edge != null; edge = edge.Next) if (edge.Contact.IsTouching) contacts++;
        return Rotorcraft.RotorcraftDiagnostics.Describe(item.ID, runtime, new Rotorcraft.RotorcraftBodyReading(body.Position.X, body.Position.Y, body.LinearVelocity.X, body.LinearVelocity.Y,
            body.Rotation, body.AngularVelocity, body.Awake, modules?.Health(VehicleModuleId.LandingGear) ?? -1f, modules?.Health(VehicleModuleId.Hydraulics) ?? -1f,
            modules?.Health(VehicleModuleId.UpperRotor) ?? -1f, modules?.Health(VehicleModuleId.LowerRotor) ?? -1f, tracked.Ignition.Requested, contacts));
    }

    private static void Diagnostics(string[] args, Action<string> reply)
    {
        if (args.Length > 0 && args[0] == "stream")
        {
            Rotorcraft.RotorcraftDiagnostics.Streaming = !Rotorcraft.RotorcraftDiagnostics.Streaming;
            reply(Rotorcraft.RotorcraftDiagnostics.Streaming ? "Запись состояния вертолётов включена." : "Запись состояния вертолётов выключена.");
            return;
        }
        int found = 0;
        for (int i = 0; i < Plugin.VehicleSlotCount; i++)
        {
            if (Plugin.VehicleAt(i) is not { Removed: false } item || DescribeRotorcraft(item) is not { } text) continue;
            reply(text);
            found++;
        }
        if (found == 0) reply("Вертолётов нет.");
    }

#if SERVER
    private static bool Permitted(Client client)
    {
        if (client?.Connection == null || GameMain.Server == null) return false;
        return client.Connection == GameMain.Server.OwnerConnection || client.HasPermission(ClientPermissions.ConsoleCommands);
    }
#endif

    private static void Teleport(string[] args, Vector2 cursor, Action<string> reply)
    {
        if (GameMain.NetworkMember?.IsClient == true) return;
        if (args.Length != 1 || !ushort.TryParse(args[0], out ushort id) || Entity.FindEntityByID(id) is not Item { Removed: false } vehicle ||
            !vehicle.HasTag(VehicleTagId))
        { reply("Использование: " + TeleportCommand + " [id техники]"); return; }
        reply(Plugin.TeleportVehicle(vehicle, cursor) ? "Техника " + id + " перенесена." : "Перенос невозможен.");
    }

    internal static Item VehicleUnderCursor(Vector2 cursor) => UnderCursor(cursor);

    private static Vector2 LocalCursor()
    {
#if CLIENT
        if (Screen.Selected?.Cam != null) return Screen.Selected.Cam.ScreenToWorld(PlayerInput.MousePosition);
#endif
        return Vector2.Zero;
    }

    private static string SpawnUsage => "Использование: spawntank [" + string.Join("/", VehicleModelCatalog.Names()) + "] [ally/enemy/neutral]";

    private static void Spawn(string[] args, Vector2 cursor, CharacterTeamType callerTeam, Action<string> reply)
    {
        if (GameMain.NetworkMember?.IsClient == true) return;
        if (args.Length != 2 || !float.IsFinite(cursor.X) || !float.IsFinite(cursor.Y) || MathF.Abs(cursor.X) > 10000000 || MathF.Abs(cursor.Y) > 10000000)
        { reply(SpawnUsage); return; }
        string model = args[0].ToLowerInvariant();
        string identifier = VehicleModelCatalog.Contains(model) ? VehicleModelCatalog.Get(model).VehiclePrefab : null;
        if (identifier == null || args[1].ToLowerInvariant() is not ("ally" or "enemy" or "neutral"))
        { reply(SpawnUsage); return; }
        if (Entity.Spawner == null || !ItemPrefab.Prefabs.TryGet(identifier.ToIdentifier(), out ItemPrefab prefab))
        { reply("Спавн техники доступен в загруженной игровой сессии."); return; }
        if (callerTeam is not (CharacterTeamType.Team1 or CharacterTeamType.Team2)) callerTeam = CharacterTeamType.Team1;
        CharacterTeamType team = args[1].ToLowerInvariant() switch
        { "ally" => callerTeam, "enemy" => callerTeam == CharacterTeamType.Team1 ? CharacterTeamType.Team2 : CharacterTeamType.Team1, _ => CharacterTeamType.None };
        Entity.Spawner.AddItemToSpawnQueue(prefab, cursor, onSpawned: item =>
        {
            if (item.GetComponent<VostokVehicleComponent>() is { } tracked) tracked.VehicleTeam = team;
            Plugin.RegisterVehicle(item);
        });
        reply("Машина " + model + " поставлена в очередь спавна. Сторона: " + team);
    }

    private void Register(string name, bool delete)
    {
#if CLIENT
        ModCommands.Register(name, name + " [all/cursor]: управление техникой; all требует ДА/НЕТ.", CommandFlags.IsCheat,
            args => Local(delete, args), () => [["all", "cursor"], ["ДА", "НЕТ"]]);
#else
        ModCommands.Register(name, name + " [all/cursor]: управление техникой; all требует ДА/НЕТ.", CommandFlags.IsCheat,
            args => Local(delete, args),
            (client, cursor, args) =>
            {
                if (!Permitted(client)) return;
                Execute(client, delete, cursor, args, text => GameMain.Server.SendConsoleMessage(text, client, Color.Yellow));
            },
            () => [["all", "cursor"], ["ДА", "НЕТ"]]);
#endif
    }

    private void Local(bool delete, string[] args)
    {
        if (GameMain.NetworkMember?.IsClient == true) return;
        Execute(localConsole, delete, LocalCursor(), args, text => ModLog.Message(text, Color.Yellow));
    }

    private void Execute(object caller, bool delete, Vector2 cursor, string[] args, Action<string> reply)
    {
        if (args.Length is < 1 or > 2 || !float.IsFinite(cursor.X) || !float.IsFinite(cursor.Y))
        { reply("Использование: " + Name(delete) + " [all/cursor]"); return; }
        if (args[0].Equals("cursor", StringComparison.OrdinalIgnoreCase) && args.Length == 1)
        {
            Item selected = UnderCursor(cursor);
            if (selected == null) { reply("Под курсором нет техники."); return; }
            Apply(selected, delete); reply("Техника " + selected.ID + (delete ? " удалена." : " отремонтирована.")); return;
        }
        if (!args[0].Equals("all", StringComparison.OrdinalIgnoreCase))
        { reply("Использование: " + Name(delete) + " [all/cursor]"); return; }
        if (args.Length == 2)
        {
            if (!pending.Remove(caller, out Pending request) || request.Delete != delete || request.Expires < Timing.TotalTime)
            { reply("Подтверждение отсутствует или истекло. Повторите " + Name(delete) + " all."); return; }
            if (!args[1].Equals("ДА", StringComparison.OrdinalIgnoreCase))
            { reply("Операция отменена."); return; }
            int affected = 0;
            foreach (Item item in request.Items)
                if (item is { Removed: false }) { Apply(item, delete); affected++; }
            reply("Обработано машин: " + affected); return;
        }
        foreach (object expired in pending.Where(entry => entry.Value.Expires < Timing.TotalTime).Select(entry => entry.Key).ToArray())
            pending.Remove(expired);
        if (pending.Count >= 128 && !pending.ContainsKey(caller)) { reply("Слишком много ожидающих операций."); return; }
        var items = new List<Item>();
        for (int i = 0; i < Plugin.VehicleSlotCount; i++) if (Plugin.VehicleAt(i) is { Removed: false } item) items.Add(item);
        if (items.Count == 0) { reply("Техники нет."); return; }
        pending[caller] = new Pending(delete, items.ToArray(), Timing.TotalTime + 30);
        reply((delete ? "Удалить" : "Отремонтировать") + " машин: " + items.Count + "? ДА/НЕТ — " + Name(delete) + " all ДА или all НЕТ (30 секунд).");
    }

    private static string Name(bool delete) => delete ? "deletetank" : "repairtank";

    private static Item UnderCursor(Vector2 cursor)
    {
        Item best = null; float distance = float.MaxValue;
        for (int i = 0; i < Plugin.VehicleSlotCount; i++)
        {
            if (Plugin.VehicleAt(i) is not { Removed: false } item) continue;
            Rectangle rect = item.WorldRect;
            if (cursor.X < rect.Left || cursor.X > rect.Right || cursor.Y > rect.Y || cursor.Y < rect.Y - rect.Height) continue;
            float candidate = Vector2.DistanceSquared(cursor, item.WorldPosition);
            if (candidate < distance) { best = item; distance = candidate; }
        }
        return best;
    }

    private static void Apply(Item item, bool delete)
    {
        if (GameMain.NetworkMember?.IsClient == true || item.Removed) return;
        if (delete)
        {
            VehicleBoardingService.RemoveItem(item.ID);
            if (Entity.Spawner != null) Entity.Spawner.AddEntityToRemoveQueue(item);
            else item.Remove();
            return;
        }
        if (item.GetComponent<VostokVehicleComponent>() is not { } tracked) return;
        for (VehicleModuleId module = 0; module < VehicleModuleId.Count; module++)
            if (module is not (VehicleModuleId.Driver or VehicleModuleId.Gunner or VehicleModuleId.Commander)) tracked.Modules.Repair(module, 1);
        tracked.TurretDetached = false;
        tracked.WreckFireSeconds = 0; tracked.FireSuppressionSeconds = 30;
        tracked.Tactical.WreckAge = 0;
        tracked.EngineTemperatureC = 10; tracked.BarrelTemperatureC = 10;
        tracked.Tactical.CookoffAge = -1; tracked.Tactical.CookoffStage = 0; tracked.Tactical.CookoffRounds = 0; tracked.Tactical.TurretRetained = false; tracked.Tactical.RearmProtection();
        tracked.Tactical.MachineGunHeat = 0;
        tracked.Decals.Restore("");
        item.Condition = item.MaxCondition;
    }

    internal void Reset()
    {
        pending.Clear();
        WheeledDiagnostics.Streaming = WheeledDiagnostics.DrawEnabled = false;
    }
}
