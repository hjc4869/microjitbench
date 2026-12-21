"""Core files: every measurement of one CPU core in a single JSON file.

    {
      "format": "mjb-core/1",
      "name": "Core A", "tag": "A",           display name, short label for plots
      "cpu": ..., "affinity": ..., "clock_ghz": ..., "date": ..., "mjb": ..., "options": ...,
      "tests": {
        "rob":        {"kind": "structure", "x": [...], "ns": [...], "knees": [{"x": 256, ...}]},
        "branchhist": {"kind": "matrix", "x": [...], "rows": {"1": [...], "8": [...]}}
      }
    }

Each test sits on one line, so files diff and grep well. "knees" is written by quick.py and
import_logs.py; edit it to correct a knee by hand, or delete it to have it detected again on load.

load() also reads plain mjb output (`mjb rob,intrf > run.txt`) and AsmGen logs.
"""
import json
import os
import re
from dataclasses import asdict

import knee

FORMAT = "mjb-core/1"

# How the knees of a test are found. Everything not listed is a structure test.
KINDS = {"returnstack": "ramp", "addloop": "loop", "noploop": "loop", "branchhist": "matrix", "indirectbranch": "matrix",
         "latency": "memory", "bandwidth": "memory", "instr2": "memory", "instr4": "memory", "instr8": "memory"}


def kind_of(test):
    return "steps" if test.startswith("btb") else KINDS.get(test, "structure")


def curves(test, data):
    """(label, [(x, y)]) for each curve of a test: one, or one per matrix row."""
    if "rows" in data:
        for row, ys in data["rows"].items():
            yield f"{test} {row}", list(zip(data["x"], ys))
    else:
        yield test, list(zip(data["x"], data["ns"]))


def detect(kind, points):
    """Knees as a list of dicts, using the detector that suits the kind of curve."""
    if kind == "structure":
        return [asdict(k) for k in knee.structure_knees(points)]
    if kind == "steps":
        return [{"x": x} for x in knee.step_knees(points, max_knees=2)]
    if kind == "matrix":
        return [{"x": x} for x in knee.step_knees(points, ratio=1.3, max_knees=1)]
    if kind == "ramp":
        return [{"x": x} for x in knee.ramp_knees(points)]
    return []


def knees_of(data, points):
    """Stored knees of a sweep if there are any, else freshly detected ones."""
    return data["knees"] if "knees" in data else detect(data["kind"], points)


def format_knees(knees):
    def one(k):
        wide = "start" in k and (k["start"] < k["x"] or k["end"] > k["x"] + 1)
        return f"{k['x']} ({k['start']}-{k['end']})" if wide else str(k["x"])
    return " / ".join(map(one, knees))


def sweep(test, points):
    """A test entry from [(x, ns)]."""
    points = sorted(points)
    kind = kind_of(test)
    return {"kind": kind, "x": [x for x, _ in points], "ns": [round(y, 4) for _, y in points], "knees": detect(kind, points)}


def make_tag(name):
    """Short label for a core name: Core A -> A, Sample 7 -> S7, Sample-X20 -> SX20."""
    words = re.findall(r"[A-Za-z]+|\d+\+?", name) or ["?"]
    if len(words) > 1 and words[-1].isupper():
        return words[-1]
    return "".join(w if w[0].isdigit() else w if w.isupper() else w[0] for w in words)[:6]


# ---------------------------------------------------------------- JSON

def save(core, path):
    head = {k: v for k, v in core.items() if k != "tests"}
    lines = [f"  {json.dumps(k)}: {json.dumps(v)}," for k, v in head.items()]
    tests = ",\n".join(f"    {json.dumps(t)}: {json.dumps(d, separators=(',', ':'))}" for t, d in core["tests"].items())
    tmp = f"{path}.tmp"
    with open(tmp, "w", encoding="utf-8") as f:
        f.write("{\n" + "\n".join(lines) + '\n  "tests": {\n' + tests + "\n  }\n}\n")
    os.replace(tmp, path)  # an interrupted run never leaves half a file behind


def load(path):
    text = read_text(path)
    if text.lstrip().startswith("{"):
        core = json.loads(text)
        if core.get("format") != FORMAT:
            raise ValueError(f"{path}: not a {FORMAT} file")
        return core
    name = "stdin" if path == "-" else os.path.splitext(os.path.basename(path))[0]
    tests = tests_from_tables(parse_tables(text))
    if not tests:  # AsmGen logs do not name their test; the file does
        test, data = test_name(name), parse_asmgen(text)
        if data is None:
            raise ValueError(f"{path}: no measurements found")
        tests = {test: finish(test, data)}
    return {"format": FORMAT, "name": name, "tests": tests}


# ---------------------------------------------------------------- mjb output and AsmGen logs

def read_text(path):
    if path == "-":
        import sys
        return sys.stdin.read()
    with open(path, "rb") as f:
        raw = f.read()
    if raw[:2] in (b"\xff\xfe", b"\xfe\xff"):  # PowerShell redirection
        text = raw.decode("utf-16")
    elif raw[1:2] == b"\0":
        text = raw.decode("utf-16-le")
    else:
        text = raw.decode("utf-8", errors="replace")
    return text.replace("\r", "")


def parse_tables(text):
    """[(name, header cells, rows)] from mjb's '# name: title' + CSV output."""
    tables = []
    want_header = False
    for line in text.split("\n"):
        m = re.match(r"# (\w+): ", line)
        if m:
            tables.append((m[1], [], []))
            want_header = True
        elif want_header:
            tables[-1][1].extend(line.split(","))
            want_header = False
        elif tables and re.match(r"[\d.]+,", line):
            tables[-1][2].append([float(v) for v in line.split(",")])
    return tables


def tests_from_tables(tables):
    tests = {}
    for name, header, rows in tables:
        if not rows or name == "clock" or name.endswith("_points"):
            continue
        if "\\" in header[0]:
            if name in KINDS:  # not the reference matrices
                tests[name] = matrix([int(v) for v in header[1:]], {int(r[0]): r[1:] for r in rows})
        else:
            tests[name] = sweep(name, [(int(r[0]), r[1]) for r in rows])
    return tests


def matrix(columns, rows):
    return {"kind": "matrix", "x": columns, "rows": {str(k): [round(v, 4) for v in ys] for k, ys in rows.items()}}


def test_name(stem):
    """test-intrf, retest-stq, run2-btb4Conditional -> intrf, stq, btb4conditional."""
    return stem.split("-")[-1].lower()


def parse_asmgen(text):
    """A matrix (branch history) or [(x, y)] from an AsmGen log; None if it holds neither."""
    lines = text.split("\n")
    if "Random:" in lines:
        i = lines.index("Random:") + 1
        columns, rows = [int(v) for v in lines[i].split(",")[1:]], {}
        for line in lines[i + 1:]:
            if not re.match(r"\d+,", line):
                break
            cells = line.split(",")
            rows[int(cells[0])] = [float(v) for v in cells[1:]]
        return matrix(columns, rows)
    points = {}
    for line in lines:
        m = re.match(r"\s*(\d+)\s*,\s*([\d.]+)\s*$", line)
        if m:
            points.setdefault(int(m[1]), float(m[2]))
    return sorted(points.items()) if len(points) >= 5 else None


def finish(test, data):
    """Turn the result of parse_asmgen() into a test entry."""
    return data if isinstance(data, dict) else sweep(test, data)
