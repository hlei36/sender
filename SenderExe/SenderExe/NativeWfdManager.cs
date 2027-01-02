using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Windows.Devices.WiFiDirect;

namespace SenderExe;

/// <summary>
/// Windows 原生 Wi-Fi Direct Group Owner：
/// 常驻发布 P2P 广告，由 Android 以标准 Wi-Fi Direct P2P Client 协商接入，
/// 不使用「手机开热点、电脑连热点」的兼容模式，电脑原有 Wi-Fi 保持在线。
/// </summary>
public sealed class NativeWfdManager
{
    public sealed class NativeLink : IDisposable
    {
        private readonly WiFiDirectDevice _device;
        public IPAddress LocalIp { get; }
        public IPAddress RemoteIp { get; }

        internal NativeLink(WiFiDirectDevice device, IPAddress localIp, IPAddress remoteIp)
        {
            _device = device;
            LocalIp = localIp;
            RemoteIp = remoteIp;
            _device.ConnectionStatusChanged += (d, _) => AppLog.Info($"Native WFD 状态变更: {d.ConnectionStatus}");
        }

        public void Dispose()
        {
            try { _device.Dispose(); } catch { }
        }
    }

    private readonly object _gate = new();
    private WiFiDirectAdvertisementPublisher? _publisher;
    private WiFiDirectConnectionListener? _listener;
    private CancellationTokenSource? _watchdogCts;
    private int _recovering;
    private readonly object _reqLock = new();
    private TaskCompletionSource<NativeLink>? _pendingLink;
    private NativeLink? _readyLink;
    private CancellationTokenSource? _acceptCts;

    /// <summary>手机通过标准 P2P 接入后的回调（TCP 控制通道接管，不再依赖 BLE）。</summary>
    public Func<NativeLink, Task>? OnPhoneConnected;

    /// <summary>启动常驻原生 WFD GO 广告与连接监听，并挂上 8 秒自愈看门狗。</summary>
    public void Start()
    {
        lock (_gate)
        {
            if (_publisher != null) return;
            EnsureStartedLocked();
            if (_watchdogCts == null)
            {
                var cts = new CancellationTokenSource();
                _watchdogCts = cts;
                _ = Task.Run(() => WatchdogLoopAsync(cts.Token));
            }
        }
    }

    /// <summary>读取 WFD 广告模式配置。返回 true 表示使用自主 GO（autonomous）模式。</summary>
    /// <remarks>
    /// 部分无线网卡（实测 Intel AX200 + Windows 11 26200）在标准协商/监听模式下
    /// 无法被手机端 Wi-Fi Direct 发现（空口探测请求无应答），但自主 GO 的
    /// DIRECT- 信标可被正常发现并加入。将 %LOCALAPPDATA%\Sender\wfd_mode.txt
    /// 内容写为 autonomous 可切换；删除该文件或写 standard 恢复标准协商。
    /// </remarks>
    internal static bool UseAutonomousGo()
    {
        try
        {
            string path = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Sender", "wfd_mode.txt");
            if (!File.Exists(path)) return false;
            string v = File.ReadAllText(path).Trim().ToLowerInvariant();
            return v is "autonomous" or "auto" or "go" or "1" or "true";
        }
        catch { return false; }
    }

    private void EnsureStartedLocked()
    {
        try
        {
            var pub = new WiFiDirectAdvertisementPublisher();
            bool autonomous = UseAutonomousGo();
            AppLog.Info($"Native WFD 广告模式: {(autonomous ? "autonomous(自主GO)" : "standard(标准协商)")}");
            // 标准协商模式：Autonomous GO 在对方无持久组时会拒绝 GO Negotiation(status 1)，
            // 而 PD 响应又不带 GO 工作频率，导致新设备无法加入；标准协商可完成首次建组。
            pub.Advertisement.IsAutonomousGroupOwnerEnabled = autonomous;
            pub.Advertisement.ListenStateDiscoverability =
                WiFiDirectAdvertisementListenStateDiscoverability.Intensive;
            pub.StatusChanged += (_, e) =>
            {
                AppLog.Info($"Native WFD GO 发布状态: {e.Status}");
                // 非主动停止导致的 Aborted/Stopped：延迟自动重建 GO 广告，避免手机再也找不到电脑
                if (e.Status != WiFiDirectAdvertisementPublisherStatus.Started) ScheduleRecover();
            };
            pub.Start();
            _publisher = pub;
            AppLog.Info($"Native WFD GO 广告已启动: status={pub.Status}");

            if (_listener == null)
            {
                _listener = new WiFiDirectConnectionListener();
                _listener.ConnectionRequested += OnConnectionRequested;
                AppLog.Info("Native WFD 连接监听已启动");
            }
        }
        catch (Exception ex)
        {
            AppLog.Info("Native WFD GO 启动异常: " + ex);
            try { _publisher?.Stop(); } catch { }
            _publisher = null;
        }
    }

    private void ScheduleRecover()
    {
        if (Interlocked.Exchange(ref _recovering, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(3000);
                RecoverPublisher();
            }
            finally { Interlocked.Exchange(ref _recovering, 0); }
        });
    }

    private void RecoverPublisher()
    {
        lock (_gate)
        {
            if (_watchdogCts == null || _watchdogCts.IsCancellationRequested) return;
            if (_publisher != null && _publisher.Status == WiFiDirectAdvertisementPublisherStatus.Started) return;
            AppLog.Info("Native WFD 看门狗恢复 GO 广告（当前 " + (_publisher?.Status.ToString() ?? "null") + "）");
            try { _publisher?.Stop(); } catch { }
            _publisher = null;
            EnsureStartedLocked();
        }
    }

    private async Task WatchdogLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(8000, ct); }
            catch (OperationCanceledException) { break; }
            RecoverPublisher();
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            try { _watchdogCts?.Cancel(); } catch { }
            _watchdogCts = null;
            try
            {
                if (_listener != null) _listener.ConnectionRequested -= OnConnectionRequested;
                _listener = null;
            }
            catch { }
            try { _publisher?.Stop(); } catch { }
            _publisher = null;
        }
        lock (_reqLock)
        {
            _pendingLink?.TrySetCanceled();
            _pendingLink = null;
            _readyLink?.Dispose();
            _readyLink = null;
            try { _acceptCts?.Cancel(); _acceptCts?.Dispose(); } catch { }
            _acceptCts = null;
        }
    }

    private void OnConnectionRequested(WiFiDirectConnectionListener sender, WiFiDirectConnectionRequestedEventArgs args)
    {
        try
        {
            var req = args.GetConnectionRequest();
            AppLog.Info($"Native WFD 收到手机 P2P 连接请求: name={req.DeviceInformation.Name} id={req.DeviceInformation.Id}");
            var tcs = new TaskCompletionSource<NativeLink>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_reqLock)
            {
                _readyLink?.Dispose();
                _readyLink = null;
                _pendingLink?.TrySetCanceled();
                _pendingLink = tcs;
                try { _acceptCts?.Cancel(); _acceptCts?.Dispose(); } catch { }
                _acceptCts = new CancellationTokenSource();
                var acceptToken = _acceptCts.Token;
                // 立即接受 P2P 协商，手机侧才能拿到 GO IP 并进入后续文件传输流程
                _ = Task.Run(async () =>
                {
                    try
                    {
                        var link = await AcceptAsync(req, acceptToken);
                        bool wanted;
                        lock (_reqLock)
                        {
                            wanted = ReferenceEquals(_pendingLink, tcs);
                            if (wanted) { _pendingLink = null; _readyLink = link; }
                        }
                        if (wanted)
                        {
                            tcs.TrySetResult(link);
                            var cb = OnPhoneConnected;
                            if (cb != null) _ = Task.Run(() => cb(link));
                        }
                        else { link.Dispose(); tcs.TrySetCanceled(); }
                    }
                    catch (Exception ex)
                    {
                        AppLog.Info("Native WFD 接受连接失败: " + ex.Message);
                        lock (_reqLock) { if (ReferenceEquals(_pendingLink, tcs)) _pendingLink = null; }
                        tcs.TrySetException(ex);
                    }
                });
            }
        }
        catch (Exception ex) { AppLog.Info("Native WFD 连接请求处理异常: " + ex); }
    }

    /// <summary>等待手机通过标准 Wi-Fi Direct 接入本机 GO 组，并返回双方 P2P IP。</summary>
    public async Task<NativeLink> WaitForPhoneAsync(CancellationToken ct)
    {
        Start();
        TaskCompletionSource<NativeLink>? waitTcs = null;
        lock (_reqLock)
        {
            if (_readyLink != null)
            {
                var link = _readyLink;
                _readyLink = null;
                return link;
            }
            waitTcs = _pendingLink ?? new TaskCompletionSource<NativeLink>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pendingLink = waitTcs;
        }
        using var reg = ct.Register(() =>
        {
            lock (_reqLock)
            {
                if (ReferenceEquals(_pendingLink, waitTcs))
                {
                    _pendingLink = null;
                    try { _acceptCts?.Cancel(); } catch { }
                }
            }
            waitTcs.TrySetCanceled(ct);
        });
        return await waitTcs.Task;
    }

    private async Task<NativeLink> AcceptAsync(WiFiDirectConnectionRequest request, CancellationToken ct)
    {
        var parameters = new WiFiDirectConnectionParameters { GroupOwnerIntent = 15 };
        WiFiDirectDevice? device = null;
        for (int attempt = 0; attempt < 5 && device == null; attempt++)
        {
            try { device = await WiFiDirectDevice.FromIdAsync(request.DeviceInformation.Id, parameters); }
            catch (Exception ex)
            {
                string code = ex is System.Runtime.InteropServices.COMException com ? $" (HRESULT=0x{com.HResult:X8})" : "";
                AppLog.Info($"Native WFD FromIdAsync 第 {attempt + 1} 次失败: {ex.GetType().Name} {ex.Message}{code}");
                if (attempt == 4) throw;
            }
            if (device == null)
            {
                AppLog.Info($"Native WFD FromIdAsync 第 {attempt + 1} 次返回空，稍后重试");
            }
            if (device == null) await Task.Delay(800, ct);
        }
        if (device == null) throw new IOException("WiFiDirectDevice.FromIdAsync 返回空");

        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow < deadline)
            {
                ct.ThrowIfCancellationRequested();
                if (device.ConnectionStatus == WiFiDirectConnectionStatus.Connected)
                {
                    IPAddress? localIp = null, remoteIp = null;
                    foreach (var ep in device.GetConnectionEndpointPairs())
                    {
                        var l = ParseIpv4(ep.LocalHostName?.ToString());
                        var r = ParseIpv4(ep.RemoteHostName?.ToString());
                        if (l != null && !IsLinkLocal(l)) localIp = l;
                        if (r != null && !IsLinkLocal(r)) remoteIp = r;
                    }
                    if (localIp == null) localIp = FindVirtualAdapterIpv4();
                    if (localIp != null && remoteIp != null && Same24(localIp, remoteIp))
                    {
                        AppLog.Info($"Native WFD Connected: local(GO)={localIp} remote(phone)={remoteIp}");
                        return new NativeLink(device, localIp, remoteIp);
                    }
                }
                await Task.Delay(300, ct);
            }
            throw new TimeoutException("Wi-Fi Direct P2P 组未建立有效连接");
        }
        catch
        {
            try { device.Dispose(); } catch { }
            throw;
        }
    }

    private static bool IsLinkLocal(IPAddress ip) => ip.ToString().StartsWith("169.254.");

    private static bool Same24(IPAddress a, IPAddress b)
    {
        var ba = a.GetAddressBytes();
        var bb = b.GetAddressBytes();
        return ba.Length == 4 && bb.Length == 4 && ba[0] == bb[0] && ba[1] == bb[1] && ba[2] == bb[2];
    }

    private static IPAddress? ParseIpv4(string? s)
        => IPAddress.TryParse(s, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork ? ip : null;

    private static IPAddress? FindVirtualAdapterIpv4()
    {
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (!ni.Description.Contains("Wi-Fi Direct Virtual", StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var u in ni.GetIPProperties().UnicastAddresses)
            {
                if (u.Address.AddressFamily == AddressFamily.InterNetwork && !IsLinkLocal(u.Address))
                    return u.Address;
            }
        }
        return null;
    }
}
