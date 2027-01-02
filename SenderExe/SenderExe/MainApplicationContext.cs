using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using SenderExe;

namespace SenderExe;

public sealed class MainApplicationContext : ApplicationContext
{
    private readonly NotifyIcon _tray;
    private readonly BleManager _ble = new();
    private readonly NativeWfdManager _nativeWfd = new();
    private NativeWfdManager.NativeLink? _activeNativeLink;
    private string _activePeerName = "";
    private readonly CancellationTokenSource _shutdown = new();
    private readonly TcpListener? _ipc;
    private readonly object _sessionLock = new();
    private readonly SynchronizationContext _uiContext;

    private DevicePickerForm? _picker;
    private IncomingPopupForm? _incoming;
    private CancellationTokenSource? _sessionCts;
    private CancellationTokenSource? _transferCts;
    private bool _busy;
    private List<string>? _pendingSendFiles;
    private BleLink? _sessionLink;
    private string[] _pickerFiles = Array.Empty<string>();
    private string _activeSendPeerIdentity = "";
    private bool _tcpStarted;
    /// <summary>电脑→手机方向已发出 P2P 邀请（此后 BLE 断开属于正常现象，不得取消会话）。</summary>
    private bool _p2pInvited;
    private string _sessionId = "";
    private string? _peerFailReason;
    /// <summary>阶段超时用独立 Timer 实现：用 CTS.Cancel() 来「解除」会把注册回调也触发，误结束正在进行的会话。</summary>
    private System.Threading.Timer? _phaseTimer;
    /// <summary>发送会话的握手截止时刻（Environment.TickCount64），重连等待的兜底超时不得超过它。</summary>
    private long _sessionDeadlineTick;
    /// <summary>每次「电脑→手机」方向进入 HandleNativePhoneAsync 时自增；旧握手任务发现代数过期后安静退出，不干扰新连接。</summary>
    private int _wfdHandlerEpoch;
    private readonly System.Windows.Forms.Timer _peerRefreshTimer = new() { Interval = 2000 };

    public MainApplicationContext(string[] args)
    {
        _uiContext = SynchronizationContext.Current ?? new SynchronizationContext();
        string exe = Environment.ProcessPath ?? Application.ExecutablePath;
        // 注册表操作失败（受限环境/安全软件拦截）不得阻断启动
        try { ShellIntegration.RegisterShellMenu(exe); } catch (Exception ex) { AppLog.Info("注册右键菜单异常: " + ex.Message); }
        EnsureInitialAutoStart(exe);

        var menu = new ContextMenuStrip();
        var miOpen = new ToolStripMenuItem("选择手机发送文件");
        miOpen.Click += (_, _) => OpenPicker(Array.Empty<string>());
        var miFolder = new ToolStripMenuItem($"打开接收目录 {SenderConfig.DefaultSaveDirectory}");
        miFolder.Click += (_, _) =>
        {
            try { Directory.CreateDirectory(SenderConfig.DefaultSaveDirectory); Process.Start(new ProcessStartInfo(SenderConfig.DefaultSaveDirectory) { UseShellExecute = true }); }
            catch { }
        };
        var miAuto = new ToolStripMenuItem("开机自动启动") { Checked = ShellIntegration.IsAutoStartEnabled() };
        miAuto.Click += (_, _) => { ShellIntegration.SetAutoStart(!miAuto.Checked, exe); miAuto.Checked = ShellIntegration.IsAutoStartEnabled(); };
        var miExit = new ToolStripMenuItem("退出");
        miExit.Click += (_, _) => ExitApplication();
        menu.Items.AddRange(new ToolStripItem[] { miOpen, miFolder, miAuto, new ToolStripSeparator(), miExit });

        _tray = new NotifyIcon
        {
            Icon = SystemIcons.Application,
            Text = "sender · 蓝牙/Wi-Fi Direct 文件传输",
            ContextMenuStrip = menu,
            Visible = true
        };
        _tray.DoubleClick += (_, _) => OpenPicker(Array.Empty<string>());

        _ble.PeerUpdated += Ble_PeerUpdated;
        _ble.LinkEstablished += Ble_LinkEstablished;
        _ble.Message += Ble_Message;
        _ble.LinkClosed += Ble_LinkClosed;
        // 定时同步设备列表：覆盖广播超时离线、手机主动连入后登记等情形，防止界面列表与底层状态不一致
        int uiTicks = 0;
        _peerRefreshTimer.Tick += (_, _) =>
        {
            uiTicks++;
            if (uiTicks % 10 == 1) AppLog.Info($"UI 心跳 #{uiTicks} picker={(_picker == null ? "null" : _picker.IsDisposed ? "disposed" : "alive")}");
            if (_picker != null && !_picker.IsDisposed)
            {
                _picker.PumpUi();
                _picker.SetPeers(_ble.Peers);
            }
        };
        _peerRefreshTimer.Start();

        // IPC 仅用于向已运行实例转发 --share 参数；端口全部被占时降级为无单实例转发继续运行
        TcpListener? ipc = null;
        try { ipc = StartIpcListener(); }
        catch (Exception ex) { AppLog.Info("IPC 监听启动失败（仅影响单实例转发）: " + ex.Message); }
        _ipc = ipc;
        if (_ipc != null) _ = IpcLoopAsync();

        // 常驻原生 Wi-Fi Direct GO 广告：手机用标准 P2P 协商接入，不使用热点兼容模式
        _nativeWfd.OnPhoneConnected = HandleNativePhoneAsync;
        _nativeWfd.Start();

        _ = Task.Run(async () =>
        {
            try { await _ble.StartAsync(); }
            catch (Exception ex)
            {
                ShowTrayTip("sender 蓝牙初始化失败：" + ex.Message);
            }
        });

        string[] shareFiles = ParseShareArgs(args);
        if (shareFiles.Length > 0)
        {
            _ = Task.Run(async () =>
            {
                for (int i = 0; i < 30 && !_shutdown.IsCancellationRequested; i++)
                {
                    try { await _ble.StartAsync(); break; } catch { await Task.Delay(300); }
                }
                _uiContext.Post(_ => OpenPicker(shareFiles), null);
            });
        }
    }

    /// <summary>
    /// 首次运行默认开启开机自启；之后完全由托盘菜单开关控制，用户在菜单取消勾选后重启不会再被强制打开。
    /// </summary>
    private static void EnsureInitialAutoStart(string exe)
    {
        try
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Sender");
            Directory.CreateDirectory(dir);
            string marker = Path.Combine(dir, "autostart_initialized");
            if (File.Exists(marker)) return;
            if (!ShellIntegration.IsAutoStartEnabled()) ShellIntegration.SetAutoStart(true, exe);
            File.WriteAllText(marker, "1");
        }
        catch (Exception ex) { AppLog.Info("初始化开机自启失败: " + ex.Message); }
    }

    private static string[] ParseShareArgs(string[] args)
    {
        int idx = Array.IndexOf(args, "--share");
        if (idx < 0) return Array.Empty<string>();
        return args.Skip(idx + 1).Where(a => !string.IsNullOrWhiteSpace(a)).ToArray();
    }

    private async Task IpcLoopAsync()
    {
        if (_ipc == null) return;
        while (!_shutdown.IsCancellationRequested)
        {
            try
            {
                using var client = await _ipc.AcceptTcpClientAsync(_shutdown.Token);
                using var sr = new StreamReader(client.GetStream(), Encoding.UTF8);
                var lines = new List<string>();
                string? line;
                while ((line = await sr.ReadLineAsync()) != null) lines.Add(line);
                _uiContext.Post(_ => OpenPicker(lines.ToArray()), null);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
        }
    }

    private static readonly string IpcPortPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Sender", "ipc_port.txt");

    private static TcpListener StartIpcListener()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(IpcPortPath)!);
        for (int port = Protocol.IpcPort; port < Protocol.IpcPort + 24; port++)
        {
            try
            {
                var listener = new TcpListener(IPAddress.Loopback, port);
                listener.Start();
                File.WriteAllText(IpcPortPath, port.ToString());
                AppLog.Info("IPC 监听端口: " + port);
                return listener;
            }
            catch (SocketException) { }
        }
        throw new IOException("无法绑定本机 IPC 端口");
    }

    internal static void ForwardToRunningInstance(string[] args)
    {
        try
        {
            int port = Protocol.IpcPort;
            if (File.Exists(IpcPortPath) && int.TryParse(File.ReadAllText(IpcPortPath).Trim(), out int saved))
                port = saved;
            using var client = new TcpClient();
            client.Connect(IPAddress.Loopback, port);
            using var sw = new StreamWriter(client.GetStream(), new UTF8Encoding(false));
            foreach (var f in ParseShareArgs(args)) sw.WriteLine(f);
            sw.Flush();
        }
        catch { }
    }

    private void OpenPicker(string[] files)
    {
        AppLog.Info("OpenPicker 进入 files=" + files.Length);
        if (files.Length > 0) _pickerFiles = files;
        if (_picker != null && !_picker.IsDisposed)
        {
            _picker.SetFileCount(_pickerFiles.Length);
            if (files.Length > 0) _picker.SetStatus($"已接收 {_pickerFiles.Length} 个预选文件，点击手机图标发送");
            _picker.Activate();
            return;
        }
        _picker = new DevicePickerForm(_pickerFiles.Length, OnPhonePickedAsync)
        {
            OnPickFilesRequested = PickPendingFilesAsync
        };
        AppLog.Info("OpenPicker 窗体已创建");
        _picker.FormClosed += (_, _) => _picker = null;
        _picker.Show();
        AppLog.Info("OpenPicker 窗体已显示");
        _picker.Activate();
        _picker.SetPeers(_ble.Peers);
        AppLog.Info("OpenPicker 已同步设备列表");
        if (_pickerFiles.Length > 0)
            _picker.SetStatus($"已选 {_pickerFiles.Length} 个文件，点击手机图标即可发送");
        else
            _picker.SetStatus("点击手机图标即可选择文件（可多选）并发送");
    }

    private Task PickPendingFilesAsync()
    {
        if (_busy) { _picker?.SetStatus("当前已有传输任务进行中"); return Task.CompletedTask; }
        using var dlg = DevicePickerForm.CreateFileDialog();
        if (_picker != null)
        {
            if (dlg.ShowDialog(_picker) == DialogResult.OK && dlg.FileNames.Length > 0)
                _pickerFiles = dlg.FileNames;
        }
        else if (dlg.ShowDialog() == DialogResult.OK && dlg.FileNames.Length > 0)
        {
            _pickerFiles = dlg.FileNames;
        }
        _picker?.SetFileCount(_pickerFiles.Length);
        if (_pickerFiles.Length > 0)
            _picker?.SetStatus($"已选择 {_pickerFiles.Length} 个文件，点击手机图标开始发送");
        return Task.CompletedTask;
    }

    private async Task OnPhonePickedAsync(BlePeer peer)
    {
        if (_busy) { _picker?.SetStatus("当前已有传输任务进行中，请稍候"); return; }

        string[] files = _pickerFiles.Where(File.Exists).ToArray();
        if (files.Length == 0)
        {
            using var dlg = DevicePickerForm.CreateFileDialog();
            DialogResult r = _picker != null ? dlg.ShowDialog(_picker) : dlg.ShowDialog();
            if (r != DialogResult.OK || dlg.FileNames.Length == 0)
            {
                _picker?.ResetSendRing();
                _picker?.SetStatus("未选择文件，已取消");
                return;
            }
            files = dlg.FileNames;
            _pickerFiles = files;
            _picker?.SetFileCount(files.Length);
        }

        _activeSendPeerIdentity = peer.Identity;
        _activePeerName = peer.Name;
        _picker?.BeginSendRing(peer.Identity);
        await StartSendToPhoneAsync(peer, files);
    }

    private void Ble_PeerUpdated(BlePeer peer)
    {
        // 设备列表由 _peerRefreshTimer 每 2 秒统一同步，避免 BLE 分片/心跳高频触发 WinForms 跨线程刷新
    }

    private void Ble_LinkEstablished(BleLink link)
    {
        // 入站/出站链路都发送 hello：平板侧依赖它学习本机 WFD 设备名（主机名），
        // 否则平板只知道蓝牙名称（可能与 WFD 设备名不同），connectToPc 按名字匹配会失败
        _ = link.SendJsonAsync(new { t = "hello", name = Protocol.LocalName, id = Protocol.LocalDeviceId, role = "pc" });
        if (!link.IsOutbound && link.PeerAddress != 0)
            _ble.RegisterInboundPeer(link.PeerAddress);
    }

    private void Ble_LinkClosed(BleLink link)
    {
        // 仅在握手/等待确认阶段因蓝牙断开而终止；一旦进入 P2P/TCP 阶段，BLE 断开属于正常现象，不影响传输
        if (_busy && !_tcpStarted && !_p2pInvited && ReferenceEquals(link, _sessionLink))
        {
            string? peerFail = _peerFailReason;
            AppLog.Info("握手阶段 BLE 链路断开，结束本次会话");
            EndSession();
            if (string.IsNullOrEmpty(peerFail))
            {
                _picker?.SetStatus("蓝牙连接已断开，本次发送已取消");
                if (_incoming != null && !_incoming.IsDisposed) _incoming.ShowError("蓝牙连接已断开，本次接收已取消");
            }
        }
    }

    /// <summary>
    /// 会话内消息必须携带非空且与当前会话一致的 sid，且当前确实有活动会话。
    /// 拒绝空 sid 可防止附近任意蓝牙设备发一条消息就取消或干扰正在进行的传输。
    /// </summary>
    private bool IsSessionMessage(JsonElement root)
    {
        string sid = Protocol.GetString(root, "sid");
        return _busy && !string.IsNullOrEmpty(sid) && sid == _sessionId;
    }

    private void Ble_Message(BleLink link, byte[] data)
    {
        try
        {
            using var doc = JsonDocument.Parse(data);
            var root = doc.RootElement;
            string type = Protocol.GetString(root, "t");
            AppLog.Info($"BLE 收到消息 t={type} sid={Protocol.GetString(root, "sid")} id={Protocol.GetString(root, "id")} name={Protocol.GetString(root, "name")}");
            // 任意携带唯一编码的消息都可用于升级设备身份与真实名称，避免仅依赖广播或 hello
            string peerId = Protocol.GetString(root, "id");
            if (!string.IsNullOrWhiteSpace(peerId) && link.PeerAddress != 0)
            {
                _ble.UpdatePeerInfo(link.PeerAddress, Protocol.GetString(root, "name"), peerId);
            }
            switch (type)
            {
                case "hello":
                    link.PeerName = Protocol.GetString(root, "name", link.PeerName);
                    _ = TrySend(link, new { t = "hello_ack", name = Protocol.LocalName, id = Protocol.LocalDeviceId });
                    break;
                case "hello_ack":
                    link.PeerName = Protocol.GetString(root, "name", link.PeerName);
                    break;
                // 说明：v2.0.9+ 的传输控制（start/decision/ready/result）全部走 Wi-Fi Direct P2P TCP 通道，
                // 旧版经 BLE 传输的 start/decision/wifi/progress 兼容路径已移除；BLE 仅用于发现、心跳与 wfd_invite 邀请。
                case "result":
                {
                    if (!IsSessionMessage(root)) break;
                    bool ok = Protocol.GetBool(root, "ok");
                    string msg = Protocol.GetString(root, "msg", ok ? "传输完成" : "传输失败");
                    AppLog.Info($"收到手机 BLE result: ok={ok}, msg={msg}");
                    // 成功回执以 TCP 通道为准，这里只处理失败：立即停止本地会话，避免继续写已断开的套接字
                    if (!ok)
                    {
                        _peerFailReason = msg;
                        _transferCts?.Cancel();
                        _sessionCts?.Cancel();
                        EndSession();
                        _picker?.SetStatus("手机端未完成：" + msg);
                        ShowTrayTip("手机端未完成：" + msg);
                    }
                    break;
                }
                case "cancel":
                    if (!IsSessionMessage(root)) break;
                    _sessionCts?.Cancel();
                    EndSession();
                    _picker?.SetStatus("对方已取消本次发送");
                    break;
            }
        }
        catch (Exception ex) { AppLog.Info("Ble_Message exception: " + ex); }
    }

    // ==================== 电脑 -> 手机 ====================
    private async Task StartSendToPhoneAsync(BlePeer peer, string[] files)
    {
        if (files.Length == 0) { EndSession(); _picker?.SetStatus("未选择文件"); return; }
        if (!TryBeginSession()) { _picker?.ResetSendRing(); _picker?.SetStatus("当前已有传输任务进行中"); return; }

        var cts = _sessionCts!;
        string sid = _sessionId;
        var token = cts.Token;
        // 阶段超时用独立 Timer：解除超时只需 Dispose，不会触发「超时回调」误杀会话
        _sessionDeadlineTick = Environment.TickCount64 + 120_000;
        try { _phaseTimer?.Dispose(); } catch { }
        _phaseTimer = new System.Threading.Timer(_ =>
        {
            if (!token.IsCancellationRequested && ReferenceEquals(_sessionCts, cts) && !_tcpStarted)
            {
                EndSessionIfCurrent(cts);
                _picker?.SetStatus("等待手机响应或 Wi-Fi 连接超时，已恢复");
            }
        }, null, TimeSpan.FromSeconds(120), Timeout.InfiniteTimeSpan);

        try
        {
            _picker?.UpdateSendRing(peer.Identity, -1, $"正在通过蓝牙连接 {peer.Name}…");
            using var connCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            // 对端 GATT 服务端未就绪时服务发现可能长时间停滞，放宽外层超时让重试有机会执行
            connCts.CancelAfter(TimeSpan.FromSeconds(75));
            var link = await _ble.ConnectAsync(peer.Address, connCts.Token);
            _sessionLink = link;

            var items = files.Select(f => new FileInfo(f)).Where(f => f.Exists).ToList();
            if (items.Count == 0) throw new FileNotFoundException("选中的文件不存在或已被移动");
            _pendingSendFiles = items.Select(f => f.FullName).ToList();

            // 仅通过 BLE 发送极短的 P2P 邀请，随后手机发起原生 Wi-Fi Direct 接入，
            // 文件列表、确认与传输全部走 P2P TCP 控制通道。
            // 邀请发出后 BLE 断开属于正常现象（P2P 与 BLE 共存时蓝牙栈常会断开），不再视为握手失败。
            _p2pInvited = true;
            await link.SendJsonAsync(new
            {
                t = "wfd_invite",
                dir = "c2p",
                sid,
                name = Protocol.LocalName,
                id = Protocol.LocalDeviceId,
                count = items.Count
            });
            _picker?.UpdateSendRing(peer.Identity, -1, $"已邀请 {peer.Name} 建立原生 Wi-Fi Direct（{items.Count} 个文件）…");
            AppLog.Info($"已发送 wfd_invite sid={sid} files={items.Count}");
        }
        catch (Exception ex)
        {
            AppLog.Info("StartSendToPhoneAsync failed: " + ex);
            EndSessionIfCurrent(cts);
            _picker?.SetStatus("发起发送失败：" + (ex is OperationCanceledException ? "蓝牙连接超时" : ex.Message));
        }
    }

    // ==================== 原生 Wi-Fi Direct P2P 建立后的 TCP 控制通道 ====================
    /// <summary>
    /// 手机以标准 Wi-Fi Direct P2P Client 接入本机 GO 后，控制与文件全部走 P2P TCP，
    /// 不再依赖 BLE 写入，避免 Wi-Fi Direct 运行期间 BLE 链路失效。
    /// </summary>
    private async Task HandleNativePhoneAsync(NativeWfdManager.NativeLink link)
    {
        TcpClient? tcp = null;
        CancellationTokenSource? ownedCts = null;
        IncomingPopupForm? popup = null;
        bool sendDirection = false;
        bool tcpConnected = false;
        int epoch = 0;
        try
        {
            // 电脑 -> 手机：只有发送会话仍然存活时才复用该 P2P 连接
            sendDirection = _pendingSendFiles != null && _sessionCts != null;
            if (sendDirection)
            {
                ownedCts = _sessionCts;
                // Windows 可能对同一次接入多次回调；旧握手任务发现代数过期后不得干扰新任务
                epoch = Interlocked.Increment(ref _wfdHandlerEpoch);
            }
            AppLog.Info($"Native WFD TCP 通道启动: local={link.LocalIp} phone={link.RemoteIp} pendingSendFiles={_pendingSendFiles?.Count ?? -1} busy={_busy}");

            // 手机正在建立 TCP 监听，稍等后重试连接
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
            connectCts.CancelAfter(TimeSpan.FromSeconds(20));
            TcpClient? client = null;
            for (int attempt = 0; attempt < 20 && !connectCts.IsCancellationRequested; attempt++)
            {
                try
                {
                    client = new TcpClient();
                    client.Client.Bind(new IPEndPoint(link.LocalIp, 0));
                    await client.ConnectAsync(link.RemoteIp, Protocol.TcpPort, connectCts.Token);
                    break;
                }
                catch
                {
                    try { client?.Dispose(); } catch { }
                    client = null;
                    await Task.Delay(400, connectCts.Token);
                }
            }
            if (client == null) throw new IOException("无法连接手机 Wi-Fi Direct TCP 服务");
            tcp = client;
            TrackNativeLink(link);
            var stream = tcp.GetStream();
            using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
            var token = sessionCts.Token;
            await Protocol.WriteJsonAsync(stream, new { t = "hello", id = Protocol.LocalDeviceId, name = Protocol.LocalName }, token);

            // 电脑 -> 手机：P2P TCP 通道发送文件列表并等待手机确认，全部控制与文件都走 TCP
            if (sendDirection)
            {
                var sendCts = ownedCts!;
                var sendToken = CancellationTokenSource.CreateLinkedTokenSource(sendCts.Token, _shutdown.Token).Token;
                string[] filesSnapshot = _pendingSendFiles!.ToArray();
                string identity = _activeSendPeerIdentity;
                string sendSid = _sessionId;
                // TCP 已建立：此后的失败（ready/decision 超时或断开）按真实错误上报，不再重连等待；
                // 阶段 Timer 保持运行直到手机确认接收（_tcpStarted=true），作为整段握手的最终兜底。
                tcpConnected = true;
                string? readyLine;
                using (var readyCts = CancellationTokenSource.CreateLinkedTokenSource(sendToken))
                {
                    readyCts.CancelAfter(TimeSpan.FromSeconds(15));
                    try { readyLine = await Protocol.ReadLineAsync(stream, readyCts.Token); }
                    catch (OperationCanceledException) when (!sendToken.IsCancellationRequested)
                    { throw new IOException("手机未发送就绪信号"); }
                }
                if (readyLine == null) throw new IOException("手机未发送就绪信号");
                await Protocol.WriteJsonAsync(stream, new
                {
                    t = "start", dir = "c2p", sid = sendSid,
                    name = Protocol.LocalName, id = Protocol.LocalDeviceId,
                    count = filesSnapshot.Length,
                    files = filesSnapshot.Select(f => new { n = Path.GetFileName(f), s = new FileInfo(f).Length }).ToArray()
                }, sendToken);
                string? decisionLine;
                using (var decisionCts = CancellationTokenSource.CreateLinkedTokenSource(sendToken))
                {
                    // 手机侧确认弹窗最长 75 秒自动拒绝，这里给 90 秒余量，避免无限等待
                    decisionCts.CancelAfter(TimeSpan.FromSeconds(90));
                    try { decisionLine = await Protocol.ReadLineAsync(stream, decisionCts.Token); }
                    catch (OperationCanceledException) when (!sendToken.IsCancellationRequested)
                    { throw new IOException("等待手机接收确认超时"); }
                }
                if (decisionLine == null) throw new IOException("等待手机接收确认时连接断开");
                using var decisionDoc = JsonDocument.Parse(decisionLine);
                if (!Protocol.GetBool(decisionDoc.RootElement, "ok"))
                {
                    EndSessionIfCurrent(sendCts);
                    _picker?.SetStatus("手机端已拒绝接收");
                    ShowTrayTip("手机端已拒绝接收");
                    return;
                }
                _tcpStarted = true;
                try { _phaseTimer?.Dispose(); } catch { }
                _phaseTimer = null;
                _picker?.UpdateSendRing(identity, 0, $"开始发送 {filesSnapshot.Length} 个文件…");
                var sendProgress = new Progress<double>(p =>
                    _picker?.UpdateSendRing(identity, Math.Min(0.999, p), $"正在发送… {p * 100:0}%"));
                var sendResult = await TransferManager.SendStreamAsync(stream, filesSnapshot, sendProgress, sendToken, sendSid);
                _picker?.UpdateSendRing(identity, 0.999, "已传完，等待手机确认保存…");
                string? resLine = null;
                try
                {
                    using var resCts = CancellationTokenSource.CreateLinkedTokenSource(sendToken);
                    resCts.CancelAfter(TimeSpan.FromSeconds(60));
                    resLine = await Protocol.ReadLineAsync(stream, resCts.Token);
                }
                catch (OperationCanceledException) when (!sendToken.IsCancellationRequested)
                {
                    AppLog.Info("等待手机 result 确认超时，按已传完处理");
                }
                string? phoneMsg = null;
                if (!string.IsNullOrWhiteSpace(resLine))
                {
                    try
                    {
                        using var resDoc = JsonDocument.Parse(resLine);
                        phoneMsg = Protocol.GetString(resDoc.RootElement, "msg");
                    }
                    catch { }
                }
                // 手机显式回 ok=false 才算手机端失败；仅超时未回执视为已传完
                bool phoneFailed = resLine != null && resLine.Contains("\"ok\":false");
                bool allOk = sendResult.Ok && !phoneFailed;
                if (allOk) _picker?.UpdateSendRing(identity, 1, "手机已确认保存，发送完成");
                EndSessionIfCurrent(sendCts);
                string summary = allOk
                    ? sendResult.Message + "，发送完成"
                    : "发送未完成：" + (phoneFailed && !string.IsNullOrEmpty(phoneMsg) ? phoneMsg : sendResult.Message);
                _picker?.SetStatus(summary);
                ShowTrayTip(summary);
                return;
            }

            string? startLine;
            using (var startCts = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                // 残留/无效 P2P 连接不应无限期占用任务：15 秒内收不到传输请求即放弃
                startCts.CancelAfter(TimeSpan.FromSeconds(15));
                startLine = await Protocol.ReadLineAsync(stream, startCts.Token);
            }
            if (startLine == null) throw new IOException("手机未发送传输请求");
            using var startDoc = JsonDocument.Parse(startLine);
            var root = startDoc.RootElement;
            string sid = Protocol.GetString(root, "sid");
            if (string.IsNullOrEmpty(sid)) sid = Guid.NewGuid().ToString("N")[..8];
            if (!TryBeginSession(sid))
            {
                await Protocol.WriteJsonAsync(stream, new { t = "decision", ok = false, sid }, token);
                return;
            }
            ownedCts = _sessionCts!;
            var cts = ownedCts;
            var sessionToken = cts.Token;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(sessionToken, _shutdown.Token);
            token = linked.Token;
            var files = Protocol.GetFiles(root);
            long expected = files.Sum(f => f.Size);
            string senderName = Protocol.GetString(root, "name");
            if (string.IsNullOrWhiteSpace(senderName)) senderName = link.RemoteIp.ToString();
            AppLog.Info($"TCP 收到手机 start: sid={sid} files={files.Count} name={senderName}");

            popup = await CreateIncomingPopupAsync(senderName, files.Count, expected);
            _incoming = popup;
            popup.FormClosed += (_, _) => { if (ReferenceEquals(_incoming, popup)) _incoming = null; };
            using var reg = sessionToken.Register(() =>
            {
                try { if (!popup.IsDisposed && popup.IsHandleCreated) popup.BeginInvoke(new Action(() => popup.Close())); } catch { }
            });
            string? decision = await popup.Decision;
            if (decision == null)
            {
                await Protocol.WriteJsonAsync(stream, new { t = "decision", ok = false, sid }, token);
                EndSessionIfCurrent(cts);
                return;
            }
            if (token.IsCancellationRequested || !ReferenceEquals(_sessionCts, cts)) return;
            string saveDir = decision.Length == 0 ? SenderConfig.DefaultSaveDirectory : decision;
            await Protocol.WriteJsonAsync(stream, new { t = "decision", ok = true, sid }, token);
            await Protocol.WriteJsonAsync(stream, new { t = "ready", dir = "p2c", sid }, token);
            popup.ShowReceiving();
            _tcpStarted = true;
            try { _phaseTimer?.Dispose(); } catch { }
            _phaseTimer = null;
            var progress = new Progress<double>(p => popup.UpdateProgress(p));
            var result = await TransferManager.ReceiveStreamAsync(stream, saveDir, expected, progress, token, sid);
            await Protocol.WriteJsonAsync(stream, new { t = "result", ok = result.Ok, sid, msg = result.Message }, token);
            // 先解除「会话取消自动关窗」绑定并展示完成态，再结束会话，否则完成弹窗会被立即关掉
            reg.Dispose();
            if (!popup.IsDisposed) popup.ShowFinished(result.Message, saveDir);
            ShowTrayTip(result.Message);
            EndSessionIfCurrent(cts);
        }
        catch (Exception ex)
        {
            AppLog.Info("Native WFD TCP 通道异常: " + ex);
            // 旧握手任务：已被更新的接入取代，只记日志，不得结束当前会话
            if (sendDirection && !_tcpStarted && epoch != Volatile.Read(ref _wfdHandlerEpoch))
            {
                AppLog.Info($"发送握手任务 #{epoch} 已被更新的连接 #{Volatile.Read(ref _wfdHandlerEpoch)} 取代，安静退出");
                return;
            }
            // 只有本次确实持有会话时才负责报错与复位；残留 P2P 重连等无会话错误只记日志，避免污染托盘状态
            bool ownsSession = ownedCts != null && ReferenceEquals(_sessionCts, ownedCts);
            if (!ownsSession) return;
            // 电脑->手机：尚未建立 P2P TCP 前链路可能闪断，保持会话等待手机重新接入，由阶段 Timer 兜底
            if (sendDirection && !_tcpStarted && !tcpConnected)
            {
                long remaining = _sessionDeadlineTick - Environment.TickCount64;
                if (remaining > 500)
                {
                    try { _phaseTimer?.Change((int)Math.Min(35000, remaining), Timeout.Infinite); } catch { }
                    _picker?.SetStatus("Wi-Fi Direct 连接中断，等待手机重新接入…");
                    AppLog.Info($"发送握手阶段链路中断，保留会话等待重连（{Math.Min(35, remaining / 1000)} 秒兜底）");
                    return;
                }
            }
            string friendly = ex is OperationCanceledException ? "传输已取消" : TransferManager.DescribeNetException(ex);
            if (!string.IsNullOrEmpty(_peerFailReason)) friendly = _peerFailReason!;
            if (!string.IsNullOrEmpty(friendly) && tcp != null)
            {
                try
                {
                    using var notifyCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    await Protocol.WriteJsonAsync(tcp.GetStream(), new { t = "result", ok = false, sid = _sessionId, msg = friendly }, notifyCts.Token);
                }
                catch { }
            }
            if (popup != null && !popup.IsDisposed) popup.ShowError("接收失败：" + friendly);
            EndSessionIfCurrent(ownedCts!);
            if (sendDirection)
            {
                _picker?.SetStatus("发送失败：" + friendly);
                ShowTrayTip("发送失败：" + friendly);
            }
            else
            {
                _picker?.SetStatus("接收失败：" + friendly);
                ShowTrayTip("接收失败：" + friendly);
            }
        }
        finally
        {
            try { tcp?.Dispose(); } catch { }
        }
    }

    // ==================== 手机 -> 电脑 ====================
    /// <summary>WinForms 控件必须在 UI 线程创建与显示，否则 BLE 回调线程上弹窗不可见。</summary>
    private Task<IncomingPopupForm> CreateIncomingPopupAsync(string senderName, int fileCount, long expectedBytes)
    {
        var tcs = new TaskCompletionSource<IncomingPopupForm>(TaskCreationOptions.RunContinuationsAsynchronously);
        _uiContext.Post(_ =>
        {
            try
            {
                var popup = new IncomingPopupForm(senderName, fileCount, expectedBytes);
                popup.Show();
                tcs.TrySetResult(popup);
            }
            catch (Exception ex) { tcs.TrySetException(ex); }
        }, null);
        return tcs.Task;
    }

    private static async Task TrySend(BleLink link, object obj)
    {
        try { await link.SendJsonAsync(obj); }
        catch (Exception ex)
        {
            AppLog.Info("BLE TrySend failed: " + ex.Message);
            // 订阅已失效的入站链路不可再用，标记关闭以便下次连接重建链路
            if (ex.Message.Contains("无订阅")) link.NotifyClosed();
        }
    }

    private bool TryBeginSession(string? sid = null)
    {
        lock (_sessionLock)
        {
            if (_busy) return false;
            _busy = true;
            _tcpStarted = false;
            _p2pInvited = false;
            _peerFailReason = null;
            _sessionId = string.IsNullOrEmpty(sid) ? Guid.NewGuid().ToString("N")[..8] : sid;
            _sessionCts = new CancellationTokenSource();
            _transferCts = null;
            AppLog.Info("开始新会话 sid=" + _sessionId);
            return true;
        }
    }

    private void TrackNativeLink(NativeWfdManager.NativeLink link)
    {
        lock (_sessionLock)
        {
            var old = _activeNativeLink;
            _activeNativeLink = link;
            if (old != null) _ = Task.Run(async () => { await Task.Delay(2000); old.Dispose(); });
        }
    }

    private void ReleaseNativeLink()
    {
        NativeWfdManager.NativeLink? old;
        lock (_sessionLock)
        {
            old = _activeNativeLink;
            _activeNativeLink = null;
        }
        if (old != null) _ = Task.Run(async () => { await Task.Delay(2000); old.Dispose(); });
    }

    private void EndSessionIfCurrent(CancellationTokenSource cts)
    {
        lock (_sessionLock)
        {
            if (!ReferenceEquals(_sessionCts, cts)) return;
        }
        EndSession();
    }

    private void EndSession()
    {
        ReleaseNativeLink();
        try { _phaseTimer?.Dispose(); } catch { }
        _phaseTimer = null;
        Interlocked.Increment(ref _wfdHandlerEpoch);
        try { _sessionCts?.Cancel(); } catch { }
        lock (_sessionLock)
        {
            _sessionCts = null;
            _pendingSendFiles = null;
            _sessionLink = null;
            _busy = false;
            _tcpStarted = false;
            _p2pInvited = false;
        }
        // 任务结束后清空预选文件与进度环，恢复设备选择器初始状态
        _pickerFiles = Array.Empty<string>();
        _activeSendPeerIdentity = "";
        _picker?.ResetSendRing();
        _picker?.ResetIdleStatus();
    }

    private void ShowTrayTip(string text)
    {
        try { _tray.ShowBalloonTip(4000, "sender", text, ToolTipIcon.Info); } catch { }
    }

    private void ExitApplication()
    {
        _shutdown.Cancel();
        _peerRefreshTimer.Stop();
        try { _ipc?.Stop(); } catch { }
        _ble.Stop();
        _nativeWfd.Stop();
        try { _activeNativeLink?.Dispose(); } catch { }
        _activeNativeLink = null;
        _tray.Visible = false;
        _tray.Dispose();
        ExitThread();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _peerRefreshTimer.Dispose();
            try { _phaseTimer?.Dispose(); } catch { }
            _phaseTimer = null;
            try { _shutdown.Cancel(); _ipc?.Stop(); } catch { }
            _ble.Stop();
            _nativeWfd.Stop();
            _tray.Dispose();
        }
        base.Dispose(disposing);
    }
}
