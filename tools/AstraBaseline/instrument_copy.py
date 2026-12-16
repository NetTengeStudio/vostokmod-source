"""Instrument only a disposable copy extracted with git archive for measuring a baseline."""
import re
import sys
from pathlib import Path

root = Path(sys.argv[1]).resolve()
if root.parent.name != "captures" or (root / ".git").exists() or root.name != 'astra_profile_c663b267':
    raise ValueError("Expected the disposable captures/astra_profile_c663b267 tree")
src = root / 'Source'
probes = src / 'Shared/Diagnostics/PerformanceCapture.cs'
text = probes.read_text(encoding="utf-8-sig")
assert text.count('RestingDeposits, Count') == 1
text = text.replace('RestingDeposits, Count','RestingDeposits, DirectDrawCalls, DirectSetDataCalls, Count')
text += '''
internal static class DirectSubmissions
{
    internal static T Draw<T>(T target) where T : class
    {
        Performance.Count(PerformanceCounter.DirectDrawCalls, 1);
        return target;
    }
    internal static T Upload<T>(T target) where T : class
    {
        Performance.Count(PerformanceCounter.DirectSetDataCalls, 1);
        return target;
    }
}
'''
probes.write_text(text, encoding='utf-8')
pattern = re.compile(r'(?<![\w.])([a-zA-Z_]\w*(?:\[\w+\])?(?:\.\w+)*)(?=\.(SetData|Draw\w*Primitives)(?:<.*?>)?\()')
def wrap(match):
    name = 'Upload' if match[2] == 'SetData' else 'Draw'
    return 'global::Vostok.Diagnostics.DirectSubmissions.' + name + '(' + match[1] + ')'
for path in sorted((src/'Client').rglob('*.cs')):
    original = path.read_text(encoding='utf-8-sig')
    modified, n = pattern.subn(wrap, original)
    expected = len(re.findall(r'\.(?:SetData|Draw\w*Primitives)(?:<.*?>)?\(', original))
    assert n == expected, (path, n, expected)
    if n:
        print(path.relative_to(root), n)
        path.write_text(modified,encoding='utf-8')

