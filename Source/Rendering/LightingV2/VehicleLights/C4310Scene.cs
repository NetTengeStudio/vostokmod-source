#if CLIENT
using System;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;
using Vostok.Vehicles;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Physics;
using Vostok.Weather;

namespace Vostok.Rendering.LightingV2
{
    internal enum C4310Block { None, InvalidFrame, MissingGeometry, StalePose, MovingHatch, InvalidFace, AmbiguousOverlap, Capacity, DuplicateEntity, Disposed }
    internal struct C4310Coverage
    {
        internal C4310Block Block;
        internal C4310ProfileStatus Profile;
        internal int Trucks, Offscreen, MissingGeometry, StalePose, MovingHatch, NativePorts, MissingPorts,
            MissingDrive, MissingElectrical, MissingToggle, InvalidFaces, CapacityRefused, InvalidPose, DuplicateIds,
            OutsideDomain, NotContributing, WrongSide, BudgetCulled, HistoricalEmitted, VerifiedEmitted, WorkSignals;
        internal readonly int Skipped => MissingGeometry + StalePose + MovingHatch + NativePorts + MissingPorts +
            InvalidFaces + CapacityRefused + InvalidPose + DuplicateIds + OutsideDomain + WrongSide + NotContributing + BudgetCulled;
    }
    internal readonly record struct C4310Observation(object Entity, ushort Id, C4310DrawPose Pose, C4310Block Block,
        int NativePorts, bool AllowEmission, C4310Inputs Inputs);
    internal readonly record struct C4310Domain(Vector2 Lo, Vector2 Hi, Vector4 Zone)
    {
        internal static bool TryView(in LightView v,out C4310Domain domain)
        {
            domain=default;
            if (v.Width <= 0 || v.Height<=0 || v.Grid==null || !double.IsFinite(v.Seconds) || !float.IsFinite(v.DeltaSeconds) ||
                !double.IsFinite(v.OriginX) || !double.IsFinite(v.OriginY) || !float.IsFinite(v.ZoneLbrt.X+v.ZoneLbrt.Y+v.ZoneLbrt.Z+v.ZoneLbrt.W) ||
                v.ZoneLbrt.X>=v.ZoneLbrt.Z || v.ZoneLbrt.Y>=v.ZoneLbrt.W || !float.IsFinite(v.UvDu.X*v.UvDv.Y-v.UvDu.Y*v.UvDv.X) ||
                MathF.Abs(v.UvDu.X*v.UvDv.Y-v.UvDu.Y*v.UvDv.X)<1e-8f) return false;
            Vector2 a=v.Uv00,b=a+v.UvDu,c=a+v.UvDv,d=b+v.UvDv;
            var lo=Vector2.Min(Vector2.Min(a,b),Vector2.Min(c,d)); var hi=Vector2.Max(Vector2.Max(a,b),Vector2.Max(c,d));
            if (!C4310DrawPose.Finite(lo) || !C4310DrawPose.Finite(hi)) return false;
            domain=new(Vector2.Max(lo,new(v.ZoneLbrt.X,v.ZoneLbrt.Y)),Vector2.Min(hi,new(v.ZoneLbrt.Z,v.ZoneLbrt.W)),v.ZoneLbrt);
            return true;
        }
        internal bool Near(Vector2 p,float r)=>Lo.X<=Hi.X && Lo.Y<=Hi.Y && p.X+r>=Lo.X && p.Y+r>=Lo.Y && p.X-r<=Hi.X && p.Y-r<=Hi.Y;
        internal bool Covers(in LightEmitter e) => Near(e.Position,e.Range) && e.Position.X-e.Range>=Zone.X &&
            e.Position.Y-e.Range>=Zone.Y && e.Position.X+e.Range<=Zone.Z && e.Position.Y+e.Range<=Zone.W;
    }
    internal interface IC4310Scene
    {
        int Read(in LightView view,in C4310Domain domain,C4310PortProfile profile, Span<C4310Observation> output, ref C4310Coverage counts);
    }
    internal sealed class C4310GameScene : IC4310Scene
    {
        private readonly C4310BoundHealth boundHealth=new();
        private static readonly Identifier TruckId = "bovc4310".ToIdentifier();
        public int Read(in LightView view,in C4310Domain domain,C4310PortProfile profile, Span<C4310Observation> output,ref C4310Coverage counts)
        {
            int n=0; var items=Item.ItemList;
            for(int i=0;i<items.Count;i++)
            {
                var item=items[i];
                if (item?.Prefab?.Identifier != TruckId || item.Removed || item.ParentInventory!=null) continue;
                var truck=item.GetComponent<VostokVehicleComponent>();
                bool typed=truck?.Spec.Geometry is { Name:"c4310", VehiclePrefab:"bovc4310" } && truck.Spec.Wheeled!=null;
                bool prepared=VehicleMeshRenderer.TryReadC4310Frame(item,truck,out var yaw,out string activeMesh,out float radius);
                Vector2 centre; float pitch=0;
                if (item.body is { } body) {
                    // Prepared rendering already called this on the actual Farseer presentation body. Do NOT interpolate twice.
                    if (!prepared) body.UpdateDrawPosition();
                    centre=body.DrawPosition; pitch=body.DrawRotation;
                } else centre=item.DrawPosition;
                bool poseOK=C4310DrawPose.TryMake(centre,WeatherService.UnitsPerMetre,view.OriginX,view.OriginY,item.Scale,pitch,
                                                  prepared ? yaw : Matrix.Identity,out var pose);
                // Native reach is broad-phase rejection only. Never rasterise a radius or hull rectangle as the cab.
                // Include occluders outside the screen reached by an emitter. Without a trusted bound, don't guess it is distant.
                float reach=radius*item.Scale/WeatherService.UnitsPerMetre;
                if(typed && poseOK && float.IsFinite(reach) && reach>0 && !domain.Near(pose.Centre,reach+C4310PortProfile.MaxRange))
                { counts.Offscreen++; continue; }
                counts.Trucks++;
                if(n>=output.Length) { counts.CapacityRefused++; counts.Block=C4310Block.Capacity; return -1; }
                C4310Block block=C4310Block.None;
                if(!typed || profile.Status!=C4310ProfileStatus.Pinned) block=C4310Block.MissingGeometry;
                else if(!poseOK || !prepared || item.body?.FarseerBody==null) block=C4310Block.StalePose;
                else if(!profile.Accepts(item.Prefab.FilePath?.FullPath,truck.Spec.Geometry.PrefabFile,activeMesh,
                                         truck.Spec.Geometry.NominalScale,yaw)) block=C4310Block.MissingGeometry;
                // The authored optical cross-section is CLOSED. A moving or unobserved leaf requires an authored moving
                // profile, not a stale wall or an open rectangle. Fallback does not move/close the actual door.
                else if(!Closed(truck)) block=C4310Block.MovingHatch;
                bool alive=block==C4310Block.None && item.Condition>0 && !item.InWater;
                var inputs=default(C4310Inputs); int native=0;
                if(alive) { native=NativePorts(item,profile); inputs=ReadInputs(item,truck,profile,ref counts); }
                output[n++]=new(item,item.ID,pose,block,native,alive,inputs);
            }
            return n;
        }
        private static bool Closed(VostokVehicleComponent truck)
        {
            if(truck.Interaction.Hatches is not { } doors) return false;
            for(int i=0;i<C4310Leaf.Count;i++) if(doors.Opening(i)!=0f) return false;
            return true;
        }
        private static bool HasNative(Item owner)
        {
            // Ownership is declared by a LightComponent, not a bright pixel/active flag/current native budget.
            var components=owner.Components;
            for(int i=0;i<components.Count;i++) if(components[i] is LightComponent) return true;
            return false;
        }
        internal static int NativePorts(Item item,C4310PortProfile profile)
        {
            if(HasNative(item)) return profile.Present;
            int veto=0;
            foreach(var linked in item.linkedTo) if(linked is Item { Removed:false } child && HasNative(child)) {
                if(child.Prefab==null)return profile.Present;
                int matched=0;
                foreach(var m in profile.Mounts) if(!m.NativeOwnerTag.IsEmpty && child.HasTag(m.NativeOwnerTag)) matched |= 1<<(int)m.Port;
                if(matched==0) return profile.Present; // unclassified native linked fixture: decline all supplemental ports on this truck
                veto|=matched;
            }
            return veto;
        }
        internal static bool ReadSwitch(Item truck,C4310Switch mode,Identifier tag,ref C4310Coverage counts)
        {
            if(mode != C4310Switch.Toggle) return mode==C4310Switch.On;
            Controller found=null;
            foreach(var link in truck.linkedTo) if(link is Item {Removed:false} item && item.Prefab!=null && item.HasTag(tag)) {
                var components=item.Components; int prior=0;
                for(int i=0;i<components.Count;i++) if(components[i] is Controller { IsToggle:true } toggle) {
                    if(found!=null) { counts.MissingToggle++; return false; } found=toggle; prior++;
                }
                if(prior!=1 || !(item.Condition>0)) { counts.MissingToggle++; return false; }
            }
            if(found==null) counts.MissingToggle++;
            return found?.State==true;
        }
        private C4310Inputs ReadInputs(Item item,VostokVehicleComponent truck,C4310PortProfile p,ref C4310Coverage counts)
        {
            bool mp=GameMain.NetworkMember!=null;
            var key=VehicleIgnitionChannel.Presentation(item,truck.Ignition);
            // Presentation may preview a local starter press. Only the acknowledged ignition can light a replicated chassis.
            if(mp && key==VehicleIgnitionState.Starting && truck.Ignition.State!=VehicleIgnitionState.Starting) key=VehicleIgnitionState.Off;
            bool drive,brake,reverse; float load,health;
            if(mp) {
                drive=VehiclePresentationChannel.TryGet(item.ID,out var r); load=r.EngineLoad; brake=r.Brake; reverse=r.Gear<0;
                if(!boundHealth.TryRead(item,out health)) { counts.MissingElectrical++; health=float.NaN; }
            } else {
                drive=Plugin.TryGetVehicleTelemetry(item.ID,out var l); load=l.EngineLoad; brake=l.Brake>.5f; reverse=l.Gear<0;
                if(Plugin.TryGetVehicleModules(item.ID,out var modules)) health=modules.Health(VehicleModuleId.Electrical);
                else {counts.MissingElectrical++;health=float.NaN;}
            }
            drive &= float.IsFinite(load);
            if(!drive) counts.MissingDrive++;
            bool occupied=VostokVehicleRiderComponent.Occupant(item,0)!=null || VostokVehicleRiderComponent.Occupant(item,1)!=null;
            return new(key switch { VehicleIgnitionState.Starting=>C4310Key.Crank,VehicleIgnitionState.Running=>C4310Key.Run,_=>C4310Key.Off },
                health,drive,load,brake,reverse,occupied,ReadSwitch(item,p.High,p.HighToggle,ref counts),ReadSwitch(item,p.Beacon,p.BeaconToggle,ref counts));
        }
    }
}

namespace Vostok.Vehicles
{
    // Read-only, civilian-only view of the existing DrawMap-prefix picture. No hooks, queues, load calls, graphics draws,
    // physics writes or new native lights. Stale/partial/evicted picture generations are NOT alignment evidence.
    internal static partial class VehicleMeshRenderer
    {
        internal static bool TryReadC4310Frame(Item owner,VostokVehicleComponent truck,out Matrix drawYaw,out string mesh,out float bound)
        {
            drawYaw=Matrix.Identity; mesh=null; bound=0;
            if(truck?.Spec.Geometry is not {Name:"c4310",VehiclePrefab:"bovc4310"} g || truck.Spec.Wheeled==null) return false;
            bound=GetBaseReach(g);
            if(!Frames.TryGet(owner,out Frame f) || !ReferenceEquals(f.Owner,owner) || !ReferenceEquals(f.Geometry,g) || f.Tracked!=truck ||
                !f.Ready || f.Wrecked || f.Visual is not { Removed:false } || f.Target is not { IsDisposed:false,IsContentLost:false } ||
                f.LastRenderedFrame!=frameClock || f.RenderedSignature!=f.Signature) return false;
            mesh=g.MeshFile;
            if(VehicleClientSettings.MeshQuality<2) {
                if(!LodPaths.TryGetValue(g,out string lod)) return false;
                mesh=lod??mesh;
            }
            // Start from the stock +/-X/Z socket handedness; compensate SIM yaw by the same DRAW yaw
            // used by this completed vehicle picture. No second application of item.Dir or submarine.DrawPosition.
            Vector3 x=VehiclePoseSockets.Transform(owner,Vector3.UnitX,false);
            Matrix actual=Orientation(owner,truck,null);
            float difference=f.Visual.MeshMotion.TruckHeading(true,truck.Steering.Heading)-truck.Steering.Heading;
            x=Vector3.TransformNormal(x,Matrix.CreateRotationY(MathHelper.WrapAngle(difference)));
            if(!LightingV2Finite(x) || !float.IsFinite(actual.M11+actual.M13+actual.M31+actual.M33) ||
                MathF.Abs(actual.M11-x.X)>2e-5f || MathF.Abs(actual.M13-x.Z)>2e-5f) return false;
            drawYaw=actual; return true;
        }
        private static bool LightingV2Finite(Vector3 v)=>float.IsFinite(v.X)&&float.IsFinite(v.Y)&&float.IsFinite(v.Z);
    }
}
#endif
