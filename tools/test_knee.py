#!/usr/bin/env python3
"""Checks knee.py and the adaptive sweep of quick.py on synthetic curves with known knees."""
import random
import unittest

import knee
import quick


def curve(knees, base=100.0, slope=0.02, after_slope=0.02):
    """A core with sharp knees at {count: height in ns}."""
    first = min(knees, default=1 << 30)
    return lambda x: base + slope * x + max(0, x - first) * (after_slope - slope) + sum(h for k, h in knees.items() if x > k)


def noisy(f, rng, jitter=0.01, spike_rate=0.02):
    """Interference only ever adds time: small jitter always, a large delay sometimes."""
    return lambda x: f(x) * (1 + abs(rng.gauss(0, jitter)) + (rng.uniform(0.2, 0.8) if rng.random() < spike_rate else 0))


def found(points):
    return [k.x for k in knee.structure_knees(points)]


def geometric(lo, hi, factor=1.06):
    out, x = [], float(lo)
    while x <= hi:
        out.append(round(x))
        x *= factor
    return sorted(set(out))


class Detector(unittest.TestCase):
    def test_sharp_knee(self):
        for k in (20, 100, 500):
            f = curve({k: 70})
            self.assertEqual(found([(x, f(x)) for x in range(8, 640)]), [k])

    def test_several_knees(self):
        f = curve({30: 50, 50: 60, 90: 200})
        self.assertEqual(found([(x, f(x)) for x in range(4, 160)]), [30, 50, 90])

    def test_growth_without_knee(self):
        for f in (curve({}, slope=0.6), lambda x: 100 + max(0, x - 200) * 0.5, lambda x: 100 + (x / 60) ** 2):
            self.assertEqual(found([(x, f(x)) for x in range(8, 512)]), [])

    def test_steep_growth_after_knee(self):
        f = curve({120: 60}, after_slope=0.6)
        self.assertEqual(found([(x, f(x)) for x in range(4, 512)]), [120])

    def test_noise_without_knee(self):
        for seed in range(20):
            f = noisy(curve({}), random.Random(seed), jitter=0.02)
            self.assertEqual(found([(x, f(x)) for x in range(8, 512)]), [])

    def test_flicker_ends_at_the_last_fast_count(self):
        # From 60 on, only every third count still fits, and none does after 98.
        points = [(x, 100.0 if x < 60 or (x <= 98 and x % 3 == 2) else 160.0) for x in range(4, 130)]
        k, = knee.structure_knees(points)
        self.assertEqual(k.x, 98)
        self.assertFalse(k.sharp)

    def test_gradual_rise_reports_its_extent(self):
        points = [(x, 100 + 80 * min(1, max(0, (x - 150) / 16))) for x in range(8, 256)]
        k, = knee.structure_knees(points)
        self.assertTrue(150 <= k.start < k.x < k.end <= 166, k)

    def test_level_drop_is_not_a_knee(self):
        # The clock or memory latency changes in the middle of the run.
        f = curve({300: 70})
        self.assertEqual(found([(x, f(x) + (30 if x < 120 else 0)) for x in range(16, 512)]), [300])


class AdaptiveSweep(unittest.TestCase):
    def sweep(self, f, lo, hi, seed=0):
        rng = random.Random(seed)
        coarse, fine = noisy(f, rng), noisy(f, rng, jitter=0.005)
        self.measured = 0

        def run(counts, g, repeat):
            counts = counts or geometric(lo, hi)
            self.measured += len(counts)
            return {x: min(g(x) for _ in range(repeat)) for x in counts}

        points, knees = quick.adaptive_sweep(lambda c: run(c, coarse, 1), lambda c: run(c, fine, 3))
        return [k.x for k in knees]

    def test_resolves_every_knee_exactly(self):
        for seed in range(30):
            k = random.Random(seed).randrange(20, 700)
            with self.subTest(knee=k, seed=seed):
                self.assertEqual(self.sweep(curve({k: 70}), 16, 1024, seed), [k])
                self.assertLess(self.measured, 200)

    def test_burst_of_interference_is_not_chased(self):
        # Something else hogs the machine during part of the coarse sweep, and is gone later.
        f, calls = curve({100: 70}), [0]

        def measure(counts):
            counts = counts or geometric(16, 1024)
            calls[0] += len(counts)
            return {x: f(x) * (1.3 if 40 < calls[0] - len(counts) + i < 60 else 1) for i, x in enumerate(counts)}

        _, knees = quick.adaptive_sweep(measure, measure)
        self.assertEqual([k.x for k in knees], [100])
        self.assertLess(calls[0], 130)

    def test_grows_the_range_until_the_knee_is_inside(self):
        self.assertEqual(self.sweep(curve({1100: 70}), 16, 1024), [1100])

    def test_gives_up_without_a_knee(self):
        self.assertEqual(self.sweep(curve({}), 16, 1024), [])


if __name__ == "__main__":
    unittest.main()
