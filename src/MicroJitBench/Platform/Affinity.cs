using System;
using MicroJitBench.Bench;

namespace MicroJitBench.Platform;

/// <summary>Pin the calling thread to one logical CPU.</summary>
public static unsafe class Affinity
{
    private static bool _warnedMac;

    public static bool PinCurrentThread(int cpu)
    {
        if (cpu < 0) return false;
        switch (Host.Os)
        {
            case Emit.TargetOS.Linux:
            {
                const int words = 16; // 1024 CPUs
                if (cpu >= words * 64) return false;
                ulong* mask = stackalloc ulong[words];
                for (int i = 0; i < words; i++) mask[i] = 0;
                mask[cpu / 64] = 1UL << (cpu % 64);
                return LinuxNative.sched_setaffinity(0, words * 8, mask) == 0;
            }
            case Emit.TargetOS.Windows:
            {
                // Map the global index onto (processor group, index in group).
                int remaining = cpu;
                ushort groups = WinNative.GetActiveProcessorGroupCount();
                for (ushort g = 0; g < groups; g++)
                {
                    int n = (int)WinNative.GetActiveProcessorCount(g);
                    if (remaining < n)
                    {
                        var ga = new WinNative.GROUP_AFFINITY { Mask = (nuint)1 << remaining, Group = g };
                        return WinNative.SetThreadGroupAffinity(WinNative.GetCurrentThread(), &ga, null) != 0;
                    }
                    remaining -= n;
                }
                return false;
            }
            default:
                if (!_warnedMac)
                {
                    _warnedMac = true;
                    Log.Warn("macOS does not support thread affinity; use --qos to steer threads to performance (user-interactive) or efficiency (background) cores");
                }
                return false;
        }
    }

    /// <summary>macOS quality-of-service class for the calling thread (steers P-core vs E-core scheduling).</summary>
    public static bool SetQos(string qos)
    {
        if (!Host.IsMacOS) return false;
        uint cls = qos.ToLowerInvariant() switch
        {
            "user-interactive" or "interactive" or "p" or "performance" => MacNative.QOS_CLASS_USER_INTERACTIVE,
            "user-initiated" or "initiated" => MacNative.QOS_CLASS_USER_INITIATED,
            "default" => MacNative.QOS_CLASS_DEFAULT,
            "utility" => MacNative.QOS_CLASS_UTILITY,
            "background" or "e" or "efficiency" => MacNative.QOS_CLASS_BACKGROUND,
            _ => throw new ArgumentException($"unknown QoS class '{qos}' (user-interactive, user-initiated, default, utility, background)"),
        };
        return MacNative.pthread_set_qos_class_self_np(cls, 0) == 0;
    }
}
