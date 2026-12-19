using System;
using System.Collections.Generic;

// Simulated carrier only. The endpoint payloads are production SnowLink bytes.
// One-way delay is explicit (50 ms here means roughly 100 ms RTT incl. jitter).
// A lost reliable datagram retries below SnowLink and blocks subsequent delivery;
// HOT packets have no ordering guarantee, retransmission, ACK or shared queue.
internal sealed class Channel
{
    private readonly double delay;
    private readonly bool reliable;
    private readonly Random rng;
    private readonly PriorityQueue<byte[], (double Due, int Serial)> queue = new();
    private double orderedDue;
    internal int Sent { get; private set; }
    internal int Lost { get; private set; }
    internal int Delivered { get; private set; }
    internal Channel(int oneWayMs, bool reliable, int seed)
    {
        this.reliable = reliable;
        delay = oneWayMs / 1000d;
        rng = new Random(seed);
    }
    internal void Send(byte[] packet, double now)
    {
        int serial = ++Sent;
        double due = now + delay * (.7 + .6 * rng.NextDouble());
        if (serial == 1 || !reliable && serial % 4 == 0)
        {
            Lost++;
            if (!reliable) return;
            due += 2 * delay; // carrier notices/retries first datagram
        }
        if (reliable) orderedDue = due = Math.Max(orderedDue, due);
        queue.Enqueue(packet, (due, serial));
    }
    internal void Drain(double now, Action<byte[]> deliver)
    {
        while (queue.TryPeek(out _, out var priority) && priority.Due <= now)
        {
            deliver(queue.Dequeue());
            Delivered++;
        }
    }
}
