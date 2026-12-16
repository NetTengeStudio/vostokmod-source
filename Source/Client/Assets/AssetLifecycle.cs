using System;
using System.IO;
using System.Threading;
using Barotrauma;
using Barotrauma.Networking;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Vostok.Core;
using Vostok.Inv;
using Vostok.Menu;

namespace Vostok.Assets;

internal sealed class AssetLifecycle : IModule
{
    private static AssetCycle cycle;
    private static GraphicsDevice device;
    private static GUIMessageBox dialog;
    private static Option<ConnectCommand> deferred;
    private static volatile bool mounted;
    private static bool prompt, canRestart;
    private static int dirty;
    private static string detail;
    internal static AssetPhase Phase => cycle.Phase;

    public void Attach(Harmony harmony)
    {
        harmony.Patch(AccessTools.Method(typeof(ContentPackageManager.EnabledPackages), "SortContent", Type.EmptyTypes),
            postfix: ModuleHost.Bind(typeof(AssetLifecycle), nameof(Changed)));
        harmony.Patch(AccessTools.Method(typeof(GameMain), "Update", new[] { typeof(GameTime) }),
            prefix: ModuleHost.Bind(typeof(AssetLifecycle), nameof(Tick)));
        harmony.Patch(AccessTools.Method(typeof(MainMenuScreen), "SelectTab", new[] { typeof(MainMenuScreen.Tab) }),
            prefix: ModuleHost.Bind(typeof(AssetLifecycle), nameof(Enter)));
        mounted = true;
    }

    public void RoundStart() { }

    internal static void Changed()
    {
        if (mounted) Interlocked.Exchange(ref dirty, 1);
    }

    public void Release()
    {
        mounted = false;
        Interlocked.Exchange(ref dirty, 0);
        RunUi(Restore);
    }

    internal static void RunUi(CrossThread.TaskDelegate task)
    {
        Exception failure = null;
        void Execute()
        {
            try { task(); }
            catch (Exception exception) { failure = exception; }
        }
        if (GameMain.MainThread == null || Thread.CurrentThread == GameMain.MainThread) Execute();
        else if (!GameMain.IsExiting) CrossThread.RequestExecutionOnMainThread(Execute);
        if (failure != null) ModLog.Error("Vostok UI cleanup: " + failure.Message);
    }

    private static void Restore()
    {
        cycle.Stop();
        prompt = canRestart = false;
        detail = null;
        device = null;
        ResumeConnection();
        try { Close(); }
        finally
        {
            try { VanillaSlotSprite.Release(); }
            finally { StyleLease.Release(); }
        }
    }

    private static bool Enter(MainMenuScreen.Tab __0) =>
        __0 is MainMenuScreen.Tab.Settings or MainMenuScreen.Tab.Mods or MainMenuScreen.Tab.ExtraContent or
            MainMenuScreen.Tab.Credits or MainMenuScreen.Tab.Empty || AllowEntry();

    internal static bool AllowEntry()
    {
        if (!mounted || Thread.CurrentThread != GameMain.MainThread) return false;
        if (Volatile.Read(ref dirty) == 0 && cycle.Phase == AssetPhase.Ready && VanillaSlotSprite.Ready &&
            ReferenceEquals(device, GameMain.Instance?.GraphicsDevice)) return true;
        if (cycle.Phase == AssetPhase.Ready) cycle.Request();
        if (cycle.Phase == AssetPhase.Blocked) prompt = true;
        Tick();
        return cycle.Phase == AssetPhase.Ready && Volatile.Read(ref dirty) == 0;
    }

    private static void Tick()
    {
        if (!mounted || GameMain.IsExiting || GameMain.Instance is not { } game) return;
        if (!game.HasLoaded) { HoldConnection(game); return; }
        if (Volatile.Read(ref dirty) != 0 && Interlocked.Exchange(ref dirty, 0) != 0) cycle.Request();
        if (cycle.Phase == AssetPhase.Ready)
        {
            if (ReferenceEquals(device, game.GraphicsDevice) && (!game.ConnectCommand.IsSome() || VanillaSlotSprite.Ready)) return;
            cycle.Request();
        }
        if (cycle.Phase == AssetPhase.Pending && !game.LoadingScreenOpen && GameMain.MainMenuScreen != null &&
            game.GraphicsDevice is { IsDisposed: false } && TextureLoader.PlaceHolderTexture != null && GameMain.GameSession?.IsRunning != true &&
            cycle.Begin(out int ticket)) Apply(ticket);
        if (cycle.Phase == AssetPhase.Ready && Volatile.Read(ref dirty) == 0) ResumeConnection();
        else HoldConnection(game);
        if (prompt && ClientRestart.SafeMenu && GUIMessageBox.VisibleBox == null) Show();
    }

    private static void HoldConnection(GameMain game)
    {
        if (!game.ConnectCommand.IsSome() || GameMain.NetworkMember != null || GameMain.GameSession?.IsRunning == true) return;
        deferred = game.ConnectCommand;
        game.ConnectCommand = Option<ConnectCommand>.None();
    }

    private static void ResumeConnection()
    {
        if (!deferred.IsSome()) return;
        if (GameMain.Instance is { } game && !GameMain.IsExiting && !game.ConnectCommand.IsSome() &&
            GameMain.NetworkMember == null && GameMain.GameSession?.IsRunning != true)
            game.ConnectCommand = deferred;
        deferred = Option<ConnectCommand>.None();
    }

    private static void Apply(int ticket)
    {
        Close();
        try
        {
            if (ModAssets.Package == null) throw new AssetFault("Нет активного пакета Vostok.");
            InvUi.CheckHooks();
            using var styles = new StyleLease();
            styles.Prepare(ModAssets.Package);
            var inventory = VanillaSlotSprite.Prepare();
            RequireTexture("Content/HUD/handsymbol.png");
            RequireTexture("Content/HUD/handsymbol2.png");
            styles.Bind();
            if (!MenuRuntime.Attached || !MenuRuntime.RefreshAssets()) throw new AssetFault("Не загружены ресурсы главного меню.");
            if (!mounted || cycle.Revision != ticket || Volatile.Read(ref dirty) != 0) return;
            InvUi.Reset();
            inventory.Commit();
            styles.Commit();
            device = GameMain.Instance.GraphicsDevice;
            cycle.Complete(ticket, true);
            prompt = canRestart = false;
            detail = null;
        }
        catch (Exception error)
        {
            if (!cycle.Complete(ticket, false)) return;
            prompt = true;
            canRestart = error is AssetFault { Restart: true };
            detail = error is AssetFault ? error.Message : "Не удалось обновить интерфейс. Проверьте файлы мода.";
            ModLog.Warning("Vostok UI: " + error.Message);
        }
    }

    private static void RequireTexture(string path)
    {
        if (!File.Exists(ModAssets.Resolve(path)) || !TextureStore.Valid(TextureStore.Optional(path)))
            throw new AssetFault("Не загружен " + path);
    }

    private static void Close()
    {
        if (dialog == null) return;
        foreach (var button in dialog.Buttons) button.OnClicked = null;
        if (!dialog.Closed) dialog.Close();
        dialog = null;
    }

    private static void Show()
    {
        prompt = false;
        Close();
        var actions = canRestart
            ? new LocalizedString[] { "Перезапустить игру", "Повторить проверку", "Назад" }
            : new LocalizedString[] { "Повторить проверку", "Назад" };
        dialog = new GUIMessageBox("ВОСТОК  /  Интерфейс", detail + (canRestart
            ? "\n\nПотребуется перезапуск. Текущий порядок модов сохранится."
            : "\n\nПроверьте установку и порядок модов перед входом в игру."), actions,
            minSize: new Point(Math.Min(580, GameMain.GraphicsWidth - 40), 0), tag: "vostok.assets");
        dialog.Header.TextColor = new Color(225, 203, 160);
        dialog.Buttons[^1].OnClicked = Back;
        dialog.Buttons[^2].OnClicked = Retry;
        if (canRestart) dialog.Buttons[0].OnClicked = Restart;
    }

    private static bool Back(GUIButton button, object data) { Close(); return true; }
    private static bool Retry(GUIButton button, object data) { Close(); Changed(); return true; }

    private static bool Restart(GUIButton button, object data)
    {
        if (Volatile.Read(ref dirty) != 0 || !canRestart || dialog == null || !ReferenceEquals(dialog.Buttons[0], button) || !cycle.Relaunch(cycle.Revision)) return false;
        button.Enabled = false;
        try { ClientRestart.Run(); Close(); }
        catch (Exception error)
        {
            cycle.CancelRelaunch();
            ModLog.Warning("Vostok restart: " + error.Message);
            detail = "Перезапуск отменён. Проверьте запись config_player.xml и разрешения модов.";
            Close();
            prompt = true;
        }
        return true;
    }
}
