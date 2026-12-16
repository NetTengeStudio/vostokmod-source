using System;
using Barotrauma;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Physics;
using Vostok.Vehicles.Rotorcraft;
using FarseerPhysics;
using FarseerPhysics.Dynamics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles;

public sealed class VostokVehicleSectionWreckComponent : VehicleWreckComponent
{
    private float heading, depth;
    private QuietClock quiet;
    private Vector3 savedSpin;
    private SectionMotion motion;
    private ProjectedHull hull;
    private bool bodyConfigured, savedPoseKnown;
    private Attitude savedPose;

    [Serialize(0f, IsPropertySaveable.Yes, alwaysUseInstanceValues: true)]
    public float SectionHeading { get => CurrentPose.Heading; set { if (float.IsFinite(value)) { heading = MathHelper.WrapAngle(value); motion.Known = false; } } }
    [Serialize(0f, IsPropertySaveable.Yes, alwaysUseInstanceValues: true)]
    public float SectionDepth { get => CurrentPose.DepthTilt; set { if (float.IsFinite(value)) { depth = Math.Clamp(value, -PitchLimit, PitchLimit); motion.Known = false; } } }
    [Serialize(0f, IsPropertySaveable.Yes, alwaysUseInstanceValues: true)]
    public float SectionSpinX { get => Rates.X; set { if (float.IsFinite(value)) { savedSpin.X = value; motion.Known = false; } } }
    [Serialize(0f, IsPropertySaveable.Yes, alwaysUseInstanceValues: true)]
    public float SectionSpinY { get => Rates.Y; set { if (float.IsFinite(value)) { savedSpin.Y = value; motion.Known = false; } } }
    [Serialize(0f, IsPropertySaveable.Yes, alwaysUseInstanceValues: true)]
    public float SectionSpinZ { get => Rates.Z; set { if (float.IsFinite(value)) { savedSpin.Z = value; motion.Known = false; } } }
    [Serialize("", IsPropertySaveable.Yes, alwaysUseInstanceValues: true)]
    public string SectionRotation
    {
        get { SynchronizeMotion(); return motion.Known ? SectionMotion.SaveRotation(motion.Rotation) : ""; }
        set { if (SectionMotion.TryLoadRotation(value.AsSpan(), out Attitude attitude)) { savedPose = attitude; savedPoseKnown = true; motion.Known = false; } }
    }
    internal Vector3 Rates { get { SynchronizeMotion(); return motion.Known ? motion.AngularVelocity : savedSpin; } }
    internal Attitude CurrentPose { get { SynchronizeMotion(); return motion.Known ? motion.Pose : Attitude.FromAngles(item.body?.Rotation ?? 0f, depth, heading); } }
    internal Quaternion Rotation
    {
        get { SynchronizeMotion(); return motion.Rotation; }
    }

    internal override float PoseYaw { get => SectionHeading; set => SectionHeading = value; }
    internal override float PosePitch { get => SectionDepth; set => SectionDepth = value; }

    public VostokVehicleSectionWreckComponent(Item item, ContentXElement element) : base(item, element) { name = "VehicleSectionWreckComponent"; }

    internal int SectionIndex
    {
        get
        {
            AirframeSection[] sections = VehicleGeometry.For(item).Rotorcraft?.Sections;
            if (sections != null)
                for (int i = 0; i < sections.Length; i++)
                    if (item.Prefab.Identifier == sections[i].Prefab) return i;
            throw new InvalidOperationException("Airframe section wreck has no section in its model: " + item.Prefab.Identifier);
        }
    }

    internal Matrix Orientation
    {
        get
        {
            Attitude attitude = CurrentPose;
            return MeshArticulation.Picture(attitude.Forward, attitude.Up, attitude.Left, item.body.DrawRotation);
        }
    }

    internal override void ConfigureCollision()
    {
        if (item.body?.FarseerBody is not { } body) return;
        VehicleGeometry geometry = VehicleGeometry.For(item);
        AirframeSection section = geometry.Rotorcraft.Sections[SectionIndex];
        if (!VehicleProjectileCatalog.TryGetVehicle(geometry.VehiclePrefab, out VehicleBodyDefinition definition))
            throw new InvalidOperationException("Airframe section wreck has no vehicle definition: " + geometry.VehiclePrefab);
        if (hull == null)
        {
            uint band = definition.BandMask(section.Band);
            int count = System.Numerics.BitOperations.PopCount(band);
            Vector2[][] outlines = new Vector2[count][];
            Vector2[] depths = new Vector2[count];
            for (int i = 0, k = 0; i < definition.Fixtures.Length; i++)
            {
                if ((band >> i & 1) == 0) continue;
                outlines[k] = definition.WreckFixtures[i].VerticesDisplay; depths[k++] = definition.WreckFixtures[i].DepthDisplay;
            }
            hull = new ProjectedHull(outlines, depths,
                Barotrauma.Physics.CollisionItem, Barotrauma.Physics.DefaultItemCollidesWith, 0, VehicleFixtureRole.Hull)
                { RollingResistance = geometry.Rotorcraft.Airframe.SkinRollingResistance };
            for (int i = body.FixtureList.Count - 1; i >= 0; i--) body.Remove(body.FixtureList[i]);
            body.OnCollision -= VehicleCollisionPolicy.WreckContact;
            body.OnCollision += VehicleCollisionPolicy.WreckContact;
        }
        EnsureMotion();
        float ratio = item.Scale / geometry.NominalScale;
        if (SectionBodyCoupling.Configure(ref bodyConfigured, in motion, body, hull, section.OwnInertia, section.MassKg,
            section.Centre + geometry.Rotorcraft.Airframe.CenterOfMass, ratio, ConvertUnits.ToSimUnits(item.Scale)))
            for (int i = 0; i < hull.Fixtures.Length; i++) { hull.Fixtures[i].Friction = geometry.Rotorcraft.Airframe.SkinFriction; hull.Fixtures[i].Restitution = .06f; }
    }

    private void SynchronizeMotion()
    {
        EnsureMotion();
        if (motion.Known && item.body?.FarseerBody is { } body) motion.Fold(body.Rotation, body.AngularVelocity);
    }

    private void EnsureMotion()
    {
        if (motion.Known || item.body?.FarseerBody is not { } body) return;
        motion.Attach(savedPoseKnown ? savedPose : Attitude.FromAngles(body.Rotation, depth, heading), savedSpin, body.Rotation, body.AngularVelocity);
        savedPoseKnown = false;
    }

    internal void InitializeMotion(in SectionSeparation initial)
    {
        bodyConfigured = false; quiet = default; savedPoseKnown = false;
        heading = initial.Attitude.Heading; depth = initial.Attitude.DepthTilt; savedSpin = initial.AngularVelocity;
        PublishPose(heading, depth);
        motion.Attach(initial.Attitude, initial.AngularVelocity, initial.Attitude.ScreenTilt, initial.AngularVelocity.Z);
    }

    internal void ReceiveMotion(Attitude attitude, Vector3 rates)
    {
        if (item.body?.FarseerBody is not { } body) return;
        savedPoseKnown = false;
        heading = attitude.Heading; depth = attitude.DepthTilt; savedSpin = rates;
        motion.Attach(attitude, rates, body.Rotation, body.AngularVelocity);
    }

    public override void Update(float deltaTime, Camera cam)
    {
        if (!CanAdvance(deltaTime) || item.body?.FarseerBody is not { } body) return;
        SynchronizeMotion();
        VehicleGeometry geometry = VehicleGeometry.For(item);
        AirframeSection section = geometry.Rotorcraft.Sections[SectionIndex];
        SectionBodyCoupling.Step(ref motion, ref quiet, body, hull, section.OwnInertia,
            section.Centre + geometry.Rotorcraft.Airframe.CenterOfMass, item.Scale / geometry.NominalScale, deltaTime);
        heading = motion.Pose.Heading; depth = motion.Pose.DepthTilt; savedSpin = motion.AngularVelocity;
        base.Update(deltaTime, cam);
    }
}
