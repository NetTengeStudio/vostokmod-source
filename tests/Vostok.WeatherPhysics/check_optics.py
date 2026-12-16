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


def texture(device, values, dtype='f4'):
    if isinstance(values, tuple):
        values = [values]
    fmt = {'f4': 'f', 'f2': 'e'}[dtype]
    data = b''.join(struct.pack('4' + fmt, *v) for v in values)
    t = device.texture((len(values), 1), 4, data, dtype=dtype)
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
    ldr = run(surfaces, [white] * len(powers), powers, [white] * len(powers), 'f1')
    peak = max(max(pixel[:3]) for pixel in ldr)
    require(peak <= 124.001 / 255 and lit[-1][0] < .485, 'Native 2x multiply clips white')
    print(f'PASS {len(powers)} half-power levels: monotonic, retained hue, max 2x LDR gain {2 * peak:.6f}')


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
    print('PASS translated shader numerics (synthetic inputs, offscreen EGL, not MGFX or game)')
