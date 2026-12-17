using System.Net;
using System.Net.Sockets;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace GameAccelerator;

/// <summary>
/// 节点探测。三种测试互相独立，覆盖不同用途：
///
///  1) TCP 连通（Reach）  ：直接对节点 server:port 建 TCP，全并发，不用内核。
///                          只证明"地址端口活着"，不代表协议可用；纯 UDP 协议跳过。
///  2) 真连接（RealConnect）：起临时内核 → 经 SOCKS5 走节点 → 实测到目标服务器的往返。
///                          按协议自动选目标：TCP 系走 HTTP/204，纯 UDP 系走 QUIC/HTTP3，
///                          两种都不通时降级为 UDP STUN 探测（保证 hy2/tuic 也能给出延迟）。
///  3) 游戏 UDP（Udp）   ：经节点向真实游戏端口发 UDP 探测包，测延迟 + 抖动 + 丢包率。
///
/// 统一"多轮采样取最小值 + 统计丢包率"：单次测量会被线路抖动/排队污染，
/// 实测同一节点连续 6 次可从 751ms 飙到 5508ms，取最小值才接近真实往返。
/// </summary>
public static class NodeProbe
{
    /// <summary>测试结果</summary>
    public class ProbeResult
    {
        public bool Ok;
        public int DelayMs;
        /// <summary>抖动（ms，多轮采样的极差）</summary>
        public int JitterMs;
        /// <summary>丢包率 0~100（%），-1 表示未统计</summary>
        public int LossPercent = -1;
        /// <summary>这次结果是怎么测出来的（"TCP"/"QUIC"/"UDP"，用于界面提示）</summary>
        public string Method = "";
        public string Message = "";
        /// <summary>该测试对此节点不适用（如纯 UDP 协议没法做 TCP 连通测试）</summary>
        public bool NotApplicable;
        /// <summary>
        /// 这个结果是“放宽证书校验后复测”得到的，不是第一轮结果。
        /// 界面据此不重复累加已测计数（否则进度会变成 21/20）。
        /// </summary>
        public bool IsCertRetest;
    }

    // 超时必须短：这个 client 只用来调本机 mihomo API（127.0.0.1），
    // 15 秒的超时会让"切节点 API 卡住"直接变成单个节点 15 秒，整轮测速看起来像死掉
    private static readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(3) };

    // 真连接探测专用的 client：mihomo 的 delay API 内部可能要等满 timeout，
    // 3 秒 client 超时会先把结果切成“失败”，造成能用的节点被误判 ✘
    private static readonly HttpClient _delayHttp = new() { Timeout = TimeSpan.FromSeconds(10) };

    /// <summary>正在运行的临时内核（测速用），程序退出时要统一清理，否则会残留</summary>
    private static readonly List<Process> _tempKernels = new();

    /// <summary>
    /// 程序已进入关闭流程。置位后不再启动新的临时内核 ——
    /// 否则"关闭窗口"和"测速线程刚好在启动内核"会赛跑：
    /// KillAllTempKernels 清空列表后，测速线程又把新内核塞进去，
    /// 于是程序退出了但内核还在后台跑。
    /// </summary>
    private static volatile bool _shuttingDown;

    /// <summary>标记进入关闭流程，之后不再启动临时内核</summary>
    public static void BeginShutdown() => _shuttingDown = true;

    /// <summary>杀掉所有临时内核（程序退出时调用）</summary>
    public static void KillAllTempKernels()
    {
        _shuttingDown = true;   // 顺手置位，避免清理期间又冒出新的内核
        lock (_tempKernels)
        {
            foreach (var p in _tempKernels)
            {
                try { if (!p.HasExited) { p.Kill(true); p.WaitForExit(2000); } } catch { }
                try { p.Dispose(); } catch { }
            }
            _tempKernels.Clear();
        }
    }

    /// <summary>清理同目录下残留的 mihomo 进程（上次被强杀留下的）</summary>
    public static void KillStaleKernels(string kernelPath)
    {
        try
        {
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

    // ===================== 测速目标 =====================

    /// <summary>TCP 系测速目标（HTTP/1.1，走明文 80 避免 TLS 握手把延迟放大 6~9 倍）</summary>
    private const string TcpTestHost = "www.gstatic.com";
    private const string TcpTestPath = "/generate_204";

    /// <summary>UDP 兜底目标（STUN，第三方非标准端口，机场很少专门放行）</summary>
    private const string UdpTestHost = "stun.l.google.com";
    private const int UdpTestPort = 19302;

    /// <summary>协议是否有 TCP 监听（纯 UDP 协议没有，TCP 测试直接跳过）</summary>
    private static bool IsUdpOnly(string type) => NodeParser.UdpOnlyTypes.Contains(type);

    // ===================== 内核 API 封装 =====================

    /// <summary>通过 API 切换代理组选中的节点</summary>
    public static async Task<bool> SelectProxyAsync(int apiPort, string group, string node,
                                                    CancellationToken ct = default)
    {
        try
        {
            var url = $"http://127.0.0.1:{apiPort}/proxies/{Uri.EscapeDataString(group)}";
            var body = $"{{\"name\":\"{node.Replace("\\", "\\\\").Replace("\"", "\\\"")}\"}}";
            using var resp = await _http.PutAsync(url, new StringContent(body, Encoding.UTF8, "application/json"), ct);
            return resp.IsSuccessStatusCode;
        }
        catch { return false; }
    }

    private static async Task<bool> ApiAliveAsync(int apiPort)
    {
        try
        {
            using var resp = await _http.GetAsync($"http://127.0.0.1:{apiPort}/version");
            return resp.IsSuccessStatusCode;
        }
        catch { return false; }
    }

    private static bool PortFree(int port)
    {
        try
        {
            using var l = new TcpListener(IPAddress.Loopback, port);
            l.Start();
            l.Stop();
            return true;
        }
        catch { return false; }
    }

    // ===================== 真连接延迟（按协议自适应） =====================

    /// <summary>
    /// 经 SOCKS5 测"真连接"延迟。按协议特性选择探测路径：
    ///
    ///   TCP 系（ss/vmess/vless/trojan/socks5/http/…）
    ///       HTTP/1.1 keep-alive 连发多次取最小值（≈1 RTT），失败再用 UDP 兜底。
    ///
    ///   纯 UDP 系（hysteria2/tuic/wireguard）
    ///       先用 UDP 探测（这类协议本就为 UDP 优化，且 hysteria v1 的 protocol=udp
    ///       只转发 UDP、TCP 根本走不了），再用 HTTP 补充。
    ///
    /// 旧实现所有协议一律硬编码 http://:80，hy2/tuic 必然失败 →
    /// 游戏最该用的协议全显示"不可用"，这是"延迟测试不完善"的主因之一。
    /// </summary>
    /// <param name="timeoutMs">
    /// 单个节点的<b>总</b>预算上限（默认 2.5 秒）。不是单次请求的超时：
    /// 超过 2.5 秒还测不出延迟的节点，实际用起来就是遭罪，多等也没有参考价值，
    /// 所以这里对整个探测流程设硬上限，到点就返回"超时"。
    /// </param>
    public static async Task<ProbeResult> TestRealDelayAsync(
        int socksPort, string nodeType, int samples = 2, int timeoutMs = 2500,
        CancellationToken ct = default)
    {
        // 总预算：所有子探测共享这 2.5 秒，避免"HTTP + UDP 兜底"叠加成好几秒
        using var budgetCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budgetCts.CancelAfter(timeoutMs);
        var bt = budgetCts.Token;

        // 子探测的单项超时也收紧，让它们能在总预算内跑完（而不是一开跑就吃满 2.5 秒）
        var perStep = Math.Max(700, timeoutMs / 2);

        async Task<ProbeResult> TryHttp()
        {
            try { return await TestHttpDelayViaSocksAsync(socksPort, samples: samples, timeoutMs: perStep, ct: bt); }
            catch (OperationCanceledException) { return new ProbeResult { Message = "超时" }; }
        }

        async Task<ProbeResult> TryUdp(int s, int targets)
        {
            try { return await TestUdpSupport(socksPort, perStep, samples: s, maxStunTargets: targets, ct: bt); }
            catch (OperationCanceledException) { return new ProbeResult { Message = "超时" }; }
        }

        if (IsUdpOnly(nodeType))
        {
            var udp = await TryUdp(3, 2);
            if (udp.Ok) return udp;

            if (bt.IsCancellationRequested) return BudgetExceeded(timeoutMs);

            var viaTcp = await TryHttp();
            return viaTcp.Ok ? viaTcp : udp;
        }

        var http = await TryHttp();
        if (http.Ok) return http;

        if (bt.IsCancellationRequested) return BudgetExceeded(timeoutMs);

        // TCP 系节点但 HTTP 不通（目标被墙 / 节点只放行部分端口）→ 用 UDP 给个参考值。
        // 兜底必须轻量：1 个 STUN 目标、1 次采样。
        var fallback = await TryUdp(1, 1);
        if (fallback.Ok)
        {
            fallback.Message = $"仅 UDP 可达：{fallback.Message}";
            return fallback;
        }
        if (bt.IsCancellationRequested) return BudgetExceeded(timeoutMs);
        return http;
    }

    /// <summary>超出 2.5 秒预算的统一返回（不标 Ok，界面上显示为不可用/超时）</summary>
    private static ProbeResult BudgetExceeded(int timeoutMs)
        => new() { Message = $"超时（>{timeoutMs / 1000.0:0.#}s，实际使用体验较差）" };

    /// <summary>
    /// 经 SOCKS5 走 TCP + HTTP/1.1 keep-alive，连发多次请求取最小值。
    /// 第一次含"到节点的握手 + 节点到目标建连"，之后只剩目标 HTTP 往返（≈1 RTT）。
    /// 实测：mihomo /delay 741ms，本方法 244ms，与其 UDP 延迟 243ms 吻合。
    /// </summary>
    public static async Task<ProbeResult> TestHttpDelayViaSocksAsync(
        int socksPort, string host = TcpTestHost, string path = TcpTestPath,
        int port = 80, int timeoutMs = 2500, int samples = 2, CancellationToken ct = default)
    {
        try
        {
            using var tcp = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            // 链接外部 ct：否则用户点"停止"后，这里还要等满 timeoutMs 才会返回，
            // 状态栏就卡在"测速中 x/y"不动
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeoutMs);
            // 连本机 socks 端口是瞬时的，超时应该留给后面的 SOCKS5 CONNECT
            await tcp.ConnectAsync(IPAddress.Loopback, socksPort, cts.Token);
            var s = new NetworkStream(tcp, ownsSocket: false);

            // SOCKS5（无认证）
            await s.WriteAsync(new byte[] { 0x05, 0x01, 0x00 }, cts.Token);
            var g = new byte[2];
            await s.ReadExactlyAsync(g, cts.Token);
            if (g[1] != 0x00) return new ProbeResult { Message = "SOCKS5 认证失败" };

            // CONNECT host:port（域名 ATYP=3）
            var hb = Encoding.ASCII.GetBytes(host);
            var req = new List<byte> { 0x05, 0x01, 0x00, 0x03, (byte)hb.Length };
            req.AddRange(hb);
            req.Add((byte)(port >> 8)); req.Add((byte)(port & 0xFF));
            await s.WriteAsync(req.ToArray(), cts.Token);

            // SOCKS5 CONNECT 回复：节点连不上目标时会一直挂在这里，
            // 用独立短超时（1.8s）快速判定，而不是等满整个 timeoutMs
            using (var connCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token))
            {
                connCts.CancelAfter(1800);
                try
                {
                    var h = new byte[4];
                    await s.ReadExactlyAsync(h, connCts.Token);
                    if (h[1] != 0x00) return new ProbeResult { Message = $"节点连目标失败（SOCKS5 {h[1]}）" };
                    int alen = h[3] switch { 1 => 4, 4 => 16, _ => 0 };
                    if (h[3] == 3) { var l = new byte[1]; await s.ReadExactlyAsync(l, connCts.Token); alen = l[0]; }
                    await s.ReadExactlyAsync(new byte[alen + 2], connCts.Token);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    return new ProbeResult { Message = "节点连目标超时" };
                }
            }

            async Task<int> OneRequestAsync()
            {
                var body = $"GET {path} HTTP/1.1\r\nHost: {host}\r\nUser-Agent: curl/8\r\nConnection: keep-alive\r\n\r\n";
                var sw = Stopwatch.StartNew();
                // 每个请求单独计时：共用一个 cts 会让第一个请求超时后，
                // 后面的请求立刻被取消，测出来的结果没意义
                using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
                reqCts.CancelAfter(timeoutMs);
                try
                {
                    await s.WriteAsync(Encoding.ASCII.GetBytes(body), reqCts.Token);
                    var buf = new byte[1024];
                    var acc = new List<byte>();
                    while (true)
                    {
                        var n = await s.ReadAsync(buf, reqCts.Token);
                        if (n <= 0) return 0;
                        acc.AddRange(buf.Take(n));
                        if (BytesIndexOf(acc, HeaderEnd) >= 0) break;
                    }
                    sw.Stop();
                    return (int)sw.ElapsedMilliseconds;
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    return 0;   // 这个请求超时，交给上层决定是否继续
                }
            }

            var rtts = new List<int>();
            int first = 0;
            for (int i = 0; i < Math.Max(1, samples) + 1; i++)
            {
                if (ct.IsCancellationRequested) break;
                var t = await OneRequestAsync();
                if (t <= 0)
                {
                    // 不通就立刻收工：继续重试只会让"测一个坏节点"从 2.5 秒变 7 秒，
                    // 几十个节点下来用户会以为程序卡死
                    break;
                }
                // 单次往返已接近上限（>=1.5s）的节点，多采几次也没有参考价值，直接返回。
                // 上限 2.5s 时不可能返回更大的值，所以用"接近上限"来判断，
                // 否则这个判断永远不成立（等于白写）。
                if (i == 0 && t >= 1800)
                {
                    return new ProbeResult
                    {
                        Ok = true, DelayMs = t, Method = "TCP",
                        Message = $"{t}ms（接近上限，实测体验较差）"
                    };
                }
                if (i == 0) { first = t; continue; }   // 第一次含握手，只作保底
                rtts.Add(t);
            }

            if (rtts.Count == 0)
            {
                if (first <= 0) return new ProbeResult { Message = "真连接无响应" };
                return new ProbeResult { Ok = true, DelayMs = first, Method = "TCP", Message = $"{first}ms" };
            }

            var best = rtts.Min();
            var jitter = rtts.Max() - rtts.Min();
            return new ProbeResult
            {
                Ok = true,
                DelayMs = best,
                JitterMs = jitter,
                Method = "TCP",
                Message = jitter > 60 ? $"{best}ms（抖动±{jitter}ms）" : $"{best}ms"
            };
        }
        catch (OperationCanceledException)
        {
            return new ProbeResult { Message = "真连接超时" };
        }
        catch (Exception ex)
        {
            return new ProbeResult { Message = $"真连接失败: {ex.Message}" };
        }
    }

    // ===================== SOCKS5 底层 =====================

    /// <summary>
    /// 建立 SOCKS5 UDP ASSOCIATE，返回 UDP socket、中继地址和控制用的 TCP 连接。
    /// TCP 控制连接必须由调用方持有并在用完时释放：中继一旦发现控制连接断开就会关掉 UDP 端口。
    /// </summary>
    private static async Task<(Socket? socket, Socket? control, IPAddress relayIp, int relayPort, string error)>
        OpenSocksUdpAsync(int socksPort, int timeoutMs)
    {
        Socket? tcp = null;
        try
        {
            tcp = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            using var cts = new CancellationTokenSource(timeoutMs);
            await tcp.ConnectAsync(IPAddress.Loopback, socksPort, cts.Token);

            await tcp.SendAsync(new byte[] { 0x05, 0x01, 0x00 }, SocketFlags.None, cts.Token);
            var greeting = new byte[2];
            var gn = await tcp.ReceiveAsync(greeting, SocketFlags.None, cts.Token);
            if (gn < 2 || greeting[1] != 0x00)
            {
                tcp.Dispose();
                return (null, null, IPAddress.Loopback, 0, "SOCKS5 认证失败");
            }

            await tcp.SendAsync(new byte[] { 0x05, 0x03, 0x00, 0x01, 0, 0, 0, 0, 0, 0 },
                SocketFlags.None, cts.Token);
            var reply = new byte[10];
            var rn = await tcp.ReceiveAsync(reply, SocketFlags.None, cts.Token);
            if (rn < 10 || reply[1] != 0x00)
            {
                tcp.Dispose();
                return (null, null, IPAddress.Loopback, 0, "节点拒绝 UDP ASSOCIATE（不支持 UDP）");
            }

            var relayIp = new IPAddress(reply[4..8]);
            if (relayIp.Equals(IPAddress.Any)) relayIp = IPAddress.Loopback;
            var relayPort = (reply[8] << 8) | reply[9];

            var udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            udp.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            return (udp, tcp, relayIp, relayPort, "");
        }
        catch (Exception ex)
        {
            try { tcp?.Dispose(); } catch { }
            return (null, null, IPAddress.Loopback, 0, $"SOCKS5 UDP 建连失败: {ex.Message}");
        }
    }

    // ===================== TCP 连通（无内核，全并发） =====================

    /// <summary>
    /// 纯 TCP 连通性：直接对节点 server:port 做 TCP 握手测 RTT。
    /// 不经过内核/代理，可全并发，用于快速筛掉根本连不上的节点。
    /// 注意：只验证"地址端口能建 TCP 连接"，不代表代理认证/协议可用。
    /// </summary>
    public static async Task<ProbeResult> TestTcpReachableAsync(string host, int port, int timeoutMs = 3000, CancellationToken ct = default)
    {
        try
        {
            using var tcp = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeoutMs);
            var sw = Stopwatch.StartNew();
            await tcp.ConnectAsync(host, port, cts.Token);
            sw.Stop();
            return new ProbeResult
            {
                Ok = true,
                DelayMs = (int)sw.ElapsedMilliseconds,
                Method = "TCP",
                Message = $"{sw.ElapsedMilliseconds}ms"
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new ProbeResult { Message = "不通（超时）" };
        }
        catch (Exception ex)
        {
            return new ProbeResult { Message = $"不通（{ex.Message}）" };
        }
    }

    /// <summary>批量 TCP 连通性测试（限并发，无需内核，速度很快）</summary>
    public static async Task TestAllNodesReachAsync(
        List<NodeInfo> nodes, Action<NodeInfo, ProbeResult> onResult, int concurrency = 16,
        Action<int, int, string>? onProgress = null, CancellationToken ct = default)
    {
        using var sem = new SemaphoreSlim(concurrency);
        int finished = 0;
        try
        {
            await Task.WhenAll(nodes.Select(async n =>
            {
                // 纯 UDP 协议没有 TCP 监听，做 TCP 连通测试无意义
                if (IsUdpOnly(n.Type))
                {
                    onResult(n, new ProbeResult
                    {
                        NotApplicable = true,
                        Method = "UDP",
                        Message = $"{n.Type} 是 UDP 协议，无 TCP 端口（看真连接/UDP 列）"
                    });
                    onProgress?.Invoke(Interlocked.Increment(ref finished), nodes.Count, n.Name);
                    return;
                }

                await sem.WaitAsync(ct);
                try
                {
                    var host = n.Fields.TryGetValue("server", out var s) ? s?.ToString() ?? "" : "";
                    var port = n.Fields.TryGetValue("port", out var p) && int.TryParse(p?.ToString(), out var pi) ? pi : 0;
                    if (string.IsNullOrEmpty(host) || port <= 0)
                    {
                        onResult(n, new ProbeResult { Message = "缺少 server/port" });
                        onProgress?.Invoke(Interlocked.Increment(ref finished), nodes.Count, n.Name);
                        return;
                    }
                    onResult(n, await TestTcpReachableAsync(host, port, 3000, ct));
                    onProgress?.Invoke(Interlocked.Increment(ref finished), nodes.Count, n.Name);
                }
                finally { sem.Release(); }
            }));
        }
        catch (OperationCanceledException) { /* 用户停止测速 */ }
    }

    private static readonly byte[] HeaderEnd = { 0x0D, 0x0A, 0x0D, 0x0A };
    private static int BytesIndexOf(List<byte> data, byte[] pat)
    {
        for (int i = 0; i + pat.Length <= data.Count; i++)
        {
            bool ok = true;
            for (int j = 0; j < pat.Length; j++)
                if (data[i + j] != pat[j]) { ok = false; break; }
            if (ok) return i;
        }
        return -1;
    }

    /// <summary>
    /// 用 mihomo 内核自带的 /proxies/{name}/delay 测真连接。
    /// 由内核完成探测，避开手写 SOCKS5 的几个坑：keep-alive 响应残留串包、
    /// 单次请求超时过紧、切换 select 组后的等待误差 —— 能用的节点不会再被误判 ✘。
    /// 结果与 Clash 系客户端一致，且不需要切组（每个节点独立测）。
    /// </summary>
    public static async Task<ProbeResult> TestRealDelayViaApiAsync(
        int apiPort, string nodeName, int timeoutMs = 2500, CancellationToken ct = default)
    {
        // 目标按“可达性从高到低”排列：先内核标准目标，再 HTTP / 另一家兜底
        var targets = new[]
        {
            "https://www.gstatic.com/generate_204",
            "http://www.gstatic.com/generate_204",
            "https://cp.cloudflare.com/generate_204"
        };
        var last = "节点不可用（测试目标不可达）";
        foreach (var url in targets)
        {
            if (ct.IsCancellationRequested) return new ProbeResult { Message = "已取消" };
            try
            {
                var req = $"http://127.0.0.1:{apiPort}/proxies/{Uri.EscapeDataString(nodeName)}/delay" +
                          $"?timeout={timeoutMs}&url={Uri.EscapeDataString(url)}";
                using var resp = await _delayHttp.GetAsync(req, ct);
                if (!resp.IsSuccessStatusCode)
                {
                    last = $"节点不可用（HTTP {(int)resp.StatusCode}）";
                    continue;
                }
                var text = await resp.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(text);
                if (doc.RootElement.TryGetProperty("delay", out var d) && d.TryGetInt32(out var ms) && ms > 0)
                    return new ProbeResult { Ok = true, DelayMs = ms, Method = "TCP", Message = $"{ms}ms" };
                if (doc.RootElement.TryGetProperty("message", out var m))
                    last = "节点不可用：" + (m.GetString() ?? "未知错误");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return new ProbeResult { Message = "已取消" };
            }
            catch (Exception ex)
            {
                last = "真连接失败: " + ex.Message;
            }
        }
        return new ProbeResult { Message = last };
    }

    // ===================== 批量真连接测速 =====================

    /// <summary>
    /// 串行测全部节点的真连接延迟。默认用内核自带的 delay API（每个节点独立测，不需要切换）；
    /// 仅当节点名含 '/'（REST 路径无法表达）时退回 SOCKS 直测。
    /// 始终用临时内核，不影响正在加速的流量。
    /// </summary>
    public static async Task<string?> TestAllNodesTcpAsync(
        List<NodeInfo> nodes, string kernelPath, string workDir,
        Action<NodeInfo, ProbeResult> onResult, Action<int, int, string>? onProgress = null,
        CancellationToken ct = default, Action<string>? onStatus = null,
        ISet<string>? certRetestNames = null)
    {
        // 第一轮失败、但属于“TLS 协议且未关证书校验”的节点，第二轮放宽证书再测一次。
        // certRetestNames 非空时只允许其中的节点复测（一般只传手动节点）：
        // 机场订阅节点证书正常，失败多半是节点挂了/网络抖动，
        // 对它们复测会把大量正常节点误标成“自签证书”（实际发生过一次）。
        var certSuspects = new List<NodeInfo>();
        void Report(NodeInfo n, ProbeResult r)
        {
            if (!r.Ok && !r.NotApplicable && n.NeedsCertRelax
                && (certRetestNames == null || certRetestNames.Contains(n.Name)))
                certSuspects.Add(n);
            onResult(n, r);
        }

        var err = await WithTempKernelAsync(nodes, kernelPath, workDir, async (socksPort, apiPort) =>
        {
            for (int i = 0; i < nodes.Count; i++)
            {
                if (ct.IsCancellationRequested) break;
                var n = nodes[i];
                onProgress?.Invoke(i + 1, nodes.Count, n.Name);

                ProbeResult r;
                // 统一走 SOCKS 直测（HTTP keep-alive 连发多次取最小值）：
                // mihomo 的 /proxies/{name}/delay 每次都新建完整连接（TCP 握手 + TLS 2 RTT
                // + HTTP 1 RTT ≈ 4 个往返），对 reality / tuic 会报出 2~3 倍虚高值
                // （实测同一节点：API 265~457ms，真实 86~139ms）。
                // 而游戏是持续长连接，keep-alive 的 RTT 才接近实际体验。
                if (await SelectProxyAsync(apiPort, ConfigGenerator.MainGroupName, n.Name, ct))
                {
                    try { await Task.Delay(350, ct); } catch (OperationCanceledException) { break; }
                    r = await TestRealDelayAsync(socksPort, n.Type, ct: ct);
                    // 直测不通时退回内核 API：SOCKS 路径可能被目标墙，API 换目标能通
                    if (!r.Ok) r = await TestRealDelayViaApiAsync(apiPort, n.Name, 2500, ct);
                }
                else
                {
                    r = await TestRealDelayViaApiAsync(apiPort, n.Name, 2500, ct);
                }

                // 纯 UDP 协议（hysteria v1 protocol=udp 等）TCP 目标可能走不通 → UDP STUN 兜底
                if (!r.Ok && IsUdpOnly(n.Type) && !ct.IsCancellationRequested)
                {
                    if (await SelectProxyAsync(apiPort, ConfigGenerator.MainGroupName, n.Name, ct))
                    {
                        try { await Task.Delay(350, ct); } catch (OperationCanceledException) { break; }
                        var udp = await TestUdpSupport(socksPort, 2500, samples: 2, ct: ct);
                        if (udp.Ok)
                        {
                            udp.Method = "UDP";
                            udp.Message = "仅 UDP 可达（TCP 目标不可达）";
                            r = udp;
                        }
                    }
                }
                Report(n, r);
            }
        }, onStatus);

        if (err != null) return err;
        if (certSuspects.Count > 0) await RetestWithRelaxedCertAsync(certSuspects, kernelPath, workDir, onResult, onStatus, ct);
        return null;
    }

    // ===================== 批量 UDP 测速 =====================

    /// <summary>
    /// 逐个测所有节点的 UDP 延迟（需串行切节点，约 2~4 秒/节点）。
    /// 用临时内核，不影响正在进行的加速。
    /// </summary>
    public static async Task<string?> TestAllNodesUdpAsync(
        List<NodeInfo> nodes, string kernelPath, string workDir,
        Action<NodeInfo, ProbeResult> onResult,
        Action<int, int, string>? onProgress = null, CancellationToken ct = default,
        Action<string>? onStatus = null, ISet<string>? certRetestNames = null)
    {
        var certSuspects = new List<NodeInfo>();
        void Report(NodeInfo n, ProbeResult r)
        {
            if (!r.Ok && !r.NotApplicable && n.NeedsCertRelax
                && (certRetestNames == null || certRetestNames.Contains(n.Name)))
                certSuspects.Add(n);
            onResult(n, r);
        }

        var err = await WithTempKernelAsync(nodes, kernelPath, workDir, async (socksPort, apiPort) =>
        {
            for (int i = 0; i < nodes.Count; i++)
            {
                if (ct.IsCancellationRequested) break;
                var n = nodes[i];
                onProgress?.Invoke(i + 1, nodes.Count, n.Name);
                if (!await SelectProxyAsync(apiPort, ConfigGenerator.MainGroupName, n.Name, ct))
                {
                    onResult(n, new ProbeResult { Message = "切换节点失败" });
                    continue;
                }
                try { await Task.Delay(350, ct); } catch (OperationCanceledException) { break; }
                Report(n, await TestUdpSupport(socksPort, 3000, samples: 4, ct: ct));
            }
        }, onStatus);

        if (err != null) return err;
        if (certSuspects.Count > 0) await RetestWithRelaxedCertAsync(certSuspects, kernelPath, workDir, onResult, onStatus, ct);
        return null;
    }

    /// <summary>
    /// 证书校验失败后的复测（只针对第一轮失败、且是 TLS 协议且没关证书校验的节点）。
    ///
    /// 为什么需要这一轮：自建节点（尤其 tuic / hysteria2）几乎清一色自签证书，
    /// 而节点分享链接里通常不带 allow_insecure —— 于是“节点完全健康”却全部显示不可用，
    /// 用户只会得出“软件不支持这个协议”的错误结论。
    ///
    /// 复测能通 = 证书校验是唯一障碍：此时永久关掉该校验（写回节点字段，
    /// 会随 config.json 的 SelfSignedNodes 落盘），正式加速时就不会再失败。
    /// </summary>
    private static async Task RetestWithRelaxedCertAsync(
        List<NodeInfo> suspects, string kernelPath, string workDir,
        Action<NodeInfo, ProbeResult> onResult, Action<string>? onStatus, CancellationToken ct)
    {
        if (suspects.Count == 0 || ct.IsCancellationRequested) return;
        onStatus?.Invoke($"{suspects.Count} 个节点证书校验未通过，正在放行证书后复测");

        await WithTempKernelAsync(suspects, kernelPath, workDir, async (socksPort, apiPort) =>
        {
            for (int i = 0; i < suspects.Count; i++)
            {
                if (ct.IsCancellationRequested) break;
                var n = suspects[i];

                ProbeResult r;
                if (!await SelectProxyAsync(apiPort, ConfigGenerator.MainGroupName, n.Name, ct))
                {
                    r = await TestRealDelayViaApiAsync(apiPort, n.Name, 2500, ct);
                }
                else
                {
                    try { await Task.Delay(350, ct); } catch (OperationCanceledException) { break; }
                    r = await TestRealDelayAsync(socksPort, n.Type, ct: ct);
                    if (!r.Ok) r = await TestRealDelayViaApiAsync(apiPort, n.Name, 2500, ct);
                }

                if (!r.Ok && IsUdpOnly(n.Type) && !ct.IsCancellationRequested)
                {
                    if (await SelectProxyAsync(apiPort, ConfigGenerator.MainGroupName, n.Name, ct))
                    {
                        try { await Task.Delay(350, ct); } catch (OperationCanceledException) { break; }
                        var udp = await TestUdpSupport(socksPort, 2500, samples: 2, ct: ct);
                        if (udp.Ok) { udp.Method = "UDP"; udp.Message = "仅 UDP 可达"; r = udp; }
                    }
                }

                // 复测仍失败 → 不动它，保留第一轮的失败结果（不覆盖用户的判断）
                if (!r.Ok) continue;

                n.RelaxCertVerify();
                r.Message = "自签证书已自动放行（" + r.Message + "）";
                r.IsCertRetest = true;
                onResult(n, r);
            }
        }, onStatus, relaxCertVerify: true);
    }

    // ===================== 临时内核 =====================

    /// <summary>
    /// 用 `mihomo -t` 校验配置文件能否被内核接受。返回 null 表示通过，否则是错误详情。
    ///
    /// 重要：这是**异步**的，且调用方应把它当作“警告”而不是硬门槛。
    /// 原因：同步版本用 WaitForExit 阻塞调用线程，测速时它跑在 UI 线程上，
    /// 一旦内核响应慢就会把界面卡死（实测过 15 秒无响应）。
    /// 而且校验结果与真实启动行为不一定完全一致，误判会直接让功能不可用。
    /// 所以：校验失败只作为附加信息，最终以内核能否真正启动为准。
    /// </summary>
    public static async Task<string?> ValidateConfigFileAsync(
        string exePath, string configPath, string workDir, int timeoutMs = 8000)
    {
        try
        {
            if (!File.Exists(configPath)) return $"配置文件不存在: {configPath}";
            if (!File.Exists(exePath)) return null;   // 让调用方去报“未找到内核”

            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = $"-t -f \"{configPath}\" -d \"{workDir}\"",
                WorkingDirectory = workDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var p = Process.Start(psi);
            if (p == null) return null;

            // 异步读取管道，避免缓冲区满导致死锁
            var outTask = p.StandardOutput.ReadToEndAsync();
            var errTask = p.StandardError.ReadToEndAsync();

            using var cts = new CancellationTokenSource(timeoutMs);
            try
            {
                await p.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { p.Kill(true); } catch { }
                return $"配置校验超时（{timeoutMs / 1000} 秒）。\n\n" +
                       "常见原因：GeoIP 库（geoip.metadb）不在程序目录，内核在尝试联网下载。";
            }

            var text = (await outTask.ConfigureAwait(false)) + (await errTask.ConfigureAwait(false));
            if (p.ExitCode == 0 && text.Contains("test is successful")) return null;

            var errLines = text.Split('\n')
                .Select(l => l.Trim())
                .Where(l => l.Contains("level=error") || l.Contains("test failed") || l.Contains("Parse config error"))
                .Take(4)
                .ToList();
            var detail = errLines.Count > 0 ? string.Join("\n", errLines) : text.Trim();
            if (detail.Length > 1200) detail = detail[..1200] + "…";
            return detail;
        }
        catch
        {
            return null;   // 校验器自身异常不阻塞
        }
    }



    /// <summary>
    /// 启动一个临时 mihomo（TUN 关闭、独立端口，不接管系统流量）执行探测，结束后自动关闭。
    /// action(socksPort, apiPort)。返回 null 表示成功，否则是错误信息。
    /// </summary>
    public static async Task<string?> WithTempKernelAsync(
        List<NodeInfo> nodes, string kernelPath, string workDir,
        Func<int, int, Task> action, Action<string>? onStatus = null,
        bool relaxCertVerify = false)
    {
        if (_shuttingDown) return "程序正在退出";
        if (nodes.Count == 0) return "没有节点";
        if (!File.Exists(kernelPath)) return $"未找到内核: {kernelPath}";

        // 找一组空闲端口（mixed-port / socks-port / api）
        int mixedPort = 17890;
        while (mixedPort < 17990 && !(PortFree(mixedPort) && PortFree(mixedPort + 1))) mixedPort += 2;
        int apiPort = mixedPort + 2;
        while (apiPort < mixedPort + 50 && !PortFree(apiPort)) apiPort++;

        var tempCfgPath = Path.Combine(workDir, ".probe-config.yaml");
        var cfg = new AppConfig
        {
            MixedPort = mixedPort,
            ApiPort = apiPort,
            EnableTun = false,          // 关键：不接管系统流量
            SelectedItems = new()       // 不写任何规则
        };
        var yaml = ConfigGenerator.Generate(cfg, nodes, new List<AccelItem>(), probeMode: true,
                                            relaxCertVerify: relaxCertVerify);
        File.WriteAllText(tempCfgPath, yaml);

        // 启动前异步校验：拿到错误只作“附加信息”，不因此放弃启动。
        // 校验器可能误判（实测过校验报错但内核能正常跑），硬拦会让测速直接不可用。
        // 真正能不能用，以内核能否启动成功为准；若启动失败，再把这段信息一并带回去。
        var cfgWarn = await ValidateConfigFileAsync(kernelPath, tempCfgPath, workDir).ConfigureAwait(false);

        Process? proc = null;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = kernelPath,
                Arguments = $"-f \"{tempCfgPath}\" -d \"{workDir}\"",
                WorkingDirectory = Path.GetDirectoryName(kernelPath) ?? workDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            // 启动前最后确认一次：等待端口/进程期间用户可能已经点了关闭
            if (_shuttingDown) return "程序正在退出";

            proc = Process.Start(psi);
            if (proc == null) return "内核启动失败";
            // 测速用的临时内核同样绑 Job：程序崩溃时不会留下孤儿进程
            ProcessGuard.Attach(proc);

            lock (_tempKernels)
            {
                // 已经进入关闭流程：立刻杀掉刚启动的这个，不要再登记
                if (_shuttingDown)
                {
                    try { proc.Kill(true); proc.WaitForExit(2000); } catch { }
                    try { proc.Dispose(); } catch { }
                    return "程序正在退出";
                }
                _tempKernels.Add(proc);
            }

            // 必须把输出读掉，否则管道写满会把内核卡死；同时留最后几行用于诊断
            var tail = new Queue<string>();
            void Sink(string? line)
            {
                if (string.IsNullOrWhiteSpace(line)) return;
                lock (tail) { tail.Enqueue(line); while (tail.Count > 12) tail.Dequeue(); }
            }
            proc.OutputDataReceived += (_, e) => Sink(e.Data);
            proc.ErrorDataReceived += (_, e) => Sink(e.Data);
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            // 等 API 就绪（这一步通常要 1~3 秒，必须先告诉用户在干什么，
            // 否则状态栏一直停在"测速中 N 个节点"，看起来像卡死了）
            onStatus?.Invoke("正在启动临时内核…");
            bool ready = false;
            for (int i = 0; i < 40; i++)
            {
                await Task.Delay(250);
                if (proc.HasExited)
                {
                    string detail;
                    lock (tail) detail = string.Join(" | ", tail);
                    var msg = $"内核启动后立即退出：{Truncate(detail, 400)}";
                    if (cfgWarn != null) msg += $"\n\n【启动前校验也报了问题】\n{cfgWarn}";
                    return msg;
                }
                if (await ApiAliveAsync(apiPort)) { ready = true; break; }
            }
            if (!ready)
            {
                var msg = "内核 API 未就绪（超时）";
                if (cfgWarn != null) msg += $"\n\n【启动前校验也报了问题】\n{cfgWarn}";
                return msg;
            }

            onStatus?.Invoke("内核已就绪，开始测速…");
            await action(mixedPort + 1, apiPort);
            return null;
        }
        catch (Exception ex)
        {
            return $"探测失败: {ex.Message}";
        }
        finally
        {
            try { if (proc != null && !proc.HasExited) proc.Kill(true); } catch { }
            if (proc != null) lock (_tempKernels) _tempKernels.Remove(proc);
            try { proc?.Dispose(); } catch { }
            try { if (File.Exists(tempCfgPath)) File.Delete(tempCfgPath); } catch { }
        }
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    // ===================== 游戏 UDP 能力 =====================

    /// <summary>
    /// 检测节点的 UDP 能力，按"对游戏是否有意义"排序：
    ///   1) STUN 组（19302/3478 等非标准端口）—— 能通说明机场不限端口，游戏 UDP 大概率可用
    ///   2) DNS(53) —— 只作辅助信息：很多网络会干扰公共 DNS，DNS 不通不代表游戏不通
    ///
    /// 旧实现把 DNS 当第一道门槛，DNS 偶发超时就直接判"不支持 UDP"，
    /// 而且拿 1.1.1.1:3074 这种非游戏服务器当探针（对方根本不回包），
    /// 产生"游戏端口未放行"的假警报 —— 这两点都会误导用户换掉好节点。
    /// </summary>
    public static async Task<ProbeResult> TestUdpSupport(int socksPort, int timeoutMs = 4000, int samples = 4,
        int maxStunTargets = 3, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested) return new ProbeResult { Message = "已取消" };

        // 0) 游戏方向优先：亚太 NTP（123 端口）
        //    这才是用户真正关心的（游戏服务器在亚太），而且能发现
        //    “到 cloudflare 很好、到日本却丢 80%”这种单看 STUN 发现不了的问题。
        //    采样数取小：每多一个目标就多一份超时预算，总预算必须可控。
        var regionResults = new List<(string label, int stable, int jitter, int loss)>();
        // 只测 2 个方向（亚服主要在韩国/日本）：每多一个就多一份超时预算
        var regionCount = 2;
        foreach (var (host, label) in GameRegionTargets.Take(regionCount))
        {
            if (ct.IsCancellationRequested) break;
            var ip = await ResolveIpv4Async(host);
            if (ip == null) continue;
            var rr = await UdpRoundTripAsync(socksPort, ip, 123, timeoutMs, 2, ct);
            if (rr.ok) regionResults.Add((label, rr.stable, rr.jitter, rr.loss));
        }

        // 1) STUN 组：通用可达性兑底（亚太目标全挂时至少能判断“UDP 到底通不通”）
        var stunTargets = new (string host, int port)[]
        {
            ("stun.l.google.com", 19302),
            ("stun.cloudflare.com", 3478),
            ("stun.nextcloud.com", 3478),
        };
        var stunResults = new List<(int stable, int jitter, int loss)>();
        // 已经有亚太数据时，STUN 只测 1 个就够（它只用来兑底）
        var stunBudget = regionResults.Count > 0 ? 1 : Math.Max(1, maxStunTargets);
        foreach (var (h, pt) in stunTargets.Take(stunBudget))
        {
            if (ct.IsCancellationRequested) break;
            // 先在本机解析成 IP 再发：SOCKS5 包里带域名（ATYP=3）时，
            // mihomo 会用它的 DNS（probeMode 下是 fake-ip + 远程解析，走代理），
            // 而节点普遍屏蔽 53 端口 —— 解析失败就直接发包无门，全部超时。
            var ip = await ResolveIpv4Async(h) ?? h;
            var r = await UdpRoundTripAsync(socksPort, ip, pt, timeoutMs, Math.Max(1, Math.Min(samples, 3)), ct);
            if (r.ok) stunResults.Add((r.stable, r.jitter, r.loss));
            if (stunBudget == 1 && stunResults.Count > 0) break;
        }

        // 2) DNS 辅助（不作为判死依据）
        var dnsSamples = maxStunTargets >= 3 ? 3 : 1;
        var dns = (stunResults.Count > 0 && !ct.IsCancellationRequested)
            ? await UdpRoundTripAsync(socksPort, "8.8.8.8", 53, timeoutMs, dnsSamples, ct)
            : (ok: false, stable: 0, jitter: 0, loss: 100, note: "");

        // 预算耗尽：宁可报超时，也不要拿残值当结果
        if (ct.IsCancellationRequested && stunResults.Count == 0 && regionResults.Count == 0)
            return new ProbeResult { Message = "已取消" };

        if (stunResults.Count == 0 && regionResults.Count == 0)
        {
            return new ProbeResult
            {
                Ok = false,
                DelayMs = 0,
                LossPercent = 100,
                Method = "UDP",
                Message = dns.ok
                    ? "仅放行 DNS(53)，游戏 UDP 端口不通（对局会进不去）"
                    : "UDP 完全不通（DNS / STUN / 亚太目标均无响应）"
            };
        }

        // 合并：亚太方向优先（贴近游戏），没亚太样本时退回 STUN
        var all = regionResults.Select(x => (label: x.label, x.stable, x.jitter, x.loss))
            .Concat(stunResults.Select((x, i) => (label: $"STUN{i + 1}", x.stable, x.jitter, x.loss)))
            .ToList();

        // 取最优方向作为主值：用户能自主选节点，关心的是“这个节点最好能到多少”
        var best = all.OrderBy(x => x.stable).First();
        var worstLoss = all.Max(x => x.loss);
        var bestJitter = best.jitter;

        var notes = new List<string>();
        if (bestJitter > 120) notes.Add($"抖动±{bestJitter}ms（不稳定，不适合对战）");
        if (worstLoss >= 50) notes.Add($"部分方向丢包 {worstLoss}%");
        if (regionResults.Count == 0) notes.Add("未取到亚太方向样本，仅供参考");

        // 方向明细：让用户一眼看出“哪个区能用”
        var detail = string.Join("｜", all.OrderBy(x => x.stable).Select(x => $"{x.label} {x.stable}ms"));

        var msg = $"UDP {best.stable}ms（最优 {best.label}）";
        if (notes.Count > 0) msg += " · " + string.Join("；", notes);
        if (all.Count > 1) msg += "  " + detail;

        return new ProbeResult
        {
            Ok = true,
            DelayMs = best.stable,
            JitterMs = bestJitter,
            LossPercent = worstLoss,
            Method = "UDP",
            Message = msg
        };
    }

    /// <summary>
    /// 通过 SOCKS5 UDP ASSOCIATE 向 host:port 连发 samples 个包，
    /// 返回中位延迟、抖动（极差）与丢包率。
    /// </summary>
    private static async Task<(bool ok, int stable, int jitter, int loss, string note)>
        UdpRoundTripAsync(int socksPort, string host, int port, int timeoutMs, int samples,
                          CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested) return (false, 0, 0, 100, "已取消");
        Socket? udp = null;
        Socket? control = null;
        try
        {
            var open = await OpenSocksUdpAsync(socksPort, timeoutMs);
            if (open.socket == null) return (false, 0, 0, 100, open.error);
            udp = open.socket;
            control = open.control;

            var rtts = new List<int>();
            int sent = 0;

            for (int i = 0; i < samples; i++)
            {
                var payload = port == 53 ? BuildDnsQuery("google.com", (ushort)(0x1000 + i))
                            : (port is 19302 or 3478) ? StunRequest()
                            : NtpRequest();
                var packet = BuildSocksUdpPacket(host, port, payload);
                sent++;

                // 每包单独计时：用整体 timeoutMs 会让后续包一开始就已超时
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(Math.Max(1000, timeoutMs / Math.Max(1, samples)));
                var sw = Stopwatch.StartNew();
                await udp.SendToAsync(packet, SocketFlags.None,
                    new IPEndPoint(open.relayIp, open.relayPort), cts.Token);

                var buf = new byte[512];
                var recvTask = udp.ReceiveAsync(buf, SocketFlags.None, cts.Token).AsTask();
                if (await Task.WhenAny(recvTask, Task.Delay(Timeout.Infinite, cts.Token)) != recvTask)
                {
                    // 首包超时不能直接判死：SOCKS5 UDP 中继刚建立时第一包丢失很常见，
                    // 继续试后面的包（旧实现在这里 return，导致可用节点被误判为不可用）
                    continue;
                }
                var got = await recvTask;
                sw.Stop();
                if (got < 10) continue;
                // 必须校验响应确实是我们发的那个请求的回应。
                // 旧实现只看“收到 ≥10 字节”，SOCKS 中继回的错误包也会被算成功（假阳性），
                // 结果是“UDP 显示可用、实际游戏连不上”。
                var reply = StripSocksUdpHeader(buf, got);
                if (!IsValidReply(port, payload, reply)) continue;
                rtts.Add((int)sw.ElapsedMilliseconds);
            }

            // 预算耗尽但已经采到部分包：这属于"没测完"，不能当有效结果
            if (ct.IsCancellationRequested) return (false, 0, 0, 100, "已取消");
            if (rtts.Count == 0) return (false, 0, 0, 100, "UDP 无响应");

            rtts.Sort();
            var median = rtts[rtts.Count / 2];
            var jitter = rtts[^1] - rtts[0];
            var loss = (int)Math.Round((sent - rtts.Count) * 100.0 / sent);
            return (true, median, jitter, loss, "");
        }
        catch (OperationCanceledException)
        {
            // 总预算到点：绝不能拿"只采到一两个包"的样本算延迟，
            // 那会显示一个看起来正常但实际是残值的数字（比显示超时更有害）
            return (false, 0, 0, 100, "已取消");
        }
        catch (Exception ex)
        {
            return (false, 0, 0, 100, $"UDP 检测失败: {ex.Message}");
        }
        finally
        {
            try { udp?.Dispose(); } catch { }
            try { control?.Dispose(); } catch { }
        }
    }

    /// <summary>封装 SOCKS5 UDP 请求头（支持域名与 IPv4 目标）</summary>
    private static byte[] BuildSocksUdpPacket(string host, int port, byte[] payload)
    {
        var pkt = new List<byte>();
        if (IPAddress.TryParse(host, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork)
        {
            pkt.AddRange(new byte[] { 0, 0, 0, 0x01 });
            pkt.AddRange(ip.GetAddressBytes());
        }
        else
        {
            var hb = Encoding.ASCII.GetBytes(host);
            pkt.AddRange(new byte[] { 0, 0, 0, 0x03, (byte)hb.Length });
            pkt.AddRange(hb);
        }
        pkt.Add((byte)(port >> 8));
        pkt.Add((byte)(port & 0xFF));
        pkt.AddRange(payload);
        return pkt.ToArray();
    }

    /// <summary>
    /// 剥掉 SOCKS5 UDP 响应头（RSV 2B + FRAG 1B + ATYP + ADDR + PORT），返回真正的载荷。
    /// 头部不合法时返回空数组，交给 IsValidReply 判失败。
    /// </summary>
    private static byte[] StripSocksUdpHeader(byte[] buf, int len)
    {
        if (len < 10 || buf[0] != 0 || buf[1] != 0) return Array.Empty<byte>();
        int off = 3;
        int atyp = buf[off++];
        if (atyp == 0x01) off += 4;
        else if (atyp == 0x04) off += 16;
        else if (atyp == 0x03)
        {
            if (off >= len) return Array.Empty<byte>();
            off += 1 + buf[off];
        }
        else return Array.Empty<byte>();
        off += 2;                                  // PORT
        if (off > len) return Array.Empty<byte>();
        return buf[off..len];
    }

    /// <summary>
    /// 校验响应确实是本次请求的回应（防止把中继/中间设备回的错误包当成 UDP 可用）。
    /// STUN 比对 transaction ID，DNS 比对 query ID + QR 位，NTP 比对 Mode。
    /// </summary>
    private static bool IsValidReply(int port, byte[] request, byte[] reply)
    {
        if (port is 19302 or 3478)
            return reply.Length >= 20 && reply[0] == 0x01 && reply[1] == 0x01
                   && reply.AsSpan(8, 12).SequenceEqual(request.AsSpan(8, 12));
        if (port == 53)
            return reply.Length >= 12 && reply[0] == request[0] && reply[1] == request[1]
                   && (reply[2] & 0x80) != 0;
        if (port == 123)
            return reply.Length >= 48 && (reply[0] & 0x07) is 4 or 5;
        return reply.Length > 0;
    }

    /// <summary>
    /// 游戏方向参考目标（UDP 123 端口）。
    ///
    /// 为什么需要这组：游戏服务器集中在亚太，而 cloudflare / google 的 anycast
    /// 从很多节点出口会绕到很远的地方 —— 实测同一节点到 cloudflare STUN 188ms、
    /// 到韩国 NTP 只有 53ms、到日本 NTP 却 297ms 且丢包 80%。
    /// 只看 STUN 会严重误判“这个节点能不能打游戏”。
    ///
    /// 用 123 而不是 53：很多节点屏蔽 53 端口的 UDP 转发（防 DNS 滥用）。
    /// </summary>
    private static readonly (string host, string label)[] GameRegionTargets =
    {
        ("kr.pool.ntp.org", "韩国"),
        ("jp.pool.ntp.org", "日本"),
        ("sg.pool.ntp.org", "新加坡"),
        ("hk.pool.ntp.org", "香港"),
    };

    /// <summary>
    /// 解析域名的 IPv4（失败返回 null；SOCKS5 UDP 包里直接带 IP 更可控）。
    /// 必须带超时 + 缓存：本机 DNS 解析 pool.ntp.org 这类域名可能要好几秒，
    /// 不控制会把整个 UDP 测速的预算吃光（实测直接导致所有目标都超时）。
    /// </summary>
    private static readonly Dictionary<string, string?> _ipCache = new();

    private static async Task<string?> ResolveIpv4Async(string host)
    {
        lock (_ipCache) if (_ipCache.TryGetValue(host, out var cached)) return cached;

        string? result = null;
        try
        {
            var task = Dns.GetHostAddressesAsync(host);
            if (await Task.WhenAny(task, Task.Delay(1500)) == task)
            {
                var addrs = await task;
                result = addrs.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)?.ToString();
            }
        }
        catch { /* 解析失败就当这个方向不存在 */ }

        lock (_ipCache) _ipCache[host] = result;
        return result;
    }

    /// <summary>NTP 请求包（48 字节，LI=0/VN=3/Mode=3）</summary>
    private static byte[] NtpRequest()
    {
        var b = new byte[48];
        b[0] = 0x1B;
        return b;
    }

    /// <summary>STUN Binding Request（20 字节，用于验证第三方非标准 UDP 端口）</summary>
    private static byte[] StunRequest()
    {
        var b = new byte[20];
        b[1] = 0x01;                            // Binding Request
        b[4] = 0x21; b[5] = 0x12; b[6] = 0xA4; b[7] = 0x42; // magic cookie
        for (int i = 8; i < 20; i++) b[i] = (byte)Random.Shared.Next(256); // transaction id
        return b;
    }

    // ===================== 单点探测（游戏服务器） =====================

    /// <summary>
    /// 节点连接性 + 延迟：通过 SOCKS5 代理 TCP 连接目标，测握手耗时。
    /// </summary>
    public static async Task<ProbeResult> TestTcpDelay(int socksPort, string host, int port, int timeoutMs = 4000)
    {
        try
        {
            using var tcp = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            using var cts = new CancellationTokenSource(timeoutMs);
            var sw = Stopwatch.StartNew();

            await tcp.ConnectAsync(IPAddress.Loopback, socksPort, cts.Token);
            await tcp.SendAsync(new byte[] { 0x05, 0x01, 0x00 }, SocketFlags.None, cts.Token);
            var greeting = new byte[2];
            var gn = await tcp.ReceiveAsync(greeting, SocketFlags.None, cts.Token);
            if (gn < 2 || greeting[1] != 0x00) return new ProbeResult { Message = "SOCKS5 认证失败" };

            byte[] req;
            if (IPAddress.TryParse(host, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork)
            {
                var l = new List<byte> { 0x05, 0x01, 0x00, 0x01 };
                l.AddRange(ip.GetAddressBytes());
                l.Add((byte)(port >> 8)); l.Add((byte)(port & 0xFF));
                req = l.ToArray();
            }
            else
            {
                var hostBytes = Encoding.ASCII.GetBytes(host);
                var l = new List<byte> { 0x05, 0x01, 0x00, 0x03, (byte)hostBytes.Length };
                l.AddRange(hostBytes);
                l.Add((byte)(port >> 8)); l.Add((byte)(port & 0xFF));
                req = l.ToArray();
            }
            await tcp.SendAsync(req, SocketFlags.None, cts.Token);

            var reply = new byte[10];
            var n = await tcp.ReceiveAsync(reply, SocketFlags.None, cts.Token);
            if (n < 2 || reply[1] != 0x00)
                return new ProbeResult { Message = $"连接 {host}:{port} 失败（SOCKS5 状态 {reply[1]}）" };

            // 重要：mihomo 的 SOCKS5 会先回"成功"再异步建连，直接计时会得到 1ms 的假数据。
            // 这里发一个字节并等远端响应（数据或 RST），才是真实往返延迟。
            sw.Restart();
            await tcp.SendAsync(new byte[] { 0x00 }, SocketFlags.None, cts.Token);
            var buf = new byte[1];
            try
            {
                var recvTask = tcp.ReceiveAsync(buf, SocketFlags.None, cts.Token).AsTask();
                var finished = await Task.WhenAny(recvTask, Task.Delay(timeoutMs, cts.Token));
                sw.Stop();
                if (finished != recvTask)
                    return new ProbeResult { Message = $"{host}:{port} 无响应（超时）" };

                var got = await recvTask;
                return new ProbeResult
                {
                    Ok = true,
                    DelayMs = (int)sw.ElapsedMilliseconds,
                    Method = "TCP",
                    Message = $"{host}:{port} 可达（{got} 字节响应）"
                };
            }
            catch (SocketException)
            {
                // 远端 RST 也算一次完整往返
                sw.Stop();
                return new ProbeResult
                {
                    Ok = true,
                    DelayMs = (int)sw.ElapsedMilliseconds,
                    Method = "TCP",
                    Message = $"{host}:{port} 可达（RST）"
                };
            }
        }
        catch (Exception ex)
        {
            return new ProbeResult { Message = $"连接失败: {ex.Message}" };
        }
    }

    /// <summary>构造标准 DNS A 查询包</summary>
    private static byte[] BuildDnsQuery(string domain, ushort id = 0x1234)
    {
        var q = new List<byte>
        {
            (byte)(id >> 8), (byte)(id & 0xFF),  // ID（每次不同，避免命中缓存）
            0x01, 0x00,  // flags: recursion desired
            0x00, 0x01,  // QDCOUNT=1
            0x00, 0x00, 0x00, 0x00, 0x00, 0x00  // AN/NS/AR
        };
        foreach (var label in domain.Split('.'))
        {
            q.Add((byte)label.Length);
            q.AddRange(Encoding.ASCII.GetBytes(label));
        }
        q.Add(0x00);              // QDCOUNT 结束
        q.Add(0x00); q.Add(0x01); // QTYPE=A
        q.Add(0x00); q.Add(0x01); // QCLASS=IN
        return q.ToArray();
    }
}
