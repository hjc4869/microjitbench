#!/usr/bin/env python3
"""Knee detection for microjitbench curves (standard library only).

A structure test puts N filler instructions between two cache misses. While the filler fits in the
resource under test the misses overlap; once it does not, they serialize and the time per iteration
jumps. The knee is the last N that still fits: the last count before a sustained rise.

How structure_knees() finds it:

1. Bin the points into ~5% wide steps of N. Each bin keeps one of its fastest times, because
   interference only ever adds time. This also makes the result independent of how densely each
   part of the curve was sampled (quick.py samples densely only around knees).
2. At every gap between bins, fit a robust line to the few bins on each side and extrapolate both
   to the gap. The difference is the height of the cliff there. Extrapolating cancels the slopes
   that plateaus usually have, so steady growth is not mistaken for a knee.
3. Keep the highest cliff, counting only the part of the rise that later points sustain. Where a
   curve flickers between both levels, this selects the end of the flicker, which is the last
   count that still fits at least some of the time.
4. Find the exact count on the raw points: the split that best separates low from high points.
5. Subtract the step from everything after it and repeat, which uncovers smaller knees.

Run directly to print the knees of a core file or of mjb / AsmGen output:

    tools/knee.py core-a.json
    mjb rob -r 16:1024:8 | tools/knee.py -
"""
import statistics
import sys
from dataclasses import dataclass

BIN_WIDTH = 0.05     # relative width of a bin (at least one count)
WINDOW = 4           # bins on each side of a gap used for the trend lines
MAX_GAP = 2          # bins a gradual rise may span between the two trend lines
MIN_STEP = 0.12      # smallest cliff, relative to the lowest plateau
MIN_RELATIVE = 0.20  # smallest cliff, relative to the highest one in the same curve
NOISE_FACTOR = 5.0   # a cliff must exceed this many times the noise of the curve
LOW_WEIGHT = 3.0     # a fast point after the knee counts this much more than a slow one before it


@dataclass
class Knee:
    x: int            # last count before the sustained rise
    start: int        # last count before the curve first leaves the lower level
    end: int          # first count from which the curve stays on the upper level
    step: float       # height of the rise relative to the lowest plateau

    @property
    def sharp(self):
        """The rise happens between two neighbouring samples."""
        return self.start == self.x

    def __str__(self):
        return f"{self.x}" if self.sharp else f"{self.x} ({self.start}-{self.end})"


def quantile(values, q):
    v = sorted(values)
    pos = q * (len(v) - 1)
    i = int(pos)
    return v[i] if i + 1 >= len(v) else v[i] + (pos - i) * (v[i + 1] - v[i])


def baseline(points):
    """The lowest plateau: minimum of a running median, so one lucky point does not define it."""
    ys = [y for _, y in points]
    w = 2 if len(ys) >= 15 else 1
    return min(statistics.median(ys[max(0, i - w):i + w + 1]) for i in range(len(ys)))


def normalize(points):
    base = baseline(points)
    return [(x, y / base) for x, y in points]


def make_bins(points):
    """[(x, y, samples)] with one entry per ~5% of x: median x, a fast y."""
    bins, group, limit = [], [], None
    for x, y in points:
        if limit is None or x >= limit:
            if group:
                bins.append(group)
            group = []
            limit = x + max(1.0, x * BIN_WIDTH)
        group.append((x, y))
    if group:
        bins.append(group)
    # The fast fifth, not interpolated: averaging the two levels of a flicker would describe neither.
    return [(statistics.median(x for x, _ in g), sorted(y for _, y in g)[(len(g) - 1) // 5], len(g)) for g in bins]


def noise_level(bins):
    """Typical distance of a bin from the line through its neighbours, relative to its level.
    Cliffs are rare enough not to matter."""
    if len(bins) < 3:
        return 0.0
    off = []
    for (x0, y0, _), (x1, y1, _), (x2, y2, _) in zip(bins, bins[1:], bins[2:]):
        off.append(abs(y1 - (y0 + (y2 - y0) * (x1 - x0) / (x2 - x0))) / y1)
    return statistics.median(off)


class Trend:
    """Robust line: Theil-Sen slope, lower-biased offset."""

    def __init__(self, bins, default_slope=0.0):
        slopes = [(b[1] - a[1]) / (b[0] - a[0]) for i, a in enumerate(bins) for b in bins[i + 1:]]
        # More filler never makes the loop faster. A falling curve means the clock or the memory
        # latency changed during the run; extrapolating that would invent a cliff.
        self.slope = max(0.0, statistics.median(slopes)) if len(bins) >= 3 else default_slope
        self.offset = quantile([y - self.slope * x for x, y, _ in bins], 0.4)

    def __call__(self, x):
        return self.offset + self.slope * x


def _best_cliff(points, blocked):
    """Highest sustained cliff in normalized points: (step, left trend, x_lo, x_hi) or None."""
    bins = make_bins(points)
    n = len(bins)
    noise = noise_level(bins)
    best = None
    for i in range(1, n - 1):                      # at least two bins on the left
        left = Trend(bins[max(0, i - WINDOW + 1):i + 1])
        for gap in range(MAX_GAP + 1):
            j = i + 1 + gap
            # A single bin at the end of the range is enough only if it holds several samples.
            if j >= n or (j == n - 1 and bins[j][2] < 3):
                break
            right = Trend(bins[j:j + WINDOW], left.slope)
            xl, xr = bins[i][0], bins[j][0]
            at = (xl + xr) / 2
            if any(lo <= at <= hi for lo, hi in blocked):
                continue
            step = min(right(at), quantile([y for _, y, _ in bins[j:]], 0.15)) - left(at)
            # Prefer the tightest bracket unless a wider one reveals a clearly higher cliff.
            score = step * (1 - 0.1 * gap)
            if step >= max(MIN_STEP, NOISE_FACTOR * noise * right(at)) and (best is None or score > best[0]):
                best = (score, step, left, xl, xr)
    return best and best[1:]


def _split(high):
    """Index of the last low point, given which points are high, with the fewest points on the wrong side."""
    best, split = None, 0
    cost = LOW_WEIGHT * sum(not h for h in high)   # everything after the knee
    for k, h in enumerate(high):                   # move point k to before the knee
        cost += 1.0 if h else -LOW_WEIGHT
        if best is None or cost < best:
            best, split = cost, k
    return split


def _locate(points, step, left, xl, xr):
    """(knee, start, end) on the raw points around a cliff found between bins xl and xr."""
    margin = max(2.0, 1.5 * BIN_WIDTH * xr)
    near = [(x, y - left(min(x, xr))) for x, y in points if xl - margin <= x <= xr + margin]
    split = _split([y >= 0.5 * step for _, y in near])
    # The bins reach far beyond the knee. Take the height of the rise again from its close surroundings.
    after = [y for _, y in near[split + 1:]]
    if after:
        step = statistics.median(after)
        split = _split([y >= 0.5 * step for _, y in near])
    start = next((max(0, k - 1) for k in range(split + 1) if near[k][1] >= 0.3 * step), split)
    end = next((k + 1 for k in range(len(near) - 1, split, -1) if near[k][1] < 0.7 * step), split + 1)
    end = min(end, len(near) - 1)
    return near[split][0], near[start][0], near[end][0]


def structure_knees(points, max_knees=3):
    """Knees of a structure or scheduler test curve [(count, time)], in order of count."""
    points = sorted(points)
    if len(points) < 6:
        return []
    curve = normalize(points)
    knees, blocked = [], []
    while len(knees) < max_knees:
        found = _best_cliff(curve, blocked)
        if not found:
            break
        step, left, xl, xr = found
        x, start, end = _locate(curve, step, left, xl, xr)
        if knees and step < MIN_RELATIVE * max(k.step for k in knees):
            break
        knees.append(Knee(x, start, end, round(step, 3)))
        curve = [(px, py - step if px > x else py) for px, py in curve]
        # What the subtraction leaves behind around an imperfect cliff is not another knee.
        margin = 2 * max(2.0, BIN_WIDTH * x)
        blocked.append((min(xl, start) - margin, max(xr, end) + margin))
    return sorted(knees, key=lambda k: k.x)


def step_knees(points, ratio=1.35, max_knees=3, sustain=2):
    """Knees of coarse, log-spaced curves with several levels (BTB, branch history): relative jumps."""
    pts = normalize(points)
    ys = [y for _, y in pts]
    found = []
    for i in range(1, len(pts)):
        before = statistics.median(ys[max(0, i - 2):i])
        after = min(ys[i:i + sustain])
        if after >= before * ratio:
            found.append((after / before, i))
    used = []
    for _, i in sorted(found, reverse=True):
        if len(used) < max_knees and all(abs(i - j) > sustain for j in used):
            used.append(i)
    return sorted(pts[i - 1][0] for i in used)


def ramp_knees(points, rise=1.15):
    """Return stack: the last depth before the time per call climbs for good."""
    pts = normalize(points)
    if len(pts) < 4 or pts[-1][1] < rise:
        return []
    last_low = max((i for i, (_, y) in enumerate(pts) if y < rise), default=None)
    return [] if last_low is None else [pts[last_low][0]]


def main():
    import corefile
    if len(sys.argv) < 2 or sys.argv[1] in ("-h", "--help"):
        sys.exit(__doc__)
    for path in sys.argv[1:]:
        core = corefile.load(path)
        print(f"# {core['name']}")
        for test, data in core["tests"].items():
            for label, points in corefile.curves(test, data):
                print(f"{label:24s} {corefile.format_knees(corefile.knees_of(data, points)) or '-'}")


if __name__ == "__main__":
    main()
