using System;
using System.IO;
using Microsoft.Xna.Framework;
using Vostok.Vehicles;
using Vostok.Vehicles.Animation;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Physics;
using static Vostok.Vehicles.Animation.HumanoidBone;
using Cab = Vostok.Vehicles.Animation.C4310CabMotion;

internal static partial class CabChecks
{
    static int samples, fullContacts, longestPull;
    static float handError, bootError, gripError, floorDepth, stepDepth, headDepth, maxFrame, maxJoint, minClear = float.MaxValue;

    static float approach = float.MaxValue, bypass = float.MaxValue, wellGap;

    static float Ray(Vector3[] source, Vector3 target, Vector3 ray)
    {
        float nearest = float.MaxValue;
        for (int i = 0; i < source.Length; i += 3)
        {
            Vector3 a = source[i], b = source[i + 1] - a, c = source[i + 2] - a;
            Vector3 p = Vector3.Cross(ray, c);
            float det = Vector3.Dot(b, p);
            if (MathF.Abs(det) < 1e-10f) continue;
            Vector3 offset = target - a;
            float u = Vector3.Dot(offset, p) / det;
            Vector3 q = Vector3.Cross(offset, b);
            float v = Vector3.Dot(ray, q) / det;
            if (u >= 0 && v >= 0 && u + v <= 1) nearest = MathF.Min(nearest, MathF.Abs(Vector3.Dot(c, q) / det));
        }
        return nearest;
    }

    static void CheckMesh(string path)
    {
        using var r = new BinaryReader(File.OpenRead(path));
        int count = VehicleMeshContract.ReadHeader(r), total = 0, mask = 0;
        Needs(count == 23, "part count");
        Vector3[] hull = null;
        for (int i = 0; i < count; i++)
        {
            var h = VehicleMeshContract.ReadPart(r, i, ref total);
            if (i == 0)
            {
                Needs(h.Kind == 0, "hull");
                hull = new Vector3[h.Vertices];
                for (int j = 0; j < h.Vertices; j++) hull[j] = VehicleMeshContract.ReadVertex(r).Position;
                continue;
            }
            if (h.Kind == 6 && h.Index is 0 or 1)
            {
                Vector3 pivot = h.Pivot;
                pivot.Z = MathF.Abs(pivot.Z);
                Needs(Vector3.Distance(pivot, Cab.Pivot) < .00001f, "hinge pivot");
                mask |= 1 << h.Index;
            }
            r.BaseStream.Seek(h.Vertices * VehicleMeshContract.VertexBytes, SeekOrigin.Current);
        }
        VehicleMeshContract.ReadEnd(r);
        Needs(mask == 3, "leaves");
        foreach (int side in new[] { 1, -1 })
        {
            float Error(Vector3 p, bool vertical = false)
            {
                p.Z *= side;
                return Ray(hull, p, vertical ? Vector3.UnitY : Vector3.UnitZ);
            }
            float button = Error(Cab.Handle), lever = Error(Cab.Palm);
            float jamb = MathF.Max(Error(Cab.BackPost), MathF.Max(Error(Cab.TopPost), Error(Cab.LowPost)));
            float step = Error(Cab.Step(side < 0), true), sill = Error(Cab.Sill, true);
            float well = MathF.Max(Error(Cab.FrontRest, true), Error(Cab.RearRest, true));
            Console.WriteLine($"{Path.GetFileNameWithoutExtension(path)} {side}: button {button * 1000:f4}, lever {lever * 1000:f4}, post {jamb * 1000:f4}, step {step * 1000:f4}, sill {sill * 1000:f4}, footwell {well * 1000:f4} mm");
            Needs(button < .00012f && lever < .00025f && jamb < .003f && step < .0008f && sill < .00012f && well < .0065f, "mesh contacts");
        }
    }

    static void Clock(VehicleGeometry g, in Cab cab)
    {
        var route = new VehicleEntryFrame(g.FrontExtent, g.RearExtent, g.RearClimb, g.NominalScale, g.FrontClimb);
        var sill = g.Seats[0].Hatch;
        Needs(VehicleEntryReach.Door(in route, -880, 104.8f, sill.X, sill.Y, out _) == VehicleEntryVerdict.InReach, "near door");
        Needs(VehicleEntryReach.Door(in route, -1750, 104.8f, sill.X, sill.Y, out _) == VehicleEntryVerdict.Approach, "approach");
        Needs(VehicleEntryReach.Door(in route, -880, 600f, sill.X, sill.Y, out _) == VehicleEntryVerdict.TooFar, "out of range");
        VehicleClimbClock clock = default;
        clock.Synchronize(cab.Approach + .69f);
        float at = clock.Elapsed, t = at / cab.Duration;
        Needs(!clock.Advance(.1f, cab.Duration, false) && clock.Elapsed == at && clock.BlockedSeconds > 0, "pause");
        Needs(!clock.Advance(float.NaN, cab.Duration, true) && clock.Elapsed == at, "invalid tick");
        Needs(clock.Advance(.1f, cab.Duration, true) && clock.Elapsed > at && clock.BlockedSeconds == 0, "resume");
        Needs(cab.Moving(t, t + .001f, false) && !cab.Moving(0, .01f, false), "sweep window");
        VehicleClimbFollower follower = default;
        Needs(follower.Receive(1, 0, at, false, 1, 1, false) == VehicleClimbUpdate.Started, "start");
        Needs(follower.Receive(2, 0, at, true, 1, 2, true) == VehicleClimbUpdate.Continued, "pause");
        follower.Advance(.1f, cab.Duration, 3);
        Needs(follower.Elapsed == at && follower.Paused, "freeze");
        Needs(follower.Receive(3, 0, cab.Duration - at, false, 2, 4, true) == VehicleClimbUpdate.Started, "reverse");
        Needs(MathF.Abs(cab.Seconds(follower.Elapsed / cab.Duration, true) - cab.Seconds(t, false)) < .00001f, "handoff");
        Needs(follower.Receive(4, 2, cab.Duration - at, false, 2, 5, true) == VehicleClimbUpdate.Cancelled, "abort");
        Needs(follower.Receive(3, 0, at, false, 1, 6, true) == VehicleClimbUpdate.Ignored && !follower.Active, "stale");
        Needs(follower.Receive(5, 0, at, false, 3, 7, true) == VehicleClimbUpdate.Started &&
              follower.Receive(6, 1, cab.Duration, false, 3, 8, true) == VehicleClimbUpdate.Completed, "finish");
        byte pack = VehicleBoardingProtocol.Pack(0, true, true, true, true, true);
        Needs(VehicleBoardingProtocol.Framed(304, pack) && !VehicleBoardingProtocol.Framed(208, pack) &&
            VehicleBoardingProtocol.Valid(1, pack, at, new(-880, 104.8f), 224), "anchor packet");
        var anchor = new VehicleDoorFrame(new(150, -420), .23f, -1);
        var moved = new VehicleDoorFrame(anchor.Origin + new Vector2(3, 2), .24f, -1);
        var spun = new VehicleDoorFrame(anchor.Origin, .23f, 1);
        Needs(Cab.Stable(anchor, moved, Vector2.Zero, .01f) && !Cab.Stable(anchor, moved, Vector2.Zero, .13f) &&
            !Cab.Stable(anchor, spun, Vector2.Zero, 0) && !Cab.Stable(anchor, moved, new(float.NaN, 0), 0), "movement");
        Matrix relative = anchor.RelativeTo(moved, .5f);
        var start = cab.Evaluate(-.3f, false, Matrix.Identity, 0, 0);
        var now = cab.Evaluate(-.3f, false, relative, 0, 0);
        Needs(Vector2.Distance(Vector2.Transform(start.Boot * 200, anchor.Transform(.5f)), Vector2.Transform(now.Boot * 200, moved.Transform(.5f))) < .001f, "ground drift");
        for (int i = 0; i <= 100; i++)
        {
            float normalized = i * .01f;
            float a = cab.Seconds(normalized, false), b = cab.Seconds(1 - normalized, true);
            var first = cab.Evaluate(a, false, Matrix.Identity, 0, Cab.Opening(a));
            var other = cab.Evaluate(b, true, Matrix.Identity, 0, Cab.Opening(b));
            Needs(Vector2.Distance(first.Root, other.Root) < .00002f && Vector2.Distance(first.Boot, other.Boot) < .00002f, "reversal continuity");
        }
    }

    static void CheckMotion(VehicleGeometry g)
    {
        CheckMesh(g.MeshFile);
        CheckMesh(Path.Combine(Path.GetDirectoryName(g.MeshFile), "model_lod.bovmesh"));
        foreach (float factor in new[] { .94f, 1f, 1.08f })
        {
            float h = 224 * factor;
            var cab = new Cab(new(-880, h - g.GroundY), new(g.Seats[0].Seating.X, g.Seats[0].Seating.Y), h, .005f);
            if (factor == 1) Clock(g, in cab);
            var left = Rig.Test(-1, factor); var right = Rig.Test(1, factor);
            foreach (float d in new[] { 1f, -1f })
                foreach (bool reverse in new[] { false, true })
                    foreach (bool held in new[] { false, true })
                        foreach (float incline in new[] { 0f, 16.7f, -28.3f, 28.3f, -16.7f })
                            Sample(in cab, left, right, factor, d, reverse, held, incline);
        }
        Console.WriteLine($"frames {samples}, full contacts {fullContacts}, max pin hand {handError * 1000:f4}, boot {bootError * 1000:f4} mm");
        Console.WriteLine($"max depth floor {floorDepth * 1000:f4}, step {stepDepth * 1000:f4}, head {headDepth * 1000:f4}, toe clearance {minClear * 1000:f4} mm");
        Console.WriteLine($"joint separation {maxJoint * 1000:f4}, max torso travel per frame {maxFrame * 1000:f4} mm");
        Needs(handError < .002f && bootError < .002f && maxJoint < .0001f, "contact error");
        Console.WriteLine($"moving hardware pin {gripError * 1000:f4} mm, hands only {longestPull} ticks");
        Console.WriteLine($"step edge margin lead {approach * 1000:f4}, trail {bypass * 1000:f4}, seated sole gap {wellGap * 1000:f4} mm");
        Needs(approach > .004f && bypass > .012f && wellGap < .002f, "step sweep or footwell");
        Needs(gripError < .002f && longestPull <= 23 && minClear > .018f, "transfer");
        Needs(MathF.Max(headDepth, MathF.Max(stepDepth, floorDepth)) < .002f && maxFrame < .061f, "penetration or travel");
    }

    static void Sample(in Cab cab, HumanoidSkeleton left, HumanoidSkeleton right, float factor, float d, bool reverse, bool held, float incline)
    {
        float rotation = MathHelper.ToRadians(incline), yaw = (d < 0 ? MathF.PI : 0) + MathF.Sign(incline) * .0149f;
        Vector2 origin = new(1.38f, -4.25f), up = new(-MathF.Sin(rotation), MathF.Cos(rotation));
        Vector2 forward = new Vector2(up.Y, -up.X) * d;
        Vector2 Local(Vector2 point) => new(Vector2.Dot(point - origin, forward), Vector2.Dot(point - origin, up));
        Vector2 Project(Vector3 p) => new(p.X * MathF.Abs(MathF.Cos(yaw)) + p.Z * MathF.Sin(yaw), p.Y);
        Span<BoneTransform> previous = stackalloc BoneTransform[(int)Count];
        Span<BoneTransform> bones = stackalloc BoneTransform[(int)Count];
        int n = (int)MathF.Ceiling(cab.Duration * 60), pull = 0; float prior = 0;
        var pivot = Cab.Pivot;
        pivot.Z *= d;
        var shape = new MeshArticulation.PartShape(6, d > 0 ? 0 : 1, pivot, new(-3.4124f, .58f, 1.014f * d), new(-2.324f, 2.041f, 1.13f * d));
        Vector2 rung = Project(Cab.Step(d < 0));
        Vector2 normal = Vector2.Normalize(new Vector2(d < 0 ? .1028f : .091f, 1));
        for (int i = 0; i <= n; i++)
        {
            float t = MathF.Min(i / 60f, cab.Duration) / cab.Duration;
            float s = cab.Seconds(t, reverse), opening = held ? 1 : Cab.Opening(s);
            var frame = cab.Evaluate(s, reverse, Matrix.Identity, yaw, opening, held);
            var rig = frame.Direction * d < 0 ? left : right;
            HumanoidPose pose = default;
            cab.Pose(rig, s, reverse, Matrix.Identity, yaw, opening, d, rotation, origin, .155f * factor, ref pose, held);
            HumanoidPoseSolver.Solve(rig, in pose, bones, prior == pose.Direction ? previous : default, pose.FreeLimbAngularSpeed / 60);
            Needs(pose.BehindVehicle == (s >= Cab.Cross) && pose.ColliderIndex == Cab.Collider(s), "occupancy phase");
            for (int j = 1; j < bones.Length; j++)
            {
                var id = (HumanoidBone)j;
                var parent = bones[(int)rig.ParentOf(id)]; var child = bones[j];
                Needs(child.Valid && rig.AllowsRelativeAngle(id, parent.Angle, child.Angle), "joint angle");
                Vector2 pa = parent.Position + HumanoidPoseSolver.Rotate(rig.AnchorOnParent(id), parent.Angle);
                Vector2 pb = child.Position + HumanoidPoseSolver.Rotate(rig.AnchorOnChild(id), child.Angle);
                maxJoint = MathF.Max(maxJoint, Vector2.Distance(pa, pb));
            }
            if (i > 0) maxFrame = MathF.Max(maxFrame, Vector2.Distance(bones[0].Position, previous[0].Position));
            if (pose.LimitHead) headDepth = MathF.Max(headDepth, Vector2.Dot(bones[(int)Head].Position, up) - pose.CeilingOffset);
            if (s >= .4f && s <= .73f) Needs(held ? pose.LeftHand.Contact == 0 : pose.LeftHand.Contact > .99f, "exterior grip");
            if (s >= 3.66f && s <= (held ? 3.88f : 4.78f)) Needs(pose.RightHand.Contact > .99f, "interior grip");
            if (s >= 2.615f && s <= 3.27f) Needs(pose.LeftFoot.Contact > .99f, "step pin");
            if (s >= 3.27f && s <= 3.85f) Needs(pose.RightFoot.Contact > .99f, "sill pin");
            if (s >= 2.1f && s <= 2.68f && MathF.Max(pose.LeftFoot.Contact, pose.RightFoot.Contact) < .99f)
            {
                Needs(MathF.Min(pose.LeftHand.Contact, pose.RightHand.Contact) > .99f, "unsupported transfer");
                longestPull = Math.Max(longestPull, ++pull);
            }
            else pull = 0;
            if (!held && (s >= .4f && s <= .73f || s >= 3.66f && s <= 4.78f))
            {
                bool exterior = s < 1;
                Vector3 target = exterior ? Cab.Handle : Cab.Palm;
                target.Z *= d;
                Matrix panel = MeshArticulation.Hatch(in shape, opening, HatchHinge.Leaf) * Matrix.CreateRotationY(yaw);
                var actual = Vector3.Transform(target, panel);
                var hand = bones[(int)(exterior ? LeftHand : RightHand)].Position;
                gripError = MathF.Max(gripError, Vector2.Distance(Local(hand), new(actual.X * d, actual.Y)));
            }
            for (int j = 0; j < 4; j++)
            {
                var id = j switch { 0 => LeftHand, 1 => RightHand, 2 => LeftFoot, _ => RightFoot };
                var eff = j switch { 0 => pose.LeftHand, 1 => pose.RightHand, 2 => pose.LeftFoot, _ => pose.RightFoot };
                var bone = bones[(int)id];
                Vector2 surface = bone.Position - rig.SurfaceOffset(id, bone.Angle, eff.SurfaceNormal);
                if (eff.Contact > .99f)
                {
                    float error = Vector2.Distance(surface, eff.Target);
                    if (j < 2) handError = MathF.Max(handError, error); else bootError = MathF.Max(bootError, error);
                    fullContacts++;
                }
                if (j < 2) continue;
                floorDepth = MathF.Max(floorDepth, -.596f - Local(bone.Position - rig.SurfaceOffset(id, bone.Angle, up)).Y);
                if (s >= 1.92f && s <= (j == 2 ? 2.52f : 3.12f))
                {
                    Vector2 center = Local(bone.Position);
                    float radius = rig.SurfaceOffset(id, bone.Angle, up).Length();
                    float front = center.X - rig.SurfaceOffset(id, bone.Angle, forward).Length();
                    float edge = Project(new(-2.9928f, .3f, 1.058f)).X;
                    float gap = MathF.Max(front - edge, MathF.Max(center.Y - .33f, .25f - center.Y) - radius);
                    if (j == 2) approach = MathF.Min(approach, gap); else bypass = MathF.Min(bypass, gap);
                }
                if (s >= 4.96f)
                {
                    Vector2 well = Vector2.Normalize(new(.2215f, 1));
                    Vector2 foot = Local(bone.Position - rig.SurfaceOffset(id, bone.Angle, well.X * forward + well.Y * up));
                    Vector2 support = Project(j == 2 ? Cab.FrontRest : Cab.RearRest);
                    Needs(eff.Contact > .99f, "seated foot contact");
                    wellGap = MathF.Max(wellGap, MathF.Abs(Vector2.Dot(foot - support, well)));
                }
                if (j != 2 || s < 2 || s > 3.25f) continue;
                Vector2 boot = Local(bone.Position);
                if (boot.X - .118f * factor > rung.X + .177f) continue;
                float depth = Vector2.Dot(Local(bone.Position - rig.SurfaceOffset(id, bone.Angle, normal.X * forward + normal.Y * up)) - rung, normal);
                stepDepth = MathF.Max(stepDepth, -depth);
                if (s <= 2.52f) minClear = MathF.Min(minClear, depth);
            }
            samples++;
            prior = pose.Direction;
            bones.CopyTo(previous);
        }
    }
}
