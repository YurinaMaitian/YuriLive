using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;   // ButtonBase(托盘菜单 ClickEvent 钩子)
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LibVLCSharp.Shared;
// System.Windows.Media 里有个同名 MediaPlayer(WPF 自带), 与 LibVLCSharp 撞名——
// 全局别名消歧, 否则 _mp 字段类型不明确, 其事件 lambda 全部 CS8917 无法推断委托类型
using MediaPlayer = LibVLCSharp.Shared.MediaPlayer;
// WinForms 托盘(别名引入避免 Color/Application 歧义)
using NotifyIcon = System.Windows.Forms.NotifyIcon;
using MouseButtons = System.Windows.Forms.MouseButtons;
using DrawingIcon = System.Drawing.Icon;
using CancelEventArgs = System.ComponentModel.CancelEventArgs;

namespace YuriLive_desktop;

public partial class MainWindow : Window
{
    private const string API = "https://live.mindmine.site";
    private const double TolS = 8.0;

    private readonly LibVLC _libvlc;
    private readonly MediaPlayer _mp;
    private readonly YuriClient _client;
    private readonly DispatcherTimer _drift;

    private static readonly HttpClient Http = new();

    // ===== 状态 =====
    private PlayerState? _lastState;
    private string _curPath = "";
    private bool _seekDragging, _volDragging;
    private bool _audioOnly;   // 视频文件强制仅音频(音乐播放视图)
    private NotifyIcon? _tray;          // 系统托盘
    private bool _inTray;               // 窗口已隐藏到托盘
    private bool _muted;                  // 静音的本地权威(libvlc 的 get 在 set 后可能滞后, 不信它)
    private DispatcherTimer? _trayHide;   // 托盘菜单鼠标离开自动关的保险定时器
    // ★ 全局鼠标钩子(WH_MOUSE_LL): 任何进程/任何焦点的按下都会送达——专治"点到别的程序收不到事件"
    private delegate IntPtr LowLevelMouseProc(int nCode, IntPtr wParam, IntPtr lParam);
    private LowLevelMouseProc? _mouseProc;
    private IntPtr _mouseHook = IntPtr.Zero;
    private DateTime _menuOpenedAt;
    private bool _forceClose;           // 真退出标记(托盘菜单"退出")
    private bool _closed;                 // 关闭中: 此后一切回调禁止碰 _mp/_libvlc(native 已释放, 碰即 0xC0000005)
    private bool _seekPendingBroadcast;  // seek 广播待决: 等 Playing 事件(真实落点)再报
    private long _playRetryAt;           // 起播看门狗: Play 发出后 2.5s 仍未在播 → Stop+Play 重试一次
    private bool _progPlay, _progPause;
    private bool _localPaused;
    private bool _roleHost, _hostActive, _hostOnline, _hostAway, _hostLeft;
    private bool _pendingRecover;
    private long _sendThrottle;
    private string _key = "";
    private DispatcherTimer? _graceTimer;
    private List<(string Name, string Path)> _videos = new();
    private List<string> _queue = new();
    private int _viewers = 1;
    private int _queueDragSrc = -1;
    private bool _queueDragging, _suppressClick;
    private ScrollViewer? _queueSv;   // 队列的滚动容器(拖拽时边缘自动滚用)
    private Point _queueDownPos;
    private static readonly SolidColorBrush PinkBrush = new(Color.FromRgb(0xEF, 0x4C, 0x7E));
    private static readonly SolidColorBrush DimBrush = new(Color.FromRgb(0x86, 0x86, 0x8B));

    public MainWindow()
    {
        Core.Initialize();
        InitializeComponent();
        InitTray();

        // network-caching 500ms: 默认 1s+, 是拖进度条后 host 恢复慢的帮凶之一
        // --no-audio-time-stretch: 关声码器式防卡顿拉伸(听感"毛/炸"的头号嫌疑人)
        // --audio-resampler=soxr: 高质重采样(若 soxr 插件缺失, libvlc 自动回退, 仅一条警告)
        _libvlc = new LibVLC("--network-caching=500", "--no-audio-time-stretch", "--audio-resampler=soxr");
        VideoView.MediaPlayer = _mp = new MediaPlayer(_libvlc);
        _mp.Volume = 80;

        // ★ libvlc 事件全部在 VLC 内部线程触发, 两条铁律:
        // ① 严禁在事件线程里同步回 UI 线程后再回调播放器——EndReached 里直接 Play 会与播放器
        //    收尾逻辑死锁, 表现为"切下一首瞬间卡死崩溃"(2026-11-24 踩坑根因)
        // ② 统一 BeginInvoke; EndReached 额外延迟 150ms, 等播放器彻底退出 ended 状态再切歌
        _mp.TimeChanged += (s, e) => ThrottleUi(UpdateProgress);
        _mp.LengthChanged += (s, e) => ThrottleUi(UpdateProgress);
        _mp.EndReached += (s, e) => _ = Task.Run(async () =>
        {
            await Task.Delay(150);
            await Dispatcher.InvokeAsync(OnEnded);
        });
        _mp.Playing += (s, e) =>
        {
            if (_closed) return;
            if (_progPlay) _progPlay = false;
            else if (!_hostActive) _localPaused = false;
            Dispatcher.BeginInvoke(new Action(UpdateFollowText));
            if (_hostActive)
            {
                _seekPendingBroadcast = false;   // seek 已真正落点: 这次广播带的就是可听位置
                HostSendState();
            }
            _playRetryAt = 0;   // 已起播, 撤看门狗
        };
        _mp.Paused += (s, e) =>
        {
            if (_closed) return;
            if (_progPause) _progPause = false;
            else if (!_hostActive) _localPaused = true;
            _playRetryAt = 0;   // 任何真实暂停(含用户手动)都取消重试——丢播的特征是"没有事件"
            Dispatcher.BeginInvoke(new Action(UpdateFollowText));
            if (_hostActive) HostSendState();
        };

        _key = LoadKey();
        _client = new YuriClient(OnEvent, OnConnection, OnError);
        Connect();
        _ = LoadLibrary();

        _drift = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _drift.Tick += (s, e) => DriftTick();
        _drift.Start();

    }

    // ================= 系统托盘 =================

    private void InitTray()
    {
        _tray = new NotifyIcon { Text = "YuriLive", Visible = true };
        try
        {
            _tray.Icon = DrawingIcon.ExtractAssociatedIcon(
                System.Diagnostics.Process.GetCurrentProcess().MainModule!.FileName);
        }
        catch { /* 取不到就用系统默认图标 */ }
        // 左键: 切换窗口显隐; 右键: WPF Popup 自定义菜单(圆角+封面+播控, 见 XAML TrayPopup)
        _tray.MouseClick += (s, e) => Dispatcher.Invoke(() =>
        {
            if (e.Button == MouseButtons.Left) { CloseTrayMenu(); ToggleWindow(); }
            else if (e.Button == MouseButtons.Right)
            {
                if (TrayPopup.IsOpen) { CloseTrayMenu(); return; }   // 再点右键=切换关闭
                OpenTrayMenu();
            }
        });
        // ★ 关闭机制=社区标准"透明遮罩层"方案(MudBlazor/材料设计同款):
        //   WPF 鼠标捕获只见本应用内, 点到别的程序永远收不到事件(微软文档对 StaysOpen=False 的
        //   说明也证实其捕获只在应用前台时生效)——故打开菜单时铺一层全屏透明顶层窗垫在菜单底下,
        //   屏幕上任意一次点击(任意键/任意程序/桌面)都会落在遮罩上 → 关菜单。
        //   辅以: 鼠标离开菜单 2.5s 自动关; 点菜单内按钮关
        TrayMenuRoot.MouseLeave += (s, e) =>
        {
            _trayHide?.Stop();
            _trayHide = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2500) };
            _trayHide.Tick += (_, _) => CloseTrayMenu();
            _trayHide.Start();
        };
        TrayMenuRoot.MouseEnter += (s, e) => _trayHide?.Stop();
        TrayMenuRoot.AddHandler(ButtonBase.ClickEvent,
            (RoutedEventHandler)((s, e) => CloseTrayMenu()));
        InstallMouseHook();
    }

    /** 打开托盘菜单(记录时间戳: 钩子靠它豁免"打开菜单这一次点击") */
    private void OpenTrayMenu()
    {
        UpdateTrayInfo();
        _menuOpenedAt = DateTime.Now;
        TrayPopup.IsOpen = true;
    }

    private void CloseTrayMenu()
    {
        _trayHide?.Stop();
        TrayPopup.IsOpen = false;
    }

    // ---------------- 全局鼠标钩子: 点菜单外任意处即关(跨进程可靠) ----------------

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct MSLLHOOKSTRUCT
    {
        public int X, Y;
        public uint MouseData, Flags, Time;
        public IntPtr ExtraInfo;
    }

    private const int WhMouseLl = 14;
    private const int WmLButtonDown = 0x0201;
    private const int WmRButtonDown = 0x0204;

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelMouseProc lpfn, IntPtr hMod, uint dwThreadId);

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    private void InstallMouseHook()
    {
        _mouseProc = MouseHookCallback;
        _mouseHook = SetWindowsHookEx(WhMouseLl, _mouseProc, GetModuleHandle(null), 0);
    }

    /** 任何进程的鼠标按下都会经过这里: 菜单开着且点在外部(且不是刚打开它的那一下) → 关 */
    private IntPtr MouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && TrayPopup.IsOpen &&
            (wParam == (IntPtr)WmLButtonDown || wParam == (IntPtr)WmRButtonDown))
        {
            var ms = System.Runtime.InteropServices.Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
            var pt = TrayMenuRoot.PointFromScreen(new Point(ms.X, ms.Y));
            var inside = pt.X >= 0 && pt.Y >= 0 &&
                         pt.X <= TrayMenuRoot.ActualWidth && pt.Y <= TrayMenuRoot.ActualHeight;
            // 250ms 豁免: 右键托盘打开菜单的那一次按下也会触发本回调, 不能把它自己关了
            if (!inside && (DateTime.Now - _menuOpenedAt).TotalMilliseconds > 250)
                Dispatcher.BeginInvoke(new Action(CloseTrayMenu));
        }
        return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    /** 托盘菜单数据源: 歌名/封面/播控态 */
    private void UpdateTrayInfo()
    {
        if (_closed) return;
        TrayTitle.Text = _curPath.Length > 0 ? nameOf(_curPath) : "等待主持人选片…";
        TraySub.Text = _hostActive ? "主持人" : "跟随中";
        TrayPlay.Content = _mp.IsPlaying ? "❚❚" : "▶";
        TrayCover.Source = _curPath.Length > 0 && IsAudioFile(_curPath)
            ? new BitmapImage(new Uri($"{API}/cover/{Uri.EscapeDataString(_curPath)}"))
            : null;
    }

    /** 叉掉 = 最小化到托盘: 不占任务栏/Alt+Tab, 播放与 WS 继续跑 */
    private void HideToTray()
    {
        _inTray = true;
        ShowInTaskbar = false;
        Hide();
    }

    private void ShowFromTray()
    {
        _inTray = false;
        ShowInTaskbar = true;
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    private void ToggleWindow()
    {
        if (_inTray || WindowState == WindowState.Minimized || !IsVisible) ShowFromTray();
        else HideToTray();
    }

    /** 托盘菜单"退出"才是真退出 */
    private void ForceClose()
    {
        _forceClose = true;
        if (_tray != null) _tray.Visible = false;
        Close();
    }

    /** 托盘"上一首/下一首"(仅 host): 队列内循环, 不在队列则字典序(两端不循环) */
    private void SkipTrack(int dir)
    {
        if (!_hostActive || _curPath.Length == 0) return;
        string target;
        var i = _queue.IndexOf(_curPath);
        if (_queue.Count > 0 && i >= 0)
        {
            target = _queue[(i + dir + _queue.Count) % _queue.Count];
        }
        else
        {
            var list = _videos.Where(v => !v.Name.Contains("_merged"))
                .OrderBy(v => v.Path, StringComparer.Ordinal).Select(v => v.Path).ToList();
            var di = list.IndexOf(_curPath);
            if (di < 0) return;
            var ni = di + dir;
            if (ni < 0 || ni >= list.Count) return;
            target = list[ni];
        }
        LoadMedia(target);
        ProgPlay();
    }

    private void TrayPrev_Click(object sender, RoutedEventArgs e) => SkipTrack(-1);
    private void TrayPlay_Click(object sender, RoutedEventArgs e) => BtnPlay_Click(sender, e);
    private void TrayNext_Click(object sender, RoutedEventArgs e) => SkipTrack(1);
    private void TrayShow_Click(object sender, RoutedEventArgs e) => ShowFromTray();
    private void TrayExit_Click(object sender, RoutedEventArgs e) => ForceClose();
    private void BarPrev_Click(object sender, RoutedEventArgs e) => SkipTrack(-1);
    private void BarNext_Click(object sender, RoutedEventArgs e) => SkipTrack(1);

    /** 拦截关闭: 除托盘"退出"外, 一切关闭请求都改为最小化到托盘 */
    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_forceClose)
        {
            e.Cancel = true;
            HideToTray();
            return;
        }
        base.OnClosing(e);
    }

    // ★ 窗口圆角: Windows 11 DWM 原生圆角+阴影。AllowsTransparency 方案会杀死 HWND 视频(airspace),
    //   此 API 无副作用——Win10 上属性无效静默跳过, 视频渲染不受影响
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        try
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            var pref = 2;   // DWMWCP_ROUND
            DwmSetWindowAttribute(hwnd, 33 /* DWMWA_WINDOW_CORNER_PREFERENCE */, ref pref, sizeof(int));
        }
        catch { /* Win10 或异常则保持直角 */ }
    }

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    protected override void OnClosed(EventArgs e)
    {
        // ★ 先立旗: 关闭后 libvlc 事件/BeginInvoke 排队的回调仍在路上,
        //   它们若再读 _mp.IsPlaying 等(native 已释放)必触发 0xC0000005 硬崩溃
        _closed = true;
        _drift.Stop(); _graceTimer?.Stop();
        if (_mouseHook != IntPtr.Zero) UnhookWindowsHookEx(_mouseHook);
        _tray?.Dispose();
        _client.Dispose();
        // native 拆除挪后台: libvlc 礼貌关闭两条 HTTP 流要约 1s, 在 UI 线程上拖住窗口关闭。
        // 安全前提=_closed 旗已封死一切回调, 后台拆资源不会被任何路径重入
        Task.Run(() =>
        {
            try { _mp.Stop(); _mp.Dispose(); _libvlc.Dispose(); } catch { /* 半释放则跳过 */ }
        });
        base.OnClosed(e);
    }

    // ================= 连接 =================

    private static string KeyFile() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "YuriLive", "hostkey.txt");

    private static string LoadKey()
    {
        try { return File.ReadAllText(KeyFile()).Trim(); } catch { return ""; }
    }

    private void SaveKey(string key)
    {
        try { Directory.CreateDirectory(Path.GetDirectoryName(KeyFile())!); File.WriteAllText(KeyFile(), key); }
        catch { }
    }

    private void Connect()
    {
        var name = _key.Length > 0 ? "桌面端" : "桌面端-" + Random.Shared.Next(1000, 9999);
        _client.Connect(_key, name);
    }

    // 2026-11-24 修复: 回调在后台线程, 摸 UI 必须 Dispatcher.Invoke——
    // 此前 OnConnection 首行 TxtErr.Text 直接抛 InvalidOperationException,
    // 砸穿连接循环 Task, 表现=服务端见连接 open 但客户端永远"连接中…"
    private void OnConnection(bool open)
    {
        Dispatcher.Invoke(() =>
        {
            if (open) TxtErr.Text = "";
            UpdateFollowText();
        });
    }

    private void OnError(string msg)
    {
        Console.WriteLine("[yurilive] " + msg);
        Dispatcher.Invoke(() => TxtErr.Text = msg);   // 错误上标题栏, 不再静默
    }

    private void UpdateFollowText()
    {
        if (_closed) return;
        TxtFollow.Text = _hostLeft ? "主持人已离开" : _hostAway ? "主持人暂离"
            : _localPaused ? "已暂停" : _hostOnline || _key.Length == 0 ? "跟随中" : "重连中…";
        TxtRole.Text = _hostActive ? "主持人 · 你的播放即全场"
            : _roleHost ? "已下线 · 观众视角, 可上线接管" : "观众 · 跟随主持人";
        BtnHost.Visibility = _roleHost ? Visibility.Collapsed : Visibility.Visible;
        BtnUpDown.Visibility = _roleHost ? Visibility.Visible : Visibility.Collapsed;
        BtnUpDown.Content = _hostActive ? "暂离下线" : "上线接管";
        BtnPick.Visibility = _hostActive ? Visibility.Visible : Visibility.Collapsed;
        NavLibrary.Visibility = BtnPick.Visibility;
        if (_mp != null)
        {
            BtnPlay.Content = _mp.IsPlaying ? "❚❚" : "▶";
            TrayPlay.Content = BtnPlay.Content;
        }
        // guest 禁拖进度条: 进度权威在 host, 本地拖动只会跳变后又被同步拉回
        Seek.IsEnabled = _hostActive;
    }

    // ================= WS 事件 =================

    private void OnEvent(YuriEvent ev)
    {
        try
        {
            Dispatcher.Invoke(() =>
            {
            switch (ev)
            {
                case YuriEvent.Hello h:
                    _roleHost = h.Info.Role == "host";
                    // 密钥错误显形: 服务端把错误 key 静默降级为 guest, 协议无错误信号,
                    // 但"本地存了 key 却不是 host"<=等价于密钥错
                    if (_key.Length > 0 && !_roleHost)
                        TxtErr.Text = "密钥无效，已作为观众连接（删除 %AppData%\\YuriLive\\hostkey.txt 后重试）";
                    _hostActive = _roleHost && h.Info.Active;
                    _hostOnline = h.Info.HostOnline;
                    _queue = h.Info.Queue;
                    RebuildQueue();
                    StopGrace(); _hostAway = false;
                    if (_hostActive)
                    {
                        _hostLeft = false;
                        if (h.Info.State is { } st) TakeOver(st);
                    }
                    else if (h.Info.State is { } gst && gst.V.Length > 0)
                    {
                        _hostLeft = false;
                        _lastState = gst;
                        SyncToPlayer(force: true);
                    }
                    UpdateFollowText();
                    break;

                case YuriEvent.StateEv s when s.S.V.Length > 0:
                    if (_pendingRecover) { _pendingRecover = false; TakeOver(s.S); }
                    else if (_hostActive) ApplyHostEcho(s.S);
                    else { _lastState = s.S; SyncToPlayer(force: false); }
                    break;

                case YuriEvent.QueueEv q:
                    _queue = q.Items;
                    RebuildQueue();
                    break;

                case YuriEvent.CountEv c:
                    _viewers = Math.Max(1, c.N);
                    TxtViewers.Text = $"{_viewers} 在线";
                    break;

                case YuriEvent.HostActive:
                    _hostOnline = true; _hostAway = false; _hostLeft = false; StopGrace();
                    if (_roleHost && !_hostActive) { _hostActive = true; _pendingRecover = true; }
                    UpdateFollowText();
                    break;

                case YuriEvent.HostInactive:
                    if (_roleHost && _hostActive)
                    {
                        _hostActive = false;
                        ProgPause();
                        _localPaused = false;
                        UpdateFollowText();
                    }
                    break;

                case YuriEvent.HostGone:
                    _hostOnline = false;
                    if (!_hostActive)
                    {
                        _hostAway = true;
                        StartGrace();
                    }
                    UpdateFollowText();
                    break;
            }
            });
        }
        catch (Exception ex)
        {
            // 处理异常从此可见(此前会炸掉接收循环导致断连)
            Console.WriteLine($"[handler] {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}");
            File.AppendAllText(
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "YuriLive", "client.log"),
                $"[{DateTime.Now:HH:mm:ss.fff}] HANDLER ERR {ex.GetType().Name}: {ex.Message} | {ex.StackTrace}{Environment.NewLine}");
        }
    }

    private void StartGrace()
    {
        StopGrace();
        _graceTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
        _graceTimer.Tick += (s, e) =>
        {
            _graceTimer?.Stop();
            if (!_hostOnline)
            {
                _hostAway = false; _hostLeft = true;
                ProgPause();
                UpdateFollowText();
            }
        };
        _graceTimer.Start();
    }

    private void StopGrace() => _graceTimer?.Stop();

    // ================= 片库 =================

    private async Task LoadLibrary()
    {
        try
        {
            var json = await Http.GetStringAsync($"{API}/api/videos");
            using var doc = JsonDocument.Parse(json);
            var list = new List<(string, string)>();
            foreach (var f in doc.RootElement.GetProperty("files").EnumerateArray())
                list.Add((f.GetProperty("name").GetString() ?? "", f.GetProperty("path").GetString() ?? ""));
            _videos = list;
        }
        catch (Exception ex) { OnError("片库加载失败: " + ex.Message); }
    }

    // ================= 状态机 =================

    private double ExpectedPos(PlayerState s)
    {
        if (!s.Playing) return s.Pos;
        // _client.ClockOffset: pong+hb 双源采样中位数滤波, 不再用单次 pong 的裸值
        var exp = s.Pos + Math.Max(0, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + _client.ClockOffset - s.SrvTsMs) / 1000.0;
        var len = _mp.Length;
        if (len > 0) exp = Math.Min(exp, len / 1000.0 - 1);
        return exp;
    }

    private void SyncToPlayer(bool force)
    {
        var s = _lastState;
        if (s == null || s.V.Length == 0) return;
        if (_hostLeft || _hostAway)
        {
            _hostLeft = false; _hostAway = false; _hostOnline = true; StopGrace();
        }
        var exp = ExpectedPos(s);

        if (force || _curPath != s.V)
        {
            LoadMedia(s.V);
            if (s.Playing && !_localPaused) ProgPlay(); else ProgPause();
            if (exp > 0.5) _mp.Time = (long)(exp * 1000);
            return;
        }

        if (Math.Abs(_mp.Time / 1000.0 - exp) > TolS) _mp.Time = (long)(exp * 1000);
        if (s.Playing && !_mp.IsPlaying && !_localPaused) ProgPlay();
        if (!s.Playing && _mp.IsPlaying) ProgPause();
    }

    private static bool IsAudioFile(string p)
    {
        var ext = Path.GetExtension(p).ToLowerInvariant();
        return ext is ".flac" or ".mp3" or ".wav" or ".m4a" or ".aac" or ".ogg" or ".opus";
    }

    // 音频视图 = 纯音频文件 || 用户强制"仅音频模式"(看视频文件的音轨)
    private bool InAudioView => IsAudioFile(_curPath) || _audioOnly;

    private void ApplyViewMode()
    {
        var audio = InAudioView;
        AudioPane.Visibility = audio ? Visibility.Visible : Visibility.Collapsed;
        VideoView.Visibility = audio ? Visibility.Collapsed : Visibility.Visible;
        VideoPlaceholder.Visibility = Visibility.Collapsed;
        BtnMode.Content = audio ? "\uD83C\uDFAC" : "\uD83C\uDFB5";   // 🎬 / 🎵
        // 纯音频文件没有"画面"可切, 按钮只在视频文件时有存在价值
        BtnMode.Visibility = (_curPath.Length > 0 && !IsAudioFile(_curPath))
            ? Visibility.Visible : Visibility.Collapsed;
        TxtAudioTitle.Text = nameOf(_curPath);
        // 内嵌封面(flac/mp3 的 attached pic): 服务端 /cover 抽取+缓存。
        // 图片在音符上层: 加载成功自然盖住, 失败/无图渲染空白透出音符——Z 序回退, 无需事件
        AudioCover.Source = null;
        BarCover.Source = null;
        if (audio && _curPath.Length > 0)
        {
            var cover = new BitmapImage(new Uri($"{API}/cover/{Uri.EscapeDataString(_curPath)}"));
            AudioCover.Source = cover;
            BarCover.Source = cover;
        }
    }

    private void LoadMedia(string path)
    {
        _curPath = path;
        TxtNow.Text = path[(path.LastIndexOf('/') + 1)..];
        // 纯音频直通 /media/(无损零延迟); 视频文件在仅音频模式走 /audio/(服务端预抽的音轨)
        var prefix = InAudioView && !IsAudioFile(path) ? "/audio/" : "/media/";
        var url = $"{API}{prefix}{Uri.EscapeDataString(path)}";
        // 先 Stop 归位: 从 ended/playing 态直接塞 Media+Play, 指令会被 libvlc 静默丢弃,
        // 表现为"切歌后 host 自己停住" → 节流广播把 playing:false 带给全场 → client 跟着暂停
        _mp.Stop();
        _mp.Media = new Media(_libvlc, new Uri(url));
        ApplyViewMode();          // airspace: 视频画面/音乐视图由模式决定, 不再硬编码
        RebuildQueue();
    }

    private void ApplyHostEcho(PlayerState s)
    {
        var localBusy = _curPath.Length > 0 && _mp.Media != null;
        if (localBusy && s.V != _curPath) Delayed(HostSendState, 300);
        else { _curPath = s.V; TxtNow.Text = s.V[(s.V.LastIndexOf('/') + 1)..]; }
    }

    private void TakeOver(PlayerState s)
    {
        if (s.V.Length == 0) return;
        var localBusy = _curPath.Length > 0 && _mp.Media != null;
        if (localBusy && s.V != _curPath)
        {
            Delayed(HostSendState, 500);
            return;
        }
        _lastState = s;
        _hostLeft = false;
        LoadMedia(s.V);
        if (s.Playing) ProgPlay(); else ProgPause();
        _mp.Time = (long)(Math.Max(s.Pos, 0) * 1000);
        // 广播交给 Playing/Paused 事件: 缓冲中的误报 playing:false 会让全场 client 假暂停
    }

    private void DriftTick()
    {
        if (_closed) return;
        if (_hostActive)
        {
            if (!_seekPendingBroadcast) ThrottledSend();
            // 起播看门狗: 2.5s 前播了某曲, 至今无 Playing 也无 Paused(指令被丢) → Stop+Play 单次重试
            if (_playRetryAt > 0 && Environment.TickCount >= _playRetryAt)
            {
                _playRetryAt = 0;
                if (_mp.Media != null && !_mp.IsPlaying)
                {
                    _mp.Stop();
                    _progPlay = true;
                    _mp.Play();
                }
            }
            return;
        }
        SyncToPlayer(force: false);
        var s = _lastState;
        if (s == null) return;
        var shouldPlay = s.Playing && !_localPaused;
        if (shouldPlay && !_mp.IsPlaying) ProgPlay();
    }

    // ================= host 行为 =================

    private void HostSendState()
    {
        if (_closed) return;
        if (!_hostActive || _curPath.Length == 0) return;
        // 自然结束的瞬态(EndReached 到切歌之间)不广播"暂停"——
        // 这条假暂停会让 client 立即冻结/显示"主持人已暂停", 正是间歇性"client 暂停跟随"的元凶之一
        var len = _mp.Length;
        if (len > 0 && !_mp.IsPlaying && _mp.Time >= len - 800) return;
        _client.Send(new JsonObject
        {
            ["t"] = "state", ["v"] = _curPath,
            ["playing"] = _mp.IsPlaying, ["pos"] = _mp.Time / 1000.0
        });
    }

    private void ThrottledSend()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (now - _sendThrottle < 3000) return;
        _sendThrottle = now;
        HostSendState();
    }

    /** 点歌: 生成以所点项开头的旋转队列发服务端(循环语义), 然后本地播放 */
    private void PickAndPlay(string path)
    {
        var items = BuildQueueFrom(path);
        _client.Send(new JsonObject { ["t"] = "queue", ["items"] = new JsonArray(items.Select(i => (JsonNode)JsonValue.Create(i)!).ToArray()) });
        _queue = items;
        RebuildQueue();
        LoadMedia(path);
        ProgPlay();          // 广播交给 Playing 事件, 理由同上
    }

    /** 点歌生成队列: 只收"同文件夹"的条目——音乐是音乐, 直播是直播, 不同主播的文件夹互不掺和 */
    private List<string> BuildQueueFrom(string p)
    {
        var dir = p[..(p.LastIndexOf('/') + 1)];
        var list = _videos.Where(v => !v.Name.Contains("_merged") && v.Path.StartsWith(dir))
            .OrderBy(v => v.Path, StringComparer.Ordinal).ToList();
        var i = list.FindIndex(v => v.Path == p);
        var rotated = i >= 0 ? list.Skip(i).Concat(list.Take(i)).ToList() : list;
        return rotated.Select(v => v.Path).ToList();
    }

    private string? NextInQueue(string p)
    {
        var i = _queue.IndexOf(p);
        return _queue.Count > 0 && i >= 0 ? _queue[(i + 1) % _queue.Count] : null;
    }

    private string? DictNext(string p)
    {
        var list = _videos.Where(v => !v.Name.Contains("_merged")).OrderBy(v => v.Path, StringComparer.Ordinal).ToList();
        var i = list.FindIndex(v => v.Path == p);
        return i >= 0 && i + 1 < list.Count ? list[i + 1].Path : null;
    }

    /** 播完自动连播(host): 队列循环优先, 回退字典序 */
    private void OnEnded()
    {
        if (!_hostActive) return;
        var next = NextInQueue(_curPath) ?? DictNext(_curPath);
        if (next != null && next != _curPath)
        {
            LoadMedia(next);
            ProgPlay();      // 广播交给 Playing 事件: 真正出声才报 playing:true, 缓冲期 client 继续听旧曲尾巴
            _playRetryAt = Environment.TickCount + 2500;   // 起播看门狗: 防 Play 被静默丢弃
        }
        else HostSendState();
    }

    private void ProgPlay() { if (!_mp.IsPlaying) { _progPlay = true; _mp.Play(); } }
    private void ProgPause() { if (_mp.IsPlaying) { _progPause = true; _mp.Pause(); } }

    private static void Delayed(Action a, int ms) =>
        _ = Task.Run(async () => { await Task.Delay(ms); a(); });

    // ================= UI =================

    private void TitleBar_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || WindowState == WindowState.Maximized) return;
        if (e.ClickCount == 2) { Zoom_Click(sender, e); return; }
        DragMove();
    }

    private void Min_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void Zoom_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void Close_Click(object sender, RoutedEventArgs e) => HideToTray();   // 叉掉≠退出: 最小化到托盘

    private void BtnHost_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new HostKeyDialog(_key) { Owner = this };
        if (dlg.ShowDialog() == true && dlg.Key.Length > 0)
        {
            _key = dlg.Key;
            SaveKey(_key);
            Connect();
        }
    }

    private void BtnUpDown_Click(object sender, RoutedEventArgs e)
    {
        if (_hostActive)
        {
            ProgPause();
            _hostActive = false;
            _client.Send(new JsonObject { ["t"] = "host_down" });
        }
        else
        {
            _client.Send(new JsonObject { ["t"] = "host_up" });
        }
        UpdateFollowText();
    }

    private void BtnPick_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new LibraryDialog(_videos) { Owner = this };
        if (dlg.ShowDialog() == true && dlg.SelectedPath.Length > 0)
            PickAndPlay(dlg.SelectedPath);
    }

    /** 全局空格 = 播放/暂停(host 直控 / guest 暂停跟随), 焦点已被按钮 Focusable=False 隔离 */
    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Space) return;
        e.Handled = true;
        BtnPlay_Click(sender, e);
    }

    /** 音频/视频视图切换(纯本地行为, 不影响广播): 换源后续回原进度 */
    private void BtnMode_Click(object sender, RoutedEventArgs e)
    {
        if (_curPath.Length == 0) return;
        var t = _mp.Time;
        var wasPlaying = _mp.IsPlaying;
        _audioOnly = !_audioOnly;
        LoadMedia(_curPath);
        if (t > 0) _mp.Time = t;
        if (wasPlaying) ProgPlay();
        if (_hostActive) HostSendState();
    }

    private void BtnPlay_Click(object sender, RoutedEventArgs e)
    {
        if (_hostActive)
        {
            if (_mp.IsPlaying) _mp.Pause(); else _mp.Play();
        }
        else
        {
            _localPaused = !_localPaused;
            if (_localPaused) ProgPause();
            else SyncToPlayer(force: false);
            UpdateFollowText();
        }
    }

    // ================= 播放列表(全员可见, host 拖拽排序/点击切歌) =================

    private string nameOf(string p)
    {
        var t = _videos.Find(x => x.Path == p);
        return t.Name is { Length: > 0 } ? t.Name : p[(p.LastIndexOf('/') + 1)..];
    }

    /** 代码内置的 ↑ 按钮样式(与 XAML 的 QNextBtn 等效): 治"两文件版本不齐" */
    private static Style? _fallbackQNextStyle;
    private static Style BuildQNextStyle()
    {
        if (_fallbackQNextStyle != null) return _fallbackQNextStyle;
        var s = new Style(typeof(Button));
        s.Setters.Add(new Setter(Control.BackgroundProperty, Brushes.Transparent));
        s.Setters.Add(new Setter(Control.ForegroundProperty, DimBrush));
        s.Setters.Add(new Setter(Control.WidthProperty, 20.0));
        s.Setters.Add(new Setter(Control.HeightProperty, 20.0));
        s.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(0)));
        s.Setters.Add(new Setter(Control.FontSizeProperty, 11.0));
        s.Setters.Add(new Setter(Control.CursorProperty, Cursors.Hand));
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(5));
        var cp = new FrameworkElementFactory(typeof(ContentPresenter));
        cp.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        cp.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(cp);
        var template = new ControlTemplate(typeof(Button)) { VisualTree = border };
        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Control.BackgroundProperty, new SolidColorBrush(Color.FromRgb(0xFD, 0xEE, 0xF3))));
        hover.Setters.Add(new Setter(Control.ForegroundProperty, PinkBrush));
        template.Triggers.Add(hover);
        s.Setters.Add(new Setter(Control.TemplateProperty, template));
        return _fallbackQNextStyle = s;
    }

    private void RebuildQueue()
    {
        QueueList.Items.Clear();
        TxtQueueHeader.Visibility = _queue.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        QueueList.Visibility = TxtQueueHeader.Visibility;
        TxtQueueHeader.Text = $"播放列表（{_queue.Count}）";
        // XAML 样式优先, 缺失时用代码内置样式兜底——↑ 按钮不依赖文件对同步
        var upStyle = TryFindResource("QNextBtn") as Style ?? BuildQNextStyle();
        for (var i = 0; i < _queue.Count; i++)
        {
            var idx = i;   // for 循环闭包必须拷贝, 否则所有按钮共享最终值
            var p = _queue[i];
            var isCur = p == _curPath;
            var name = new TextBlock
            {
                Text = $"{i + 1}. {nameOf(p)}{(isCur ? " · 播放中" : "")}",
                Foreground = isCur ? PinkBrush : DimBrush,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            };
            // "下一首播放"(对齐 web 端 ↑): 把该项移到"正在播放"的下一位置
            var panel = new StackPanel { Orientation = Orientation.Horizontal };
            if (upStyle != null)
            {
                var up = new Button
                {
                    Content = "↑",
                    ToolTip = "下一首播放",
                    Style = upStyle,
                    Margin = new Thickness(0, 0, 6, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Visibility = _hostActive && !isCur ? Visibility.Visible : Visibility.Collapsed
                };
                up.Click += (_, _) => PlayNext(idx);
                panel.Children.Add(up);
            }
            panel.Children.Add(name);
            QueueList.Items.Add(new ListBoxItem { Tag = p, Content = panel });
        }
    }

    /** 下一首播放: 把第 i 项移到"正在播放"的下一位置(服务端权威+广播) */
    private void PlayNext(int i)
    {
        if (!_hostActive || i < 0 || i >= _queue.Count) return;
        var items = _queue.ToList();
        var cur = items.IndexOf(_curPath);
        var moved = items[i];
        items.RemoveAt(i);
        items.Insert(cur < 0 ? 0 : (i < cur ? cur : cur + 1), moved);
        _queue = items;
        SendQueue();
        RebuildQueue();
    }

    private void SendQueue()
    {
        _client.Send(new JsonObject { ["t"] = "queue",
            ["items"] = new JsonArray(_queue.Select(i => (JsonNode)JsonValue.Create(i)!).ToArray()) });
    }

    private int IndexFromSource(DependencyObject? src)
    {
        while (src != null && src is not ListBoxItem)
            src = VisualTreeHelper.GetParent(src) ?? (src as FrameworkElement)?.Parent as DependencyObject;
        return src is ListBoxItem item
            ? QueueList.ItemContainerGenerator.IndexFromContainer(item) : -1;
    }

    private void QueueList_MouseDown(object sender, MouseButtonEventArgs e)
    {
        _suppressClick = false;
        _queueDragging = false;
        // 按在 ↑ 按钮上不算拖拽起点(点击按钮有自己的语义)
        _queueDragSrc = e.OriginalSource is Button ? -1 : IndexFromSource(e.OriginalSource as DependencyObject);
        _queueDownPos = e.GetPosition(null);
    }

    private void QueueList_MouseMove(object sender, MouseEventArgs e)
    {
        if (_queueDragSrc < 0 || _queueDragging || !_hostActive
            || e.LeftButton != MouseButtonState.Pressed) return;
        var p = e.GetPosition(null);
        if (Math.Abs(p.X - _queueDownPos.X) < 4 && Math.Abs(p.Y - _queueDownPos.Y) < 4) return;
        _queueDragging = true;
        DragDrop.DoDragDrop(QueueList, _queue[_queueDragSrc], DragDropEffects.Move);
    }

    private void QueueList_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = _hostActive ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
        // 原生 DoDragDrop 期间系统禁用鼠标滚轮 → 拖到列表上下边缘 36px 区域自动滚动
        if (!_hostActive) return;
        var p = e.GetPosition(QueueList);
        const double zone = 36;
        if (p.Y >= zone && p.Y <= QueueList.ActualHeight - zone) return;
        _queueSv ??= FindVisualChild<ScrollViewer>(QueueList);
        if (_queueSv == null) return;
        if (p.Y < zone) _queueSv.LineUp();
        else _queueSv.LineDown();
    }

    private static T? FindVisualChild<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var c = VisualTreeHelper.GetChild(root, i);
            if (c is T t) return t;
            var f = FindVisualChild<T>(c);
            if (f != null) return f;
        }
        return null;
    }

    private void QueueList_Drop(object sender, DragEventArgs e)
    {
        if (_queueDragging) _suppressClick = true;   // 刚完成拖拽, 随后的 MouseUp 不算点击
        _queueDragging = false;
        var src = _queueDragSrc;
        _queueDragSrc = -1;
        if (!_hostActive || src < 0) return;
        var target = IndexFromSource(e.OriginalSource as DependencyObject);
        if (target < 0 || target == src) return;
        var items = _queue.ToList();
        var moved = items[src];
        items.RemoveAt(src);
        items.Insert(src < target ? target - 1 : target, moved);
        _queue = items;
        SendQueue();
        RebuildQueue();
    }

    private void QueueList_Up(object sender, MouseButtonEventArgs e)
    {
        // 单击不再切歌(易误触), 切歌走 MouseDoubleClick
        var wasDrag = _queueDragging;
        _queueDragSrc = -1;
        _queueDragging = false;
        if (wasDrag || _suppressClick) _suppressClick = false;
    }

    /** 双击切歌(仅 host): 单击只选中, 防误触 */
    private void QueueList_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (!_hostActive) return;
        var idx = IndexFromSource(e.OriginalSource as DependencyObject);
        if (idx < 0 || idx >= _queue.Count) return;
        LoadMedia(_queue[idx]);
        ProgPlay();
    }

    // ---- 音量 ----

    private void Vol_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_mp == null) return;
        _mp.Volume = (int)e.NewValue;
        if (_mp.Volume > 0 && _muted) { _muted = false; BtnMute.Content = "🔊"; }
    }

    private void Vol_DragStart(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is System.Windows.Controls.Primitives.Thumb) { _volDragging = true; return; }
        JumpTo(Vol, e);
        _volDragging = true;
        Vol.CaptureMouse();
    }

    private void Vol_DragMove(object sender, MouseEventArgs e)
    {
        if (_volDragging && e.LeftButton == MouseButtonState.Pressed
            && e.OriginalSource is not System.Windows.Controls.Primitives.Thumb)
            JumpTo(Vol, e);
    }

    private void Vol_DragEnd(object sender, MouseEventArgs e)
    {
        if (!_volDragging) return;
        _volDragging = false;
        Vol.ReleaseMouseCapture();
        _mp.Volume = (int)Vol.Value;
        if (_muted) { _muted = false; BtnMute.Content = "🔊"; }
    }

    private void BtnMute_Click(object sender, RoutedEventArgs e)
    {
        // 读改写必须走本地权威: 快速双击时 libvlc 的 get 可能还是旧值, 直接读它会状态错乱
        _muted = !_muted;
        _mp.Mute = _muted;
        BtnMute.Content = _muted ? "🔇" : "🔊";
    }

    // ---- 进度 ----

    // libvlc TimeChanged 每秒触发多次, 节流 200ms 再刷 UI, 防 Dispatcher 队列堆积
    private long _lastUiTick;
    private void ThrottleUi(Action a)
    {
        var now = Environment.TickCount;
        if (now - _lastUiTick < 200) return;
        _lastUiTick = now;
        Dispatcher.BeginInvoke(a);
    }

    private void UpdateProgress()
    {
        if (_closed) return;
        if (_seekDragging) return;
        var pos = _mp.Time / 1000.0;
        var len = _mp.Length / 1000.0;
        Seek.Value = len > 0 ? pos / len * Seek.Maximum : 0;
        TxtTime.Text = $"{Fmt(pos)} / {Fmt(len)}";
    }

    private static string Fmt(double s)
    {
        if (s < 0 || double.IsNaN(s)) return "--:--";
        var i = (int)s;
        return $"{i / 60:D2}:{i % 60:D2}";
    }

    private void Seek_DragStart(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is System.Windows.Controls.Primitives.Thumb) { _seekDragging = true; return; }
        JumpTo(Seek, e);
        _seekDragging = true;
        Seek.CaptureMouse();
    }

    private void Seek_DragMove(object sender, MouseEventArgs e)
    {
        if (_seekDragging && e.LeftButton == MouseButtonState.Pressed
            && e.OriginalSource is not System.Windows.Controls.Primitives.Thumb)
            JumpTo(Seek, e);
    }

    private void Seek_DragEnd(object sender, MouseEventArgs e)
    {
        if (!_seekDragging) return;
        _seekDragging = false;
        Seek.ReleaseMouseCapture();
        var len = _mp.Length;
        if (len > 0)
        {
            _mp.Time = (long)(Seek.Value / Seek.Maximum * len);
            // ★ 不在此立即广播: libvlc seek 落点+重缓冲要 1~2s, 此刻报出去 client 会提前跳变并领先 host;
            //   等 Playing 事件(真实恢复出声)再广播。暂停态 seek 无事件 → 1.5s 兜底
            if (_hostActive)
            {
                _seekPendingBroadcast = true;
                Delayed(() =>
                {
                    if (_seekPendingBroadcast) { _seekPendingBroadcast = false; HostSendState(); }
                }, 1500);
            }
        }
    }

    /** 点击轨道跳转: 按点击点横坐标比例直接置 Value(松手时统一生效) */
    private static void JumpTo(Slider s, MouseEventArgs e)
    {
        var p = e.GetPosition(s);
        var ratio = Math.Min(1, Math.Max(0, p.X / s.ActualWidth));
        s.Value = s.Minimum + ratio * (s.Maximum - s.Minimum);
    }
}