using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace GameAccelerator;

/// <summary>一条连接记录（可能仍在活动中，也可能已断开）</summary>
public class ConnectionRecord
{
    public string Id { get; set; } = "";
    /// <summary>进程名（mihomo metadata.process，可能是裸进程名或带路径）</summary>
    public string Process { get; set; } = "";
    public string ProcessPath { get; set; } = "";
    /// <summary>域名（fake-ip 模式下 mihomo 会回填 host；纯 IP 连接为空）</summary>
    public string Host { get; set; } = "";
    public string DestinationIp { get; set; } = "";
    public int DestinationPort { get; set; }
    /// <summary>tcp / udp</summary>
    public string Network { get; set; } = "";
    /// <summary>命中的规则类型（Match / GeoIP / RuleSet / ProcessName ...）</summary>
    public string Rule { get; set; } = "";
    public string RulePayload { get; set; } = "";
    /// <summary>完整代理链路文本（如 "🎯 加速节点 → 香港 01"）</summary>
    public string Chains { get; set; } = "";
    /// <summary>链路最后一段：DIRECT / REJECT / 节点名</summary>
    public string Exit { get; set; } = "";
    /// <summary>是否走了代理节点（非直连、非拦截）</summary>
    public bool IsProxy { get; set; }
    public bool IsRejected { get; set; }
    public long Upload { get; set; }
    public long Download { get; set; }
    public DateTime StartTime { get; set; }
    public DateTime LastSeen { get; set; }
    public DateTime? EndTime { get; set; }
    public bool IsActive { get; set; }

    [JsonIgnore]
    public string Target
    {
        get
        {
            if (!string.IsNullOrEmpty(Host))
                return DestinationPort > 0 ? $"{Host}:{DestinationPort}" : Host;
            return DestinationPort > 0 ? $"{DestinationIp}:{DestinationPort}" : DestinationIp;
        }
    }

    [JsonIgnore]
    public string RuleText => string.IsNullOrEmpty(RulePayload) ? Rule : $"{Rule}:{RulePayload}";

    public ConnectionRecord Clone() => (ConnectionRecord)MemberwiseClone();
}

/// <summary>
/// 连接监控：定时拉取 mihomo 的 /connections，记录所有经 TUN/代理的连接，
/// 连接消失后标记为“已断开”并保留在历史里，方便回头确认某个网页/程序是否走过代理。
/// </summary>
public class ConnectionMonitor
{
    /// <summary>最多保留多少条历史（活动 + 已断开）</summary>
    public const int MaxHistory = 800;

    private readonly string _historyPath;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(4) };
    private readonly Dictionary<string, ConnectionRecord> _records = new(StringComparer.Ordinal);
    private readonly object _lock = new();
    private bool _dirty;

    /// <summary>最近一次拉取是否失败及失败原因（成功时为 null）</summary>
    public string? LastError { get; private set; }
    public DateTime LastPollTime { get; private set; }
    public bool Dirty { get { lock (_lock) return _dirty; } }

    public ConnectionMonitor()
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "GameAccelerator");
        Directory.CreateDirectory(dir);
        _historyPath = Path.Combine(dir, "connection-history.json");
        LoadHistory();
    }

    /// <summary>从本机 mihomo API 拉一次当前连接，并并入历史</summary>
    public async Task PollAsync(int apiPort)
    {
        try
        {
            var json = await _http.GetStringAsync($"http://127.0.0.1:{apiPort}/connections")
                                  .ConfigureAwait(false);
            ApplySnapshot(json);
            LastError = null;
            LastPollTime = DateTime.Now;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
        }
    }

    private void ApplySnapshot(string json)
    {
        var now = DateTime.Now;
        var parsed = new List<ConnectionRecord>();

        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.TryGetProperty("connections", out var arr) &&
            arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var c in arr.EnumerateArray())
            {
                var r = new ConnectionRecord();
                if (c.TryGetProperty("id", out var idv) && idv.ValueKind == JsonValueKind.String)
                    r.Id = idv.GetString() ?? "";
                if (string.IsNullOrEmpty(r.Id)) r.Id = Guid.NewGuid().ToString();

                if (c.TryGetProperty("metadata", out var m) && m.ValueKind == JsonValueKind.Object)
                {
                    r.Network = GetStr(m, "network").ToLowerInvariant();
                    r.Host = GetStr(m, "host");
                    if (r.Host.Length == 0) r.Host = GetStr(m, "sniffHost");
                    r.DestinationIp = GetStr(m, "destinationIP");
                    r.DestinationPort = GetInt(m, "destinationPort");
                    r.Process = GetStr(m, "process");
                    r.ProcessPath = GetStr(m, "processPath");
                }

                r.Upload = c.TryGetProperty("upload", out var uv) ? GetLong(uv) : 0;
                r.Download = c.TryGetProperty("download", out var dv) ? GetLong(dv) : 0;
                r.Rule = GetStr(c, "rule");
                r.RulePayload = GetStr(c, "rulePayload");

                var chains = new List<string>();
                if (c.TryGetProperty("chains", out var ch) && ch.ValueKind == JsonValueKind.Array)
                {
                    foreach (var x in ch.EnumerateArray())
                    {
                        if (x.ValueKind != JsonValueKind.String) continue;
                        var s = x.GetString();
                        if (!string.IsNullOrEmpty(s)) chains.Add(s);
                    }
                }
                r.Chains = string.Join(" → ", chains);
                r.Exit = chains.Count > 0 ? chains[^1] : "";
                r.IsRejected =
                    string.Equals(r.Exit, "REJECT", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(r.Exit, "REJECT-DROP", StringComparison.OrdinalIgnoreCase);
                r.IsProxy = !r.IsRejected && !string.IsNullOrEmpty(r.Exit) &&
                            !string.Equals(r.Exit, "DIRECT", StringComparison.OrdinalIgnoreCase);

                if (c.TryGetProperty("start", out var st) && st.ValueKind == JsonValueKind.String &&
                    DateTime.TryParse(st.GetString(), out var dt))
                    r.StartTime = dt;
                if (r.StartTime == default) r.StartTime = now;

                parsed.Add(r);
            }
        }

        lock (_lock)
        {
            var seenIds = new HashSet<string>(parsed.Select(p => p.Id), StringComparer.Ordinal);

            // 上一轮还在、这一轮消失的连接 → 标记为已断开（保留历史）
            foreach (var kv in _records)
            {
                if (!kv.Value.IsActive || seenIds.Contains(kv.Key)) continue;
                kv.Value.IsActive = false;
                kv.Value.EndTime = now;
                _dirty = true;
            }

            foreach (var r in parsed)
            {
                if (_records.TryGetValue(r.Id, out var old))
                {
                    old.Upload = r.Upload;
                    old.Download = r.Download;
                    old.IsActive = true;
                    old.EndTime = null;
                    old.LastSeen = now;
                    if (!string.IsNullOrEmpty(r.Host)) old.Host = r.Host;
                    if (!string.IsNullOrEmpty(r.Chains)) old.Chains = r.Chains;
                    old.Exit = r.Exit;
                    old.IsProxy = r.IsProxy;
                    old.IsRejected = r.IsRejected;
                    old.Rule = r.Rule;
                    old.RulePayload = r.RulePayload;
                    if (string.IsNullOrEmpty(old.Process)) old.Process = r.Process;
                    if (string.IsNullOrEmpty(old.ProcessPath)) old.ProcessPath = r.ProcessPath;
                    if (old.StartTime == default) old.StartTime = r.StartTime;
                }
                else
                {
                    r.IsActive = true;
                    r.LastSeen = now;
                    _records[r.Id] = r;
                    _dirty = true;
                }
            }

            TrimLocked();
        }
    }

    /// <summary>内核停止后调用：所有活动连接都视为已断开（保留记录）</summary>
    public void MarkAllInactive()
    {
        lock (_lock)
        {
            foreach (var r in _records.Values)
            {
                if (!r.IsActive) continue;
                r.IsActive = false;
                r.EndTime = DateTime.Now;
                _dirty = true;
            }
        }
    }

    /// <summary>只清空“已断开”的历史，活动中的连接保留</summary>
    public void ClearInactive()
    {
        lock (_lock)
        {
            foreach (var id in _records.Where(kv => !kv.Value.IsActive).Select(kv => kv.Key).ToList())
                _records.Remove(id);
            _dirty = true;
        }
    }

    private void TrimLocked()
    {
        var overflow = _records.Count - MaxHistory;
        if (overflow <= 0) return;
        var victims = _records.Values
            .Where(x => !x.IsActive)
            .OrderBy(x => x.LastSeen)
            .Take(overflow)
            .Select(x => x.Id)
            .ToList();
        foreach (var id in victims) _records.Remove(id);
    }

    /// <summary>取一份记录快照（复制，UI 线程可安全遍历）</summary>
    public List<ConnectionRecord> GetSnapshot()
    {
        lock (_lock) return _records.Values.Select(r => r.Clone()).ToList();
    }

    /// <summary>把历史写入本地 JSON（force=true 时即使没有变更也写）</summary>
    public void SaveHistory(bool force = false)
    {
        List<ConnectionRecord>? list;
        lock (_lock)
        {
            if (!_dirty && !force) return;
            list = _records.Values
                .OrderByDescending(r => r.LastSeen)
                .Take(MaxHistory)
                .Select(r => r.Clone())
                .ToList();
            _dirty = false;
        }
        try
        {
            File.WriteAllText(_historyPath,
                JsonSerializer.Serialize(list, new JsonSerializerOptions { WriteIndented = false }));
        }
        catch { /* 历史保存失败不影响加速功能 */ }
    }

    private void LoadHistory()
    {
        try
        {
            if (!File.Exists(_historyPath)) return;
            var list = JsonSerializer.Deserialize<List<ConnectionRecord>>(File.ReadAllText(_historyPath));
            if (list == null) return;
            var now = DateTime.Now;
            lock (_lock)
            {
                foreach (var r in list)
                {
                    if (r == null) continue;
                    if (string.IsNullOrEmpty(r.Id)) r.Id = Guid.NewGuid().ToString();
                    // 上次退出的活动连接不可能还在 → 统一按已断开显示
                    if (r.IsActive) { r.IsActive = false; r.EndTime ??= now; }
                    if (r.LastSeen == default) r.LastSeen = r.EndTime ?? r.StartTime;
                    _records[r.Id] = r;
                }
                TrimLocked();
            }
        }
        catch { /* 历史文件损坏就忽略，重新积累 */ }
    }

    // ---- JSON 兼容工具：mihomo 的端口/流量字段可能是数字也可能是字符串 ----

    private static string GetStr(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var v)) return "";
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString() ?? "",
            JsonValueKind.Number => v.ToString(),
            _ => ""
        };
    }

    private static int GetInt(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var v)) return 0;
        return v.ValueKind switch
        {
            JsonValueKind.Number => v.TryGetInt32(out var n) ? n : 0,
            JsonValueKind.String => int.TryParse(v.GetString(), out var m) ? m : 0,
            _ => 0
        };
    }

    private static long GetLong(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.Number => v.TryGetInt64(out var n) ? n : 0,
        JsonValueKind.String => long.TryParse(v.GetString(), out var m) ? m : 0,
        _ => 0
    };
}
