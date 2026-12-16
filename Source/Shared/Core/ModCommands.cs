using System;
using System.Collections.Generic;
using Barotrauma.Plugins;
using HarmonyLib;

namespace Vostok.Core {
    public static class ModCommands {
        private static readonly List<string> registered = new();

#if CLIENT
        internal static void Attach(Harmony harmony) { }
#endif

        public static void Register(string name, string help, Action<string[]> onExecute) {
            if (string.IsNullOrWhiteSpace(name) || onExecute == null) throw new ArgumentException("A command requires a name and handler");
            for (int i = 0; i < registered.Count; i++)
                if (string.Equals(registered[i], name, StringComparison.OrdinalIgnoreCase)) return;
            IDebugConsole console = VostokServices.Console;
            if (console == null) return;
#if CLIENT
            console.RegisterCommand(name, help, CommandFlags.DoNotRelayToServer, args => onExecute(args));
#else
            console.RegisterCommand(name, help, CommandFlags.None, args => onExecute(args));
#endif
            registered.Add(name);
        }

        public static void Release() {
            IDebugConsole console = VostokServices.Console;
            if (console != null) {
                for (int i = registered.Count - 1; i >= 0; i--) {
                    try { console.DeregisterCommand(registered[i]); } catch { }
                }
            }
            registered.Clear();
        }
    }
}
