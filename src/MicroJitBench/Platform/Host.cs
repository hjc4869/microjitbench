using System;
using System.Runtime.InteropServices;
using MicroJitBench.Emit;

namespace MicroJitBench.Platform;

public enum CpuArch : byte { X64, Arm64 }

/// <summary>Static facts about the process: OS, architecture and base page size.</summary>
public static class Host
{
    public static readonly TargetOS Os =
        OperatingSystem.IsWindows() ? TargetOS.Windows :
        OperatingSystem.IsMacOS() ? TargetOS.MacOS :
        OperatingSystem.IsLinux() ? TargetOS.Linux :
        throw new PlatformNotSupportedException("microjitbench supports Linux, Windows and macOS");

    public static readonly CpuArch Arch = RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.X64 => CpuArch.X64,
        Architecture.Arm64 => CpuArch.Arm64,
        _ => throw new PlatformNotSupportedException("microjitbench supports x64 and arm64"),
    };

    /// <summary>Base (smallest) page size: 4 KiB, 16 KiB (macOS, some Linux arm64) or 64 KiB.</summary>
    public static readonly int PageSize = Environment.SystemPageSize;

    public static int LogicalCpus => Environment.ProcessorCount;

    public static bool IsLinux => Os == TargetOS.Linux;
    public static bool IsWindows => Os == TargetOS.Windows;
    public static bool IsMacOS => Os == TargetOS.MacOS;

    public static string Describe() => $"{Os} {Arch}";

    public static nuint RoundUp(nuint value, nuint alignment) => (value + alignment - 1) & ~(alignment - 1);

    public static string FormatSize(ulong bytes)
    {
        if (bytes >= 1UL << 30 && bytes % (1UL << 30) == 0) return (bytes >> 30) + " GiB";
        if (bytes >= 1UL << 20 && bytes % (1UL << 20) == 0) return (bytes >> 20) + " MiB";
        if (bytes >= 1UL << 10 && bytes % (1UL << 10) == 0) return (bytes >> 10) + " KiB";
        return bytes + " B";
    }

    public static bool TryParseSize(string s, out ulong bytes)
    {
        bytes = 0;
        s = s.Trim().ToUpperInvariant();
        if (s.EndsWith("IB")) s = s[..^2];
        else if (s.EndsWith("B")) s = s[..^1];
        ulong mult = 1;
        if (s.EndsWith("K")) { mult = 1UL << 10; s = s[..^1]; }
        else if (s.EndsWith("M")) { mult = 1UL << 20; s = s[..^1]; }
        else if (s.EndsWith("G")) { mult = 1UL << 30; s = s[..^1]; }
        if (!ulong.TryParse(s, out ulong n)) return false;
        bytes = n * mult;
        return true;
    }
}
