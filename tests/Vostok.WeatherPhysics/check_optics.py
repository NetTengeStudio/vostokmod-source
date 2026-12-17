"""Numerical offscreen tests of translated production pixel shaders, not a game test."""
import math
import struct
import subprocess
import tempfile

import moderngl as gl
from check_effects import compile_entry, extract


VERTEX = """#version 430
layout(location = 0) out vec2 uv;
void main() {
    uv = vec2((gl_VertexID << 1) & 2, gl_VertexID & 2);
    gl_Position = vec4(uv * 2.0 - 1.0, 0, 1);
}
"""


def shader(device, work, name, entry):
    src, entries = extract(name, work)
    if ('PS', entry) not in entries:
        raise RuntimeError(f'{name}: technique missing for {entry}')
    spirv = compile_entry(src, 'PS', entry)
    fragment = subprocess.check_output(['spirv-cross', spirv, '--version', '430',
                                        '--glsl-emit-ubo-as-plain-uniforms'], text=True)
    program = device.program(vertex_shader=VERTEX, fragment_shader=fragment)
    return device.vertex_array(program, [])


def texture(device, values, dtype='f4', size=None):
    if isinstance(values, tuple):
        values = [values]
    fmt = {'f4': 'f', 'f2': 'e'}[dtype]
    data = b''.join(struct.pack('4' + fmt, *v) for v in values)
    size = size or (len(values), 1)
    if len(values) != size[0] * size[1]:
        raise ValueError(f'{len(values)} samples for {size}')
    t = device.texture(size, 4, data, dtype=dtype)
    t.repeat_x = t.repeat_y = False
    return t


def draw(vao, textures, params, dtype='f4', dest=None):
    device = vao.ctx
    program = vao.program
    names = {name.split('.')[-1]: name for name in program}
    size = next(iter(textures.values())).size
    for i, (name, image) in enumerate(textures.items()):
        image.use(location=i)
        program[name].value = i
    for name, value in params.items():
        program[names[name]].value = value
    out = device.texture(size, 4, dtype=dtype)
    target = device.framebuffer([out])
    target.use()
    if dest is not None:
        target.clear(*dest)
        device.enable(gl.BLEND)
        device.blend_func = gl.ONE, gl.ONE_MINUS_SRC_ALPHA
    else:
        device.disable(gl.BLEND)
    vao.render(vertices=3)
    result = list(struct.iter_unpack('4f', target.read(components=4, dtype='f4')))
    target.release()
    out.release()
    if not all(math.isfinite(x) for pixel in result for x in pixel):
        raise AssertionError('Shader produced non-finite output')
    return result


def require(condition, message):
    if not condition:
        raise AssertionError(message)


def resolve(device, work):
    ps = shader(device, work, 'skylight', 'ResolvePS')
    black, white = (0, 0, 0, 0), (1, 1, 1, 1)
    room = (0, 1, 0, 0)
    sky = (0.25, 0.30, 0.33)
    params = dict(DisplayRange=(.32, .485), RoomAmbient=(.08, .08, .08),
                  GroundAxis=(0, 0), Sky=sky, Sun=(.15, .12, .10), Moon=(0, 0, 0))

    def run(surface, visibility, power, native, dtype='f4'):
        return draw(ps, dict(Surface=texture(device, surface), Image=texture(device, visibility),
                             Local=texture(device, power, 'f2'), Native=texture(device, native)), params, dtype)

    # Same albedo and local light, different occluders and aperture.
    closed, opened, outside = run([room, room, (0, 0, 1, 0)], [black, (.375, 0, 0, .375), white],
                                  [black] * 3, [black] * 3)
    require(.012 <= closed[0] <= .048 and closed[3] == 0, 'Sealed room leaks daylight or fog')
    require(closed[0] < opened[0] < outside[0] and 0 < opened[3] < outside[3], 'Aperture response')
    print(f'PASS room/aperture/outside: red {closed[0]:.4f}/{opened[0]:.4f}/{outside[0]:.4f}')

    powers = [(i / 16, i / 64, i / 256, 0) for i in range(4097)]
    surfaces = [room] * len(powers)
    empty = [black] * len(powers)
    lit = run(surfaces, empty, powers, empty)
    require(all(a[0] <= b[0] for a, b in zip(lit, lit[1:])), 'Overlapping lamps darkened')
    require(abs(lit[-1][1] / lit[-1][0] - .5) < 1e-4, 'Shoulder altered hue')
    # Optional resolved light has a shoulder. Native values (including >.5) must survive:
    # applying that same shoulder to a native white lamp darkens a valid game pixel.
    ldr = run(surfaces, [white] * len(powers), powers, empty, 'f1')
    peak = max(max(pixel[:3]) for pixel in ldr)
    require(peak <= 124.001 / 255 and lit[-1][0] < .485, 'Native 2x multiply clips white')
    native = [(1.,.51,.25,1),(.03,.61,.12,1),(.08,.14,.95,1)]
    native_lit = run([room]*3, [white]*3, [(3,6,9,0)]*3, native)
    require(max(abs(p[c]-n[c]) for p,n in zip(native_lit,native) for c in range(3)) < 1e-5,
            'Native HDR/color compressed or recolored above the neutral threshold')
    print(f'PASS {len(powers)} half-power levels: monotonic, retained hue, max 2x LDR gain {2 * peak:.6f}')



def spatial(device, work):
    # Odd, non-square extent. A square or 1px-high target can hide transposed axes.
    w, h = 113, 79
    size = w, h
    def grid(fn):
        return [fn(x,y) for y in range(h) for x in range(w)]

    # Smooth RGB ramp on both axes with a cross-term, phase-shifted into both corners.
    ramp = grid(lambda x,y: (.10 + .40*x/w, .12 + .45*y/h, .24 + .18*x*y/(w*h), 1.))
    sky_tex = texture(device, ramp, size=size)
    ps = shader(device, work, 'skylight','BackdropPS')
    max_error = 0.
    for ox, oy in [(0,0), (7,-8), (-9,6)]:
        image = draw(ps, dict(Image=sky_tex), dict(SkyU=(1,0,ox/w,0), SkyV=(0,1,oy/h,0)))
        for y in range(h):
            for x in range(w):
                expected = ramp[max(0,min(h-1,y+oy))*w + max(0,min(w-1,x+ox))]
                max_error=max(max_error,max(abs(a-b) for a,b in zip(image[y*w+x],expected)))
    require(max_error < 2e-5, f'2-D sky ROI clamp/phase/orientation error {max_error}')

    # Across a real 2-D rectangle the unowned UVs must be exactly vanilla. Also compare
    # a pan against the ORIGINAL world cells, not against the same screen pixels.
    ps = shader(device, work, 'skylight','ResolvePS')
    base = (.12,.07,.17,.81)
    inputs = {k:texture(device,[v]*(w*h),size=size) for k,v in
              dict(Surface=(0,0,1,0),Image=(.7,.1,.2,1),Local=(.02,.08,.03,0),Native=base).items()}
    output=[]
    maximum=0.
    for dx,dy in [(0,0),(5,-4)]:
        result=draw(ps, inputs, dict(StationX=(w/12.,0,dx/12.,0),StationY=(0,h/12.,dy/12.,0),
                    ZoneBounds=(1.75,1.58,7.26,4.81),DisplayRange=(.32,.485),RoomAmbient=(.08,.08,.08),
                    GroundAxis=(0,0),Sky=(.25,.3,.33),Sun=(.15,.12,.1),Moon=(0,0,0)))
        for y in range(h):
            for x in range(w):
                wx,wy=(x+dx+.5)/12.,(y+dy+.5)/12.
                pix=result[y*w+x]
                if not (1.75<wx<7.26 and 1.58<wy<4.81):
                    # Only RGB is copied. The private resource uses A for optical permeability.
                    maximum=max(maximum,max(abs(a-b) for a,b in zip(pix,(*base[:3],1.))))
                elif 3<wx<6 and 2.4<wy<4:
                    require(pix[1]>base[1]+.05,'No illumination in owned 2-D interior')
        output.append(result)
    require(maximum<1e-6,f'Bad native RGB or neutral private optical alpha outside 2-D zone: {maximum}')
    drift=max(abs(a-b) for y in range(4,h) for x in range(w-5)
              for a,b in zip(output[0][(y-4)*w+x+5],output[1][y*w+x]))
    require(drift<2e-5,f'World-space zone edge stuck to camera: {drift}')
    print(f'PASS {w}x{h} sky, four edges + corners: phase error {max_error:.2g}; '
          f'unowned RGBA deviation {maximum:.2g}, registered 2-D light drift {drift:.2g}')

def bloom(device, work):
    pre, down, up, composite = [shader(device, work, 'vostok_post', name + 'PS')
                                 for name in ('Prefilter', 'Downsample', 'Upsample', 'Composite')]
    coeff = (.68, .306, .32, 1)
    scene = (.94, .78, .65, .71)
    texel = (1, 1)
    src = texture(device, scene)
    params = dict(TexelSize=texel, BloomParams=coeff)
    pref = draw(pre, dict(SceneSampler=src), params)[0]
    low = draw(down, dict(SceneSampler=texture(device, pref)), dict(TexelSize=texel))[0]
    for samples in (1, 2, 3):
        low = draw(up, dict(SceneSampler=texture(device, low)), dict(**params, ScaleWeight=samples/(samples+1)),
                   dest=pref)[0]
        color = draw(composite, dict(SceneSampler=src, BloomSampler=texture(device, low)),
                     dict(BloomParams=coeff))[0]
        require(max(abs(a - b) for a, b in zip(color, scene)) < 1e-5, 'Uniform image brightened')
    print('PASS prefilter, downsample, actual premultiplied reconstruction (2/3/4 mips), uniform DC')

    def glow(s, strength):
        return draw(composite, dict(SceneSampler=texture(device, s),
                                    BloomSampler=texture(device, (1, 1, 1, 1))),
                    dict(BloomParams=(.68, .306, strength, 1)))[0]

    for sample, strength in ((scene, 0), ((1, .6, .3, .71), 1.15)):
        require(max(abs(a - b) for a, b in zip(glow(sample, strength), sample)) < 1e-5, 'Identity failed')
    halo = glow(scene, 1.15)
    require(scene[0] < halo[0] < 1 and abs(halo[3] - scene[3]) < 1e-6, 'Unbounded halo')
    print('PASS zero gain, saturated source, bounded halo, alpha preservation')


if __name__ == '__main__':
    context = gl.create_standalone_context(backend='egl', require=430)
    print(context.info['GL_RENDERER'])
    with tempfile.TemporaryDirectory() as work:
        resolve(context, work)
        bloom(context, work)
        spatial(context, work)
    print('PASS translated shader numerics (synthetic inputs, offscreen EGL, not MGFX or game)')
