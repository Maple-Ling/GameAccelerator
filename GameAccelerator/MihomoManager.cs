using System.Diagnostics;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace GameAccelerator;

/// <summary>mihomo.exe 进程管理 + 外部控制 API</summary>
public class MihomoManager
{
    private Process? _proc;
    private readonly string _exePath;
    private readonly string _configPath;
    private readonly int _apiPort;
    private static readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(3) };
    private readonly Queue<string> _log = new();   // 保留最近的内核日志，用于启动失败诊断
    /// <summary>启动前配置校验的警告（非致命），启动失败时附在错误信息里</summary>
    private string? _startupWarn;
    /// <summary>最近一次启动前的配置校验提示（空 = 校验通过或未校验）</summary>
    public string? StartupWarning => _startupWarn;

    public bool IsRunning => _proc != null && !_proc.HasExited;

    /// <summary>取最近几行内核日志</summary>
    public string GetLogTail(int lines = 15)
    {
        lock (_log) return string.Join("\n", _log.Skip(Math.Max(0, _log.Count - lines)));
    }

    public MihomoManager(string exePath, string configPath, int apiPort = 9097)
    {
        _exePath = exePath;
        _configPath = configPath;
        _apiPort = apiPort;
    }

    /// <summary>
    /// 异步校验配置，返回错误详情（null = 通过）。
    /// 校验逻辑在 NodeProbe 里共用：正式启动、热重载、测速临时内核三条路径一致。
    /// </summary>
    private async Task<string?> ValidateConfigAsync()
    {
        var workDir = Path.GetDirectoryName(_configPath) ?? AppContext.BaseDirectory;
        return await NodeProbe.ValidateConfigFileAsync(_exePath, _configPath, workDir).ConfigureAwait(false);
    }



    public async Task<(bool ok, string msg)> StartAsync()
    {
        if (!File.Exists(_exePath))
            return (false, $"未找到内核: {_exePath}\n请把 mihomo.exe 放到 bin/ 目录");

        if (IsRunning) return (true, "已在运行");

        // 正式配置用到了 GEOIP,CN 和 fallback-filter.geoip，必须有 geoip.metadb，
        // 否则内核会尝试联网下载，失败就退出。这里提前给出明确提示。
        try
        {
            var home = Path.GetDirectoryName(_configPath) ?? AppContext.BaseDirectory;
            if (!File.Exists(Path.Combine(home, "geoip.metadb")))
                return (false,
                    "程序目录缺少 geoip.metadb（GEOIP,CN 规则依赖它）。\n\n" +
                    "没有它内核会尝试联网下载，网络不通就会直接退出。\n\n" +
                    "处理：到【节点】页点 GeoIP 库旁边的【更新】按钮重新下载。");
        }
        catch { }

        // 启动前异步校验。注意：**只作警告，不拦启动** ——
        // 校验器可能误判（实测过校验报错但内核其实能跑），硬拦会直接让功能不可用。
        // 真能不能用以内核是否启动成功为准；失败时把校验信息附在错误里方便定位。
        _startupWarn = await ValidateConfigAsync().ConfigureAwait(false);

        try
        {
            // 关键：mihomo 的 home 目录（-d）必须指向程序目录，
            // 否则配置里 ./rules/xxx.yaml 会相对默认的 %USERPROFILE%\.config\mihomo 解析，
            // 导致 rule-provider 全部加载失败、所有流量走 MATCH,DIRECT（勾选的规则完全无效）
            var workDir = Path.GetDirectoryName(_configPath) ?? AppContext.BaseDirectory;
            var psi = new ProcessStartInfo
            {
                FileName = _exePath,
                Arguments = $"-f \"{_configPath}\" -d \"{workDir}\"",
                WorkingDirectory = workDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            _proc = Process.Start(psi);
            if (_proc == null) return (false, "启动失败");

            // 绑到 Job Object：本进程被强杀/崩溃时，内核由系统一并终止，
            // 不会留下后台残留的 mihomo.exe 占着端口和 TUN 网卡
            ProcessGuard.Attach(_proc);

            // 必须把重定向的输出读掉，否则管道缓冲区写满会把内核卡死
            _proc.OutputDataReceived += (_, e) => { if (!string.IsNullOrEmpty(e.Data)) PushLog(e.Data); };
            _proc.ErrorDataReceived += (_, e) => { if (!string.IsNullOrEmpty(e.Data)) PushLog(e.Data); };
            _proc.BeginOutputReadLine();
            _proc.BeginErrorReadLine();

            return (true, "已启动");
        }
        catch (Exception ex)
        {
            return (false, $"启动失败: {ex.Message}\n提示: Windows 上首次运行需允许防火墙/以管理员身份运行");
        }
    }

    private void PushLog(string line)
    {
        lock (_log)
        {
            _log.Enqueue(line);
            while (_log.Count > 200) _log.Dequeue();
        }
    }

    public void Stop()
    {
        if (_proc == null) return;
        try
        {
            if (!_proc.HasExited)
            {
                _proc.Kill(true);
                // 等进程真正退出，否则端口/TUN 还没释放就重新启动会失败
                _proc.WaitForExit(3000);
            }
            _proc.Dispose();
        }
        catch { }
        _proc = null;
    }

    public async Task<(bool ok, string msg)> RestartAsync()
    {
        Stop();
        await Task.Delay(500).ConfigureAwait(false);
        return await StartAsync().ConfigureAwait(false);
    }

    /// <summary>热重载配置（加速中勾选新项目时用，不需要重启内核）</summary>
    public async Task<(bool ok, string msg)> ReloadConfigAsync()
    {
        try
        {
            if (!File.Exists(_configPath)) return (false, "配置文件不存在");

            // mihomo 的 force 是 query 参数；用 payload 直接传内容，避免 Windows 路径转义问题
            var payload = File.ReadAllText(_configPath);
            var body = JsonSerializer.Serialize(new { payload });
            using var resp = await _http.PutAsync($"http://127.0.0.1:{_apiPort}/configs?force=true",
                new StringContent(body, Encoding.UTF8, "application/json"));
            if (resp.IsSuccessStatusCode) return (true, "已重载");
            var detail = await resp.Content.ReadAsStringAsync();
            return (false, $"重载失败 HTTP {(int)resp.StatusCode} {detail}");
        }
        catch (Exception ex) { return (false, $"重载失败: {ex.Message}"); }
    }

    /// <summary>关闭所有活动连接（切换节点时用，强制断开旧连接）</summary>
    public async Task CloseAllConnectionsAsync()
    {
        try
        {
            using var resp = await _http.DeleteAsync($"http://127.0.0.1:{_apiPort}/connections");
        }
        catch { }
    }

    /// <summary>查询某个代理组当前实际选中的节点名（用于校验没跑错节点）</summary>
    public async Task<string?> GetGroupNowAsync(string groupName)
    {
        try
        {
            using var resp = await _http.GetAsync($"http://127.0.0.1:{_apiPort}/proxies/{Uri.EscapeDataString(groupName)}");
            if (!resp.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            return doc.RootElement.TryGetProperty("now", out var now) ? now.GetString() : null;
        }
        catch { return null; }
    }

    /// <summary>通过 API 切换当前使用的节点组</summary>
    public async Task<(bool ok, string msg)> SelectNodeAsync(string groupName, string nodeName)
    {
        try
        {
            var url = $"http://127.0.0.1:{_apiPort}/proxies/{Uri.EscapeDataString(groupName)}";
            var body = $"{{\"name\":\"{nodeName.Replace("\"", "\\\"")}\"}}";
            var resp = await _http.PutAsync(url, new StringContent(body, System.Text.Encoding.UTF8, "application/json"));
            return resp.IsSuccessStatusCode ? (true, "已切换") : (false, $"API 返回 {resp.StatusCode}");
        }
        catch (Exception ex)
        {
            return (false, $"切换失败: {ex.Message}");
        }
    }

    /// <summary>查询 API 是否可用（说明内核正常）</summary>
    public async Task<bool> ApiAliveAsync()
    {
        try
        {
            var resp = await _http.GetAsync($"http://127.0.0.1:{_apiPort}/version");
            return resp.IsSuccessStatusCode;
        }
        catch { return false; }
    }

    /// <summary>通过 API 触发节点组延迟测试</summary>
    public async Task<(bool ok, string msg)> TestGroupDelayAsync(string groupName)
    {
        try
        {
            var url = $"http://127.0.0.1:{_apiPort}/group/{Uri.EscapeDataString(groupName)}/delay?url=https://www.gstatic.com/generate_204&timeout=3000";
            var resp = await _http.GetAsync(url);
            return resp.IsSuccessStatusCode ? (true, "延迟测试已触发") : (false, $"API 返回 {resp.StatusCode}");
        }
        catch (Exception ex) { return (false, ex.Message); }
    }

    /// <summary>获取 mihomo 的 SOCKS5 端口（供 NodeProbe 使用）</summary>
    public int SocksPort { get; set; } = 7891;
}
