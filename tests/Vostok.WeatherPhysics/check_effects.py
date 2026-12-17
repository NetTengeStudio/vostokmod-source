"""Portable syntax and entry-point checks. Does NOT build or validate MGFX binaries."""
from pathlib import Path
import re
import subprocess
import sys
import tempfile

ROOT = Path(__file__).resolve().parents[2]


def extract(name, work):
    effect = (ROOT / 'Shaders' / (name + '.fx')).read_text(encoding='utf-8-sig')
    # These are versioned source ABI markers; parsing them does NOT load a baked MGFX.
    required = {'sky': {'MeteredBackdrop','Atmosphere'}, 'weather': {'ColumnOver','ApertureFlakes'}}
    if name in required:
        techniques = set(re.findall(r'\btechnique\s+(\w+)\s*\{', effect))
        if not required[name].issubset(techniques):
            raise RuntimeError(f'{name}: missing current source techniques: {required[name] - techniques}')
    entries = set(re.findall(r'compile\s+(VS|PS)_PROFILE\s+(\w+)\s*\(', effect))
    if not entries:
        raise RuntimeError(f'{name}: no entry points')
    # glslang does not implement the XNA effect container. Keep all
    # executable HLSL and preprocessor branches, strip only FX bindings.
    source = re.sub(r'\btechnique\s+\w+\s*\{[^{}]*\{[^{}]*\}\s*\}', '', effect)
    source = re.sub(r'(?m)^\s*texture\s+[\w ,]+;', '', source)
    source = re.sub(r'\bsampler\s+(\w+)\s*(?::\s*register\(s\d+\))?\s*=\s*sampler_state\s*\{[^}]*\}\s*;',
                    r'sampler2D \1;', source)
    src = Path(work) / (name + '.hlsl')
    src.write_text(source, encoding='utf-8')
    return src, entries


def compile_entry(src, stage, entry, opengl=0, compiler='glslangValidator'):
    output = src.with_suffix('.spv')
    cmd = [compiler, '-D', '-V', '--hlsl-dx9-compatible', '--auto-map-bindings',
           '--auto-map-locations', f'-DOPENGL={opengl}', '-S',
           'vert' if stage == 'VS' else 'frag', '-e', entry, str(src), '-o', str(output)]
    run = subprocess.run(cmd, capture_output=True, text=True)
    if run.returncode or 'WARNING:' in run.stdout + run.stderr:
        sys.exit(f'{src.stem}, OPENGL={opengl}, {stage} {entry}:\n{run.stdout}{run.stderr}')
    return output


if __name__ == '__main__':
    validator = sys.argv[1] if len(sys.argv) > 1 else 'glslangValidator'
    count = 0
    with tempfile.TemporaryDirectory() as work:
        for name in ('sky', 'skylight', 'weather', 'snow', 'vostok_post'):
            src, entries = extract(name, work)
            for opengl in (0, 1):
                for stage, entry in sorted(entries):
                    compile_entry(src, stage, entry, opengl, validator)
                    count += 1
            print(f'{name}: {len(entries)} distinct entries x 2 preprocessor branches')
    print(f'PASS {count} HLSL entry checks (SPIR-V frontend only, not MGFX / DX11 / OpenGL)')
