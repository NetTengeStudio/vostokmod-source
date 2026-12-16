using System.Collections.Generic;
using Barotrauma;
using HarmonyLib;

namespace Vostok.Core {
    public static class Humans {
        private static readonly List<Character> characters = new List<Character>();
        private static readonly HashSet<Character> known = new HashSet<Character>(ReferenceEqualityComparer.Instance);
        private static PluginOnCharacterCreated createdHook;
        public static IReadOnlyList<Character> All => characters;
        public static event System.Action Changed;
        public static void Attach(Harmony harmony) {
            createdHook = Created;
            VostokServices.Hooks?.RegisterHook(createdHook);
            harmony.Patch(AccessTools.Method(typeof(Character), nameof(Character.Remove), System.Type.EmptyTypes), postfix: ModuleHost.Bind(typeof(Humans), nameof(Removed)));
            foreach (Character c in Character.CharacterList) { Created(c); }
        }
        public static void Created(Character character) {
            try {
                if (character == null || character.Removed || !character.IsHuman || !known.Add(character)) { return; }
                characters.Add(character);
                Changed?.Invoke();
            } catch (System.Exception error) { ModLog.Once("human registry add failed: " + error.Message); }
        }
        public static void Removed(Character __instance) {
            try {
                if (known.Remove(__instance)) { characters.Remove(__instance); Changed?.Invoke(); }
            } catch (System.Exception error) { ModLog.Once("human registry remove failed: " + error.Message); }
        }
        public static void Release() {
            if (createdHook != null) { VostokServices.Hooks?.DeregisterHook(createdHook); createdHook = null; }
            characters.Clear();
            known.Clear();
            Changed = null;
        }
    }
}
