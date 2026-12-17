"""Orthogonal masks/normal controls and the eight actual C# civilian practical descriptors."""
from spatial import *
def receivers(g,work,out):
    size=(119,77);w,h=size;poly=geom_quad([(-1,1),(1,1),(-1,-1),(1,-1)])
    normalMap=g.tex((.8,.24,.98,1))
    seen={}
    for hand,valid in ((1,1),(-1,1),(1,0)):
        p=dict(Payload=(3/255,.42,valid,hand),FaceN=(0,0,1),Tangent=(0,1,0))
        v=codes(g.read(g.draw(SH,'NormalGeometry',size,dict(NormalTex=normalMap),p,geometry=poly,fmt='f1')))
        need(np.all(v==v[h//2,w//2]) and (v[:,:,3]==3).all() and (v[:,:,2]==107).all(),'normal material roughness/class or triangle seam')
        x,y=v[h//2,w//2,:2].tolist();seen[str((hand,valid))]=[x,y]
        need((x,y)==(128,128) if not valid else ((x-128)*hand>20 and y>150),'mapped world tangent, handedness or neutral default wrong')
    blank=g.tex((0,0,0,0),size=size);rated=g.tex((1/3,2/3,1,0),size=size)
    mixed=g.read(g.draw(SH,'Zone',size,dict(SampleLoTex=blank,SampleHiTex=rated),dict(Uv00=(-1,1),UvDu=(2,0),UvDv=(0,-2),ZoneLbrt=(-.6,-.6,.6,.6)),fmt='f1'))
    a=mixed[h//2,:,3];need(np.allclose(mixed[:,:,:3],32/255) and a[0]==0 and a[w//2]==1 and ((a>0)&(a<1)).sum()>20,'separate ownership feather vs RGB sample counts')
    # The fixture contains verified *synthetic* sockets and the actual emitter records from
    # C4310Practicals. A missing real cabin/mesh is not an entitlement to draw this rig.
    lamps=json.loads((work/'civilian-fixtures/practicals.json').read_text())
    need({f['label'] for f in lamps}=={'dipped','high','pitch','degraded','brake','reverse','cabin','panel'},'compiled C4310 descriptors incomplete')
    receipts={};albedo=g.tex((.72,.72,.72,1),size=size);n=g.tex((128/255,128/255,.42,1/255),size=size);at=polar(g,work,'open')
    for f in lamps:
        R=f['range'];x0,y0=f['position'];l=R*1.04
        world=dict(Uv00=(x0-l,y0+l),UvDu=(2*l,0),UvDv=(0,-2*l))
        values={**world,'LampPosRange':(x0,y0,f['height'],R),'LampPowerSide':(*f['power'],f['side']),'LampAxisCone':(*f['axis'],*f['cone']),'AtlasRow':(2.5/8,1/512,f['radius'],5)}
        reg=g.tex((0,f['side'],0,1),size=size);bad=g.tex((0,1-f['side'],0,1),size=size)
        def render(region):
            return g.read(g.draw(DL,'Light',size,dict(AlbedoTex=albedo,NormalTex=n,RegionTex=region,PolarTex=at),values))
        I=render(reg);p=luma(I);peak=float(p.max());iy,ix=np.indices(p.shape);worldx=(2*(ix+.5)/w-1)*l;worldy=(1-2*(iy+.5)/h)*l
        radius=np.sqrt(worldx**2+worldy**2)
        need(peak>0 and np.isfinite(I).all() and not np.any(p[radius>=R+.003]),'practical radius/positive output')
        need(not render(bad)[:,:,:3].any(),'civilian practical leaks to uncertified opposite receiver')
        if f['cone'][1]>-.999:
            delta=np.array([(worldx*p).sum(),(worldy*p).sum()])/p.sum()
            angle=float(np.dot(delta,f['axis'])/np.linalg.norm(delta));need(angle>.99,'civilian practical axis handedness')
        else: angle=None
        receipts[f['label']]=dict(id=f['id'],side=f['side'],range=R,direction=f['axis'],power=f['power'],positive_footprint_px=int((p>0).sum()),peak_direct_linear_Y=peak,dot_centroid_axis=angle,opposite_side_peak=0)
    need(receipts['dipped']['peak_direct_linear_Y']>4*receipts['degraded']['peak_direct_linear_Y'],'terminal voltage did not reach actual lighting')
    return dict(normal_XY_codes=seen,zone_mixed_material_codes=codes(mixed)[h//2,w//2,:].tolist(),civilian_emitters=receipts,scope='actual compiled descriptors; confirmed synthetic sockets, no game vehicle asset')
