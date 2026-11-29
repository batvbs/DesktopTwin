using System.ComponentModel;
using System.Runtime;
using System.Runtime.InteropServices;
readonly record struct RuntimeWork(long WorkItems, long JitMethods, TimeSpan JitTime, int Gen0, int Gen1, int Gen2, long Allocated)
{
    internal static RuntimeWork Read() => new(ThreadPool.CompletedWorkItemCount, JitInfo.GetCompiledMethodCount(),
        JitInfo.GetCompilationTime(), GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2), GC.GetTotalAllocatedBytes(true));
    internal object Delta(RuntimeWork before) => new { completedWorkItems = WorkItems - before.WorkItems,
        jittedMethods = JitMethods - before.JitMethods, jitMilliseconds = (JitTime - before.JitTime).TotalMilliseconds,
        gen0 = Gen0 - before.Gen0, gen1 = Gen1 - before.Gen1, gen2 = Gen2 - before.Gen2,
        allocatedBytes = Allocated - before.Allocated };
}

readonly record struct Cpu(long Kernel, long User, ulong Cycles)
{
    internal static Cpu Read(IntPtr process)
    {
        if (!GetProcessTimes(process, out _, out _, out var kernel, out var user) || !QueryProcessCycleTime(process, out var cycles))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return new(kernel, user, cycles);
    }
    internal static object Delta(Cpu before, Cpu after, double wall)
    {
        var kernel = (after.Kernel - before.Kernel) / 10000.0;
        var user = (after.User - before.User) / 10000.0;
        return new { kernelMilliseconds = kernel, userMilliseconds = user, cpuMilliseconds = kernel + user,
            oneCorePercent = (kernel + user) / wall * 100, cycles = after.Cycles - before.Cycles };
    }
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessTimes(IntPtr process, out long created, out long exited, out long kernel, out long user);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool QueryProcessCycleTime(IntPtr process, out ulong cycles);
}
