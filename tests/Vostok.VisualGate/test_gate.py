"""Contract tests with tiny generated arrays (explicitly not game captures)."""
import contextlib
import io
import json
from pathlib import Path
import tempfile
import unittest
import uuid

import numpy as np
from PIL import Image
import visual_gate as g


class Gate(unittest.TestCase):
    def setUp(self):
        self.temp=tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root=Path(self.temp.name)
        self.a=self.root/'a'; self.b=self.root/'b'
        self.game=self.root/'game.dll'; self.client=self.root/'client.dll'
        self.game.write_bytes(b'UNIT TEST'); self.client.write_bytes(b'UNIT TEST mod')
        (self.root/'Shaders').mkdir()
        for name in ('sky','skylight','snow','weather'):
            (self.root/'Shaders'/f'{name}_opengl.mgfxo').write_bytes(b'MGFX\x08\x00' + b'UNIT TEST ONLY' + name.encode())
        self.pins=g.pin(self.game,self.client,self.root,'opengl')
        self.pfile=self.root/'pins.json'; self.pfile.write_text(json.dumps(self.pins))
        self.base=dict(self.pins, source='Barotrauma.DrawMap/SNOW_RD', schema=1, session=str(uuid.uuid4()),
                       clientMvid=str(uuid.uuid4()), gameMvid=str(uuid.uuid4()), map='unit test',
                       inRound=True,hostRunning=True,paused=True,guiBlocked=False,gameVersion='1.15.40.0',
                       roundEpoch=2,admittedUpdate=5,snowVerifiedTick=0)
        self.bundle(self.a,1); self.bundle(self.b,2)

    def bundle(self,root,frame,dx=0,zoom=1,slip=0,angle=False):
        root.mkdir(exist_ok=True)
        s=96; x, y = np.meshgrid(np.arange(s)+.5,np.arange(s)+.5)
        rows=[]
        for stage in g.STAGES:
            raw=stage==g.POWER
            f=root/(stage+('.rgba16f' if raw else '.png'))
            if raw:
                f.write_bytes(np.zeros((s,s,4),dtype='<f2').tobytes())
            else:
                img=np.full((s,s,4),38,dtype='uint8'); img[:,:,3]=255
                if stage==g.MASK:
                    xx=(x-48)/zoom + dx + slip; yy=(48-y)/zoom
                    img[:,:,:]=0; img[:,:,0]=((abs(xx)<14)&(abs(yy)<13))*255
                if angle and stage==g.FOG1:
                    img[40:76,50:82,:3]=150
                Image.fromarray(img).save(f)
            rows.append(dict(Name=stage,Format='HalfVector4' if raw else 'Color',
                        IsContentLost=False,Width=s,Height=s,FileSha256=g.digest(f)))
        stamp=dict(self.base, frame=frame,screen=[s,s],basis=[dx,0,48,48,100*zoom,0,0,-100*zoom])
        (root/'gpu_probe.json').write_text(json.dumps(dict(capture=stamp,stages=rows,overlays=dict(overlayActive=False,
            crewOwnsWorld=False,opticsThermal=False,opticsMode=0,screenFadeToBlack=0.,blinkDarkness=0.))))

    def code(self,motion='locked'):
        with contextlib.redirect_stdout(io.StringIO()),contextlib.redirect_stderr(io.StringIO()):
            return g.main(['pair',str(self.a),str(self.b),'--pins',str(self.pfile),'--motion',motion,'--roi','.2,.2,.8,.8'])

    def edit(self,fn):
        f=self.b/'gpu_probe.json'
        data=json.loads(f.read_text()); fn(data); f.write_text(json.dumps(data))

    def test_locked(self):
        self.assertEqual(self.code(),0)

    def test_panned_world_aligned(self):
        self.bundle(self.b,2,dx=8)
        self.assertEqual(self.code('pan'),0)

    def test_zoom_world_aligned(self):
        self.bundle(self.b,2,zoom=1.25)
        self.assertEqual(self.code('zoom'),0)

    def test_sticky_screen_mask(self):
        self.bundle(self.b,2,dx=8,slip=-8)
        self.assertEqual(self.code('pan'),2)

    def test_two_dimensional_seam(self):
        self.bundle(self.b,2,angle=True)
        self.assertEqual(self.code(),2)
        a=np.full((64,64),100.,dtype='f4'); a[11:42,17:48]+=18
        s=g.signal(a)
        self.assertGreaterEqual(s['vertical'][0],30); self.assertGreaterEqual(s['horizontal'][0],30)

    def test_reject_1d(self):
        with self.assertRaises(ValueError): g.signal(np.ones((1,96)))

    def test_subject_soft_center_not_seam(self):
        y,x=np.ogrid[-1:1:99j,-1:1:99j]; core=40*np.exp(-4*(x*x+y*y))
        s=g.signal(core)
        self.assertGreater(s['centreMinusRing'],20); self.assertEqual(s['vertical'][0],0)

    def test_grain_is_not_central_lift(self):
        yy,xx=np.indices((96,96)); f=((xx+yy)%2)*6.
        s=g.signal(f)
        self.assertGreater(s['highpassRms'],5); self.assertLess(abs(s['centreMinusRing']),4)

    def test_stale_file(self):
        with (self.b/(g.FINAL+'.png')).open('ab') as f: f.write(b'different')
        self.assertEqual(self.code(),3)

    def test_missing_stage(self):
        self.edit(lambda d:d['stages'].pop(0))
        self.assertEqual(self.code(),3)

    def test_wrong_game_or_tick_or_origin(self):
        for k,v in [('gameVersion','1.15.33.2'),('admittedUpdate',77),('frame',1),
                    ('source','offscreen GLSL'),('guiBlocked',True),('clientMvid',str(uuid.uuid4()))]:
            with self.subTest(k=k):
                self.bundle(self.b,2); self.edit(lambda d:d['capture'].__setitem__(k,v))
                self.assertEqual(self.code(),3)

    def test_wrong_build(self):
        self.pfile.write_text(json.dumps(dict(self.pins,clientSha256='00'*32)))
        self.assertEqual(self.code(),3)

    def test_wrong_backend_envelope(self):
        with self.assertRaises(ValueError):
            f=self.root/'Shaders'/'sky_opengl.mgfxo'
            f.write_bytes(b'MGFX\x08\x01' + b'UNIT TEST ONLY')
            g.pin(self.game,self.client,self.root,'opengl')

    def test_half_nan_still_rejected_even_with_matching_hash(self):
        f=self.b/(g.POWER+'.rgba16f')
        with f.open('r+b') as out: out.write(np.array([np.nan],dtype='<f2').tobytes())
        def set_hash(d):
            next(row for row in d['stages'] if row['Name']==g.POWER)['FileSha256']=g.digest(f)
        self.edit(set_hash)
        self.assertEqual(self.code(),3)


if __name__ == '__main__':
    unittest.main()
