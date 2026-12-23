# microjitbench

A run-time code generating ("JIT") edition of [AsmGen](https://github.com/clamchowder/Microbenchmarks/tree/master/AsmGen),
the Chips and Cheese CPU structure microbenchmark generator.

AsmGen writes C and assembly for every data point at build time. That means 25 MB of
assembly, a long compile, and a recompile whenever a range changes. `mjb` instead emits the
machine code for each data point in process, right before timing it, into W^X executable
memory. Ranges, parameters and page sizes are command-line options. The result is one small
native executable (NativeAOT, about 2 MB) that needs nothing but the OS.

```
$ mjb rob -r 240:264:8 -a 2
# rob: Reorder Buffer Test (nops)
count,ns
240,200
248,200
256,200
264,330      <- no longer fits: the reorder buffer holds at least 256 but fewer than 264
```

(Made-up numbers, to show the format.)

## Platforms

| OS      | x64 | arm64 | Executable memory (always W^X)                                   | I-cache sync                 |
|---------|-----|-------|-------------------------------------------------------------------|------------------------------|
| Linux   | yes | yes   | `mmap(RW)` → `mprotect(RX)`; or a memfd mapped twice (RW view unmapped before the RX view runs) | DC CVAU/IC IVAU stub (arm64) |
| Windows | yes | yes*  | `VirtualAlloc(RW)` → `VirtualProtect(PAGE_EXECUTE_READ)`         | `FlushInstructionCache`      |
| macOS   | –   | yes   | `MAP_JIT` + `pthread_jit_write_protect_np`; or `mmap(RW)` → `mprotect(RX)` where that is unsupported (virtual machines) | `sys_icache_invalidate`      |

\* Windows ARM64 builds, and uses the same code paths as the tested platforms (AAPCS64 with
x18 reserved, `FlushInstructionCache`), but it has not been run on hardware yet.
`mjb selftest --smoke` has passed on Linux x64, Linux arm64 (emulated), macOS arm64 and Windows x64.

Page sizes:
- The base page size is detected at run time (4, 16 or 64 KiB), so nothing assumes 4 KiB.
- Code and data can be placed on huge pages: Linux THP (`huge`) or hugetlbfs (`hugetlb`,
  `hugetlb:2M`, `hugetlb:1G`), and Windows large pages (`huge`, needs *Lock pages in memory*).
- macOS has no user-controllable huge pages, so it falls back to base pages with a note.
- `-v` reports the page size each allocation actually got; on Linux it also reports how much
  is really huge-page backed, read from `/proc/self/smaps`.

## Download

Each [release](https://github.com/hjc4869/microjitbench/releases) is one bundle for all platforms, as
`.zip` or `.tar.gz` with the same contents:

```
microjitbench-<version>/
  artifacts/<rid>/mjb    linux-x64, linux-arm64, osx-arm64; mjb.exe in win-x64, win-arm64
  tools/                 Python scripts: quick mode, plots, log import (Python 3.8+, no packages)
  plans/                 ready-made sets of tests
  README.md
```

This is the layout of a checkout after a build, so the commands under [Usage](#usage) and
[Quick mode](#quick-mode-one-core-one-file-one-plot) work from the unpacked folder. `tools/quick.py`
picks the executable for the machine it runs on. Where this file says `mjb`, use the path of that
executable, or put its folder on your `PATH`.

Linux (glibc 2.34 or newer: Ubuntu 22.04, Debian 12, RHEL 9, ...), here on x64:

```bash
artifacts/linux-x64/mjb selftest --smoke          # does everything work on this machine?
```
```bash
artifacts/linux-x64/mjb rob -r 16:640:8 -i 100000 -a 2   # one test, CSV on stdout
```
```bash
tools/quick.py -a 2 --name "Core A" --only rob,intrf,ldq   # a few tests -> core-a.json, core-a.svg
```

macOS (12 or newer, Apple silicon) is the same with `artifacts/osx-arm64/mjb`. The executables are
not notarized, so if you downloaded the bundle with a browser, clear the quarantine flag first:

```bash
xattr -dr com.apple.quarantine .
```

Windows (`win-arm64` on ARM64):

```bat
artifacts\win-x64\mjb.exe selftest --smoke
python tools\quick.py -a 2 --name "Core A" --only rob,intrf,ldq
```

Leave out `--only` to run every test, which takes a few minutes.

## Building

You need the .NET 10 SDK or newer. NativeAOT also needs the platform linker: clang on Linux,
Xcode command line tools on macOS, and Visual Studio with C++ on Windows.

```bash
./build.sh                # -> artifacts/<rid>/mjb (host platform)
```
```bash
./build.sh linux-arm64    # cross-compile from Linux x64 (clang + aarch64-linux-gnu binutils)
```
```bat
build.cmd                 :: Windows -> artifacts\win-x64\mjb.exe
```

For development, `dotnet run --project src/MicroJitBench -- selftest` works without NativeAOT.

## Usage

```bash
mjb list                                  # tests, defaults, support on this CPU
mjb help btb                              # one test's parameters
mjb info                                  # CPU features, page sizes, JIT mechanism
mjb selftest --smoke                      # verify everything on this machine (well under a second)
```
```bash
mjb rob,intrf,ldq -r 16:640:8 -i 1000000 -a 2 --out results/
mjb btb -p spacing=4 -p type=conditional -r 1:65536:x2
mjb btb16conditional                      # AsmGen names still work
mjb -test rob -iterations 1000000 -listsize 8388608   # AsmGen-style flags
mjb --plan plans/calib.txt -i 1000000     # a set of tests; big.txt and small.txt measure every count
mjb rob --cycles                          # estimate the clock, add a cycles column
mjb intrf --threads 2 -a 0,1              # same code on two CPUs, such as SMT siblings
mjb rob --pages huge -v                   # huge-page code + data, report backing
mjb clock --qos background                # macOS: E cores (user-interactive = P cores)
```

A plan can also be fed line by line: `mjb --plan -` runs each line it reads from stdin and answers
with the usual CSV followed by `# done`. `iterations=N` and `repeat=N` on a plan line apply to that
line only. This is how the tools below steer one `mjb` process.

Range syntax (inclusive, like AsmGen's `GenerateCountArray`): `64`, `16:1024:8`,
`16:64:4,80:512:16`, `1:65536:x2` (geometric). Results go to stdout as CSV, preceded by a
`# name: description` line. Diagnostics go to stderr, so `mjb rob > rob.csv` works.

Options shared with AsmGen keep AsmGen's meaning:
- `-iterations` sets structure-test loop iterations; tests that divide time by count run
  100× that many units.
- `-listsize` is in 32-bit elements, default 128 MiB.
- `-threads` runs the same function on N threads at once.
- `-affinity` pins threads to CPUs.

## Quick mode: one core, one file, one plot

```bash
tools/quick.py -a 2 --name "Core A"                         # -> core-a.json and core-a.svg
```
```bash
tools/quick.py -a 2 --name "Core A" --compare core-b.json   # same, plotted against other cores
```
```bash
tools/plot_cores.py core-a.json core-b.json -o cores.svg    # plot any set of result files again
```

[`tools/quick.py`](tools/quick.py) runs the tests in [`plans/quick.txt`](plans/quick.txt) on one
CPU, which takes a few minutes. The structure and scheduler tests, which are based on memory
latency, start with a coarse sweep of about 60 points. The knees found there are narrowed down to a
single count, and every count around them is measured more precisely. Only Python 3.8+ is needed, no
packages. Options it does not know go to `mjb` (`--pages huge`, `--qos background`, ...).

A **knee** is the last count that still fits, just before a sustained rise. For a knee printed as
`100 (90-104)`, the rise is gradual or flickers between both levels within that range, or the range
was not sampled more finely. [`tools/knee.py`](tools/knee.py) explains how knees are found, and
prints them for a result file or for `mjb` output on stdin.

The result file is JSON with one line per test: all points, the knees, and how they were measured.
Plots use the knees stored there, so a wrong one can be corrected by hand. Old results can join a
plot too:

```bash
tools/import_logs.py --name "Core B" -o core-b.json logs/test-*.log    # AsmGen logs or mjb output
```

All of this lives in `tools/`; `mjb` itself only measures. `tools/test_knee.py` checks the knee
detection on synthetic curves.

## Tests

- **Structure** (two cache-missing pointer chases with filler in between, per Henry Wong's
  method): rob, zerorob, intrf, fprf, flagrf, mixintvec128, fadd128rf, fadd256rf,
  fadd256and32rf, vec512rf, maskrf, ldq, stq, stq512, bob.
- **Scheduler**: addsched, mulsched, maddsched, leasched, pdepsched, rorsched, shlsched,
  jumpsched, takenjumpsched, mixaddjumpsched, loadsched, storesched, storedatasched,
  faddsched, fmulsched, fcmpsched, fadd128sched, fadd256sched, fma256sched, cvtsched,
  aesesched, jscvtsched, fmovsched.
- **Frontend / branch**: btb (spacing, type, vary), returnstack, addloop, noploop,
  branchhist (two matrices), indirectbranch (with assist/random), clock.

Tests that need a CPU feature check for it at run time: AVX via CPUID plus XCR0, which a
JIT'd `xgetbv` reads; ARM via getauxval, sysctl or IsProcessorFeaturePresent. `list` shows
what is unavailable and why.

## Adding a measurement

Most AsmGen tests are a few filler instructions inside a shared skeleton. Add an entry in
[`Tests/StructureTests.cs`](src/MicroJitBench/Tests/StructureTests.cs):

```csharp
yield return new StructureTest("imulrf", "Integer RF, imul filler", "structure", R(16, 640, 8))
{
    X64   = new() { Filler = X4(r => a => a.Imul(r, R11)), LoadsCount = true },
    Arm64 = new() { Filler = A4(r => a => a.Mul(r, r, X11)), LoadsCount = true },
};
```

Inside the loop, the kernel ([`Bench/StructureTest.cs`](src/MicroJitBench/Bench/StructureTest.cs))
gives you AsmGen's registers:

| | x64 | arm64 |
|---|---|---|
| pointer chasing chains | `edi` / `esi` | `w25` / `w26` |
| list, float array, scratch | `rdx`, `r8`, `r9` | `x1`, `x2`, `x3` |
| preset constants | `r11..r15` | `x10..x15` |
| also available | `Init`, `PostLoad1/2`, `Filler2`, `Fence`, `Cleanup`, `Requires` | same |

For anything else, derive from `SweepBenchmark`: emit a whole function per data point
(`EmitX64` / `EmitArm64`) and the base class times it. For an arbitrary run loop, see
`BranchHistoryTest`. Then list the class in [`Tests/Registry.cs`](src/MicroJitBench/Tests/Registry.cs).

The assemblers (`Emit/X64`, `Emit/Arm64`) are typed, in destination-first order:
`a.Vaddps(ZMM1, ZMM1, ZMM0)`, `a.Ldr(W25, Mem(X1, W25, Ext.Uxtw, 2))`.
- Labels and forward or backward branches are resolved for you.
- `a.Trap` is a label for branches that must never be taken.
- `a.Db`/`a.Word` emit raw encodings.
- VEX vs EVEX is picked automatically, as is the shortest immediate or move sequence.
- `FuncEnter()`/`FuncExit()` save every callee-saved register of the platform ABI and map the
  first four integer arguments to the same registers on every OS: SysV vs Win64, plus xmm6-15
  on Windows, x19-x30 and d8-d15 on arm64.

When adding an instruction, add a line to
[`SelfTest/EncodingCases.cs`](src/MicroJitBench/SelfTest/EncodingCases.cs), then run
`tools/verify_encodings.py path/to/mjb`. It assembles every case with GNU binutils and
compares the bytes; currently 222 x64 and 182 arm64 cases match.

## Verification

`mjb selftest --smoke` checks, on the machine it runs on:
- argument passing and labels;
- that sealed code is really not writable (`/proc/self/maps` `r-x`, `VirtualQuery`
  `PAGE_EXECUTE_READ`, `mach_vm_region` `r-x`, or MAP_JIT write protection);
- correct results from code regenerated at recycled addresses (catches I-cache bugs);
- callee-saved register preservation, using a JIT'd harness that seeds sentinels and reports
  any register that changed;
- threads and huge pages;
- then a short run of every supported test, with every call going through the ABI checking
  harness.

The results were checked against AsmGen's own gcc-built `calib` binary on the same core, for the
reorder buffer, integer register file, load queue, store queue and integer scheduler. Both binaries
put every knee at the same count. mjb's absolute times run slightly lower because it uses a
high-resolution clock, where AsmGen's timer has 1 ms granularity.

## Releasing

[`release.yml`](.github/workflows/release.yml) builds `mjb` on a native GitHub runner for each
platform, runs `selftest --smoke` and a one-test quick mode there, then packs and tests the bundle.

1. Set the new version in both [`MicroJitBench.csproj`](src/MicroJitBench/MicroJitBench.csproj)
   (`Version`) and [`Program.cs`](src/MicroJitBench/Program.cs) (`Version`), and commit.
2. Push a tag with that version. The workflow stops if the tag and `mjb version` differ.

```bash
git tag v0.1.0 && git push origin v0.1.0
```

To try the pipeline without releasing, run it by hand from the Actions tab on a branch. The bundle
is then kept as an artifact of that run.

## Differences from AsmGen

- **Pointer chase layout.** The two chains always run half a cycle apart. With AsmGen's random
  placement, one chain could trail the other closely enough to hit in the last-level cache. That hid
  the knee for some seeds when the list wasn't much larger than that cache.
- **Runs continue the pointer chase** where the previous one stopped. AsmGen restarts every run at
  the same elements, so with few iterations it replays lines that are still cached, and the knee
  disappears. Now short runs show it too. The generated code is unchanged: chains still start at
  elements 0 and 0x40, which now only hold the place to continue from.
- **Store tests write to a separate scratch array.** They no longer write into the float
  array, so later FP tests in the same process never read integer bit patterns (denormals).
- **High-resolution timing.** `Stopwatch` (QPC / `clock_gettime`) replaces millisecond
  `gettimeofday`. `--repeat N` keeps the best of N runs.
- **Full ABI compliance everywhere.** AsmGen's x86 functions assume SysV and skip saving
  rbx/rbp.
- **`fma256sched` uses `vfmadd231ps`** (AsmGen's x86 version emitted `vaddps`).
- **Far loops on arm64** go back with `cbz`+`b` instead of AsmGen's `br`.
- **The indirect-branch assist** uses w8 instead of the platform register x18.
- **Loop entries are aligned to 64 bytes** (`--align`). AsmGen's arm64 BTB used `.align 16`,
  which gas reads as 64 KiB; pass `--align 65536` to mimic it.
- **Data arrays are built once per process** and shared by every test in a run.
- MIPS64/LoongArch and RISC-V are not ported (yet); the emitter design accommodates more ISAs.
