using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;

namespace PhoneBox.Agent;

/// <summary>
/// 轮询飞牛 fnOS 服务器：通过本机 OpenSSH 和“关闭飞牛”工具已有的免密密钥读取 CPU、内存、网络、
/// 存储容量、温度与开机时间，结果放进 /api/state 的 feiniu 字段。采集在后台串行执行，不阻塞状态接口。
/// </summary>
public sealed class FeiniuMonitor(ConfigStore config, ILogger<FeiniuMonitor> log) : BackgroundService
{
    private sealed class FeiniuException(string kind, string? detail = null) : Exception(detail ?? kind)
    {
        public string Kind { get; } = kind;
    }

    private sealed record TempRow(string Key, string Name, double C);
    private sealed record DiskRow(string Name, string Model, long Size, bool Hdd, double? Temp);
    private sealed record VolumeRow(string Mount, string Label, string Fs, long Total, long Used, long Available, double Pct);
    private sealed record DockerRow(string Name, long Code, string State, string Status, string Image, string Ports, string Network, string[] HostPorts);
    private sealed record DockerActionInfo(long Code, string Action, bool Ok, string Message, long At);

    private sealed class CpuSample(long total, long idle)
    {
        public long Total { get; } = total;
        public long Idle { get; } = idle;
    }

    private volatile object _snapshot = DisabledSnapshot(null);
    private volatile DockerActionInfo? _lastDockerAction;
    private readonly SemaphoreSlim _pollGate = new(1, 1);
    private readonly SemaphoreSlim _dockerActionGate = new(1, 1);
    private string? _signature;
    private CpuSample? _prevCpu;
    private Dictionary<string, (long Rx, long Tx)> _prevNet = new(StringComparer.Ordinal);
    private long _prevNetAtMs;
    private string? _lastLoggedError;

    /// <summary>供 /api/state 读取的最近一次快照；字段名已经固定为小写驼峰，不含密钥或脚本路径。</summary>
    public object Snapshot() => _snapshot;

    /// <summary>手机点击后立即返回，实际 SSH 操作在后台串行执行，结果通过下一次 state 快照的 docker.lastAction 回传。</summary>
    public void QueueDockerAction(long value)
    {
        _ = Task.Run(async () =>
        {
            if (!await _dockerActionGate.WaitAsync(0))
            {
                var code = value > 0 ? value / 10 : 0;
                var digit = value > 0 ? (int)(value % 10) : 0;
                if (code > 0 && digit is 1 or 2)
                    _lastDockerAction = new DockerActionInfo(code, digit == 1 ? "start" : "stop", false,
                        "上一个容器操作还在进行中", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                return;
            }
            try
            {
                await DockerActionAsync(value, CancellationToken.None);
            }
            catch (Exception ex)
            {
                log.LogInformation("Feiniu docker action: {Error}", ex is FeiniuException fe ? fe.Kind : ex.GetType().Name);
            }
            finally
            {
                _dockerActionGate.Release();
            }
        });
    }

    /// <summary>
    /// 执行手机端 Docker 卡片的启动/停止操作。value = 容器码 * 10 + 动作（1=启动，2=停止）；
    /// 动作由 /api/run/feiniu-shutdown?value=... 转入，不启动本机 PowerShell；容器名只从当前
    /// 容器列表中按码反查并校验字符集，避免旧列表或伪造参数操作到别的容器。
    /// </summary>
    public async Task<(bool Ok, string Message)> DockerActionAsync(long value, CancellationToken ct)
    {
        var code = value > 0 ? value / 10 : 0;
        var digit = value > 0 ? (int)(value % 10) : 0;
        if (code <= 0 || digit is not (1 or 2)) return (false, "无效的容器操作");
        var start = digit == 1;
        var action = start ? "start" : "stop";

        (bool Ok, string Message) Remember(bool ok, string message)
        {
            _lastDockerAction = new DockerActionInfo(code, action, ok, message,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            return (ok, message);
        }

        var cfg = config.Get().Feiniu;
        if (cfg is null || !cfg.Enabled || string.IsNullOrWhiteSpace(cfg.Host))
            return Remember(false, "飞牛监控未启用");
        var key = ResolveKey(cfg);
        if (key is null) return Remember(false, "未找到 SSH 密钥");

        var (listCode, listOut, listErr) = await RunSshCommandAsync(cfg, key,
            "docker ps -a --format '{{.Names}}' 2>/dev/null", ct, 16);
        if (listCode != 0)
        {
            log.LogInformation("Feiniu docker list failed: exit {Code}", listCode);
            return Remember(false, "无法读取容器列表，请检查飞牛连接");
        }
        var name = listOut.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault(n => DockerCode(n) == code);
        if (name is null)
        {
            var missing = Remember(false, "容器不存在或列表已变化，请稍后重试");
            await RefreshAfterActionAsync(cfg);
            return missing;
        }
        if (!System.Text.RegularExpressions.Regex.IsMatch(name, @"^[A-Za-z0-9][A-Za-z0-9_.-]{0,127}$"))
        {
            var bad = Remember(false, "容器名称包含不支持的字符");
            await RefreshAfterActionAsync(cfg);
            return bad;
        }

        var command = start ? $"docker start '{name}'" : $"docker stop -t 10 '{name}'";
        var (actCode, actOut, actErr) = await RunSshCommandAsync(cfg, key, command, ct, 30);
        if (actCode != 0)
        {
            var detail = (actErr + "\n" + actOut).Trim();
            if (detail.Length > 300) detail = detail[^300..];
            log.LogInformation("Feiniu docker {Action} {Name} failed: exit {Code}: {Detail}", action, name, actCode, detail);
            var message = (start ? "启动失败" : "停止失败") + FirstDockerError(detail);
            var failed = Remember(false, message);
            await RefreshAfterActionAsync(cfg);
            return failed;
        }

        log.LogInformation("Feiniu docker {Action} {Name} ok", action, name);
        var ok = Remember(true, (start ? "已启动 " : "已停止 ") + name);
        await RefreshAfterActionAsync(cfg);
        return ok;
    }

    private static string FirstDockerError(string detail)
    {
        var line = detail.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault(x => x.Length > 0);
        if (string.IsNullOrEmpty(line)) return "";
        if (line.Length > 48) line = line[..48] + "…";
        return "：" + line;
    }

    private async Task RefreshAfterActionAsync(FeiniuConfig cfg)
    {
        try
        {
            _snapshot = await PollGuardedAsync(cfg, CancellationToken.None);
        }
        catch (Exception ex)
        {
            log.LogInformation("Feiniu docker refresh: {Kind}", ex is FeiniuException fe ? fe.Kind : "error");
        }
    }

    private async Task<object> PollGuardedAsync(FeiniuConfig cfg, CancellationToken ct)
    {
        await _pollGate.WaitAsync(ct);
        try { return await PollAsync(cfg, ct); }
        finally { _pollGate.Release(); }
    }

    private static object DisabledSnapshot(FeiniuConfig? cfg) => new
    {
        enabled = cfg?.Enabled == true,
        configured = false,
        ok = false,
        error = (string?)null,
        name = cfg?.Name ?? "飞牛服务器",
        at = 0L,
    };

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var cfg = config.Get().Feiniu;
            if (cfg is null || !cfg.Enabled || string.IsNullOrWhiteSpace(cfg.Host))
            {
                _signature = null;
                _snapshot = DisabledSnapshot(cfg);
                try { await Task.Delay(2000, ct); } catch (OperationCanceledException) { break; }
                continue;
            }

            var sig = $"{cfg.Host}|{cfg.Port}|{cfg.User}|{cfg.KeyFile}|{cfg.KeyDir}";
            if (!string.Equals(sig, _signature, StringComparison.Ordinal))
            {
                _signature = sig;
                _prevCpu = null;
                _prevNet = new(StringComparer.Ordinal);
                _prevNetAtMs = 0;
            }

            var sw = Stopwatch.StartNew();
            try
            {
                _snapshot = await PollGuardedAsync(cfg, ct);
                _lastLoggedError = null;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                var kind = ex is FeiniuException fe ? fe.Kind : "error";
                if (!string.Equals(_lastLoggedError, kind, StringComparison.Ordinal))
                {
                    _lastLoggedError = kind;
                    if (kind is "key_missing" or "parse_failed")
                        log.LogWarning("Feiniu: {Kind} {Detail}", kind, ex.Message);
                    else
                        log.LogInformation("Feiniu: {Kind}", kind);
                }
                _snapshot = new
                {
                    enabled = true,
                    configured = true,
                    ok = false,
                    error = kind,
                    name = cfg.Name ?? "飞牛服务器",
                    at = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                };
            }

            var wait = TimeSpan.FromSeconds(Math.Clamp(cfg.PollSeconds, 2, 60)) - sw.Elapsed;
            if (wait > TimeSpan.Zero)
            {
                try { await Task.Delay(wait, ct); } catch (OperationCanceledException) { break; }
            }
        }
    }

    private async Task<object> PollAsync(FeiniuConfig cfg, CancellationToken ct)
    {
        var key = ResolveKey(cfg) ?? throw new FeiniuException("key_missing");
        var (code, stdout, stderr) = await RunSshAsync(cfg, key, ct);
        if (code != 0)
        {
            var detail = (stderr + "\n" + stdout).Trim();
            detail = detail.Length > 400 ? detail[^400..] : detail;
            var kind = detail.Contains("Permission denied", StringComparison.OrdinalIgnoreCase)
                || detail.Contains("Host key verification failed", StringComparison.OrdinalIgnoreCase)
                ? "auth_failed"
                : detail.Contains("Connection refused", StringComparison.OrdinalIgnoreCase)
                  || detail.Contains("No route to host", StringComparison.OrdinalIgnoreCase)
                  || detail.Contains("timed out", StringComparison.OrdinalIgnoreCase)
                  || detail.Contains("Could not resolve", StringComparison.OrdinalIgnoreCase)
                    ? "unreachable"
                    : "ssh_failed";
            throw new FeiniuException(kind, $"ssh exit {code}: {detail}");
        }

        var sections = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        List<string>? current = null;
        foreach (var raw in stdout.Replace("\r", "").Split('\n'))
        {
            var line = raw.TrimEnd();
            if (line.StartsWith("@@", StringComparison.Ordinal))
            {
                current = new List<string>();
                sections[line[2..].Trim()] = current;
                continue;
            }
            if (current is not null && line.Length > 0) current.Add(line);
        }

        List<string> Sec(string name) => sections.GetValueOrDefault(name) ?? new List<string>();

        // ---- CPU 使用率（两次采样之间的差值） ----
        double? cpuPct = null;
        var stat = Sec("STAT").FirstOrDefault();
        if (stat is not null && stat.StartsWith("cpu", StringComparison.Ordinal))
        {
            var nums = stat.Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1)
                .Select(x => long.TryParse(x, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : (long?)null)
                .Where(v => v is not null).Select(v => v!.Value).Take(8).ToArray();
            if (nums.Length >= 4)
            {
                var total = nums.Sum();
                var idle = nums[3] + (nums.Length > 4 ? nums[4] : 0);
                if (_prevCpu is { } prev && total > prev.Total)
                {
                    var dt = total - prev.Total;
                    var di = Math.Clamp(idle - prev.Idle, 0, dt);
                    cpuPct = Math.Round(Math.Clamp(100.0 * (dt - di) / dt, 0, 100), 1);
                }
                _prevCpu = new CpuSample(total, idle);
            }
        }

        string cpuModel = "";
        int cores = 0;
        var cpuLines = Sec("CPU");
        if (cpuLines.Count > 0) cpuModel = cpuLines[0].Trim();
        if (cpuLines.Count > 1 && int.TryParse(cpuLines[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n > 0)
            cores = n;

        double load1 = 0;
        var loadLine = Sec("LOAD").FirstOrDefault();
        if (loadLine is not null)
        {
            var p = loadLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (p.Length > 0) double.TryParse(p[0], NumberStyles.Float, CultureInfo.InvariantCulture, out load1);
        }

        // ---- 内存 ----
        long memTotalKb = 0, memAvailKb = 0;
        foreach (var line in Sec("MEM"))
        {
            var parts = line.Split(':', 2);
            if (parts.Length != 2) continue;
            var v = parts[1].Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (!long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var kb)) continue;
            if (parts[0].Trim() == "MemTotal") memTotalKb = kb;
            else if (parts[0].Trim() == "MemAvailable") memAvailKb = kb;
        }
        var memTotal = memTotalKb * 1024L;
        var memAvail = Math.Clamp(memAvailKb, 0, Math.Max(0, memTotalKb)) * 1024L;
        var memUsed = Math.Max(0, memTotal - memAvail);
        var memPct = memTotal > 0 ? Math.Round(100.0 * memUsed / memTotal, 1) : 0;

        // ---- 网络：物理网卡收发字节差值 ----
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var counters = new Dictionary<string, (long Rx, long Tx)>(StringComparer.Ordinal);
        foreach (var line in Sec("NET"))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            var name = line[..colon].Trim();
            if (!PhysicalNet(name)) continue;
            var fields = line[(colon + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 9) continue;
            if (!long.TryParse(fields[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var rx)) continue;
            if (!long.TryParse(fields[8], NumberStyles.Integer, CultureInfo.InvariantCulture, out var tx)) continue;
            counters[name] = (rx, tx);
        }
        double? rxBps = null, txBps = null;
        long rxTotal = counters.Values.Sum(v => v.Rx), txTotal = counters.Values.Sum(v => v.Tx);
        if (counters.Count > 0 && _prevNet.Count > 0 && _prevNetAtMs > 0 && nowMs > _prevNetAtMs)
        {
            var elapsed = (nowMs - _prevNetAtMs) / 1000.0;
            if (elapsed >= 0.2)
            {
                long drx = 0, dtx = 0;
                foreach (var (name, cur) in counters)
                    if (_prevNet.TryGetValue(name, out var old))
                    {
                        drx += Math.Max(0, cur.Rx - old.Rx);
                        dtx += Math.Max(0, cur.Tx - old.Tx);
                    }
                rxBps = Math.Round(drx / elapsed);
                txBps = Math.Round(dtx / elapsed);
            }
        }
        if (counters.Count > 0)
        {
            _prevNet = counters;
            _prevNetAtMs = nowMs;
        }
        var netIfaces = string.Join(",", counters.Keys.OrderBy(x => x, StringComparer.Ordinal));

        // ---- 运行时间 ----
        double uptimeSec = 0;
        long unixSec = 0;
        var upLines = Sec("UPTIME");
        if (upLines.Count > 0)
            double.TryParse(upLines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(),
                NumberStyles.Float, CultureInfo.InvariantCulture, out uptimeSec);
        if (upLines.Count > 1)
            long.TryParse(upLines[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out unixSec);

        // ---- 温度：hwmon（coretemp / acpitz / i915），并用 thermal_zone 兜底 ----
        double? cpuPkg = null, coreMax = null, board = null, igpu = null;
        foreach (var line in Sec("HWMON"))
        {
            var p = line.Split('|');
            if (p.Length < 5 || p[0] != "T") continue;
            if (!double.TryParse(p[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var millis)) continue;
            var c = millis / 1000.0;
            if (c is < -40 or > 150) continue;
            var chip = p[1].Trim();
            var label = p[4].Trim();
            if (chip == "coretemp")
            {
                if (label.Contains("Package", StringComparison.OrdinalIgnoreCase))
                    cpuPkg = cpuPkg is null ? c : Math.Max(cpuPkg.Value, c);
                else if (label.StartsWith("Core", StringComparison.OrdinalIgnoreCase))
                    coreMax = coreMax is null ? c : Math.Max(coreMax.Value, c);
            }
            else if (chip == "acpitz")
            {
                board = board is null ? c : Math.Max(board.Value, c);
            }
            else if (chip == "i915")
            {
                igpu = c;
            }
        }
        foreach (var line in Sec("THERMAL"))
        {
            var p = line.Split('|');
            if (p.Length < 3 || p[0] != "Z") continue;
            if (!double.TryParse(p[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var millis)) continue;
            var c = millis / 1000.0;
            if (c is < -40 or > 150) continue;
            var type = p[1].Trim().ToLowerInvariant();
            if (cpuPkg is null && (type.Contains("x86_pkg_temp") || type.Contains("cpu"))) cpuPkg = c;
            if (board is null && type.Contains("acpitz")) board = c;
        }
        if (cpuPkg is null && coreMax is not null) cpuPkg = coreMax;

        var tempRows = new List<TempRow>();
        if (cpuPkg is not null) tempRows.Add(new("cpu", "CPU 封装", Math.Round(cpuPkg.Value, 1)));
        if (coreMax is not null) tempRows.Add(new("core", "CPU 核心最高", Math.Round(coreMax.Value, 1)));
        if (board is not null) tempRows.Add(new("board", "主板", Math.Round(board.Value, 1)));
        if (igpu is not null) tempRows.Add(new("igpu", "核显", Math.Round(igpu.Value, 1)));

        // ---- 物理硬盘 + SMART 温度 ----
        var disks = new Dictionary<string, DiskRow>(StringComparer.Ordinal);
        foreach (var line in Sec("DISKS"))
        {
            var p = line.Split('|');
            if (p.Length >= 5 && p[0] == "D")
            {
                var name = p[1].Trim();
                var size = long.TryParse(p[3].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var s) ? s : 0;
                var model = string.IsNullOrWhiteSpace(p[2]) ? name : p[2].Trim();
                disks[name] = new DiskRow(name, model, size, p[4].Trim() == "1", null);
            }
            else if (p.Length >= 3 && p[0] == "DT")
            {
                var name = p[1].Trim();
                if (disks.TryGetValue(name, out var d)
                    && double.TryParse(p[2].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var t)
                    && t is >= 0 and <= 120)
                    disks[name] = d with { Temp = Math.Round(t, 1) };
            }
        }

        // ---- 存储卷容量（仅 ext4 / btrfs / xfs，排除 trimafs、overlay、fuse） ----
        var volumes = new List<VolumeRow>();
        foreach (var line in Sec("DF"))
        {
            var p = line.Split('|');
            if (p.Length < 6 || p[0] != "F") continue;
            var fs = p[1].Trim();
            var mount = p[5].Trim();
            if (mount != "/" && !mount.StartsWith("/vol", StringComparison.Ordinal)) continue;
            if (!long.TryParse(p[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var total)) continue;
            if (!long.TryParse(p[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var used)) continue;
            if (!long.TryParse(p[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out var avail)) continue;
            if (total <= 0) continue;
            var pct = Math.Round(100.0 * used / total, 1);
            var label = mount == "/" ? "系统盘" : mount.StartsWith("/vol", StringComparison.Ordinal)
                ? "存储 " + mount[4..]
                : mount;
            volumes.Add(new VolumeRow(mount, label, fs, total, Math.Max(0, used), Math.Max(0, avail), pct));
        }
        volumes = volumes.OrderBy(v => v.Mount == "/" ? 0 : 1).ThenBy(v => v.Mount, StringComparer.Ordinal).ToList();

        // ---- Docker 容器：运行中的排前面，显示名称、状态、端口和镜像 ----
        var hostDeclaredPorts = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var line in Sec("DOCKERHOST"))
        {
            var hp = line.Split('|', 3);
            if (hp.Length < 3 || hp[0] != "H") continue;
            var hn = hp[1].Trim();
            if (hn.Length == 0) continue;
            hostDeclaredPorts[hn] = hp[2].Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Distinct(StringComparer.Ordinal).ToArray();
        }
        var dockerAvailable = false;
        var dockerRows = new List<DockerRow>();
        foreach (var line in Sec("DOCKER"))
        {
            if (line.StartsWith("A|", StringComparison.Ordinal))
            {
                dockerAvailable = line[2..].Trim() == "1";
                continue;
            }
            var p = line.Split('|');
            if (p.Length < 7 || p[0] != "C") continue;
            var dname = p[1].Trim();
            if (dname.Length == 0) continue;
            dockerRows.Add(new DockerRow(dname, DockerCode(dname), p[2].Trim(), p[3].Trim(), p[4].Trim(), p[5].Trim(), p[6].Trim(),
                hostDeclaredPorts.TryGetValue(dname, out var declared) ? declared : Array.Empty<string>()));
        }
        dockerRows = dockerRows
            .OrderByDescending(d => d.State.Equals("running", StringComparison.OrdinalIgnoreCase))
            .ThenBy(d => d.Name, StringComparer.Ordinal).ToList();
        var dockerRunning = dockerRows.Count(d => d.State.Equals("running", StringComparison.OrdinalIgnoreCase));

        var at = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var bootAt = unixSec > 0 && uptimeSec > 0 ? (long)Math.Round((unixSec - uptimeSec) * 1000) : 0L;

        return new
        {
            enabled = true,
            configured = true,
            ok = true,
            error = (string?)null,
            name = cfg.Name ?? "飞牛服务器",
            at,
            uptimeSec = Math.Round(uptimeSec, 1),
            bootAt,
            cpu = new
            {
                pct = cpuPct,
                cores,
                model = cpuModel,
                load1 = Math.Round(load1, 2),
            },
            mem = new
            {
                total = memTotal,
                used = memUsed,
                available = memAvail,
                pct = memPct,
            },
            net = new
            {
                rxBps,
                txBps,
                rxTotal,
                txTotal,
                iface = netIfaces,
            },
            temps = new
            {
                cpu = cpuPkg is null ? (double?)null : Math.Round(cpuPkg.Value, 1),
                coreMax = coreMax is null ? (double?)null : Math.Round(coreMax.Value, 1),
                board = board is null ? (double?)null : Math.Round(board.Value, 1),
                igpu = igpu is null ? (double?)null : Math.Round(igpu.Value, 1),
            },
            tempList = tempRows.Select(t => new { key = t.Key, name = t.Name, c = t.C }).ToArray(),
            disks = disks.Values.OrderBy(d => d.Name, StringComparer.Ordinal)
                .Select(d => new { name = d.Name, model = d.Model, size = d.Size, hdd = d.Hdd, temp = d.Temp }).ToArray(),
            volumes = volumes.Select(v => new { mount = v.Mount, label = v.Label, fs = v.Fs, total = v.Total, used = v.Used, avail = v.Available, pct = v.Pct }).ToArray(),
            docker = new
            {
                available = dockerAvailable,
                running = dockerRunning,
                total = dockerRows.Count,
                items = dockerRows.Select(d => new { id = d.Code, name = d.Name, state = d.State, status = d.Status, image = d.Image, ports = d.Ports, network = d.Network, hostPorts = d.HostPorts }).ToArray(),
                lastAction = _lastDockerAction,
            },
        };
    }

    /// <summary>容器名对应的稳定 9 位数字码（1..1e9）；前端把“码 * 10 + 动作”作为快捷键数值发给 Agent。</summary>
    private static long DockerCode(string name)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(name));
        var n = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(hash) % 1_000_000_000UL;
        return (long)n + 1;
    }

    private static bool PhysicalNet(string name)
    {
        var n = name.ToLowerInvariant();
        if (n.Contains("-ovs") || n.StartsWith("ovs") || n.StartsWith("docker") || n.StartsWith("veth")
            || n.StartsWith("br-") || n.StartsWith("virbr") || n.StartsWith("lo")) return false;
        return n.StartsWith("en") || n.StartsWith("eth") || n.StartsWith("wl") || n.StartsWith("usb");
    }

    private static string? ResolveKey(FeiniuConfig cfg)
    {
        if (!string.IsNullOrWhiteSpace(cfg.KeyFile) && File.Exists(cfg.KeyFile)) return cfg.KeyFile;
        var dir = cfg.KeyDir;
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return null;
        var tag = MachineTag();
        if (tag is null) return null;
        var path = Path.Combine(dir, $"fnos_{tag}_ed25519");
        return File.Exists(path) ? path : null;
    }

    /// <summary>与 Shutdown-FNOS.ps1 的 Get-MachineTag 一致：MachineGuid 的 SHA-256 前 4 字节转 8 位小写十六进制。</summary>
    private static string? MachineTag()
    {
#if WINDOWS
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
            var guid = k?.GetValue("MachineGuid")?.ToString();
            if (string.IsNullOrWhiteSpace(guid)) return null;
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(guid));
            return Convert.ToHexString(hash.AsSpan(0, 4)).ToLowerInvariant();
        }
        catch { return null; }
#else
        return null;
#endif
    }

    private static Task<(int Code, string Stdout, string Stderr)> RunSshAsync(FeiniuConfig cfg, string keyPath, CancellationToken ct) =>
        RunSshCommandAsync(cfg, keyPath, RemoteScript, ct, 16);

    private static async Task<(int Code, string Stdout, string Stderr)> RunSshCommandAsync(
        FeiniuConfig cfg, string keyPath, string command, CancellationToken ct, int timeoutSeconds)
    {
        var ssh = Path.Combine(Environment.SystemDirectory, "OpenSSH", "ssh.exe");
        if (!File.Exists(ssh)) ssh = "ssh.exe";
        var psi = new ProcessStartInfo
        {
            FileName = ssh,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in new[]
        {
            "-T", "-i", keyPath, "-p", cfg.Port.ToString(CultureInfo.InvariantCulture),
            "-o", "BatchMode=yes", "-o", "StrictHostKeyChecking=accept-new", "-o", "ConnectTimeout=6",
            "-o", "ServerAliveInterval=5", "-o", "ServerAliveCountMax=2", "-o", "LogLevel=ERROR",
            "-o", "IdentitiesOnly=yes", $"{cfg.User}@{cfg.Host}", command,
        }) psi.ArgumentList.Add(a);

        using var p = Process.Start(psi) ?? throw new FeiniuException("ssh_failed", "cannot start ssh");
        var outTask = p.StandardOutput.ReadToEndAsync(ct);
        var errTask = p.StandardError.ReadToEndAsync(ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(5, timeoutSeconds)));
        try
        {
            await p.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(entireProcessTree: true); } catch { }
            if (ct.IsCancellationRequested) throw;
            throw new FeiniuException("timeout");
        }
        var stdout = await outTask;
        var stderr = await errTask;
        return (p.ExitCode, stdout, stderr);
    }

    private const string RemoteScript = """
echo '@@STAT'
head -n 1 /proc/stat
echo '@@MEM'
grep -E '^(MemTotal|MemAvailable):' /proc/meminfo
echo '@@LOAD'
cat /proc/loadavg
echo '@@CPU'
grep -m1 '^model name' /proc/cpuinfo | cut -d: -f2- | sed 's/^ //'
nproc
echo '@@NET'
cat /proc/net/dev
echo '@@UPTIME'
cat /proc/uptime
date +%s
echo '@@HWMON'
for h in /sys/class/hwmon/hwmon*; do
  [ -d "$h" ] || continue
  n=$(cat "$h/name" 2>/dev/null)
  for f in "$h"/temp*_input; do
    [ -e "$f" ] || continue
    t=${f%_input}
    v=$(cat "$f" 2>/dev/null)
    l=$(cat "${t}_label" 2>/dev/null)
    echo "T|$n|$(basename "$t")|$v|$l"
  done
done
echo '@@THERMAL'
for z in /sys/class/thermal/thermal_zone*; do
  [ -d "$z" ] || continue
  echo "Z|$(cat "$z/type" 2>/dev/null)|$(cat "$z/temp" 2>/dev/null)"
done
echo '@@DISKS'
for k in $(lsblk -dn -o KNAME,TYPE | awk '$2=="disk" && $1 ~ /^(sd|nvme|hd|vd|xvd)/ {print $1}'); do
  model=$(lsblk -dn -o MODEL "/dev/$k" 2>/dev/null | sed 's/^ *//;s/ *$//')
  size=$(lsblk -dn -b -o SIZE "/dev/$k" 2>/dev/null | tr -d ' ')
  rota=$(lsblk -dn -o ROTA "/dev/$k" 2>/dev/null | tr -d ' ')
  echo "D|$k|$model|$size|$rota"
  if command -v smartctl >/dev/null 2>&1; then
    st=$(smartctl -n standby -A "/dev/$k" 2>/dev/null | grep -m1 'Temperature' | awk '{print $10}')
    [ -n "$st" ] && echo "DT|$k|$st"
  fi
done
echo '@@DF'
LC_ALL=C df -B1 -P -T 2>/dev/null | awk 'NR>1 && ($2=="ext4" || $2=="btrfs" || $2=="xfs" || $2=="zfs") {print "F|"$2"|"$3"|"$4"|"$5"|"$7}'
echo '@@DOCKER'
if command -v docker >/dev/null 2>&1 && docker info >/dev/null 2>&1; then
  echo 'A|1'
  docker ps -a --format 'C|{{.Names}}|{{.State}}|{{.Status}}|{{.Image}}|{{.Ports}}|{{.Networks}}' 2>/dev/null
fi
echo '@@DOCKERHOST'
if command -v docker >/dev/null 2>&1 && docker info >/dev/null 2>&1; then
  for id in $(docker ps -aq --filter network=host 2>/dev/null); do
    name=$(docker inspect -f '{{.Name}}' "$id" 2>/dev/null | sed 's#^/##')
    [ -n "$name" ] || continue
    ports=$(docker inspect -f '{{range $p, $_ := .Config.ExposedPorts}}{{$p}} {{end}}' "$id" 2>/dev/null)
    echo "H|$name|$ports"
  done
fi
""";
}
