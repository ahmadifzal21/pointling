"""Codex-off trial (plan 1.1, issue #39): the decision rule, committed before the first B day.

A days: jobRouting.complex = "codex-cli". B days: jobRouting.complex = null (set by hand, never ""). One frozen build.

  python codex_off_rule.py schedule --start 2026-12-09 --pairs 12   # coin-flipped day pairs -> days.tsv
  python codex_off_rule.py collect                                  # copy timings out of the logs -> turns.tsv, days_seen.tsv
  python codex_off_rule.py decide --quality-worse 1 --quality-n 24  # the rule; the quality count comes from N14 (#41)

Run `collect` at least every 6 days: Clicky keeps only its 7 newest log files. It reads timing, build and Codex lines only,
and writes numbers, dates and enums: never transcript, reply or note text.

The rule. Primary metric: release -> answer heard, every voice turn with that time, per arm (fallback answers count; a
cancelled or failed turn has no answer-heard time and is only counted). Codex-off is adopted only if
  - the bootstrap 95% CI (10,000 resamples, percentile, fixed seed) of median(A) - median(B) excludes 0,
  - the point estimate is at least 2 s, and
  - N14's paired quality loss, scaled to 25 turns, is at most 2.
If the CI straddles 0 at 25 turns per arm, extend once to 40 per arm, then decide on the point estimate.
Release -> first text is reported beside it. A day is invalid if its build, Codex CLI version or Codex model/effort differs
from the first trial day's, or changes within the day.
"""
import argparse
import csv
import hashlib
import random
import re
import statistics
import sys
from datetime import date, timedelta
from pathlib import Path

HERE = Path(__file__).resolve().parent
RESULTS = HERE.parent / "results" / "trial-codex-off"
DEFAULT_LOGS = Path.home() / "AppData" / "Local" / "Clicky" / "logs"

MIN_PER_ARM, EXTENDED_PER_ARM = 25, 40
MIN_EFFECT_S, MAX_QUALITY_LOSS_PER_25 = 2.0, 2
RESAMPLES, SEED = 10_000, 20261201

TURN_FIELDS = ["date", "time", "answer_heard", "first_text", "outcome", "backend"]
DAY_FIELDS = ["date", "builds", "codex_cli", "codex_runs"]


# ---- parsing ---------------------------------------------------------------------------------------------------------

def stage(line, name):
    """A stage time in seconds from a timing line, or None."""
    match = re.search(rf"[:,] {name} (-?\d+(?:\.\d+)?) s", line)
    return float(match.group(1)) if match else None


def parse_log(day, lines):
    """(turn rows, day row) from one day's log lines. Only voice turns ("timing from release") are kept."""
    turns, builds, clis, runs, backend = [], set(), set(), set(), ""
    for line in lines:
        time = line[:12]
        if " Build: " in line:
            builds.add(line.split(" Build: ", 1)[1].split(" ", 1)[0])
        elif " Codex CLI: " in line:
            clis.add(line.split(" Codex CLI: ", 1)[1].strip())
        elif " Codex start: " in line:
            match = re.search(r"model=(\S+) effort=(\S+)", line)
            if match:
                runs.add(f"{match.group(1)}/{match.group(2)}")
        elif " Question answered by " in line:
            backend = line.split(" Question answered by ", 1)[1].strip().rstrip(".")
        elif " timing from release: " in line:
            outcome = "failed" if stage(line, "failed") is not None else "cancelled" if stage(line, "cancelled") is not None else "answered"
            turns.append({"date": day, "time": time, "answer_heard": stage(line, "answer heard"), "first_text": stage(line, "first text"),
                          "outcome": outcome, "backend": backend if outcome == "answered" else ""})
            backend = ""
    day_row = {"date": day, "builds": "|".join(sorted(builds)), "codex_cli": "|".join(sorted(clis)), "codex_runs": "|".join(sorted(runs))}
    return turns, day_row


def read_tsv(path):
    if not path.exists():
        return []
    with open(path, encoding="utf-8", newline="") as f:
        return list(csv.DictReader(f, delimiter="\t"))


def write_tsv(path, fields, rows):
    path.parent.mkdir(parents=True, exist_ok=True)
    with open(path, "w", encoding="utf-8", newline="") as f:
        writer = csv.DictWriter(f, fields, delimiter="\t")
        writer.writeheader()
        writer.writerows(rows)


def collect(logs, results):
    """Merges every log's rows into the TSVs; a day already collected is replaced by its fuller re-read."""
    turns = {(row["date"], row["time"]): row for row in read_tsv(results / "turns.tsv")}
    days = {row["date"]: row for row in read_tsv(results / "days_seen.tsv")}
    for log in sorted(logs.glob("clicky-????????.log")):
        stamp = log.stem.split("-")[1]
        day = f"{stamp[:4]}-{stamp[4:6]}-{stamp[6:]}"
        day_turns, day_row = parse_log(day, log.read_text(encoding="utf-8", errors="replace").splitlines())
        turns.update({(row["date"], row["time"]): row for row in day_turns})
        days[day] = day_row
    write_tsv(results / "turns.tsv", TURN_FIELDS, sorted(turns.values(), key=lambda row: (row["date"], row["time"])))
    write_tsv(results / "days_seen.tsv", DAY_FIELDS, sorted(days.values(), key=lambda row: row["date"]))
    return len(turns), len(days)


# ---- the rule --------------------------------------------------------------------------------------------------------

def bootstrap_ci(a, b, resamples=RESAMPLES, seed=SEED):
    """Percentile 95% CI of median(a) - median(b)."""
    rng = random.Random(seed)
    diffs = sorted(statistics.median(rng.choices(a, k=len(a))) - statistics.median(rng.choices(b, k=len(b))) for _ in range(resamples))
    return diffs[int(0.025 * resamples)], diffs[int(0.975 * resamples) - 1]


def decide(a, b, quality_worse=None, quality_n=None):
    """The decision for answer-heard times a (Codex on) and b (Codex off), plus the numbers behind it."""
    n = min(len(a), len(b))
    if n < MIN_PER_ARM:
        return f"collect more: {len(a)} A and {len(b)} B turns, need {MIN_PER_ARM} per arm", None
    point = statistics.median(a) - statistics.median(b)
    low, high = bootstrap_ci(a, b)
    numbers = {"n_a": len(a), "n_b": len(b), "median_a": statistics.median(a), "median_b": statistics.median(b),
               "point": point, "ci_low": low, "ci_high": high}
    straddles = low <= 0 <= high
    if straddles and n < EXTENDED_PER_ARM:
        return f"extend once to {EXTENDED_PER_ARM} turns per arm: the CI straddles 0", numbers
    faster_without_codex = point >= MIN_EFFECT_S and (straddles or low > 0)  # past the extension, the point estimate decides
    if not faster_without_codex:
        return "keep Codex: Codex-off is not at least 2 s faster", numbers
    if quality_worse is None or not quality_n:
        return "latency says adopt Codex-off; waiting for N14's quality count (--quality-worse, --quality-n)", numbers
    if quality_worse / quality_n * 25 > MAX_QUALITY_LOSS_PER_25:
        return f"keep Codex: quality loss {quality_worse} of {quality_n} is over {MAX_QUALITY_LOSS_PER_25} per 25", numbers
    return "adopt Codex-off", numbers


def valid_days(days_tsv, seen):
    """The trial days whose build, Codex CLI and Codex model match the first trial day's and don't change within the day."""
    reference, valid = None, {}
    for row in days_tsv:
        observed = seen.get(row["date"])
        if observed is None:
            continue
        identity = (observed["builds"], observed["codex_cli"])
        single = all("|" not in value for value in (*identity, observed["codex_runs"]))
        reference = reference or {"identity": identity, "runs": ""}
        if observed["codex_runs"] and not reference["runs"]:
            reference["runs"] = observed["codex_runs"]
        runs_ok = not observed["codex_runs"] or observed["codex_runs"] == reference["runs"]
        valid[row["date"]] = (row["arm"], single and identity == reference["identity"] and runs_ok)
    return valid


def run_decide(results, quality_worse, quality_n):
    days = valid_days(read_tsv(results / "days.tsv"), {row["date"]: row for row in read_tsv(results / "days_seen.tsv")})
    for day, (arm, ok) in days.items():
        if not ok:
            print(f"{day} ({arm}): INVALID, its build, Codex CLI or Codex model differs from the first trial day's")
    arms = {"A": {"answer_heard": [], "first_text": [], "other": 0}, "B": {"answer_heard": [], "first_text": [], "other": 0}}
    for turn in read_tsv(results / "turns.tsv"):
        arm, ok = days.get(turn["date"], (None, False))
        if not ok:
            continue
        if turn["answer_heard"]:
            arms[arm]["answer_heard"].append(float(turn["answer_heard"]))
        else:
            arms[arm]["other"] += 1
        if turn["first_text"]:
            arms[arm]["first_text"].append(float(turn["first_text"]))
    print(f"rule script sha256 {hashlib.sha256(Path(__file__).read_bytes()).hexdigest()[:16]}")
    for arm, values in arms.items():
        print(f"arm {arm}: {len(values['answer_heard'])} answer-heard turns, {values['other']} cancelled/failed/no answer heard")
    verdict, numbers = decide(arms["A"]["answer_heard"], arms["B"]["answer_heard"], quality_worse, quality_n)
    if numbers:
        print("answer heard: median A {median_a:.2f} s, B {median_b:.2f} s, A-B {point:.2f} s, 95% CI [{ci_low:.2f}, {ci_high:.2f}]".format(**numbers))
        first_a, first_b = arms["A"]["first_text"], arms["B"]["first_text"]
        if first_a and first_b:
            low, high = bootstrap_ci(first_a, first_b)
            print(f"first text: median A {statistics.median(first_a):.2f} s, B {statistics.median(first_b):.2f} s, "
                  f"A-B {statistics.median(first_a) - statistics.median(first_b):.2f} s, 95% CI [{low:.2f}, {high:.2f}]")
    print(f"DECISION: {verdict}")
    return verdict


def schedule(start, pairs, seed=None):
    """Day pairs in order; a coin flip per pair picks which day is A, so a weekly pattern can't line up with the arms."""
    rng = random.Random(seed) if seed is not None else random.SystemRandom()
    rows = []
    for pair in range(pairs):
        first = rng.choice("AB")
        for offset, arm in enumerate((first, "B" if first == "A" else "A")):
            rows.append({"date": (start + timedelta(days=2 * pair + offset)).isoformat(), "arm": arm})
    return rows


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__.split("\n", 1)[0])
    commands = parser.add_subparsers(dest="command", required=True)
    plan = commands.add_parser("schedule")
    plan.add_argument("--start", type=date.fromisoformat, required=True)
    plan.add_argument("--pairs", type=int, required=True)
    gather = commands.add_parser("collect")
    gather.add_argument("--logs", type=Path, default=DEFAULT_LOGS)
    judge = commands.add_parser("decide")
    judge.add_argument("--quality-worse", type=int)
    judge.add_argument("--quality-n", type=int)
    for command in (plan, gather, judge):
        command.add_argument("--results", type=Path, default=RESULTS)
    args = parser.parse_args(argv)
    if args.command == "schedule":
        if (args.results / "days.tsv").exists():
            sys.exit(f"{args.results / 'days.tsv'} already exists: the schedule is fixed once the trial starts.")
        rows = schedule(args.start, args.pairs)
        write_tsv(args.results / "days.tsv", ["date", "arm"], rows)
        print("\n".join(f"{row['date']} {row['arm']}" for row in rows))
    elif args.command == "collect":
        turn_count, day_count = collect(args.logs, args.results)
        print(f"{turn_count} voice turns over {day_count} days in {args.results}")
    else:
        run_decide(args.results, args.quality_worse, args.quality_n)


if __name__ == "__main__":
    main()
