#!/usr/bin/env python3
"""Compare cores in one SVG: a panel per test, a line per core, knees labelled, and a table of all knees.

    tools/plot_cores.py core-a.json                               # -> core-a.svg
    tools/plot_cores.py core-a.json core-b.json core-c.json -o cores.svg --title "Three cores"

Cores are drawn in the order given (the last one on top) and keep their color in every panel. The
SVG follows the light or dark theme of the viewer. Hover a line or a label for details.
"""
import argparse
import math
import os
from html import escape

import corefile
import knee

LIGHT = dict(page="#f9f9f7", ink="#0b0b0b", ink2="#52514e", muted="#898781", grid="#e1e0d9", axis="#c3c2b7", surface="#fcfcfb")
DARK = dict(page="#0d0d0d", ink="#f0efec", ink2="#c3c2b7", muted="#898781", grid="#2c2c2a", axis="#383835", surface="#1a1a19")
# Validated for color vision deficiency in this order; do not reorder or extend.
SERIES = [("#257de0", "#338ced"), ("#f47230", "#e76624"), ("#00b894", "#00a888"), ("#f2a600", "#d28e05"),
          ("#ee7fac", "#e24d8b"), ("#008a17", "#0aac23"), ("#6a4ce2", "#9887ef"), ("#ec4647", "#eb6263")]
FONT = "system-ui, 'Segoe UI', Roboto, sans-serif"

W = 1640
MARGIN = 28
COLS = 5
GAP_X, GAP_Y = 18, 14
PANEL_W = (W - 2 * MARGIN - (COLS - 1) * GAP_X) / COLS
PANEL_H = 236
PAD_L, PAD_R, PAD_T, PAD_B = 38, 10, 40, 24

# Matrix rows that get a panel, if measured.
MATRIX_ROWS = {"branchhist": ["1", "8", "32", "128", "512"], "indirectbranch": ["1", "8", "64", "512"]}

SECTIONS = [
    ("Reorder buffer and register files",
     "Time per iteration of two pointer-chasing loads with N instructions in between, relative to each core's own baseline (1× = the two cache misses overlap).",
     {"rob": "ROB, NOP filler", "zerorob": "ROB, xor-zeroing filler", "intrf": "Integer register file", "fprf": "Scalar FP register file",
      "flagrf": "Flags register file", "mixintvec128": "Mixed int + 128-bit vector RF", "fadd128rf": "128-bit FP/vector RF",
      "fadd256rf": "256-bit FP/vector RF", "fadd256and32rf": "Mixed 32-bit scalar + 256-bit RF", "vec512rf": "512-bit vector RF (AVX-512)",
      "maskrf": "AVX-512 mask register file"}),
    ("Memory ordering and branch buffers", None,
     {"ldq": "Load queue", "stq": "Store queue", "stq512": "Store queue, 512-bit stores", "bob": "Branch order buffer (not-taken)"}),
    ("Schedulers", None,
     {"addsched": "Integer add", "mulsched": "Integer multiply", "maddsched": "Integer multiply-add", "leasched": "LEA (base+index+offset)",
      "pdepsched": "PDEP", "rorsched": "Rotate chain", "shlsched": "Shift chain", "jumpsched": "Not-taken jump", "takenjumpsched": "Taken jump",
      "mixaddjumpsched": "Add + not-taken jump, 3:1", "loadsched": "Load", "storesched": "Store address", "storedatasched": "Store data",
      "faddsched": "Scalar FP add", "fmulsched": "Scalar FP multiply", "fcmpsched": "FP compare", "fadd128sched": "128-bit FP add",
      "fadd256sched": "256-bit FP add", "fma256sched": "256-bit FMA", "cvtsched": "Int to FP convert", "aesesched": "AES round",
      "jscvtsched": "FJCVTZS", "fmovsched": "FP to GPR move"}),
    ("Frontend and branch prediction",
     "Time per call/return, instruction or branch, relative to each core's minimum. Labels mark the last count before a sustained rise.",
     {"returnstack": "Return stack depth", "addloop": "ADD loop, time per instruction", "noploop": "NOP loop, time per instruction",
      **{f"btb{s}{t}": f"BTB, {'conditional (taken)' if t == 'conditional' else t}, 1 per {s} B"
         for t in ("unconditional", "conditional") for s in (4, 8, 16, 32, 64)},
      "branchhist": "Random pattern, time vs pattern length", "indirectbranch": "Time vs number of targets"}),
    ("Memory hierarchy and instruction fetch", "Absolute values, 1 thread. X = size.",
     {"latency": "Load-to-use latency, ns", "bandwidth": "Read bandwidth, GB/s",
      **{f"instr{n}": f"Instruction fetch, {n}-byte instrs, GB/s" for n in (2, 4, 8)}}),
]
KNOWN_TESTS = [t for _, _, tests in SECTIONS for t in tests]


# ---------------------------------------------------------------- helpers

def fmt_count(v):
    return f"{v // 1024}K" if v >= 1024 and v % 1024 == 0 else f"{v:,}"


def fmt_kb(v):
    return f"{v >> 20}G" if v >= 1 << 20 else f"{v >> 10}M" if v >= 1024 else f"{v}K"


def nice_ticks(lo, hi, target=5):
    raw = (hi - lo) / target
    if raw <= 0:
        return [lo]
    mag = 10 ** math.floor(math.log10(raw))
    step = min((m * mag for m in (1, 2, 2.5, 5, 10) if m * mag >= raw), default=10 * mag)
    first = math.ceil(lo / step)
    return [round(i * step, 6) for i in range(first, math.floor(hi / step + 1e-9) + 1)]


def log_ticks(lo, hi, base):
    return [base ** e for e in range(math.ceil(math.log(lo, base) - 1e-9), math.floor(math.log(hi, base) + 1e-9) + 1)]


def text_w(s, size):
    return len(s) * size * 0.6


class Scale:
    def __init__(self, d0, d1, r0, r1, log=False):
        self.f = math.log if log else float
        self.d0, self.d1 = self.f(d0), self.f(d1 if d1 > d0 else d0 + 1)
        self.r0, self.r1 = r0, r1

    def __call__(self, v):
        return self.r0 + (self.f(v) - self.d0) / (self.d1 - self.d0) * (self.r1 - self.r0)


def text(x, y, s, role="ink", size=11, anchor=None, weight=None, tabular=False):
    extra = (f' text-anchor="{anchor}"' if anchor else "") + (f' font-weight="{weight}"' if weight else "") \
        + (' style="font-variant-numeric:tabular-nums"' if tabular else "")
    return f'<text x="{x:.1f}" y="{y:.1f}" class="{role}" fill="{LIGHT[role]}" font-size="{size}"{extra}>{escape(str(s))}</text>'


def line(x1, y1, x2, y2, role="grid", width=1.0):
    return f'<line x1="{x1:.1f}" y1="{y1:.1f}" x2="{x2:.1f}" y2="{y2:.1f}" class="{role}" stroke="{LIGHT[role]}" stroke-width="{width}"/>'


def place_labels(labels, plot, obstacles):
    """Greedy placement next to each marker, avoiding markers and earlier labels."""
    x0, y0, x1, y1 = plot
    placed = []

    def free(r):
        return x0 < r[0] and r[2] < x1 and y0 < r[1] and r[3] < y1 and not any(
            r[0] < q[2] + 2 and r[2] > q[0] - 2 and r[1] < q[3] + 2 and r[3] > q[1] - 2 for q in placed + obstacles)

    for lab in labels:
        px, py, w, h = lab["px"], lab["py"], lab["w"], lab["h"]
        near = [(x, y) for k in range(10) for dy in [k * (h + 2)] for y in (py - h - 5 - dy, py + 5 + dy) for x in (px + 6, px - w - 6)]
        grid = [(x0 + 1 + 4 * i, y0 + 1 + 4 * j) for i in range(int((x1 - x0 - w) / 4)) for j in range(int((y1 - y0 - h) / 4))]
        grid.sort(key=lambda c: math.hypot(c[0] + w / 2 - px, c[1] + h / 2 - py))
        clamped = (min(max(px + 6, x0 + 1), x1 - w - 1), min(max(py - h - 5, y0 + 1), y1 - h - 1))
        x, y = next((c for c in near + grid if free((*c, c[0] + w, c[1] + h))), clamped)
        lab["rect"] = (x, y, x + w, y + h)
        placed.append(lab["rect"])


# ---------------------------------------------------------------- panels

def series_of(cores, test, row):
    """[(core index, points, knees)] for the cores that ran a test. Points are relative, except for memory tests."""
    out = []
    for i, core in enumerate(cores):
        data = core["tests"].get(test)
        if data is None or (row is not None and row not in data["rows"]):
            continue
        points = list(zip(data["x"], data["ns"] if row is None else data["rows"][row]))
        knees = [k["x"] for k in corefile.knees_of(data, points)]
        out.append((i, points if data["kind"] == "memory" else knee.normalize(points), knees))
    return out


def axes(kind, test, xs, ys):
    """(x log, y log, y min, y max, x ticks, y ticks, x format, y format)"""
    lo, hi, top = min(xs), max(xs), max(ys)
    if kind in ("structure", "ramp", "loop"):
        usual = sorted(ys)[int(len(ys) * 0.985)]
        ymax = min(max(2.0, math.ceil(usual * 2) / 2 + 0.25), 8 if kind == "loop" else 4.5)
        loop = kind == "loop"  # sizes span L1, L2 and L3: log scale
        return loop, False, 0.6, ymax, log_ticks(lo, hi, 16) if loop else nice_ticks(lo, hi), [v for v in range(1, 9) if v <= ymax], \
            fmt_count if loop else "{:,.0f}".format, "{:g}×".format
    if kind in ("steps", "matrix"):
        ymax = min(max(4.0, 2 ** math.ceil(math.log2(top)) * 1.1), 70)
        return True, True, 0.7, ymax, log_ticks(lo, hi, 16 if kind == "steps" else 8 if hi > 600 else 4), [2 ** e for e in range(7) if 2 ** e <= ymax], fmt_count, "{:g}×".format
    xticks = log_ticks(max(lo, 1), hi, 16)
    if test == "latency":
        return True, True, min(ys) * 0.8, top * 1.2, xticks, [v for v in (1, 2, 5, 10, 20, 50, 100, 200, 500) if min(ys) * 0.8 <= v <= top * 1.2], fmt_kb, "{:g}".format
    return True, False, 0, top * 1.08, xticks, nice_ticks(0, top * 1.08, 4), fmt_kb, "{:g}".format


def render_panel(cores, test, row, subtitle, ox, oy, clip):
    series = series_of(cores, test, row)
    kind = next(c["tests"][test]["kind"] for c in cores if test in c["tests"])
    title = test if row is None else f"{test}, {row} branch{'' if row == '1' else 'es'}"
    px0, py0, px1, py1 = plot = (ox + PAD_L, oy + PAD_T, ox + PANEL_W - PAD_R, oy + PANEL_H - PAD_B)
    out = ['<g class="panel">', text(ox, oy + 14, title, size=13, weight=600), text(ox, oy + 29, subtitle, "ink2")]

    xs = [x for _, pts, _ in series for x, _ in pts]
    xlog, ylog, ymin, ymax, xticks, yticks, xfmt, yfmt = axes(kind, test, xs, [y for _, pts, _ in series for _, y in pts])
    sx, sy = Scale(min(xs), max(xs), px0, px1, xlog), Scale(ymin, ymax, py1, py0, ylog)
    for v in yticks:
        out += [line(px0, sy(v), px1, sy(v)), text(px0 - 5, sy(v) + 3.5, yfmt(v), "muted", 10, "end", tabular=True)]
    out.append(line(px0, py1, px1, py1, "axis"))
    for v in xticks:
        out += [line(sx(v), py1, sx(v), py1 + 3, "axis"), text(sx(v), py1 + 14, xfmt(v), "muted", 10, "middle", tabular=True)]

    out.append(f'<clipPath id="c{clip}"><rect x="{px0:.1f}" y="{py0 - 2:.1f}" width="{px1 - px0:.1f}" height="{py1 - py0 + 2:.1f}"/></clipPath><g clip-path="url(#c{clip})">')
    for i, pts, _ in series:
        d = "M" + " L".join(f"{sx(x):.1f},{sy(min(max(y, ymin), ymax * 1.5)):.1f}" for x, y in pts)
        out.append(f'<path d="{d}" fill="none" class="s{i}" stroke="{SERIES[i][0]}" stroke-width="2" stroke-linejoin="round" '
                   f'stroke-linecap="round"><title>{escape(cores[i]["name"])} · {escape(title)}</title></path>')
    out.append("</g>")

    labels = []
    for i, pts, knees in reversed(series):
        level = dict(pts)
        for x in knees:
            if x not in level:  # a knee corrected by hand need not be a measured count
                level[x] = min(pts, key=lambda p: abs(p[0] - x))[1]
            label = f"{cores[i]['tag']} {fmt_count(x) if kind in ('steps', 'matrix') else x}"
            labels.append(dict(i=i, x=x, px=sx(x), py=sy(min(max(level[x], ymin), ymax)), w=17 + text_w(label, 10), h=14, text=label))
    place_labels(labels, plot, [(b["px"] - 4, b["py"] - 4, b["px"] + 4, b["py"] + 4) for b in labels])
    for b in labels:
        x0, y0, x1, y1 = b["rect"]
        cx, cy = min(max(b["px"], x0), x1), min(max(b["py"], y0), y1)
        if math.hypot(cx - b["px"], cy - b["py"]) > 9:
            out.append(line(b["px"], b["py"], cx, cy, "muted", 0.75))
    for b in labels:
        out.append(f'<circle cx="{b["px"]:.1f}" cy="{b["py"]:.1f}" r="4" class="f{b["i"]} ring" fill="{SERIES[b["i"]][0]}" stroke="{LIGHT["surface"]}" stroke-width="2"/>')
    for b in labels:
        x0, y0, x1, y1 = b["rect"]
        out.append(f'<g><title>{escape(cores[b["i"]]["name"])} · {escape(title)}: knee at {b["x"]:,}</title>'
                   f'<rect x="{x0:.1f}" y="{y0:.1f}" width="{x1 - x0:.1f}" height="{y1 - y0:.1f}" rx="3" class="label" fill="{LIGHT["surface"]}" fill-opacity="0.92" stroke="{LIGHT["grid"]}" stroke-width="0.75"/>'
                   f'<circle cx="{x0 + 7:.1f}" cy="{(y0 + y1) / 2:.1f}" r="3" class="f{b["i"]}" fill="{SERIES[b["i"]][0]}"/>'
                   + text(x0 + 13, y1 - 3.5, b["text"], size=10, tabular=True) + "</g>")
    out.append("</g>")
    return out


def panels_of(cores, tests):
    """[(test, matrix row or None, subtitle)] for the tests that at least one core has."""
    panels = []
    for test, subtitle in tests.items():
        for data in [c["tests"][test] for c in cores if test in c["tests"]][:1]:
            rows = {r for c in cores if test in c["tests"] for r in c["tests"][test].get("rows", ())}
            panels += [(test, r, subtitle) for r in MATRIX_ROWS[test] if r in rows] if "rows" in data else [(test, None, subtitle)]
    return panels


# ---------------------------------------------------------------- page

def heading(y, title):
    return [text(MARGIN, y + 16, title, size=16, weight=650), line(MARGIN, y + 24, W - MARGIN, y + 24, "axis")]


def knee_table(cores, y):
    tests = [t for _, _, group in SECTIONS for t in group if any("knees" in c["tests"].get(t, ()) for c in cores)
             and corefile.kind_of(t) in ("structure", "ramp", "steps")]
    first = 170
    width = (W - 2 * MARGIN - first) / len(cores)
    out = heading(y, "Knees") + [text(MARGIN, y + 44, "Test", "muted", weight=600)]
    y += 44
    for i, c in enumerate(cores):
        x = MARGIN + first + i * width
        out += [f'<line x1="{x:.1f}" x2="{x + 16:.1f}" y1="{y - 4}" y2="{y - 4}" class="s{i}" stroke="{SERIES[i][0]}" stroke-width="3" stroke-linecap="round"/>',
                text(x + 22, y, c["name"], "muted", weight=600)]
    y += 8
    for test in tests:
        out += [line(MARGIN, y + 5, W - MARGIN, y + 5), text(MARGIN, y + 18, test, size=11.5)]
        for i, c in enumerate(cores):
            data = c["tests"].get(test)
            found = data and corefile.format_knees(data["knees"])
            cell = found or ("–" if data is None else f"none in {data['x'][0]}–{data['x'][-1]}")
            out.append(text(MARGIN + first + i * width + 22, y + 18, cell, "ink" if found else "muted", 11.5, tabular=True))
        y += 19
    return out, y + 24


def render(cores, path, title=None):
    if not 1 <= len(cores) <= len(SERIES):
        raise SystemExit(f"a plot holds 1 to {len(SERIES)} cores, not {len(cores)}")
    cores = [{**c, "tag": c.get("tag") or corefile.make_tag(c["name"]), "tests": dict(c["tests"])} for c in cores]
    for c in cores:  # knees may have been left out of the file
        for test, data in c["tests"].items():
            if "rows" not in data and "knees" not in data:
                c["tests"][test] = {**data, "knees": corefile.detect(data["kind"], list(zip(data["x"], data["ns"])))}
    title = title or " vs ".join(c["name"] for c in cores)
    clocks = ", ".join(f"{c['name']} at {c['clock_ghz']:.2f} GHz" for c in cores if c.get("clock_ghz"))

    y = MARGIN
    body = [text(MARGIN, y + 22, title, size=22, weight=650),
            text(MARGIN, y + 44, "microjitbench / AsmGen core structure measurements" + (f". {clocks}." if clocks else "."), "ink2", 12.5)]
    y += 62
    x = MARGIN
    for i, c in enumerate(cores):
        body += [f'<line x1="{x:.1f}" x2="{x + 22:.1f}" y1="{y + 8}" y2="{y + 8}" class="s{i}" stroke="{SERIES[i][0]}" stroke-width="3" stroke-linecap="round"/>',
                 text(x + 28, y + 12, f"{c['name']} ({c['tag']})" if c["tag"] != c["name"] else c["name"], size=12.5)]
        x += 60 + text_w(c["name"] + c["tag"] + "   ", 12.5)
    body += [f'<circle cx="{x + 6:.1f}" cy="{y + 8}" r="4" class="fm ring" fill="{LIGHT["muted"]}" stroke="{LIGHT["surface"]}" stroke-width="2"/>',
             text(x + 16, y + 12, "= knee (last count before a sustained rise)", "ink2", 12.5)]
    y += 30

    clip = 0
    for name, note, tests in SECTIONS:
        panels = panels_of(cores, tests)
        if not panels:
            continue
        y += 12
        body += heading(y, name)
        y += 30
        if note:
            body.append(text(MARGIN, y + 10, note, "ink2", 11.5))
            y += 20
        for n, (test, row, subtitle) in enumerate(panels):
            clip += 1
            body += render_panel(cores, test, row, subtitle, MARGIN + n % COLS * (PANEL_W + GAP_X), y + n // COLS * (PANEL_H + GAP_Y), clip)
        y += math.ceil(len(panels) / COLS) * (PANEL_H + GAP_Y)

    table, y = knee_table(cores, y + 14)
    body += table
    body.append(text(MARGIN, y, "a / b: several knees in one curve. x (a-b): from a to b the rise is gradual, flickers between both levels, or was not sampled more finely.", "muted"))
    height = y + MARGIN

    dark = [f".bg{{fill:{DARK['page']}}}", f".label{{fill:{DARK['surface']};stroke:{DARK['grid']}}}", f".ring{{stroke:{DARK['surface']}}}", f".fm{{fill:{DARK['muted']}}}"]
    dark += [f"text.{r}{{fill:{DARK[r]}}}" for r in ("ink", "ink2", "muted")] + [f"line.{r}{{stroke:{DARK[r]}}}" for r in ("grid", "axis", "muted")]
    dark += [f".s{i}{{stroke:{d}}}.f{i}{{fill:{d}}}" for i, (_, d) in enumerate(SERIES[:len(cores)])]
    svg = [f'<svg xmlns="http://www.w3.org/2000/svg" width="{W}" height="{height:.0f}" viewBox="0 0 {W} {height:.0f}" font-family="{FONT}">',
           f"<title>{escape(title)}</title>", "<style>@media (prefers-color-scheme: dark) {" + "\n".join(dark) + "}</style>",
           f'<rect class="bg" width="{W}" height="{height:.0f}" fill="{LIGHT["page"]}"/>', *body, "</svg>"]
    with open(path, "w", encoding="utf-8") as f:
        f.write("\n".join(svg))


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("files", nargs="+", help="core files (or saved mjb output)")
    ap.add_argument("-o", "--out", help="SVG to write (default: first file with .svg)")
    ap.add_argument("--title")
    args = ap.parse_args()
    out = args.out or os.path.splitext(args.files[0])[0] + ".svg"
    render([corefile.load(f) for f in args.files], out, args.title)
    print(out)


if __name__ == "__main__":
    main()
