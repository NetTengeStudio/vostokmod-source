using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.Xna.Framework;
using FarseerPhysics;
using FarseerPhysics.Collision.Shapes;
using FarseerPhysics.Dynamics;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Physics;

internal static class TruckAcceptance
{
    const float Dt=1f/60, G=9.81f, Empty=9600, I0=48000;
    static readonly VehicleDamageState Healthy=new(1,1,1,1,1);
    static void Check(bool b,string msg){if(!b)throw new InvalidOperationException(msg);}
    static Body BodyIn(World w,BodyType type,float kg,float inertia)
    {
        var b=new Body{BodyType=type};w.Add(b,false);
        if(type==BodyType.Dynamic){b.Mass=kg;b.Inertia=inertia;}return b;
    }
    static Vector2 PointVelocity(Vector2 v,float spin,Vector2 arm)=>v+spin*new Vector2(-arm.Y,arm.X);

    // Independent prediction oracle: apply the actual forces to actual bodies,
    // take exactly one World.Step, read velocities back. Keep old contact arms
    // fixed for this velocity Jacobian (do not mix post-step poses into it).
    static object RowOracle()
    {
        var rng=new Random(9872);int samples=0;float worst=0,oldWorst=0,maxSplit=0;
        foreach(string setup in new[]{"common","split","kinematic","ignored_gravity","fixed_rotation"})
        for(int trial=0;trial<20;trial++)
        {
            var w=new World(new Vector2(.31f,-G));
            Body deck=BodyIn(w,setup=="kinematic"?BodyType.Kinematic:BodyType.Dynamic,1300,2600),
                other=BodyIn(w,BodyType.Dynamic,1100,2100);
            deck.GravityScale=.65f;other.GravityScale=.8f;deck.IgnoreGravity=setup=="ignored_gravity";
            deck.FixedRotation=setup=="fixed_rotation";
            // Farseer resets mass data when this flag changes. Restore this synthetic deck before loading it.
            if(deck.FixedRotation)deck.Mass=1300;
            deck.Position=new Vector2(-.3f,-.2f);
            deck.LinearVelocity=new Vector2(.72f,-.15f);deck.AngularVelocity=deck.FixedRotation?0:.19f;
            other.Position=new Vector2(1,-.28f);other.LinearVelocity=new Vector2(-.4f,.12f);
            var bodies=new[]{deck,setup=="split"?other:deck,deck};
            var rows=new WheelContact[3];var points=new Vector2[3];var arms=new Vector2[3];
            for(int i=0;i<3;i++)
            {
                var d=bodies[i];float angle=(float)(.36*rng.NextDouble()-.15);
                var t=new Vector2(MathF.Cos(angle),MathF.Sin(angle));var n=new Vector2(-t.Y,t.X);
                points[i]=new Vector2(-1.3f+i*1.1f,.45f+(float)rng.NextDouble());
                arms[i]=points[i]-d.WorldCenter;
                rows[i]=new WheelContact{Normal=n,Tangent=t,Arm=points[i]-new Vector2(0,1.3f),
                    Load=3500+1000*i,Impulse=25+17*i,ResistanceImpulse=-3-i,
                    SurfaceVelocity=d.GetLinearVelocityFromWorldPoint(points[i])};
            }
            WheelSupportSolver.BuildSupportRows(rows,bodies,points,w.Gravity,Dt);
            if(setup=="split")maxSplit=MathF.Max(maxSplit,MathF.Abs(rows[0].SupportTangentRow.Y));
            for(int i=0;i<3;i++)
            {
                ref var c=ref rows[i];
                if(bodies[i].BodyType==BodyType.Dynamic)
                    bodies[i].ApplyForce(-c.Normal*c.Load-c.Tangent*((c.Impulse+c.ResistanceImpulse)/Dt),points[i]);
            }
            w.Step(Dt);
            for(int i=0;i<3;i++)
            {
                var c=rows[i];var d=bodies[i];var chassisV=new Vector2(1.7f,.06f);const float spin=-.31f;
                var ch=PointVelocity(chassisV,spin,c.Arm);
                float observation=Vector2.Dot(ch-PointVelocity(d.LinearVelocity,d.AngularVelocity,arms[i]),c.Tangent);
                float prediction=WheeledDrive.RelativeTangent(rows,i,chassisV,spin);
                float old=Vector2.Dot(ch-c.SurfaceVelocity,c.Tangent)+(c.Impulse+c.ResistanceImpulse)*c.SurfaceInverseMass;
                worst=MathF.Max(worst,MathF.Abs(observation-prediction));oldWorst=MathF.Max(oldWorst,MathF.Abs(observation-old));
                samples++;
            }
        }
        Check(worst<2e-5f&&maxSplit==0&&oldWorst>.03f,$"support impulses: actual={worst}, diagonal control={oldWorst}, split={maxSplit}");
        return new {seed=9872,samples,scenarios="common,split,kinematic,ignored_gravity,fixed_rotation",
            max_velocity_error_m_s=worst,same_fixture_diagonal_only_counterfactual_error_m_s=oldWorst,
            tolerance_m_s=2e-5,distinct_deck_cross_term=maxSplit};
    }

    static object Drive(in VehicleSpec spec,string kind,float degrees=0,int ticks=240)
    {
        bool moving=kind=="free_deck",bump=kind=="bump",drop=kind=="drop",payload=kind=="payload_settle";
        bool hill=kind.StartsWith("grade_",StringComparison.Ordinal);
        float theta=degrees*MathF.PI/180,deckMass=35000;
        var lane=new Vector2(MathF.Cos(theta),MathF.Sin(theta));var normal=new Vector2(-lane.Y,lane.X);
        var world=new World(new Vector2(0,-G));
        var ground=BodyIn(world,moving?BodyType.Dynamic:BodyType.Static,deckMass,150000);
        void Edge(Vector2 a,Vector2 b)=>ground.CreateFixture(new EdgeShape(a,b){Radius=0},Category.Cat1,Category.All);
        if(bump){Edge(new(150,0),new(-2.2f,0));Edge(new(-2.2f,0),new(-2.8f,.14f));Edge(new(-2.8f,.14f),new(-3.4f,0));Edge(new(-3.4f,0),new(-150,0));}
        else Edge(150*lane,-150*lane);
        if(moving){ground.Mass=deckMass;ground.Inertia=150000;ground.GravityScale=0;ground.LinearVelocity=new(2.4f,0);}
        var b=BodyIn(world,BodyType.Dynamic,Empty,I0);var m=new PlanarMass(Empty,Vector2.Zero,I0);
        if(payload)m.Add(5400,new Vector2(1.7f,.75f));
        Check(m.Resolve(out float kg,out var com,out float inertia),"mass properties");
        b.Mass=kg;b.LocalCenter=com;b.Inertia=inertia;b.Position=normal*(1.45f+(drop?.9f:0));b.Rotation=theta;
        if(bump||kind=="command_reverse")b.LinearVelocity=-3.2f*lane;
        if(moving)b.LinearVelocity=new(-.8f,0);
        var probe=new GroundProbe();TrackedDriveState state=default;state.Reset();
        state.WheeledEmptyMass=Empty;state.WheelContacts=new WheelContact[3];
        if(kind=="command_reverse")state.Gear=1;
        int airborne=0,settled=0,three=0;float maxLoad=0,maxPitch=0,peakSpin=0,maxResidual=0,speedBeforeBrake=0;
        float initialPx=b.Mass*b.LinearVelocity.X+(moving?ground.Mass*ground.LinearVelocity.X:0);
        bool arrested=false;int reverseGearTicks=0;float maxHub=0;var data=new List<float[]>(ticks);
        for(int tick=0;tick<ticks;tick++)
        {
            float throttle=kind switch{"command_reverse"=>-1,"gas_brake"when tick>=60&&tick<235=>1,"grade_climb"when tick>=60=>1,_=>0};
            float brake=throttle==0&&(!bump||tick>55)?1:0;
            WheeledDynamics.Step(b,1,1,false,world,in spec,in Healthy,probe,throttle,brake,Dt,ref state,out var t,true,1);
            var rows=state.WheelContacts;var ln=new float[3];var ft=new float[3];var stroke=new float[3];
            for(int i=0;i<3;i++)
            {
                var c=rows[i];ln[i]=c.Load;ft[i]=(c.Impulse+c.ResistanceImpulse)/Dt;stroke[i]=c.Compression;
                Check(float.IsFinite(ln[i]+ft[i]+c.Compression+c.ShearWork)&&ln[i]>=0,"negative/nonfinite contact");
                Check(MathF.Abs(c.Impulse)<=c.Grip*c.Load*Dt+.03f,"tyre Coulomb impulse bound (excluding separate rolling/plow)");
                if(c.Load>0)maxHub=MathF.Max(maxHub,Vector2.Distance(c.Hub,c.Ground+c.Normal*(.01f*spec.Geometry.WheelRadius)));
            }
            if(kind=="command_reverse")
            {
                float approach=-Vector2.Dot(b.LinearVelocity,lane);
                if(approach<=.08f)arrested=true;
                if(t.Gear<0){Check(arrested,"applied opposite gear before braking");reverseGearTicks++;}
            }
            float prePitch=b.Rotation;
            world.Step(Dt);float speed=-Vector2.Dot(b.LinearVelocity,lane);
            float pitch=MathF.Abs(b.Rotation-theta);maxPitch=MathF.Max(maxPitch,pitch);peakSpin=MathF.Max(peakSpin,MathF.Abs(b.AngularVelocity));
            maxLoad=MathF.Max(maxLoad,t.TotalLoad);if(t.ContactCount==0)airborne++;if(t.ContactCount==3)three++;
            if(tick>=ticks-30&&t.ContactCount==3&&MathF.Abs(b.AngularVelocity)<.005f)settled++;
            if(tick==234)speedBeforeBrake=speed;
            if(moving)maxResidual=MathF.Max(maxResidual,MathF.Abs(b.Mass*b.LinearVelocity.X+ground.Mass*ground.LinearVelocity.X-initialPx));
            float[] row=[tick,tick*Dt,throttle,brake,b.Position.X,b.Position.Y,speed,prePitch,b.Rotation,b.AngularVelocity,t.ContactCount,
                t.EngineRpm,t.Gear,state.EngineTorque,state.ClutchTorque,t.Clutch,ln[0],ln[1],ln[2],ft[0],ft[1],ft[2],
                stroke[0],stroke[1],stroke[2],ground.LinearVelocity.X,ground.LinearVelocity.Y,ground.AngularVelocity,
                rows[0].SlipRatio,rows[1].SlipRatio,rows[2].SlipRatio,rows[0].SlipSpeed,rows[1].SlipSpeed,rows[2].SlipSpeed,
                state.Wheels[0].Speed,state.Wheels[1].Speed,state.Wheels[2].Speed,rows[0].PlowWork,rows[1].PlowWork,rows[2].PlowWork];
            Check(row.All(float.IsFinite),$"{kind} nonfinite at {tick}");data.Add(row);
        }
        float finalSpeed=-Vector2.Dot(b.LinearVelocity,lane);
        if(!moving)Check(maxHub<.0002f&&maxLoad<4.02f*kg*G&&maxPitch<.32f,$"{kind} contact envelope {maxHub}/{maxLoad}/{maxPitch}");
        if(drop)Check(airborne>=8&&settled==30,"drop didn't leave and regain all damped contacts");
        if(bump)Check(peakSpin>.01f&&settled==30,"bump did not excite and settle suspension");
        if(kind.EndsWith("settle"))Check(settled==30&&MathF.Abs(state.WheelContacts.Sum(c=>c.Load)-kg*G)<.003f*kg*G,"static mass not supported");
        if(kind=="gas_brake")Check(speedBeforeBrake>2&&MathF.Abs(finalSpeed)<.035f,"gas/brake response");
        if(hill&&kind=="grade_hold")Check(MathF.Abs(finalSpeed)<.025f&&settled==30,"lost slope holding");
        if(kind=="command_reverse")Check(arrested&&reverseGearTicks>15&&finalSpeed<-.25f,"did not brake then reverse");
        if(kind=="grade_climb")Check(finalSpeed>.1f&&b.Position.Y>1.45f*normal.Y+.15f,$"did not climb: {finalSpeed}/{b.Position.Y}");
        if(moving)Check(three>ticks/2&&maxResidual<2f&&MathF.Abs(ground.LinearVelocity.X-2.4f)>.05f,
            $"unbalanced/fake moving deck: momentum error {maxResidual} kg m/s, final deck {ground.LinearVelocity.X}, contacts {three}");
        return new {name=kind,grade_deg=degrees,ticks,dt_s=Dt,mass_kg=kg,com_local_m=new[]{com.X,com.Y},
            centroidal_inertia_kg_m2=BodyInertia.Centroidal(b.Inertia,b.Mass,b.LocalCenter),
            max_total_load_N=maxLoad,max_pitch_relative_to_grade_rad=maxPitch,max_spin_rad_s=peakSpin,
            max_dry_hub_gap_m=maxHub,airborne_ticks=airborne,all_three_contact_ticks=three,settled_last_30=settled,
            speed_before_brake_m_s=speedBeforeBrake,final_speed_m_s=finalSpeed,
            free_deck_max_abs_momentum_residual_x_kg_m_s=moving?(float?)maxResidual:null,samples=data};
    }
    static void Main(string[] args)
    {
        CultureInfo.CurrentCulture=CultureInfo.InvariantCulture;Check(args.Length==1,"supply JSON output path");
        ConvertUnits.SetDisplayUnitToSimUnitRatio(100);var spec=SnowDrive.Spec();
        var rows=RowOracle();var cases=new List<object>();
        foreach(var x in new[]{("flat_settle",0f,180),("payload_settle",0,180),("drop",0,210),("bump",0,210),
            ("gas_brake",0,365),("command_reverse",0,360),("grade_hold",16.7f,210),("grade_hold",-16.7f,210),("grade_hold",28.3f,210),("grade_hold",-28.3f,210),("free_deck",0,50),("grade_climb",-16.7f,360)})
            cases.Add(Drive(spec,x.Item1,x.Item2,x.Item3));
        var result=new {domain="actual WheeledDynamics.Step(Body) with GroundProbe, then Farseer World.Step exactly once. Synthetic SnowDrive.Spec, dry civil truck, not actual prefab.",
            farseer=typeof(World).Assembly.GetName().Version.ToString(),roll="not a dynamic degree of freedom in 2D",
            columns="zero_based_tick,pre_step_time_s,throttle,brake,post_x_m,post_y_m,post_forward_speed_m_s,pre_pitch_rad,post_pitch_rad,post_spin_rad_s,n_loaded,rpm,gear,engine_torque_Nm,clutch_torque_Nm,clutch,load0_N,load1_N,load2_N,tangential0_N,tangential1_N,tangential2_N,signed_stroke0_m,signed_stroke1_m,signed_stroke2_m,deck_vx_m_s,deck_vy_m_s,deck_spin_rad_s,slip_ratio0,slip_ratio1,slip_ratio2,slip_speed0_m_s,slip_speed1_m_s,slip_speed2_m_s,wheel0_rad_s,wheel1_rad_s,wheel2_rad_s,plow_work0_J,plow_work1_J,plow_work2_J",
            support_oracle=rows,cases};
        File.WriteAllText(args[0],JsonSerializer.Serialize(result));
        Console.WriteLine($"PASS {cases.Count} civil truck integration cases, 300 independent Farseer relative-velocity checks and per-tick force/torque export.");
    }
}
