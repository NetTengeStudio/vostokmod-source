using System;
using Barotrauma;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Physics;
using FarseerPhysics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Animation;

internal static class VehicleCrewPoses
{
    private static readonly Vector2 RearGrip = new(.12f, -.03f), ReceiverGrip = new(-.12f, .1f), FeedCover = new(-.08f, .15f);

    internal static void Seated(HumanoidSkeleton skeleton, Character character, Item vehicle, Vector2 seatWorld, float facing, ref HumanoidPose pose, float deltaTime = 0f)
    {
        float rotation = vehicle.body.Rotation;
        if (C4310Passage.IsTruck(vehicle) &&
            VostokVehicleRiderComponent.TryGetSeat(character, out Item owner, out int index) && owner == vehicle)
        {
            Vector2 local = VostokVehicleRiderComponent.SeatLocal(vehicle, index);
            var steering = vehicle.GetComponent<VostokVehicleComponent>().Steering;
            var route = new C4310Transit(index, local, local, VehicleClimbPlan.MeasureHeight(vehicle, character),
                vehicle.Scale / 100f, VehicleGeometry.For(vehicle).Seats[index].SeatDepth, default, steering.Heading);
            float head = character.AnimController?.GetLimb(LimbType.Head)?.body is { } body ? body.Height * .5f + body.Radius : .2f;
            route.Pose(skeleton, C4310CabMotion.Finish, false, Matrix.Identity, steering.Heading, 0,
                vehicle.body.Dir, rotation, ConvertUnits.ToSimUnits(vehicle.WorldPosition), head, ref pose, steering: steering.SteerAngle / VehicleSteeringState.MaxSteerAngle);
            pose.AuthoredTrajectory = false;
            if (index < 2)
            {
#if CLIENT
                vehicle.body.UpdateDrawPosition();
                float clipRot = vehicle.body.DrawRotation;
                Vector2 clipAnchor = vehicle.body.DrawPosition;
#else
                float clipRot = rotation;
                Vector2 clipAnchor = vehicle.WorldPosition;
#endif
                Vector2 cabUp = Up(clipRot);
                pose.VisibleBones = HumanoidBones.All;
                pose.Clipped = true;
                pose.ClipNormal = cabUp;
                // Real model.bovmesh cab door window sill sits at Y=1.52m; clip legs/waist/boots
                // behind the steel door & dashboard using the camera-facing door opening only.
                float doorOpen = 0f;
                if (C4310Hatches.For(vehicle) is { } doors)
                    doorOpen = doors.Opening(C4310Leaf.Side(0, vehicle.body.Dir < 0));
                float clipMetres = MathHelper.Lerp(1.48f, C4310CabMotion.Sill.Y, Math.Clamp(doorOpen * 1.4f, 0f, 1f));
                pose.ClipOrigin = clipAnchor + cabUp * (clipMetres * C4310CabMotion.Units * vehicle.Scale);
            }
            LivingCrewMotion.ApplyTruckCrew(character, vehicle, index, deltaTime, Up(rotation), pose.Direction, ref pose);
            pose.Velocity = PointVelocity(vehicle, ConvertUnits.ToDisplayUnits(pose.Collider), character);
            pose.AngularVelocity = vehicle.body.AngularVelocity;
            return;
        }
        Vector2 up = Up(rotation), forward = new Vector2(up.Y, -up.X) * facing;
        Vector2 seat = ConvertUnits.ToSimUnits(seatWorld);
        pose = default;
        pose.Direction = facing;
        pose.TorsoAngle = pose.WaistAngle = pose.HeadAngle = rotation;
        pose.LeftArmAngle = pose.RightArmAngle = pose.LeftThighAngle = pose.RightThighAngle = rotation;
        pose.Torso = seat + up * .3f;
        pose.LeftFoot = pose.RightFoot = HumanoidEffector.At(seat + forward * .8f - up * .55f, rotation);
        pose.LeftHand = pose.RightHand = HumanoidEffector.At(seat + forward * .32f + up * .08f);
        pose.Collider = seat;
        pose.ColliderAngle = rotation;
        pose.ColliderMode = HumanoidColliderMode.Disabled;
        LivingCrewMotion.ApplyGenericCrew(character, vehicle, deltaTime, up, facing, ref pose);
        pose.Velocity = PointVelocity(vehicle, seatWorld, character);
        pose.AngularVelocity = vehicle.body.AngularVelocity;
    }

    internal static void Cockpit(HumanoidSkeleton skeleton, Character character, Item vehicle, Vector2 seatWorld, Vector2 sillWorld, Vector2 ceilingWorld, float facing, ref HumanoidPose pose, bool controls = true, float seatDepth = 0, float deltaTime = 0f)
    {
        Vector2 up = VehiclePoseSockets.Up(vehicle);
        float rotation = MathF.Atan2(-up.X, up.Y);
        VehicleSeatPose.Seated(skeleton, ConvertUnits.ToSimUnits(seatWorld), up, rotation, facing, ConvertUnits.ToSimUnits(ceilingWorld), ref pose, controls);
        if (VehicleGeometry.For(vehicle).DoorGeometry is { } geometry && VehiclePoseSockets.TryCabinPlane(vehicle, seatDepth, out Matrix transform))
        {
            geometry.TrySeatedFeet(skeleton, in transform, ref pose);
        }
        LivingCrewMotion.ApplyGenericCrew(character, vehicle, deltaTime, up, facing, ref pose);
        pose.Velocity = PointVelocity(vehicle, seatWorld, character);
        pose.AngularVelocity = vehicle.body.AngularVelocity;
        pose.VisibleBones = HumanoidBones.All;
        pose.AuthoredTrajectory = false;
        pose.Clipped = true;
        pose.ClipOrigin = sillWorld;
        pose.ClipNormal = up;
    }

    internal static void Commander(HumanoidSkeleton skeleton, Character character, Item vehicle, VehicleTacticalState gun, float rise, ref HumanoidPose pose, float deltaTime = 0f)
    {
        float rotation = vehicle.body.Rotation;
        Vector2 up = Up(rotation);
        Vector2 rimWorld = VehiclePoseSockets.HatchWorld(vehicle, 2);
        Vector2 pivot = VehicleCommanderGun.Point(vehicle, gun, Vector2.Zero);
        Vector2 bore = VehicleCommanderGun.Muzzle(vehicle, gun) - pivot;
        float direction = MathF.Abs(bore.X) > 4 ? MathF.Sign(bore.X) : character.AnimController.Dir;
        Vector2 forward = new Vector2(up.Y, -up.X) * direction;
        float lift = MathHelper.SmoothStep(0, 1, Math.Clamp(rise, 0, 1));
        float recoil = gun.Recoil.Fraction(RecoilStation.Commander);
        float lean = .1f + .05f * recoil;
        float sight = MathF.Atan2(Vector2.Dot(bore, up), MathF.Abs(Vector2.Dot(bore, new Vector2(up.Y, -up.X))));

        pose = default;
        pose.Direction = direction;
        pose.TorsoAngle = pose.WaistAngle = rotation - direction * lean;
        pose.HeadAngle = pose.TorsoAngle + direction * Math.Clamp(sight * .7f + lean * .6f, -.35f, .55f);
        pose.LeftArmAngle = pose.RightArmAngle = pose.LeftThighAngle = pose.RightThighAngle = rotation;
        Vector2 rim = ConvertUnits.ToSimUnits(rimWorld);
        Vector2 waist = rim - up * .08f - forward * (.26f + .02f * recoil);
        Vector2 waistAnchor = skeleton.Has(HumanoidBone.Waist) ? skeleton.AnchorOnParent(HumanoidBone.Waist) : new Vector2(0, -.5f);
        pose.Torso = waist - HumanoidPoseSolver.Rotate(waistAnchor, pose.TorsoAngle) - up * ((1 - lift) * 1.25f);

        float reload = gun.MachineGunReload > 0 ? 1 - gun.MachineGunReload / VehicleGeometry.For(vehicle).Tactical.ReloadSeconds : 0;
        Vector2 rightGrip = ConvertUnits.ToSimUnits(VehicleCommanderGun.Point(vehicle, gun, RearGrip));
        Vector2 leftGrip = VehicleCrewMotion.ReloadHand(reload,
            ConvertUnits.ToSimUnits(VehicleCommanderGun.Point(vehicle, gun, ReceiverGrip)),
            ConvertUnits.ToSimUnits(VehicleCommanderGun.Point(vehicle, gun, FeedCover)),
            rim - forward * .13f - up * .14f,
            ConvertUnits.ToSimUnits(VehicleCommanderGun.Point(vehicle, gun, FeedCover + new Vector2(-.10f, .035f))));
        Vector2 rimRight = rim + forward * .2f + up * .04f, rimLeft = rim - forward * .16f + up * .04f;
        pose.RightHand = HumanoidEffector.At(Vector2.Lerp(rimRight, rightGrip, lift), contact: lift);
        pose.LeftHand = HumanoidEffector.At(Vector2.Lerp(rimLeft, leftGrip, lift), contact: reload > 0 ? 0 : lift);

        pose.Collider = pose.Torso;
        pose.ColliderAngle = rotation;
        pose.ColliderMode = HumanoidColliderMode.Disabled;
        LivingCrewMotion.ApplyGenericCrew(character, vehicle, deltaTime, up, direction, ref pose);
        pose.Velocity = PointVelocity(vehicle, rimWorld, character);
        pose.AngularVelocity = vehicle.body.AngularVelocity;
        pose.VisibleBones = HumanoidBones.UpperBody | HumanoidBones.Bit(HumanoidBone.Waist);
        pose.CollidingBones = HumanoidBones.UpperBody;
        pose.Clipped = true;
        pose.ClipOrigin = rimWorld;
        pose.ClipNormal = up;
    }

    internal static Vector2 Up(float rotation) => new(-MathF.Sin(rotation), MathF.Cos(rotation));

    internal static Vector2 PointVelocity(Item vehicle, Vector2 worldDisplay, Character character)
    {
        Vector2 velocity = vehicle.body.LinearVelocity;
        if (vehicle.body.FarseerBody?.World != null)
            velocity = vehicle.body.FarseerBody.GetLinearVelocityFromWorldPoint(
                ConvertUnits.ToSimUnits(worldDisplay) - (vehicle.Submarine?.SimPosition ?? Vector2.Zero));
        return velocity + (vehicle.Submarine?.Velocity ?? Vector2.Zero) - (character.Submarine?.Velocity ?? Vector2.Zero);
    }
}
