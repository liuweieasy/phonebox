using System.Diagnostics;
using System.Text;

namespace PhoneBox.Agent;

/// <summary>
/// 小米3（Android 7.1，Tegra4）专用音频桥：
/// 1) 通过 root + tinycap 从手机 ALSA 采集麦克风 PCM，经 adb exec-out 送到电脑，播入 VB-Cable 的 CABLE Input，
///    这样 Windows 应用选择 "CABLE Output" 即可把手机（或插入的 3.5mm 带麦耳机）当麦克风；
/// 2) 静音/恢复 Windows 默认扬声器（仅静音端点，不影响 WASAPI 回环采集，从而做到“仅手机耳机出声”）；
/// 3) 停止正在进行的“电脑声音传到手机”流（仅电脑出声）。
/// 状态通过 /api/state 的 audioBridge 字段给手机端音频页读取；动作通过 /api/run/audio-* 快捷键 id 触发。
/// </summary>
public sealed class AudioBridge(ConfigStore cfg, ControlDeck deck, ILogger<AudioBridge> log) : BackgroundService
{
    private const string RemoteScript = "/data/local/tmp/phonebox_mic.sh";
    private const string RemoteLog = "/data/local/tmp/phonebox_mic.log";
    private const string RemoteFifo = "/data/local/tmp/phonebox_mic.fifo";

    // 手机上以 root 执行的脚本：按 h2w 状态选择手机麦/耳机麦，tinycap 写 FIFO，cat 输出到 adb exec-out 标准输出。
    // tinycap 写 FIFO 时不能回写 WAV 头，前 44 字节可能是占位零；电脑端读取时会跳过 44 字节。
    private const string ScriptText = """
        #!/system/bin/sh
        USE_HEADSET_MIC="$1"
        # 清掉上一次异常退出残留的采集进程/FIFO，避免 pcmC1D0c 被占用
        pkill -9 tinycap 2>/dev/null
        rm -f /data/local/tmp/phonebox_mic.fifo
        tinymix -D 1 "MIC Preamp Switch" 1 1 >/dev/null 2>&1
        if [ "$USE_HEADSET_MIC" = "1" ]; then
          tinymix -D 1 "Int D-Mic Switch" 0 >/dev/null 2>&1
          tinymix -D 1 "Headset Mic Switch" 1 >/dev/null 2>&1
        else
          tinymix -D 1 "Headset Mic Switch" 0 >/dev/null 2>&1
          tinymix -D 1 "Int D-Mic Switch" 1 >/dev/null 2>&1
        fi
        FIFO=/data/local/tmp/phonebox_mic.fifo
        rm -f "$FIFO"
        mkfifo "$FIFO" || exit 1
        tinycap "$FIFO" -D 1 -d 0 -c 2 -r 48000 -b 16 -p 1024 -n 4 >/data/local/tmp/phonebox_mic.log 2>&1 &
        cap=$!
        cleanup() { kill "$cap" 2>/dev/null; rm -f "$FIFO"; }
        trap cleanup EXIT INT TERM HUP
        cat "$FIFO"
        kill "$cap" 2>/dev/null
        """;

    private readonly Lock _micGate = new();
    private CancellationTokenSource? _micLoopCts;
    private Task? _micLoopTask;
    private volatile bool _micWanted;
    private volatile string _micState = "off";
    private volatile string? _micProblem;
    private volatile bool _cableReady;
    private volatile string? _cableName;
    private volatile string? _micOutputName;
    private volatile int _headset = 0;
    private volatile bool _speakerMuted;
    private volatile string _speakerDevice = "";
    private volatile PcmJitterBuffer? _liveBuffer;
    private volatile float _micLevel;
    private int _tick;
    private bool _defaultOutputChecked;

    public bool MicWanted => _micWanted;
    public bool SpeakerMuted => _speakerMuted;

    public object Snapshot()
    {
        var hs = _headset;
        return new
        {
            micWanted = _micWanted,
            micState = _micState,
            micText = MicText(),
            micProblem = _micProblem,
            micLevel = Math.Round(_micLevel, 3),
            cableReady = _cableReady,
            cableName = _cableName,
            micOutput = _micOutputName,
            headset = hs,
            headsetText = hs switch { 2 => "已插入带麦耳机", 1 => "已插入耳机（无麦）", _ => "未插耳机" },
            speakerMuted = _speakerMuted,
            speakerDevice = _speakerDevice,
            mode = _speakerMuted ? "phone-only" : "both",
        };
    }

    private string MicText() => _micState switch
    {
        "off" => "未开启",
        "starting" => "正在启动…",
        "live" => _headset == 2 ? "采集中（耳机麦克风）" : "采集中（手机麦克风）",
        "no-phone" => "未检测到手机",
        "no-cable" => "未找到 CABLE Input",
        "error" => "出错",
        _ => _micState,
    };

    private void SetMicState(string state, string? problem = null)
    {
        if (_micState == state && _micProblem == problem) return;
        _micState = state;
        _micProblem = problem;
        if (problem is not null) log.LogWarning("audio bridge mic: {State}: {Problem}", state, problem);
    }

    /// <summary>由 /api/run/audio-mic 调用：value 为 1/on 开、0/off 关，缺省切换。</summary>
    public void RequestMic(bool? on)
    {
        lock (_micGate)
        {
            var want = on ?? !_micWanted;
            if (want == _micWanted) return;
            _micWanted = want;
            if (!want)
            {
                SetMicState("off");
                _micLoopCts?.Cancel();
                _micLevel = 0;
                return;
            }
            SetMicState("starting");
            _micLoopCts?.Cancel();
            _micLoopCts?.Dispose();
            _micLoopCts = new CancellationTokenSource();
            var token = _micLoopCts.Token;
            _micLoopTask = Task.Run(() => MicLoopAsync(token), CancellationToken.None);
        }
    }

    /// <summary>由 /api/run/audio-speaker 调用：value 为 1 静音电脑默认扬声器（仅手机出声），0 恢复外放；缺省切换。</summary>
    public bool RequestSpeakerMute(bool? mute)
    {
        var want = mute ?? !_speakerMuted;
        return SetSpeakerMuted(want);
    }

    /// <summary>只电脑出声：恢复电脑外放，并让正在进行的“电脑声音传到手机”流停止。</summary>
    public void RequestMode(int mode)
    {
        switch (mode)
        {
            case 0: // 电脑 + 手机同时
                SetSpeakerMuted(false);
                break;
            case 1: // 仅手机耳机
                SetSpeakerMuted(true);
                break;
            case 2: // 仅电脑
                SetSpeakerMuted(false);
                deck.StopListening();
                break;
        }
    }

    private bool SetSpeakerMuted(bool mute)
    {
#if WINDOWS
        try
        {
            using var devices = new NAudio.CoreAudioApi.MMDeviceEnumerator();
            using var dev = devices.GetDefaultAudioEndpoint(NAudio.CoreAudioApi.DataFlow.Render, NAudio.CoreAudioApi.Role.Multimedia);
            dev.AudioEndpointVolume.Mute = mute;
            _speakerMuted = dev.AudioEndpointVolume.Mute;
            _speakerDevice = dev.FriendlyName;
            log.LogInformation("audio bridge speaker: {Muted} ({Device})", _speakerMuted, _speakerDevice);
        }
        catch (Exception ex)
        {
            log.LogWarning("audio bridge speaker mute failed: {Message}", ex.Message);
        }
#else
        _speakerMuted = false;
#endif
        return _speakerMuted;
    }

    private void RefreshSpeaker()
    {
#if WINDOWS
        try
        {
            using var devices = new NAudio.CoreAudioApi.MMDeviceEnumerator();
            using var dev = devices.GetDefaultAudioEndpoint(NAudio.CoreAudioApi.DataFlow.Render, NAudio.CoreAudioApi.Role.Multimedia);
            _speakerMuted = dev.AudioEndpointVolume.Mute;
            _speakerDevice = dev.FriendlyName;
        }
        catch { /* no default output for a moment */ }
#endif
    }

    // VB-Cable 安装后可能把默认播放设备切到 CABLE Input；恢复为真正的电脑外放（优先 Realtek 扬声器），
    // 这样普通应用仍从笔记本扬声器出声，只有我们显式静音端点时才变成“仅手机耳机出声”。
    private void EnsureDefaultOutput()
    {
#if WINDOWS
        try
        {
            using var devices = new NAudio.CoreAudioApi.MMDeviceEnumerator();
            using var current = devices.GetDefaultAudioEndpoint(NAudio.CoreAudioApi.DataFlow.Render, NAudio.CoreAudioApi.Role.Multimedia);
            var curName = current.FriendlyName;
            var curId = current.ID;
            if (!curName.Contains("CABLE", StringComparison.OrdinalIgnoreCase) && !curName.Contains("VB-Audio", StringComparison.OrdinalIgnoreCase)) return;
            string? pickId = null, pickName = null, fallbackId = null, fallbackName = null;
            foreach (var d in devices.EnumerateAudioEndPoints(NAudio.CoreAudioApi.DataFlow.Render, NAudio.CoreAudioApi.DeviceState.Active))
            {
                using (d)
                {
                    var n = d.FriendlyName;
                    if (n.Contains("CABLE", StringComparison.OrdinalIgnoreCase) || n.Contains("VB-Audio", StringComparison.OrdinalIgnoreCase)) continue;
                    if (n.Contains("Realtek", StringComparison.OrdinalIgnoreCase) && n.Contains("扬声器")) { pickId = d.ID; pickName = n; break; }
                    if (fallbackId is null && !n.Contains("Nahimic", StringComparison.OrdinalIgnoreCase) && !n.Contains("LegionZone", StringComparison.OrdinalIgnoreCase) && !n.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) && !n.Contains("数字输出", StringComparison.OrdinalIgnoreCase))
                    { fallbackId = d.ID; fallbackName = n; }
                }
            }
            var targetId = pickId ?? fallbackId;
            var targetName = pickName ?? fallbackName;
            if (targetId is null) return;
            if (deck.SetDefaultAudioDevice(targetId))
            {
                _speakerDevice = targetName ?? "";
                log.LogInformation("audio bridge: restored default output to {Name} (was {Old})", targetName, curName);
            }
        }
        catch (Exception ex)
        {
            log.LogWarning("audio bridge default output restore failed: {Message}", ex.Message);
        }
#endif
    }

    private void RefreshCable()
    {
#if WINDOWS
        try
        {
            using var devices = new NAudio.CoreAudioApi.MMDeviceEnumerator();
            string? match = null;
            foreach (var d in devices.EnumerateAudioEndPoints(NAudio.CoreAudioApi.DataFlow.Render, NAudio.CoreAudioApi.DeviceState.Active))
            {
                using (d)
                {
                    if (d.FriendlyName.Contains("CABLE Input", StringComparison.OrdinalIgnoreCase)) { match = d.FriendlyName; break; }
                }
            }
            _cableName = match;
            _cableReady = match is not null;
        }
        catch { _cableReady = false; }
#endif
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!_defaultOutputChecked)
                {
                    _defaultOutputChecked = true;
                    EnsureDefaultOutput();
                }
                RefreshSpeaker();
                if (_tick++ % 2 == 0) RefreshCable();
                if (_liveBuffer is null && _micState != "live") _micLevel = 0;
            }
            catch { }
            try { await Task.Delay(1000, stoppingToken); } catch (OperationCanceledException) { break; }
        }
        lock (_micGate)
        {
            _micWanted = false;
            _micLoopCts?.Cancel();
            _micLoopCts?.Dispose();
            _micLoopCts = null;
        }
    }

    // ------------------------------------------------------------ capture loop

    private async Task MicLoopAsync(CancellationToken ct)
    {
        var adb = ResolveAdb();
        while (_micWanted && !ct.IsCancellationRequested)
        {
            try
            {
                if (!_cableReady)
                {
                    RefreshCable();
                    if (!_cableReady)
                    {
                        SetMicState("no-cable", "未找到播放设备 CABLE Input（请确认 VB-Cable 已安装）");
                        await Task.Delay(1500, ct);
                        continue;
                    }
                }
                var serial = await ResolveSerialAsync(adb, ct);
                if (serial is null)
                {
                    SetMicState("no-phone", "未检测到通过 USB 连接的小米3");
                    await Task.Delay(1500, ct);
                    continue;
                }
                await EnsureScriptAsync(adb, serial, ct);
                _headset = await ReadHeadsetAsync(adb, serial, ct);
                SetMicState("starting");
                await RunCaptureAsync(adb, serial, _headset == 2, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested || !_micWanted)
            {
                break;
            }
            catch (Exception ex)
            {
                SetMicState("error", ex.Message);
                log.LogWarning("audio bridge mic loop: {Message}", ex.Message);
                try { await Task.Delay(1500, ct); } catch (OperationCanceledException) { break; }
            }
        }
        _liveBuffer = null;
        _micLevel = 0;
        if (!_micWanted) SetMicState("off");
    }

    private async Task RunCaptureAsync(string adb, string serial, bool useHeadsetMic, CancellationToken outerCt)
    {
        using var session = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
        var ct = session.Token;
        Process? proc = null;
        IPcmOutput? output = null;
        PcmJitterBuffer? buffer = null;
        var startedAt = Environment.TickCount64;
        try
        {
            var config = cfg.Get().PhoneMic;
            var target = Math.Clamp(config.LatencyMs, 40, 200);
            var max = Math.Clamp(config.MaxBufferMs, target + 40, 500);
            var gain = double.IsFinite(config.Gain) && config.Gain > 0 ? Math.Clamp(config.Gain, 0.1, 4) : 1.0;
            buffer = new PcmJitterBuffer(target, max) { Muted = false };
            buffer.Configure(target, max, gain);
#if WINDOWS
            var endpoint = string.IsNullOrWhiteSpace(config.Endpoint) ? "CABLE Input" : config.Endpoint.Trim();
            output = new WasapiPcmOutput(endpoint, Math.Max(60, target), buffer);
            _micOutputName = output.DeviceName;
#else
            SetMicState("error", "手机麦克风桥接仅支持 Windows");
            return;
#endif
            _liveBuffer = buffer;

            var psi = new ProcessStartInfo
            {
                FileName = adb,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("-s");
            psi.ArgumentList.Add(serial);
            psi.ArgumentList.Add("exec-out");
            psi.ArgumentList.Add($"su -c \"sh {RemoteScript} { (useHeadsetMic ? "1" : "0") } {RemoteFifo}\"");
            proc = Process.Start(psi) ?? throw new IOException("无法启动 adb");
            var errTask = Task.Run(async () =>
            {
                try
                {
                    var err = await proc.StandardError.ReadToEndAsync(ct);
                    if (!string.IsNullOrWhiteSpace(err)) log.LogInformation("audio bridge mic stderr: {Err}", err.Trim());
                }
                catch { }
            }, CancellationToken.None);

            var watch = Task.Run(async () =>
            {
                try
                {
                    while (!ct.IsCancellationRequested && _micWanted)
                    {
                        await Task.Delay(2000, ct);
                        var hs = await TryReadHeadsetAsync(adb, serial, ct);
                        if (hs is { } h && h != _headset)
                        {
                            _headset = h;
                            log.LogInformation("audio bridge: headset state changed to {State}; restarting capture", h);
                            session.Cancel();
                            return;
                        }
                    }
                }
                catch (OperationCanceledException) { }
            }, CancellationToken.None);

            var stdout = proc.StandardOutput.BaseStream;
            var bytes = new byte[16 * 1024];
            // 跳过 tinycap 的 WAV 头（写入 FIFO 时是占位零），再丢弃约 0.25 秒启动瞬态，避免切换路由的爆音
            long skip = 44 + 48_000; // 48000 Hz × 2 声道 × 2 字节 × 0.25s = 48000 字节
            var sawData = false;
            while (!ct.IsCancellationRequested)
            {
                int n;
                try { n = await stdout.ReadAsync(bytes.AsMemory(0, bytes.Length), ct); }
                catch (OperationCanceledException) { break; }
                if (n == 0) break;
                var off = 0;
                if (skip > 0)
                {
                    var drop = (int)Math.Min(skip, n);
                    skip -= drop;
                    off += drop;
                }
                if (n > off)
                {
                    var pcm = bytes.AsSpan(off, n - off);
                    buffer.Write(pcm);
                    if (!sawData)
                    {
                        sawData = true;
                        SetMicState("live");
                        log.LogInformation("audio bridge mic: live using {Source}", useHeadsetMic ? "headset mic" : "phone mic");
                    }
                    // 直接在采集端计算音量，供手机端电平条实时显示（不要依赖输出缓冲读空后的 Peak）
                    var level = PcmLevel(pcm);
                    _micLevel = _micLevel <= 0 ? level : (_micLevel * 0.55f + level * 0.45f);
                }
            }
            if (!ct.IsCancellationRequested && _micWanted)
            {
                var code = proc.HasExited ? proc.ExitCode : -1;
                SetMicState("error", $"手机采集进程已退出（代码 {code}），将自动重试");
            }
            session.Cancel();
            try { await watch; } catch { }
            try { await errTask; } catch { }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (_micWanted) SetMicState("error", ex.Message);
            log.LogWarning("audio bridge capture: {Message}", ex.Message);
        }
        finally
        {
            session.Cancel();
            _liveBuffer = null;
            _micLevel = 0;
            if (proc is { } p)
            {
                try { if (!p.HasExited) p.Kill(true); } catch { }
                try { p.Dispose(); } catch { }
            }
            try { output?.Dispose(); } catch { }
            try { buffer?.Clear(); } catch { }
            // 清理手机残留的 tinycap / FIFO；失败了也不影响下一轮重试
            if (_micWanted)
            {
                try
                {
                    using var clean = new CancellationTokenSource(2000);
                    await RunAdbRawAsync(adb, ["-s", serial, "shell", "su -c \"pkill tinycap 2>/dev/null; rm -f " + RemoteFifo + "\""], clean.Token);
                }
                catch { }
            }
            if (_micWanted && !outerCt.IsCancellationRequested) SetMicState("starting");
        }
    }

    // ------------------------------------------------------------ adb helpers

    private string ResolveAdb()
    {
        var configured = cfg.Get().AdbPath;
        if (!string.IsNullOrWhiteSpace(configured)) return configured.Trim();
        return "adb";
    }

    private async Task<string?> ResolveSerialAsync(string adb, CancellationToken ct)
    {
        var wanted = cfg.Get().DeviceSerial;
        if (!string.IsNullOrWhiteSpace(wanted))
        {
            var state = await RunAdbRawAsync(adb, ["-s", wanted.Trim(), "get-state"], ct);
            if (state.Output.Trim().Equals("device", StringComparison.OrdinalIgnoreCase)) return wanted.Trim();
        }
        var list = await RunAdbRawAsync(adb, ["devices"], ct);
        foreach (var line in list.Output.Split('\n'))
        {
            var parts = line.Trim().Split('\t', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2 && parts[1] == "device") return parts[0].Trim();
        }
        return null;
    }

    private async Task EnsureScriptAsync(string adb, string serial, CancellationToken ct)
    {
        // 手机重启会清空 /data/local/tmp，因此每次开始采集前都重新写入脚本（脚本很小，耗时约几百毫秒）
        var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(ScriptText.Replace("\r\n", "\n")));
        var cmd = $"echo {b64} | base64 -d > {RemoteScript}; chmod 755 {RemoteScript}";
        var r = await RunAdbRawAsync(adb, ["-s", serial, "shell", cmd], ct);
        if (r.Code != 0 || r.Output.Contains("denied", StringComparison.OrdinalIgnoreCase))
            throw new IOException("写入手机端麦克风脚本失败: " + r.Output);
    }

    private async Task<int> ReadHeadsetAsync(string adb, string serial, CancellationToken ct)
        => await TryReadHeadsetAsync(adb, serial, ct) ?? _headset;

    private async Task<int?> TryReadHeadsetAsync(string adb, string serial, CancellationToken ct)
    {
        try
        {
            var r = await RunAdbRawAsync(adb, ["-s", serial, "shell", "cat /sys/class/switch/h2w/state"], ct);
            if (int.TryParse(r.Output.Trim(), out var state)) return Math.Clamp(state, 0, 2);
        }
        catch { }
        return null;
    }

    private static float PcmLevel(ReadOnlySpan<byte> pcm)
    {
        var samples = pcm.Length / 2;
        if (samples == 0) return 0;
        double sum = 0;
        for (var i = 0; i + 1 < pcm.Length; i += 2)
        {
            short s = (short)(pcm[i] | (pcm[i + 1] << 8));
            sum += (double)s * s;
        }
        var rms = Math.Sqrt(sum / samples) / 32768.0;
        return (float)Math.Clamp(rms * 2.6, 0, 1);
    }

    private static async Task<(int Code, string Output)> RunAdbRawAsync(string adb, string[] args, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(15000);
        var psi = new ProcessStartInfo
        {
            FileName = adb,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new IOException("无法启动 adb");
        var outTask = p.StandardOutput.ReadToEndAsync();
        var errTask = p.StandardError.ReadToEndAsync();
        try { await p.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            try { p.Kill(true); } catch { }
            throw new TimeoutException("adb 命令超时");
        }
        var output = await outTask;
        var err = await errTask;
        if (string.IsNullOrWhiteSpace(output) && !string.IsNullOrWhiteSpace(err)) output = err;
        return (p.ExitCode, output);
    }
}
