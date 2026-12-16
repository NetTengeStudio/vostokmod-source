"""Run with python tools/SnowRdLab/test_sections.py [path/to/red2]."""
import contextlib
import io
import sys
import tempfile
import unittest
from pathlib import Path
import numpy as np
from sections import check, geometry, names


def deck():
    field = np.zeros((96, 12))
    field[:, 1] = np.arange(96) * .04
    field[:, 3:6] = .42
    field[:, 8] = 1
    return field


class GeometryTests(unittest.TestCase):
    def test_smooth_seam(self):
        a = deck()
        a[:, 3:6] += .065 * np.cos(a[:, 1:2] * 4)
        cliff, curvature, messages = geometry(a)
        self.assertIn("seams=2", messages[0])
        self.assertFalse(cliff.any())
        self.assertLessEqual(curvature.max(), 1)

    def test_block_step_all_channels(self):
        for lane in (3, 4, 5):
            a = deck()
            a[32:, lane] -= .085
            self.assertEqual(np.flatnonzero(geometry(a)[0]).tolist(), [31])

    def test_missing_node(self):
        a = deck()
        a[32:, 1] += .04
        self.assertTrue(geometry(a)[0][31])

    def test_late_join_spikes(self):
        # 62 mm over 40 mm is below tan(58 deg). Curvature must catch it.
        for width in (1, 2):
            for start in (12, 31, 32, 63):
                for sign in (-1, 1):
                    a = deck()
                    a[start:start+width, 3:6] += sign * .062
                    cliff, curvature, _ = geometry(a)
                    self.assertFalse(cliff.any())
                    self.assertGreater(curvature.max(), 1)

    def test_nonfinite_or_no_supported_edges(self):
        for column, value in [(3, np.nan), (8, 0)]:
            a = deck()
            a[:, column] = value
            with self.assertRaises(AssertionError):
                geometry(a)

    def test_no_cross_chain_flux(self):
        a = deck()
        a[32:, 0] += 1
        a[32:, 3:6] -= .21
        cliff, curvature, _ = geometry(a)
        self.assertFalse(cliff.any())
        self.assertEqual(curvature.max(), 0)

    def test_missing_capture(self):
        with tempfile.TemporaryDirectory() as d:
            with self.assertRaises(FileNotFoundError):
                check(Path(d) / 'missing')

    @unittest.skipUnless(len(sys.argv) > 1, 'Provide red2 for real GPU negative control')
    def test_all_four_red(self):
        stdout = io.StringIO()
        with contextlib.redirect_stdout(stdout):
            ok = check(Path(sys.argv[1]) / '02_boots_closeup_macro')
        self.assertFalse(ok)
        for name in names:
            self.assertIn('SNOW.' + name + ' FAIL ', stdout.getvalue())


if __name__ == '__main__':
    if not __debug__:
        raise RuntimeError('Assertions required')
    unittest.main(argv=[sys.argv[0]], verbosity=2)
