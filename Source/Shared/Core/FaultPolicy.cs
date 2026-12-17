using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;

namespace Vostok.Core {
    public static class FaultPolicy {
        public const int TripLimit = 8;

        // For observation at engine boundaries attribute the originating frame only.
        // An exception is not ours merely because a mod called into failing native code.
        internal static MethodBase Origin(Exception error) =>
            error == null ? null : new StackTrace(error, false).GetFrame(0)?.GetMethod();

        public static bool Owns(Exception error, Assembly mine) =>
            mine != null && ReferenceEquals(Origin(error)?.DeclaringType?.Assembly, mine);

        public static string Describe(Exception error, Assembly mine) {
            if (error == null) return "none";
            MethodBase method = Origin(error);
            string where = mine != null && ReferenceEquals(method?.DeclaringType?.Assembly, mine) ? KeyOf(method) : "unknown";
            return error.GetType().Name + ": " + error.Message + " at " + where;
        }

        public static string KeyOf(MethodBase method) =>
            method == null ? "unknown" : (method.DeclaringType?.FullName ?? "?") + "." + method.Name;
    }

    public sealed class FaultBreaker {
        private readonly int limit;
        private readonly Dictionary<string, int> counts = new Dictionary<string, int>(StringComparer.Ordinal);

        public FaultBreaker(int limit) {
            if (limit < 1) { throw new ArgumentOutOfRangeException(nameof(limit)); }
            this.limit = limit;
        }

        public int Count(string key) => counts.TryGetValue(key, out int count) ? count : 0;

        public bool Tripped(string key) => Count(key) >= limit;

        public bool Record(string key) {
            int count = Count(key);
            if (count >= limit) { return false; }
            counts[key] = ++count;
            return count == limit;
        }

        public void Reset() => counts.Clear();
    }
}
