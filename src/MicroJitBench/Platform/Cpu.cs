using System;
using System.Collections.Generic;
using System.Runtime.Intrinsics.X86;
using System.Text;
using MicroJitBench.Emit.X64;
using MicroJitBench.Jit;
using MicroJitBench.Memory;
using static MicroJitBench.Emit.X64.X64Regs;

namespace MicroJitBench.Platform;

[Flags]
public enum CpuFeature : ulong
{
    None = 0,
    // x86-64
    Sse3 = 1UL << 0, Ssse3 = 1UL << 1, Sse41 = 1UL << 2, Sse42 = 1UL << 3, Popcnt = 1UL << 4, Aes = 1UL << 5,
    Pclmul = 1UL << 6, Avx = 1UL << 7, Avx2 = 1UL << 8, Fma = 1UL << 9, F16c = 1UL << 10, Bmi1 = 1UL << 11,
    Bmi2 = 1UL << 12, Lzcnt = 1UL << 13, Movbe = 1UL << 14, Adx = 1UL << 15, Sha = 1UL << 16, Rdtscp = 1UL << 17,
    Avx512F = 1UL << 18, Avx512DQ = 1UL << 19, Avx512BW = 1UL << 20, Avx512VL = 1UL << 21, Avx512CD = 1UL << 22,
    Avx512Vbmi = 1UL << 23, Avx512Vnni = 1UL << 24, Avx512Fp16 = 1UL << 25, Vaes = 1UL << 26, Vpclmul = 1UL << 27,
    // arm64
    AdvSimd = 1UL << 32, ArmAes = 1UL << 33, ArmPmull = 1UL << 34, ArmSha1 = 1UL << 35, ArmSha2 = 1UL << 36,
    ArmCrc32 = 1UL << 37, ArmLse = 1UL << 38, ArmFp16 = 1UL << 39, ArmDotProd = 1UL << 40, ArmJscvt = 1UL << 41,
    ArmFcma = 1UL << 42, ArmRcpc = 1UL << 43, ArmSve = 1UL << 44, ArmSve2 = 1UL << 45, ArmI8mm = 1UL << 46,
    ArmBf16 = 1UL << 47, ArmSme = 1UL << 48,
}

/// <summary>Detected CPU identity and instruction set extensions (including OS support for register state).</summary>
public static unsafe class Cpu
{
    private static CpuFeature _features;
    private static string? _name;
    private static bool _detected;

    public static CpuFeature Features { get { Detect(); return _features; } }
    public static string Name { get { Detect(); return _name ?? "unknown"; } }

    public static bool Has(CpuFeature f) => (Features & f) == f;

    /// <summary>Override detection (e.g. --features=-avx512f to test fallbacks).</summary>
    public static void Mask(CpuFeature remove) { Detect(); _features &= ~remove; }

    private static void Detect()
    {
        if (_detected) return;
        _detected = true;
        if (Host.Arch == CpuArch.X64) DetectX64();
        else DetectArm64();
    }

    // ------------------------------------------------------------------ x86-64

    private static void DetectX64()
    {
        (int maxLeaf, int vb, int vc, int vd) = X86Base.CpuId(0, 0);
        (_, _, int c1, int d1) = X86Base.CpuId(1, 0);
        (int b7, int c7, int d7) = (0, 0, 0);
        if (maxLeaf >= 7) (_, b7, c7, d7) = X86Base.CpuId(7, 0);
        (int maxExt, _, _, _) = X86Base.CpuId(unchecked((int)0x80000000), 0);
        int cE1 = 0, dE1 = 0;
        if ((uint)maxExt >= 0x80000001) (_, _, cE1, dE1) = X86Base.CpuId(unchecked((int)0x80000001), 0);

        static bool Bit(int reg, int bit) => (reg & (1 << bit)) != 0;
        CpuFeature f = CpuFeature.None;
        void Set(bool cond, CpuFeature feat) { if (cond) f |= feat; }

        Set(Bit(c1, 0), CpuFeature.Sse3);
        Set(Bit(c1, 1), CpuFeature.Pclmul);
        Set(Bit(c1, 9), CpuFeature.Ssse3);
        Set(Bit(c1, 19), CpuFeature.Sse41);
        Set(Bit(c1, 20), CpuFeature.Sse42);
        Set(Bit(c1, 22), CpuFeature.Movbe);
        Set(Bit(c1, 23), CpuFeature.Popcnt);
        Set(Bit(c1, 25), CpuFeature.Aes);
        Set(Bit(b7, 3), CpuFeature.Bmi1);
        Set(Bit(b7, 8), CpuFeature.Bmi2);
        Set(Bit(b7, 19), CpuFeature.Adx);
        Set(Bit(b7, 29), CpuFeature.Sha);
        Set(Bit(cE1, 5), CpuFeature.Lzcnt);
        Set(Bit(dE1, 27), CpuFeature.Rdtscp);

        // AVX state must be enabled by the OS (XCR0) before any VEX/EVEX instruction can run.
        bool osxsave = Bit(c1, 27);
        ulong xcr0 = osxsave ? ReadXcr0() : 0;
        bool ymm = (xcr0 & 0x6) == 0x6;
        bool zmm = (xcr0 & 0xE6) == 0xE6;
        if (ymm)
        {
            Set(Bit(c1, 28), CpuFeature.Avx);
            Set(Bit(c1, 12), CpuFeature.Fma);
            Set(Bit(c1, 29), CpuFeature.F16c);
            Set(Bit(b7, 5), CpuFeature.Avx2);
            Set(Bit(c7, 9), CpuFeature.Vaes);
            Set(Bit(c7, 10), CpuFeature.Vpclmul);
        }
        if (zmm)
        {
            Set(Bit(b7, 16), CpuFeature.Avx512F);
            Set(Bit(b7, 17), CpuFeature.Avx512DQ);
            Set(Bit(b7, 28), CpuFeature.Avx512CD);
            Set(Bit(b7, 30), CpuFeature.Avx512BW);
            Set(Bit(b7, 31), CpuFeature.Avx512VL);
            Set(Bit(c7, 1), CpuFeature.Avx512Vbmi);
            Set(Bit(c7, 11), CpuFeature.Avx512Vnni);
            Set(Bit(d7, 23), CpuFeature.Avx512Fp16);
        }
        _features = f;

        var sb = new StringBuilder();
        if ((uint)maxExt >= 0x80000004)
        {
            for (uint leaf = 0x80000002; leaf <= 0x80000004; leaf++)
            {
                (int a, int b, int c, int d) = X86Base.CpuId(unchecked((int)leaf), 0);
                AppendRegs(sb, a, b, c, d);
            }
        }
        string brand = sb.ToString().Trim('\0', ' ');
        if (brand.Length == 0)
        {
            AppendRegs(sb, vb, vd, vc, 0);
            brand = sb.ToString().Trim('\0', ' ');
        }
        _name = brand;
    }

    private static void AppendRegs(StringBuilder sb, int a, int b, int c, int d)
    {
        foreach (int r in new[] { a, b, c, d })
            for (int i = 0; i < 4; i++)
            {
                char ch = (char)((r >> (8 * i)) & 0xFF);
                if (ch != 0) sb.Append(ch);
            }
    }

    /// <summary>.NET has no XGETBV intrinsic, so the JIT generates one.</summary>
    private static ulong ReadXcr0()
    {
        var a = new X64Assembler(new Emit.AsmTarget(Host.Os));
        a.Xor(ECX, ECX);
        a.Xgetbv();
        a.Shl(RDX, 32);
        a.Or(RAX, RDX);
        a.Ret();
        using JitFunction f = JitCompiler.Compile(a, "xgetbv", PageRequest.Default);
        return ((delegate* unmanaged<ulong>)f.Address)();
    }

    // ------------------------------------------------------------------ arm64

    private static void DetectArm64()
    {
        CpuFeature f = CpuFeature.AdvSimd;
        void Set(bool cond, CpuFeature feat) { if (cond) f |= feat; }
        switch (Host.Os)
        {
            case Emit.TargetOS.Linux:
            {
                ulong hw = LinuxNative.getauxval(LinuxNative.AT_HWCAP);
                ulong hw2 = LinuxNative.getauxval(LinuxNative.AT_HWCAP2);
                bool B(ulong v, int bit) => (v & (1UL << bit)) != 0;
                Set(B(hw, 3), CpuFeature.ArmAes);
                Set(B(hw, 4), CpuFeature.ArmPmull);
                Set(B(hw, 5), CpuFeature.ArmSha1);
                Set(B(hw, 6), CpuFeature.ArmSha2);
                Set(B(hw, 7), CpuFeature.ArmCrc32);
                Set(B(hw, 8), CpuFeature.ArmLse);
                Set(B(hw, 9) && B(hw, 10), CpuFeature.ArmFp16);
                Set(B(hw, 13), CpuFeature.ArmJscvt);
                Set(B(hw, 14), CpuFeature.ArmFcma);
                Set(B(hw, 15), CpuFeature.ArmRcpc);
                Set(B(hw, 20), CpuFeature.ArmDotProd);
                Set(B(hw, 22), CpuFeature.ArmSve);
                Set(B(hw2, 1), CpuFeature.ArmSve2);
                Set(B(hw2, 13), CpuFeature.ArmI8mm);
                Set(B(hw2, 14), CpuFeature.ArmBf16);
                Set(B(hw2, 23), CpuFeature.ArmSme);
                _name = LinuxArmName();
                break;
            }
            case Emit.TargetOS.MacOS:
            {
                bool S(string n) => MacNative.SysctlInt("hw.optional.arm." + n, 0) != 0;
                Set(S("FEAT_AES"), CpuFeature.ArmAes);
                Set(S("FEAT_PMULL"), CpuFeature.ArmPmull);
                Set(S("FEAT_SHA1"), CpuFeature.ArmSha1);
                Set(S("FEAT_SHA256"), CpuFeature.ArmSha2);
                Set(MacNative.SysctlInt("hw.optional.armv8_crc32", 0) != 0, CpuFeature.ArmCrc32);
                Set(S("FEAT_LSE"), CpuFeature.ArmLse);
                Set(S("FEAT_FP16"), CpuFeature.ArmFp16);
                Set(S("FEAT_DotProd"), CpuFeature.ArmDotProd);
                Set(S("FEAT_JSCVT"), CpuFeature.ArmJscvt);
                Set(S("FEAT_FCMA"), CpuFeature.ArmFcma);
                Set(S("FEAT_LRCPC"), CpuFeature.ArmRcpc);
                Set(S("FEAT_I8MM"), CpuFeature.ArmI8mm);
                Set(S("FEAT_BF16"), CpuFeature.ArmBf16);
                Set(S("FEAT_SME"), CpuFeature.ArmSme);
                _name = MacNative.SysctlString("machdep.cpu.brand_string");
                break;
            }
            default:
            {
                bool P(uint pf) => WinNative.IsProcessorFeaturePresent(pf) != 0;
                Set(P(WinNative.PF_ARM_V8_CRYPTO_INSTRUCTIONS_AVAILABLE), CpuFeature.ArmAes | CpuFeature.ArmPmull | CpuFeature.ArmSha1 | CpuFeature.ArmSha2);
                Set(P(WinNative.PF_ARM_V8_CRC32_INSTRUCTIONS_AVAILABLE), CpuFeature.ArmCrc32);
                Set(P(WinNative.PF_ARM_V81_ATOMIC_INSTRUCTIONS_AVAILABLE), CpuFeature.ArmLse);
                Set(P(WinNative.PF_ARM_V82_DP_INSTRUCTIONS_AVAILABLE), CpuFeature.ArmDotProd);
                Set(P(WinNative.PF_ARM_V83_JSCVT_INSTRUCTIONS_AVAILABLE), CpuFeature.ArmJscvt);
                Set(P(WinNative.PF_ARM_V83_LRCPC_INSTRUCTIONS_AVAILABLE), CpuFeature.ArmRcpc);
                Set(P(WinNative.PF_ARM_SVE_INSTRUCTIONS_AVAILABLE), CpuFeature.ArmSve);
                Set(P(WinNative.PF_ARM_SVE2_INSTRUCTIONS_AVAILABLE), CpuFeature.ArmSve2);
                _name = Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER");
                break;
            }
        }
        _features = f;
    }

    private static string? LinuxArmName()
    {
        string? info = PageSizes.ReadText("/proc/cpuinfo");
        if (info == null) return null;
        var seen = new List<string>();
        var counts = new Dictionary<string, int>();
        string impl = "", part = "";
        foreach (string raw in info.Split('\n'))
        {
            int colon = raw.IndexOf(':');
            if (colon < 0) continue;
            string key = raw.Substring(0, colon).Trim(), val = raw.Substring(colon + 1).Trim();
            if (key == "CPU implementer") impl = val;
            else if (key == "CPU part")
            {
                part = val;
                string name = $"implementer {impl} part {part}";
                if (!counts.ContainsKey(name)) { counts[name] = 0; seen.Add(name); }
                counts[name]++;
            }
        }
        if (seen.Count == 0) return null;
        var sb = new StringBuilder();
        foreach (string n in seen)
        {
            if (sb.Length > 0) sb.Append(" + ");
            sb.Append(counts[n]).Append("x ").Append(n);
        }
        return sb.ToString();
    }

    public static string FeatureList()
    {
        var sb = new StringBuilder();
        foreach (CpuFeature f in Enum.GetValues<CpuFeature>())
        {
            if (f == CpuFeature.None || (Features & f) != f) continue;
            if (sb.Length > 0) sb.Append(' ');
            sb.Append(f.ToString().ToLowerInvariant());
        }
        return sb.ToString();
    }

    public static bool TryParseFeature(string name, out CpuFeature f) => Enum.TryParse(name, true, out f);
}
