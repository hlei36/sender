using System.Buffers.Binary;
using System.Text;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Security.Cryptography;

namespace SenderExe;

public sealed class BlePeer
{
    public ulong Address { get; set; }
    /// <summary>稳定身份：持久化设备唯一编码 > 设备名 > MAC。用于 MAC 轮换时去重。</summary>
    public string Identity { get; set; } = "";
    /// <summary>对端持久化 8 位设备唯一编码（来自 BLE 广播 ServiceData 或 hello 握手）。</summary>
    public string DeviceId { get; set; } = "";
    public string Name { get; set; } = "";
    public int Rssi { get; set; }
    public DateTime LastSeen { get; set; }
    public bool Connectable { get; set; }
}

/// <summary>单条 BLE 逻辑连接（出站 = 本机 GATT Client，入站 = 本机 GATT Server）。</summary>
public sealed class BleLink : IDisposable
{
    private readonly Protocol.BleFramer _framer = new();
    private readonly Func<byte[], Task> _sendPacket;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly List<object> _keepAlive = new();
    private ushort _msgId;
    private int _disposed;

    public ulong PeerAddress { get; set; }
    public string PeerName { get; set; } = "";
    public bool IsOutbound { get; init; }
    public bool IsDisposed => Volatile.Read(ref _disposed) == 1;
    public bool IsClosed => Volatile.Read(ref _closedNotified) == 1;

    public event Action<BleLink, byte[]>? Message;
    public event Action<BleLink>? Closed;

    internal BleLink(ulong address, bool isOutbound, Func<byte[], Task> sendPacket)
    {
        PeerAddress = address;
        IsOutbound = isOutbound;
        _sendPacket = sendPacket;
        _framer.MessageComplete += data => Message?.Invoke(this, data);
    }

    /// <summary>持有底层 BluetoothLEDevice / GattSession 等强引用，防止被 GC 回收导致连接意外断开。</summary>
    internal void KeepAlive(object obj) { lock (_keepAlive) _keepAlive.Add(obj); }

    internal void Feed(byte[] packet) { if (!IsDisposed) _framer.Feed(packet); }

    private int _closedNotified;
    internal void NotifyClosed()
    {
        if (Interlocked.Exchange(ref _closedNotified, 1) == 1) return;
        Closed?.Invoke(this);
    }

    public async Task SendJsonAsync(object obj)
    {
        if (IsDisposed) throw new IOException("蓝牙连接已关闭");
        byte[] payload = Protocol.EncodeJson(obj);
        ushort id;
        lock (_sendLock)
        {
            _msgId++;
            if (_msgId == 0) _msgId = 1;
            id = _msgId;
        }
        foreach (var pkt in Protocol.SplitBleMessage(payload, id))
        {
            if (IsDisposed) throw new IOException("蓝牙连接已关闭");
            await _sendLock.WaitAsync();
            try { await _sendPacket(pkt); }
            finally { _sendLock.Release(); }
        }
    }

    public Task SendAsync(string t) => SendJsonAsync(new { t });

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        List<object> items;
        lock (_keepAlive) { items = _keepAlive.ToList(); _keepAlive.Clear(); }
        foreach (var item in items)
        {
            try { if (item is IDisposable d) d.Dispose(); } catch { }
        }
    }
}

public sealed class BleManager
{
    private BluetoothLEAdvertisementWatcher? _watcher;
    private GattServiceProvider? _gattProvider;
    private GattLocalCharacteristic? _ctrlCharacteristic;
    private GattServiceProviderAdvertisingParameters? _advParams;
    private readonly Dictionary<ulong, BlePeer> _peers = new();
    private readonly Dictionary<ulong, DateTime> _senderAddrLastSeen = new();
    private readonly object _peersLock = new();
    private static readonly byte[] ServiceUuidLeBytes = Protocol.ServiceUuid.ToByteArray();
    private readonly Dictionary<string, BleLink> _links = new();
    private readonly SemaphoreSlim _connectLock = new(1, 1);
    private ulong _localAddress;
    private volatile bool _stopping;
    private DateTime _lastAdvLog;

    public event Action<BlePeer>? PeerUpdated;
    public event Action<BleLink>? LinkEstablished;
    public event Action<BleLink>? LinkClosed;
    public event Action<BleLink, byte[]>? Message;

    public IReadOnlyList<BlePeer> Peers
    {
        get
        {
            lock (_peersLock)
            {
                var cutoff = DateTime.UtcNow.AddSeconds(-20);
                foreach (var key in _peers.Where(k => k.Value.LastSeen < cutoff).Select(k => k.Key).ToList())
                    _peers.Remove(key);
                // 兜底：同一身份只保留信号最强的一条
                return _peers.Values.Where(p => p.LastSeen >= cutoff)
                    .GroupBy(p => p.Identity)
                    .Select(g => g.OrderByDescending(p => p.Rssi).First())
                    .OrderByDescending(p => p.Rssi).ToList();
            }
        }
    }

    public string LocalName => Protocol.LocalName;
    public string AdvertisementStatusText => _gattProvider?.AdvertisementStatus.ToString() ?? "NotCreated";

    public async Task StartAsync()
    {
        try
        {
            var adapter = await BluetoothAdapter.GetDefaultAsync();
            if (adapter != null) _localAddress = adapter.BluetoothAddress;
        }
        catch { }
        await StartGattServerAsync();
        StartWatcher();
    }

    private void StartWatcher()
    {
        _watcher = new BluetoothLEAdvertisementWatcher
        {
            ScanningMode = BluetoothLEScanningMode.Active
        };
        _watcher.Received += Watcher_Received;
        _watcher.Start();
    }

    private void Watcher_Received(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementReceivedEventArgs args)
    {
        if (args.BluetoothAddress == _localAddress) return; // 忽略本机广播
        var adv = args.Advertisement;
        bool hasService = adv.ServiceUuids != null && adv.ServiceUuids.Contains(Protocol.ServiceUuid);
        string? stableId = null;
        string? name = null;
        if (adv.LocalName is { Length: > 0 } localName)
        {
            name = localName.StartsWith(Protocol.AdvNamePrefix, StringComparison.OrdinalIgnoreCase)
                ? localName[Protocol.AdvNamePrefix.Length..] : localName;
        }
        if (adv.DataSections != null)
        {
            foreach (var sec in adv.DataSections)
            {
                bool isServiceData = (sec.DataType == 0x21 && sec.Data.Length >= 16) ||
                                     (sec.DataType == 0x16 && sec.Data.Length >= 18);
                if (isServiceData)
                {
                    CryptographicBuffer.CopyToByteArray(sec.Data, out byte[] raw);
                    if (raw.AsSpan(0, 16).SequenceEqual(ServiceUuidLeBytes))
                    {
                        hasService = true;
                        if (raw.Length > 16)
                        {
                            var extra = new UTF8Encoding(false).GetString(raw, 16, raw.Length - 16);
                            // 手机端广播的 8 位十六进制持久化设备 ID
                            if (extra.Length == 8 && extra.All(Uri.IsHexDigit))
                                stableId = extra.ToUpperInvariant();
                            else if (name == null)
                                name = extra;
                        }
                        break;
                    }
                }
            }
        }

        bool isKnownSender;
        lock (_peersLock)
        {
            var now = DateTime.UtcNow;
            foreach (var kv in _senderAddrLastSeen.Where(k => now - k.Value > TimeSpan.FromSeconds(30)).ToList())
                _senderAddrLastSeen.Remove(kv.Key);

            isKnownSender = _senderAddrLastSeen.ContainsKey(args.BluetoothAddress);
            if (hasService)
            {
                _senderAddrLastSeen[args.BluetoothAddress] = now;
                isKnownSender = true;
            }
            else if (name != null && name.StartsWith(Protocol.AdvNamePrefix, StringComparison.OrdinalIgnoreCase))
            {
                isKnownSender = true;
            }
        }

        if (hasService && DateTime.UtcNow - _lastAdvLog > TimeSpan.FromSeconds(10))
        {
            _lastAdvLog = DateTime.UtcNow;
            AppLog.Info($"收到手机广播 addr={args.BluetoothAddress:X12} id={stableId ?? "-"} name={name ?? "-"} rssi={args.RawSignalStrengthInDBm} sections={adv.DataSections?.Count ?? 0}");
        }
        if (!hasService && !isKnownSender) return;
        if (!hasService && string.IsNullOrWhiteSpace(name) && !args.IsConnectable) return;

        // 若已通过 hello 握手拿到权威唯一编码，广播中缺少 ID 时不得降级回临时身份
        string? knownId = stableId;
        if (knownId == null)
        {
            lock (_peersLock)
                if (_peers.TryGetValue(args.BluetoothAddress, out var cur) && !string.IsNullOrWhiteSpace(cur.DeviceId))
                    knownId = cur.DeviceId;
        }
        string identity = knownId != null ? "P:" + knownId
            : !string.IsNullOrWhiteSpace(name) ? "N:" + name!.Trim().ToUpperInvariant()
            : "A:" + args.BluetoothAddress.ToString("X12");

        // 同一手机旧地址仍在强信号广播时忽略这条较弱的重复广播
        if (stableId != null)
        {
            lock (_peersLock)
            {
                var recent = _peers.Values.FirstOrDefault(p => p.Identity == identity && p.Address != args.BluetoothAddress);
                if (recent != null && recent.LastSeen >= DateTime.UtcNow.AddSeconds(-3) &&
                    recent.Rssi > args.RawSignalStrengthInDBm + 6)
                    return;
            }
        }
        var advPeer = UpsertPeer(args.BluetoothAddress, identity, name, knownId, args.RawSignalStrengthInDBm, args.IsConnectable);
        PeerUpdated?.Invoke(advPeer);
    }

    /// <summary>
    /// 按稳定身份合并设备：同一设备无论 BLE 随机 MAC 如何变化、广播是否到达，都只保留一条记录。
    /// </summary>
    private BlePeer UpsertPeer(ulong address, string identity, string? name, string? deviceId, int? rssi, bool connectable, bool nameSourceIsAuthoritative = false)
    {
        lock (_peersLock)
        {
            var now = DateTime.UtcNow;
            var existing = _peers.Values.FirstOrDefault(p => p.Identity == identity);
            if (existing != null && existing.Address != address)
                _peers.Remove(existing.Address);
            if (existing == null && _peers.TryGetValue(address, out var stale))
                _peers.Remove(address); // 同地址身份升级（A:MAC -> P:ID / N:名称）

            BlePeer peer;
            if (existing != null)
            {
                peer = existing;
                peer.Address = address;
            }
            else
            {
                peer = new BlePeer { Address = address, Identity = identity, Connectable = connectable };
            }
            _peers[address] = peer;

            if (!string.IsNullOrWhiteSpace(deviceId))
                peer.DeviceId = deviceId!.Trim().ToUpperInvariant();
            string? clean = string.IsNullOrWhiteSpace(name) ? null
                : (name!.StartsWith(Protocol.AdvNamePrefix, StringComparison.OrdinalIgnoreCase)
                    ? name![Protocol.AdvNamePrefix.Length..] : name!.Trim());
            // 只有权威名称（hello/握手或带名字的广播）才覆盖已有真实名称；无名心跳绝不把真实名称降级成「设备-xxxx」
            if (!string.IsNullOrWhiteSpace(clean) &&
                (string.IsNullOrWhiteSpace(peer.Name) || peer.Name.StartsWith("设备-", StringComparison.Ordinal) ||
                 nameSourceIsAuthoritative || peer.Identity.StartsWith("N:", StringComparison.Ordinal)))
                peer.Name = clean!;
            if (string.IsNullOrWhiteSpace(peer.Name))
                peer.Name = "设备-" + address.ToString("X12")[^4..];
            if (connectable) peer.Connectable = true;
            if (rssi.HasValue) peer.Rssi = rssi.Value;
            peer.LastSeen = now;
            return peer;
        }
    }

    /// <summary>从 GattSession.DeviceId 中解析 BLE 对端 MAC（兼容带/不带冒号、含本机地址的格式）。</summary>
    private static ulong ParseAddressFromDeviceId(string? id)
    {
        if (string.IsNullOrEmpty(id)) return 0;
        var matches = System.Text.RegularExpressions.Regex.Matches(id, "(?:[0-9A-Fa-f]{2}[:-]){5}[0-9A-Fa-f]{2}");
        if (matches.Count > 0)
        {
            string mac = matches[^1].Value.Replace(":", "").Replace("-", "");
            if (ulong.TryParse(mac, System.Globalization.NumberStyles.HexNumber, null, out ulong parsed)) return parsed;
        }
        var hex = new string(id.Where(Uri.IsHexDigit).ToArray());
        if (hex.Length >= 12 && ulong.TryParse(hex[^12..], System.Globalization.NumberStyles.HexNumber, null, out ulong tail))
            return tail;
        return 0;
    }

    /// <summary>
    /// 手机主动连入本机 GATT 服务时登记其为可用设备。即使手机 BLE 广播因 Wi-Fi Direct 或
    /// 蓝牙角色冲突被系统暂时暂停，只要手机能连接电脑，设备选择器仍能看到它。
    /// </summary>
    public void RegisterInboundPeer(ulong address, string? name = null, string? deviceId = null)
    {
        if (address == 0) return;
        string? cleanId = string.IsNullOrWhiteSpace(deviceId) ? null : deviceId!.Trim().ToUpperInvariant();
        // 已登记设备只刷新活跃时间，绝不因无名心跳把 P:<id> 权威身份降级回 A:<MAC> 并抹掉真实名称
        lock (_peersLock)
        {
            if (_peers.TryGetValue(address, out var existing) && cleanId == null)
            {
                existing.LastSeen = DateTime.UtcNow;
                existing.Connectable = true;
                return;
            }
        }
        string identity = cleanId != null ? "P:" + cleanId : "A:" + address.ToString("X12");
        var peer = UpsertPeer(address, identity, name, cleanId, null, true, name != null);
        PeerUpdated?.Invoke(peer);
    }

    /// <summary>收到 hello / hello_ack / start 握手后用对端真实名称与唯一编码升级设备身份并去重。</summary>
    public void UpdatePeerInfo(ulong address, string? name, string? deviceId)
    {
        if (address == 0) return;
        string? cleanId = string.IsNullOrWhiteSpace(deviceId) ? null : deviceId!.Trim().ToUpperInvariant();
        string? existingIdentity;
        string? existingDeviceId;
        lock (_peersLock)
        {
            var byAddr = _peers.TryGetValue(address, out var p) ? p : null;
            var byId = cleanId != null ? _peers.Values.FirstOrDefault(x => x.Identity == "P:" + cleanId) : null;
            existingIdentity = byAddr?.Identity;
            existingDeviceId = byAddr?.DeviceId;
            if (cleanId != null && byId != null && !ReferenceEquals(byId, byAddr))
                existingIdentity = byId.Identity;
        }
        string identity = cleanId != null ? "P:" + cleanId
            : existingIdentity ?? (string.IsNullOrWhiteSpace(name) ? "A:" + address.ToString("X12")
                : "N:" + name!.Trim().ToUpperInvariant());
        if (existingIdentity != null && existingIdentity.StartsWith("P:", StringComparison.Ordinal) && cleanId == null)
            identity = existingIdentity; // 已有权威编码时不被临时名称降级
        var updated = UpsertPeer(address, identity, name, cleanId ?? existingDeviceId, null, true, true);
        if (!string.IsNullOrWhiteSpace(name))
        {
            string cleanName = name!.StartsWith(Protocol.AdvNamePrefix, StringComparison.OrdinalIgnoreCase)
                ? name![Protocol.AdvNamePrefix.Length..] : name!.Trim();
            if (!string.IsNullOrWhiteSpace(cleanName)) updated.Name = cleanName;
        }
        PeerUpdated?.Invoke(updated);
    }

    private async Task StartGattServerAsync()
    {
        var result = await GattServiceProvider.CreateAsync(Protocol.ServiceUuid);
        if (result.Error != BluetoothError.Success)
            throw new InvalidOperationException($"BLE GATT 服务创建失败: {result.Error}");

        _gattProvider = result.ServiceProvider;
        var service = _gattProvider.Service;

        var ctrlParams = new GattLocalCharacteristicParameters
        {
            CharacteristicProperties = GattCharacteristicProperties.Read |
                                       GattCharacteristicProperties.Write |
                                       GattCharacteristicProperties.WriteWithoutResponse |
                                       GattCharacteristicProperties.Notify,
            ReadProtectionLevel = GattProtectionLevel.Plain,
            WriteProtectionLevel = GattProtectionLevel.Plain
        };
        var ctrlResult = await service.CreateCharacteristicAsync(Protocol.CtrlUuid, ctrlParams);
        if (ctrlResult.Error != BluetoothError.Success)
            throw new InvalidOperationException($"CTRL 特征创建失败: {ctrlResult.Error}");
        _ctrlCharacteristic = ctrlResult.Characteristic;
        _ctrlCharacteristic.WriteRequested += Ctrl_WriteRequested;
        _ctrlCharacteristic.ReadRequested += Ctrl_ReadRequested;

        var nameParams = new GattLocalCharacteristicParameters
        {
            CharacteristicProperties = GattCharacteristicProperties.Read,
            ReadProtectionLevel = GattProtectionLevel.Plain
        };
        var nameResult = await service.CreateCharacteristicAsync(Protocol.NameUuid, nameParams);
        if (nameResult.Error == BluetoothError.Success)
        {
            var nameChar = nameResult.Characteristic;
            nameChar.ReadRequested += async (s, e) =>
            {
                var deferral = e.GetDeferral();
                try
                {
                    var req = await e.GetRequestAsync();
                    req.RespondWithValue(CryptographicBuffer.CreateFromByteArray(new UTF8Encoding(false).GetBytes(Protocol.LocalName)));
                }
                catch { }
                finally { deferral.Complete(); }
            };
        }

        _advParams = new GattServiceProviderAdvertisingParameters
        {
            IsConnectable = true,
            IsDiscoverable = true
        };
        _gattProvider.AdvertisementStatusChanged += (s, e) =>
        {
            AppLog.Info("BLE GATT AdvertisementStatus -> " + e.Status);
            if (!_stopping && e.Status != GattServiceProviderAdvertisementStatus.Started)
            {
                // 非主动停止导致的 Aborted/Stopped：延迟自动恢复广播
                _ = Task.Run(async () =>
                {
                    await Task.Delay(2500);
                    TryRestartAdvertising();
                });
            }
        };
        _gattProvider.StartAdvertising(_advParams);

        // 常驻看门狗：传输中或蓝牙重配置后广播若掉线，8 秒内自动恢复，保证手机能持续发现电脑
        _ = Task.Run(async () =>
        {
            while (!_stopping)
            {
                await Task.Delay(8000);
                if (_stopping) break;
                TryRestartAdvertising();
            }
        });
    }

    private void TryRestartAdvertising()
    {
        try
        {
            if (_stopping || _gattProvider == null || _advParams == null) return;
            if (_gattProvider.AdvertisementStatus != GattServiceProviderAdvertisementStatus.Started)
            {
                AppLog.Info("BLE 看门狗尝试恢复 GATT 广播（当前 " + _gattProvider.AdvertisementStatus + "）");
                // WinRT 在 Aborted 状态下直接 StartAdvertising 会抛「当前状态无效」，必须先 Stop 再 Start
                try { _gattProvider.StopAdvertising(); } catch { }
                _gattProvider.StartAdvertising(_advParams);
            }
        }
        catch (Exception ex) { AppLog.Info("BLE 恢复广播异常: " + ex.Message); }
    }

    private async void Ctrl_ReadRequested(GattLocalCharacteristic sender, GattReadRequestedEventArgs args)
    {
        // async 事件处理器必须持有 Deferral，否则首个 await 后事件参数可能被 WinRT 回收，
        // 导致请求永远得不到应答、对端设备的 ATT 通道被卡死（连带客户端操作 Unreachable）
        var deferral = args.GetDeferral();
        try
        {
            var req = await args.GetRequestAsync();
            req.RespondWithValue(CryptographicBuffer.CreateFromByteArray(new UTF8Encoding(false).GetBytes(Protocol.LocalName)));
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
        finally { deferral.Complete(); }
    }

    private async void Ctrl_WriteRequested(GattLocalCharacteristic sender, GattWriteRequestedEventArgs args)
    {
        var deferral = args.GetDeferral();
        try
        {
            var req = await args.GetRequestAsync();
            CryptographicBuffer.CopyToByteArray(req.Value, out byte[] bytes);
            req.Respond();
            ulong peerAddress = ParseAddressFromDeviceId(args.Session.DeviceId?.Id);
            // 关键：同一对端的所有 BLE 分片必须进入同一个 BleLink/BleFramer 才能拼出完整 JSON。
            // WinRT 每次 WriteRequested 给出的 GattSession 可能是新的 RCW，绝不能用其哈希作键。
            string sessionKey = "in:" + (peerAddress != 0
                ? peerAddress.ToString("X12")
                : "dev:" + (args.Session.DeviceId?.Id ?? "unknown"));
            var link = GetOrCreateInboundLink(sessionKey, args.Session, peerAddress);
            link.Feed(bytes);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("WriteRequested: " + ex);
            AppLog.Info("BLE CTRL 写入异常: " + ex.GetType().Name + ": " + ex.Message);
        }
        finally { deferral.Complete(); }
    }

    private readonly Dictionary<string, GattSession> _inboundSessions = new();

    private BleLink GetOrCreateInboundLink(string sessionKey, GattSession session, ulong peerAddress)
    {
        lock (_links)
        {
            var exists = _links.TryGetValue(sessionKey, out var cur) ? cur : null;
            if (exists != null && !exists.IsClosed)
            {
                // WinRT 每次 WriteRequested 都会给出新的 GattSession RCW，绝不能重复挂 SessionStatusChanged：
                // 否则每收一个 BLE 分片就多一个 COM 事件订阅，累积后 Windows 会开始拒绝手机写入（GATT_ERR_UNLIKELY）。
                if (peerAddress != 0) RegisterInboundPeer(peerAddress);
                return exists;
            }
            if (exists != null) _links.Remove(sessionKey);
            _inboundSessions.Remove(sessionKey);

            BleLink? link = null;
            link = new BleLink(peerAddress, false, async pkt =>
            {
                if (_ctrlCharacteristic == null) throw new InvalidOperationException("BLE 服务未就绪");
                var res = await _ctrlCharacteristic.NotifyValueAsync(CryptographicBuffer.CreateFromByteArray(pkt));
                // 只订阅失败的会话不应拖垮整体发送，只要至少一个订阅端成功即可
                if (res.Count == 0 || res.All(r => r.Status != GattCommunicationStatus.Success))
                {
                    string reason = res.Count > 0 ? res[0].Status.ToString() : "无订阅";
                    link?.NotifyClosed(); // 订阅已失效：关闭僵尸链路，让对端重连重建 CCCD 订阅
                    throw new IOException($"BLE 通知失败: {reason}");
                }
            });
            _inboundSessions[sessionKey] = session;
            link.KeepAlive(session); // 强持有初始 GattSession，保证关闭事件持续有效
            AttachSessionClosedHandler(sessionKey, session, link);
            _links[sessionKey] = link;
            link.Message += (l, data) => Message?.Invoke(l, data);
            link.Closed += l =>
            {
                lock (_links)
                {
                    foreach (var kv in _links.Where(kv => ReferenceEquals(kv.Value, l)).ToList())
                    {
                        _links.Remove(kv.Key);
                        _inboundSessions.Remove(kv.Key);
                    }
                }
                LinkClosed?.Invoke(l);
                _ = Task.Run(async () => { await Task.Delay(1000); l.Dispose(); });
            };
            if (peerAddress != 0) RegisterInboundPeer(peerAddress);
            LinkEstablished?.Invoke(link);
            return link;
        }
    }

    private void AttachSessionClosedHandler(string sessionKey, GattSession session, BleLink link)
    {
        try
        {
            session.SessionStatusChanged += (s, ev) =>
            {
                if (s.SessionStatus == GattSessionStatus.Closed && !link.IsClosed)
                {
                    AppLog.Info("BLE GATT 入站会话关闭: " + sessionKey);
                    link.NotifyClosed();
                }
            };
        }
        catch { }
    }

    /// <summary>本机作为 GATT Client 连接指定手机。</summary>
    public async Task<BleLink> ConnectAsync(ulong address, CancellationToken ct = default)
    {
        await _connectLock.WaitAsync(ct);
        try
        {
            string key = "out:" + address.ToString("X12");
            AppLog.Info($"BLE 出站连接开始: {address:X12}");
            // 清理旧的出站连接，避免 BluetoothLEDevice 句柄泄漏
            BleLink? old;
            lock (_links) { _links.TryGetValue(key, out old); if (old != null) _links.Remove(key); }
            if (old != null) { try { old.NotifyClosed(); old.Dispose(); } catch { } }

            BluetoothLEDevice? device = null;
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    try { device?.Dispose(); } catch { }
                    device = null;
                    device = await BluetoothLEDevice.FromBluetoothAddressAsync(address);
                    if (device == null)
                        throw new IOException($"无法连接蓝牙设备（地址无效或已超出范围）attempt={attempt}");

                    // 等待链路真正建立后再做服务发现，避免 Unreachable
                    var connDeadline = DateTime.UtcNow.AddSeconds(3);
                    while (device.ConnectionStatus != BluetoothConnectionStatus.Connected
                           && DateTime.UtcNow < connDeadline)
                        await Task.Delay(200, ct);
                    AppLog.Info($"BLE 链路状态 conn={device.ConnectionStatus} (attempt={attempt})");

                    // 服务发现加独立超时：对端 GATT 未就绪时该调用可能长时间停滞
                    var svcTask = device.GetGattServicesAsync(BluetoothCacheMode.Uncached).AsTask();
                    var svcTimeout = Task.Delay(12000, ct);
                    var finished = await Task.WhenAny(svcTask, svcTimeout);
                    if (finished != svcTask)
                        throw new IOException("读取 GATT 服务失败: Unreachable (12s 超时)");
                    var servicesResult = svcTask.Result;
                    if (servicesResult.Status != GattCommunicationStatus.Success)
                        throw new IOException($"读取 GATT 服务失败: {servicesResult.Status}");
                    var service = servicesResult.Services.FirstOrDefault(s => s.Uuid == Protocol.ServiceUuid)
                        ?? throw new IOException("对方不是 Sender 设备");

                    var charsResult = await service.GetCharacteristicsAsync(BluetoothCacheMode.Uncached);
                    var ctrl = charsResult.Characteristics.FirstOrDefault(c => c.Uuid == Protocol.CtrlUuid)
                        ?? throw new IOException("对方缺少 CTRL 特征");

                    var cccdStatus = await ctrl.WriteClientCharacteristicConfigurationDescriptorAsync(
                        GattClientCharacteristicConfigurationDescriptorValue.Notify);
                    if (cccdStatus != GattCommunicationStatus.Success)
                        throw new IOException($"订阅 BLE 通知失败: {cccdStatus}");

                var link = new BleLink(address, true, async pkt =>
                {
                    var status = await ctrl.WriteValueAsync(CryptographicBuffer.CreateFromByteArray(pkt), GattWriteOption.WriteWithResponse);
                    if (status != GattCommunicationStatus.Success)
                        throw new IOException($"BLE 写入失败: {status}");
                });
                link.KeepAlive(device);
                ctrl.ValueChanged += (s, e) =>
                {
                    CryptographicBuffer.CopyToByteArray(e.CharacteristicValue, out byte[] bytes);
                    link.Feed(bytes);
                };
                device.ConnectionStatusChanged += (s, e) =>
                {
                    if (s is BluetoothLEDevice dev && dev.ConnectionStatus == BluetoothConnectionStatus.Disconnected)
                    {
                        AppLog.Info("BLE 出站 GATT 连接已断开: " + address.ToString("X12"));
                        link.NotifyClosed();
                    }
                };
                link.Message += (l, data) => Message?.Invoke(l, data);
                link.Closed += l =>
                {
                    lock (_links)
                    {
                        foreach (var kv in _links.Where(kv => ReferenceEquals(kv.Value, l)).ToList())
                            _links.Remove(kv.Key);
                    }
                    LinkClosed?.Invoke(l);
                    _ = Task.Run(async () => { await Task.Delay(1000); l.Dispose(); });
                };
                lock (_links) _links[key] = link;
                LinkEstablished?.Invoke(link);
                return link;
                }
                catch (Exception ex) when (attempt < 4 && (
                    Unwrap(ex) is System.Runtime.InteropServices.COMException ||
                    (Unwrap(ex) is IOException ioe && (
                        ioe.Message.Contains("Unreachable") ||
                        ioe.Message.Contains("ResourceNotReady") ||
                        ioe.Message.Contains("地址无效")))))
                {
                    var u = Unwrap(ex);
                    string hresult = u is System.Runtime.InteropServices.COMException ce ? $" 0x{ce.HResult:X8}" : "";
                    AppLog.Info($"BLE 出站连接 attempt={attempt} 失败: {u.GetType().Name}{hresult} {u.Message}，1.2 秒后重试");
                    try { device?.Dispose(); } catch { }
                    device = null;
                    await Task.Delay(1200, ct);
                }
                catch
                {
                    try { device?.Dispose(); } catch { }
                    throw;
                }
            }
        }
        finally { _connectLock.Release(); }
    }

    /// <summary>解包 AggregateException / TargetInvoke 异常，取最内层真实异常。</summary>
    private static Exception Unwrap(Exception ex)
    {
        while (true)
        {
            if (ex is AggregateException ag && ag.InnerExceptions.Count > 0) { ex = ag.InnerExceptions[0]; continue; }
            if (ex is System.Reflection.TargetInvocationException ti && ti.InnerException != null) { ex = ti.InnerException; continue; }
            return ex;
        }
    }

    public void Stop()
    {
        _stopping = true;
        try { _watcher?.Stop(); } catch { }
        try { _gattProvider?.StopAdvertising(); } catch { }
        List<BleLink> all;
        lock (_links) { all = _links.Values.ToList(); _links.Clear(); }
        foreach (var l in all) { try { l.Dispose(); } catch { } }
    }
}
