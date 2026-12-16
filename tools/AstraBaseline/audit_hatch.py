"""Audit captured SnowReview files, fail closed for absent evidence and frozen replicas."""
import json
import sys
from decimal import Decimal
from pathlib import Path


def audit(folder, multiplayer):
    def read(name):
        return json.loads((folder / (name+'.json')).read_text('utf-8-sig'), parse_float=Decimal)

    def hatches(name):
        return {r['itemId']: r for r in read(name)['hatches']}

    before, after = hatches('gates'), hatches('gates_after')
    opened = [k for k,g in after.items() if k in before and not before[k]['isOpen']
              and g['isOpen'] and g['openState'] == 1 and before[k]['maxDepth'] > 0]
    assert len(opened) == 1, 'expected one snow-covered hatch to fully open'
    key = opened[0]
    stages = ('before', 'flight', 'stream', 'after', 'settled')
    snapshots = [read('mass_'+tag) for tag in stages]
    frames = [read('hatch_'+tag) for tag in ('closed','spill','stream','open','lip','drift','settled')]
    balances = [sum(x[name] for name in ('topMass','botMass','flightMass')) for x in snapshots]
    checks = {
        'pumps_clean': all(x['pumpNetworkExceptions'] == 0 for x in frames),
        'field_available': all(x['snowReady'] and (not multiplayer or x['fieldSynced']) for x in frames),
        'revision_changed': len({x['snowRevision'] for x in frames}) > 1,
        'top_declined': snapshots[-1]['topMass'] < snapshots[0]['topMass'],
        'in_flight_observed': any(x['flightMass'] > 0 and x['flightCount'] > 0 for x in snapshots),
        'landed_observed': snapshots[-1]['botMass'] > snapshots[0]['botMass'],
        'no_residual_flight': snapshots[-1]['flightCount'] == 0 and snapshots[-1]['flightMass'] == 0,
    }
    # Report rounding at 6 decimal places is insufficient to certify sub-mg conservation.
    return dict(hatch=key, checks=checks, revisions=[x['snowRevision'] for x in frames],
                depths=[before[key]['maxDepth'],after[key]['maxDepth']],
                displayed_totals=balances, max_displayed_delta=max(abs(v-balances[0]) for v in balances),
                snapshots=dict(zip(stages,snapshots)), pass_observation=all(checks.values()))


if __name__ == '__main__':
    root = Path(sys.argv[1])
    out = {k:audit(root/k,k=='mp') for k in ('baseline','mp')}
    (root/'hatch-audit.json').write_text(json.dumps(out, indent=2, default=str)+'\n', encoding='utf-8')
    for k,data in out.items():
        print(k,data['hatch'],data['checks'],data['max_displayed_delta'])
    sys.exit(0 if all(x['pass_observation'] for x in out.values()) else 1)

