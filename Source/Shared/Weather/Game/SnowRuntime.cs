using System;
using System.Collections.Generic;
using Barotrauma;
using Vostok.Core;
using Vostok.Weather.Snow;

namespace Vostok.Weather;

/// <summary>
/// Single Source of Truth runtime host for the unified Vostok snow system (SnowTopology + SnowField).
/// </summary>
internal static class SnowRuntime
{
    internal static SnowTopology Topology { get; private set; }
    internal static SnowField Field { get; private set; }
    internal static uint TopologyEpoch { get; private set; }
    internal static ulong LayoutHash => Topology?.LayoutHash ?? 0UL;
    // Field belongs to simulation/readers. A new baseline is written only to
    // ReplicaTarget until all legacy blocks or the hybrid replay are complete.
    internal static SnowField ReplicaTarget { get; private set; }
    // Network readiness controls writes. The visible cover and the read-only
    // vehicle support are one game-thread publication, scoped to this round.
    private static uint publishedEpoch, stagedEpoch;
    internal static SnowField PublishedField => WeatherService.Active && publishedEpoch != 0 &&
        publishedEpoch == WeatherService.Epoch ? Field : null;
    internal static bool Ready => Field != null && Topology != null && (WeatherService.Authority || (PublishedField != null && WeatherNetwork.SnowReady));
    internal static bool RenderReady => PublishedField != null;

    private static readonly List<WeatherRect> rotorWake = new(4);
    private static readonly List<SnowJournal.WakeSource> journalWakeSources = new(4);
    private static readonly Func<Vec2, Vec2> journalWakeSampler = SampleJournalWake;

    private static Vec2 SampleJournalWake(Vec2 point) =>
        Field != null && journalWakeSources.Count > 0
            ? SnowJournal.SampleWakeSources(journalWakeSources, Field.Grid.Geometry, point)
            : default;

    internal static void SyncJournalWakes(SnowJournal journal)
    {
        journalWakeSources.Clear();
        rotorWake.Clear();
        if (WeatherBov.ExternalRotor)
        {
            var active = Vostok.Vehicles.Physics.RotorWashField.Active;
            if (!active.IsEmpty)
            {
                float upm = WeatherService.UnitsPerMetre;
                float invUpm = 1f / upm;
                float simToMetre = FarseerPhysics.ConvertUnits.ToDisplayUnits(1f) * invUpm;
                Microsoft.Xna.Framework.Vector2 frame = WeatherMap.Frame;
                for (int i = 0; i < active.Length && journalWakeSources.Count < 16; i++)
                {
                    ref readonly var s = ref active[i];
                    float agl = s.Height * simToMetre;
                    if (agl >= 10f) continue;
                    float radiusM = s.Radius * simToMetre;
                    float heightM = MathF.Max(0.01f, s.Height * simToMetre);
                    float ring = MathF.Min(1.75f * radiusM, 1.30f * radiusM + .16f * agl);
                    float reach = MathF.Min(ring, Vostok.Vehicles.Rotorcraft.RotorAirflow.InfluenceRadius(s.Radius, s.Wake, Vostok.Vehicles.Rotorcraft.RotorDownwash.SnowThreshold) * simToMetre);
                    if (!(reach > 0f)) continue;
                    Microsoft.Xna.Framework.Vector2 worldDisp = FarseerPhysics.ConvertUnits.ToDisplayUnits(s.Position);
                    Vec2 localPos = new((worldDisp.X - frame.X) * invUpm, (worldDisp.Y - frame.Y) * invUpm);
                    float boxH = MathF.Max(heightM, 4f);
                    var bounds = new WeatherRect(localPos.X - reach, localPos.Y - .5f, localPos.X + reach, localPos.Y + boxH);
                    journalWakeSources.Add(new SnowJournal.WakeSource(localPos, radiusM, heightM, s.Wake, bounds));
                    rotorWake.Add(bounds);
                }
            }
        }
        journal.RecordWakes(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(journalWakeSources));
    }

    internal static bool Bind(WeatherConfig config, WeatherGrid grid, Vec2 fixedMovement)
    {
        SnowContacts.WarmUp();
        SnowTopology prevTopo = Topology;
        SnowField prevField = Field;

        bool multiplayer = GameMain.NetworkMember != null;
        float savedPen = grid.Penetration;
        if (multiplayer)
        {
            // Bake WindExposure with a seed/time-independent reference penetration so Server and all MP Clients
            // (including Late-Joiners and structure rebuilds) produce bit-identical SnowTopology.Nodes.
            grid.SetPenetration(savedPen > 3f ? 0.6f : 6.0f);
            grid.SetPenetration(1.8f);
        }
        var nextTopology = SnowTopology.Build(grid);
        if (multiplayer && savedPen > 0f)
        {
            grid.SetPenetration(savedPen > 3f ? 0.6f : 6.0f);
            grid.SetPenetration(savedPen);
        }
        bool stagedCanRebind = ReplicaTarget == null || ReplicaTarget == prevField ||
            ReplicaTarget.Topology.CanRebind(nextTopology);
        bool sameLayout = prevTopo != null && prevField != null && prevTopo.CanRebind(nextTopology) &&
            stagedCanRebind && fixedMovement.LengthSquared() == 0f;
        if (sameLayout)
        {
            // Same solver address space: retain deposits and generations, but
            // replace the binding if the new geometry reindexed any support.
            // A staged replica which cannot adopt the new binding goes through
            // the normal new-epoch path below, never a partial baseline swap.
            prevField.UpdateDynamicGrid(grid, nextTopology);
            if (ReplicaTarget != null && ReplicaTarget != prevField)
                ReplicaTarget.UpdateDynamicGrid(grid, nextTopology);
            Topology = prevField.Topology;
            prevField.RefreshGateFrontMasks();
            return true;
        }

        if (++TopologyEpoch == 0) TopologyEpoch = 1;
        var nextField = new SnowField(nextTopology, config) { TopologyEpoch = TopologyEpoch };

        // A shape edit/reindex in the same coordinates is not a new world.
        // Keep installed support as a limiter baseline; new hatch/stacked floors
        // are matched by substrate. Only a coordinate rebase discards local lines.
        // Round teardown (Stop) and World identity changes release separately.
        if (fixedMovement.LengthSquared() != 0f) SnowContacts.ReleaseSupport();
        SnowContacts.ClearCharacters();

        if (WeatherService.Authority)
        {
            if (prevField == null)
            {
                nextField.SeedEquilibrium(config.InitialDepth, WeatherService.Current.Wind.X, config.InitialDensity);
            }
            else
            {
                nextField.TransferFrom(prevField, fixedMovement);
            }
        }
        else
        {
            // Keep surviving covers at their last committed values. First join
            // stays bare; never show an invented equilibrium, or a half-page.
            if (PublishedField != null)
                nextField.TransferFrom(prevField, fixedMovement);
        }

        nextField.ExternalWind = multiplayer ? journalWakeSampler : WeatherBov.RotorWind;
        nextField.CharacterFallHit = multiplayer ? null : CheckCharacterFallHit;
        Topology = nextTopology;
        Field = ReplicaTarget = nextField;
        stagedEpoch = 0;
        if (WeatherService.Authority) publishedEpoch = WeatherService.Epoch;
#if SERVER
        if (!sameLayout && WeatherService.Active)
            WeatherNetwork.TransitionPublisherEpoch(nextField, TopologyEpoch);
#endif
        return sameLayout;
    }

    // Called on the game thread once per new network generation, including
    // same-layout recovery. Retain the last public field until CommitReplica.
    internal static SnowField BeginReplica()
    {
        if (Topology == null || Field == null) return null;
        var candidate = new SnowField(Topology, Field.Config)
        {
            ExternalWind = journalWakeSampler,
            TopologyEpoch = TopologyEpoch
        };
        // Same-index geometry rebuilds may retain the topology object while
        // replacing its current gate/collision grid. The new view must inherit
        // that live binding, not any private grid used for legacy log replay.
        candidate.InheritLiveGrid(Field);
        stagedEpoch = WeatherService.Epoch;
        return ReplicaTarget = candidate;
    }

    internal static bool CommitReplica(SnowField candidate)
    {
        if (!WeatherService.Active || stagedEpoch == 0 || stagedEpoch != WeatherService.Epoch ||
            candidate == null || candidate != ReplicaTarget || candidate.Topology != Topology ||
            candidate.TopologyEpoch != TopologyEpoch || Field == null ||
            !ReferenceEquals(candidate.LiveGrid, Field.LiveGrid)) return false;
        candidate.RefreshGateFrontMasks();
        Field = candidate;
        publishedEpoch = WeatherService.Epoch;
        return true;
    }

    private static (bool Hit, Vec2 Point, Vec2 Normal) CheckCharacterFallHit(Vec2 start, Vec2 end)
    {
        if (start.Y <= end.Y) return default;
        float best = 2f, side = 0f;
        var chars = Character.CharacterList;
        for (int i = 0; i < chars.Count; i++)
        {
            Character c = chars[i];
            if (c == null || c.Removed || c.IsDead || c.AnimController == null) continue;
            Vec2 pos = WeatherMap.Local(c.WorldPosition);
            TestSurface(pos.X, pos.Y + .72f, .34f);
        }
        // A ladder has no floor collider. Only intercept on crossing the top rung.
        var ladders = Barotrauma.Items.Components.Ladder.List;
        for (int i = 0; i < ladders.Count; i++)
        {
            Item item = ladders[i].Item;
            if (item.Removed || item.Submarine != Submarine.MainSub) continue;
            var r = item.Rect;
            TestSurface((r.X + .5f * r.Width) / WeatherService.UnitsPerMetre,
                r.Y / WeatherService.UnitsPerMetre, .5f * r.Width / WeatherService.UnitsPerMetre);
        }
        if (best <= 1f) return (true, Vec2.Lerp(start, end, best), new Vec2(side * .7f, .7f));

        void TestSurface(float x, float y, float halfWidth)
        {
            if (start.Y < y || end.Y > y) return;
            float t = (start.Y - y) / (start.Y - end.Y);
            float dx = start.X + (end.X - start.X) * t - x;
            if (t >= best || MathF.Abs(dx) > halfWidth) return;
            best = t;
            side = dx >= 0f ? 1f : -1f;
        }
        return (false, default, default);
    }

    internal static void Step(float seconds)
    {
        if (Field == null) return;
        if (!WeatherService.Authority)
            Field.StepClientPredictionDecay(seconds);
        SnowContacts.StepAll(Field, seconds);
    }

    internal static void Weather(in WeatherState weather, float seconds)
    {
        if (Field == null) return;
        if (Field.Journal == null) WeatherBov.FillWakeBounds(rotorWake);
        Field.StepWeather(in weather, seconds, rotorWake);
    }

    internal static void SetDepthPreset(float depth)
    {
        if (Field == null) return;
        SnowContacts.ClearCharacters();
        Field.SeedEquilibrium(depth, WeatherService.Current.Wind.X, WeatherService.Config?.InitialDensity ?? 155f);
    }

    internal static void Stop()
    {
        SnowContacts.ClearCharacters();
        SnowContacts.ReleaseSupport();
        rotorWake.Clear();
        journalWakeSources.Clear();
        Field?.Flights.Clear();
        Field = ReplicaTarget = null;
        publishedEpoch = stagedEpoch = 0;
        Topology = null;
        TopologyEpoch = 0;
    }

    internal static bool Surface(Vec2 point, float above, float below, out float low, out float high)
    {
        low = high = 0f;
        if (Field == null) return false;
        if (!Field.SampleUnderfoot(point, below + Field.MaximumDepth, out float vd, out _, out _, out float gy, out _))
            return false;
        low = gy;
        high = gy + vd;
        return vd >= SnowField.MinSupportDepth;
    }

    internal static SnowFooting Footing(Vec2 point, float below, Character character = null)
    {
        if (Field == null) return SnowFooting.Bare;
        float reach = Math.Clamp(below, 0.14f, 0.55f);
        if (!Field.SampleUnderfoot(point, reach, out float fDepth, out float tread, out _, out float gy, out _))
            return SnowFooting.Bare;
        if (fDepth < SnowContactModel.DustingDepth) return SnowFooting.Bare;
        float top = gy + fDepth;
        if (point.Y > top + 0.025f && !Field.Grid.Geometry.SnowSegmentClear(point + new Vec2(0f, 0.02f), new Vec2(point.X, top + 0.01f)))
            return SnowFooting.Bare;
        float sink = MathF.Max(MathF.Max(0f, fDepth - tread), SnowContacts.SinkageAt(character, point));
        int i = Field.ContactColumn(point, reach, !WeatherService.Authority);
        if (i < 0) return SnowFooting.Bare;
        var snow = Field.Strata(i, !WeatherService.Authority);
        return new SnowFooting(fDepth, snow.Packing, snow.Powder * Field.Topology.Nodes[i].InvNormalY, sink);
    }
}
