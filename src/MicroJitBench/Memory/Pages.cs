using System;
using System.Collections.Generic;
using System.IO;
using MicroJitBench.Platform;

namespace MicroJitBench.Memory;

public enum PageKind : byte
{
    /// <summary>The OS base page size (4/16/64 KiB).</summary>
    Default,
    /// <summary>Opportunistic huge pages: Linux THP via madvise, Windows large pages.</summary>
    Huge,
    /// <summary>Linux hugetlbfs pages of an explicit size (needs a reserved pool).</summary>
    HugeTlb,
}

/// <summary>Requested page backing for a code or data allocation.</summary>
public readonly record struct PageRequest(PageKind Kind, ulong Size = 0)
{
    public static readonly PageRequest Default = new(PageKind.Default);

    public override string ToString() => Kind switch
    {
        PageKind.Default => "default",
        PageKind.Huge => "huge",
        _ => Size == 0 ? "hugetlb" : "hugetlb:" + Host.FormatSize(Size).Replace(" ", ""),
    };

    /// <summary>Parse "default", "huge" (THP/large), "hugetlb", "hugetlb:2M", "hugetlb:1G", or a bare size like "2M".</summary>
    public static bool TryParse(string text, out PageRequest req)
    {
        req = Default;
        string s = text.Trim().ToLowerInvariant();
        switch (s)
        {
            case "default": case "small": case "base": case "normal": return true;
            case "huge": case "thp": case "large": req = new PageRequest(PageKind.Huge); return true;
            case "hugetlb": req = new PageRequest(PageKind.HugeTlb); return true;
        }
        if (s.StartsWith("hugetlb:")) s = s.Substring(8);
        if (Host.TryParseSize(s, out ulong size) && size != 0 && (size & (size - 1)) == 0)
        {
            req = (int)size == Host.PageSize ? Default : new PageRequest(PageKind.HugeTlb, size);
            return true;
        }
        return false;
    }
}

/// <summary>Page size capabilities of the running system.</summary>
public static class PageSizes
{
    public static int Base => Host.PageSize;

    private static ulong? _thpSize;
    private static ulong? _winLarge;

    /// <summary>Linux transparent huge page (PMD) size: 2 MiB with 4 KiB pages, 32 MiB with 16 KiB, 512 MiB with 64 KiB.</summary>
    public static ulong ThpSize
    {
        get
        {
            if (_thpSize is ulong v) return v;
            ulong size = 0;
            if (Host.IsLinux)
            {
                string? s = ReadText("/sys/kernel/mm/transparent_hugepage/hpage_pmd_size");
                if (s != null) ulong.TryParse(s.Trim(), out size);
                if (size == 0) size = (ulong)Host.PageSize * (ulong)(Host.PageSize / 8); // one PMD maps PageSize/8 PTEs
            }
            _thpSize = size;
            return size;
        }
    }

    /// <summary>Linux THP mode: always, madvise or never.</summary>
    public static string ThpMode
    {
        get
        {
            string? s = Host.IsLinux ? ReadText("/sys/kernel/mm/transparent_hugepage/enabled") : null;
            if (s == null) return "unavailable";
            int a = s.IndexOf('['), b = s.IndexOf(']');
            return a >= 0 && b > a ? s.Substring(a + 1, b - a - 1) : s.Trim();
        }
    }

    public readonly record struct HugeTlbPool(ulong Size, long Total, long Free);

    /// <summary>Linux hugetlbfs pools (/sys/kernel/mm/hugepages).</summary>
    public static List<HugeTlbPool> HugeTlbPools()
    {
        var list = new List<HugeTlbPool>();
        if (!Host.IsLinux) return list;
        try
        {
            foreach (string dir in Directory.GetDirectories("/sys/kernel/mm/hugepages"))
            {
                string name = Path.GetFileName(dir); // hugepages-2048kB
                if (!name.StartsWith("hugepages-") || !name.EndsWith("kB")) continue;
                if (!ulong.TryParse(name.AsSpan(10, name.Length - 12), out ulong kb)) continue;
                long.TryParse(ReadText(Path.Combine(dir, "nr_hugepages"))?.Trim(), out long total);
                long.TryParse(ReadText(Path.Combine(dir, "free_hugepages"))?.Trim(), out long free);
                list.Add(new HugeTlbPool(kb * 1024, total, free));
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        list.Sort((x, y) => x.Size.CompareTo(y.Size));
        return list;
    }

    /// <summary>Default hugetlb page size from /proc/meminfo (Hugepagesize).</summary>
    public static ulong DefaultHugeTlbSize()
    {
        string? info = Host.IsLinux ? ReadText("/proc/meminfo") : null;
        if (info == null) return 0;
        foreach (string line in info.Split('\n'))
        {
            if (!line.StartsWith("Hugepagesize:")) continue;
            string v = line.Substring(13).Trim();
            if (v.EndsWith("kB") && ulong.TryParse(v[..^2].Trim(), out ulong kb)) return kb * 1024;
        }
        return 0;
    }

    /// <summary>Windows large page size (0 if unsupported).</summary>
    public static ulong WindowsLargePage
    {
        get
        {
            if (_winLarge is ulong v) return v;
            _winLarge = Host.IsWindows ? (ulong)WinNative.GetLargePageMinimum() : 0;
            return _winLarge.Value;
        }
    }

    internal static string? ReadText(string path)
    {
        try { return File.ReadAllText(path); }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    /// <summary>Bytes of a Linux mapping that are backed by huge pages (AnonHugePages + hugetlb), from /proc/self/smaps.</summary>
    public static ulong LinuxHugeBackedBytes(nint address)
    {
        string? smaps = Host.IsLinux ? ReadText("/proc/self/smaps") : null;
        if (smaps == null) return 0;
        ulong addr = (ulong)address;
        bool inVma = false;
        ulong huge = 0;
        foreach (string line in smaps.Split('\n'))
        {
            int dash = line.IndexOf('-');
            if (dash > 0 && dash < 17 && line.Length > dash + 1 && IsHex(line, 0, dash))
            {
                int sp = line.IndexOf(' ', dash);
                if (sp > dash && IsHex(line, dash + 1, sp))
                {
                    if (inVma) break;
                    ulong lo = Convert.ToUInt64(line.Substring(0, dash), 16);
                    ulong hi = Convert.ToUInt64(line.Substring(dash + 1, sp - dash - 1), 16);
                    inVma = addr >= lo && addr < hi;
                    continue;
                }
            }
            if (!inVma) continue;
            if (line.StartsWith("AnonHugePages:") || line.StartsWith("ShmemPmdMapped:") || line.StartsWith("FilePmdMapped:") ||
                line.StartsWith("Private_Hugetlb:") || line.StartsWith("Shared_Hugetlb:"))
            {
                string v = line.Substring(line.IndexOf(':') + 1).Trim();
                if (v.EndsWith("kB") && ulong.TryParse(v[..^2].Trim(), out ulong kb)) huge += kb * 1024;
            }
        }
        return huge;
    }

    private static bool IsHex(string s, int from, int to)
    {
        if (to <= from) return false;
        for (int i = from; i < to; i++)
            if (!Uri.IsHexDigit(s[i])) return false;
        return true;
    }
}
