using System.Diagnostics;
using System.Runtime.InteropServices;

namespace GameAccelerator;

/// <summary>
/// 用 Windows Job Object 把子进程（mihomo 内核）绑到本进程的生命周期上。
///
/// 为什么需要：mihomo 是用 UseShellExecute=false 启动的子进程，而 Windows 里
/// **子进程不会随父进程退出**。一旦父进程被强杀、崩溃、或关闭流程被打断，
/// 内核就会永久留在后台（任务管理器里能看到 mihomo.exe 一直在跑，
/// 还占着 TUN 网卡和端口，下次启动就"端口被占用"）。
///
/// 绑到 Job 后由内核来保证：本进程一消失，Job 里所有进程立即被系统终止，
/// 不依赖任何 C# 清理代码有没有执行到。
/// </summary>
internal static class ProcessGuard
{
    private static IntPtr _job = IntPtr.Zero;
    private static readonly object _lock = new();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObjectW(IntPtr securityAttributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    private const int JobObjectExtendedLimitInformation = 9;
    /// <summary>父进程（Job 句柄持有者）退出时终止 Job 内所有进程</summary>
    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;

    /// <summary>懒创建 Job，并设置"句柄关闭即杀光"</summary>
    private static IntPtr EnsureJob()
    {
        lock (_lock)
        {
            if (_job != IntPtr.Zero) return _job;
            try
            {
                var job = CreateJobObjectW(IntPtr.Zero, null);
                if (job == IntPtr.Zero) return IntPtr.Zero;

                var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
                info.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;

                int size = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
                var ptr = Marshal.AllocHGlobal(size);
                try
                {
                    Marshal.StructureToPtr(info, ptr, false);
                    if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, ptr, (uint)size))
                    {
                        CloseHandle(job);
                        return IntPtr.Zero;
                    }
                }
                finally { Marshal.FreeHGlobal(ptr); }

                _job = job;
                return _job;
            }
            catch { return IntPtr.Zero; }
        }
    }

    /// <summary>
    /// 把已启动的子进程加入 Job。失败不抛异常（拿不到 Job 也不影响正常使用，
    /// 只是失去"父进程被杀时自动清理"这层保险）。
    /// </summary>
    public static void Attach(Process? proc)
    {
        if (proc == null) return;
        try
        {
            var job = EnsureJob();
            if (job == IntPtr.Zero) return;
            AssignProcessToJobObject(job, proc.Handle);
        }
        catch { /* 保险功能，失败就算了 */ }
    }

    /// <summary>主动释放 Job（进程退出时由系统自动处理，这里只用于显式清理）</summary>
    public static void Dispose()
    {
        lock (_lock)
        {
            if (_job == IntPtr.Zero) return;
            try { CloseHandle(_job); } catch { }
            _job = IntPtr.Zero;
        }
    }
}
