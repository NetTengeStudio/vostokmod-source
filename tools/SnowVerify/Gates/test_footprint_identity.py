"""Synthetic negative controls for the validator, not a game test."""
import copy
import unittest

from footprint_identity import CHECKPOINTS, evaluate, loaded_nodes


class FootprintIdentityTests(unittest.TestCase):
    def fixture(self):
        rows = [dict(id=i, chain=7, x=i / 16, y=0, hTread=.4 if i else 0,
                     displayTread=.4 if i else 0,
                     support=dict(surface="DEC0", owner=-1, flags=0,
                                  segment=[-1.0, 0.0, 1.0, 0.0])) for i in range(10)]
        before = dict(weatherEpoch=21, snowLayout="AB01", topologyEpoch=12, snowSamples=rows, characters=[])
        after = copy.deepcopy(before)
        after["snowSamples"][1].update(hTread=.12, displayTread=.12)
        after["characters"] = [dict(id=12, controlled=True, feet=[dict(loadedBootNode=1)])]
        return before, after, {stage: copy.deepcopy(after) for stage in CHECKPOINTS}, {(21, 7, 1)}

    def test_persistent_real_contact_satisfies_validator(self):
        before, after, frames, contacts = self.fixture()
        self.assertEqual(loaded_nodes(after, 12, 7), contacts)
        self.assertEqual(evaluate(before, after, frames, contacts, 7), [])

    def test_old_minimum_false_positive_rejected_at_each_checkpoint(self):
        for stage in CHECKPOINTS:
            with self.subTest(stage=stage):
                before, after, frames, contacts = self.fixture()
                frames[stage]["snowSamples"][1].update(hTread=.40, displayTread=.40)
                self.assertEqual(min(row["hTread"] for row in frames[stage]["snowSamples"]), 0)
                self.assertTrue(any(f"{stage}:" in msg and "28.00 cm" in msg
                                    for msg in evaluate(before, after, frames, contacts, 7)))

    def test_late_observer_requires_committed_depression(self):
        before, after, frames, contacts = self.fixture()
        frames["observer"]["snowSamples"][1]["hTread"] = .40
        self.assertTrue(any("observer:" in msg and "adopted" in msg
                            for msg in evaluate(before, after, frames, contacts, 7)))

    def test_insufficient_common_or_missing_contact_is_failure(self):
        for missing in (1, 2):
            with self.subTest(missing=missing):
                before, after, frames, contacts = self.fixture()
                del frames["t5"]["snowSamples"][missing]
                errors = evaluate(before, after, frames, contacts, 7)
                self.assertTrue(any("9/10" in msg for msg in errors))
                if missing == 1:
                    self.assertTrue(any("boot contact" in msg and "missing" in msg for msg in errors))

    def test_epoch_and_chain_are_not_node_id_aliases(self):
        before, after, frames, contacts = self.fixture()
        frames["observer"]["weatherEpoch"] += 1
        self.assertIn("epoch", evaluate(before, after, frames, contacts, 7)[0])
        before, after, frames, contacts = self.fixture()
        frames["observer"]["snowSamples"][1]["chain"] = 8
        self.assertTrue(any("boot contact" in msg and "missing" in msg
                            for msg in evaluate(before, after, frames, contacts, 7)))

    def test_local_topology_generation_cannot_alias_same_weather_layout_and_xy(self):
        for stage in ("after", "t2", "t5", "t10"):
            with self.subTest(stage=stage):
                before, after, frames, contacts = self.fixture()
                (after if stage == "after" else frames[stage])["topologyEpoch"] += 1
                self.assertIn("epoch", evaluate(before, after, frames, contacts, 7)[0])

    def test_late_observer_has_independent_local_epoch_but_must_match_support(self):
        before, after, frames, contacts = self.fixture()
        frames["observer"]["topologyEpoch"] = 1
        self.assertEqual(evaluate(before, after, frames, contacts, 7), [])
        for field, value in (("owner", 1), ("surface", "ABCD"), ("segment", [-2.0, 0.0, 1.0, 0.0])):
            with self.subTest(field=field):
                before, after, frames, contacts = self.fixture()
                frames["observer"]["snowSamples"][1]["support"][field] = value
                self.assertIn("support identity changed", evaluate(before, after, frames, contacts, 7)[0])

    def test_after_support_and_coordinates_are_checked(self):
        before, after, frames, contacts = self.fixture()
        after["snowSamples"][1]["x"] += .25
        self.assertIn("after:", evaluate(before, after, frames, contacts, 7)[0])
        before, after, frames, contacts = self.fixture()
        after["snowSamples"][1]["support"] = None
        self.assertIn("support identity", evaluate(before, after, frames, contacts, 7)[0])

    def test_unrelated_actor_cannot_supply_a_contact(self):
        before, after, frames, _ = self.fixture()
        errors = evaluate(before, after, frames, loaded_nodes(after, 54, 7), 7)
        self.assertTrue(any("no loaded boot trace" in msg for msg in errors))


if __name__ == "__main__":
    unittest.main()
