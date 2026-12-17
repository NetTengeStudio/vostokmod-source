"""Reproducible, offline-after-restore compatibility checks. No game deployment."""
from argparse import ArgumentParser
from hashlib import sha256
from pathlib import Path
import subprocess
import sys

ROOT = Path(__file__).resolve().parents[2]
CHECK = Path('tests/Vostok.CompileCheck')
VERSIONS = ('1.15.33.2', '1.15.38.1', '1.15.40.0')


def run(*args):
    print('+', *args, flush=True)
    subprocess.run([str(x) for x in args], cwd=ROOT, check=True)


def build(project, version, side, diagnostic=False):
    mode = ['-p:ExtraSymbols=SNOW_RD'] if diagnostic else []
    run('dotnet', 'build', project, '-c', 'Release', '-warnaserror', '--nologo', '-m:1',
        '-p:UseSharedCompilation=false', f'-p:GameVersion={version}', f'-p:BuildTarget={side}', *mode)
    path = project / 'bin' / 'Release' / version / side
    if diagnostic:
        path /= 'SNOW_RD'
    dll = path / 'net8.0' / ('VostokMod' + side + '.dll')
    print(sha256((ROOT / dll).read_bytes()).hexdigest(), dll, flush=True)
    return dll


def main():
    parser = ArgumentParser(description=__doc__)
    parser.add_argument('--game', choices=VERSIONS, help='Only run one API version.')
    parser.add_argument('--optics', action='store_true', help='Also check HLSL and offscreen EGL. No MGFX.')
    args = parser.parse_args()
    run('dotnet', '--version')
    for test in ('SceneAdapter', 'WeatherPhysics'):
        run('dotnet', 'run', '--project', 'tests/Vostok.' + test, '-c', 'Release')
    for version in (args.game,) if args.game else VERSIONS:
        run('dotnet', 'run', '--project', 'tests/Vostok.TruckDynamics', '-c', 'Release', f'-p:GameVersion={version}')
        for diagnostic in (False, True):
            client = build(CHECK, version, 'Client', diagnostic)
            server = build(CHECK, version, 'Server', diagnostic)
            run('dotnet', 'run', '--project', 'tests/Vostok.EngineIL', '-c', 'Release',
                f'-p:GameVersion={version}', '--', client, server)
        run('dotnet', build(Path('tests/Vostok.TruckField'), version, 'Server'))
        run('dotnet', build(Path('tests/Vostok.Prediction'), version, 'Client'))
    if args.optics:
        for checker in ('check_effects.py', 'check_optics.py'):
            run(sys.executable, Path('tests/Vostok.WeatherPhysics') / checker)
    print('PASS requested offline checks. No native game, network, MGFX or live GPU acceptance implied.')


if __name__ == '__main__':
    main()
