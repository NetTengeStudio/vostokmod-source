using System;

namespace Vostok.Docs {

    public sealed class WriteBehind {
        private readonly double gap, ceiling;
        private double due = -1, last = double.NegativeInfinity;
        private long changes;
        private int failures;

        public WriteBehind(double gap, double ceiling) {
            this.gap = gap;
            this.ceiling = ceiling;
        }

        public bool Dirty { get; private set; }

        public int Failures => failures;

        public void Mark(double now) {
            changes++;
            if (!Dirty) { Dirty = true; due = Math.Max(now, last + gap); }
        }

        public bool Due(double now) => Dirty && now >= due;

        public long Start() {
            due = double.PositiveInfinity;
            return changes;
        }

        public void Done(double now, long generation) {
            failures = 0;
            last = now;
            if (generation == changes) {
                Dirty = false;
                due = -1;
            } else {
                due = now;
            }
        }

        public bool Failed(double now) {
            failures++;
            due = now + Math.Min(ceiling, gap * Math.Pow(2, Math.Min(failures, 16)));
            return failures == 1 || failures % 10 == 0;
        }
    }
}
