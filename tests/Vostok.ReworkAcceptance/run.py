#!/usr/bin/env python3
"""Regenerate the measured offline atlas. Run from any directory. No game install.
Only publish after every core measurement succeeds; never manufacture live data.
"""
import argparse
import hashlib
import json
import os
from pathlib import Path
import platform
import subprocess
import sys
import tempfile
import xml.etree.ElementTree as ET

ROOT=Path(__file__).resolve().parents[2]
TEST=Path('tests')
HERE=TEST/'Vostok.ReworkAcceptance'
VERSION='1.15.40.0'
BASE='15949e4a6b1a6604cd184c0d7c2790d22fb54bf1'
TREE='29656d6e76bb5b69539e469d0865fd89d037e3e7'
# Keep the frozen evidence usable from a public-base clone with a combined patch;
# an intermediate, unpublished integration commit is NOT a prerequisite.
FROZEN_SHA256='427ddc1727f573742f51f5dc38a9b54e257c4881a97a378e44047121529baf22'
FROZEN=Path('docs/telemetry/baseline_before.json')
PCURRENT=sys.executable
LOG=[]


def git(*args):
    return subprocess.check_output(['git',*map(str,args)],cwd=ROOT)


def sha(data):return hashlib.sha256(data).hexdigest()


def command(argv,env,stage,temporary):
    args=list(map(str,argv))
    printable=[('python' if s==PCURRENT else s.replace(str(temporary),'<temp>')) for s in args]
    print('+',' '.join(printable),flush=True)
    subprocess.run(args,cwd=ROOT,env=env,check=True)
    LOG.append({'stage':stage,'argv':printable,'exit':0})


def runtime(env,tmp,project,jsonpath,props=(),side=None,legacy=False,args=None,mode=None):
    proj=TEST/project
    cmd=['dotnet','build',proj,'-c','Release','-m:1','-nr:false','-warnaserror','--nologo',
         '-p:UseSharedCompilation=false','-p:NuGetAudit=false',f'-p:GameVersion={VERSION}',*props]
    command(cmd,env,project,tmp)
    binary=proj/'bin'/'Release'
    if side:binary=binary/VERSION/side
    if mode:binary=binary/mode
    if legacy:binary=binary/'true'
    binary=binary/'net8.0'/(('VostokMod'+side if side else project)+'.dll')
    tail=args if args is not None else ([jsonpath] if jsonpath else [])
    command(['dotnet',binary,*tail],env,project,tmp)
    if jsonpath:return json.loads(jsonpath.read_text())


def before(env,tmp):
    # Restore only linked source files, as bytes, from the pinned commit.
    snapshot=tmp/'baseline'/'Source'/'Shared'
    inputs=['Core/Vec2.cs',*('Weather/'+n+'.cs' for n in ('SnowVolume','SnowPhysics','WeatherState','PolarSky',
                                          'WeatherAirflow','WeatherGrid','WeatherGeometry','SkyVisibility','WeatherLighting'))]
    for name in inputs:
        path=snapshot/name;path.parent.mkdir(parents=True,exist_ok=True)
        path.write_bytes(git('show',f'{BASE}:Source/Shared/{name}'))
    return runtime(env,tmp,'Vostok.SnowContinuity',tmp/'before.json',
        [f'-p:SourceRoot={snapshot}','-p:LegacyCapture=true'],legacy=True)


def digest_tree(roots):
    entries=[]
    for base in roots:
        for p in (ROOT/base).rglob('*'):
            rel=p.relative_to(ROOT)
            if set(rel.parts)&{'bin','obj','__pycache__','.git'} or not p.is_file():continue
            if p.suffix.lower() not in {'.cs','.csproj','.proj','.py','.fx'}:continue
            entries.append((str(rel.as_posix()),sha(p.read_bytes())))
    lines=''.join(f'{digest}  {name}\n' for name,digest in sorted(entries))
    return {'files':len(entries),'sha256':sha(lines.encode()),'encoding':'sha256(subfile SHA256  relpath + LF, sorted by relpath); no bin/obj'}


def atlas_form(v,depth=0):
    # One row per numeric trace, not one JSON line per scalar.
    pad='  '*depth
    if isinstance(v,dict):
        return '{\n'+',\n'.join('  '+pad+json.dumps(k)+': '+atlas_form(x,depth+1) for k,x in v.items())+'\n'+pad+'}'
    if isinstance(v,list) and v and isinstance(v[0],(dict,list)):
        return '[\n'+',\n'.join('  '+pad+(json.dumps(x,ensure_ascii=False,allow_nan=False,separators=(',',':'))
            if isinstance(x,list) or (isinstance(x,dict) and 'tick' in x) else atlas_form(x,depth+1)) for x in v)+'\n'+pad+']'
    return json.dumps(v,allow_nan=False,ensure_ascii=False,separators=(',',':'))


def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--out',type=Path,default=ROOT/'docs/telemetry/after_rework.json')
    parser.add_argument('--require-live',action='store_true',help='Release gate, not a way to turn an offline run into SP/MP or visual evidence.')
    opts=parser.parse_args()
    if opts.require_live:
        print('BLOCKED: offline runner cannot certify live release. Supply independent DX11 + OpenGL MGFX v8,'
              ' attributable map/prefab, pinned pass pairs and SP/Hybrid MP evidence. See AGENTS.md; no live passes are inferred.',file=sys.stderr)
        return 2
    if opts.out.resolve()==(ROOT/FROZEN).resolve():raise ValueError('frozen baseline must not be overwritten')
    if git('rev-parse',BASE+'^{tree}').decode().strip()!=TREE:raise ValueError('wrong baseline tree')
    if sha((ROOT/FROZEN).read_bytes())!=FROZEN_SHA256:raise ValueError('changed frozen baseline receipt')
    manifest=ET.parse(ROOT/'filelist.xml').getroot()
    if manifest.get('gameversion')!='1.15.33.2':raise ValueError('do not silently retarget shipping manifest')
    env=dict(os.environ,PYTHONDONTWRITEBYTECODE='1',DOTNET_CLI_TELEMETRY_OPTOUT='1',DOTNET_NOLOGO='1')
    env.setdefault('LIBGL_ALWAYS_SOFTWARE','1')
    # Optional certified local feed; ordinary NuGet restore is the default.
    if env.get('VOSTOK_NUGET_SOURCE'):env['RestoreSources']=env['VOSTOK_NUGET_SOURCE']
    with tempfile.TemporaryDirectory(prefix='vostok-accept-') as name:
        tmp=Path(name)
        legacy=before(env,tmp)
        snow=runtime(env,tmp,'Vostok.SnowContinuity',tmp/'snow.json')
        light_file=tmp/'light.json'
        command([PCURRENT,HERE/'light.py','.',light_file],env,'light',tmp)
        light=json.loads(light_file.read_text())
        truck=runtime(env,tmp,'Vostok.TruckAcceptance',tmp/'truck.json',side='Server')
        inspector=runtime(env,tmp,'Vostok.InspectAcceptance',tmp/'inspector.json')
        field_path=tmp/'field.json'
        field=runtime(env,tmp,'Vostok.SnowTopologyTransfer',field_path,side='Server',args=['--weather-capture',field_path])
        # These existing assertions are deliberately not absorbed into new pass counts.
        command(['dotnet',TEST/'Vostok.SnowTopologyTransfer'/'bin'/'Release'/VERSION/'Server/net8.0/VostokModServer.dll'],
                env,'topology regression',tmp)
        for project in ('Vostok.WeatherPhysics','Vostok.TruckDynamics','Vostok.SceneAdapter','Vostok.MapScope'):
            runtime(env,tmp,project,None)
        for project,side in [('Vostok.TruckPoseStep','Server'),('Vostok.TruckSnowFx','Client')]:
            runtime(env,tmp,project,None,side=side)
        for side,mode in [('Server',None),('Client',None),('Client','SNOW_RD')]:
            props=[f'-p:BuildTarget={side}']+([f'-p:ExtraSymbols={mode}'] if mode else [])
            runtime(env,tmp,'Vostok.Lifecycle',None,props=props,side=side,mode=mode)
        for py in ('check_effects.py','check_optics.py'):
            command([PCURRENT,TEST/'Vostok.WeatherPhysics'/py],env,py,tmp)
        command([PCURRENT,'-m','unittest','discover','-s',TEST/'Vostok.VisualGate'],env,'capture validator self-tests',tmp)
    before_layers=legacy['experiment']['layer_order_far_mid_near']
    frozen=json.loads((ROOT/FROZEN).read_text())['measured_current_baseline']['frozen_camera_history_probe']['results']
    if any(row['common']!=old['common'] or abs(row['projected_max_m']-old['max_position_m'])>1e-5
           for row,old in zip(before_layers,frozen)):raise ValueError('fresh baseline capture failed to reproduce the pinned counterexample')
    doc={'schema':'vostok.systemic.after/1','baseline_sha':BASE,'baseline_tree':TREE,
        'frozen_baseline_sha256':sha((ROOT/FROZEN).read_bytes()),
        'production_input_digest':digest_tree(['Source','Shaders','Content/Vehicles/Shaders']),
        'test_input_digest':digest_tree(['tests']),
        'test_entry':'dotnet test tests/Vostok.ReworkAcceptance/Acceptance.proj --no-restore',
        'domain':'Offline production HLSL, seeded source kernels, real Farseer and controlled hooks. Do not mix with live GPU or past captures.',
        'toolchain':{'dotnet_sdk':subprocess.check_output(['dotnet','--version'],cwd=ROOT,text=True).strip(),
                     'python':platform.python_version(),'api_reference_requested':VERSION,'shipping_manifest_api':manifest.get('gameversion'),
                     'glslang_frontend':subprocess.check_output(['glslangValidator','--version'],text=True).splitlines()[0]},
        'lighting':light,'snow_before_projection_only':legacy,'snow_after':snow,'weather_field':field,'truck':truck,
        'inspector_and_camera':inspector,'commands':LOG,
        'release':{'status':'NOT_VERIFIED_LIVE','missing_evidence':[
            'Native MGFX v8 both backends, trusted client/server binaries for a full content package',
            'Original station geometry and C4310 model + prefab/wheel pivots',
            'Pinned SP and Hybrid MP daytime/night/cabin/snow/LOS frames; 60 Hz device performance',
            'Proof of runtime frame/RT ownership, F8 in the actual game, camera integration and MP/saves on this build']}}
    # Atomic replacement only on full success. A stale previous export is not proof of this run.
    opts.out.parent.mkdir(parents=True,exist_ok=True)
    with tempfile.NamedTemporaryFile('w',encoding='utf-8',dir=opts.out.parent,delete=False) as out:
        out.write(atlas_form(doc)+'\n');stage=Path(out.name)
    os.replace(stage,opts.out)
    print(f'PASS offline checks and {len(LOG)} commands, exported {opts.out}; NOT VERIFIED LIVE.')
    return 0


if __name__=='__main__':raise SystemExit(main())
