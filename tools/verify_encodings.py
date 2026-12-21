#!/usr/bin/env python3
"""Check microjitbench's instruction encoders against GNU binutils.

Usage: tools/verify_encodings.py [path/to/mjb] [x64|arm64 ...]

Runs `mjb encodings <arch>` (lines of "hex<TAB>asm"), assembles every asm snippet with
GNU as (x86-64: `as --64` in Intel syntax; arm64: aarch64-linux-gnu-as or a native `as`),
and compares the bytes. Exits non-zero on any mismatch.
"""
import os
import shutil
import subprocess
import sys
import tempfile

ARCHES = {
    "x64": {
        "as": ["as", "--64"],
        "prefix": ".intel_syntax noprefix\n",
        "objcopy": "objcopy",
    },
    "arm64": {
        "as": [shutil.which("aarch64-linux-gnu-as") or "as", "-march=armv8.5-a+crypto+aes"],
        "prefix": "",
        "objcopy": shutil.which("aarch64-linux-gnu-objcopy") or "objcopy",
    },
}


def assemble(cfg, text, workdir):
    src = os.path.join(workdir, "t.s")
    obj = os.path.join(workdir, "t.o")
    binf = os.path.join(workdir, "t.bin")
    with open(src, "w") as f:
        f.write(cfg["prefix"] + text.replace(";", "\n") + "\n")
    r = subprocess.run(cfg["as"] + ["-o", obj, src], capture_output=True, text=True)
    if r.returncode != 0:
        return None, r.stderr.strip()
    subprocess.run([cfg["objcopy"], "-O", "binary", "--only-section=.text", obj, binf], check=True)
    with open(binf, "rb") as f:
        return f.read().hex(), None


def main():
    args = sys.argv[1:]
    mjb = "mjb"
    if args and (os.path.sep in args[0] or args[0].endswith("mjb") or args[0].endswith(".dll")):
        mjb = args.pop(0)
    arches = args or ["x64", "arm64"]
    cmd = ["dotnet", mjb] if mjb.endswith(".dll") else [mjb]
    failures = 0
    with tempfile.TemporaryDirectory() as tmp:
        for arch in arches:
            cfg = ARCHES[arch]
            out = subprocess.run(cmd + ["encodings", arch], capture_output=True, text=True, check=True).stdout
            cases = [l.split("\t", 1) for l in out.splitlines() if "\t" in l]
            bad = 0
            for hexcode, asm in cases:
                ref, err = assemble(cfg, asm, tmp)
                if err:
                    print(f"[{arch}] ASSEMBLER ERROR {asm!r}: {err}")
                    bad += 1
                elif ref != hexcode:
                    print(f"[{arch}] MISMATCH {asm!r}: mjb {hexcode} != as {ref}")
                    bad += 1
            print(f"[{arch}] {len(cases) - bad}/{len(cases)} encodings match GNU as")
            failures += bad
    sys.exit(1 if failures else 0)


if __name__ == "__main__":
    main()
