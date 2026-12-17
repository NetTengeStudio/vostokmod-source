#!/usr/bin/env python3
"""Optional local file:// smoke (Playwright + installed Chromium, never downloads a browser)."""
import argparse,json
from pathlib import Path
from playwright.sync_api import sync_playwright
ap=argparse.ArgumentParser(description=__doc__);ap.add_argument('--browser',required=True,type=Path);ap.add_argument('--page',type=Path,default=Path(__file__).resolve().parents[2]/'docs/change-visualization/lighting-v2/index.html');a=ap.parse_args()
with sync_playwright() as pw:
 b=pw.chromium.launch(executable_path=str(a.browser.resolve()),headless=True,args=['--disable-background-networking'])
 errors=[];web=[];ctx=b.new_context(offline=True)
 ctx.on('request',lambda r:web.append(r.url) if r.url.startswith(('http:','https:')) else None)
 p=ctx.new_page();p.on('pageerror',lambda e:errors.append(str(e)));p.goto(a.page.resolve().as_uri())
 pairs=p.evaluate('window.LightingV2Measured.pairs'); assert len(pairs)==p.locator('#cases option').count()
 for i,rec in enumerate(pairs):
    p.select_option('#cases',str(i));p.wait_for_function('document.querySelector("#a").complete && document.querySelector("#b").complete')
    for el,name in (('a',rec['a']),('b',rec['b'])):
        assert p.locator('#'+el).evaluate('(el)=>[el.naturalWidth,el.naturalHeight,el.src.split("/").pop()]')[0]>0
        assert p.locator('#'+el).evaluate('el=>el.src.split("/").pop()')==name
    assert p.locator('#name').inner_text()==rec['title']
    assert p.locator('#a').evaluate('el=>el.naturalWidth+"/"+el.naturalHeight')==p.locator('#b').evaluate('el=>el.naturalWidth+"/"+el.naturalHeight')
 p.select_option('#scale','zoom');assert p.locator('#viewer').get_attribute('data-scale')=='zoom'
 p.locator('#wipe').fill('23');assert p.locator('#pct').inner_text()=='23%'
 stages=p.evaluate('window.LightingV2Measured.stages');assert p.locator('#stages a').count()==len(stages)
 for path,_ in stages:assert (a.page.resolve().parent/'plates'/path).is_file()
 assert not web and not errors,(web,errors);assert p.locator('header').is_visible()
 assert 'Белая карта: штатный gate FAIL' in p.inner_text('header')
 print(f'PASS offline file:// in Chromium {b.version}: {len(pairs)} A/B pairs decoded, registered sizes, {len(stages)} stages, controls; 0 network requests, 0 JS errors. No game runtime.')
 b.close()
