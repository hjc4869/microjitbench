#!/usr/bin/env python3
"""Measure one CPU core quickly: every test, knees resolved to a single count, one result file, one plot.

    tools/quick.py -a 2 --name "Core A"                       # -> core-a.json and core-a.svg
    tools/quick.py -a 2 --name "Core A" --compare core-b.json # plot against other cores
    tools/quick.py -a 2 --only rob,intrf,ldq                  # some tests only
    tools/quick.py -a 2 --pages huge                          # unknown options go to mjb

Each structure and scheduler test (the ones built on two overlapping cache misses) runs in three steps:

1. A coarse sweep over a wide range, with few iterations per point. If no knee shows up, or only
   close to the end of the range, the range grows.
2. knee.py finds the knees. The coarse points around each are measured once more, so that a burst of
   interference is not mistaken for one. Then the gap at the knee is narrowed down with more precise
   measurements until the last fast and the first slow count are neighbours.
3. Every count around the knee is measured precisely. The counts that decide where it is, the slow
   ones at the knee, are then measured again later and keep their fastest time: interference can
   make a count that fits look slow, but nothing makes a count that does not fit look fast. If the
   knee moves, repeat from 2.

One mjb process does all the work (`mjb --plan -`), so coarse and precise points share the same
arrays and physical pages and fall on the same curve. The result file is rewritten after every
test: interrupting a run keeps what was measured.
"""
import argparse
import collections
import datetime
import os
import platform
import re
import shutil
import subprocess
import sys
import time

import corefile
import knee

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))

WARMUP = 3          # seconds; some cores take over a second of load to reach their final clock
MARGIN = 4          # counts measured precisely on each side of a knee
ZONE_POINTS = 24    # at most this many extra points across a wide (gradual or flickering) knee
REACH = 1.35        # a knee rests on the coarse points up to this factor away from it
RECHECKS = 2        # times the slow points at a knee are measured again
MAX_ROUNDS = 20
GROWTH = 1.06       # spacing of points added beyond the planned range
MAX_EXTENSION = 2   # the range may grow to this many times its planned end


# ---------------------------------------------------------------- adaptive sweep

def wanted_counts(knees, points, precise):
    """Counts to measure next so that every knee ends up resolved and confirmed."""
    xs = sorted(points)
    wanted = set()
    for k in knees:
        after = next((x for x in xs if x > k.x), k.x)
        if after - k.x > 1:  # not resolved yet: split the gap
            wanted.update(range(k.x, after, max(1, (after - k.x + 4) // 5)))
            wanted.add(after)
            continue
        wanted.update(range(k.x - MARGIN, k.x + MARGIN + 2))
        zone = range(max(k.start - MARGIN, xs[0]), k.end + MARGIN + 1)
        wanted.update(zone[::max(1, len(zone) // ZONE_POINTS)])
    return sorted(x for x in wanted if x >= xs[0] and x not in precise)


def humps(points):
    """Counts slower than one of the next few: interference, as more filler never makes the loop faster."""
    p = sorted(points.items())
    return [x for i, (x, ns) in enumerate(p[:-1]) if ns > 1.08 * min(later for _, later in p[i + 1:i + 6])]


def adaptive_sweep(coarse, fine):
    """
    coarse(counts or None) and fine(counts) return {count: ns}; None asks for the planned range.
    Returns ({count: ns}, knees).
    """
    points = coarse(None)
    if len(points) < 6:
        return points, []
    limit = max(points) * MAX_EXTENSION
    while True:
        knees = knee.structure_knees(points.items())
        end = max(points)
        if end >= limit or (knees and knees[-1].end < 0.8 * end):
            break
        target, x, more = min(limit, int(end * 1.4)), end, []
        while x < target:
            x = min(target, max(x + 1, round(x * GROWTH)))
            more.append(x)
        points.update(coarse(more))

    checked = set()                  # coarse points measured a second time
    precise = collections.Counter()  # how often each count has been measured precisely

    def check(counts):
        for x, ns in coarse(counts).items():
            points[x] = min(ns, points[x])
        checked.update(counts)

    def measure(counts):
        for x, ns in fine(counts).items():
            points[x] = min(ns, points[x]) if precise[x] else ns
            precise[x] += 1

    for _ in range(2):
        noisy = humps(points)
        if noisy:
            check(noisy)
    for _ in range(MAX_ROUNDS):
        knees = knee.structure_knees(points.items())
        doubtful = [x for x in sorted(points) if x not in checked and not precise[x]
                    and any(k.start / REACH <= x <= k.end * REACH for k in knees)]
        if doubtful:
            check(doubtful)
            continue
        counts = wanted_counts(knees, points, precise)
        if not counts:
            counts = [x for x in sorted(points) if 0 < precise[x] <= RECHECKS
                      and any(k.start < x <= k.end and x != k.x for k in knees)]
        if not counts:
            break
        measure(counts)
    return points, knee.structure_knees(points.items())


# ---------------------------------------------------------------- mjb process

class Unsupported(Exception):
    """This CPU cannot run the test."""


class Mjb:
    def __init__(self, binary, args):
        self.binary = binary
        self.proc = subprocess.Popen([binary, "--plan", "-", "--quiet", *args], stdin=subprocess.PIPE,
                                     stdout=subprocess.PIPE, text=True, bufsize=1)

    def run(self, line):
        """Run one plan line and return its tables."""
        try:
            self.proc.stdin.write(line + "\n")
            self.proc.stdin.flush()
        except BrokenPipeError:
            pass  # it has exited; the loop below reports that
        out = []
        for reply in self.proc.stdout:
            if reply.startswith("# done "):
                return corefile.parse_tables("".join(out))
            if reply.startswith("# skipped "):
                raise Unsupported(reply.split(": ", 1)[1].strip())
            out.append(reply)
        try:
            self.proc.stdin.close()
        except BrokenPipeError:
            pass
        raise SystemExit(f"mjb stopped (exit code {self.proc.wait()}) while running: {line}")

    def close(self):
        self.proc.stdin.close()
        self.proc.wait()

    def query(self, command):
        return subprocess.run([self.binary, command], capture_output=True, text=True, check=True).stdout


def find_mjb():
    system = {"Linux": "linux", "Darwin": "osx", "Windows": "win"}.get(platform.system(), "")
    arch = "arm64" if platform.machine().lower() in ("arm64", "aarch64") else "x64"
    exe = "mjb.exe" if system == "win" else "mjb"
    built = os.path.join(ROOT, "artifacts", f"{system}-{arch}", exe)
    return built if os.path.exists(built) else shutil.which("mjb")


def read_plan(path):
    """[(test name, words)] for each line."""
    plan = []
    with open(path, encoding="utf-8") as f:
        for line in f:
            words = line.split("#", 1)[0].split()
            if words:
                plan.append((words[0].lower(), words))
    return plan


def structure_tests(listing):
    """Names of the tests under [structure] and [scheduler] in `mjb list`: those with a memory latency knee."""
    names, section = set(), ""
    for line in listing.split("\n"):
        if m := re.match(r"  \[(\w+)\]", line):
            section = m[1]
        elif (m := re.match(r"    (\w+)", line)) and section in ("structure", "scheduler"):
            names.add(m[1])
    return names


# ---------------------------------------------------------------- main

def parse_args():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("-a", "--affinity", default="0", metavar="CPU", help="logical CPU to measure (default 0)")
    ap.add_argument("-n", "--name", help="name of the core in plots (default: CPU model and number)")
    ap.add_argument("--tag", help="short label for knees in plots (default: made from the name)")
    ap.add_argument("-o", "--out", help="result file (default: made from the name)")
    ap.add_argument("--only", help="comma separated tests to run instead of the whole plan")
    ap.add_argument("--plan", default=os.path.join(ROOT, "plans", "quick.txt"), help="tests and coarse ranges (default plans/quick.txt)")
    ap.add_argument("--coarse", type=int, default=50_000, metavar="N", help="iterations per coarse point (default 50000)")
    ap.add_argument("--fine", type=int, default=150_000, metavar="N", help="iterations per point around a knee, best of 3 (default 150000)")
    ap.add_argument("--no-plot", action="store_true", help="only write the result file")
    ap.add_argument("--compare", nargs="+", default=[], metavar="FILE", help="other core files to include in the plot")
    ap.add_argument("--mjb", default=find_mjb(), help="mjb executable (default: artifacts/, then PATH)")
    return ap.parse_known_args()


def main():
    args, mjb_args = parse_args()
    if not args.mjb:
        sys.exit("mjb not found: run ./build.sh or pass --mjb")
    if not args.affinity.isdigit():
        sys.exit("--affinity takes one CPU: a result file describes a single core")
    plan = read_plan(args.plan)
    if args.only:
        only = [t.strip().lower() for t in args.only.split(",")]
        planned = dict(plan)
        plan = [(t, planned.get(t, [t])) for t in only]

    mjb = Mjb(args.mjb, ["-a", args.affinity, *mjb_args])
    info = dict(re.findall(r"^(\w[\w ]*):\s+(.*)$", mjb.query("info"), re.M))
    version = mjb.query("version").split()[-1]
    refinable = structure_tests(mjb.query("list"))
    cpu = info.get("cpu", "unknown CPU")
    name = args.name or f"{cpu} cpu{args.affinity}"
    out = args.out or re.sub(r"[^a-z0-9]+", "-", name.lower()).strip("-") + ".json"

    def clock():
        return mjb.run("clock")[0][2][0][0]

    ready = time.monotonic() + WARMUP
    ghz = clock()
    while time.monotonic() < ready:
        ghz = clock()
    core = {
        "format": corefile.FORMAT, "name": name, "tag": args.tag or corefile.make_tag(name), "cpu": cpu,
        "affinity": int(args.affinity), "clock_ghz": ghz,
        "date": datetime.datetime.now().astimezone().isoformat(timespec="seconds"), "mjb": version,
        "options": {"coarse_iterations": args.coarse, "fine_iterations": args.fine, "mjb_args": mjb_args}, "tests": {},
    }
    print(f"{name}: {cpu}, CPU {args.affinity}, {core['clock_ghz']:.2f} GHz -> {out}")
    began = time.monotonic()

    for test, words in plan:
        t0 = time.monotonic()
        options = [w for w in words[1:] if "=" in w]
        ranges = [w for w in words[1:] if "=" not in w]

        def run(counts, *extra):
            chosen = [",".join(map(str, counts))] if counts else ranges
            defaults = [] if any(w.startswith("iterations=") for w in options + list(extra)) else [f"iterations={args.coarse}"]
            return mjb.run(" ".join([words[0], *chosen, *options, *extra, *defaults]))

        def sweep(counts, *extra):
            return {int(row[0]): row[1] for row in run(counts, *extra)[0][2]}

        try:
            if test in refinable:
                points, knees = adaptive_sweep(sweep, lambda counts: sweep(counts, f"iterations={args.fine}", "repeat=3"))
                core["tests"][test] = corefile.sweep(test, points.items())
            else:
                tables = [t for t in run(None) if not t[0].endswith(("_points", "_predictable", "_reference"))]
                core["tests"][test] = next(iter(corefile.tests_from_tables([(test, h, r) for _, h, r in tables]).values()))
        except Unsupported as e:
            print(f"  {test:20s} skipped: {e}")
            continue
        corefile.save(core, out)
        found = [(label[len(test):], corefile.format_knees(corefile.knees_of(core["tests"][test], pts)))
                 for label, pts in corefile.curves(test, core["tests"][test])]
        text = "  ".join(f"{label.strip()}: {k or '-'}" if label else k or "no knee" for label, k in found)
        print(f"  {test:20s} {text:32s} {sum(len(p) for _, p in corefile.curves(test, core['tests'][test])):4d} points {time.monotonic() - t0:5.1f} s", flush=True)

    end_clock = clock()
    mjb.close()
    core["seconds"] = round(time.monotonic() - began, 1)
    corefile.save(core, out)
    print(f"{len(core['tests'])} tests in {core['seconds']:.0f} s -> {out}")
    if abs(end_clock / core["clock_ghz"] - 1) > 0.03:
        print(f"warning: the clock changed from {core['clock_ghz']:.2f} to {end_clock:.2f} GHz during the run")
    if not args.no_plot and core["tests"]:
        import plot_cores
        svg = os.path.splitext(out)[0] + ".svg"
        plot_cores.render([corefile.load(p) for p in args.compare] + [core], svg)
        print(f"plot -> {svg}")


if __name__ == "__main__":
    try:
        main()
    except KeyboardInterrupt:
        sys.exit("\ninterrupted; results so far are in the output file")
