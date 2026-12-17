#!/usr/bin/env python3
"""Replay source contracts, compiled code, actual portable VS+PS and explicit negative controls. Never deploys the game."""
from pathlib import Path
import argparse,datetime,hashlib,json,os,shutil,subprocess,sys,tempfile
os.environ.setdefault('LP_NUM_THREADS','2')
os.environ['OPENBLAS_NUM_THREADS']='1'
from gpu import GPU,ROOT,need,run,digest
from population import population
from receivers import receivers
from registered_sky_flakes import registered_sky_flakes
from flakes import *
LOCK='7953a03bb121c451785842b653a53eeffcff3d98b636832dfe1d046dce3c525c'
CASES={'copy':copy_identity,'binding':composition_binding,'receiver_and_practicals':receivers,'roof_7':roof,'haze_12':haze,'sky_only':sky,'flake_cards_only':flakes,'population_1_5_dark':population,'registered_sky_experiment':registered_sky_flakes,'diagonal_and_transport':beam_optics,'photometry':photometry,'bloom':bloom,'egl_lifecycle':lifecycle}
NEG={'offscreen':('copy','copy-raster pixels'), 'all-white':('copy','copy-raster pixels'),'all-black':('copy','copy-raster pixels'),'wrong-transform':('copy','copy-raster pixels'),
     'swap-slot':('copy','hardware slot mismatch'),'swap-inputs':('binding','compose-binding'),'flat-sky':('sky_only','sky-only flat/overbright'),'no-flakes':('flake_cards_only','no-flakes:'),
     'stair-roof':('roof_7','roof material edge failed'),'stair-beam':('diagonal_and_transport','stair-beam:')}
def invoke(name,g,work,out):
    fn=CASES[name]
    if name in ('copy','binding','egl_lifecycle'):return fn(g)
    if name in ('sky_only','bloom'):return fn(g,out)
    return fn(g,work,out)
def portable(root,work,out,branch):
    with tempfile.TemporaryDirectory(prefix='vostok-source-shaders-') as td:
        g=GPU(root,td,branch,fixtures=work)
        try:
            rows={}
            for name in CASES:
                rows[name]=invoke(name,g,work,out);print('MEASURED' if name=='flake_cards_only' else 'PASS',f'OPENGL={branch}',name,flush=True)
            receipts=[]
            for (fx,name),q in sorted(g.programs.items()):
                need(q.draws>0 and q.raster_count>0,'unexecuted/no-raster '+fx+'/'+name)
                receipts.append(dict(effect=fx,technique=name,layout=q.layout,vs=q.stages[0].entry,ps=q.stages[1].entry,profiles=[x.profile for x in q.stages],
                    translated_SPIRV_stage_sha256=[x.sha for x in q.stages],draws=q.draws,raster_samples=q.raster_count,actual_FBO_extents=sorted(q.extents),
                    live_samplers={n:[v[1],v[2]] for n,v in q.sampler.items()},live_uniforms=sorted(q.values)))
            need(set(g.programs)==set(g.spec)|{('weather','ApertureFlakes')},'not every shipping V2 technique was linked/drawn')
            return dict(openGL_FX_source_branch=branch,context={k:g.g.info[k] for k in ('GL_VENDOR','GL_RENDERER','GL_VERSION')},techniques=receipts,tests=rows)
        finally:g.close()
def negatives(root,work):
    records=[]
    for mutation,(name,why) in NEG.items():
        with tempfile.TemporaryDirectory(prefix='vostok-mutant-') as tmp:
            g=GPU(root,tmp,0,mutation,fixtures=work)
            try:
                invoke(name,g,work,None)
            except AssertionError as e:
                if why not in str(e):raise AssertionError(f'wrong failure, mutant {mutation}: {e}; expected {why}') from e
                print('REJECT mutation:',mutation,':',e,flush=True);records.append(dict(mutation=mutation,rejected_by=name,reason=str(e),scratch_only=True))
            else:raise AssertionError('live mutant survived '+mutation)
            finally:g.close()
    return records
def command(args,cwd,env=None):
    print('+',' '.join(map(str,args)),flush=True);subprocess.run(list(map(str,args)),cwd=cwd,check=True,env=env)
def managed(root,work,existing):
    paths=[];test=root/'tests/Vostok.CompileCheck';ver='1.15.40.0'
    opt=['-c','Release','-p:NuGetAudit=false','-p:UseSharedCompilation=false']
    for side in ('Client','Server'):
        for sym in ('','SNOW_RD'):
            args=['dotnet','build',test,'--nologo','-m:1','-warnaserror',*opt,'-p:GameVersion='+ver,'-p:BuildTarget='+side,'-p:ExtraSymbols='+sym]
            if not existing:command(args,root)
            p=test/'bin/Release'/ver/side/sym/'net8.0'/('VostokMod'+side+'.dll');need(p.exists(),'missing actual compiled binary '+str(p));paths.append(p)
    command(['dotnet','run','--project',root/'tests/LightingV2/Practical',*opt,'-p:SourceRootPath='+str(root/'Source'),'--',root,work/'civilian-fixtures'],root)
    command(['dotnet','run','--project',ROOT/'tests/LightingV2/Batch',*opt,'-p:SourceRootPath='+str(root/'Source'),'--',work],root)
    command(['dotnet','run','--project',ROOT/'tests/LightingV2/Managed',*opt,'--',work,*paths],root)
    # Calls real Harmony transpilers against real reference IL; asserts the native
    # multiply, untouched LOS, disabled branch, and unique map/backdrop sites.
    command(['dotnet','run','--project',root/'tests/Vostok.EngineIL',*opt,'-p:GameVersion='+ver,'--',paths[0],paths[2]],root)
    m=json.loads((work/'managed.json').read_text());m['actual_compiled_flake_mode_processes']=[]
    for label,flag,ex in [('absent',None,1),('false','true',1),('enabled','1',2)]:
        env=dict(os.environ);env.pop('VOSTOK_EXPERIMENTAL_BACKLIT_FLAKES',None)
        if flag is not None:env['VOSTOK_EXPERIMENTAL_BACKLIT_FLAKES']=flag
        dest=work/('mode-'+label+'.json')
        command(['dotnet','run','--no-build','--project',ROOT/'tests/LightingV2/Managed',*opt,'--','--flake-mode',paths[1],str(ex),dest],root,env)
        m['actual_compiled_flake_mode_processes'].append(json.loads(dest.read_text()))
    return m
def sources(root):
    paths=set()
    for pat in ['Source/Rendering/LightingV2/**/*.cs','Shaders/LightingV2/*','Source/Debug/LightingInspectorV2*.cs','Content/Vehicles/LightingV2/*.xml',
                'Source/Client/Weather/Weather*.cs','Source/Client/Weather/VostokWeatherBatch.cs','Source/Shared/Weather/**/*.cs','Shaders/weather.fx','Source/Client/Diagnostics/InspectorModule.cs',
                'Source/Client/Core/VisualSettings.cs','Source/Client/Rendering/VostokPostProcess.cs','tests/Vostok.CompileCheck/Vostok.CompileCheck.csproj','docs/LIGHTING_V2_CONTRACT.md']:
        paths.update(x for x in root.glob(pat) if x.is_file())
    return {p.relative_to(root).as_posix():digest(p.read_bytes()) for p in sorted(paths)}
def harness(root):
    folder=root/'tests/LightingV2'
    return {f.relative_to(root).as_posix():digest(f.read_bytes()) for f in sorted(folder.rglob('*')) if f.is_file() and
       not set(f.relative_to(folder).parts)&{'bin','obj','__pycache__'} and f.suffix in ('.cs','.csproj','.py','.png')}
def dump(obj,path):
    path.parent.mkdir(parents=True,exist_ok=True);data=json.dumps(obj,ensure_ascii=False,indent=2,allow_nan=False,default=lambda v:v.item() if hasattr(v,'item') else v.tolist())+'\n'
    tmp=path.with_suffix(path.suffix+'.tmp');tmp.write_text(data);os.replace(tmp,path)
def main():
    parser=argparse.ArgumentParser(description=__doc__);parser.add_argument('--repo',type=Path,default=ROOT)
    parser.add_argument('--artifacts',type=Path,required=True,help='external scratch dir for stage PNGs, raw packed vertices and JSON');parser.add_argument('--after',type=Path,help='explicit optional telemetry destination; otherwise in scratch')
    parser.add_argument('--use-existing-assemblies',action='store_true',help='only after a verified, current four-build matrix on the SAME sources')
    parser.add_argument('--release',action='store_true',help='also require native captures/launcher. These are never inferred from offline results; exit 2 if blocked.')
    args=parser.parse_args();root=args.repo.resolve();work=args.artifacts.resolve();need(not work.is_relative_to(root),'artifacts belong in scratch outside the tracked checkout')
    work.mkdir(parents=True,exist_ok=True);capture=tempfile.TemporaryDirectory(prefix='passes-current-',dir=work);st=Path(capture.name)
    need(digest((root/'docs/LIGHTING_V2_CONTRACT.md').read_bytes())==LOCK,'frozen contract mismatch')
    files=sources(root);data=dict(schema='vostok.lighting_v2.after/2',recorded_utc=datetime.datetime.now(datetime.timezone.utc).isoformat(),
       pinned_v1='5039d69214602b8c4152ecf5087879205fb76983',pinned_engine='0d8280eb1305f7d96fe48b6192d1a4e09bf0067c',contract_sha256=LOCK,
       candidate_source_sha256=files,test_harness_fixture_sha256=harness(ROOT),source_set_sha256=digest(json.dumps(files,sort_keys=True).encode()),frontend=run(['glslangValidator','--version']).splitlines()[0],
       synthetic_rig=dict(fixed_EV=0,dither_seed=17,weather_time_advancement=0,scene_input='documented per-test physical crops/fixtures; no historical paired mod build',transfer='IEC sRGB / RGBA8 final, FP16 private major passes, point/linear/wrap per reflected pass',
       projection='UPPER_LEFT, D3D zero-to-one depth; UV=(0,0) top left; stable fixed world origin metres [0,0]',actual_game_map_and_mesh=None))
    data['managed']=managed(root,work,args.use_existing_assemblies)
    # Compare reflection of the real compiled host manifest (incl. Extend partials) to
    # the independent shader ABI oracle BEFORE asserting linked shader acceptance.
    from gpu import abi
    host={(v['Fx'],v['Technique']):(v['Layout'],set(v['Textures'].split()),set(v['Values'].split())) for v in data['managed']['host_effect_schema']}
    oracle={key:(spec[0],set(spec[1].split()),set(spec[2].split())) for key,spec in abi(root).items()}
    need(host==oracle,'actual compiled C# host resource manifest differs from the shader/raster contract')
    data['branches']=[portable(root,work,st if b==0 else None,b) for b in (0,1)]
    data['negative_controls']=negatives(root,work)
    data['artifact_png_sha256']={p.name:digest(p.read_bytes()) for p in sorted(st.glob('*.png'))}
    # Repeated use of the scratch dir must never attach an old unrendered PNG.
    published=work/'passes';published.mkdir(exist_ok=True)
    for name in data['artifact_png_sha256']:shutil.copyfile(st/name,published/name)
    capture.cleanup()
    data['release']=dict(status='NO-GO / BLOCKED',actual_game_DX11_MGFX_v8_loaded=None,actual_game_DesktopGL_MGFX_v8_loaded=None,
      actual_game_native_lightmap_los_formats_and_effective_samplers=None,actual_client_map_mesh_capture_MVID=None,SP_Hybrid_MP=None,capability_fallback_on_real_device=None,
      real_device_reset_and_partial_failure=None,managed_B_per_game_frame=None,real_GPU_private_bytes=None,real_pass_gpu_ms=None,real_frame_p50_p95_p99_ms=None,
      actual_FPS=None,real_final_game_frame_and_slow_pan_recording=None,reason='No packaged MGFX v8/retail maps and matched native game runner in this source-only gate. EGL shader translation and managed logical handles cannot sign off game performance or appearance.')
    pop=[row for branch in data['branches'] for row in branch['tests']['population_1_5_dark']['cases']]
    regressions=[{'tick':r['tick'],'plate':n,'old':v['legacy_fraction_abs_delta_ge2'],'new':v['new_fraction_abs_delta_ge2']} for r in pop for n,v in r['cards'].items() if v['new_fraction_abs_delta_ge2']+1e-8<v['legacy_fraction_abs_delta_ge2']]
    data['population_gate']={'status':'FAIL' if regressions else 'PASS','criterion':'paired visible fraction |delta Yprime| >=2 must not decrease on either original unscaled archived sky crop or on fixed night control at any of the three deterministic ticks','regressions':regressions}
    failed=[]
    for br in data['branches']:
        for row in br['tests']['flake_cards_only']['cards']:
            if row['plate'].startswith('card-') and row['median_abs_delta_Yprime_centre_codes'] < 1.999:
                failed.append(dict(fx_branch=br['openGL_FX_source_branch'],plate=row['plate'],tick=row['tick'],median_abs_delta_codes=row['median_abs_delta_Yprime_centre_codes'],centre_pixels=row['centre_pixels']))
    data['default_optical_gate']={'status':'FAIL' if failed else 'PASS','selected_mode':1,'criterion':'real nonblank isolated coverage ~0.1: median absolute Yprime delta >=2 on every specified dark and bright plate','failing_trials':failed}
    data['research_only']={'option':'VOSTOK_EXPERIMENTAL_BACKLIT_FLAKES=1','required_input':'verified private Sky, not background/scene/LightMap','mode':2,'does_not_satisfy_default_gate':True,'unknown_or_occluding_foreground_may_lose_contrast':True}
    data['aggregate_offline_gate']='FAIL' if regressions or failed else 'PASS'
    need(files==sources(root),'candidate source changed while measuring')
    after=(args.after or work/'lighting_v2_after.json').resolve();dump(data,after)
    if regressions:
        print('FAIL genuine production snow-population contrast. The successful isolated card gate is not proof of #1/#5. Saved all evidence:',after)
        return 1
    if failed:
        print('FAIL default optics (mode 1): mandatory isolated-snow contrast misses '+', '.join(sorted({r['plate'] for r in failed}))+'. Mode 2 is explicit research only, not a substitute. See individual managed/GPU PASS gates. Native release BLOCKED. Evidence:',after)
        return 1
    print('PASS portable+managed Lighting V2. Release/visual signoff: NO-GO. Telemetry:',after)
    return 2 if args.release else 0
if __name__=='__main__':raise SystemExit(main())
