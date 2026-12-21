using System.Collections.Specialized;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Windows.Devices.Enumeration;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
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
    }
}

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

        int filePort = argsMap.TryGetValue("file-port", out var fpStr) && int.TryParse(fpStr, out var fp)
            ? fp
            : (fileCfg?.FilePort is > 0 ? fileCfg.FilePort : port + 2);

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

        return new ResolvedConfig(role.ToLowerInvariant(), targets, port, controlPort, filePort, btName);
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
record FileConfig(string? Role, string? PeerIp, List<string>? PeerIps, List<TargetConfig>? Targets, int Port = 49150, int ControlPort = 49151, int FilePort = 49152, string BtName = "M1300Q");
record ResolvedTarget(string Name, IPEndPoint[] EndPoints, string BtName);
record ResolvedConfig(string Role, List<ResolvedTarget> Targets, int Port, int ControlPort, int FilePort, string BtName);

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
    private readonly ResolvedConfig _config;
    private readonly UdpClient _udp;
    private MultiPeerManager _peerManager;
    private IBridgeAgent _agent;
    private readonly ClipboardThread _clipboardSync;
    private readonly Control _dispatcher = new();
    private readonly string _roleLabel;
    private readonly LocalControlServer? _controlServer;
    private readonly FileTransferServer _fileServer;

    public TrayAppContext(ResolvedConfig config, UdpClient udp, string[] args)
    {
        _args = args;
        _config = config;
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

        _fileServer = new FileTransferServer(config.FilePort, ip => _agent.IsRunning && _peerManager.FindTargetIndex(ip) >= 0);

        _ = _dispatcher.Handle;
        _clipboardSync = new ClipboardThread(
            () => _agent.IsRunning,
            text =>
            {
                if (_agent is HostAgent host) host.SendClipboardText(text);
                else if (_agent is ClientAgent client) client.SendClipboardText(text);
            },
            files =>
            {
                var ips = _agent is HostAgent
                    ? _peerManager.GetTargetIpsForSend()
                    : [_peerManager.ActiveTarget.ActivePeer.Address];
                EventLog.Add($"[CLIP] 파일/폴더 송신 시작 ({files.Length}개 항목 -> {string.Join(",", ips.Select(i => i.ToString()))})");
                _ = Task.Run(() => FileTransferClient.SendItemsAsync(ips, config.FilePort, files));
            });
        _agent.OnClipboardReceived += text => _clipboardSync.ApplyRemoteText(text);
        _fileServer.OnFilesReceived += files => _clipboardSync.ApplyRemoteFiles(files);
        _fileServer.Start();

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
        // The tray menu has no HWND until first opened. Hooks require the UI message loop.
        if (_dispatcher.IsDisposed) return;
        if (_dispatcher.InvokeRequired) _dispatcher.Invoke(action);
        else action();
    }

    private object GetStatusSnapshot() => new
    {
        version = typeof(Program).Assembly.GetName().Version?.ToString(),
        running = _agent.IsRunning,
        remoteMode = _agent.IsActiveBridge,
        inputBlocked = _agent is HostAgent host && host.InputBlocked,
        activeTarget = _peerManager.ActiveTargetName,
        targets = _peerManager.GetSnapshots(),
        recentEvents = EventLog.Snapshot()
    };

    private void ReloadConfig()
    {
        var nextCfg = ConfigLoader.Load(_args);
        if (nextCfg is null || nextCfg.Targets.Count == 0) throw new InvalidOperationException("대상 설정 확인 필요");
        if (nextCfg.Port != _config.Port || nextCfg.FilePort != _config.FilePort || nextCfg.ControlPort != _config.ControlPort)
            throw new InvalidOperationException("포트 변경 시 엔진을 다시 시작하세요.");

        bool wasRunning = _agent.IsRunning;
        _agent.Stop();
        _agent.Dispose();
        _peerManager.Dispose();

        _peerManager = new MultiPeerManager(_udp, nextCfg.Targets);
        _agent = nextCfg.Role == "host"
            ? new HostAgent(_udp, _peerManager)
            : new ClientAgent(_udp, _peerManager, nextCfg.BtName);
        _agent.OnClipboardReceived += text => _clipboardSync.ApplyRemoteText(text);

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
        if (_agent is HostAgent host) host.CheckConnection();
        if (_agent is ClientAgent receiver) receiver.CheckConnection();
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
        else if (_agent is ClientAgent client && client.Pending)
        {
            statusText = "전환 요청 중 · 송신 PC 확인 대기";
            targetIcon = _iconOnline;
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
        _fileServer.Dispose();
        _clipboardSync.Dispose();
        _dispatcher.Dispose();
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
        try { action(); return new { ok = true }; }
        catch (Exception ex) { return new { ok = false, error = ex.GetBaseException().Message }; }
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
    event Action<string>? OnClipboardReceived;
    void Start();
    void Stop();
}

record FileTransferItem(string FullPath, string RelativePath, bool IsDirectory, long Length);

sealed class ClipboardSyncWindow : Form
{
    private readonly Func<bool> _isRunning;
    private readonly Action<string> _onLocalCopied;
    private readonly Action<FileTransferItem[]> _onLocalFilesCopied;
    private string _lastText = string.Empty;
    private string _lastFilesKey = string.Empty;
    private long _lastFilesTick = 0;
    private long _ignoreUntilTick = 0;
    private const int MaxClipboardBytes = 60_000;
    private const long MaxTotalFileBytes = 200L * 1024 * 1024;
    private const int MaxFileEntries = 2000;

    public ClipboardSyncWindow(Func<bool> isRunning, Action<string> onLocalCopied, Action<FileTransferItem[]> onLocalFilesCopied)
    {
        _isRunning = isRunning;
        _onLocalCopied = onLocalCopied;
        _onLocalFilesCopied = onLocalFilesCopied;
        ShowInTaskbar = false;
        FormBorderStyle = FormBorderStyle.None;
        Size = new Size(0, 0);
        CreateHandle();
        Native.AddClipboardFormatListener(Handle);
    }

    public void ApplyRemoteText(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        if (InvokeRequired)
        {
            BeginInvoke(() => ApplyRemoteText(text));
            return;
        }
        _lastText = text;
        _ignoreUntilTick = Environment.TickCount64 + 600;
        if (!RetryClipboard(() => Clipboard.SetText(text, TextDataFormat.UnicodeText))) return;
        EventLog.Add($"[CLIP] 텍스트 수신 적용 ({text.Length}자)");
    }

    public void ApplyRemoteFiles(string[] paths)
    {
        if (paths.Length == 0) return;
        if (InvokeRequired)
        {
            BeginInvoke(() => ApplyRemoteFiles(paths));
            return;
        }
        var col = new StringCollection();
        col.AddRange(paths);
        _lastFilesKey = string.Join("|", paths);
        _ignoreUntilTick = Environment.TickCount64 + 800;
        if (!RetryClipboard(() => Clipboard.SetFileDropList(col))) return;
        EventLog.Add($"[CLIP] 파일 수신 적용 ({paths.Length}개)");
    }

    private static bool RetryClipboard(Action action)
    {
        for (int i = 0; i < 6; i++)
        {
            try { action(); return true; }
            catch { Thread.Sleep(35); }
        }
        EventLog.Add("[CLIP] 클립보드 사용 중 · 적용 실패");
        return false;
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == Native.WM_CLIPBOARDUPDATE && _isRunning() && Environment.TickCount64 > _ignoreUntilTick)
        {
            // 복사 직후 타 프로세스 클립보드 락(CLIPBRD_E_CANT_OPEN) 대비 짧은 지연 후 재시도 읽기
            for (int attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    if (Clipboard.ContainsFileDropList())
                    {
                        var drop = Clipboard.GetFileDropList();
                        var items = CollectTransferItems(drop);
                        if (items.Count > 0)
                        {
                            var rawPaths = new List<string>(drop.Count);
                            foreach (string? p in drop)
                                if (!string.IsNullOrEmpty(p)) rawPaths.Add(p);
                            string key = string.Join("|", rawPaths);
                            long now = Environment.TickCount64;
                            if (key != _lastFilesKey || now - _lastFilesTick > 2000)
                            {
                                _lastFilesKey = key;
                                _lastFilesTick = now;
                                _onLocalFilesCopied([.. items]);
                            }
                        }
                        break;
                    }
                    else if (Clipboard.ContainsText(TextDataFormat.UnicodeText))
                    {
                        string text = Clipboard.GetText(TextDataFormat.UnicodeText);
                        if (!string.IsNullOrEmpty(text) && text != _lastText && Encoding.UTF8.GetByteCount(text) <= MaxClipboardBytes)
                        {
                            _lastText = text;
                            _onLocalCopied(text);
                        }
                        break;
                    }
                    break;
                }
                catch { Thread.Sleep(30); }
            }
        }
        base.WndProc(ref m);
    }

    private static List<FileTransferItem> CollectTransferItems(StringCollection drop)
    {
        var items = new List<FileTransferItem>();
        long totalSize = 0;

        try
        {
            foreach (string? p in drop)
            {
                if (string.IsNullOrEmpty(p)) continue;

                if (File.Exists(p))
                {
                    long len = new FileInfo(p).Length;
                    totalSize += len;
                    if (totalSize > MaxTotalFileBytes || items.Count >= MaxFileEntries)
                    {
                        EventLog.Add("[CLIP] 200MB 또는 2,000개 초과로 전송 건너뜀");
                        return [];
                    }
                    items.Add(new FileTransferItem(p, Path.GetFileName(p), false, len));
                }
                else if (Directory.Exists(p))
                {
                    string rootName = Path.GetFileName(p.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                    if (string.IsNullOrWhiteSpace(rootName)) continue;

                    items.Add(new FileTransferItem(p, rootName, true, -1));
                    foreach (var subDir in Directory.EnumerateDirectories(p, "*", SearchOption.AllDirectories))
                    {
                        if (items.Count >= MaxFileEntries)
                        {
                            EventLog.Add("[CLIP] 2,000개 초과로 폴더 전송 건너뜀");
                            return [];
                        }
                        string rel = Path.Combine(rootName, Path.GetRelativePath(p, subDir)).Replace('\\', '/');
                        items.Add(new FileTransferItem(subDir, rel, true, -1));
                    }
                    foreach (var subFile in Directory.EnumerateFiles(p, "*", SearchOption.AllDirectories))
                    {
                        long len = new FileInfo(subFile).Length;
                        totalSize += len;
                        if (totalSize > MaxTotalFileBytes || items.Count >= MaxFileEntries)
                        {
                            EventLog.Add("[CLIP] 200MB 또는 2,000개 초과로 폴더 전송 건너뜀");
                            return [];
                        }
                        string rel = Path.Combine(rootName, Path.GetRelativePath(p, subFile)).Replace('\\', '/');
                        items.Add(new FileTransferItem(subFile, rel, false, len));
                    }
                }
            }
        }
        catch (Exception ex)
        {
            EventLog.Add($"[CLIP] 파일 수집 오류: {ex.Message}");
            return [];
        }

        return items;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && IsHandleCreated)
            Native.RemoveClipboardFormatListener(Handle);
        base.Dispose(disposing);
    }
}

sealed class FileTransferServer : IDisposable
{
    private readonly int _port;
    private readonly Func<IPAddress, bool> _allow;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private const long MaxTotalBytes = 200L * 1024 * 1024;
    private static readonly string TempRoot = Path.Combine(Path.GetTempPath(), "KmBridgeClip");

    public event Action<string[]>? OnFilesReceived;

    public FileTransferServer(int port, Func<IPAddress, bool> allow)
    {
        _port = port;
        _allow = allow;
        _listener = new TcpListener(IPAddress.Any, _port);
    }

    public void Start()
    {
        try
        {
            _listener.Start();
            _ = Task.Run(AcceptLoop);
        }
        catch { }
    }

    private async Task AcceptLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                var client = await _listener.AcceptTcpClientAsync(_cts.Token);
                _ = Task.Run(() => HandleClientAsync(client));
            }
            catch (OperationCanceledException) { break; }
            catch { }
        }
    }

    private async Task HandleClientAsync(TcpClient client)
    {
        using (client)
        {
            if (client.Client.RemoteEndPoint is not IPEndPoint peer || !_allow(peer.Address)) return;
            try
            {
                client.ReceiveTimeout = 15000;
                using var stream = client.GetStream();
                using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);

                byte[] magic = reader.ReadBytes(4);
                if (magic.Length != 4 || Encoding.ASCII.GetString(magic) != "KMFT") return;

                int count = reader.ReadInt32();
                if (count <= 0 || count > 2000) return;

                CleanupOldBatches();
                string batchDir = Path.GetFullPath(Path.Combine(TempRoot, DateTime.Now.ToString("yyyyMMdd_HHmmss_fff")));
                Directory.CreateDirectory(batchDir);

                var topLevelPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                long totalRead = 0;
                byte[] buffer = new byte[65536];

                for (int i = 0; i < count; i++)
                {
                    int nameLen = reader.ReadInt32();
                    if (nameLen <= 0 || nameLen > 2048) return;
                    string rawRel = Encoding.UTF8.GetString(reader.ReadBytes(nameLen));
                    var segments = SanitizeRelativeSegments(rawRel);
                    if (segments is null) return;

                    long dataLen = reader.ReadInt64();
                    if (dataLen < -1 || (dataLen > 0 && totalRead + dataLen > MaxTotalBytes)) return;

                    string outPath = Path.GetFullPath(Path.Combine([batchDir, .. segments]));
                    if (!outPath.StartsWith(batchDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                        return;

                    if (dataLen == -1)
                    {
                        Directory.CreateDirectory(outPath);
                    }
                    else
                    {
                        string? parent = Path.GetDirectoryName(outPath);
                        if (!string.IsNullOrEmpty(parent))
                            Directory.CreateDirectory(parent);

                        await using var fs = File.Create(outPath);
                        long remaining = dataLen;
                        while (remaining > 0)
                        {
                            int toRead = (int)Math.Min(buffer.Length, remaining);
                            int read = await stream.ReadAsync(buffer.AsMemory(0, toRead), _cts.Token);
                            if (read == 0) return;
                            await fs.WriteAsync(buffer.AsMemory(0, read), _cts.Token);
                            remaining -= read;
                            totalRead += read;
                        }
                    }

                    topLevelPaths.Add(Path.Combine(batchDir, segments[0]));
                }

                if (topLevelPaths.Count > 0)
                    OnFilesReceived?.Invoke([.. topLevelPaths]);
            }
            catch (Exception ex)
            {
                EventLog.Add($"[CLIP] 파일 수신 오류: {ex.Message}");
            }
        }
    }

    private static string[]? SanitizeRelativeSegments(string rawRel)
    {
        if (string.IsNullOrWhiteSpace(rawRel)) return null;
        var parts = rawRel.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return null;

        char[] invalidChars = Path.GetInvalidFileNameChars();
        foreach (var part in parts)
        {
            if (part is "." or ".." || part.Contains(':') || part.IndexOfAny(invalidChars) >= 0)
                return null;
        }
        return parts;
    }

    private static void CleanupOldBatches()
    {
        try
        {
            if (!Directory.Exists(TempRoot)) return;
            var cutoff = DateTime.Now.AddHours(-1);
            foreach (var dir in Directory.GetDirectories(TempRoot))
            {
                if (Directory.GetCreationTime(dir) < cutoff)
                    Directory.Delete(dir, recursive: true);
            }
        }
        catch { }
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _listener.Stop(); } catch { }
        _cts.Dispose();
    }
}

static class FileTransferClient
{
    public static async Task SendItemsAsync(IPAddress[] ips, int port, FileTransferItem[] items)
    {
        foreach (var ip in ips)
        {
            try
            {
                using var tcp = new TcpClient();
                using var cts = new CancellationTokenSource(5000);
                await tcp.ConnectAsync(ip, port, cts.Token);

                await using var stream = tcp.GetStream();
                await using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);

                writer.Write(Encoding.ASCII.GetBytes("KMFT"));
                writer.Write(items.Length);

                byte[] buffer = new byte[65536];
                foreach (var item in items)
                {
                    byte[] nameBytes = Encoding.UTF8.GetBytes(item.RelativePath);
                    writer.Write(nameBytes.Length);
                    writer.Write(nameBytes);

                    if (item.IsDirectory)
                    {
                        writer.Write(-1L);
                        writer.Flush();
                        continue;
                    }

                    if (!File.Exists(item.FullPath))
                    {
                        writer.Write(0L);
                        writer.Flush();
                        continue;
                    }

                    var info = new FileInfo(item.FullPath);
                    writer.Write(info.Length);
                    writer.Flush();

                    await using var fs = File.OpenRead(item.FullPath);
                    int read;
                    while ((read = await fs.ReadAsync(buffer)) > 0)
                    {
                        await stream.WriteAsync(buffer.AsMemory(0, read));
                    }
                }
                await stream.FlushAsync();
            }
            catch (Exception ex)
            {
                EventLog.Add($"[CLIP] 파일 송신 오류 ({ip}): {ex.Message}");
            }
        }
    }
}

// ==========================================
// 3. 공통 패킷 및 1:N 다중 IP 폴백 관리자
// ==========================================
static class PacketType
{
    public const byte KeyEvent      = 0x01;
    public const byte Takeover      = 0x02;
    public const byte Release       = 0x03;
    public const byte Ping          = 0x04;
    public const byte Pong          = 0x05;
    public const byte ClipboardText = 0x06;
    public const byte InputBlocked = 0x0A, InputReady = 0x0B;
    public const byte LocalAck = 0x09;
    public const byte ActiveAck = 0x08;
    public const byte HostReclaimed = 0x07; // A -> B: A PC가 로컬 복귀함 (Client 상태 동기화)
}

sealed class TargetRoute
{
    public ControlOrder Inbound { get; } = new();
    public string Name { get; }
    public IPEndPoint[] EndPoints { get; }
    private readonly long[] _lastAliveTicks;
    private volatile int _activeIndex = 0;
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
    public volatile bool Enabled;
    public Action? Heartbeat;
    private readonly ControlOrder _outbound = new();
    private volatile int _activeTargetIndex = 0;

    public MultiPeerManager(UdpClient udp, List<ResolvedTarget> targets)
    {
        _udp = udp;
        _routes = targets.Select(t => new TargetRoute(t.Name, t.EndPoints)).ToList();
        StartHealthCheckLoop();
    }

    public TargetRoute ActiveTarget => _routes[_activeTargetIndex];
    public string ActiveTargetName => _routes[_activeTargetIndex].Name;
    public bool IsAnyAlive => _routes.Any(r => r.IsAlive);

    public bool Accept(IPEndPoint peer, byte[] packet, bool host)
    {
        var route = _routes.Find(r => r.EndPoints.Contains(peer));
        if (route == null || packet.Length == 0) return false;
        return packet[0] switch
        {
            PacketType.Ping or PacketType.Pong => packet.Length == 1,
            PacketType.ClipboardText => packet.Length >= 5,
            PacketType.KeyEvent => !host && packet.Length == 9,
            PacketType.InputBlocked or PacketType.InputReady or PacketType.Takeover or PacketType.Release => host && route.Inbound.Accept(packet),
            PacketType.HostReclaimed or PacketType.ActiveAck or PacketType.LocalAck =>
                !host && route.Inbound.Accept(packet),
            _ => false
        };
    }

    public void Report(IPEndPoint remote, bool active)
    {
        try { _udp.Send(_outbound.Next(active ? PacketType.ActiveAck : PacketType.LocalAck), remote); }
        catch (SocketException ex) { EventLog.Add($"[NET] 상태 응답 오류: {ex.SocketErrorCode}"); }
    }

    public int FindTargetIndex(IPAddress addr)
    {
        for (int i = 0; i < _routes.Count; i++)
        {
            if (_routes[i].ContainsAddress(addr))
                return i;
        }
        return -1;
    }

    public bool CanReach(int index) => _routes[index].IsAlive;

    public void Probe(int index)
    {
        foreach (var address in _routes[index].EndPoints)
        {
            try { _udp.Send(new byte[] { PacketType.Ping }, address); }
            catch (SocketException ex) { EventLog.Add($"[NET] 연결 확인 오류: {ex.SocketErrorCode}"); }
        }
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

    public IPAddress[] GetTargetIpsForSend()
    {
        var alive = _routes.Where(r => r.IsAlive).Select(r => r.ActivePeer.Address).ToArray();
        return alive.Length > 0 ? alive : [_routes[_activeTargetIndex].ActivePeer.Address];
    }

    public void SendToAllAliveActiveIp(ReadOnlySpan<byte> data)
    {
        bool sent = false;
        foreach (var r in _routes)
        {
            if (!r.IsAlive) continue;
            try { _udp.Send(data, r.ActivePeer); sent = true; }
            catch { }
        }
        if (!sent)
        {
            try { _udp.Send(data, _routes[_activeTargetIndex].ActivePeer); }
            catch { }
        }
    }

    public void SendControlToAll(byte signal)
    {
        var pkt = _outbound.Next(signal);
        foreach (var r in _routes)
        {
            if (signal == PacketType.HostReclaimed && r != ActiveTarget) continue;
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
                if (Enabled) Heartbeat?.Invoke();
                foreach (var r in _routes)
                {
                    if (!Enabled) break;
                    foreach (var ep in r.EndPoints)
                    {
                        try { await _udp.SendAsync(ping, ep); }
                        catch { }
                    }
                }

                try { await Task.Delay(1000, _cts.Token); }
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
    private readonly Channel<(IPEndPoint Target, byte[] Data)> _keyQueue = Channel.CreateUnbounded<(IPEndPoint, byte[])>(new UnboundedChannelOptions { SingleReader = true });

    private volatile bool _running = false;
    private volatile bool _remoteMode = false;
    private long _remoteEnteredTick = 0;

    private bool _toggleHeld;
    private readonly Native.HookProc _kbdProc;
    private readonly Native.HookProc _mouseProc;
    private IntPtr _kbdHookId = IntPtr.Zero;
    private IntPtr _mouseHookId = IntPtr.Zero;

    public bool IsRunning => _running;
    public bool IsActiveBridge => _remoteMode && _peers.ActiveTarget.IsAlive;
    public volatile bool InputBlocked;
    public string ActiveDescription => InputBlocked ? "수신 PC 입력 실패 · 활성 창 확인" : $"원격 입력 중 ({_peers.ActiveTargetName})";
    public event Action<string>? OnClipboardReceived;

    public void SendClipboardText(string text)
    {
        byte[] payload = Encoding.UTF8.GetBytes(text);
        var buf = new byte[5 + payload.Length];
        buf[0] = PacketType.ClipboardText;
        BitConverter.TryWriteBytes(buf.AsSpan(1, 4), payload.Length);
        Buffer.BlockCopy(payload, 0, buf, 5, payload.Length);
        _peers.SendToAllAliveActiveIp(buf);
    }

    public HostAgent(UdpClient udp, MultiPeerManager peers)
    {
        _udp = udp;
        _peers = peers;
        _kbdProc = KeyboardHookCallback;
        _mouseProc = MouseHookCallback;
        StartReceiveLoop();
        StartKeySenderLoop();
    }

    private void StartKeySenderLoop()
    {
        _ = Task.Run(async () =>
        {
            await foreach (var pkt in _keyQueue.Reader.ReadAllAsync(_cts.Token))
            {
                try { _udp.Send(pkt.Data, pkt.Target); }
                catch (SocketException ex) { EventLog.Add($"[HOST] 송신 오류: {ex.SocketErrorCode}"); }
            }
        });
    }

    private readonly MotionWindow _motion = new(60);

    public void Start()
    {
        if (_running) return;

        using var curProcess = Process.GetCurrentProcess();
        using var curModule = curProcess.MainModule!;
        IntPtr hMod = Native.GetModuleHandle(curModule.ModuleName);

        _kbdHookId = Native.SetWindowsHookEx(Native.WH_KEYBOARD_LL, _kbdProc, hMod, 0);
        _mouseHookId = Native.SetWindowsHookEx(Native.WH_MOUSE_LL, _mouseProc, hMod, 0);
        _running = _kbdHookId != IntPtr.Zero && _mouseHookId != IntPtr.Zero;
        if (!_running)
        {
            EventLog.Add("[HOST] 입력 연결 초기화 실패");
            if (_kbdHookId != IntPtr.Zero) Native.UnhookWindowsHookEx(_kbdHookId);
            if (_mouseHookId != IntPtr.Zero) Native.UnhookWindowsHookEx(_mouseHookId);
            _kbdHookId = _mouseHookId = IntPtr.Zero;
        }
        _toggleHeld = false;
        _peers.Enabled = _running;
    }

    public void Stop()
    {
        if (!_running) return;
        _running = false;
        _peers.Enabled = false;
        SetRemoteMode(false, "엔진 중지");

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

    private sealed record PendingRoute(int Index, long Deadline);
    private PendingRoute? _pendingRoute;

    public void ForceLocal() => SetRemoteMode(false, "수동 강제 복귀");

    private void Activate(int index, IPEndPoint peer)
    {
        if (!_running || !_peers.CanReach(index)) return;
        if (!_remoteMode || !_peers.ActiveTarget.ContainsAddress(peer.Address))
        {
            if (_remoteMode)
            {
                _remoteMode = false;
                ReleaseRemoteModifiers();
                _peers.Report(_peers.ActiveTarget.ActivePeer, false);
            }
            _peers.SetActiveTarget(index);
            SetRemoteMode(true, $"Takeover 수신 ({peer.Address})");
        }
        _peers.Report(peer, _remoteMode);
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
                    if (!_running || !_peers.Accept(res.RemoteEndPoint, res.Buffer, host: true)) continue;

                    byte type = res.Buffer[0];
                    if (type == PacketType.Pong)
                    {
                        _peers.MarkAlive(res.RemoteEndPoint.Address);
                        var pending = Volatile.Read(ref _pendingRoute);
                        if (pending != null && pending.Index == _peers.FindTargetIndex(res.RemoteEndPoint.Address)
                            && ReferenceEquals(Interlocked.CompareExchange(ref _pendingRoute, null, pending), pending)
                            && Environment.TickCount64 <= pending.Deadline)
                            Activate(pending.Index, res.RemoteEndPoint);
                        continue;
                    }

                    if (type == PacketType.Ping)
                    {
                        _peers.SendPong(res.RemoteEndPoint);
                        _peers.Report(res.RemoteEndPoint, _running && _remoteMode && _peers.ActiveTarget.ContainsAddress(res.RemoteEndPoint.Address));
                    }
                    else if (type is PacketType.InputBlocked or PacketType.InputReady)
                    {
                        if (_remoteMode && _peers.ActiveTarget.ContainsAddress(res.RemoteEndPoint.Address))
                        {
                            if (!InputBlocked && type == PacketType.InputBlocked) EventLog.Add("[HOST] 수신 PC 입력 적용 실패");
                            InputBlocked = type == PacketType.InputBlocked;
                        }
                    }
                    else if (type == PacketType.Takeover)
                    {
                        int idx = _peers.FindTargetIndex(res.RemoteEndPoint.Address);
                        if (_peers.CanReach(idx))
                        {
                            Interlocked.Exchange(ref _pendingRoute, null);
                            Activate(idx, res.RemoteEndPoint);
                        }
                        else
                        {
                            Volatile.Write(ref _pendingRoute, new PendingRoute(idx, Environment.TickCount64 + 1200));
                            _peers.Probe(idx);
                        }
                    }
                    else if (type == PacketType.Release)
                    {
                        int idx = _peers.FindTargetIndex(res.RemoteEndPoint.Address);
                        if (Volatile.Read(ref _pendingRoute)?.Index == idx)
                            Interlocked.Exchange(ref _pendingRoute, null);
                        if (_remoteMode && _peers.ActiveTarget.ContainsAddress(res.RemoteEndPoint.Address))
                            SetRemoteMode(false, $"Release 수신 ({res.RemoteEndPoint.Address})");
                    }
                    else if (_running && type == PacketType.ClipboardText && res.Buffer.Length >= 5)
                    {
                        int len = BitConverter.ToInt32(res.Buffer, 1);
                        if (len > 0 && len == res.Buffer.Length - 5)
                            OnClipboardReceived?.Invoke(Encoding.UTF8.GetString(res.Buffer, 5, len));
                    }
                }
                catch (OperationCanceledException) { break; }
                catch (SocketException) { }
                catch { }
            }
        });
    }

    public void CheckConnection()
    {
        if (_remoteMode && !_peers.ActiveTarget.IsAlive)
            SetRemoteMode(false, "대상 연결 시간 초과");
    }

    private void SetRemoteMode(bool enable, string reason = "")
    {
        if (enable && (!_running || !_peers.ActiveTarget.IsAlive)) return;
        if (!enable) Interlocked.Exchange(ref _pendingRoute, null);
        if (!enable && !_remoteMode) return;
        InputBlocked = false;
        if (!enable) _remoteMode = false;
        EventLog.Add($"[HOST] remoteMode={enable} ({reason})");
        if (enable)
        {
            _remoteEnteredTick = Environment.TickCount64;
            _motion.Reset();
            _remoteMode = true;
        }
        else
        {
            ReleaseRemoteModifiers();
            _peers.SendControlToAll(PacketType.HostReclaimed);
        }
    }

    private readonly Modifiers _modifiers = new();
    private void ReleaseRemoteModifiers() => _modifiers.Release(SendKeyPacket);

    private IntPtr KeyboardHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && _running)
        {
            var kbd = Marshal.PtrToStructure<Native.KBDLLHOOKSTRUCT>(lParam);
            if ((kbd.flags & 0x10) == 0)
            {
                bool ctrl = _modifiers.Down(0xA2, 0xA3) || (Native.GetAsyncKeyState(0x11) & 0x8000) != 0;
                bool alt = _modifiers.Down(0xA4, 0xA5) || (Native.GetAsyncKeyState(0x12) & 0x8000) != 0;
                bool isDown = (kbd.flags & 0x80) == 0;

                // 수동 토글 단축키: Ctrl + Alt + Space (0x20)
                if (_toggleHeld && kbd.vkCode == 0x20)
                {
                    if (!isDown) _toggleHeld = false;
                    return (IntPtr)1;
                }
                if (ctrl && alt && kbd.vkCode == 0x20 && isDown)
                {
                    _toggleHeld = true;
                    SetRemoteMode(!_remoteMode, "수동 토글 Ctrl+Alt+Space");
                    return (IntPtr)1;
                }

                if (IsActiveBridge)
                {
                    // 비상 복귀 단축키: Ctrl + Alt + Home (0x24)
                    if (ctrl && alt && kbd.vkCode == 0x24 && isDown)
                    {
                        SetRemoteMode(false, "비상 단축키 Ctrl+Alt+Home");
                        return (IntPtr)1;
                    }

                    _modifiers.Observe((ushort)kbd.vkCode, (ushort)kbd.scanCode, kbd.flags);
                    SendKeyPacket((ushort)kbd.vkCode, (ushort)kbd.scanCode, kbd.flags);
                    return (IntPtr)1;
                }
            }
        }
        return Native.CallNextHookEx(_kbdHookId, nCode, wParam, lParam);
    }

    private IntPtr MouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && _running && _remoteMode)
        {
            if (Environment.TickCount64 - _remoteEnteredTick > 300)
            {
                var mouse = Marshal.PtrToStructure<Native.MSLLHOOKSTRUCT>(lParam);
                if ((mouse.flags & 0x01) == 0)
                {
                    int msg = wParam.ToInt32();
                    // 마우스 클릭(좌/우/휠) 또는 휠 스크롤 시 즉시 로컬 복귀
                    if (msg is 0x0201 or 0x0204 or 0x0207 or 0x020A)
                    {
                        SetRemoteMode(false, $"A PC 마우스 클릭/휠 (0x{msg:X})");
                    }
                    else if (msg == 0x0200 && _motion.Moved(Environment.TickCount64, mouse.ptX, mouse.ptY))
                        SetRemoteMode(false, "A PC 마우스 연속 이동");
                }
            }
        }
        return Native.CallNextHookEx(_mouseHookId, nCode, wParam, lParam);
    }

    private void SendKeyPacket(ushort vk, ushort scan, uint flags)
    {
        var buf = new byte[9];
        buf[0] = PacketType.KeyEvent;
        BitConverter.TryWriteBytes(buf.AsSpan(1, 2), vk);
        BitConverter.TryWriteBytes(buf.AsSpan(3, 2), scan);
        BitConverter.TryWriteBytes(buf.AsSpan(5, 4), flags);
        _keyQueue.Writer.TryWrite((_peers.ActiveTarget.ActivePeer, buf));
    }

    public void Dispose()
    {
        Stop();
        _keyQueue.Writer.TryComplete();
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
    private readonly ClientSwitch _handoff = new();
    private readonly MotionWindow _motion = new(12);
    private int _deviceRevision;
    private volatile bool _identified;
    private readonly Native.HookProc _mouseProc;
    private IntPtr _mouseHookId = IntPtr.Zero;

    public bool IsRunning => _running;
    private readonly Modifiers _received = new();
    private void ReleaseHeld() => _received.Release((vk, scan, flags) => _applyInput(vk, scan, flags));

    public void CheckConnection()
    {
        if (!_peers.ActiveTarget.IsAlive) ReleaseHeld();
    }

    private volatile bool _inputBlocked;
    private volatile bool _releasePending;
    internal void ResetReceiver()
    {
        // A restarted receiver cannot inherit the previous process's selection.
        _peers.SendControlToAll(PacketType.Release);
    }
    private void SyncState()
    {
        if (!_running) return;
        if (_releasePending)
            _peers.SendControlToAll(PacketType.Release);
        else if (IsActiveBridge)
            _peers.SendControlToAll(_inputBlocked ? PacketType.InputBlocked : PacketType.InputReady);
    }
    public bool Pending => _running && _handoff.Pending(Environment.TickCount64);
    public bool IsActiveBridge => _running && _handoff.Active(Environment.TickCount64) && _peers.ActiveTarget.IsAlive;
    public string ActiveDescription => _inputBlocked ? "입력 실패 · 활성 창 확인" : "송신 PC 확인됨 (키보드 수신 중)";
    public event Action<string>? OnClipboardReceived;

    public void SendClipboardText(string text)
    {
        byte[] payload = Encoding.UTF8.GetBytes(text);
        var buf = new byte[5 + payload.Length];
        buf[0] = PacketType.ClipboardText;
        BitConverter.TryWriteBytes(buf.AsSpan(1, 4), payload.Length);
        Buffer.BlockCopy(payload, 0, buf, 5, payload.Length);
        _peers.SendToActive(buf);
    }

    private readonly Func<ushort, ushort, uint, bool> _applyInput;

    public ClientAgent(UdpClient udp, MultiPeerManager peers, string btNameFilter,
        Func<ushort, ushort, uint, bool>? applyInput = null)
    {
        _udp = udp;
        _peers = peers;
        _btNameFilter = btNameFilter;
        _applyInput = applyInput ?? InjectKey;
        _peers.Heartbeat = SyncState;
        _mouseProc = ClientMouseHookCallback;
        StartReceiveLoop();
    }

    public void Start()
    {
        if (_running) return;
        _running = true;
        ResetReceiver();
        _peers.Enabled = true;

        if (_mouseHookId == IntPtr.Zero)
        {
            using var curProcess = Process.GetCurrentProcess();
            using var curModule = curProcess.MainModule!;
            IntPtr hMod = Native.GetModuleHandle(curModule.ModuleName);
            _mouseHookId = Native.SetWindowsHookEx(Native.WH_MOUSE_LL, _mouseProc, hMod, 0);
        }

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
            _watcher.Removed += (_, update) => UpdateConnection(update.Id, null);
            _watcher.Updated += (_, update) => HandleDeviceUpdate(update);
        }

        if (_watcher.Status is DeviceWatcherStatus.Created or DeviceWatcherStatus.Stopped or DeviceWatcherStatus.Aborted)
            _watcher.Start();
    }

    public void Stop()
    {
        if (!_running) return;
        _running = false;
        _peers.Enabled = false;
        ReleaseHeld();

        if (_mouseHookId != IntPtr.Zero)
        {
            Native.UnhookWindowsHookEx(_mouseHookId);
            _mouseHookId = IntPtr.Zero;
        }

        lock (_btStates)
        {
            _deviceRevision++;
            _releasePending = _inputBlocked = _btConnected = _identified = false;
            _btStates.Clear();
            _idToName.Clear();
            _motion.Reset();
            _handoff.Clear(Environment.TickCount64);
            _peers.SendControlToAll(PacketType.Release);
        }

        if (_watcher is { Status: DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted })
            _watcher.Stop();
    }

    private IntPtr ClientMouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && _running && (!_identified || _btConnected))
        {
            var mouse = Marshal.PtrToStructure<Native.MSLLHOOKSTRUCT>(lParam);
            if ((mouse.flags & 1) == 0)
            {
                long now = Environment.TickCount64;
                int msg = wParam.ToInt32();
                bool action = msg is 0x0201 or 0x0204 or 0x0207 or 0x020A ||
                    (msg == 0x0200 && _motion.Moved(now, mouse.ptX, mouse.ptY));
                if (action && _handoff.Request(now))
                {
                    _motion.Reset();
                    _releasePending = false;
                    RequestSwitch();
                }
            }
        }
        return Native.CallNextHookEx(_mouseHookId, nCode, wParam, lParam);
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
                    if (!_running || !_peers.Accept(res.RemoteEndPoint, buf, host: false)) continue;

                    if (buf[0] != PacketType.Ping) _peers.MarkAlive(res.RemoteEndPoint.Address);

                    if (buf[0] == PacketType.Ping)
                    {
                        _peers.SendPong(res.RemoteEndPoint);
                    }
                    else if (buf[0] == PacketType.HostReclaimed)
                    {
                        ReleaseHeld();
                        _releasePending = _inputBlocked = false;
                        _handoff.Clear(Environment.TickCount64);
                    }
                    else if (buf[0] == PacketType.LocalAck)
                    {
                        ReleaseHeld();
                        _releasePending = _inputBlocked = false;
                        _handoff.Clear(Environment.TickCount64, reclaimed: false);
                    }
                    else if (_running && !_releasePending && buf[0] == PacketType.ActiveAck)
                    {
                        _handoff.Confirm(Environment.TickCount64);
                    }
                    else if (_running && !_releasePending && buf.Length == 9 && buf[0] == PacketType.KeyEvent)
                    {
                        if ((buf[5] & 0x80) == 0) _handoff.Confirm(Environment.TickCount64);
                        ushort vk = BitConverter.ToUInt16(buf, 1);
                        ushort scan = BitConverter.ToUInt16(buf, 3);
                        uint llFlags = BitConverter.ToUInt32(buf, 5);
                        bool failed = !_applyInput(vk, scan, llFlags);
                        if (!failed) _received.Observe(vk, scan, llFlags);
                        if (failed != _inputBlocked)
                        {
                            _inputBlocked = failed;
                            _peers.SendControlToAll(failed ? PacketType.InputBlocked : PacketType.InputReady);
                            if (failed) EventLog.Add("[CLIENT] 입력 적용 실패: 대상 창 권한 및 포커스 확인");
                        }
                    }
                    else if (_running && buf.Length >= 5 && buf[0] == PacketType.ClipboardText)
                    {
                        int len = BitConverter.ToInt32(buf, 1);
                        if (len > 0 && len == buf.Length - 5)
                            OnClipboardReceived?.Invoke(Encoding.UTF8.GetString(buf, 5, len));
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
        if (!info.Name.Contains(_btNameFilter, StringComparison.OrdinalIgnoreCase)) return;
        bool connected = info.Properties.TryGetValue("System.Devices.Aep.IsConnected", out var v) && v is true;
        lock (_btStates)
        {
            if (!_running) return;
            _idToName[info.Id] = info.Name;
            UpdateConnection(info.Id, connected);
        }
    }

    private void HandleDeviceUpdate(DeviceInformationUpdate update)
    {
        if (update.Properties.TryGetValue("System.Devices.Aep.IsConnected", out var v) && v is bool connected)
            UpdateConnection(update.Id, connected);
    }

    private void UpdateConnection(string id, bool? connected)
    {
        lock (_btStates)
        {
            if (!_running || !_idToName.ContainsKey(id)) return;
            _identified = true;
            if (connected.HasValue) _btStates[id] = connected.Value;
            else { _btStates.Remove(id); _idToName.Remove(id); }
            bool any = _btStates.Values.Any(x => x);
            if (_btConnected == any) return;
            _btConnected = any;
            int revision = ++_deviceRevision;
            if (any)
            {
                _releasePending = false;
                if (_handoff.Request(Environment.TickCount64, connected: true))
                    RequestSwitch();
                return;
            }
            _ = ReleaseIfDisconnected(revision);
        }
    }

    private int _requestId;

    private void RequestSwitch()
    {
        int id = Interlocked.Increment(ref _requestId);
        _peers.SendControlToAll(PacketType.Takeover);
        _ = RetryPending(id);
    }

    private async Task RetryPending(int id)
    {
        foreach (int delay in new[] { 160, 360 })
        {
            await Task.Delay(delay);
            if (!_running || _releasePending || id != Volatile.Read(ref _requestId) || !Pending) break;
            _peers.SendControlToAll(PacketType.Takeover);
        }
    }

    private async Task ReleaseIfDisconnected(int revision)
    {
        await Task.Delay(400);
        lock (_btStates)
        {
            if (!_running || _btConnected || revision != _deviceRevision) return;
            ReleaseHeld();
            _releasePending = true;
            _handoff.Clear(Environment.TickCount64);
            _peers.SendControlToAll(PacketType.Release);
        }
    }

    private static bool InjectKey(ushort vk, ushort scan, uint llFlags)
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

        return Native.SendInput(1, [input], Marshal.SizeOf<Native.INPUT>()) == 1;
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
    public const int WM_CLIPBOARDUPDATE = 0x031D;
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

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool RemoveClipboardFormatListener(IntPtr hwnd);
}

static class EventLog
{
    private static readonly ConcurrentQueue<string> Events = new();

    public static void Add(string message)
    {
        Events.Enqueue($"{DateTime.Now:HH:mm:ss.fff} {message}");
        while (Events.Count > 25)
            Events.TryDequeue(out _);
    }

    public static string[] Snapshot() => [.. Events];
}

static class AppLog
{
    private static readonly string LogPath = Path.Combine(AppContext.BaseDirectory, "kmbridge.log");
    private static readonly object LockObj = new();

    public static void Write(string message)
    {
        try
        {
            lock (LockObj)
            {
                File.AppendAllText(LogPath, $"{DateTime.Now:HH:mm:ss.fff} {message}{Environment.NewLine}");
            }
        }
        catch { }
    }
}
