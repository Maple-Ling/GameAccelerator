using System.Diagnostics;
using System.Security.Principal;
using System.Windows.Forms;

namespace GameAccelerator;

internal static class Program
{
    /// <summary>单实例互斥量名字（Global 前缀可跨会话检测）</summary>
    private const string MutexName = @"Global\GameAccelerator_SingleInstance_9F3A";

    [STAThread]
    static void Main()
    {
        // 1) 先做单实例检测（在提权之前，避免已运行时又弹一次 UAC）
        if (IsAlreadyRunning())
        {
            // 自动化测试用：直接返回退出码 2，不弹窗
            if (Environment.GetEnvironmentVariable("GA_TEST_MODE") == "1")
                Environment.Exit(2);

            MessageBox.Show(
                "无界游戏加速器已经在运行了。\n\n请检查任务栏，或结束残留的 GameAccelerator.exe 进程后再试。",
                "软件已运行", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        // 2) 默认以管理员身份运行（TUN 模式必需）
        //    自动化测试/自检时必须能关掉提权：提权后的进程属于管理员，
        //    从普通权限的 shell 里杀不掉（会报“拒绝访问”），
        //    导致每次构建后都要手动去任务管理器收尾。
        //    GA_NO_ELEVATE=1 时保持当前权限启动，方便脚本拉起/关闭。
        bool noElevate = Environment.GetEnvironmentVariable("GA_NO_ELEVATE") == "1";
        if (!noElevate && !IsAdministrator() && TryRelaunchAsAdmin())
            return;

        // 3) 正式持有互斥量（提权后的实例才会走到这里）
        using var mutex = new Mutex(true, MutexName, out bool createdNew);
        if (!createdNew)
        {
            MessageBox.Show(
                "无界游戏加速器已经在运行了。",
                "软件已运行", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        ApplicationConfiguration.Initialize();
        try
        {
            Application.Run(new MainForm());
        }
        finally
        {
            // 兜底：无论窗口是怎么关掉的（正常关闭、异常、或某个清理步骤失败），
            // 都要保证内核不留在后台。这是最后一道防线 ——
            // 之前的清理全在 OnFormClosing 里，一旦那里被异常打断，
            // mihomo.exe 就会一直挂在后台，还占着端口和 TUN 网卡。
            TryCleanupKernels();
            GC.KeepAlive(mutex);
        }
    }

    /// <summary>强制清理所有内核进程（含可能残留的孤儿进程）</summary>
    private static void TryCleanupKernels()
    {
        try { NodeProbe.KillAllTempKernels(); } catch { }

        // 按镜像名清理本程序目录下的内核（处理"上次被强杀留下的残留"）
        try
        {
            var kernelPath = Path.Combine(AppContext.BaseDirectory, "bin", "mihomo.exe");
            foreach (var p in Process.GetProcessesByName("mihomo"))
            {
                try
                {
                    var path = p.MainModule?.FileName;
                    if (path != null && path.Equals(kernelPath, StringComparison.OrdinalIgnoreCase))
                    {
                        p.Kill(true);
                        p.WaitForExit(2000);
                    }
                }
                catch { }
                finally { p.Dispose(); }
            }
        }
        catch { }
    }

    /// <summary>探测是否已有实例在运行（不持有互斥量）</summary>
    private static bool IsAlreadyRunning()
    {
        try
        {
            using var probe = new Mutex(false, MutexName);
            try
            {
                if (!probe.WaitOne(0)) return true;   // 已被其他进程持有
                probe.ReleaseMutex();
                return false;
            }
            catch (AbandonedMutexException)
            {
                return false;   // 上一个进程异常退出，可以继续
            }
        }
        catch
        {
            return false;       // 检测失败就当没运行，避免误拦
        }
    }

    private static bool IsAdministrator()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    /// <summary>用 runas 重新启动自己；成功启动返回 true，用户拒绝 UAC 时返回 false</summary>
    private static bool TryRelaunchAsAdmin()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe)) return false;

            var psi = new ProcessStartInfo
            {
                FileName = exe,
                UseShellExecute = true,
                Verb = "runas",                          // 触发 UAC 提权
                WorkingDirectory = AppContext.BaseDirectory
            };
            Process.Start(psi);
            return true;
        }
        catch
        {
            // 用户点了“否”，或系统策略禁止提权 → 继续以普通权限运行
            return false;
        }
    }
}
