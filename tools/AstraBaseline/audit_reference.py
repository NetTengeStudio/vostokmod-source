"""Audit the supplied reference model without modifying it. Python 3.10+."""
import argparse
import hashlib
import json
import runpy
import sys
import traceback
from pathlib import Path


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('model', type=Path)
    parser.add_argument('out', type=Path)
    parser.add_argument('--compare', action='store_true', help='Compare four net[0-3].json files in out to results.json')
    args = parser.parse_args()
    if not __debug__:
        raise RuntimeError('Assertions required')
    args.out.mkdir(exist_ok=True, parents=True)
    spec = args.model
    report = {'model_sha256': hashlib.sha256(spec.read_bytes()).hexdigest()}
    if args.compare:
        fixtures = json.loads(spec.with_name('results.json').read_text('utf-8-sig'))
        assert len(fixtures) == 4
        report['replays'] = []
        for i, expected in enumerate(fixtures):
            data = json.loads((args.out / f'net{i}.json').read_text('utf-8-sig'))
            assert data == expected
            assert data['max_wire_bytes'] <= 1024
            assert len(data['clients']) == 16 and data['final_tick'] == 3600
            assert all(p['hash'] == data['sha256'] for p in data['clients'])
            report['replays'].append(dict(seed=data['seed'], max_client_Bps=max(
                p['s2c_Bps']+p['c2s_Bps'] for p in data['clients']),
                s2c_Bps=data['total_down_Bps'], max_NIC_ms=data['max_queue_delay_ms'],
                max_aligned_p95_excess_ms=max(p['aligned_p95_excess_ms'] or 0 for p in data['clients'])))
    # Place everybody within the same 8 m strip on the original map.
    # Preserve the input generator, original wire format, loss and budget checks.
    for case in ('near', 'near_loss10'):
        m = runpy.run_path(str(spec))
        profiles = m['PROFILES']
        profiles[:] = [(rtt, jitter, 0.1 if case == 'near_loss10' else loss, 220)
                       for rtt, jitter, loss, _ in profiles]
        cls = m['Network']
        send = cls.emit
        observation = {}
        observed_network = None
        def observe(self, i, data, release):
            nonlocal observed_network
            observed_network = self
            observation.update(client=i, release_ms=release, tokens=self.token[i],
                wire=len(data)+47, spent=self.spent, kind=data[0], queue_ms=self.max_q)
            return send(self, i, data, release)
        cls.emit = observe
        try:
            result = m['run'](20261212)
            report[case] = {'pass': True, 'Bps': result['total_down_Bps']}
        except AssertionError as error:
            source = traceback.extract_tb(error.__traceback__)[-1]
            if observed_network and source.line and 'total/60' in source.line:
                duration = m['END'] / m['HZ']
                observation['s2c_Bps'] = sum(sum(d.values()) for d in observed_network.down)/duration
                observation['c2s_Bps'] = sum(observed_network.up)/duration
                observation['peak_client_Bps'] = max(
                    (sum(d.values()) + observed_network.up[i])*m['HZ']/(m['END']-observed_network.c[i].start)
                    for i,d in enumerate(observed_network.down))
            report[case] = {'pass': False, 'failure': str(error), 'line': source.lineno,
                            'assertion': source.line, 'last_emit': observation}
    encoded = json.dumps(report, indent=2)
    print(encoded)
    (args.out/'reference-audit.json').write_text(encoded+'\n', encoding='utf-8')
    return 0 if all(report[k]['pass'] for k in ('near', 'near_loss10')) else 1


if __name__ == '__main__':
    sys.exit(main())

