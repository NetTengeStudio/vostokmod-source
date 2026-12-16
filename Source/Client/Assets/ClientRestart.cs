using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using Barotrauma;
using Barotrauma.Plugins;
using System.Xml.Linq;
using Vostok.Core;
using Enabled = Barotrauma.ContentPackageManager.EnabledPackages;

namespace Vostok.Assets;

internal static class ClientRestart
{
    internal static bool SafeMenu => GameMain.Instance is { HasLoaded: true, LoadingScreenOpen: false } &&
        !GameMain.IsExiting && Screen.Selected is MainMenuScreen && GameMain.NetworkMember == null &&
        GameMain.GameSession?.IsRunning != true && Enabled.BackupPackages.Core == null && Enabled.BackupPackages.Regular == null;

    internal static void Run()
    {
        if (!SafeMenu || Enabled.Core == null || GameMain.Instance.ConnectCommand.IsSome())
            throw new InvalidOperationException("Перезапуск доступен только в главном меню вне сетевой сессии.");
        var start = RelaunchPlan.Create(Environment.ProcessPath, Assembly.GetEntryAssembly()?.Location, GameMain.Instance.ConsoleArguments);
        var packages = new string[Enabled.Regular.Count];
        XDocument approvals = null;
        bool active = false;
        int i = 0;
        foreach (var package in Enabled.All)
        {
            if (!File.Exists(package.Path)) throw new FileNotFoundException("Изменился состав установленных модов.");
            foreach (var file in package.GetFiles<PluginInfoFile>())
            {
                if (file.PromptWarning || file.VerificationResult == AssemblyVerificationResult.InvalidSignature)
                    throw new InvalidOperationException("Подтвердите изменения модов в меню «Моды».");
                foreach (var entry in file.AssemblyInfos)
                {
                    if (!entry.MatchesPlatform) continue;
                    string path = entry.AssemblyPath.FullPath;
                    if (!File.Exists(path) || Md5Hash.CalculateForFile(path, Md5Hash.StringHashOptions.BytePerfect) != entry.Hash)
                        throw new IOException("Сборка мода изменилась.");
                    if (file.VerificationResult == AssemblyVerificationResult.Success) continue;
                    approvals ??= RelaunchPlan.Read(ContentPackageManager.ApprovedAssembliesFilePath);
                    if (!RelaunchPlan.Approved(approvals, path, entry.Hash.StringRepresentation))
                        throw new InvalidOperationException("Изменения модов не сохранены.");
                }
            }
            if (ReferenceEquals(package, ModAssets.Package)) active = true;
            if (package is RegularPackage) packages[i++] = package.Path;
        }
        if (!active || packages.Length != i) throw new InvalidOperationException("Список модов изменился.");
        string config = Path.Combine(start.WorkingDirectory, GameSettings.PlayerConfigPath);
        RelaunchPlan.Save(config, Enabled.Core.Path, packages);
        if (!SafeMenu || !RelaunchPlan.Matches(RelaunchPlan.Read(config), Enabled.Core.Path, packages))
            throw new IOException("Сохранённый порядок модов отличается.");
        using var child = Process.Start(start);
        if (child == null || child.HasExited) throw new IOException("Новый клиент не запустился.");
        GameMain.Instance.Exit();
    }
}
