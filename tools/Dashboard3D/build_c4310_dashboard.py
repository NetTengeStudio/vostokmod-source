"""Blender 5.2 --background --factory-startup --python-exit-code 1 --python tools/Dashboard3D/build_c4310_dashboard.py
First run -- --cabin for the separate closed cabin scene. Use -- --final for the panel.
Options after -- : --finish (relief only), --probe, --reuse (same geometry, rerender cached bakes), --cpu, --final.
Blueprint coordinates are native plate pixels, Y down. Mesh coordinates use up-positive
Y and forward Z. The rig rotates +90 about X into Blender Z-up. Export applies
(x,z,-y) to Blender space. Distances in BOV3 are metres, angles clockwise on glass.
"""
from pathlib import Path
from math import sin, cos, pi, radians, atan2, hypot, sqrt
from collections import defaultdict
import sys, struct, time
import bpy, bmesh, numpy as np
from mathutils import Vector, Matrix, geometry

ROOT = Path(__file__).resolve().parents[2]
CONTENT = ROOT / 'Content/Vehicles'
OUT = CONTENT / 'UI/Truck/Dashboard3D'
REVIEW = Path('D:/_AgentArtifacts/runs/dashboard3d_review')
for p in (OUT, REVIEW):
    p.mkdir(parents=True, exist_ok=True)
BP = dict(
    size=(1280,496), frame=(1274,490,36), plate=(1196,406,29),
    screws=[(88,25,-.22),(1192,25,.58),(88,471,.45),(1192,471,-.3)],
    # x, y, outer radius, native UV radius
    dials=dict(speed=(540,182,95,80), rpm=(736,182,95,80),
               receiver=(166,328,95,80), brakes=(1101,328,95,80),
               oil=(351,251,56,47), fuel=(449,344,56,47),
               amps=(819,344,56,47), coolant=(920,251,56,47)),
    # name, dial, offset down, length, preview degrees
    hands=[('speed','speed',0,70,236), ('rpm','rpm',0,70,252),
           ('receiver','receiver',0,66,317), ('primary','brakes',-9,65,288),
           ('secondary','brakes',9,65,86), ('oil','oil',24,45.4,263),
           ('fuel','fuel',24,45.4,281), ('amps','amps',24,45.4,275),
           ('coolant','coolant',24,45.4,268)],
    lamp_sets=[(197,121),(941,121)], pitch=40,
    controls=dict(heater=(587,369,29),lights=(718,369,29),parking=(325,365,31),
                  key=(941,365,27),door=(157,121,18),winch=(901,121,18),horn=(267,217,21)),
    travel=5, throw=47, bed=-9, glass=5, pivot=10, bore=10.4,
)
ARGS = sys.argv[sys.argv.index('--')+1:] if '--' in sys.argv else []
B = bpy.context
bpy.ops.wm.read_factory_settings(use_empty=True)
S = B.scene
S.render.engine = 'CYCLES'
S.cycles.samples = 4
S.cycles.seed = 4310
S.cycles.max_bounces = 4
S.cycles.use_denoising = True
S.render.image_settings.file_format = 'PNG'
S.render.resolution_percentage = 100
S.view_settings.view_transform = 'AgX'
S.view_settings.look = 'AgX - Medium High Contrast'
S.world = bpy.data.worlds.new('Cab')
S.render.bake.margin = 3
if '--cpu' not in ARGS:
    pref = B.preferences.addons['cycles'].preferences
    pref.compute_device_type = 'CUDA'
    pref.refresh_devices()
    for dev in pref.devices:
        dev.use = dev.type == 'CUDA'
    if any(d.use for d in pref.devices):
        S.cycles.device = 'GPU'
        print('CUDA', [d.name for d in pref.devices if d.use], flush=True)

def cabin_probes():
    # Closed cab, no transparent window polys. Probe sits just above the wheel column.
    # Truck +X faces aft, +Y up, +Z driver side. Blender camera faces aft (+X).
    src=CONTENT/'Items/Authored/c4310'
    with (src/'model.bovmesh').open('rb') as f:
        assert struct.unpack('<iii',f.read(12))[:2]==(0x334f5642,1)
        for part in range(3):
            name=f.read(struct.unpack('<i',f.read(4))[0]).decode()
            _,_,x,y,z,_,count=struct.unpack('<ii4fi',f.read(28))
            a=np.frombuffer(f.read(count*36),'<f4').reshape(-1,9)
            # BOV3 bind vertices already include the hinge offset.
            xyz=a[:,[0,2,1]].copy()
            xyz[:,1]*=-1
            me=bpy.data.meshes.new(name)
            me.from_pydata(xyz.tolist(),[],np.arange(count).reshape(-1,3).tolist())
            uv=me.uv_layers.new()
            uv.data.foreach_set('uv',np.stack([a[:,6],1-a[:,7]],axis=1).ravel())
            obj=bpy.data.objects.new(name,me)
            S.collection.objects.link(obj)
            m=bpy.data.materials.new(name)
            me.materials.append(m)
            nt=m.node_tree
            tex=nt.nodes.new('ShaderNodeTexImage')
            tex.image=bpy.data.images.load(str(src/'trucks_c4310__d.png'),check_existing=True)
            bs=nt.nodes.get('Principled BSDF')
            nt.links.new(tex.outputs['Color'],bs.inputs['Base Color'])
            bs.inputs['Roughness'].default_value=.68
    cd=bpy.data.cameras.new('Panel probe')
    cd.type='PANO'
    cd.panorama_type='EQUIRECTANGULAR'
    cd.clip_start=.003
    cam=bpy.data.objects.new('Panel probe',cd)
    S.collection.objects.link(cam)
    cam.location=(-3.265,-.49,1.575)
    cam.rotation_euler=Vector((1,0,0)).to_track_quat('-Z','Y').to_euler()
    S.camera=cam
    def lamp(pos,at,size,color):
        ld=bpy.data.lights.new('Cabin lamp','AREA')
        obj=bpy.data.objects.new('Cabin lamp',ld)
        S.collection.objects.link(obj)
        obj.location=pos
        obj.rotation_euler=(Vector(at)-Vector(pos)).to_track_quat('-Z','Y').to_euler()
        ld.shape='DISK'
        ld.color=color
        ld.size=size
        return ld
    dome=lamp((-2.54,.02,2.025),(-2.87,-.59,1.38),.25,(1,.51,.19))
    dash=lamp((-3.25,-.46,1.51),(-2.75,-.56,1.49),.46,(1,.4,.11))
    daylight=lamp((-3.4,-1.34,2),(-2.5,-.4,1.39),1.2,(.65,.83,1))
    S.cycles.samples=12
    S.render.resolution_x,S.render.resolution_y=1024,512
    S.render.image_settings.file_format='OPEN_EXR'
    S.render.image_settings.color_depth='16'
    bg=S.world.node_tree.nodes.get('Background')
    # Local lighting for the reflection bake only. Bright snow at the horizon
    # falls away to a deep blue zenith visible in the small rear windows.
    nt=S.world.node_tree
    z=nt.nodes.new('ShaderNodeSeparateXYZ')
    nt.links.new(nt.nodes.new('ShaderNodeTexCoord').outputs['Generated'],z.inputs[0])
    remap=nt.nodes.new('ShaderNodeMapRange')
    remap.inputs['From Min'].default_value=-.12
    remap.inputs['From Max'].default_value=.48
    nt.links.new(z.outputs['Z'],remap.inputs[0])
    ramp=nt.nodes.new('ShaderNodeValToRGB')
    ramp.color_ramp.interpolation='EASE'
    for pos in (.27,.41,.69): ramp.color_ramp.elements.new(pos)
    nt.links.new(remap.outputs[0],ramp.inputs[0])
    nt.links.new(ramp.outputs[0],bg.inputs[0])
    for day in (True,False):
        colors=[(.38,.57,.84),(.97,.933,.87),(.52,.77,.99),(.165,.32,.61),(.06,.13,.31)] if day else [
                 (.05,.12,.27),(.32,.54,.91),(.14,.28,.59),(.032,.077,.24),(.009,.025,.085)]
        for band,color in zip(ramp.color_ramp.elements,colors): band.color=(*color,1)
        bg.inputs[1].default_value=9.4 if day else 1.05
        daylight.energy=135 if day else 9
        dome.energy=1.5 if day else 6
        dash.energy=0 if day else 3.2
        S.render.filepath=str(REVIEW/('CabDay.exr' if day else 'CabNight.exr'))
        bpy.ops.render.render(write_still=True)

def encode_map(name,rgb,output=OUT):
    h,w,_=rgb.shape
    image=bpy.data.images.new(name,w,h,alpha=False)
    image.colorspace_settings.name='Non-Color'
    data=np.ones((h,w,4),np.float32)
    data[:,:,:3]=np.clip(rgb[::-1],0,1)
    image.pixels.foreach_set(data.ravel())
    image.file_format='PNG'
    image.filepath_raw=str(output/(name+'.png'))
    image.save()

def pack_cabin():
    # Adjacent day and night probes. Second row is prefiltered in linear light.
    maps=[]
    for name in ('CabDay','CabNight'):
        image=bpy.data.images.load(str(REVIEW/(name+'.exr')))
        pixels=np.empty((512,1024,4),np.float32)
        image.pixels.foreach_get(pixels.ravel())
        rgb=pixels[::-1,:,:3].clip(0,12)
        soft=rgb.copy()
        for radius in (13,9,7,5):
            for axis in (1,0):
                width=soft.shape[axis]
                span=np.arange(-radius-1,width+radius)
                padded=np.take(soft,span,axis=axis,mode='wrap' if axis==1 else 'clip')
                acc=padded.cumsum(axis)
                soft=(np.take(acc,span[:width]+3*radius+2,axis)-np.take(acc,np.arange(width),axis))/(2*radius+1)
        maps.append(np.vstack([rgb,soft]))
    encode_map('cabin',np.sqrt(np.hstack(maps)/12))

if '--cabin' in ARGS:
    if '--reuse' not in ARGS: cabin_probes()
    pack_cabin()
    sys.exit(0)

def rolled_finish():
    # Bind-space enamel height field, x,y in blueprint mm. Independent of UV seams.
    # RG are slopes, B encodes worn-through chips, fine scuffs and intact paint.
    rng=np.random.default_rng(4310)
    h,w=1024,2048
    Y,X=np.mgrid[:h,:w].astype(np.float32)
    X=(X+.5)*.625
    Y=(Y+.5)*.625-72
    def noise(scale,sy=None):
        def basis(q):
            q=q-q.min()+.17
            k=q.astype(np.int32)
            f=q-k.astype(np.float32)
            return k,f*f*(3-2*f)
        i,u=basis(X/scale)
        j,v=basis(Y/(sy or scale))
        seed=rng.standard_normal((j.max()+2,i.max()+2),dtype=np.float32)
        return (seed[j,i]*(1-u)+seed[j,i+1]*u)*(1-v)+(seed[j+1,i]*(1-u)+seed[j+1,i+1]*u)*v
    def rect_distance(x,y,hw,hh,r):
        a,b=abs(X-x)-hw+r,abs(Y-y)-hh+r
        return np.hypot(a.clip(0),b.clip(0))+np.minimum(np.maximum(a,b),0)-r
    edges=np.full_like(X,500)
    for hw,hh,r in ((633,241,40),(603,212,31),(590,198,26)):
        edges=np.minimum(edges,abs(rect_distance(640,248,hw,hh,r)))
    contact=np.zeros_like(X)
    for x,y,r in list(BP['controls'].values())+[(x,y,15) for x,y,_ in BP['screws']]:
        d=np.hypot(X-x,Y-y)-r
        edges=np.minimum(edges,abs(d))
        contact+=np.exp(-abs(d)*.058)
    for x,y,r,u in BP['dials'].values():
        d=np.hypot(X-x,Y-y)
        edges=np.minimum(edges,np.minimum(abs(d-r+2),abs(d-u)))
    for x,y in BP['lamp_sets']:
        edges=np.minimum(edges,abs(rect_distance(x+80,y,154,29,6)))
    fine=rng.standard_normal((h,w),dtype=np.float32)
    peel=noise(1.33)
    fine_cast=noise(3.1)
    mottled=noise(14,9)*.53+noise(37)*.5+noise(83,49)*.32
    # Tool nicks tend to come in small groups along the rolled lips and high touch areas.
    scratches=np.zeros_like(X)
    sites=[(x,y) for x,y,r in BP['controls'].values()]+[(x,y) for x,y,_ in BP['screws']]
    for group in range(98):
        x,y=sites[group%len(sites)] if group<42 else (rng.uniform(14,1266),rng.uniform(5,490))
        x+=rng.normal(0,21)
        y+=rng.normal(0,19)
        a=rng.uniform(-1.3,1.3)
        for k in range(rng.integers(1,6)):
            s=x+rng.normal(0,6)
            t=y+rng.normal(0,6)
            b=a+rng.normal(0,.14)
            length=rng.uniform(3,25)
            span=int((length+4)/.625)+2
            i,j=round(s/.625),round((t+72)/.625)
            if not (0<i<w and 0<j<h): continue
            sl=np.s_[max(j-span,0):j+span,max(i-span,0):i+span]
            px,py=X[sl]-s,Y[sl]-t
            dx,dy=px*cos(b)+py*sin(b),py*cos(b)-px*sin(b)
            cut=1-abs(dy+.004*dx*dx)/rng.uniform(.42,1.15)-(dx/length)**2
            scratches[sl]=np.maximum(scratches[sl],cut*rng.uniform(.36,1.45))
    rolled=np.exp(-edges*.27)
    chip_field=.46*fine_cast+.34*peel+.22*fine+.91*mottled+1.57*rolled+.7*contact
    chip=np.clip((chip_field-2.29)*2.65,0,1)
    chip=np.maximum(chip,np.clip(scratches*1.35+.09*fine,0,1)*(scratches>.06))
    height=peel*.064+fine*.036+fine_cast*.072+.145*noise(7)+.15*noise(17)-.18*chip-.085*scratches
    dy,dx=np.gradient(height,.625)
    layer=np.clip(.24+.076*mottled+.018*fine+.03*fine_cast+.05*contact,.03,.48)
    mask=layer*(1-chip)+chip
    print('Finish chipped fraction',float((mask>.59).mean()),flush=True)
    encode_map('finish',np.stack([.5-dx*1.18,.5+dy*1.18,mask],axis=-1))

if '--finish' in ARGS:
    rolled_finish()
    sys.exit(0)

def empty(name, parent=None, loc=(0,0,0)):
    o = bpy.data.objects.new(name, None)
    S.collection.objects.link(o)
    o.parent, o.location, o.empty_display_size = parent, loc, 2
    return o

root = empty('K4310')
root.rotation_euler.x = pi/2
root.scale = (.01,)*3
nodes, pieces, pivots, kinds = {}, defaultdict(list), {}, {}
def xy(x,y,z=0):
    return Vector((x-640,248-y,z))

def group(idx, name, x=640,y=248,z=0):
    assert idx not in nodes
    pivots[idx] = xy(x,y,z)
    nodes[idx] = empty(name, root, pivots[idx])
    return idx

fixed = group(0,'Casting')
glass = group(40,'Crystals')
# linear reflectance, roughness, metalness, wear affinity
palette = {
    'case': ((.059,.075,.088),.41,.28,.84), 'plate': ((.057,.069,.081),.53,.2,.39),
    'rim': ((.038,.047,.052),.31,.53,.73), 'lip': ((.235,.218,.173),.285,.73,.60),
    'rubber': ((.008,.009,.009),.74,.01,.04), 'well': ((.009,.011,.012),.56,.36,.33),
    'steel': ((.23,.25,.26),.315,.76,.56), 'screw': ((.34,.265,.165),.34,.76,.75),
    'resin': ((.022,.025,.024),.285,.04,.11), 'red': ((.31,.026,.009),.33,.06,.12),
    'ivory': ((.88,.75,.49),.42,.09,.04), 'hand': ((.91,.777,.49),.43,.07,.0),
}
mats = {}
def material(name, color=(.1,.1,.1), rough=.5, metal=0):
    m = bpy.data.materials.new(name)
    bs = m.node_tree.nodes.get('Principled BSDF')
    for k,v in [('Base Color',(*color,1)),('Roughness',rough),('Metallic',metal)]:
        bs.inputs[k].default_value = v
    mats[name] = m
    return m

for k,(c,r,m,w) in palette.items():
    material(k,c,r,m)
material('crystal')
material('print')
for i in range(15):
    material('lamp%02d'%i)

def mesh(idx, role, mat, verts, faces):
    data = bpy.data.meshes.new(role)
    data.from_pydata([Vector(v)-pivots[idx] for v in verts],[],faces)
    data.materials.append(mats[mat])
    bm = bmesh.new()
    bm.from_mesh(data)
    bmesh.ops.recalc_face_normals(bm,faces=list(bm.faces))
    if bm.calc_volume(signed=True)<0:
        bmesh.ops.reverse_faces(bm,faces=list(bm.faces))
    for f in bm.faces:
        f.smooth = True
    for e in bm.edges:
        e.smooth = e.calc_face_angle(0)<radians(47)
    bm.to_mesh(data)
    bm.free()
    data.update()
    o = bpy.data.objects.new(role,data)
    S.collection.objects.link(o)
    o.parent = nodes[idx]
    pieces[idx].append(o)
    kinds[o] = mat
    return o

def circle(r,n=64,teeth=0):
    return [((r+(teeth if i%2 else 0))*cos(2*pi*i/n),
             (r+(teeth if i%2 else 0))*sin(2*pi*i/n)) for i in range(n)]

def rounded(w,h,r,n=7):
    points=[]
    for i,(sx,sy) in enumerate(((1,1),(-1,1),(-1,-1),(1,-1))):
        for j in range(n+1):
            a = pi/2*(i+j/n)
            points.append((sx*(w/2-r)+cos(a)*r,sy*(h/2-r)+sin(a)*r))
    return points

def sweep(idx,role,mat,x,y,sections,closed=False,rotation=None,depth=0):
    verts,faces=[],[]
    n=len(sections[0][0])
    for ring,z in sections:
        assert len(ring)==n
        for a,b in ring:
            v = Vector((a,b,z))
            verts.append(xy(x,y,depth)+(rotation @ v if rotation else v))
    for i in range(len(sections) if closed else len(sections)-1):
        a,b=i*n,((i+1)%len(sections))*n
        for j in range(n):
            k=(j+1)%n
            faces.append((a+j,a+k,b+k,b+j))
    if not closed:
        faces.extend([tuple(reversed(range(n))),tuple(range(len(verts)-n,len(verts)))])
    return mesh(idx,role,mat,verts,faces)

def lathe(idx,role,m,x,y,rz,n=64,loop=False,teeth=0,**kw):
    return sweep(idx,role,m,x,y,[(circle(r,n,teeth),z) for r,z in rz],loop,**kw)

def rect(idx,role,m,x,y,w,h,r,profile,loop=False,**kw):
    return sweep(idx,role,m,x,y,[(rounded(w-2*t,h-2*t,r-t),z) for t,z in profile],loop,**kw)

def sheet(idx,name,m,x,y,outer,cutouts,back,front):
    # Closed plate with genuine through-bores. Keep all boundary edges paired.
    contours = [[Vector(pt) for pt in outer]]
    for dx,dy,ring in cutouts:
        contours.append([Vector((dx+a,-dy+b)) for a,b in reversed(ring)])
    cap = geometry.tessellate_polygon(contours)
    ps = [q for ring in contours for q in ring]
    n = len(ps)
    verts = [xy(x,y,z)+Vector((a,b,0)) for z in (back,front) for a,b in ps]
    faces = [tuple(reversed(f)) for f in cap]+[tuple(i+n for i in f) for f in cap]
    a=0
    for ring in contours:
        for i in range(len(ring)):
            j=(i+1)%len(ring)
            faces.append((a+i,a+j,a+n+j,a+n+i))
        a+=len(ring)
    return mesh(idx,name,m,verts,faces)

def cabinet():
    rect(0,'Back shell','case',640,248,*BP['frame'],[(10,-37),(3,-34),(0,-28),(0,-19),(3,-16)])
    rect(0,'Rolled casting','case',640,248,1274,490,44,
         [(0,-19),(0,10),(1,15),(4,19),(10,22),(15,23),(33,23),(38,21),(41,17),(42,10),(42,-18)],True)
    rect(0,'Pressed reveal','rim',640,248,1196,412,31,[(0,-14),(0,13),(2,16),(5,17),(8,15),(10,9),(10,-12)],True)
    rect(0,'Polished seam','steel',640,248,1202,418,34,[(0,14),(0,16),(.85,17.4),(2.3,18.3),(4.5,18.4),(5.5,17.6),(6,15)],True)
    rect(0,'Rubber cord','rubber',640,248,1178,394,23,[(0,-11),(0,8),(2,9),(5,7),(7,0),(7,-11)],True)
    holes = [(x-640,y-248,circle(r-3)) for x,y,r,u in BP['dials'].values()]
    holes += [(x-640,y-248,circle(r-3)) for k,(x,y,r) in BP['controls'].items() if k not in ('door','winch')]
    for x,y in BP['lamp_sets']:
        holes.append((x+80-640,y-248,rounded(300,47,5)))
    sheet(0,'Perforated fascia','plate',640,248,rounded(*BP['plate']),holes,-12,0)
    for x,y,ang in BP['screws']:
        lathe(0,'Counterbore','rim',x,y,[(16,22),(16,23),(14,24.5),(12.8,24),(12.8,21)],48,True)
        lathe(0,'Slot floor','well',x,y,[(12.6,22),(12.6,23.8)],48)
        for side in (-1,1):
            def half(r):
                a=1.35/r
                return [(r*cos(t),side*r*sin(t)) for t in np.linspace(a,pi-a,24)]
            sweep(0,'Slotted screw','screw',x,y,[(half(12.4),23.8),(half(12.4),25.1),
                  (half(11.6),26.2),(half(9),26.85)],rotation=Matrix.Rotation(ang,3,'Z'))

def instruments():
    for i,(name,(x,y,r,u)) in enumerate(BP['dials'].items()):
        big=r>60
        b=1 if big else .69
        lathe(0,'Packing','rubber',x,y,[(r+1,-2),(r+1,1),(r-.6,3),(r-4,2),(r-4,-2)],loop=True)
        lathe(0,'Drawn well','well',x,y,[(r-4,-12),(r-4,4),(u+1,5),(u,-9),(u+1,-12)],loop=True)
        lathe(0,'Rolled bezel','rim',x,y,[(r-1,1),(r-1,7*b),(r-2,11*b),(r-4,13*b),
            (r-6,13*b),(u+1,9*b),(u,6),(u,4),(u+3,1)],loop=True)
        lathe(0,'Bead','steel',x,y,[(r-1.3,8*b),(r-.35,10.8*b),(r-.72,12.4*b),(r-1.54,13.85*b),
                 (r-3.15,14.4*b),(r-4.1,13.9*b),(r-4.5,12.25*b),(r-3.6,10*b)],loop=True)
        lathe(0,'Inner lip','lip',x,y,[(u+1.7,5),(u+1.65,7.5),(u+.6,8.35),(u-.4,8.1),(u-.5,7.1),(u-.5,5)],loop=True)
        idx=group(i+32,'Dial.'+name,x,y)
        d=lathe(idx,'Native scale','print',x,y,[(u+.4,-10),(u+.4,BP['bed'])])
        uv=d.data.uv_layers.new()
        for l in d.data.loops:
            a,b,z=d.data.vertices[l.vertex_index].co
            uv.data[l.index].uv=((x+a)/2048,1-(y-b)/992)
        z=BP['glass']
        lathe(glass,'Crown glass','crystal',x,y,[(u,z),(u,z+.7)]+
              [(u*t,z+.7+(1-t*t)*4.5*b) for t in (.88,.74,.57,.4,.22,.07)])
        if not big:
            hood=[(sqrt(u*u-14*14),-14)]+[(u*.991*cos(t),u*.991*sin(t))
                  for t in np.linspace(-.32,.32-pi,32)]+[(-sqrt(u*u-14*14),-14)]
            sweep(0,'Bearing apron','well',x,y,[(hood,.4),(hood,1.3)])
            if name!='amps':
                lamp=28+dict(oil=1,fuel=2,coolant=3)[name]
                a=x+(16 if name=='coolant' else -16)
                lathe(group(lamp,'Jewel.'+name,a,y-32),'Jewel','lamp%02d'%(lamp-17),a,y-32,
                      [(4.25,-9),(4.25,-8),(3.5,-7),(1.2,-6.5)],24)
    for i,(name,dial,offset,length,angle) in enumerate(BP['hands']):
        x,y,r,u=BP['dials'][dial]
        y+=offset
        idx=group(i+1,'Needle.'+name,x,y,-5.7)
        tail,w,cap=(6,1.65,4.4) if offset else (21,2.4,6.3)
        blade=[(-tail,-w*1.6),(5,-w),(length-4,-1),(length,0),(length-4,1),(5,w),(-tail,w*1.6)]
        sweep(idx,'Tapered hand','hand',x,y,[(blade,-6.6),(blade,-5.1),
              ([(a,b*.56) for a,b in blade],-4.45)])
        lathe(idx,'Ferrule','rim',x,y,[(cap,-6.7),(cap,-3.3),(cap*.89,-2.8)],32)
        lathe(idx,'Domed keeper','screw',x,y,[(cap*.84,-2.9),(cap*.84,-2.15),
              (cap*.7,-1.4),(cap*.4,-.78),(cap*.16,-.65)],32)

def fittings():
    for bank,(first,y) in enumerate(BP['lamp_sets']):
        x=first+80
        sheet(0,'Annunciator tub','well',x,y,rounded(306,52,6),[(-120,0,rounded(26,26,6))],-15,2.4)
        rect(0,'Escutcheon','rim',x,y,310,55,7,[(0,0),(0,4),(1,6),(3,6),(5,4),(5,0)],True)
        for dx in (-144,144):
            for dy in (-13,13):
                lathe(0,'Rivet','screw',x+dx,y+dy,[(2.4,2),(2.4,3.8),(1.6,4.6)],16)
        for j in range(6):
            i=bank*6+j
            a=first+j*BP['pitch']
            rect(0,'Lamp bezel','rim',a,y,38.8,39,6,[(0,2),(0,5),(1,7),(2.8,7.3),(4.1,5),(4.1,2)],True)
            idx=group(i+17,'Lamp.%02d'%i,a,y)
            rect(idx,'Pressed lens','lamp%02d'%i,a,y,31.8,32,5,[(0,2.5),(0,6.6),(.6,8),(2,9),(4,9.3)])
            for dx in range(-12,13,3):
                # moulded lens flutes
                sweep(idx,'Prism','lamp%02d'%i,a+dx,y,[(rounded(2.4,24,1,2),8.7),
                      (rounded(2.4,24,1,2),9.38),(rounded(.75,23,.32,2),9.92)])
    for i,(name,(x,y,r)) in enumerate(BP['controls'].items()):
        z=BP['pivot'] if i<2 else 6
        idx=group(10+i,'Switch.'+name,x,y,z)
        if i<2:
            lathe(0,'Switch seal','rubber',x,y,[(r+1,-1),(r+1,2),(r,3),(r-3,3),(r-3,-1)],loop=True)
            lathe(0,'Clamping nut','steel',x,y,[(27,-2),(27,4),(26,6.4),(24.5,7.8),(22.5,7.8),(21.2,5),(21.2,-2)],64,True,1.15)
            lathe(0,'Slot liner','well',x,y,[(23,-14),(23,5),(21,6),(21,-12),(19,-14)],loop=True)
            slot=rounded(2*BP['bore'],36,7)
            sheet(0,'Rocker slot','resin',x,y,circle(22),[(0,0,slot)],-5,6)
            for off in (-1,1):
                rect(0,'Hinge cheek','rim',x+off*14,y,7.6,12,3,[(0,5),(0,11),(1,14),(2,15)])
            lathe(idx,'Hinge pin','screw',x,y,[(3.6,-15),(3.6,15)],24,rotation=Matrix.Rotation(pi/2,3,'Y'),depth=z)
            lathe(idx,'Fulcrum','rim',x,y,[(4,-8),(7,-5),(8,0),(7,6),(5,9)],32,depth=z)
            lathe(idx,'Chromed shank','steel',x,y,[(4.6,6),(4.6,16),(5.5,19),(5.5,23)],32,depth=z)
            # Flattened moulded Bakelite paddle. Porcelain inlays on both thumb
            # faces catch the upper window even when the detent flips away.
            sweep(idx,'Bakelite paddle','resin',x,y,[
                (rounded(w,h,c),d) for w,h,c,d in (
                    (12,11,4,16),(16,13,4,18),(17,14,4.5,21),
                    (19.8,14,4.5,54),(20,14.7,4.8,61),(19,14,4.6,65),
                    (16,12,4,67),(11,8,3,68.5))],depth=z)
            for side in (-1,1):
                rect(idx,'Porcelain spline','ivory',x,y,4.25,36,1.95,
                     [(0,6.1),(0,7.26),(.42,7.74),(.89,7.92)],
                     rotation=Matrix.Rotation(side*pi/2,3,'X'),depth=z+40)
            for h in (60,63):
                rect(idx,'Grip moulding','rim',x,y,20.2,15.2,5,
                     [(0,h),(-.32,h+.54),(0,h+1.15),(1,h+1.2),(1,h)],True,depth=z)
            lathe(idx,'Collar','lip',x,y,[(6.3,14),(7.7,15),(7.7,17.4),(6.3,18.3)],40,True,depth=z)
            lathe(idx,'Button stud','screw',x,y,[(3,67.5),(3,68.65),(2.5,69.1)],24,depth=z)
        else:
            square=i in (4,5)
            a=r-6
            if square:
                rect(0,'Key surround','rim',x,y,37,38,7,[(0,2.5),(0,6),(2,8),(4,8),(5.6,6),(5.6,2.5)],True)
                rect(idx,'Plunger','resin',x,y,24,24,6,[(0,-6),(0,13),(1,16),(4,18)])
                rect(idx,'Insert','steel',x,y,11,2,.8,[(0,17),(.3,18.3)])
                continue
            lathe(0,'Button socket','rim',x,y,[(r,-2),(r,3),(r-1,6),(r-3,7),(a+1,6),(a+1,-12),(r-3,-12)],loop=True)
            lathe(0,'Return spring seat','well',x,y,[(a+2,-14),(a+2,-12)],48)
            lathe(0,'Retaining ring','lip',x,y,[(r-2,5),(r-2,6.5),(r-3,7.4),(r-4,7),(r-4,5)],loop=True)
            if name=='key':
                lathe(idx,'Rotary grip','resin',x,y,[(18,-8),(18,7),(19,9),(19,20),(18,22),(16,23)],64,teeth=1.5)
                lathe(idx,'Selector face','rim',x,y,[(15.7,22),(15.7,23.5),(14.6,24)],48)
                rect(idx,'Index line','ivory',x,y-9,3,10,1.3,[(0,23),(.25,24.3)])
                for angle in (0,.91,1.65):
                    lathe(0,'Detent','ivory',x+24*sin(angle),y-24*cos(angle),[(1.35,6),(1.35,7.65)],16)
            else:
                lathe(idx,'Push cap','red' if i==2 else 'resin',x,y,[(a-1,-5),(a-1,10),(a-1.6,13),
                      (a-3,15),(a-6,16.5),(a*.47,16.9)],48)
                if i==2:
                    for rad in (16.5,10.8):
                        lathe(idx,'Enamel triangle','ivory',x,y+1,[(rad,15.7),(rad,17.1),(rad-2.6,17.1),
                              (rad-2.6,15.7)],3,True,rotation=Matrix.Rotation(pi/2,3,'Z'))

def check(reason,condition):
    print(('PASS ' if condition else 'FAIL ')+reason,flush=True)
    if not condition:
        raise RuntimeError(reason)

def probe():
    B.view_layer.update()
    mat = Matrix(((1,0,0),(0,0,1),(0,-1,0))) @ root.matrix_world.to_3x3() * 100
    check('RH axes +Z normal, X hinge and clockwise rotation',mat.determinant()>.999 and
          (mat@Vector((1,2,3))-Vector((1,2,3))).length<1e-5 and
          (mat @ Matrix.Rotation(-pi/2,3,'Z') @ Vector((1,0,0))).y<-.999)
    names = ['Needle.'+q[0] for q in BP['hands']]+['Switch.'+k for k in BP['controls']]
    check('16 named pivot frames, zero local origins',all(nodes[i].name==name and nodes[i].parent==root
          and (nodes[i].location-pivots[i]).length<1e-5 and pieces[i] and
          all(o.parent==nodes[i] and o.location.length==0 for o in pieces[i]) for i,name in enumerate(names,1)))
    bad=[]
    for o in kinds:
        bm=bmesh.new()
        bm.from_mesh(o.data)
        if (any(not e.is_manifold or not e.is_contiguous for e in bm.edges) or
            any(f.calc_area()<1e-7 for f in bm.faces) or bm.calc_volume(signed=True)<=1e-5):
            bad.append(o.name)
        bm.free()
    check('closed, consistently wound outward shells %d, invalid %s'%(len(kinds),bad[:12]),not bad)
    for i,(key,dial,offset,length,_) in enumerate(BP['hands'],1):
        radius=BP['dials'][dial][3]
        depth=[v.co.z+pivots[i].z for o in pieces[i] for v in o.data.vertices]
        # triangle inequality covers the entire 360 deg, including spring overshoot
        bound=max(hypot(v.co.x,v.co.y) for o in pieces[i] for v in o.data.vertices)
        if abs(offset)==24:
            # Small hands only move upwards on their marked arc
            bound=max(hypot(v.co.x*cos(a)+v.co.y*sin(a),-v.co.x*sin(a)+v.co.y*cos(a)-offset)
                      for a in map(radians,range(229,311)) for o in pieces[i] for v in o.data.vertices)
        else:
            bound+=abs(offset)
        check('%s floor %.2f / glass %.2f / wall %.2f'%(key,min(depth)-BP['bed'],BP['glass']-max(depth),radius-bound),
              min(depth)>BP['bed'] and max(depth)<(0 if abs(offset)==24 else BP['glass']) and bound<radius-.5)
    for i,(key,(x,y,r)) in enumerate(BP['controls'].items(),10):
        pts=[v.co for o in pieces[i] if not o.name.startswith('Hinge pin') for v in o.data.vertices]
        if i<=11:
            clear=True
            for ang in range(-53,54):
                coords=[Matrix.Rotation(radians(ang),3,'X')@v for v in pts]
                clear &= all(abs(v.x)<BP['bore'] and abs(v.y)<17 if v.z+BP['pivot']<=6 else True for v in coords)
                clear &= min(v.z for v in coords)+BP['pivot']>-12 and min(v.z for v in coords)<0<max(v.z for v in coords)
            clear &= any(o.name.startswith('Hinge pin') and max(v.co.x for v in o.data.vertices)>BP['bore'] for o in pieces[i])
        else:
            square=i in (14,15)
            clear=max(max(abs(v.x),abs(v.y)) if square else hypot(v.x,v.y) for v in pts)<(12.9 if square else r-5)
            for travel in (0,BP['travel']+.65 if i!=13 else 0):
                zs=[v.z+pivots[i].z-travel for v in pts]
                clear &= (-12<min(zs)<7 and max(zs)>8)
        check(key+' supported, swept socket clearance incl. overtravel',clear)

def binnacle():
    # Separate from the original atlas. UV.x stores material family in this node.
    idx=group(41,'Binnacle')
    material('vinyl',(.021,.026,.032),.56,.04)
    material('trim',(.043,.047,.05),.39,.3)
    material('duct',(.004,.006,.008),.83,.01)
    material('louvre',(.036,.039,.041),.34,.12)
    # Shoulder line drops towards the outer heater outlets. The skirt runs below the viewport.
    bs=mats['vinyl'].node_tree.nodes.get('Principled BSDF')
    nt=mats['vinyl'].node_tree
    pores=nt.nodes.new('ShaderNodeTexNoise')
    pores.inputs['Scale'].default_value=.67
    pores.inputs['Detail'].default_value=4
    bump=nt.nodes.new('ShaderNodeBump')
    bump.inputs['Strength'].default_value=.29
    bump.inputs['Distance'].default_value=.003
    nt.links.new(nt.nodes.new('ShaderNodeTexCoord').outputs['Object'],pores.inputs['Vector'])
    nt.links.new(pores.outputs[0],bump.inputs['Height'])
    nt.links.new(bump.outputs['Normal'],bs.inputs['Normal'])
    sections=[(-225,62,132),(-188,33,76),(-125,8,22),(-89,0,4),(-67,0,0),
              (-53,2,2),(-43,7,6),(-39,12,10),(-37,18,16)]
    outline=[(0,-38),(434,-38),(581,-36),(614,-34),(644,-28),(667,-15),(688,7),
             (711,45),(735,104),(751,133),(770,152),(802,169),(830,186),
             (847,209),(861,246),(877,367),(912,556),(923,683)]
    # Round off the shoulders without changing the instrument aperture.
    for _ in range(2):
        outline=[outline[0]]+[(x+(u-x)*q,y+(v-y)*q)
                  for (x,y),(u,v) in zip(outline,outline[1:]) for q in (.25,.75)]+[outline[-1]]
    def edge(dx,drop):
        half=[(x-dx*min(1,x/700),248-y-drop*max(0,1-y/450)) for x,y in outline]
        return half+[(-x,y) for x,y in half[-1:0:-1]]
    sweep(idx,'Padded coaming','vinyl',640,248,[(edge(dx,dy),z) for z,dx,dy in sections])
    rect(idx,'Gasket under casting','duct',640,248,1302,520,57,
         [(0,-42),(0,-28),(2,-19),(6,-13),(12,-11),(16,-14),(18,-24),(18,-40)],True)
    rect(idx,'Raised piping','trim',640,248,1316,534,64,
         [(0,-40),(0,-35),(1,-32),(4,-30),(7,-32),(8,-37),(8,-41)],True)
    for sign in (-1,1):
        cx=640+sign*746
        cy=324
        lathe(idx,'Air duct','duct',cx,cy,[(88,-40),(88,-31),(80,-27),(74,-26)])
        lathe(idx,'Outlet surround','vinyl',cx,cy,[(94,-40),(94,-32),(91,-21),(84,-15),(78,-15),(74,-19),(73,-28),(74,-39)],loop=True)
        lathe(idx,'Outlet bead','trim',cx,cy,[(81,-17),(81,-13),(79,-12),(77,-13),(76,-17)],loop=True)
        lathe(idx,'Deep outlet','duct',cx,cy,[(75,-30),(75,-19),(72,-13),(69,-15),(69,-29)],loop=True)
        for t in range(-4,5):
            row=t*14
            width=sqrt(69**2-row**2)*2
            rect(idx,'Louvre','louvre',cx,cy+row,width,9,3,
                 [(0,-25),(0,-18),(.4,-14),(1,-12),(2,-11),(2.6,-11.5)],
                 rotation=Matrix.Rotation(.27,3,'X'))
        rect(idx,'Louvre handle','trim',cx+sign*16,cy,20,27,4,[(0,-17),(0,-10),(1,-7),(3,-5)])
        for k in (-1,0,1):
            rect(idx,'Handle rib','louvre',cx+sign*16+k*4,cy,2.4,19,1,[(0,-6),(.6,-3.5)])
        for j in (-1,1):
            x,y=cx+sign*j*58,cy+132
            lathe(idx,'Support boss','duct',x,y,[(11,-40),(11,-35),(10,-31),(8,-31)],32)
            lathe(idx,'Support head','trim',x,y,[(7,-32),(7,-28),(6,-27)],6)
    rect(idx,'Lower seam','duct',640,531,1692,9,4,[(0,-39),(0,-36),(2,-34)])
    rect(idx,'Lower welt','trim',640,538,1692,7,3,[(0,-39),(0,-36),(2,-33)])
    for o in pieces[idx]:
        family=['vinyl','trim','duct','louvre'].index(kinds[o])
        uv=o.data.uv_layers.new()
        for loop in uv.data:
            loop.uv=(family/3,0)

cabinet()
instruments()
fittings()
binnacle()
probe()
if '--probe' in ARGS:
    sys.exit(0)

def activate(o):
    bpy.ops.object.select_all(action='DESELECT')
    o.select_set(True)
    B.view_layer.objects.active=o

def shader(m):
    return m.node_tree.nodes.get('Principled BSDF')

def node(m,t):
    return m.node_tree.nodes.new('ShaderNode'+t)

def link(m,inlet,value):
    if isinstance(value,bpy.types.NodeSocket):
        m.node_tree.links.new(value,inlet)
    else:
        inlet.default_value=value

def calc(m,op,a,b=0):
    n=node(m,'Math')
    n.operation=op
    link(m,n.inputs[0],a)
    link(m,n.inputs[1],b)
    return n.outputs[0]

def tex(m,image):
    n=node(m,'TexImage')
    n.image=image
    return n

def bake_materials():
    # Repeating, mirrored coordinates stay inside the chipped dark enamel on
    # the truck bumper (never sample painted numbers, apertures or glass).
    src=bpy.data.images.load(str(CONTENT/'Items/Authored/c4310/trucks_c4310__d.png'))
    for key,(c,r,metal,w) in palette.items():
        m=mats[key]
        bs=shader(m)
        bs.inputs['Metallic'].default_value=0
        if w<.1:
            continue
        uv=node(m,'SeparateXYZ')
        link(m,uv.inputs[0],node(m,'TexCoord').outputs['Object'])
        comb=node(m,'CombineXYZ')
        patina=node(m,'TexNoise')
        patina.inputs['Scale'].default_value=.024
        patina.inputs['Detail'].default_value=7
        patina.inputs['Roughness'].default_value=.69
        link(m,patina.inputs['Vector'],node(m,'TexCoord').outputs['Object'])
        for k,(offset,width) in enumerate(((119,108),(852,12))):
            a=calc(m,'ADD',uv.outputs[k],calc(m,'MULTIPLY',uv.outputs[2],.54 if k==0 else .76))
            a=calc(m,'ADD',a,calc(m,'MULTIPLY',patina.outputs[0],71 if k==0 else 48))
            a=calc(m,'PINGPONG',calc(m,'MULTIPLY',a,.71),width)
            link(m,comb.inputs[k],calc(m,'MULTIPLY',calc(m,'ADD',a,offset),1/1024))
        native=tex(m,src)
        link(m,native.inputs[0],comb.outputs[0])
        grain=node(m,'TexNoise')
        grain.inputs['Scale'].default_value=1.6
        grain.inputs['Detail'].default_value=3
        link(m,grain.inputs['Vector'],node(m,'TexCoord').outputs['Object'])
        val=calc(m,'MULTIPLY',native.outputs['Color'],33)
        fac=calc(m,'ADD',.25,calc(m,'MULTIPLY',val,calc(m,'ADD',grain.outputs[0],.46)))
        fac=calc(m,'MULTIPLY',fac,calc(m,'ADD',.08,calc(m,'MULTIPLY',patina.outputs[0],1.22)))
        tint=node(m,'VectorMath')
        tint.operation='SCALE'
        tint.inputs[0].default_value=c
        link(m,tint.inputs['Scale'],fac)
        link(m,bs.inputs['Base Color'],tint.outputs[0])
        link(m,bs.inputs['Roughness'],calc(m,'ADD',r+.08,calc(m,'MULTIPLY',fac,-.078)))
        bump=node(m,'Bump')
        bump.inputs['Strength'].default_value=.22
        bump.inputs['Distance'].default_value=.00095
        link(m,bump.inputs['Height'],calc(m,'ADD',grain.outputs[0],calc(m,'MULTIPLY',val,.24)))
        link(m,bs.inputs['Normal'],bump.outputs[0])

# One triangulated bake proxy. Copy per-loop UVs back to the original, editable
# parts, retaining their object origins and the identical tangent triangulation.
def atlas():
    objects=[o for i in range(17) for o in pieces[i]]
    vs,fs,ms,sharp=[],[],[],[]
    for o in objects:
        bm=bmesh.new()
        bm.from_mesh(o.data)
        bmesh.ops.triangulate(bm,faces=list(bm.faces))
        bm.to_mesh(o.data)
        bm.free()
        o.data.update()
        start=len(vs)
        vs.extend(v.co+o.parent.location for v in o.data.vertices)
        fs.extend(tuple(start+j for j in f.vertices) for f in o.data.polygons)
        ms.extend([list(palette).index(kinds[o])]*len(o.data.polygons))
        sharp.extend(tuple(sorted((start+e.vertices[0],start+e.vertices[1]))) for e in o.data.edges if e.use_edge_sharp)
    data=bpy.data.meshes.new('Bake target')
    data.from_pydata(vs,[],fs)
    data.update()
    sharp=set(sharp)
    for e in data.edges:
        e.use_edge_sharp=e.key in sharp
    for f in data.polygons:
        f.use_smooth=True
    low=bpy.data.objects.new('Atlas',data)
    S.collection.objects.link(low)
    low.parent=root
    for key in palette:
        data.materials.append(mats[key])
    data.polygons.foreach_set('material_index',np.array(ms,dtype=np.int32))
    activate(low)
    bpy.ops.object.mode_set(mode='EDIT')
    bpy.ops.mesh.select_all(action='SELECT')
    bpy.ops.uv.smart_project(angle_limit=radians(61),island_margin=.0018,margin_method='FRACTION',rotate_method='AXIS_ALIGNED')
    bpy.ops.object.mode_set(mode='OBJECT')
    uvs=np.empty(len(data.loops)*2,np.float32)
    data.uv_layers.active.data.foreach_get('uv',uvs)
    pos=0
    for o in objects:
        layer=o.data.uv_layers.new()
        end=pos+len(layer.data)*2
        layer.data.foreach_set('uv',uvs[pos:end])
        pos=end
    check('atlas corner accounting',pos==len(uvs) and np.all(np.isfinite(uvs)))
    return low

def highpoly(low):
    hi=low.copy()
    hi.data=low.data.copy()
    hi.name='Casting • high'
    S.collection.objects.link(hi)
    activate(hi)
    # Radius limit is local to each edge. Do not let one tiny screw constrain the casing.
    mod=hi.modifiers.new('Tool radii','BEVEL')
    mod.width=.26
    mod.segments=4
    mod.limit_method='ANGLE'
    mod.angle_limit=radians(25)
    mod.use_clamp_overlap=True
    mod.harden_normals=True
    bpy.ops.object.modifier_apply(modifier=mod.name)
    bm=bmesh.new()
    bm.from_mesh(hi.data)
    bm.verts.ensure_lookup_table()
    wear=bm.verts.layers.float.new('Convexity')
    for v in bm.verts:
        ang=max((e.calc_face_angle_signed(0) for e in v.link_edges),default=0)
        v[wear]=min(1,max(0,ang*2.7))
    bm.to_mesh(hi.data)
    bm.free()
    print('Triangles low/high',len(low.data.polygons),len(hi.data.loop_triangles),flush=True)
    return hi

N=2048
def save_image(img,path):
    img.file_format='PNG'
    img.filepath_raw=str(path)
    img.save()

def bake(low):
    hi=highpoly(low)
    bake_materials()
    for o in kinds:
        o.hide_render=True
    target=material('Receiver')
    low.data.materials.clear()
    low.data.materials.append(target)
    rec=tex(target,None)
    target.node_tree.nodes.active=rec
    rec.select=True
    activate(low)
    hi.select_set(True)
    S.render.bake.use_clear=True
    S.render.bake.normal_space='TANGENT'
    S.render.bake.use_pass_direct=False
    S.render.bake.use_pass_indirect=False
    S.render.bake.use_pass_color=True
    for kind,mode in [('albedo','DIFFUSE'),('normal','NORMAL'),('rough','ROUGHNESS'),
                      ('ao','AO'),('metal','EMIT'),('wear','EMIT')]:
        if mode=='EMIT':
            for key,(_,_,metal,w) in palette.items():
                m=mats[key]
                output=m.node_tree.nodes.get('Material Output')
                emit=node(m,'Emission')
                if kind=='metal':
                    emit.inputs[0].default_value=(metal,metal,metal,1)
                else:
                    curv=node(m,'Attribute')
                    curv.attribute_name='Convexity'
                    link(m,emit.inputs[0],calc(m,'MULTIPLY',curv.outputs['Fac'],w))
                link(m,output.inputs[0],emit.outputs[0])
        img=bpy.data.images.new(kind,N,N,alpha=False,float_buffer=False)
        if kind!='albedo':
            img.colorspace_settings.name='Non-Color'
        rec.image=img
        S.cycles.samples=28 if mode=='AO' else 1
        print('BAKE',kind,flush=True)
        args=dict(type=mode,use_selected_to_active=True,cage_extrusion=.0038,max_ray_distance=.008,
                  margin=3,margin_type='EXTEND',normal_space='TANGENT')
        if mode=='DIFFUSE':
            args['pass_filter']={'COLOR'}
        result=bpy.ops.object.bake(**args)
        if 'FINISHED' not in result:
            raise RuntimeError(result)
        save_image(img,REVIEW/(kind+'.png'))
        bpy.data.images.remove(img)
    for o in kinds:
        o.hide_render=False
    bpy.data.objects.remove(hi,do_unlink=True)

low=atlas()
if '--reuse' not in ARGS:
    bake(low)
bpy.data.objects.remove(low,do_unlink=True)


def read_map(name):
    im=bpy.data.images.load(str(REVIEW/(name+'.png')))
    if name!='albedo':
        im.colorspace_settings.name='Non-Color'
    data=np.empty(N*N*4,np.float32)
    im.pixels.foreach_get(data)
    bpy.data.images.remove(im)
    v=data.reshape(-1,4)[:,:3].copy()
    print(name, v.min(),v.max(),v.mean(),flush=True)
    check(name+' variation',np.ptp(v)>.12)
    return v

def game_map(name,data,srgb=False):
    image=bpy.data.images.new('Dashboard.'+name,N,N,alpha=False)
    if not srgb:
        image.colorspace_settings.name='Non-Color'
    pixels=np.ones((N*N,4),np.float32)
    pixels[:,:3]=np.clip(data,0,1)
    image.pixels.foreach_set(pixels.ravel())
    save_image(image,OUT/(name+'.png'))
    return image

def finish():
    color=read_map('albedo')
    ao=read_map('ao')[:,0:1]
    rough=read_map('rough')[:,0:1]
    metal=read_map('metal')[:,0:1]
    wear=read_map('wear')[:,0:1]
    rng=np.random.default_rng(4310)
    # Accumulated dirt deep in drawn seams, chipped edges with exposed base steel.
    # Curvature from the high-poly bake, clustered with neighbouring tool marks.
    patina=np.zeros((N,N),np.float32)
    for scale,gain in ((16,.47),(8,.25),(4,.17),(1,.11)):
        noise=rng.random((N//scale,N//scale),dtype=np.float32)
        band=noise.repeat(scale,axis=0).repeat(scale,axis=1)
        if scale>1:
            for axis in (0,1):
                band=sum(np.roll(band,i,axis) for i in range(-scale//2,scale//2))/scale
        patina+=band*gain
    chips=wear*ao*np.clip((patina.reshape(-1,1)-.37)*3.1,.035,.92)
    grime=(1-ao)**2*.34
    color=color*(1-grime)+grime*np.array([.032,.019,.008],np.float32)
    color=color*(1-chips)+chips*np.array([.32,.271,.197],np.float32)
    albedo=game_map('enamel',color,True)
    orm=game_map('surface',np.concatenate([ao,rough+grime*.22-chips*.13,metal+(1-metal)*chips],axis=1))
    normal=game_map('tangent',read_map('normal'))
    game_map('edge_wear',wear)
    m=material('K4310 • patinated steel')
    bs=shader(m)
    base=tex(m,albedo)
    channels=node(m,'SeparateXYZ')
    link(m,channels.inputs[0],tex(m,orm).outputs[0])
    mul=node(m,'VectorMath')
    mul.operation='SCALE'
    link(m,mul.inputs[0],base.outputs[0])
    link(m,mul.inputs['Scale'],calc(m,'ADD',.42,calc(m,'MULTIPLY',channels.outputs[0],.58)))
    link(m,bs.inputs['Base Color'],mul.outputs[0])
    link(m,bs.inputs['Roughness'],channels.outputs[1])
    link(m,bs.inputs['Metallic'],channels.outputs[2])
    n=node(m,'NormalMap')
    link(m,n.inputs['Color'],tex(m,normal).outputs[0])
    n.inputs['Strength'].default_value=.82
    link(m,bs.inputs['Normal'],n.outputs[0])
    for i in range(17):
        for o in pieces[i]:
            o.data.materials[0]=m
    dial=mats['print']
    native=bpy.data.images.load(str(CONTENT/'UI/Truck/c4310.png'))
    scale=tex(dial,native)
    shader(dial).inputs['Specular IOR Level'].default_value=.074
    shader(dial).inputs['Roughness'].default_value=.74
    link(dial,shader(dial).inputs['Base Color'],scale.outputs[0])
    warm=node(dial,'VectorMath')
    warm.operation='MULTIPLY'
    warm.inputs[1].default_value=(1,.66,.29)
    link(dial,warm.inputs[0],scale.outputs[0])
    link(dial,shader(dial).inputs['Emission Color'],warm.outputs[0])
    # Thin clear, two interfaces, weak cabin reflection
    gl=mats['crystal']
    bs=shader(gl)
    bs.inputs['Base Color'].default_value=(.009,.014,.021,1)
    bs.inputs['Roughness'].default_value=.135
    mix=node(gl,'MixShader')
    mix.inputs[0].default_value=.135
    link(gl,mix.inputs[1],node(gl,'BsdfTransparent').outputs[0])
    link(gl,mix.inputs[2],bs.outputs[0])
    link(gl,gl.node_tree.nodes.get('Material Output').inputs[0],mix.outputs[0])
    # Warm flood lamp catches the ivory paint, leaving the domed boss dark.
    pointer=m.copy()
    mats['flood']=pointer
    for i in range(1,10):
        pieces[i][0].data.materials[0]=pointer
    shader(pointer).inputs['Emission Color'].default_value=(1,.67,.29,1)
    for i in range(15):
        m=mats['lamp%02d'%i]
        lamp=shader(m)
        coord=node(m,'SeparateXYZ')
        link(m,coord.inputs[0],node(m,'TexCoord').outputs['Object'])
        xx,yy=coord.outputs[0],coord.outputs[1]
        sq=calc(m,'ADD',calc(m,'MULTIPLY',xx,xx),calc(m,'MULTIPLY',yy,yy))
        radial=calc(m,'DIVIDE',1,calc(m,'ADD',1,calc(m,'MULTIPLY',sq,.011)))
        flute=calc(m,'COSINE',calc(m,'MULTIPLY',xx,2*pi/3))
        fall=calc(m,'MULTIPLY',radial,calc(m,'ADD',.73,calc(m,'MULTIPLY',flute,.23)))
        gain=calc(m,'MULTIPLY',fall,1)
        gain.node.name='Filament'
        link(m,lamp.inputs['Emission Strength'],gain)
    return native

native=finish()

def export():
    # VehicleMeshContract v1. Local pivot + static position, four spare vertex
    # bytes encode MikkTSpace tangent.xyz and sign. Preserve bitangent on flip V.
    count=0
    with (OUT/'panel.bovmesh').open('wb') as stream:
        put=stream.write
        put(struct.pack('<3i',0x334f5642,1,len(nodes)))
        for i in sorted(nodes):
            name=b'c4310.png' if 32<=i<40 else b'enamel.png' if i<17 else b'@solid'
            nv=sum(len(o.data.loop_triangles)*3 for o in pieces[i])
            put(struct.pack('<i',len(name))+name)
            put(struct.pack('<ii4fi',0,i,*(pivots[i]*.001),.2 if i==40 else 1,nv))
            for o in pieces[i]:
                d=o.data
                if i<17:
                    d.calc_tangents()
                for tri in d.loop_triangles:
                    for j in tri.loops:
                        l=d.loops[j]
                        v=d.vertices[l.vertex_index].co+pivots[i]
                        u,t=d.uv_layers.active.data[j].uv if d.uv_layers.active else (0,0)
                        a,b,c=l.tangent if i<17 else (1,0,0)
                        pack=lambda x: min(255,max(0,round(127.5*(1+x))))
                        put(struct.pack('<8f4B',*(v*.001),*l.normal,u,1-t,pack(a),pack(b),pack(c),
                                        255 if i>=17 or l.bitangent_sign>0 else 0))
                        count+=1
    check('BOV3 nodes %d vertices %d'%(len(nodes),count),count<2000000 and sorted(nodes)==list(range(42)))

def world(v):
    return root.matrix_world@Vector(v)

def look(o,at):
    o.rotation_euler=(world(at)-o.location).to_track_quat('-Z','Y').to_euler()

def light(name,where,colour,size,span):
    data=bpy.data.lights.new(name,'AREA')
    o=bpy.data.objects.new(name,data)
    S.collection.objects.link(o)
    o.location=world(where)
    look(o,(0,0,0))
    data.shape='RECTANGLE'
    data.size=size*.01
    data.size_y=span*.01
    data.color=colour
    return data

B.view_layer.update()
key=light('Windscreen',(-430,560,550),(.84,.9,1),1040,380)
fill=light('Heater',(420,-310,400),(1,.64,.35),440,220)
rim=light('Side window',(780,220,140),(.9,.95,1),280,550)
cd=bpy.data.cameras.new('Driver')
cam=bpy.data.objects.new('Driver',cd)
S.collection.objects.link(cam)
S.camera=cam
cd.clip_end=180
cd.lens=60
cd.type='ORTHO'
S.cycles.samples=22 if '--final' in ARGS else 7
S.cycles.use_adaptive_sampling=True
S.cycles.adaptive_threshold=.03
S.render.film_transparent=False

def pose(night):
    S.world.node_tree.nodes.get('Background').inputs[0].default_value=(.017,.026,.057,1) if night else (.21,.24,.28,1)
    shader(mats['print']).inputs['Emission Strength'].default_value=1.45 if night else .36
    shader(mats['flood']).inputs['Emission Strength'].default_value=.97 if night else .38
    for i,(*_,angle) in enumerate(BP['hands'],1):
        nodes[i].rotation_euler.z=-radians(angle+(6 if night else 0))
    for i in [10,11]:
        nodes[i].rotation_euler.x=radians(BP['throw']*(-1 if night else 1))
    nodes[13].rotation_euler.z=-.91 if night else 0
    nodes[12].location.z=pivots[12].z-(BP['travel'] if night else 0)
    for i in range(15):
        bs=shader(mats['lamp%02d'%i])
        rgb=(.28,.6,.18) if i in (1,2) else (1,.32,.052) if i in (0,3,4,5,6) else (.83,.055,.014)
        bs.inputs['Base Color'].default_value=(*[a*.055 for a in rgb],1)
        bs.inputs['Roughness'].default_value=.38
        bs.inputs['Emission Color'].default_value=(*rgb,1)
        mats['lamp%02d'%i].node_tree.nodes['Filament'].inputs[1].default_value=1.58 if night and i in (0,1,2,5,11) else 0

def render(name,eye,at,width,w,h,powers):
    pose(name.startswith('04'))
    key.energy,fill.energy,rim.energy=powers
    cam.location=world(eye)
    look(cam,at)
    cd.ortho_scale=width*.01
    S.render.resolution_x,S.render.resolution_y=w,h
    S.render.filter_size=1.02
    S.render.filepath=str(REVIEW/(name+'.png'))
    print('RENDER',name,flush=True)
    bpy.ops.render.render(write_still=True)

if '--final' in ARGS:
    rolled_finish()
    if not (OUT/'cabin.png').exists():
        raise RuntimeError('Run the same Blender command with --cabin first')
    export()
    for path in ('cabin.png','finish.png'):
        detail=bpy.data.images.load(str(OUT/path))
        detail.colorspace_settings.name='Non-Color'
        detail.use_fake_user=True
render('01_front_vs_ref',(0,0,1900),(0,0,0),1920,1632,610,(1610,360,760))
render('02_angle_raking',(-1160,450,1570),(0,0,0),1890,1664,830,(640,410,1110))
render('03_macro_detail',(-194,51,1300),(-194,3,0),480,1200,1100,(1550,340,540))
render('04_night_articulated',(125,85,1800),(0,0,0),1920,1632,610,(295,228,175))
pose(False)
key.energy,fill.energy,rim.energy=1610,360,760
cam.location=world((0,0,1900))
look(cam,(0,0,0))
if '--final' in ARGS:
    activate(root)
    bpy.ops.file.pack_all()
    bpy.ops.wm.save_as_mainfile(filepath=str(REVIEW/'K4310.blend'))

