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
    private readonly TcpListener _ipc;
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
    private int _wifiPhaseStarted;
    private string _sessionId = "";
    private string? _peerFailReason;
    private CancellationTokenSource? _phaseTimeoutCts;
    private TaskCompletionSource<bool>? _completionWaiter;
    private double _remoteProgress = -1;
    private DateTime _remoteProgressAt = DateTime.MinValue;
    private double _lastBleProgressSent = -1;
    private DateTime _lastBleProgressSentAt = DateTime.MinValue;
    private readonly System.Windows.Forms.Timer _peerRefreshTimer = new() { Interval = 2000 };

    public MainApplicationContext(string[] args)
    {
        _uiContext = SynchronizationContext.Current ?? new SynchronizationContext();
        string exe = Environment.ProcessPath ?? Application.ExecutablePath;
        ShellIntegration.RegisterShellMenu(exe);
        ShellIntegration.SetAutoStart(true, exe);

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
        miAuto.Click += (_, _) => { ShellIntegration.SetAutoStart(!miAuto.Checked, exe); miAuto.Checked = !miAuto.Checked; };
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

        _ipc = StartIpcListener();
        _ = IpcLoopAsync();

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

    private static string[] ParseShareArgs(string[] args)
    {
        int idx = Array.IndexOf(args, "--share");
        if (idx < 0) return Array.Empty<string>();
        return args.Skip(idx + 1).Where(a => !string.IsNullOrWhiteSpace(a)).ToArray();
    }

    private async Task IpcLoopAsync()
    {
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
        if (link.IsOutbound)
            _ = link.SendJsonAsync(new { t = "hello", name = Protocol.LocalName, id = Protocol.LocalDeviceId, role = "pc" });
        else if (link.PeerAddress != 0)
            _ble.RegisterInboundPeer(link.PeerAddress);
    }

    private void Ble_LinkClosed(BleLink link)
    {
        // 仅在握手/等待确认阶段因蓝牙断开而终止；TCP 传输阶段保持 Wi-Fi Direct 传输不受 BLE 断开影响
        if (_busy && !_tcpStarted && ReferenceEquals(link, _sessionLink))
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

    private bool IsSessionMessage(JsonElement root)
    {
        string sid = Protocol.GetString(root, "sid");
        return string.IsNullOrEmpty(sid) || sid == _sessionId;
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
                case "start":
                    if (Protocol.GetString(root, "dir") == "p2c")
                        _ = HandleIncomingFromPhoneAsync(link, root.Clone());
                    break;
                case "decision":
                    if (IsSessionMessage(root)) _ = HandleDecisionAsync(link, root.Clone());
                    break;
                case "wifi":
                    if (IsSessionMessage(root)) _ = HandleWifiFromPhoneAsync(link, root.Clone());
                    break;
                case "progress":
                    if (IsSessionMessage(root) && Protocol.GetString(root, "dir") == "c2p")
                    {
                        // 手机（接收方）回报进度，电脑发送环以此为权威口径，保证双端百分比一致
                        double p = Math.Clamp(Protocol.GetDouble(root, "p", -1), 0, 1);
                        _remoteProgress = p;
                        _remoteProgressAt = DateTime.UtcNow;
                        if (_picker != null && !_picker.IsDisposed)
                            _picker.UpdateSendRing(_activeSendPeerIdentity, p, p >= 1 ? "手机已确认接收完成…" : $"正在发送… {p * 100:0}%");
                    }
                    break;
                case "result":
                {
                    if (!IsSessionMessage(root)) break;
                    bool ok = Protocol.GetBool(root, "ok");
                    string msg = Protocol.GetString(root, "msg", ok ? "传输完成" : "传输失败");
                    AppLog.Info($"收到对方 result: ok={ok}, msg={msg}");
                    if (ok)
                    {
                        if (!_tcpStarted) _picker?.SetStatus(msg);
                        // 手机已确认文件落盘：立即唤醒电脑端「等待对方确认」任务，保证双端同步结束
                        _completionWaiter?.TrySetResult(true);
                    }
                    else
                    {
                        // 对方主动报错时立即停止本地传输，避免继续写已断开的套接字产生二次错误并反向覆盖对方提示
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
        _phaseTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        _phaseTimeoutCts.CancelAfter(TimeSpan.FromSeconds(120));
        _phaseTimeoutCts.Token.Register(() =>
        {
            if (!token.IsCancellationRequested && ReferenceEquals(_sessionCts, cts) && !_tcpStarted)
            {
                EndSessionIfCurrent(cts);
                _picker?.SetStatus("等待手机响应或 Wi-Fi 连接超时，已恢复");
            }
        });

        try
        {
            _picker?.UpdateSendRing(peer.Identity, -1, $"正在通过蓝牙连接 {peer.Name}…");
            using var connCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            connCts.CancelAfter(TimeSpan.FromSeconds(15));
            var link = await _ble.ConnectAsync(peer.Address, connCts.Token);
            _sessionLink = link;

            var items = files.Select(f => new FileInfo(f)).Where(f => f.Exists).ToList();
            if (items.Count == 0) throw new FileNotFoundException("选中的文件不存在或已被移动");
            _pendingSendFiles = items.Select(f => f.FullName).ToList();

            // 仅通过 BLE 发送极短的 P2P 邀请，随后手机发起原生 Wi-Fi Direct 接入，
            // 文件列表、确认与传输全部走 P2P TCP 控制通道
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

    private Task HandleDecisionAsync(BleLink link, JsonElement root)
    {
        if (!Protocol.GetBool(root, "ok"))
        {
            EndSession();
            _picker?.SetStatus("手机端已拒绝接收");
            return Task.CompletedTask;
        }
        if (_tcpStarted) return Task.CompletedTask;
        _picker?.UpdateSendRing(_activeSendPeerIdentity, -1, "手机已接受，等待手机建立 Wi-Fi Direct 组…");
        return Task.CompletedTask;
    }

    private async Task HandleWifiFromPhoneAsync(BleLink link, JsonElement root)
    {
        if (_pendingSendFiles == null || _sessionCts == null || _tcpStarted) return;
        if (Interlocked.Exchange(ref _wifiPhaseStarted, 1) != 0) return; // 防止重复 wifi 消息并发启动两次 Wi-Fi 连接

        var cts = _sessionCts!;
        var token = cts.Token;
        string sid = _sessionId;
        string[] filesSnapshot = _pendingSendFiles.ToArray();
        var wifi = Protocol.GetWifi(root);
        if (wifi == null)
        {
            EndSessionIfCurrent(cts);
            _picker?.SetStatus("Wi-Fi 参数无效，已取消");
            return;
        }

        int port = wifi.Port > 0 ? wifi.Port : Protocol.TcpPort;
        IPAddress localIp, remoteIp;
        try
        {
            using var wlanCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            wlanCts.CancelAfter(TimeSpan.FromSeconds(40));
            _picker?.UpdateSendRing(_activeSendPeerIdentity, -1, "正在等待手机通过原生 Wi-Fi Direct 接入…");
            var nativeLink = await _nativeWfd.WaitForPhoneAsync(wlanCts.Token);
            TrackNativeLink(nativeLink);
            localIp = nativeLink.LocalIp;
            remoteIp = nativeLink.RemoteIp;

            token.ThrowIfCancellationRequested();
            _tcpStarted = true;
            try { _phaseTimeoutCts?.Cancel(); } catch { }

            string identity = _activeSendPeerIdentity;
            _picker?.UpdateSendRing(identity, 0, $"开始发送 {filesSnapshot.Length} 个文件…");
            using var linkedTransferCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            _transferCts = linkedTransferCts;
            var progress = new Progress<double>(p =>
            {
                // 双端统一按实际已传输字节 / 总字节计算进度，不做 BLE 回报钳制
                _picker?.UpdateSendRing(identity, Math.Min(0.999, p), $"正在发送… {p * 100:0}%");
            });
            var waiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _completionWaiter = waiter;
            var result = await TransferManager.SendFilesAsync(localIp, remoteIp, port, filesSnapshot, progress, linkedTransferCts.Token, sid);
            _picker?.UpdateSendRing(identity, 0.999, "已传完，等待手机确认保存…");
            await TrySend(link, new { t = "result", ok = result.Ok, sid, msg = result.Message });
            // 等待手机 BLE result 确认落盘后再显示「发送完成」，避免电脑先结束而手机仍在接收中
            try
            {
                await Task.WhenAny(waiter.Task, Task.Delay(TimeSpan.FromSeconds(8), linkedTransferCts.Token));
            }
            catch (OperationCanceledException) { }
            finally { if (ReferenceEquals(_completionWaiter, waiter)) _completionWaiter = null; }
            if (waiter.Task.IsCompletedSuccessfully)
                _picker?.UpdateSendRing(identity, 1, "手机已确认保存，发送完成");
            if (ReferenceEquals(_sessionCts, cts))
            {
                ShowTrayTip(result.Ok ? result.Message + "，发送完成" : "发送未完成：" + result.Message);
                EndSessionIfCurrent(cts);
            }
        }
        catch (Exception ex)
        {
            AppLog.Info("HandleWifiFromPhoneAsync 异常结束: " + ex);
            if (token.IsCancellationRequested || !ReferenceEquals(_sessionCts, cts))
            {
                // 会话已被对方失败/取消处理过，不再覆盖状态或反向发送 result 造成互相覆盖
                return;
            }
            string friendly = ex is OperationCanceledException ? "传输已取消" : TransferManager.DescribeNetException(ex);
            await TrySend(link, new { t = "result", ok = false, sid, msg = friendly });
            EndSessionIfCurrent(cts);
            _picker?.SetStatus("发送失败：" + friendly);
            ShowTrayTip("发送失败：" + friendly);
        }
    }

    // ==================== 原生 Wi-Fi Direct P2P 建立后的 TCP 控制通道 ====================
    /// <summary>
    /// 手机以标准 Wi-Fi Direct P2P Client 接入本机 GO 后，控制与文件全部走 P2P TCP，
    /// 不再依赖 BLE 写入，避免 Wi-Fi Direct 运行期间 BLE 链路失效。
    /// </summary>
    private async Task HandleNativePhoneAsync(NativeWfdManager.NativeLink link)
    {
        IPAddress? localIp = null;
        try
        {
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
            using var tcp = client;
            localIp = link.LocalIp;
            var stream = tcp.GetStream();
            using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
            var token = sessionCts.Token;
            await Protocol.WriteJsonAsync(stream, new { t = "hello", id = Protocol.LocalDeviceId, name = Protocol.LocalName }, token);

            // 电脑 -> 手机：复用已建立的 P2P TCP 通道发送文件列表并等待手机确认
            if (_pendingSendFiles != null)
            {
                var sendCts = _sessionCts!;
                var sendToken = CancellationTokenSource.CreateLinkedTokenSource(sendCts.Token, _shutdown.Token).Token;
                string[] filesSnapshot = _pendingSendFiles.ToArray();
                string identity = _activeSendPeerIdentity;
                string sendSid = _sessionId;
                string? readyLine = await Protocol.ReadLineAsync(stream, sendToken);
                if (readyLine == null) throw new IOException("手机未发送就绪信号");
                await Protocol.WriteJsonAsync(stream, new
                {
                    t = "start", dir = "c2p", sid = sendSid,
                    name = Protocol.LocalName, id = Protocol.LocalDeviceId,
                    count = filesSnapshot.Length,
                    files = filesSnapshot.Select(f => new { n = Path.GetFileName(f), s = new FileInfo(f).Length }).ToArray()
                }, sendToken);
                string? decisionLine = await Protocol.ReadLineAsync(stream, sendToken)
                    ?? throw new IOException("等待手机接收确认时连接断开");
                using var decisionDoc = JsonDocument.Parse(decisionLine);
                if (!Protocol.GetBool(decisionDoc.RootElement, "ok"))
                {
                    ShowTrayTip("手机端已拒绝接收");
                    EndSessionIfCurrent(sendCts);
                    return;
                }
                _tcpStarted = true;
                try { _phaseTimeoutCts?.Cancel(); } catch { }
                _picker?.UpdateSendRing(identity, 0, $"开始发送 {filesSnapshot.Length} 个文件…");
                var sendProgress = new Progress<double>(p =>
                    _picker?.UpdateSendRing(identity, Math.Min(0.999, p), $"正在发送… {p * 100:0}%"));
                var sendResult = await TransferManager.SendStreamAsync(stream, filesSnapshot, sendProgress, sendToken, sendSid);
                _picker?.UpdateSendRing(identity, 0.999, "已传完，等待手机确认保存…");
                string? resLine = await Protocol.ReadLineAsync(stream, sendToken);
                bool phoneOk = resLine != null && resLine.Contains("\"ok\":true");
                _picker?.UpdateSendRing(identity, 1, phoneOk ? "手机已确认保存，发送完成" : "发送已完成");
                ShowTrayTip(sendResult.Ok ? sendResult.Message + "，发送完成" : "发送未完成：" + sendResult.Message);
                EndSessionIfCurrent(sendCts);
                return;
            }

            string? startLine = await Protocol.ReadLineAsync(stream, token);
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
            var cts = _sessionCts!;
            var sessionToken = cts.Token;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(sessionToken, _shutdown.Token);
            token = linked.Token;
            TrackNativeLink(link);
            var files = Protocol.GetFiles(root);
            long expected = files.Sum(f => f.Size);
            string senderName = Protocol.GetString(root, "name");
            if (string.IsNullOrWhiteSpace(senderName)) senderName = link.RemoteIp.ToString();
            AppLog.Info($"TCP 收到手机 start: sid={sid} files={files.Count} name={senderName}");

            var popup = await CreateIncomingPopupAsync(senderName, files.Count, expected);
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
                EndSessionIfCurrent(_sessionCts!);
                return;
            }
            string saveDir = decision.Length == 0 ? SenderConfig.DefaultSaveDirectory : decision;
            await Protocol.WriteJsonAsync(stream, new { t = "decision", ok = true, sid }, token);
            await Protocol.WriteJsonAsync(stream, new { t = "ready", dir = "p2c", sid }, token);
            popup.ShowReceiving();
            _tcpStarted = true;
            try { _phaseTimeoutCts?.Cancel(); } catch { }
            var progress = new Progress<double>(p => popup.UpdateProgress(p));
            var result = await TransferManager.ReceiveStreamAsync(stream, saveDir, expected, progress, token, sid);
            await Protocol.WriteJsonAsync(stream, new { t = "result", ok = result.Ok, sid, msg = result.Message }, token);
            ShowTrayTip(result.Ok ? result.Message : "接收失败：" + result.Message);
            EndSessionIfCurrent(cts);
        }
        catch (Exception ex)
        {
            AppLog.Info("Native WFD TCP 通道异常: " + ex);
            // 传输结束后的残留 P2P 重连请求不应污染托盘状态
            if (_busy) _picker?.SetStatus("原生 Wi-Fi Direct 传输失败：" + TransferManager.DescribeNetException(ex));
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

    private async Task HandleIncomingFromPhoneAsync(BleLink link, JsonElement root)
    {
        string sid = Protocol.GetString(root, "sid");
        if (string.IsNullOrEmpty(sid)) sid = Guid.NewGuid().ToString("N")[..8];
        if (!TryBeginSession(sid))
        {
            await TrySend(link, new { t = "decision", ok = false, sid });
            return;
        }
        var cts = _sessionCts!;
        var token = cts.Token;
        _sessionLink = link;
        _phaseTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        _phaseTimeoutCts.CancelAfter(TimeSpan.FromSeconds(90));

        var files = Protocol.GetFiles(root);
        var wifi = Protocol.GetWifi(root);
        AppLog.Info($"手机 start 解析: files={files.Count} wifi={(wifi == null ? "null" : wifi.Ssid + "/" + wifi.Ip + ":" + wifi.Port)}");
        if (wifi == null || files.Count == 0)
        {
            AppLog.Info("手机 start 缺少文件或 Wi-Fi 参数，拒绝本次发送");
            await TrySend(link, new { t = "decision", ok = false, sid });
            EndSessionIfCurrent(cts);
            return;
        }
        long expected = files.Sum(f => f.Size);
        string senderName = Protocol.GetString(root, "name");
        if (string.IsNullOrWhiteSpace(senderName)) senderName = string.IsNullOrWhiteSpace(link.PeerName) ? "手机" : link.PeerName;

        var popup = await CreateIncomingPopupAsync(senderName, files.Count, expected);
        _incoming = popup;
        popup.FormClosed += (_, _) => { if (ReferenceEquals(_incoming, popup)) _incoming = null; };
        using var reg = token.Register(() =>
        {
            try { if (!popup.IsDisposed && popup.IsHandleCreated) popup.BeginInvoke(new Action(() => popup.Close())); } catch { }
        });
        string? decision = await popup.Decision;

        if (decision == null)
        {
            await TrySend(link, new { t = "decision", ok = false, sid });
            if (!token.IsCancellationRequested) ShowTrayTip($"已拒绝「{senderName}」的 {files.Count} 个文件");
            EndSessionIfCurrent(cts);
            return;
        }
        if (token.IsCancellationRequested || !ReferenceEquals(_sessionCts, cts)) return;

        string saveDir = decision.Length == 0
            ? SenderConfig.DefaultSaveDirectory
            : decision;

        try
        {
            popup.ShowReceiving();
            IPAddress localIp, remoteIp;
            using var wlanCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            wlanCts.CancelAfter(TimeSpan.FromSeconds(40));
            popup.SetDetail("正在等待手机通过原生 Wi-Fi Direct 接入…");
            var nativeLink = await _nativeWfd.WaitForPhoneAsync(wlanCts.Token);
            TrackNativeLink(nativeLink);
            localIp = nativeLink.LocalIp;
            remoteIp = nativeLink.RemoteIp;
            token.ThrowIfCancellationRequested();
            _tcpStarted = true;
            try { _phaseTimeoutCts?.Cancel(); } catch { }

            // 进度不再通过 BLE 发送，避免高频消息挤占 BLE 控制链路
            var progress = new Progress<double>(p => popup.UpdateProgress(p));
            TransferResult result;
            if (wifi.Port > 0)
            {
                // 新版手机端已在 wifi.Port 开放 TCP 服务：电脑主动连接，避开 Windows 入站防火墙限制
                await link.SendJsonAsync(new { t = "decision", ok = true, tcp_client = true, sid });
                popup.SetDetail($"正在连接手机传输通道（{wifi.Ip}:{wifi.Port}）…");
                using var linkedTransferCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                _transferCts = linkedTransferCts;
                result = await TransferManager.ConnectAndReceiveAsync(localIp, remoteIp, wifi.Port, saveDir, expected, progress, linkedTransferCts.Token, sid);
            }
            else
            {
                // 兼容旧版手机端：电脑监听 7788 并通过 wifi_ready 告知手机本机 P2P IP
                await link.SendJsonAsync(new { t = "decision", ok = true, sid });
                var listening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var linkedTransferCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                _transferCts = linkedTransferCts;
                var receiveTask = TransferManager.ReceiveFilesAsync(localIp, saveDir, expected, progress,
                    linkedTransferCts.Token, () => listening.TrySetResult(), Protocol.TcpPort, sid);
                await listening.Task;
                await link.SendJsonAsync(new { t = "wifi_ready", ip = localIp.ToString() });
                result = await receiveTask;
            }

            await TrySend(link, new { t = "result", ok = true, msg = result.Message, sid });
            ShowTrayTip(result.Message);
            if (!popup.IsDisposed) popup.ShowFinished(result.Message, saveDir);
            else ShowTrayTip(result.Message + "，保存于 " + saveDir);
            await Task.Delay(1200); // 让最后的 ok 帧先送达手机
        }
        catch (Exception ex)
        {
            AppLog.Info("HandleIncomingFromPhoneAsync 异常结束: " + ex);
            string friendly = ex is OperationCanceledException ? "接收已取消" : TransferManager.DescribeNetException(ex);
            string reason = !string.IsNullOrEmpty(_peerFailReason) ? _peerFailReason! : friendly;
            if (!token.IsCancellationRequested && ReferenceEquals(_sessionCts, cts))
                await TrySend(link, new { t = "result", ok = false, msg = friendly, sid });
            if (!popup.IsDisposed) popup.ShowError("接收失败：" + reason);
            else ShowTrayTip("接收失败：" + reason);
        }
        finally { EndSessionIfCurrent(cts); }
    }

    private void SendBleProgress(BleLink link, string sid, string dir, double p)
    {
        var now = DateTime.UtcNow;
        if (p < 1 && p - _lastBleProgressSent < 0.03 && now - _lastBleProgressSentAt < TimeSpan.FromMilliseconds(600)) return;
        if (p < 1 && now - _lastBleProgressSentAt < TimeSpan.FromMilliseconds(220)) return;
        _lastBleProgressSent = p;
        _lastBleProgressSentAt = now;
        _ = TrySend(link, new { t = "progress", id = Protocol.LocalDeviceId, name = Protocol.LocalName, sid, dir, ok = true, p });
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
            _wifiPhaseStarted = 0;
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
        try { _phaseTimeoutCts?.Cancel(); _phaseTimeoutCts?.Dispose(); } catch { }
        _phaseTimeoutCts = null;
        try { _sessionCts?.Cancel(); } catch { }
        lock (_sessionLock)
        {
            _sessionCts = null;
            _pendingSendFiles = null;
            _sessionLink = null;
            _completionWaiter = null;
            _remoteProgress = -1;
            _remoteProgressAt = DateTime.MinValue;
            _lastBleProgressSent = -1;
            _lastBleProgressSentAt = DateTime.MinValue;
            _busy = false;
            _tcpStarted = false;
            _wifiPhaseStarted = 0;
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
        try { _ipc.Stop(); } catch { }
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
            try { _shutdown.Cancel(); _ipc.Stop(); } catch { }
            _ble.Stop();
            _nativeWfd.Stop();
            _tray.Dispose();
        }
        base.Dispose(disposing);
    }
}
