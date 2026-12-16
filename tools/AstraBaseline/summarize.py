"""Summarize bounded Vostok profiler exports. Use only frames entirely inside marks."""
import csv
import json
import math
import statistics
import sys
from pathlib import Path


def stats(xs):
    n = len(xs)
    return dict(n=n, avg=round(statistics.fmean(xs), 6),
                p95=round(sorted(xs)[math.ceil(.95 * n) - 1], 6), maximum=round(max(xs), 6))


def analyze(folder):
    env = json.loads((folder/'environment.json').read_text('utf-8-sig'))
    with (folder/'frames.csv').open(encoding='utf-8-sig') as source:
        rows = list(csv.DictReader(source))
    with (folder/'trace.json').open(encoding='utf-8-sig') as source:
        trace = json.load(source)
    assert rows and trace['frequency'] > 0
    assert trace['invalidScopes'] == trace['excludedThreads'] == 0
    assert all(int(b['frame']) == int(a['frame'])+1 for a,b in zip(rows, rows[1:]))
    name = env['scenario']
    if name.startswith('astra_'):
        tag = name[6:]
        marks = {x['name']: x['at'] for x in env['marks']}
        start, stop = marks[tag], marks[tag+'_end']
        assert int(rows[0]['endTicks']) <= start < stop, 'capture head overwritten'
        assert int(rows[-1]['endTicks']) >= stop, 'capture stopped before end mark'
        rows = [b for a,b in zip(rows,rows[1:]) if int(a['endTicks']) >= start and int(b['endTicks']) <= stop]
        assert len(rows) >= 10 and 'DirectSetDataCalls' in rows[0]
    duration = sum(float(r['fullIntervalMs']) for r in rows)/1000
    out = dict(pid=env['process'], scenario=name, samples=len(rows), seconds=duration,
               missing=env['missing'], events_overwritten=trace['overwrittenEvents'],
               errors=sum(int(r['Errors']) for r in rows))
    for k in ('SentBytes', 'ReceivedBytes'):
        out[k+'_per_sec'] = sum(int(r[k]) for r in rows)/duration
    for key in ('fullIntervalMs','allocatedProcessBytes','DirectDrawCalls','DirectSetDataCalls'):
        if key in rows[0]:
            out[key] = stats([float(r[key]) for r in rows])
    # Never add parent and child timings. Each zone can have multiple calls per frame.
    for key in rows[0]:
        if not key.endswith('TotalMs'):
            continue
        zone = key[:-7]
        calls = sum(int(r[zone+'Calls']) for r in rows)
        if not calls:
            continue
        out[zone] = dict(calls=calls, ms=stats([float(r[key]) for r in rows]),
                         exclusive_bytes=stats([int(r[zone+'ExclusiveAllocated']) for r in rows]))
    return out


if __name__ == '__main__':
    root = Path(sys.argv[1])
    result = {d.name: analyze(d) for d in sorted(root.iterdir())
              if d.is_dir() and (d/'frames.csv').exists()}
    assert result
    (root/'profile-summary.json').write_text(json.dumps(result, indent=2)+'\n', encoding='utf-8')
    for key, info in result.items():
        print(key, info['scenario'], info['samples'], 'frames, errors', info['errors'])
        for zone in ('Weather', 'Skylight', 'SnowDraw', 'Airflow', 'SnowNetwork'):
            if zone in info:
                print(zone, info[zone])

