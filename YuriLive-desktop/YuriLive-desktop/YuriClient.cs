using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace YuriLive_desktop;

// ================= 数据模型(与 Kotlin 版 YuriClient.kt 对齐) =================

public record PlayerState(string V, bool Playing, double Pos, long SrvTsMs, string Next);

public record HelloInfo(
    string Role, string Name, bool Active, bool HostOnline,
    PlayerState? State, List<string> Queue);

public abstract record YuriEvent
{
    public sealed record Hello(HelloInfo Info) : YuriEvent;
    public sealed record StateEv(PlayerState S) : YuriEvent;
    public sealed record QueueEv(List<string> Items) : YuriEvent;
    public sealed record CountEv(int N) : YuriEvent;
    public sealed record HostActive(string Device) : YuriEvent;
    public sealed record HostInactive(string By) : YuriEvent;
    public sealed record HostGone : YuriEvent;
    public sealed record Pong(long CtsMs, long StsMs) : YuriEvent;
}

// ================= WS 信令层 =================
/// <summary>
/// 协议与 server.py 对齐。教训沉淀: 服务端 sts 是 time.time()(秒),
/// 解析时必须 *1000 转成 epoch 毫秒再与客户端时钟同域, 否则 clockOffset 天文数字。
/// 事件在后台线程抛出(等价 Kotlin 版经 mainHandler.post 前的原始回调), 订阅方自行切 UI 线程
/// ——OnEvent/OnConnection/OnError 三个回调全部在后台线程, 摸 UI 必须先 Dispatcher.Invoke,
/// 否则首次连接成功瞬间抛 InvalidOperationException 砸穿循环 Task(2026-11-24 踩坑根因)。
/// </summary>
public class YuriClient : IDisposable
{
    private readonly Action<YuriEvent> _onEvent;
    private readonly Action<bool> _onConnection;
    private readonly Action<string>? _onError;   // 连接异常可见化(重连原因)
    private ClientWebSocket? _ws;
    private CancellationTokenSource _cts = new();
    private string _lastKey = "", _lastName = "";
    private long _lastMsgAt;   // C# volatile 不支持 long, 读写走 Interlocked
    private volatile int _stopped = 1;
    private int _generation;   // 连接代次: 旧代次的循环自然退出, 杜绝多循环互掐 Dispose 对方连接
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    // ★ 时钟校准(Snapcast 穷人版): 最近 N 次偏移采样取中位数, RTT 超 1.5× 中位则弃样,
    //   单次校准移动钳制 ±100ms——为将来 SYNC_TOLERANCE 收紧到 1~2s 铺路, 校准跳变不会误导修正
    private long _clockOffset;
    private readonly List<long> _offsetSamples = new();
    private readonly List<long> _rttSamples = new();
    private int _failCount;
    public long ClockOffset => _clockOffset;

    public YuriClient(Action<YuriEvent> onEvent, Action<bool> onConnection, Action<string>? onError = null)
    {
        _onEvent = onEvent;
        _onConnection = onConnection;
        _onError = onError;
    }

    public void Connect(string key, string name)
    {
        _lastKey = key;
        _lastName = name;
        Interlocked.Exchange(ref _stopped, 0);
        var gen = Interlocked.Increment(ref _generation);   // 旧循环代数过期
        try { _cts.Cancel(); } catch { }                    // 通知旧循环退出
        _cts = new CancellationTokenSource();
        _ = Task.Run(() => ConnectLoopAsync(gen, _cts.Token));
    }

    public async void Send(JsonNode msg)
    {
        var ws = _ws;
        if (ws is not { State: WebSocketState.Open }) return;
        var bytes = Encoding.UTF8.GetBytes(msg.ToJsonString());
        await _sendLock.WaitAsync();
        try { await ws.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None); }
        catch { /* 连接已断, 重连循环会接管 */ }
        finally { _sendLock.Release(); }
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref _stopped, 1);
        try { _cts.Cancel(); _ws?.Abort(); } catch { /* ignore */ }
    }

    // ---------------- 内部 ----------------

    /// <summary>
    /// 单代次连接循环: socket 是局部变量, 本代次独占, 别的代次 Dispose 不到它。
    /// gen 过期(用户又点了连接)或 token 取消(Dispose)时安静退出。
    /// </summary>
    private async Task ConnectLoopAsync(int gen, CancellationToken ct)
    {
        while (_stopped == 0 && gen == _generation)
        {
            var ws = new ClientWebSocket();
            try
            {
                var uri = new Uri($"wss://live.mindmine.site/ws?key={Enc(_lastKey)}&name={Enc(_lastName)}");
                await ws.ConnectAsync(uri, ct);
            }
            catch (Exception ex)
            {
                ws.Dispose();
                if (gen == _generation && _stopped == 0 && ex is not OperationCanceledException)
                    _onError?.Invoke($"{ex.GetType().Name}: {ex.Message}");   // 握手失败从此可见(计划内取消除外)
                if (!await BackoffDelayAsync(ct)) break;                      // 取消/换代则退出
                continue;
            }

            _ws = ws;
            Interlocked.Exchange(ref _lastMsgAt, NowMs());
            _failCount = 0;   // 连接成功, 退避复位
            _onConnection(true);
            var hb = HeartbeatLoopAsync(ws, ct);
            try { await ReceiveLoopAsync(ws, ct); }                           // 断开后抛异常/返回
            catch (Exception ex)
            {
                if (_stopped == 0 && ex is not OperationCanceledException)
                    _onError?.Invoke($"{ex.GetType().Name}: {ex.Message}");
            }
            _onConnection(false);
            try { await hb; } catch { }                                       // 清理心跳任务
            if (ReferenceEquals(_ws, ws)) _ws = null;
            ws.Dispose();
            if (!await BackoffDelayAsync(ct)) break;
        }
    }

    /** 指数退避+抖动: 2s→4s→8s→16s→30s 封顶, 抖动 0~1s 防全体 client 齐刷刷重试打爆小 VPS */
    private async Task<bool> BackoffDelayAsync(CancellationToken ct)
    {
        _failCount++;
        var delay = Math.Min(2000 * (1 << Math.Min(_failCount, 4)), 30000);
        delay += Random.Shared.Next(0, 1000);
        try { await Task.Delay(delay, ct); return true; }
        catch { return false; }
    }

    private async Task ReceiveLoopAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[8192];
        var sb = new StringBuilder();
        while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            var result = await ws.ReceiveAsync(buffer, ct);
            if (result.MessageType == WebSocketMessageType.Close) break;
            sb.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));
            if (result.EndOfMessage)
            {
                Interlocked.Exchange(ref _lastMsgAt, NowMs());
                var text = sb.ToString();
                sb.Clear();
                var ev = Parse(text);
                if (ev != null)
                {
                    Log($"recv {text[..Math.Min(text.Length, 40)]}...");
                    Post(_onEvent, ev);
                }
            }
        }
    }

    private async Task HeartbeatLoopAsync(ClientWebSocket ws, CancellationToken ct)
    {
        try
        {
            while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                await Task.Delay(15000, ct);
                Send(new JsonObject { ["t"] = "ping", ["cts"] = NowMs() });
                if (NowMs() - Interlocked.Read(ref _lastMsgAt) > 35000)
                {
                    ws.Abort();   // 假死看门狗: 强制断开触发重连
                    return;
                }
            }
        }
        catch { /* 正常退出路径之一 */ }
    }

    /** pong: 时钟校准采样(RTT 闸门) + 原样抛事件(兼容旧订阅方) */
    private YuriEvent PongEv(JsonElement m)
    {
        var cts = m.TryGetProperty("cts", out var c) ? c.GetInt64() : 0;
        var stsMs = m.TryGetProperty("sts", out var s) ? (long)(s.GetDouble() * 1000) : 0;
        AddOffsetSample(stsMs - cts, NowMs() - cts);
        return new YuriEvent.Pong(cts, stsMs);
    }

    /** 服务端 25s 心跳带 sts: 每 25s 白嫖一次时钟校准(RTT 未知, 只进中位数池) */
    private YuriEvent? HbEv(JsonElement m)
    {
        if (m.TryGetProperty("sts", out var s))
            AddOffsetSample((long)(s.GetDouble() * 1000) - NowMs(), null);
        return null;
    }

    private void AddOffsetSample(long offset, long? rtt)
    {
        if (rtt.HasValue)
        {
            _rttSamples.Add(rtt.Value);
            if (_rttSamples.Count > 20) _rttSamples.RemoveAt(0);
            if (rtt.Value > Median(_rttSamples) * 1.5 + 50) return;   // RTT 离群(TCP 重传期)弃样
        }
        _offsetSamples.Add(offset);
        if (_offsetSamples.Count > 10) _offsetSamples.RemoveAt(0);
        var target = Median(_offsetSamples);
        _clockOffset += Math.Clamp(target - _clockOffset, -100, 100);   // 变化率闸门
    }

    private static long Median(List<long> xs)
    {
        var s = xs.OrderBy(v => v).ToList();
        var n = s.Count;
        return n % 2 == 1 ? s[n / 2] : (s[n / 2 - 1] + s[n / 2]) / 2;
    }

    private YuriEvent? Parse(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            var m = doc.RootElement;
            return m.GetProperty("t").GetString() switch
            {
                "hello" => new YuriEvent.Hello(new HelloInfo(
                    m.GetProperty("role").GetString() ?? "guest",
                    m.GetProperty("name").GetString() ?? "",
                    m.GetProperty("active").GetBoolean(),
                    m.GetProperty("host_online").GetBoolean(),
                    m.TryGetProperty("state", out var st) && st.ValueKind == JsonValueKind.Object
                        ? ParseState(st) : null,
                    m.TryGetProperty("queue", out var q) && q.ValueKind == JsonValueKind.Array
                        ? q.EnumerateArray().Select(e => e.GetString() ?? "").ToList() : new List<string>())),
                "state" => new YuriEvent.StateEv(ParseState(m)),
                "queue" => new YuriEvent.QueueEv(
                    m.TryGetProperty("items", out var it) && it.ValueKind == JsonValueKind.Array
                        ? it.EnumerateArray().Select(e => e.GetString() ?? "").ToList() : new List<string>()),
                "count" => new YuriEvent.CountEv(m.TryGetProperty("n", out var n) ? n.GetInt32() : 1),
                "host_active" => new YuriEvent.HostActive(m.TryGetProperty("device", out var d) ? d.GetString() ?? "" : ""),
                "host_inactive" => new YuriEvent.HostInactive(m.TryGetProperty("by", out var b) ? b.GetString() ?? "" : ""),
                "host_gone" => new YuriEvent.HostGone(),
                // ★ 单位教训: 服务端 sts 是秒, 必须 *1000 与客户端 currentTimeMillis 同域
                "pong" => PongEv(m),
                "hb" => HbEv(m),
                _ => null   // 未知消息
            };
        }
        catch (Exception ex)
        {
            // 解析失败从此可见: 此前静默吞异常, hello 解析一挂 UI 就永远停在初始状态
            Log($"PARSE ERR {ex.GetType().Name}: {ex.Message} | text={text[..Math.Min(text.Length, 200)]}");
            return null;
        }
    }

    private static PlayerState ParseState(JsonElement m) => new(
        V: m.TryGetProperty("v", out var v) ? v.GetString() ?? "" : "",
        Playing: m.TryGetProperty("playing", out var pl) && pl.GetBoolean(),
        Pos: m.TryGetProperty("pos", out var p) ? p.GetDouble() : 0,
        SrvTsMs: m.TryGetProperty("srv_ts", out var ts) ? (long)(ts.GetDouble() * 1000) : 0,
        Next: m.TryGetProperty("next", out var nx) ? nx.GetString() ?? "" : "");

    private static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private static string Enc(string s) => Uri.EscapeDataString(s);

    private void Post<T>(Action<T> action, T arg) => action(arg);   // 后台线程直调, 订阅方自行切线程

    private static readonly object LogLock = new();
    private static string? _logFile;

    private static void Log(string msg)
    {
        var line = $"[{DateTime.Now:HH:mm:ss.fff}] {msg}";
        try
        {
            _logFile ??= Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "YuriLive", "client.log");
            Directory.CreateDirectory(Path.GetDirectoryName(_logFile)!);
            lock (LogLock) File.AppendAllText(_logFile, line + Environment.NewLine);
        }
        catch { /* 日志尽力而为 */ }
    }

    /** 诊断入口: 日志文件路径 */
    public static string LogPath()
    {
        if (_logFile == null) Log("log init");
        return _logFile ?? "";
    }
}