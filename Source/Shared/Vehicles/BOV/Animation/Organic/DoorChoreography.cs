using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Animation;

internal readonly struct DoorScene
{
    internal readonly Vector2 Destination, Sill, Seat, GroundUp;
    internal readonly float Ground, Height, Forward, GroundSlope, PlantNear, PlantFar, CabinCeiling;
    internal readonly VehicleDoorGeometry Geometry;
    internal readonly VehicleDoorGeometry.Route Route;

    internal DoorScene(Vector2 destination, Vector2 sill, Vector2 seat, float ground, float height, float forward, float groundSlope,
        VehicleDoorGeometry geometry, VehicleDoorGeometry.Route route, bool controls, float cabinCeiling)
    {
        Destination = destination; Sill = sill; Seat = seat; Ground = ground; Height = height; Forward = forward < 0 ? -1 : 1;
        GroundSlope = groundSlope; Geometry = geometry; Route = route; CabinCeiling = MathF.Max(cabinCeiling, route.Ceiling);
        GroundUp = Vector2.Normalize(new Vector2(-groundSlope, 1));
        PlantNear = controls ? geometry.Authoring.CockpitPlantNear : geometry.Authoring.PlantNear;
        PlantFar = controls ? geometry.Authoring.CockpitPlantFar : geometry.Authoring.PlantFar;
    }

    internal float GroundAt(float x) => Ground + (x - Destination.X) * GroundSlope;
    internal BodyAnchor OnGround(float x) => BodyAnchor.At(new Vector2(x, GroundAt(x)), GroundUp, true);
    internal BodyAnchor OnFloor(float x) => BodyAnchor.At(new Vector2(x, Geometry.Floor(x)), Geometry.FloorNormal(x));
    internal BodyAnchor LowerStep => BodyAnchor.At(Route.LowerStep, Route.LowerNormal);
    internal BodyAnchor UpperStep => BodyAnchor.At(Route.UpperStep, Route.UpperNormal);
    internal BodyAnchor Rail(float fraction) => BodyAnchor.At(Vector2.Lerp(Route.LowerGrip, Route.UpperGrip, fraction), Vector2.UnitX * -Forward);
    internal float CeilingMargin => Height * .45f;
    internal float CeilingAt(float x)
    {
        float margin = CeilingMargin, outside = MathF.Max(Route.DoorMinX - x, x - Route.DoorMaxX);
        float t = Math.Clamp(outside / margin, 0, 1);
        return MathHelper.Lerp(Route.Ceiling, CabinCeiling, t * t * (3 - 2 * t));
    }
    internal float StandingX => Seat.X + Forward * Height * (PlantNear + PlantFar) * .5f;
    internal float DropX => Route.LowerGrip.X;
}

internal static class DoorChoreography
{
    private const float Stride = .45f, LandingReach = .6f, LandingStance = .14f;

    internal static float LandingX(float dropX, float forward, float height) => dropX - forward * height * LandingStance * .5f;

    internal static BodyBeat[] Exit(in DoorScene s, out BodySetup setup)
    {
        float h = s.Height, forward = s.Forward;
        var beats = new List<BodyBeat>();
        Vector2 seatFoot = new(s.Seat.X + forward * h * .444f, 0);
        seatFoot.Y = MathF.Max(s.Seat.Y - h * .373f, s.Geometry.Floor(seatFoot.X));
        BodyAnchor rest = BodyAnchor.At(seatFoot, s.Geometry.FloorNormal(seatFoot.X));
        setup = new BodySetup { Hip = s.Seat, SeatHip = s.Seat, LeftFoot = rest, RightFoot = rest, Facing = forward, Seated = true, Ceiling = s.CeilingAt };

        float far = s.Seat.X + forward * h * s.PlantFar, near = s.Seat.X + forward * h * s.PlantNear;
        beats.Add(new BodyBeat { Action = VehicleDoorAction.Seated, Support = BodySupport.Seat, Lean = -.18f, Hold = .3f, Overlap = 1 });
        beats.Add(new BodyBeat
        {
            Action = VehicleDoorAction.PlantFeet, Support = BodySupport.Seat, Lean = .12f, Overlap = .75f,
            Moves = [BodyMove.Step(BodyLimb.LeftFoot, s.OnFloor(far), .05f), BodyMove.Step(BodyLimb.RightFoot, s.OnFloor(near), .05f, .1f)],
            LookAt = new Vector2(near, s.Geometry.Floor(near))
        });
        float seatCrouch = Math.Clamp(1 - (s.Seat.Y - s.Geometry.Floor(near)) / (h * .74f), .2f, .9f);
        beats.Add(new BodyBeat
        {
            Action = VehicleDoorAction.Anticipate, Support = BodySupport.Feet, Crouch = seatCrouch * .9f, Lean = .55f, Hold = .28f, Overlap = .85f,
            Lead = .1f, LookAt = new Vector2(s.Sill.X, s.Geometry.Floor(s.Sill.X))
        });
        beats.Add(new BodyBeat { Action = VehicleDoorAction.Rise, Support = BodySupport.Feet, Crouch = seatCrouch * .35f, Lean = .42f, Hold = .2f, Overlap = .8f, Lead = .06f });
        beats.Add(new BodyBeat { Action = VehicleDoorAction.Stand, Support = BodySupport.Feet, Crouch = 0, Lean = .1f, Hold = .2f, Overlap = .9f,
            LookAt = new Vector2(s.Sill.X, s.Geometry.Floor(s.Sill.X)) });

        float standing = s.StandingX;
        float walkDirection = MathF.Sign(s.Sill.X - standing);
        if (walkDirection == 0) walkDirection = forward;
        float arrive = s.Sill.X;
        Walk(beats, s, standing, arrive, walkDirection, s.OnFloor, VehicleDoorAction.Walk, false);
        beats[^1].EndsInterior = true;

        beats.Add(new BodyBeat
        {
            Action = VehicleDoorAction.Orient, Support = BodySupport.Feet, Facing = forward, Lean = .12f, Hold = .3f, Overlap = .8f,
            LookAt = s.Route.UpperGrip, SwingGain = .2f
        });
        beats.Add(new BodyBeat
        {
            Action = VehicleDoorAction.Reach, Support = BodySupport.Feet, Lean = .3f, Crouch = .1f, Overlap = .7f, SwingGain = 0,
            Moves = [BodyMove.Reach(BodyLimb.LeftHand, s.Rail(.96f)), BodyMove.Reach(BodyLimb.RightHand, s.Rail(.78f), .1f)],
            LookAt = s.Route.UpperStep
        });
        beats.Add(new BodyBeat
        {
            Action = VehicleDoorAction.UpperStep, Support = BodySupport.Feet, Stance = BodyLimb.RightFoot, Lean = .34f, Crouch = .22f, Overlap = .9f, SwingGain = 0,
            ClearsDoor = true, Moves = [BodyMove.Step(BodyLimb.LeftFoot, s.UpperStep, .14f)],
            LookAt = s.Route.LowerStep
        });
        beats.Add(new BodyBeat
        {
            Action = VehicleDoorAction.LowerStep, Support = BodySupport.Feet, Stance = BodyLimb.LeftFoot, Lean = .34f, Crouch = .3f, Overlap = .75f, SwingGain = 0,
            Moves = [BodyMove.Step(BodyLimb.RightFoot, s.LowerStep, .18f), BodyMove.Reach(BodyLimb.LeftHand, s.Rail(.56f), .15f), BodyMove.Reach(BodyLimb.RightHand, s.Rail(.38f), .3f)],
            LookAt = new Vector2(s.DropX, s.GroundAt(s.DropX))
        });
        beats.Add(new BodyBeat
        {
            Action = VehicleDoorAction.Brace, Support = BodySupport.Feet, Load = .5f, Lean = .25f, Crouch = .3f, Overlap = .8f, SwingGain = 0, Hold = .15f,
            Moves = [BodyMove.Reach(BodyLimb.LeftHand, s.Rail(.14f)), BodyMove.Reach(BodyLimb.RightHand, s.Rail(0), .12f)],
            LookAt = new Vector2(s.DropX, s.GroundAt(s.DropX))
        });
        float landLeft = s.DropX, landRight = s.DropX - forward * h * LandingStance;
        Vector2 hangFoot = new(-forward * h * .04f, -h * .74f * .9f);
        beats.Add(new BodyBeat
        {
            Action = VehicleDoorAction.Hang, Support = BodySupport.Hang, Hang = 1, Lean = .12f, Overlap = 1, SwingGain = 0, Stiffness = .6f, Settle = true,
            Moves = [BodyMove.Hang(BodyLimb.LeftFoot, BodyAnchor.At(hangFoot, Vector2.UnitY), .05f), BodyMove.Hang(BodyLimb.RightFoot, BodyAnchor.At(hangFoot + new Vector2(forward * h * .1f, h * .05f), Vector2.UnitY), .05f, .08f)],
            LookAt = new Vector2(landLeft, s.GroundAt(landLeft))
        });

        beats.Add(new BodyBeat
        {
            Action = VehicleDoorAction.Hang, Support = BodySupport.Hang, Hang = 1, Lean = .12f, Overlap = 1, SwingGain = 0, Stiffness = .6f, Hold = .22f,
            Moves = [BodyMove.Let(BodyLimb.LeftHand), BodyMove.Let(BodyLimb.RightHand, .03f)],
            LookAt = new Vector2(landLeft, s.GroundAt(landLeft))
        });
        beats.Add(new BodyBeat
        {
            Action = VehicleDoorAction.Touchdown, Support = BodySupport.Feet, Crouch = .34f, Lean = .3f, Hold = .3f, Overlap = .9f, SwingGain = .3f,
            Moves = [BodyMove.Step(BodyLimb.LeftFoot, s.OnGround(landLeft), .03f), BodyMove.Step(BodyLimb.RightFoot, s.OnGround(landRight), .03f, .04f),
                     BodyMove.Let(BodyLimb.LeftHand, .05f), BodyMove.Let(BodyLimb.RightHand, .12f)]
        });
        beats.Add(new BodyBeat { Action = VehicleDoorAction.Absorb, Support = BodySupport.Feet, Crouch = .18f, Lean = .22f, Hold = .15f, Overlap = .85f, SwingGain = .6f });
        float away = MathF.Sign(s.Destination.X - landLeft);
        if (away == 0) away = forward;
        if (MathF.Abs(s.Destination.X - landLeft) <= h * LandingReach)
        {
            beats.Add(new BodyBeat { Action = VehicleDoorAction.Recover, Support = BodySupport.Feet, Crouch = 0, Lean = 0, Hold = .35f, Overlap = 1, Facing = away, SwingGain = 0, Settle = true });
            return beats.ToArray();
        }
        beats.Add(new BodyBeat { Action = VehicleDoorAction.Recover, Support = BodySupport.Feet, Crouch = 0, Lean = 0, Hold = .2f, Overlap = .85f, Facing = away, SwingGain = 1 });
        Walk(beats, s, landLeft, s.Destination.X, away, s.OnGround, VehicleDoorAction.Walk, true);
        beats[^1].Settle = true;
        return beats.ToArray();
    }

    internal static BodyBeat[] Enter(in DoorScene s, out BodySetup setup)
    {
        float h = s.Height, forward = s.Forward;
        var beats = new List<BodyBeat>();
        BodyAnchor rest = s.OnGround(s.Destination.X);
        setup = new BodySetup { Hip = new Vector2(s.Destination.X, rest.Point.Y + h * .74f), SeatHip = s.Seat, LeftFoot = rest, RightFoot = rest, Facing = 0, Seated = false, Ceiling = s.CeilingAt };
        float toward = MathF.Sign(s.DropX - s.Destination.X);
        if (toward == 0) toward = forward;
        setup.Facing = toward;

        beats.Add(new BodyBeat { Action = VehicleDoorAction.Recover, Support = BodySupport.Feet, Hold = .2f, Overlap = 1, Facing = toward, Lean = .05f });
        Walk(beats, s, s.Destination.X, s.DropX, toward, s.OnGround, VehicleDoorAction.Walk, true);
        beats.Add(new BodyBeat
        {
            Action = VehicleDoorAction.Orient, Support = BodySupport.Feet, Facing = forward, Lean = .12f, Hold = .2f, Overlap = .8f, LookAt = s.Route.LowerGrip, SwingGain = .3f, EndsApproach = true
        });
        beats.Add(new BodyBeat
        {
            Action = VehicleDoorAction.Reach, Support = BodySupport.Feet, Lean = .3f, Overlap = .6f, SwingGain = 0, LookAt = s.Route.LowerGrip,
            Moves = [BodyMove.Reach(BodyLimb.LeftHand, s.Rail(.16f)), BodyMove.Reach(BodyLimb.RightHand, s.Rail(.02f), .1f)]
        });
        Vector2 dangle = new(-forward * h * .04f, -h * .74f * .9f);
        beats.Add(new BodyBeat
        {
            Action = VehicleDoorAction.Brace, Support = BodySupport.Hang, Hang = 1, Flex = .12f, Lean = .05f, Stiffness = .7f, Overlap = .6f, SwingGain = 0,
            Moves = [BodyMove.Hang(BodyLimb.LeftFoot, BodyAnchor.At(dangle, Vector2.UnitY), .05f), BodyMove.Hang(BodyLimb.RightFoot, BodyAnchor.At(dangle + new Vector2(forward * h * .1f, h * .06f), Vector2.UnitY), .05f, .08f)],
            LookAt = s.Route.LowerStep
        });
        beats.Add(new BodyBeat
        {
            Action = VehicleDoorAction.LowerStep, Support = BodySupport.Hang, Hang = 1, Flex = .5f, Lean = -.02f, Stiffness = .7f, Overlap = .85f, SwingGain = 0,
            Moves = [BodyMove.Step(BodyLimb.RightFoot, s.LowerStep, .3f)],
            LookAt = s.Route.UpperStep
        });
        beats.Add(new BodyBeat
        {
            Action = VehicleDoorAction.UpperStep, Support = BodySupport.Feet, Stance = BodyLimb.RightFoot, Load = 0, Lean = .3f, Crouch = .3f, Overlap = .85f, SwingGain = 0,
            Moves = [BodyMove.Step(BodyLimb.LeftFoot, s.UpperStep, .3f), BodyMove.Reach(BodyLimb.LeftHand, s.Rail(.55f), .05f), BodyMove.Reach(BodyLimb.RightHand, s.Rail(.36f), .2f)],
            ClearsDoor = true, LookAt = s.Route.UpperGrip
        });
        beats.Add(new BodyBeat
        {
            Action = VehicleDoorAction.UpperStep, Support = BodySupport.Feet, Stance = BodyLimb.LeftFoot, Load = 1, Lean = .35f, Crouch = .3f, Overlap = .7f, SwingGain = 0,
            Moves = [BodyMove.Reach(BodyLimb.LeftHand, s.Rail(.82f)), BodyMove.Reach(BodyLimb.RightHand, s.Rail(.96f), .1f)],
            LookAt = new Vector2(s.Sill.X, s.Geometry.Floor(s.Sill.X))
        });
        float sillX = s.Sill.X;
        beats.Add(new BodyBeat
        {
            Action = VehicleDoorAction.Reach, Support = BodySupport.Feet, Stance = BodyLimb.LeftFoot, Load = 1, Lean = .35f, Crouch = .1f, Overlap = .85f, SwingGain = 0,
            Moves = [BodyMove.Step(BodyLimb.RightFoot, s.OnFloor(sillX), .22f)],
            LookAt = new Vector2(sillX - forward * h * .5f, s.Geometry.Floor(sillX))
        });
        beats.Add(new BodyBeat
        {
            Action = VehicleDoorAction.Stand, Support = BodySupport.Feet, Stance = BodyLimb.RightFoot, Load = 0, Lean = .2f, Crouch = .15f, Overlap = .75f, SwingGain = .4f,
            Moves = [BodyMove.Let(BodyLimb.LeftHand), BodyMove.Let(BodyLimb.RightHand, .08f), BodyMove.Step(BodyLimb.LeftFoot, s.OnFloor(sillX - forward * h * .18f), .1f, .1f)]
        });
        float seatSide = MathF.Sign(s.StandingX - sillX);
        if (seatSide == 0) seatSide = forward;
        float standing = s.StandingX;
        beats.Add(new BodyBeat { Action = VehicleDoorAction.Orient, Support = BodySupport.Feet, Facing = seatSide, Lean = .1f, Hold = .1f, Overlap = .9f, SwingGain = 1 });
        Walk(beats, s, sillX - forward * h * .18f, standing, seatSide, s.OnFloor, VehicleDoorAction.Walk, false);
        beats[^1].EndsInterior = true;
        float far = s.Seat.X + forward * h * s.PlantFar, near = s.Seat.X + forward * h * s.PlantNear;
        beats.Add(new BodyBeat
        {
            Action = VehicleDoorAction.Anticipate, Support = BodySupport.Feet, Facing = forward, Crouch = .25f, Lean = .35f, Hold = .2f, Overlap = .9f, SwingGain = .3f,
            LookAt = new Vector2(s.Seat.X, s.Geometry.Floor(s.Seat.X))
        });
        float seatCrouch = Math.Clamp(1 - (s.Seat.Y - s.Geometry.Floor(near)) / (h * .74f), .2f, .9f);
        beats.Add(new BodyBeat { Action = VehicleDoorAction.Rise, Support = BodySupport.Feet, Crouch = seatCrouch * .75f, Lean = .5f, Hold = .3f, Overlap = .75f, SwingGain = 0 });
        beats.Add(new BodyBeat { Action = VehicleDoorAction.PlantFeet, Support = BodySupport.Seat, Lean = -.1f, Hold = .4f, Overlap = 1, SwingGain = 0, Settle = true });
        return beats.ToArray();
    }

    private static void Walk(List<BodyBeat> beats, in DoorScene s, float from, float to, float direction, Func<float, BodyAnchor> surface,
        VehicleDoorAction action, bool ground)
    {
        float distance = MathF.Abs(to - from), stride = s.Height * Stride;
        int steps = Math.Max(1, (int)MathF.Ceiling(distance / stride));
        BodyLimb moving = BodyLimb.LeftFoot;
        bool first = true;
        for (int i = 0; i < steps; i++)
        {
            float x = from + direction * distance * (i + 1) / steps;
            BodyLimb stance = moving == BodyLimb.LeftFoot ? BodyLimb.RightFoot : BodyLimb.LeftFoot;
            beats.Add(new BodyBeat
            {
                Action = action, Support = BodySupport.Feet, Stance = stance, Lean = .06f, Overlap = .88f, Facing = first ? direction : 0, Lead = .03f,
                Moves = [BodyMove.Step(moving, surface(x), .07f)]
            });
            moving = stance;
            first = false;
        }
        float close = to - direction * s.Height * .09f;
        BodyLimb last = moving;
        beats.Add(new BodyBeat
        {
            Action = action, Support = BodySupport.Feet, Stance = last == BodyLimb.LeftFoot ? BodyLimb.RightFoot : BodyLimb.LeftFoot, Lean = .02f, Overlap = 1, Settle = true,
            Moves = [BodyMove.Step(last, surface(close), .04f)]
        });
    }
}
