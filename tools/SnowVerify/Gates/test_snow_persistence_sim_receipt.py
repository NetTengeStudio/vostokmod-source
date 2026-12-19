"""Fixture schema/negative controls only; no simulation or game is launched."""
import re
import unittest
from pathlib import Path

from snow_persistence_sim_receipt import EXPECTED_CHECKS, validate_sim_receipt


class SimReceiptTests(unittest.TestCase):
    def fixture(self):
        hashes = {"VostokModClient.dll": "AB" * 32, "mvid": "expected-client"}
        receipt = {"sha256": hashes["VostokModClient.dll"].lower(), "mvid": hashes["mvid"],
                   "passed": 12, "failed": 0,
                   "checks": [dict(Id=id_, Group=id_.split(".")[0], Passed=True, Detail="fixture")
                              for id_ in sorted(EXPECTED_CHECKS)]}
        return receipt, hashes

    def test_exact_twelve_ids_match_sim_producer(self):
        source = Path(__file__).with_name("snow_persistence_sim.cs.tmpl").read_text(encoding="utf-8-sig")
        ids = re.findall(r'RunCheck\("([^"]+)",', source)
        self.assertEqual(len(ids), 12)
        self.assertEqual(set(ids), EXPECTED_CHECKS)

    def test_good_and_failed_sim_receipts(self):
        r, h = self.fixture()
        self.assertEqual(len(validate_sim_receipt(r, 0, h)), 12)
        r["checks"][0]["Passed"], r["passed"], r["failed"] = False, 11, 1
        self.assertEqual(len(validate_sim_receipt(r, 1, h)), 12)
        with self.assertRaisesRegex(ValueError, "exit disagrees"):
            validate_sim_receipt(r, 0, h)

    def test_no_empty_missing_duplicate_or_extra_checks(self):
        for mutation in ("empty", "missing", "duplicate", "extra"):
            with self.subTest(mutation=mutation):
                r, h = self.fixture()
                if mutation == "empty":
                    r["checks"].clear()
                elif mutation == "missing":
                    r["checks"].pop()
                elif mutation == "duplicate":
                    r["checks"][-1] = r["checks"][0]
                else:
                    r["checks"].append(dict(Id="T1.Sim.Invented"))
                with self.assertRaisesRegex(ValueError, "simulation check"):
                    validate_sim_receipt(r, 0, h)

    def test_stale_mvid_wrong_group_fake_boolean_exit_and_counts_rejected(self):
        r, h = self.fixture()
        for code in (2, 137, False):
            with self.assertRaisesRegex(ValueError, "unexpected simulation exit"):
                validate_sim_receipt(r, code, h)
        for key in ("sha256", "mvid"):
            r, h = self.fixture()
            r[key] = "stale"
            with self.assertRaisesRegex(ValueError, "SHA/MVID"):
                validate_sim_receipt(r, 0, h)
        for key, value in (("Group", "T9"), ("Passed", "true")):
            r, h = self.fixture()
            r["checks"][0][key] = value
            with self.assertRaisesRegex(ValueError, "invalid simulation check"):
                validate_sim_receipt(r, 0, h)
        r, h = self.fixture()
        r["failed"] = 1
        with self.assertRaisesRegex(ValueError, "summary disagrees"):
            validate_sim_receipt(r, 0, h)


if __name__ == "__main__":
    unittest.main()
