using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Windows.Devices.Enumeration;

ApplicationConfiguration.Initialize();

var config = ConfigLoader.Load(args);
if (config is null || config.Targets.Count == 0)
{
    MessageBox.Show(
        "설정(kmbridge.json 또는 CLI 인자)을 찾을 수 없습니다.\n\n" +
        "KmBridge.exe 와 같은 폴더에 kmbridge.json 을 두거나\n" +
        "--role host|client --peer <IP1>,<IP2> 인자를 전달하세요.",
        "KmBridge",
        MessageBoxButtons.OK,
        MessageBoxIcon.Warning);
    return;
}

using var udp = new UdpClient(config.Port);
const int SIO_UDP_CONNRESET = -1744830452;
udp.Client.IOControl((IOControlCode)SIO_UDP_CONNRESET, [0, 0, 0, 0], null);

using var trayApp = new TrayAppContext(config, udp, args);
Application.Run(trayApp);

// ==========================================
// 1. 설정 로더 (1:N Targets + 기존 PeerIps 호환)
// ==========================================
static class ConfigLoader
{
    public static ResolvedConfig? Load(string[] args)
    {
        var argsMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < args.Length - 1; i += 2)
        {
            if (args[i].StartsWith("--"))
                argsMap[args[i][2..]] = args[i + 1];
        }

        FileConfig? fileCfg = null;
        string cfgPath = Path.Combine(AppContext.BaseDirectory, "kmbridge.json");
        if (File.Exists(cfgPath))
        {
            try
            {
                fileCfg = JsonSerializer.Deserialize<FileConfig>(
                    File.ReadAllText(cfgPath),
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            }
            catch { }
        }

        string? role = argsMap.GetValueOrDefault("role") ?? fileCfg?.Role;
        if (string.IsNullOrWhiteSpace(role))
            return null;

        if (!role.Equals("host", StringComparison.OrdinalIgnoreCase) &&
            !role.Equals("client", StringComparison.OrdinalIgnoreCase))
            return null;

        int port = argsMap.TryGetValue("port", out var pStr) && int.TryParse(pStr, out var p)
            ? p
            : (fileCfg?.Port is > 0 ? fileCfg.Port : 49150);

        int controlPort = argsMap.TryGetValue("control-port", out var cpStr) && int.TryParse(cpStr, out var cp)
            ? cp
            : (fileCfg?.ControlPort is > 0 ? fileCfg.ControlPort : 49151);

        string btName = argsMap.GetValueOrDefault("bt-name")
            ?? (!string.IsNullOrWhiteSpace(fileCfg?.BtName) ? fileCfg.BtName : "M1300Q");

        var targets = new List<ResolvedTarget>();

        if (argsMap.TryGetValue("peer", out var cliPeers))
        {
            var ips = ParseIps(cliPeers.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), port);
            if (ips.Length > 0)
                targets.Add(new ResolvedTarget("B-PC", ips, btName));
        }
        else if (fileCfg?.Targets is { Count: > 0 })
        {
            foreach (var t in fileCfg.Targets)
            {
                if (t.Ips is null || t.Ips.Count == 0) continue;
                var ips = ParseIps(t.Ips, port);
                if (ips.Length == 0) continue;
                string name = string.IsNullOrWhiteSpace(t.Name) ? $"PC-{targets.Count + 1}" : t.Name.Trim();
                string tBt = string.IsNullOrWhiteSpace(t.BtName) ? btName : t.BtName.Trim();
                targets.Add(new ResolvedTarget(name, ips, tBt));
            }
        }
        else
        {
            List<string> rawIps = [];
            if (fileCfg?.PeerIps is { Count: > 0 })
                rawIps.AddRange(fileCfg.PeerIps);
            if (!string.IsNullOrWhiteSpace(fileCfg?.PeerIp) && !rawIps.Contains(fileCfg.PeerIp))
                rawIps.Add(fileCfg.PeerIp);

            var ips = ParseIps(rawIps, port);
            if (ips.Length > 0)
                targets.Add(new ResolvedTarget(role.Equals("host", StringComparison.OrdinalIgnoreCase) ? "B-PC" : "A-PC", ips, btName));
        }

        return new ResolvedConfig(role.ToLowerInvariant(), targets, port, controlPort, btName);
    }

    private static IPEndPoint[] ParseIps(IEnumerable<string> rawIps, int port)
    {
        var list = new List<IPEndPoint>();
        foreach (var ipStr in rawIps)
        {
            if (IPAddress.TryParse(ipStr.Trim(), out var ip))
                list.Add(new IPEndPoint(ip, port));
        }
        return [.. list];
    }
}

record TargetConfig(string? Name, List<string>? Ips, string? BtName);
record FileConfig(string? Role, string? PeerIp, List<string>? PeerIps, List<TargetConfig>? Targets, int Port = 49150, int ControlPort = 49151, string BtName = "M1300Q");
record ResolvedTarget(string Name, IPEndPoint[] EndPoints, string BtName);
record ResolvedConfig(string Role, List<ResolvedTarget> Targets, int Port, int ControlPort, string BtName);

// ==========================================
// 2. 트레이 UI 컨텍스트 + 로컬 HTTP 제어 서버
// ==========================================
sealed class TrayAppContext : ApplicationContext
{
    private readonly NotifyIcon _notifyIcon;
    private readonly ToolStripMenuItem _statusItem;
    private readonly ToolStripMenuItem _pathItem;
    private readonly ToolStripMenuItem _startItem;
    private readonly ToolStripMenuItem _stopItem;
    private readonly ToolStripMenuItem? _releaseItem;
    private readonly System.Windows.Forms.Timer _uiTimer;

    private readonly Icon _iconPaused;
    private readonly Icon _iconOffline;
    private readonly Icon _iconOnline;
    private readonly Icon _iconRemote;

    private readonly string[] _args;
    private readonly UdpClient _udp;
    private MultiPeerManager _peerManager;
    private IBridgeAgent _agent;
    private readonly string _roleLabel;
    private readonly LocalControlServer? _controlServer;

    public TrayAppContext(ResolvedConfig config, UdpClient udp, string[] args)
    {
        _args = args;
        _udp = udp;
        _roleLabel = config.Role == "host" ? "HOST (A PC)" : "CLIENT";

        _iconPaused = CreateBadgeIcon(Color.FromArgb(140, 140, 140));
        _iconOffline = CreateBadgeIcon(Color.FromArgb(220, 65, 65));
        _iconOnline = CreateBadgeIcon(Color.FromArgb(40, 180, 99));
        _iconRemote = CreateBadgeIcon(Color.FromArgb(45, 135, 245));

        _peerManager = new MultiPeerManager(udp, config.Targets);
        _agent = config.Role == "host"
            ? new HostAgent(udp, _peerManager)
            : new ClientAgent(udp, _peerManager, config.BtName);

        _statusItem = new ToolStripMenuItem("상태: 초기화 중...") { Enabled = false };
        _pathItem = new ToolStripMenuItem("대상: 확인 중...") { Enabled = false };
        _startItem = new ToolStripMenuItem("실행", null, (_, _) => StartBridge());
        _stopItem = new ToolStripMenuItem("중지", null, (_, _) => StopBridge());

        var menu = new ContextMenuStrip();
        menu.Items.Add(new ToolStripMenuItem($"KmBridge [{_roleLabel}]") { Enabled = false });
        menu.Items.Add(_statusItem);
        menu.Items.Add(_pathItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_startItem);
        menu.Items.Add(_stopItem);

        if (config.Role == "host")
        {
            _releaseItem = new ToolStripMenuItem("강제 로컬 복귀", null, (_, _) => (_agent as HostAgent)?.ForceLocal());
            menu.Items.Add(_releaseItem);
        }

        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("종료", null, (_, _) => ExitApp()));

        _notifyIcon = new NotifyIcon
        {
            Icon = _iconOffline,
            ContextMenuStrip = menu,
            Visible = true,
            Text = $"KmBridge [{_roleLabel}]"
        };

        _notifyIcon.DoubleClick += (_, _) =>
        {
            if (_agent.IsRunning) StopBridge();
            else StartBridge();
        };

        _uiTimer = new System.Windows.Forms.Timer { Interval = 500 };
        _uiTimer.Tick += (_, _) => RefreshUi();
        _uiTimer.Start();

        // Host 모드일 때 Hub 앱과 연동하기 위한 로컬 HTTP 제어 서버 시작
        if (config.Role == "host")
        {
            _controlServer = new LocalControlServer(
                config.ControlPort,
                () => GetStatusSnapshot(),
                () => RunOnUi(() => StartBridge()),
                () => RunOnUi(() => StopBridge()),
                () => RunOnUi(() => (_agent as HostAgent)?.ForceLocal()),
                () => RunOnUi(() => ReloadConfig()));
            _controlServer.Start();
        }

        StartBridge();
    }

    private void RunOnUi(Action action)
    {
        if (_notifyIcon.ContextMenuStrip is { IsHandleCreated: true } menu)
            menu.BeginInvoke(action);
        else
            action();
    }

    private object GetStatusSnapshot() => new
    {
        running = _agent.IsRunning,
        remoteMode = _agent.IsActiveBridge,
        activeTarget = _peerManager.ActiveTargetName,
        targets = _peerManager.GetSnapshots()
    };

    private void ReloadConfig()
    {
        var nextCfg = ConfigLoader.Load(_args);
        if (nextCfg is null || nextCfg.Targets.Count == 0) return;

        bool wasRunning = _agent.IsRunning;
        _agent.Stop();
        _agent.Dispose();
        _peerManager.Dispose();

        _peerManager = new MultiPeerManager(_udp, nextCfg.Targets);
        _agent = nextCfg.Role == "host"
            ? new HostAgent(_udp, _peerManager)
            : new ClientAgent(_udp, _peerManager, nextCfg.BtName);

        if (wasRunning) _agent.Start();
        RefreshUi();
    }

    private void StartBridge()
    {
        _agent.Start();
        RefreshUi();
    }

    private void StopBridge()
    {
        _agent.Stop();
        RefreshUi();
    }

    private void RefreshUi()
    {
        bool running = _agent.IsRunning;
        bool anyAlive = _peerManager.IsAnyAlive;
        bool activeBridge = _agent.IsActiveBridge;

        _startItem.Enabled = !running;
        _stopItem.Enabled = running;
        if (_releaseItem is not null)
            _releaseItem.Enabled = running && activeBridge;

        string statusText;
        Icon targetIcon;

        if (!running)
        {
            statusText = "중지됨";
            targetIcon = _iconPaused;
        }
        else if (activeBridge)
        {
            statusText = _agent.ActiveDescription;
            targetIcon = _iconRemote;
        }
        else if (anyAlive)
        {
            statusText = "연결됨 (대기)";
            targetIcon = _iconOnline;
        }
        else
        {
            statusText = "상대 PC 미연결";
            targetIcon = _iconOffline;
        }

        var activeTarget = _peerManager.ActiveTarget;
        string pathText = activeTarget.IsAlive
            ? $"{activeTarget.Name}: {activeTarget.ActivePeer.Address}"
            : $"{activeTarget.Name}: {activeTarget.ActivePeer.Address} (대기)";

        _statusItem.Text = $"상태: {statusText}";
        _pathItem.Text = $"대상: {pathText}";

        if (!ReferenceEquals(_notifyIcon.Icon, targetIcon))
            _notifyIcon.Icon = targetIcon;

        string tip = $"KmBridge [{(_roleLabel.StartsWith("HOST") ? "A" : "B")}] {statusText} | {pathText}";
        _notifyIcon.Text = tip.Length > 60 ? tip[..60] : tip;
    }

    private void ExitApp()
    {
        _uiTimer.Stop();
        _controlServer?.Dispose();
        _agent.Stop();
        _agent.Dispose();
        _peerManager.Dispose();
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _iconPaused.Dispose();
        _iconOffline.Dispose();
        _iconOnline.Dispose();
        _iconRemote.Dispose();
        Application.Exit();
    }

    private static Icon CreateBadgeIcon(Color color)
    {
        using var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);

        using var bgBrush = new SolidBrush(Color.FromArgb(32, 36, 44));
        g.FillEllipse(bgBrush, 1, 1, 30, 30);

        using var dotBrush = new SolidBrush(color);
        g.FillEllipse(dotBrush, 6, 6, 20, 20);

        using var borderPen = new Pen(Color.White, 2f);
        g.DrawEllipse(borderPen, 2, 2, 28, 28);

        return Icon.FromHandle(bmp.GetHicon());
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _uiTimer.Dispose();
            _notifyIcon.Dispose();
        }
        base.Dispose(disposing);
    }
}

sealed class LocalControlServer : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly Func<object> _getStatus;
    private readonly Action _start;
    private readonly Action _stop;
    private readonly Action _release;
    private readonly Action _reload;
    private readonly CancellationTokenSource _cts = new();

    public LocalControlServer(int port, Func<object> getStatus, Action start, Action stop, Action release, Action reload)
    {
        _getStatus = getStatus;
        _start = start;
        _stop = stop;
        _release = release;
        _reload = reload;
        _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
    }

    public void Start()
    {
        try
        {
            _listener.Start();
            _ = Task.Run(async () =>
            {
                while (!_cts.IsCancellationRequested)
                {
                    try
                    {
                        var ctx = await _listener.GetContextAsync();
                        HandleRequest(ctx);
                    }
                    catch { break; }
                }
            });
        }
        catch { /* 포트 충돌 시 트레이 단독 모드로 계속 동작 */ }
    }

    private void HandleRequest(HttpListenerContext ctx)
    {
        try
        {
            string path = ctx.Request.Url?.AbsolutePath ?? "/";
            string method = ctx.Request.HttpMethod;

            object payload = (method, path) switch
            {
                ("GET", "/status") => _getStatus(),
                ("POST", "/start") => Exec(_start),
                ("POST", "/stop") => Exec(_stop),
                ("POST", "/release") => Exec(_release),
                ("POST", "/reload") => Exec(_reload),
                _ => new { ok = false, error = "Not Found" }
            };

            byte[] json = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = "application/json; charset=utf-8";
            ctx.Response.OutputStream.Write(json, 0, json.Length);
            ctx.Response.Close();
        }
        catch
        {
            try { ctx.Response.Close(); } catch { }
        }
    }

    private static object Exec(Action action)
    {
        action();
        return new { ok = true };
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _listener.Stop(); _listener.Close(); } catch { }
        _cts.Dispose();
    }
}

interface IBridgeAgent : IDisposable
{
    bool IsRunning { get; }
    bool IsActiveBridge { get; }
    string ActiveDescription { get; }
    void Start();
    void Stop();
}

// ==========================================
// 3. 공통 패킷 및 1:N 다중 IP 폴백 관리자
// ==========================================
static class PacketType
{
    public const byte KeyEvent = 0x01;
    public const byte Takeover = 0x02;
    public const byte Release  = 0x03;
    public const byte Ping     = 0x04;
    public const byte Pong     = 0x05;
}

sealed class TargetRoute
{
    public string Name { get; }
    public IPEndPoint[] EndPoints { get; }
    private readonly long[] _lastAliveTicks;
    private int _activeIndex = 0;
    private const long AliveTimeoutMs = 6000;

    public TargetRoute(string name, IPEndPoint[] endPoints)
    {
        Name = name;
        EndPoints = endPoints;
        _lastAliveTicks = new long[endPoints.Length];
    }

    public IPEndPoint ActivePeer => EndPoints[_activeIndex];

    public bool IsAlive
    {
        get
        {
            long now = Environment.TickCount64;
            for (int i = 0; i < EndPoints.Length; i++)
            {
                if (_lastAliveTicks[i] > 0 && (now - _lastAliveTicks[i]) < AliveTimeoutMs)
                    return true;
            }
            return false;
        }
    }

    public bool ContainsAddress(IPAddress addr)
        => EndPoints.Any(ep => ep.Address.Equals(addr));

    public bool MarkAlive(IPAddress addr, long now)
    {
        bool matched = false;
        for (int i = 0; i < EndPoints.Length; i++)
        {
            if (EndPoints[i].Address.Equals(addr))
            {
                _lastAliveTicks[i] = now;
                matched = true;
                break;
            }
        }
        if (matched) SelectBestPeer(now);
        return matched;
    }

    public void SelectBestPeer(long now)
    {
        int best = 0;
        for (int i = 0; i < EndPoints.Length; i++)
        {
            if (_lastAliveTicks[i] > 0 && (now - _lastAliveTicks[i]) < AliveTimeoutMs)
            {
                best = i;
                break;
            }
        }
        _activeIndex = best;
    }
}

sealed class MultiPeerManager : IDisposable
{
    private readonly UdpClient _udp;
    private readonly List<TargetRoute> _routes;
    private readonly CancellationTokenSource _cts = new();
    private int _activeTargetIndex = 0;

    public MultiPeerManager(UdpClient udp, List<ResolvedTarget> targets)
    {
        _udp = udp;
        _routes = targets.Select(t => new TargetRoute(t.Name, t.EndPoints)).ToList();
        StartHealthCheckLoop();
    }

    public TargetRoute ActiveTarget => _routes[_activeTargetIndex];
    public string ActiveTargetName => _routes[_activeTargetIndex].Name;
    public bool IsAnyAlive => _routes.Any(r => r.IsAlive);

    public int FindTargetIndex(IPAddress addr)
    {
        for (int i = 0; i < _routes.Count; i++)
        {
            if (_routes[i].ContainsAddress(addr))
                return i;
        }
        return -1;
    }

    public void SetActiveTarget(int index)
    {
        if (index >= 0 && index < _routes.Count)
            _activeTargetIndex = index;
    }

    public void MarkAlive(IPAddress addr)
    {
        long now = Environment.TickCount64;
        foreach (var r in _routes)
            r.MarkAlive(addr, now);
    }

    public void SendToActive(ReadOnlySpan<byte> data)
    {
        try { _udp.Send(data, _routes[_activeTargetIndex].ActivePeer); }
        catch { }
    }

    public void SendControlToAll(byte signal)
    {
        Span<byte> pkt = stackalloc byte[1] { signal };
        foreach (var r in _routes)
        {
            foreach (var ep in r.EndPoints)
            {
                try
                {
                    _udp.Send(pkt, ep);
                    _udp.Send(pkt, ep);
                }
                catch { }
            }
        }
    }

    public void SendPong(IPEndPoint remote)
    {
        try
        {
            Span<byte> pkt = stackalloc byte[1] { PacketType.Pong };
            _udp.Send(pkt, remote);
        }
        catch { }
    }

    public object[] GetSnapshots() => _routes.Select((r, idx) => new
    {
        name = r.Name,
        isActiveTarget = idx == _activeTargetIndex,
        alive = r.IsAlive,
        activeIp = r.ActivePeer.Address.ToString(),
        ips = r.EndPoints.Select(e => e.Address.ToString()).ToArray()
    }).ToArray();

    private void StartHealthCheckLoop()
    {
        _ = Task.Run(async () =>
        {
            byte[] ping = [PacketType.Ping];
            while (!_cts.IsCancellationRequested)
            {
                foreach (var r in _routes)
                {
                    foreach (var ep in r.EndPoints)
                    {
                        try { await _udp.SendAsync(ping, ep); }
                        catch { }
                    }
                }

                try { await Task.Delay(2000, _cts.Token); }
                catch (OperationCanceledException) { break; }

                long now = Environment.TickCount64;
                foreach (var r in _routes)
                    r.SelectBestPeer(now);
            }
        });
    }

    public void Dispose()
    {
        _cts.Cancel();
        _cts.Dispose();
    }
}

// ==========================================
// 4. A PC (Host: 1:N 키보드 훅 + 마우스 복귀 감지)
// ==========================================
sealed class HostAgent : IBridgeAgent
{
    private readonly UdpClient _udp;
    private readonly MultiPeerManager _peers;
    private readonly CancellationTokenSource _cts = new();

    private volatile bool _running = false;
    private volatile bool _remoteMode = false;
    private long _remoteEnteredTick = 0;

    private readonly Native.HookProc _kbdProc;
    private readonly Native.HookProc _mouseProc;
    private IntPtr _kbdHookId = IntPtr.Zero;
    private IntPtr _mouseHookId = IntPtr.Zero;

    public bool IsRunning => _running;
    public bool IsActiveBridge => _remoteMode;
    public string ActiveDescription => $"원격 입력 중 ({_peers.ActiveTargetName})";

    public HostAgent(UdpClient udp, MultiPeerManager peers)
    {
        _udp = udp;
        _peers = peers;
        _kbdProc = KeyboardHookCallback;
        _mouseProc = MouseHookCallback;
        StartReceiveLoop();
    }

    public void Start()
    {
        if (_running) return;

        using var curProcess = Process.GetCurrentProcess();
        using var curModule = curProcess.MainModule!;
        IntPtr hMod = Native.GetModuleHandle(curModule.ModuleName);

        _kbdHookId = Native.SetWindowsHookEx(Native.WH_KEYBOARD_LL, _kbdProc, hMod, 0);
        _mouseHookId = Native.SetWindowsHookEx(Native.WH_MOUSE_LL, _mouseProc, hMod, 0);
        _running = _kbdHookId != IntPtr.Zero && _mouseHookId != IntPtr.Zero;
    }

    public void Stop()
    {
        if (!_running) return;
        _running = false;
        SetRemoteMode(false);

        if (_kbdHookId != IntPtr.Zero)
        {
            Native.UnhookWindowsHookEx(_kbdHookId);
            _kbdHookId = IntPtr.Zero;
        }
        if (_mouseHookId != IntPtr.Zero)
        {
            Native.UnhookWindowsHookEx(_mouseHookId);
            _mouseHookId = IntPtr.Zero;
        }
    }

    public void ForceLocal() => SetRemoteMode(false);

    private void StartReceiveLoop()
    {
        _ = Task.Run(async () =>
        {
            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    var res = await _udp.ReceiveAsync(_cts.Token);
                    if (res.Buffer.Length == 0) continue;

                    byte type = res.Buffer[0];
                    _peers.MarkAlive(res.RemoteEndPoint.Address);

                    if (type == PacketType.Ping)
                    {
                        _peers.SendPong(res.RemoteEndPoint);
                    }
                    else if (_running && type == PacketType.Takeover)
                    {
                        int idx = _peers.FindTargetIndex(res.RemoteEndPoint.Address);
                        if (idx >= 0)
                        {
                            // 다른 Client에서 Takeover가 오면 이전 Client의 modifier 키 해제 후 전환
                            if (_remoteMode && _peers.ActiveTargetName != _peers.GetSnapshots().Length.ToString())
                                ReleaseRemoteModifiers();

                            _peers.SetActiveTarget(idx);
                            SetRemoteMode(true);
                        }
                    }
                    else if (_running && type == PacketType.Release && _remoteMode)
                    {
                        int idx = _peers.FindTargetIndex(res.RemoteEndPoint.Address);
                        if (idx >= 0 && _peers.ActiveTarget.ContainsAddress(res.RemoteEndPoint.Address))
                            SetRemoteMode(false);
                    }
                }
                catch (OperationCanceledException) { break; }
                catch (SocketException) { }
                catch { }
            }
        });
    }

    private void SetRemoteMode(bool enable)
    {
        _remoteMode = enable;
        if (enable)
            _remoteEnteredTick = Environment.TickCount64;
        else
            ReleaseRemoteModifiers();
    }

    private void ReleaseRemoteModifiers()
    {
        ushort[] mods = [0xA0, 0xA1, 0xA2, 0xA3, 0xA4, 0xA5, 0x5B, 0x5C];
        foreach (var vk in mods)
            SendKeyPacket(vk, 0, 0x80);
    }

    private IntPtr KeyboardHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && _running && _remoteMode)
        {
            var kbd = Marshal.PtrToStructure<Native.KBDLLHOOKSTRUCT>(lParam);
            if ((kbd.flags & 0x10) == 0)
            {
                bool ctrl = (Native.GetAsyncKeyState(0x11) & 0x8000) != 0;
                bool alt = (Native.GetAsyncKeyState(0x12) & 0x8000) != 0;
                if (ctrl && alt && kbd.vkCode == 0x24 && (kbd.flags & 0x80) == 0)
                {
                    SetRemoteMode(false);
                    return (IntPtr)1;
                }

                SendKeyPacket((ushort)kbd.vkCode, (ushort)kbd.scanCode, kbd.flags);
                return (IntPtr)1;
            }
        }
        return Native.CallNextHookEx(_kbdHookId, nCode, wParam, lParam);
    }

    private IntPtr MouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && _running && _remoteMode)
        {
            if (Environment.TickCount64 - _remoteEnteredTick > 350)
            {
                var mouse = Marshal.PtrToStructure<Native.MSLLHOOKSTRUCT>(lParam);
                if ((mouse.flags & 0x01) == 0)
                    SetRemoteMode(false);
            }
        }
        return Native.CallNextHookEx(_mouseHookId, nCode, wParam, lParam);
    }

    private void SendKeyPacket(ushort vk, ushort scan, uint flags)
    {
        Span<byte> buf = stackalloc byte[9];
        buf[0] = PacketType.KeyEvent;
        BitConverter.TryWriteBytes(buf[1..3], vk);
        BitConverter.TryWriteBytes(buf[3..5], scan);
        BitConverter.TryWriteBytes(buf[5..9], flags);
        _peers.SendToActive(buf);
    }

    public void Dispose()
    {
        Stop();
        _cts.Cancel();
        _cts.Dispose();
    }
}

// ==========================================
// 5. Client PC (BT 연결 감시 + SendInput 주입)
// ==========================================
sealed class ClientAgent : IBridgeAgent
{
    private readonly UdpClient _udp;
    private readonly MultiPeerManager _peers;
    private readonly string _btNameFilter;
    private readonly CancellationTokenSource _cts = new();

    private readonly Dictionary<string, bool> _btStates = new();
    private readonly Dictionary<string, string> _idToName = new();
    private DeviceWatcher? _watcher;

    private volatile bool _running = false;
    private volatile bool _btConnected = false;

    public bool IsRunning => _running;
    public bool IsActiveBridge => _btConnected;
    public string ActiveDescription => "마우스 BT 연결됨 (키보드 수신 중)";

    public ClientAgent(UdpClient udp, MultiPeerManager peers, string btNameFilter)
    {
        _udp = udp;
        _peers = peers;
        _btNameFilter = btNameFilter;
        StartReceiveLoop();
    }

    public void Start()
    {
        if (_running) return;
        _running = true;

        if (_watcher is null)
        {
            string aqsFilter =
                "(System.Devices.Aep.ProtocolId:=\"{e0cbf06c-cd8b-4647-bb8a-263b43f0f974}\" OR " +
                "System.Devices.Aep.ProtocolId:=\"{bb7bb05e-5972-42b5-94fc-76eaa7084d49}\")";

            _watcher = DeviceInformation.CreateWatcher(
                aqsFilter,
                ["System.Devices.Aep.IsConnected"],
                DeviceInformationKind.AssociationEndpoint);

            _watcher.Added += (_, info) => HandleDeviceEvent(info);
            _watcher.Updated += (_, update) => HandleDeviceUpdate(update);
        }

        if (_watcher.Status is DeviceWatcherStatus.Created or DeviceWatcherStatus.Stopped or DeviceWatcherStatus.Aborted)
            _watcher.Start();
    }

    public void Stop()
    {
        if (!_running) return;
        _running = false;

        if (_btConnected)
        {
            _btConnected = false;
            _peers.SendControlToAll(PacketType.Release);
        }

        if (_watcher is { Status: DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted })
            _watcher.Stop();
    }

    private void StartReceiveLoop()
    {
        _ = Task.Run(async () =>
        {
            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    var res = await _udp.ReceiveAsync(_cts.Token);
                    var buf = res.Buffer;
                    if (buf.Length == 0) continue;

                    _peers.MarkAlive(res.RemoteEndPoint.Address);

                    if (buf[0] == PacketType.Ping)
                    {
                        _peers.SendPong(res.RemoteEndPoint);
                    }
                    else if (_running && buf.Length == 9 && buf[0] == PacketType.KeyEvent)
                    {
                        ushort vk = BitConverter.ToUInt16(buf, 1);
                        ushort scan = BitConverter.ToUInt16(buf, 3);
                        uint llFlags = BitConverter.ToUInt32(buf, 5);
                        InjectKey(vk, scan, llFlags);
                    }
                }
                catch (OperationCanceledException) { break; }
                catch (SocketException) { }
                catch { }
            }
        });
    }

    private void HandleDeviceEvent(DeviceInformation info)
    {
        _idToName[info.Id] = info.Name;
        if (!info.Name.Contains(_btNameFilter, StringComparison.OrdinalIgnoreCase)) return;

        bool connected = info.Properties.TryGetValue("System.Devices.Aep.IsConnected", out var v) && v is true;
        _btStates[info.Id] = connected;
        _btConnected = _btStates.Values.Any(x => x);
    }

    private void HandleDeviceUpdate(DeviceInformationUpdate update)
    {
        if (!_idToName.TryGetValue(update.Id, out var name)) return;
        if (!name.Contains(_btNameFilter, StringComparison.OrdinalIgnoreCase)) return;
        if (!update.Properties.TryGetValue("System.Devices.Aep.IsConnected", out var v) || v is not bool connected) return;

        bool prev = _btStates.GetValueOrDefault(update.Id, false);
        if (prev == connected) return;

        _btStates[update.Id] = connected;
        _btConnected = _btStates.Values.Any(x => x);

        if (_running)
            _peers.SendControlToAll(connected ? PacketType.Takeover : PacketType.Release);
    }

    private static void InjectKey(ushort vk, ushort scan, uint llFlags)
    {
        uint flags = 0;
        if ((llFlags & 0x01) != 0) flags |= Native.KEYEVENTF_EXTENDEDKEY;
        if ((llFlags & 0x80) != 0) flags |= Native.KEYEVENTF_KEYUP;

        var input = new Native.INPUT
        {
            type = Native.INPUT_KEYBOARD,
            u = new Native.InputUnion
            {
                ki = new Native.KEYBDINPUT
                {
                    wVk = vk,
                    wScan = scan,
                    dwFlags = flags,
                    time = 0,
                    dwExtraInfo = IntPtr.Zero
                }
            }
        };

        Native.SendInput(1, [input], Marshal.SizeOf<Native.INPUT>());
    }

    public void Dispose()
    {
        Stop();
        _cts.Cancel();
        _cts.Dispose();
    }
}

// ==========================================
// 6. Win32 P/Invoke
// ==========================================
static class Native
{
    public const int WH_KEYBOARD_LL = 13;
    public const int WH_MOUSE_LL = 14;
    public const uint INPUT_KEYBOARD = 1;
    public const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    public const uint KEYEVENTF_KEYUP = 0x0002;

    public delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    public struct KBDLLHOOKSTRUCT
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MSLLHOOKSTRUCT
    {
        public int ptX;
        public int ptY;
        public uint mouseData;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct INPUT
    {
        public uint type;
        public InputUnion u;
    }

    [StructLayout(LayoutKind.Explicit)]
    public struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public HARDWAREINPUT hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct HARDWAREINPUT
    {
        public uint uMsg;
        public ushort wParamL;
        public ushort wParamH;
    }

    [DllImport("user32.dll", SetLastError = true)]
    public static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    public static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    public static extern IntPtr GetModuleHandle(string? lpModuleName);

    [DllImport("user32.dll")]
    public static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);
}
