using System;
using System.Globalization;
using System.Text;
using Vostok.Vehicles.Core;

namespace Vostok.Vehicles.Physics;

internal sealed class VehicleAutomaticMount
{
    internal readonly VehicleAutomaticStation Station;
    internal readonly VehicleAutomaticSpec Spec;
    internal readonly int[] Ready = new int[VehicleAutomaticSpec.MaximumBelts], Reserve = new int[VehicleAutomaticSpec.MaximumBelts];
    internal byte Belt, PendingBelt;
    internal float Heat, Cooldown, Reload, Switch;
    internal ushort ShotSequence;

    internal VehicleAutomaticMount(VehicleAutomaticStation station, VehicleAutomaticSpec spec)
    {
        Station = station; Spec = spec;
        for (int belt = 0; belt < spec.Belts.Length; belt++) { Ready[belt] = spec.Box; Reserve[belt] = spec.Reserve; }
    }

    internal VehicleBulletSpec Bullet => Spec.Belts[Belt];
    internal bool Busy => Reload > 0 || Switch > 0;
    internal bool CanFire => Ready[Belt] > 0 && Cooldown <= 0 && !Busy && Heat < 1;

    internal bool HasRounds
    {
        get
        {
            for (int belt = 0; belt < Spec.Belts.Length; belt++) if (Ready[belt] + Reserve[belt] > 0) return true;
            return false;
        }
    }

    internal int ReserveRoom
    {
        get
        {
            int room = 0;
            for (int belt = 0; belt < Spec.Belts.Length; belt++) room += Spec.Reserve - Reserve[belt];
            return room;
        }
    }

    internal void Step(float dt, bool firing = false)
    {
        Cooldown = MathF.Max(firing ? -dt : 0f, Cooldown - dt);
        Heat = MathF.Max(0, Heat - dt * Spec.Cooling);
        if (Switch > 0)
        {
            Switch = MathF.Max(0, Switch - dt);
            if (Switch == 0) Belt = PendingBelt;
        }
        if (Reload > 0)
        {
            Reload = MathF.Max(0, Reload - dt);
            if (Reload == 0)
            {
                int count = Math.Min(Spec.Box - Ready[Belt], Reserve[Belt]);
                Ready[Belt] += count; Reserve[Belt] -= count;
            }
        }
        else if (Ready[Belt] == 0 && Reserve[Belt] > 0 && Switch == 0) Reload = Spec.ReloadSeconds;
    }

    internal void Predict(float dt)
    {
        Cooldown = MathF.Max(0, Cooldown - dt);
        Reload = MathF.Max(0, Reload - dt);
        Switch = MathF.Max(0, Switch - dt);
    }

    internal bool BeginSwitch()
    {
        if (Spec.Belts.Length < 2 || Busy) return false;
        PendingBelt = (byte)((Belt + 1) % Spec.Belts.Length);
        Switch = Spec.SwitchSeconds;
        return true;
    }

    internal void Consume()
    {
        Ready[Belt]--;
        Heat = MathF.Min(1, Heat + Spec.HeatPerShot);
        Cooldown += Spec.Interval;
        ShotSequence = unchecked((ushort)(ShotSequence + 1));
    }

    internal int Resupply(int rounds)
    {
        int added = 0;
        while (rounds > 0)
        {
            int target = -1;
            for (int belt = 0; belt < Spec.Belts.Length; belt++)
                if (Reserve[belt] < Spec.Reserve && (target < 0 || Reserve[belt] < Reserve[target])) target = belt;
            if (target < 0) break;
            Reserve[target]++; rounds--; added++;
        }
        return added;
    }

    internal void Empty()
    {
        Array.Clear(Ready); Array.Clear(Reserve);
        Reload = Switch = 0;
    }

    internal void Write(StringBuilder text)
    {
        text.Append(Belt.ToString(CultureInfo.InvariantCulture));
        for (int belt = 0; belt < Spec.Belts.Length; belt++)
            text.Append(':').Append(Ready[belt].ToString(CultureInfo.InvariantCulture)).Append(',').Append(Reserve[belt].ToString(CultureInfo.InvariantCulture));
    }

    internal bool Read(string text)
    {
        string[] parts = text.Split(':');
        if (parts.Length != Spec.Belts.Length + 1 || !byte.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out byte belt) ||
            belt >= Spec.Belts.Length) return false;
        Span<int> ready = stackalloc int[VehicleAutomaticSpec.MaximumBelts], reserve = stackalloc int[VehicleAutomaticSpec.MaximumBelts];
        for (int i = 0; i < Spec.Belts.Length; i++)
        {
            string[] counts = parts[i + 1].Split(',');
            if (counts.Length != 2 || !int.TryParse(counts[0], NumberStyles.None, CultureInfo.InvariantCulture, out ready[i]) ||
                !int.TryParse(counts[1], NumberStyles.None, CultureInfo.InvariantCulture, out reserve[i]) ||
                ready[i] > Spec.Box || reserve[i] > Spec.Reserve) return false;
        }
        Belt = PendingBelt = belt;
        for (int i = 0; i < Spec.Belts.Length; i++) { Ready[i] = ready[i]; Reserve[i] = reserve[i]; }
        return true;
    }
}
