"""Tests for the Codex-off rule (issue #39). Run from the repo: python -m unittest discover -s windows/bench/trial"""
import random
import tempfile
import unittest
from datetime import date
from pathlib import Path

import codex_off_rule as rule


def arm(center, n, seed, spread=1.0):
    rng = random.Random(seed)
    return [max(0.5, rng.gauss(center, spread)) for _ in range(n)]


class DecideTests(unittest.TestCase):
    def test_a_3_s_shift_at_25_per_arm_adopts_when_quality_holds(self):
        verdict, numbers = rule.decide(arm(10, 25, 1), arm(7, 25, 2), quality_worse=1, quality_n=25)
        self.assertEqual("adopt Codex-off", verdict)
        self.assertGreater(numbers["ci_low"], 0)

    def test_the_same_shift_waits_for_the_quality_count_then_respects_it(self):
        self.assertIn("waiting for N14", rule.decide(arm(10, 25, 1), arm(7, 25, 2))[0])
        self.assertIn("quality loss 3 of 25", rule.decide(arm(10, 25, 1), arm(7, 25, 2), quality_worse=3, quality_n=25)[0])

    def test_no_shift_at_40_per_arm_keeps_codex(self):
        self.assertTrue(rule.decide(arm(9, 40, 3), arm(9, 40, 4), 0, 25)[0].startswith("keep Codex"))

    def test_a_straddling_ci_at_25_per_arm_asks_for_the_extension(self):
        self.assertTrue(rule.decide(arm(9.5, 25, 5, spread=4), arm(9, 25, 6, spread=4), 0, 25)[0].startswith("extend once to 40"))

    def test_past_the_extension_a_2_s_point_estimate_decides(self):
        verdict, numbers = rule.decide(arm(11, 40, 7, spread=6), arm(9, 40, 8, spread=6), 0, 25)
        self.assertLessEqual(numbers["ci_low"], 0)  # Still straddles...
        self.assertEqual("adopt Codex-off" if numbers["point"] >= 2 else "keep Codex: Codex-off is not at least 2 s faster", verdict)

    def test_codex_on_being_faster_keeps_codex(self):
        self.assertTrue(rule.decide(arm(7, 25, 9), arm(10, 25, 10), 0, 25)[0].startswith("keep Codex"))

    def test_too_few_turns_collects_more(self):
        self.assertEqual((f"collect more: 24 A and 30 B turns, need 25 per arm", None), rule.decide(arm(10, 24, 1), arm(7, 30, 2)))

    def test_the_bootstrap_is_reproducible(self):
        self.assertEqual(rule.bootstrap_ci(arm(10, 25, 1), arm(7, 25, 2)), rule.bootstrap_ci(arm(10, 25, 1), arm(7, 25, 2)))


LOG = """\
09:00:00.100 Build: 1.0.0+abc1234 Release .NET 10.0.15 exe=D:\\x\\ config=1
09:00:01.000 Codex CLI: codex-cli 0.163.0
09:05:00.000 Codex start: model=gpt-6-luna effort=low search=on
09:05:04.000 Question answered by CodexCli.
09:05:30.123 Turn 1 timing from release: transcript 0.18 s, first text 9.71 s, answer heard 10.36 s, done 19.58 s · tokens in=1 cached=0 created=0 out=1
09:06:00.000 Turn 2 timing from release: transcript 0.20 s, cancelled 1.00 s, done 1.10 s
09:07:00.000 Turn 3 timing from question: first text 2.00 s, answer heard 3.00 s, done 5.00 s
"""


class ParseAndScheduleTests(unittest.TestCase):
    def test_a_log_gives_voice_turn_timings_and_the_days_identity_only(self):
        turns, day = rule.parse_log("2026-12-09", LOG.splitlines())
        self.assertEqual([
            {"date": "2026-12-09", "time": "09:05:30.123", "answer_heard": 10.36, "first_text": 9.71, "outcome": "answered", "backend": "CodexCli"},
            {"date": "2026-12-09", "time": "09:06:00.000", "answer_heard": None, "first_text": None, "outcome": "cancelled", "backend": ""},
        ], turns)
        self.assertEqual({"date": "2026-12-09", "builds": "1.0.0+abc1234", "codex_cli": "codex-cli 0.163.0", "codex_runs": "gpt-6-luna/low"}, day)

    def test_collect_then_decide_marks_a_day_with_another_build_invalid(self):
        with tempfile.TemporaryDirectory() as folder:
            logs, results = Path(folder, "logs"), Path(folder, "results")
            logs.mkdir()
            Path(logs, "clicky-20261209.log").write_text(LOG, encoding="utf-8")
            Path(logs, "clicky-20261210.log").write_text(LOG.replace("abc1234", "def5678"), encoding="utf-8")
            self.assertEqual((4, 2), rule.collect(logs, results))
            self.assertEqual((4, 2), rule.collect(logs, results))  # Re-collecting doesn't duplicate.
            rule.write_tsv(results / "days.tsv", ["date", "arm"], [{"date": "2026-12-09", "arm": "A"}, {"date": "2026-12-10", "arm": "B"}])
            seen = {row["date"]: row for row in rule.read_tsv(results / "days_seen.tsv")}
            self.assertEqual({"2026-12-09": ("A", True), "2026-12-10": ("B", False)}, rule.valid_days(rule.read_tsv(results / "days.tsv"), seen))
            self.assertTrue(rule.run_decide(results, None, None).startswith("collect more: 1 A and 0 B"))

    def test_the_schedule_pairs_days_and_flips_a_coin_per_pair(self):
        rows = rule.schedule(date(2026, 12, 9), 4, seed=1)
        self.assertEqual(8, len(rows))
        self.assertEqual("2026-12-16", rows[-1]["date"])
        for pair in range(4):
            self.assertEqual({"A", "B"}, {rows[2 * pair]["arm"], rows[2 * pair + 1]["arm"]})


if __name__ == "__main__":
    unittest.main()
