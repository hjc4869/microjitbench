using System;
using System.Collections.Generic;

namespace MicroJitBench.Bench;

/// <summary>
/// Data point lists. Syntax (comma separated items, ranges are inclusive like AsmGen's
/// GenerateCountArray): <c>64</c>, <c>16:1024:8</c> (low:high:step), <c>16:1024</c> (step 1),
/// <c>1:65536:x2</c> (geometric, multiply by 2).
/// </summary>
public static class Counts
{
    public static int[] Range(int low, int high, int step)
    {
        if (step <= 0) throw new ArgumentException("step must be positive");
        var list = new List<int>();
        for (long i = low; i <= high; i += step) list.Add((int)i);
        return list.ToArray();
    }

    public static int[] Geometric(int low, int high, double factor)
    {
        if (low <= 0 || factor <= 1) throw new ArgumentException("geometric ranges need low > 0 and factor > 1");
        var list = new List<int>();
        for (double v = low; v <= high; v *= factor)
        {
            int iv = (int)Math.Round(v);
            if (list.Count == 0 || list[^1] != iv) list.Add(iv);
        }
        return list.ToArray();
    }

    public static bool TryParse(string text, out int[] counts, out string? error)
    {
        var list = new List<int>();
        error = null;
        counts = Array.Empty<int>();
        foreach (string rawItem in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string[] parts = rawItem.Split(':');
            try
            {
                if (parts.Length == 1)
                {
                    list.Add(int.Parse(parts[0]));
                }
                else if (parts.Length is 2 or 3)
                {
                    int low = int.Parse(parts[0]), high = int.Parse(parts[1]);
                    if (high < low) { error = $"range '{rawItem}' has high < low"; return false; }
                    if (parts.Length == 3 && (parts[2].StartsWith('x') || parts[2].StartsWith('*')))
                        list.AddRange(Geometric(low, high, double.Parse(parts[2].Substring(1), System.Globalization.CultureInfo.InvariantCulture)));
                    else
                        list.AddRange(Range(low, high, parts.Length == 3 ? int.Parse(parts[2]) : 1));
                }
                else
                {
                    error = $"cannot parse '{rawItem}'";
                    return false;
                }
            }
            catch (Exception e) when (e is FormatException or OverflowException or ArgumentException)
            {
                error = $"cannot parse '{rawItem}': {e.Message}";
                return false;
            }
        }
        if (list.Count == 0) { error = "empty count list"; return false; }
        counts = list.ToArray();
        return true;
    }

    public static string Describe(int[] counts)
    {
        if (counts.Length == 0) return "(none)";
        if (counts.Length <= 6) return string.Join(",", counts);
        return $"{counts[0]},{counts[1]},...,{counts[^1]} ({counts.Length} points)";
    }

    /// <summary>First, middle and last points (for smoke tests).</summary>
    public static int[] Sample(int[] counts)
    {
        if (counts.Length <= 3) return counts;
        return new[] { counts[0], counts[counts.Length / 2], counts[^1] };
    }
}
