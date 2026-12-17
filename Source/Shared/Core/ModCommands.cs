using System;
using System.Collections.Generic;
using Barotrauma.Plugins;
using HarmonyLib;

namespace Vostok.Core {
    public static class ModCommands {
        private sealed class Command(string name, object owner, IDebugConsole service) {
            internal readonly string Name = name;
            internal readonly object Owner = owner;
            internal readonly IDebugConsole Service = service;
            internal volatile bool Active;
        }

        private static readonly List<Command> registered = new();

#if CLIENT
        internal static void Attach(Harmony harmony) { }
        private const CommandFlags DefaultFlags = CommandFlags.DoNotRelayToServer;
#else
        private const CommandFlags DefaultFlags = CommandFlags.None;
#endif

        public static void Register(string name, string help, Action<string[]> onExecute) {
            ArgumentNullException.ThrowIfNull(onExecute);
            Register(name, help, DefaultFlags, args => onExecute(args));
        }

        internal static void Register(string name, string help, CommandFlags flags, IDebugConsole.OnCommandExecutedDelegate execute,
#if SERVER
            IDebugConsole.OnCommandExecutedByClientDelegate remote = null,
#endif
            Func<string[][]> complete = null) {
            if (string.IsNullOrWhiteSpace(name) || execute == null) throw new ArgumentException("command name and handler required");
            IDebugConsole console = VostokServices.Console;
            if (console == null) return;
            object owner = ModuleHost.Registration;
            foreach (var existing in registered) {
                if (!string.Equals(existing.Name, name, StringComparison.OrdinalIgnoreCase)) continue;
                if (ReferenceEquals(existing.Owner, owner)) return;
                throw new InvalidOperationException("command already owned: " + name);
            }
            var command = new Command(name, owner, console);
            registered.Add(command);
            ModuleHost.OnRelease(() => Revoke(command));
            try {
                console.RegisterCommand(name, help, flags, args => { if (command.Active) execute(args); },
#if SERVER
                    remote == null ? null : (client, cursor, args) => { if (command.Active) remote(client, cursor, args); },
#endif
                    complete == null ? null : () => command.Active ? complete() : Array.Empty<string[]>());
                command.Active = owner == null;
            } catch {
                Revoke(command);
                throw;
            }
        }

        internal static void Commit(object owner) {
            foreach (var command in registered)
                if (ReferenceEquals(command.Owner, owner)) command.Active = true;
        }

        private static void Revoke(Command command) {
            command.Active = false;
            if (!registered.Remove(command)) return;
            // Native ImplDebugConsole deregisters only its own Registered set.
            ModuleHost.Cleanup(command.Name, () => command.Service.DeregisterCommand(command.Name));
        }

        internal static void Quiesce(object owner) {
            foreach (var command in registered)
                if (ReferenceEquals(command.Owner, owner)) command.Active = false;
        }

        internal static void Remove(object owner) {
            if (owner == null) return;
            for (int i = registered.Count - 1; i >= 0; i--)
                if (ReferenceEquals(registered[i].Owner, owner)) Revoke(registered[i]);
        }

        public static void Release() {
            while (registered.Count > 0) Revoke(registered[^1]);
        }
    }
}
