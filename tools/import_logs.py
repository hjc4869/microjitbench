#!/usr/bin/env python3
"""Collect AsmGen logs or mjb output of one core into a core file, to plot old results next to new ones.

    tools/import_logs.py --name "Core A" -o core-a.json logs/test-*.log
    tools/import_logs.py --name "Core B" -o core-b.json b-*.log latency=b-latency.txt bandwidth=b-bandwidth.txt

An AsmGen log is assigned to a test by the last part of its name (test-intrf.log, b-intrf.log) or
explicitly with TEST=FILE. Files that belong to no known test are skipped. If a test appears more
than once, the last file wins.
"""
import argparse
import os

import corefile
from plot_cores import KNOWN_TESTS


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("logs", nargs="+", metavar="[TEST=]FILE")
    ap.add_argument("-o", "--out", required=True, help="core file to write")
    ap.add_argument("-n", "--name", required=True, help="name of the core in plots")
    ap.add_argument("--tag", help="short label for knees in plots (default: made from the name)")
    ap.add_argument("--clock", type=float, metavar="GHZ", help="core clock during the measurements")
    args = ap.parse_args()

    core = {"format": corefile.FORMAT, "name": args.name, "tag": args.tag or corefile.make_tag(args.name), "tests": {}}
    if args.clock:
        core["clock_ghz"] = args.clock
    found, skipped = {}, []
    for arg in args.logs:
        test, _, path = arg.rpartition("=")
        text = corefile.read_text(path)
        tests = corefile.tests_from_tables(corefile.parse_tables(text))
        if not tests:
            test = test or corefile.test_name(os.path.splitext(os.path.basename(path))[0])
            data = corefile.parse_asmgen(text) if test in KNOWN_TESTS else None
            tests = {test: corefile.finish(test, data)} if data else {}
        found.update(tests)
        if not tests:
            skipped.append(os.path.basename(path))
    core["tests"] = {t: found[t] for t in KNOWN_TESTS if t in found}
    corefile.save(core, args.out)
    print(f"{args.out}: {len(core['tests'])} tests" + (f"; skipped {', '.join(skipped)}" if skipped else ""))


if __name__ == "__main__":
    main()
