using System;
using System.Collections.Generic;
using System.Threading;

namespace Vostok.Docs {

    public sealed class DiskWriter : IDisposable {
        public readonly struct Outcome {
            public readonly string File;
            public readonly long Generation;
            public readonly string Root;
            public readonly Exception Error;

            public Outcome(string file, long generation, string root, Exception error) {
                File = file;
                Generation = generation;
                Root = root;
                Error = error;
            }
        }

        private struct Job {
            public byte[] Data;
            public long Generation;
        }

        private readonly Func<string, byte[], string> save;
        private readonly object gate = new object();
        private readonly Dictionary<string, Job> waiting = new Dictionary<string, Job>();
        private readonly Queue<Outcome> outcomes = new Queue<Outcome>();
        private readonly Thread worker;
        private bool working, stopping;

        public DiskWriter(Func<string, byte[], string> save) {
            this.save = save ?? throw new ArgumentNullException(nameof(save));
            worker = new Thread(Run) { IsBackground = true, Name = "vostok-disk" };
            worker.Start();
        }

        public void Post(string file, byte[] data, long generation) {
            if (string.IsNullOrEmpty(file)) throw new ArgumentException("A storage file is required", nameof(file));
            if (data == null) throw new ArgumentNullException(nameof(data));
            lock (gate) {
                if (stopping) throw new ObjectDisposedException(nameof(DiskWriter));
                waiting[file] = new Job { Data = data, Generation = generation };
                Monitor.PulseAll(gate);
            }
        }

        public bool TryTake(out Outcome outcome) {
            lock (gate) {
                if (outcomes.Count == 0) {
                    outcome = default;
                    return false;
                }
                outcome = outcomes.Dequeue();
                return true;
            }
        }

        public void WaitIdle() {
            lock (gate) {
                while (waiting.Count > 0 || working) { Monitor.Wait(gate); }
            }
        }

        public void Dispose() {
            lock (gate) {
                stopping = true;
                Monitor.PulseAll(gate);
            }
            worker.Join();
        }

        private void Run() {
            while (true) {
                KeyValuePair<string, Job> job = default;
                lock (gate) {
                    while (waiting.Count == 0 && !stopping) {
                        Monitor.PulseAll(gate);
                        Monitor.Wait(gate);
                    }
                    if (waiting.Count == 0) { return; }
                    working = true;
                    foreach (KeyValuePair<string, Job> pair in waiting) { job = pair; break; }
                    waiting.Remove(job.Key);
                }
                Outcome outcome;
                try {
                    outcome = new Outcome(job.Key, job.Value.Generation, save(job.Key, job.Value.Data), null);
                } catch (Exception error) {
                    outcome = new Outcome(job.Key, job.Value.Generation, null, error);
                }
                lock (gate) {
                    outcomes.Enqueue(outcome);
                    working = false;
                    Monitor.PulseAll(gate);
                }
            }
        }
    }
}
