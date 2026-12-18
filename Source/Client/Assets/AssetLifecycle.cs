using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Barotrauma;
using Barotrauma.Networking;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Vostok.Core;
using Vostok.Inv;
using Enabled = Barotrauma.ContentPackageManager.EnabledPackages;

namespace Vostok.Assets;

internal sealed class AssetLifecycle : IModule, IContentModule
{
    private static AssetCycle cycle;
    private static GraphicsDevice device;
    private static GUIMessageBox dialog;
    private static Option<ConnectCommand> deferred;
    private static JoinTarget server, offered;
    private static WeakReference<ClientPeer> dialogPeer;
    private static Task<AssetPreparation> work;
    private static ContentPackage source;
    private static volatile bool mounted;
    private static bool prompt, joinAgain;
    private static int dirty, ticket, offerRevision, connectionRevision, offerConnection;
    private static string detail;
    private static AssetLifecycle owner;
    internal static AssetPhase Phase => Readiness.Phase;
    internal static VostokRuntimeReadiness Readiness => cycle.Read(mounted, Volatile.Read(ref dirty) != 0);

    public void Attach(Harmony harmony)
    {
        var update = AccessTools.Method(typeof(GameMain), "Update", new[] { typeof(GameTime) });
        if (mounted && Harmony.GetPatchInfo(update) is { } info)
            foreach (var hook in info.Prefixes)
                if (hook.PatchMethod?.DeclaringType == typeof(AssetLifecycle)) return;
        harmony.Patch(AccessTools.Method(typeof(Barotrauma.ContentPackageManager.EnabledPackages), "SortContent", Type.EmptyTypes),
            postfix: ModuleHost.Bind(typeof(AssetLifecycle), nameof(Changed)));
        harmony.Patch(update,
            prefix: ModuleHost.Bind(typeof(AssetLifecycle), nameof(Tick)));
        harmony.Patch(AccessTools.Method(typeof(MainMenuScreen), "SelectTab", new[] { typeof(MainMenuScreen.Tab) }),
            prefix: ModuleHost.Bind(typeof(AssetLifecycle), nameof(Enter)));
        harmony.Patch(AccessTools.Method(typeof(NetLobbyScreen), nameof(NetLobbyScreen.Select), Type.EmptyTypes),
            postfix: ModuleHost.Bind(typeof(AssetLifecycle), nameof(Lobby)));
        harmony.Patch(AccessTools.Method(typeof(GameClient), nameof(GameClient.SendJoinOngoingRequest), new[] { typeof(GUIButton) }),
            prefix: ModuleHost.Bind(typeof(AssetLifecycle), nameof(Join)));
        harmony.Patch(AccessTools.Method(typeof(GameClient), "SendStartGameResponse", new[] { typeof(bool) }),
            prefix: ModuleHost.Bind(typeof(AssetLifecycle), nameof(Respond)));
        harmony.Patch(AccessTools.Method(typeof(GameClient), "StartGame", new[] { typeof(IReadMessage) }),
            prefix: ModuleHost.Bind(typeof(AssetLifecycle), nameof(Start)));
        owner = this;
        mounted = true;
        Changed();
    }

    public void OnContentLoaded(Harmony owner) => Changed();
    public void RoundStart() { }

    internal static void Changed()
    {
        if (mounted) Interlocked.Exchange(ref dirty, 1);
    }

    public void Release()
    {
        if (!ReferenceEquals(owner, this)) return;
        owner = null;
        mounted = false;
        Interlocked.Exchange(ref dirty, 0);
        RunUi(Restore);
    }

    internal static void RememberServer(GameClient client, ConnectCommand command)
    {
        if (!mounted || Thread.CurrentThread != GameMain.MainThread || !ReferenceEquals(client, GameMain.Client) ||
            client is not { connected: true, IsServerOwner: false, ClientPeer: { IsActive: true, ServerConnection: not null } } ||
            server?.Current == true || !command.IsClientConnectedToEndpoint()) return;
        server = new JoinTarget(client, command);
        deferred = default;
        ConnectionChanged();
    }

    internal static void ForgetServer(GameClient client)
    {
        if (Thread.CurrentThread != GameMain.MainThread || server?.Owns(client) != true) return;
        server = null;
        joinAgain = false;
        ConnectionChanged();
    }

    private static void ConnectionChanged()
    {
        connectionRevision++;
        if (dialog == null) return;
        Close();
        prompt = Readiness.Blocked;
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
        work = null;
        source = null;
        server = null;
        prompt = joinAgain = false;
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

    private static void Lobby()
    {
        if (Readiness.Blocked) prompt = true;
        Tick();
    }

    private static bool Join(GameClient __instance) => CanJoin(__instance);

    private static void Respond(GameClient __instance, ref bool __0)
    {
        if (__0 && !CanJoin(__instance)) __0 = false;
    }

    private static bool Start(GameClient __instance, ref IEnumerable<CoroutineStatus> __result)
    {
        if (CanJoin(__instance)) return true;
        __result = StayInLobby(__instance);
        return false;
    }

    private static IEnumerable<CoroutineStatus> StayInLobby(GameClient client)
    {
        if (mounted && ReferenceEquals(client, GameMain.Client) && Screen.Selected is NetLobbyScreen lobby &&
            GameMain.GameSession?.IsRunning != true)
        {
            lobby.StopWaitingForStartRound();
            client.GameStarted = true;
            client.roundInitStatus = GameClient.RoundInitStatus.Interrupted;
            client.startGameCoroutine = null;
            lobby.ShowSpectateButton();
            joinAgain = true;
            prompt = true;
        }
        yield return CoroutineStatus.Success;
    }

    private static bool CanJoin(GameClient client)
    {
        if (!mounted || !ReferenceEquals(client, GameMain.Client) || Screen.Selected is not NetLobbyScreen ||
            GameMain.GameSession?.IsRunning == true || client is not { connected: true }) return true;
        if (Thread.CurrentThread != GameMain.MainThread) return Readiness.Ready && !RoutesMissing(client);
        if (AllowEntry() && !RoutesMissing(client)) return true;
        if (cycle.Phase == AssetPhase.Ready && Volatile.Read(ref dirty) == 0)
        {
            cycle.Request();
            if (cycle.Begin(out int revision)) Failed(revision, new AssetFault("Не инициализированы сетевые модули Vostok.", true));
        }
        if (Readiness.Pending) joinAgain = true;
        prompt = true;
        return false;
    }

    private static bool RoutesMissing(GameClient client) => client != null && VostokNet.ServerRequiresMod(client) && !VostokNet.ClientRoutesReady;

    private static bool Live(GameMain game) => device is { IsDisposed: false } && ReferenceEquals(device, game.GraphicsDevice) &&
        VanillaSlotSprite.Ready && TextureStore.HudBatch.Ready;

    internal static bool AllowEntry()
    {
        if (!mounted || Thread.CurrentThread != GameMain.MainThread || GameMain.IsExiting || GameMain.Instance is not { } game) return false;
        if (Readiness.Ready && Live(game)) return true;
        if (Readiness.Blocked) prompt = true;
        Tick();
        return Readiness.Ready && Live(game);
    }

    private static void Tick()
    {
        if (!mounted || GameMain.IsExiting || Thread.CurrentThread != GameMain.MainThread || GameMain.Instance is not { } game) return;
        if (!game.HasLoaded) { HoldConnection(game); return; }
        if (Volatile.Read(ref dirty) != 0)
        {
            cycle.Request();
            Interlocked.Exchange(ref dirty, 0);
            Close();
            prompt = false;
        }
        if (cycle.Phase == AssetPhase.Relaunching) return;
        if (cycle.Phase == AssetPhase.Ready)
        {
            if (Live(game))
            {
                if (deferred.IsSome()) ResumeConnection();
                if (joinAgain) NotifyReady();
                return;
            }
            cycle.Request();
        }
        if (!game.LoadingScreenOpen && GameMain.MainMenuScreen != null && GameMain.GameSession?.IsRunning != true &&
            game.GraphicsDevice is { IsDisposed: false } && TextureLoader.PlaceHolderTexture is { IsDisposed: false })
            Pump();
        if (Readiness.Ready)
        {
            ResumeConnection();
            if (joinAgain) NotifyReady();
            return;
        }
        HoldConnection(game);
        if (dialog != null && (dialog.Closed || !GUIMessageBox.MessageBoxes.Contains(dialog) || !SameSurface()))
        {
            Close();
            prompt = true;
        }
        if (Readiness.Blocked && prompt && (ClientRestart.SafeMenu || ClientRestart.InLobby) && GUIMessageBox.VisibleBox == null) Show();
    }

    private static void Pump()
    {
        if (work is { IsCompleted: false }) return;
        if (cycle.Phase == AssetPhase.Pending && cycle.Begin(out ticket))
        {
            try
            {
                source = ModAssets.Package;
                if (source == null || !Active(source)) throw new AssetFault("Нет активного пакета Vostok.");
                work = AssetPreparation.Start(source);
            }
            catch (Exception error) { work = null; source = null; Failed(ticket, error); }
            return;
        }
        if (cycle.Phase != AssetPhase.Applying || work == null) return;
        var completed = work;
        work = null;
        try
        {
            var batch = completed.GetAwaiter().GetResult();
            if (batch.Failure != null) throw batch.Failure;
            if (!ReferenceEquals(source, ModAssets.Package) || !Active(source)) throw new AssetFault("Изменился пакет Vostok.");
            Apply(batch, source, ticket);
        }
        catch (Exception error) { Failed(ticket, error); }
        finally { source = null; }
    }

    private static bool Active(ContentPackage package)
    {
        if (ReferenceEquals(package, Enabled.Core)) return true;
        var list = Enabled.Regular;
        for (int i = 0; i < list.Count; i++)
            if (ReferenceEquals(list[i], package)) return true;
        return false;
    }

    private static void HoldConnection(GameMain game)
    {
        if (!game.ConnectCommand.IsSome() || GameMain.NetworkMember != null || GameMain.GameSession?.IsRunning == true) return;
        deferred = game.ConnectCommand;
        game.ConnectCommand = default;
        ConnectionChanged();
    }

    private static void ResumeConnection()
    {
        if (!deferred.IsSome()) return;
        if (GameMain.Instance is { } game && !GameMain.IsExiting && !game.ConnectCommand.IsSome() &&
            GameMain.NetworkMember == null && GameMain.GameSession?.IsRunning != true)
            game.ConnectCommand = deferred;
        deferred = default;
    }

    private static bool Current(int revision) => mounted && cycle.Phase == AssetPhase.Applying &&
        cycle.Revision == revision && Volatile.Read(ref dirty) == 0;

    private static void Apply(AssetPreparation batch, ContentPackage package, int revision)
    {
        InvUi.CheckHooks();
        using var styles = new StyleLease();
        styles.Stage(package, batch);
        using var art = TextureStore.HudBatch.Stage(batch);
        var inventory = VanillaSlotSprite.Stage(art.Slot);
        if (!Current(revision)) return;
        styles.Bind();
        if (ClientRestart.InLobby && RoutesMissing(GameMain.Client))
            throw new AssetFault("Не инициализированы сетевые модули Vostok.", true);
        if (!Current(revision)) return;
        var previous = inventory.Commit();
        bool committed = false;
        try
        {
            styles.RefreshMenu();
            if (!Current(revision)) return;
            InvUi.Reset();
            styles.Commit();
            art.Commit();
            device = GameMain.Instance.GraphicsDevice;
            committed = cycle.Complete(revision, true);
            prompt = false;
            detail = null;
        }
        finally { if (!committed) inventory.Undo(previous); }
    }

    private static void Failed(int revision, Exception error)
    {
        if (!cycle.Complete(revision, false, error is AssetFault { Restart: true })) return;
        prompt = true;
        detail = error is AssetFault ? error.Message : "Не удалось обновить интерфейс. Проверьте файлы мода.";
        ModLog.Warning("Vostok UI: " + detail);
    }

    private static void NotifyReady()
    {
        if (!ClientRestart.InLobby)
        {
            if (GameMain.Client == null || GameMain.GameSession?.IsRunning == true) joinAgain = false;
            return;
        }
        if (GUIMessageBox.VisibleBox != null) return;
        joinAgain = false;
        new GUIMessageBox("ВОСТОК  /  Вход", GameMain.Client.GameStarted
            ? "Интерфейс готов. Нажмите «Присоединиться» в лобби, чтобы войти в раунд."
            : "Интерфейс готов. Снова подтвердите готовность в лобби.");
    }

    private static void Close()
    {
        offered = null;
        dialogPeer = null;
        if (dialog == null) return;
        foreach (var button in dialog.Buttons) button.OnClicked = null;
        if (!dialog.Closed) dialog.Close();
        dialog = null;
    }

    private static void Show()
    {
        prompt = false;
        Close();
        offerRevision = cycle.Revision;
        offerConnection = connectionRevision;
        bool lobby = ClientRestart.InLobby;
        if (lobby) dialogPeer = new WeakReference<ClientPeer>(GameMain.Client.ClientPeer);
        offered = lobby && server?.Current == true ? server : null;
        bool restart = Readiness.RestartRequired && ClientRestart.Available(offered) && (!lobby || offered != null);
        bool reconnect = lobby || deferred.IsSome();
        LocalizedString cancel = lobby ? "Отключиться" : "Назад";
        var actions = restart
            ? new LocalizedString[] { reconnect ? "Перезапустить и войти" : "Перезапустить игру", "Повторить проверку", cancel }
            : new LocalizedString[] { "Повторить проверку", cancel };
        string help = restart
            ? "Текущий порядок модов будет сохранён в настройках." + (reconnect ? " Игра снова подключится к серверу. Пароль нужно будет ввести заново." : "")
            : "Проверьте установку и порядок модов перед входом в игру.";
        dialog = new GUIMessageBox("ВОСТОК  /  Интерфейс", detail + "\n\n" + help, actions,
            minSize: new Point(Math.Min(720, GameMain.GraphicsWidth - 40), 0), tag: "vostok.assets");
        dialog.Header.TextColor = new Color(225, 203, 160);
        dialog.Buttons[^1].OnClicked = Back;
        dialog.Buttons[^2].OnClicked = Retry;
        if (restart) dialog.Buttons[0].OnClicked = Restart;
    }

    private static bool SameSurface() => dialogPeer == null ? ClientRestart.SafeMenu :
        ClientRestart.InLobby && dialogPeer.TryGetTarget(out var peer) && ReferenceEquals(peer, GameMain.Client.ClientPeer) &&
        (offered == null || offered.Current);

    private static bool ActiveButton(GUIButton button, Index index) => mounted && SameSurface() && dialog is { Closed: false } &&
        ReferenceEquals(dialog, GUIMessageBox.VisibleBox) && ReferenceEquals(dialog.Buttons[index], button) &&
        cycle.Revision == offerRevision && connectionRevision == offerConnection && Readiness.Blocked;

    private static bool Back(GUIButton button, object data)
    {
        if (!ActiveButton(button, ^1)) return false;
        var client = ClientRestart.InLobby ? GameMain.Client : null;
        deferred = default;
        joinAgain = false;
        Close();
        client?.Quit();
        return true;
    }

    private static bool Retry(GUIButton button, object data)
    {
        if (!ActiveButton(button, ^2)) return false;
        Close();
        Changed();
        return true;
    }

    internal static bool Launching(int revision) => mounted && cycle.Phase == AssetPhase.Relaunching &&
        revision == cycle.Revision && offerConnection == connectionRevision && Volatile.Read(ref dirty) == 0;

    private static bool Restart(GUIButton button, object data)
    {
        if (!ActiveButton(button, 0) || !Readiness.RestartRequired || dialog.Buttons.Count != 3 ||
            !ClientRestart.Available(offered) || !cycle.Relaunch(offerRevision)) return false;
        button.Enabled = false;
        try { ClientRestart.Run(offered, deferred, offerRevision); Close(); }
        catch (Exception)
        {
            cycle.CancelRelaunch();
            ModLog.Warning("Vostok: безопасный перезапуск недоступен.");
            detail = "Перезапуск отменён. Проверьте параметры запуска, запись config_player.xml и разрешения модов. Временные загрузки сервера нужно установить через меню «Моды».";
            Close();
            prompt = true;
        }
        return true;
    }
}
