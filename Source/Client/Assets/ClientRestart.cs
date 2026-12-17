using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Xml.Linq;
using Barotrauma;
using Barotrauma.Networking;
using Barotrauma.Plugins;
using Vostok.Core;
using Enabled = Barotrauma.ContentPackageManager.EnabledPackages;

namespace Vostok.Assets;

internal sealed class JoinTarget(GameClient client, ConnectCommand command)
{
    private readonly WeakReference<GameClient> owner = new(client);
    private readonly WeakReference<ClientPeer> peer = new(client.ClientPeer);
    private readonly WeakReference<NetworkConnection> connection = new(client.ClientPeer.ServerConnection);
    internal readonly ConnectCommand Command = command;

    internal bool Owns(GameClient instance) => owner.TryGetTarget(out var live) && ReferenceEquals(instance, live);

    internal bool Current => GameMain.Client is { connected: true, IsServerOwner: false, ClientPeer: { IsActive: true } now } current &&
        Owns(current) && peer.TryGetTarget(out var old) && ReferenceEquals(now, old) &&
        connection.TryGetTarget(out var server) && ReferenceEquals(server, now.ServerConnection);
}

internal static class ClientRestart
{
    private static bool Idle => GameMain.Instance is { HasLoaded: true, LoadingScreenOpen: false } &&
        !GameMain.IsExiting && GameMain.GameSession?.IsRunning != true;

    internal static bool SafeMenu => Idle && Screen.Selected is MainMenuScreen && GameMain.NetworkMember == null &&
        Enabled.BackupPackages.Core == null && Enabled.BackupPackages.Regular == null;

    internal static bool InLobby => Idle && Screen.Selected is NetLobbyScreen &&
        GameMain.Client is { connected: true, RoundStarting: false, ClientPeer: { IsActive: true } };

    internal static bool Available(JoinTarget target) => GameMain.Instance is { } game && !game.ConnectCommand.IsSome() &&
        (target == null ? SafeMenu : InLobby && target.Current && Enabled.BackupPackages.Core != null && Enabled.BackupPackages.Regular != null);

    internal static string[] Arguments(IReadOnlyList<string> original, Option<ConnectCommand> command)
    {
        if (!command.TryUnwrap(out var join)) return RelaunchPlan.Compose(original);
        string address = null;
        ulong lobby = 0;
        if (join.NameAndLidgrenEndpointOption.TryUnwrap(out var direct)) address = direct.Endpoint.StringRepresentation;
        if (join.NameAndP2PEndpointsOption.TryUnwrap(out var p2p))
        {
            if (address != null || p2p.Endpoints.IsDefaultOrEmpty) throw new InvalidDataException();
            address = string.Join(",", p2p.Endpoints.Select(e => e.StringRepresentation));
        }
        if (join.SteamLobbyIdOption.TryUnwrap(out var steam)) lobby = steam.Value;
        if (address == null && lobby == 0) throw new InvalidDataException();
        var result = RelaunchPlan.Compose(original, address, lobby);
        if (!ConnectCommand.Parse(result).TryUnwrap(out var parsed)) throw new InvalidDataException();
        if (join.NameAndLidgrenEndpointOption.IsSome() && (!parsed.NameAndLidgrenEndpointOption.TryUnwrap(out var parsedDirect) ||
            !direct.Endpoint.Equals(parsedDirect.Endpoint)) ||
            join.NameAndP2PEndpointsOption.IsSome() && (!parsed.NameAndP2PEndpointsOption.TryUnwrap(out var parsedP2P) ||
            !p2p.Endpoints.SequenceEqual(parsedP2P.Endpoints)) ||
            join.SteamLobbyIdOption.IsSome() && (!parsed.SteamLobbyIdOption.TryUnwrap(out var parsedLobby) || parsedLobby.Value != lobby))
            throw new InvalidDataException();
        return result;
    }

    internal static void Run(JoinTarget target, Option<ConnectCommand> queued, int revision)
    {
        if (!Available(target) || Enabled.Core == null || Enabled.FailedRegular.Count != 0 ||
            target != null && (queued.IsSome() || !target.Command.IsClientConnectedToEndpoint()))
            throw new InvalidOperationException();
        var command = target == null ? queued : Option.Some(target.Command);
        string[] argv = Arguments(GameMain.Instance.ConsoleArguments, command);
        var start = RelaunchPlan.Create(Environment.ProcessPath, Assembly.GetEntryAssembly()?.Location, argv);
        string config = Path.Combine(start.WorkingDirectory, GameSettings.PlayerConfigPath);
        if (!string.Equals(Path.GetFullPath(GameSettings.PlayerConfigPath), Path.GetFullPath(config),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new IOException();

        var core = Enabled.Core;
        var regular = Enabled.Regular.ToArray();
        if (!regular.Any(p => ReferenceEquals(p, ModAssets.Package)) && !ReferenceEquals(core, ModAssets.Package))
            throw new InvalidOperationException();
        if (GameSettings.CurrentConfig.AutoOrderModList)
        {
            var sorted = regular.ToList();
            if (!Enabled.TryReOrderPackagesToMatchDependencies(sorted) || !regular.SequenceEqual(sorted)) throw new InvalidOperationException();
        }

        XDocument approvals = null;
        foreach (var package in Enabled.All)
        {
            IEnumerable<ContentPackage> installed = package is RegularPackage
                ? ContentPackageManager.RegularPackages : ContentPackageManager.CorePackages;
            if (package.HasAnyErrors || !File.Exists(package.Path) ||
                !ReferenceEquals(package, installed.SingleOrDefault(p => string.Equals(p.Path, package.Path, StringComparison.OrdinalIgnoreCase))))
                throw new InvalidOperationException();
            foreach (var file in package.GetFiles<PluginInfoFile>())
            {
                var checkedFile = new PluginInfoFile(package, file.Path);
                if (file.Hash != checkedFile.Hash || file.PromptWarning || file.VerificationResult == AssemblyVerificationResult.InvalidSignature ||
                    checkedFile.PromptWarning || checkedFile.VerificationResult != file.VerificationResult ||
                    !file.AssemblyInfos.Select(Identity).SequenceEqual(checkedFile.AssemblyInfos.Select(Identity)))
                    throw new InvalidOperationException();
                foreach (var entry in file.AssemblyInfos)
                {
                    if (!entry.MatchesPlatform) continue;
                    string path = entry.AssemblyPath.FullPath;
                    string relative = Path.GetRelativePath(package.Dir, path);
                    if (Path.IsPathRooted(relative) || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
                        !path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || !File.Exists(path) ||
                        Md5Hash.CalculateForFile(path, Md5Hash.StringHashOptions.BytePerfect) != entry.Hash)
                        throw new IOException();
                    if (file.VerificationResult == AssemblyVerificationResult.Success) continue;
                    approvals ??= RelaunchPlan.Read(ContentPackageManager.ApprovedAssembliesFilePath);
                    if (!RelaunchPlan.Approved(approvals, path, entry.Hash.StringRepresentation)) throw new InvalidOperationException();
                }
            }
        }

        var paths = regular.Select(p => p.Path).ToArray();
        RelaunchPlan.SaveAndLaunch(config, core.Path, paths, () =>
        {
            if (!Available(target) || !AssetLifecycle.Launching(revision) || !ReferenceEquals(core, Enabled.Core) ||
                !regular.SequenceEqual(Enabled.Regular) || !RelaunchPlan.Matches(RelaunchPlan.Read(config), core.Path, paths))
                throw new InvalidOperationException();
            using var child = Process.Start(start);
            if (child == null || child.HasExited) throw new IOException();
        });
        GameMain.Instance.Exit();
    }

    private static (string Path, string Hash, PluginPlatforms Platform, PluginTargets Target, bool Active) Identity(PluginAssemblyInfo entry) =>
        (entry.AssemblyPath.FullPath, entry.Hash.StringRepresentation, entry.Platforms, entry.Targets, entry.ShoudLoad());
}
