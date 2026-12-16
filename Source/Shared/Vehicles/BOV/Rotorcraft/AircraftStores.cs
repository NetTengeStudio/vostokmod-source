using System;
using System.Collections.Generic;
using System.IO;
using System.Xml.Linq;
using Vostok.Vehicles.Core;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Rotorcraft;

internal enum StoreKind : byte { Rockets, Missiles }

internal enum StoreLayout : byte { Ring, Grid }

internal enum StoreSelection : byte { Cannon, Missiles, Rockets, Count }

internal sealed class StoreType
{
    internal readonly string Id, Name, NameRu, Ammunition;
    internal readonly StoreKind Kind;
    internal readonly StoreLayout Layout;
    internal readonly int Rounds, Columns;
    internal readonly float EmptyMassKg, RoundMassKg, Length, Diameter, Calibre, DragCoefficient, Interval;

    internal float DragArea => DragCoefficient * MathF.PI * .25f * Diameter * Diameter;
    internal float SideArea => Length * Diameter;

    internal StoreType(XElement e)
    {
        Id = VehicleModelData.Text(e, "id");
        Name = VehicleModelData.Text(e, "name");
        NameRu = VehicleModelData.Text(e, "nameRu");
        Ammunition = VehicleModelData.Text(e, "ammunition");
        Kind = VehicleModelData.Text(e, "kind") switch
        {
            "rockets" => StoreKind.Rockets,
            "missiles" => StoreKind.Missiles,
            _ => throw new InvalidDataException("Unknown store kind of " + Id)
        };
        Layout = VehicleModelData.Text(e, "layout") switch
        {
            "ring" => StoreLayout.Ring,
            "grid" => StoreLayout.Grid,
            _ => throw new InvalidDataException("Unknown store layout of " + Id)
        };
        Rounds = VehicleModelData.Integer(e, "rounds", 1, AircraftStores.MaximumRounds);
        Columns = Layout == StoreLayout.Grid ? VehicleModelData.Integer(e, "columns", 1, Rounds) : 0;
        EmptyMassKg = VehicleModelData.Number(e, "emptyMassKg", 5, 1000);
        RoundMassKg = VehicleModelData.Number(e, "roundMassKg", 1, 200);
        Length = VehicleModelData.Number(e, "lengthMetres", .3f, 6);
        Diameter = VehicleModelData.Number(e, "diameterMetres", .05f, 1.5f);
        Calibre = VehicleModelData.Number(e, "calibreMetres", .02f, .5f);
        DragCoefficient = VehicleModelData.Number(e, "dragCoefficient", .05f, 2);
        Interval = VehicleModelData.Number(e, "intervalSeconds", .01f, 30);
        if (Calibre > Diameter) throw new InvalidDataException("Store tubes wider than the store: " + Id);
        tubes = Layout == StoreLayout.Grid ? Grid(Rounds, Columns, Diameter) : Rings(Rounds, Diameter, Calibre);
    }

    internal Vector2 Tube(int index) => tubes[index];

    private readonly Vector2[] tubes;

    private static Vector2[] Grid(int rounds, int columns, float diameter)
    {
        var points = new Vector2[rounds];
        int rows = (rounds + columns - 1) / columns;
        float pitch = diameter / MathF.Max(columns, rows);
        for (int i = 0; i < rounds; i++)
            points[i] = new Vector2((i % columns - (columns - 1) * .5f) * pitch, ((rows - 1) * .5f - i / columns) * pitch);
        return points;
    }

    private static Vector2[] Rings(int rounds, float diameter, float calibre)
    {
        var points = new Vector2[rounds];
        float pitch = calibre * AircraftStores.TubePitch, radius = diameter * .5f - calibre * .5f - AircraftStores.TubeWall;
        int placed = 0;
        while (placed < rounds)
        {
            int left = rounds - placed;
            int fit = radius < pitch * .5f ? 1 : Math.Max(1, (int)MathF.Floor(MathF.Tau * radius / pitch));
            if (fit == 1 && left > 1) throw new InvalidDataException("Store tubes do not fit their store");
            int count = Math.Min(fit, left);
            for (int i = 0; i < count; i++)
            {
                float angle = i * MathF.Tau / count;
                points[placed + i] = count == 1 ? Vector2.Zero : new Vector2(MathF.Cos(angle), MathF.Sin(angle)) * radius;
            }
            placed += count;
            radius -= pitch;
        }
        return points;
    }
}

internal readonly struct StoreStation
{
    internal readonly Vector3 Attach, Mount;
    internal readonly StoreType Type;
    internal readonly float MaximumKg;

    internal StoreStation(Vector3 mount, Vector3 centerOfMass, StoreType type, float maximumKg)
    {
        Mount = mount; Attach = mount - centerOfMass; Type = type; MaximumKg = maximumKg;
    }

    internal Vector3 Centre => Attach - Vector3.UnitY * (Type?.Diameter * .5f ?? 0f);
    internal Vector3 Muzzle => Centre + Vector3.UnitX * (Type?.Length * .5f ?? 0f);
    internal bool Loaded => Type != null;
    internal float Side => Attach.Z >= 0f ? 1f : -1f;
}

internal sealed class StoresSpec
{
    internal static readonly StoresSpec None = new();
    internal readonly StoreType[] Types;
    internal readonly StoreStation[] Stations;
    internal readonly int[] SalvoSizes;
    internal readonly float DragArea, SideArea;
    internal readonly bool HasCannon;
    internal readonly Vector3 DragCentre;

    private StoresSpec()
    {
        HasCannon = true;
        Types = Array.Empty<StoreType>(); Stations = Array.Empty<StoreStation>(); SalvoSizes = new[] { 1 };
    }

    internal StoresSpec(XElement e, Vector3 centerOfMass, bool hasCannon = true)
    {
        HasCannon = hasCannon;
        var types = new List<StoreType>(4);
        foreach (XElement type in e.Elements("Type"))
        {
            StoreType parsed = new(type);
            foreach (StoreType other in types)
                if (other.Id == parsed.Id) throw new InvalidDataException("Duplicate store type " + parsed.Id);
            types.Add(parsed);
        }
        var stations = new List<StoreStation>(AircraftStores.MaximumStations);
        foreach (XElement station in e.Elements("Station"))
        {
            string id = (string)station.Attribute("store") ?? "";
            StoreType type = null;
            if (id.Length > 0)
            {
                foreach (StoreType candidate in types) if (candidate.Id == id) type = candidate;
                if (type == null) throw new InvalidDataException("Station carries an unknown store " + id);
            }
            var mount = new Vector3(VehicleModelData.Number(station, "x", -20, 20), VehicleModelData.Number(station, "y", -10, 10),
                VehicleModelData.Number(station, "z", -10, 10));
            float maximum = VehicleModelData.Number(station, "maximumKg", 10, 3000);
            if (type != null && type.EmptyMassKg + type.Rounds * type.RoundMassKg > maximum)
                throw new InvalidDataException("Store " + type.Id + " is heavier than its station allows");
            stations.Add(new StoreStation(mount, centerOfMass, type, maximum));
        }
        if (stations.Count > AircraftStores.MaximumStations) throw new InvalidDataException("Too many store stations");
        Types = types.ToArray();
        Stations = stations.ToArray();
        string[] salvo = VehicleModelData.Text(e, "salvos").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        SalvoSizes = new int[salvo.Length];
        for (int i = 0; i < salvo.Length; i++)
            if (!int.TryParse(salvo[i], out SalvoSizes[i]) || SalvoSizes[i] is < 1 or > 255) throw new InvalidDataException("Invalid salvo size " + salvo[i]);
        if (SalvoSizes.Length is 0 or > 8) throw new InvalidDataException("A rocket selector has one to eight salvo sizes");
        foreach (StoreStation station in Stations)
        {
            if (!station.Loaded) continue;
            DragArea += station.Type.DragArea;
            SideArea += station.Type.SideArea;
            DragCentre += station.Centre * station.Type.DragArea;
        }
        if (DragArea > 0f) DragCentre /= DragArea;
    }

    internal float TubeLength(StoreKind kind)
    {
        foreach (StoreStation station in Stations) if (station.Loaded && station.Type.Kind == kind) return station.Type.Length;
        return 0f;
    }

    internal bool Has(StoreKind kind)
    {
        foreach (StoreStation station in Stations) if (station.Loaded && station.Type.Kind == kind) return true;
        return false;
    }
}

internal sealed class AircraftStoresState
{
    internal readonly byte[] Rounds = new byte[AircraftStores.MaximumStations];
    internal ushort SelectionOwner, SalvoOwner;
    internal uint SelectionSequence, SalvoSequence, SelectionEpoch, SalvoEpoch;
    internal PredictedChoice SelectionChoice, SalvoChoice;
    internal StoreSelection Selected { get => (StoreSelection)SelectionChoice.Authority; set => SelectionChoice.Observe((byte)value, SelectionSequence, SelectionOwner, SelectionEpoch); }
    internal byte Salvo { get => SalvoChoice.Authority; set => SalvoChoice.Observe(value, SalvoSequence, SalvoOwner, SalvoEpoch); }
    internal StoreSelection DisplayedSelection => (StoreSelection)SelectionChoice.Value;
    internal byte DisplayedSalvo => SalvoChoice.Value;
    internal int Pending;
    internal float Timer, MissileCooldown, Trigger;
    internal int NextRocket, NextMissile;
    internal bool Armed = true;

    internal void ReconcileChoices(AircraftStoresState source)
    {
        if (SelectionChoice.Observe((byte)source.Selected, source.SelectionSequence, source.SelectionOwner, source.SelectionEpoch))
        { SelectionOwner = source.SelectionOwner; SelectionSequence = source.SelectionSequence; SelectionEpoch = source.SelectionEpoch; }
        if (SalvoChoice.Observe(source.Salvo, source.SalvoSequence, source.SalvoOwner, source.SalvoEpoch))
        { SalvoOwner = source.SalvoOwner; SalvoSequence = source.SalvoSequence; SalvoEpoch = source.SalvoEpoch; }
    }

    internal void BeginSelectionOwner(ushort owner = 0)
    {
        SelectionEpoch++;
        SelectionOwner = owner; SelectionSequence = 0;
        SelectionChoice.Observe((byte)Selected, 0, owner, SelectionEpoch);
        AircraftStores.ReleaseTrigger(this);
    }

    internal void BeginSalvoOwner(ushort owner = 0)
    {
        SalvoEpoch++;
        SalvoOwner = owner; SalvoSequence = 0;
        SalvoChoice.Observe(Salvo, 0, owner, SalvoEpoch);
    }

    internal void Fill(StoresSpec spec)
    {
        if (!AircraftStores.Selectable(spec, Selected)) Selected = spec.Has(StoreKind.Rockets) ? StoreSelection.Rockets : StoreSelection.Missiles;
        Array.Clear(Rounds);
        for (int i = 0; i < spec.Stations.Length; i++) Rounds[i] = (byte)(spec.Stations[i].Loaded ? spec.Stations[i].Type.Rounds : 0);
    }
}

internal readonly struct PayloadMoments
{
    internal readonly float Mass;
    internal readonly Vector3 FirstMoment, Inertia, Products;

    internal PayloadMoments(float mass, Vector3 first, Vector3 inertia, Vector3 products = default)
    { Mass = mass; FirstMoment = first; Inertia = inertia; Products = products; }

    internal static PayloadMoments Sum(in PayloadMoments a, in PayloadMoments b) =>
        new(a.Mass + b.Mass, a.FirstMoment + b.FirstMoment, a.Inertia + b.Inertia, a.Products + b.Products);

    internal static PayloadMoments AtPoint(float mass, Vector3 position) => new(mass, position * mass,
        new Vector3(position.Y * position.Y + position.Z * position.Z, position.X * position.X + position.Z * position.Z, position.X * position.X + position.Y * position.Y) * mass,
        -new Vector3(position.X * position.Y, position.X * position.Z, position.Y * position.Z) * mass);

    internal static PayloadMoments Seated(float mass, Vector3 seating, float displayToMetres, Vector3 referenceCentre) =>
        AtPoint(mass, new Vector3(-seating.X, seating.Y, seating.Z) * displayToMetres - referenceCentre);
}

internal static class AircraftStores
{
    internal const int MaximumStations = 8, MaximumRounds = 40;
    internal const float TriggerLease = .35f, MinimumInPlane = .7f, TubePitch = 1.15f, TubeWall = .01f;

    internal static bool Select(StoresSpec spec, AircraftStoresState state, byte value, ushort owner, uint sequence, uint? ownerEpoch = null)
    {
        if (owner == 0 || ownerEpoch.HasValue && ownerEpoch.Value != state.SelectionEpoch ||
            owner == state.SelectionOwner && unchecked((int)(sequence - state.SelectionSequence)) <= 0) return false;
        state.SelectionOwner = owner;
        state.SelectionSequence = sequence;
        StoreSelection selected = state.Selected;
        if (value < (byte)StoreSelection.Count && Selectable(spec, (StoreSelection)value))
        {
            selected = (StoreSelection)value;
            if (state.Selected != selected) { state.Trigger = 0f; state.Pending = 0; state.Timer = 0f; }
        }
        state.Selected = selected;
        return true;
    }

    internal static bool Authorizes(AircraftStoresState state, byte choice, ushort owner, uint sequence, uint? ownerEpoch = null) =>
        (!ownerEpoch.HasValue || ownerEpoch.Value == state.SelectionEpoch) &&
        state.SelectionOwner == owner && state.SelectionSequence == sequence && (byte)state.Selected == choice;

    internal static PayloadMoments Payload(StoresSpec spec, AircraftStoresState state)
    {
        float mass = 0f;
        Vector3 first = Vector3.Zero, inertia = Vector3.Zero, products = Vector3.Zero;
        for (int i = 0; i < spec.Stations.Length; i++)
        {
            ref readonly StoreStation station = ref spec.Stations[i];
            if (!station.Loaded) continue;
            float m = station.Type.EmptyMassKg + state.Rounds[i] * station.Type.RoundMassKg;
            Vector3 r = station.Centre;
            mass += m;
            first += r * m;
            float radius = station.Type.Diameter * .5f;
            float transverse = (station.Type.Length * station.Type.Length + 3f * radius * radius) / 12f;
            inertia += new Vector3(r.Y * r.Y + r.Z * r.Z + .5f * radius * radius,
                r.X * r.X + r.Z * r.Z + transverse, r.X * r.X + r.Y * r.Y + transverse) * m;
            products -= new Vector3(r.X * r.Y, r.X * r.Z, r.Y * r.Z) * m;
        }
        return new PayloadMoments(mass, first, inertia, products);
    }

    internal static int SalvoSize(StoresSpec spec, AircraftStoresState state) => spec.SalvoSizes[state.Salvo % spec.SalvoSizes.Length];

    internal static int DisplayedSalvoSize(StoresSpec spec, AircraftStoresState state) => spec.SalvoSizes[state.DisplayedSalvo % spec.SalvoSizes.Length];

    internal static int Remaining(StoresSpec spec, AircraftStoresState state, StoreKind kind)
    {
        int rounds = 0;
        for (int i = 0; i < spec.Stations.Length; i++)
            if (spec.Stations[i].Loaded && spec.Stations[i].Type.Kind == kind) rounds += state.Rounds[i];
        return rounds;
    }

    internal static void Hold(AircraftStoresState state) => state.Trigger = TriggerLease;

    internal static void ReleaseTrigger(AircraftStoresState state)
    { state.Trigger = state.Timer = 0f; state.Pending = 0; state.Armed = true; }

    internal static int StepRockets(StoresSpec spec, AircraftStoresState state, float dt, Span<int> fired)
    {
        int count = 0;
        bool held = state.Trigger > 0f;
        state.Trigger = MathF.Max(0f, state.Trigger - dt);
        state.MissileCooldown = MathF.Max(0f, state.MissileCooldown - dt);
        if (!held) state.Armed = true;
        if (held && state.Armed && state.Pending == 0 && Remaining(spec, state, StoreKind.Rockets) > 0)
        {
            state.Pending = SalvoSize(spec, state);
            state.Armed = false;
            state.Timer = 0f;
        }
        if (state.Pending == 0) return 0;
        state.Timer -= dt;
        while (state.Pending > 0 && state.Timer <= 0f && count < fired.Length)
        {
            int station = Next(spec, state, StoreKind.Rockets, ref state.NextRocket);
            if (station < 0) { state.Pending = 0; break; }
            state.Rounds[station]--;
            state.Pending--;
            fired[count++] = station;
            state.Timer += spec.Stations[station].Type.Interval / MathF.Max(1, Pods(spec, state, StoreKind.Rockets));
        }
        if (state.Pending == 0) state.Timer = 0f;
        return count;
    }

    internal static int RocketStation(StoresSpec spec, AircraftStoresState state)
    {
        int cursor = state.NextRocket;
        return Next(spec, state, StoreKind.Rockets, ref cursor);
    }

    internal static int MissileStation(StoresSpec spec, AircraftStoresState state)
    {
        int cursor = state.NextMissile;
        return Next(spec, state, StoreKind.Missiles, ref cursor);
    }

    internal static int LaunchMissile(StoresSpec spec, AircraftStoresState state)
    {
        if (state.MissileCooldown > 0f) return -1;
        int station = Next(spec, state, StoreKind.Missiles, ref state.NextMissile);
        if (station < 0) return -1;
        state.Rounds[station]--;
        state.MissileCooldown = spec.Stations[station].Type.Interval;
        return station;
    }

    internal static bool Selectable(StoresSpec spec, StoreSelection selection) => selection switch
    {
        StoreSelection.Cannon => spec.HasCannon,
        StoreSelection.Missiles => spec.Has(StoreKind.Missiles),
        StoreSelection.Rockets => spec.Has(StoreKind.Rockets),
        _ => false
    };

    internal static StoreSelection Next(StoresSpec spec, StoreSelection current)
    {
        for (int step = 1; step <= (int)StoreSelection.Count; step++)
        {
            var candidate = (StoreSelection)(((int)current + step) % (int)StoreSelection.Count);
            if (Selectable(spec, candidate)) return candidate;
        }
        return StoreSelection.Cannon;
    }

    internal static byte PackSelector(byte salvo, StoreSelection selected) => (byte)(salvo & 0x0f | (int)selected << 4);

    internal static bool UnpackSelector(byte packed, StoresSpec spec, out byte salvo, out StoreSelection selected)
    {
        salvo = (byte)(packed & 0x0f);
        selected = (StoreSelection)(packed >> 4);
        return salvo < spec.SalvoSizes.Length && selected < StoreSelection.Count && Selectable(spec, selected);
    }

    internal static bool InPlane(Vector3 forward) => forward.X * forward.X + forward.Y * forward.Y >= MinimumInPlane * MinimumInPlane;

    internal static int Restock(StoresSpec spec, AircraftStoresState state, string ammunition, int units)
    {
        int added = 0;
        for (int pass = 0; pass < AircraftStores.MaximumRounds && added < units; pass++)
        {
            bool any = false;
            for (int i = 0; i < spec.Stations.Length && added < units; i++)
            {
                ref readonly StoreStation station = ref spec.Stations[i];
                if (!station.Loaded || station.Type.Ammunition != ammunition || state.Rounds[i] >= station.Type.Rounds) continue;
                state.Rounds[i]++; added++; any = true;
            }
            if (!any) break;
        }
        return added;
    }

    internal static int Missing(StoresSpec spec, AircraftStoresState state, string ammunition)
    {
        int missing = 0;
        for (int i = 0; i < spec.Stations.Length; i++)
            if (spec.Stations[i].Loaded && spec.Stations[i].Type.Ammunition == ammunition) missing += spec.Stations[i].Type.Rounds - state.Rounds[i];
        return missing;
    }

    private static int Pods(StoresSpec spec, AircraftStoresState state, StoreKind kind)
    {
        int pods = 0;
        for (int i = 0; i < spec.Stations.Length; i++)
            if (spec.Stations[i].Loaded && spec.Stations[i].Type.Kind == kind && state.Rounds[i] > 0) pods++;
        return pods;
    }

    private static int Next(StoresSpec spec, AircraftStoresState state, StoreKind kind, ref int cursor)
    {
        int n = spec.Stations.Length;
        if (n == 0) return -1;
        float lastSide = cursor > 0 && cursor <= n ? spec.Stations[cursor - 1].Side : 0f;
        int best = -1;
        for (int k = 0; k < n; k++)
        {
            int i = (cursor + k) % n;
            ref readonly StoreStation station = ref spec.Stations[i];
            if (!station.Loaded || station.Type.Kind != kind || state.Rounds[i] == 0) continue;
            if (best < 0) best = i;
            if (station.Side != lastSide) { best = i; break; }
        }
        if (best >= 0) cursor = best + 1;
        return best;
    }
}
