# sender 自研传输协议规范（v2.0.11）/ Custom Transfer Protocol Specification

> **中文**：本规范由 AI 辅助整理，随项目持续演进，欢迎社区审阅与完善。
> **English**: This specification was prepared with AI assistance and evolves with the project; community review and improvements are welcome.

---

## 中文版

本规范描述 sender 双端实际使用的协议。**不兼容 Apple AirDrop / AWDL，不兼容华为分享协议，不经过路由器局域网，也不使用「手机开热点、电脑连热点」兼容模式。**

- Windows 端：`SenderExe`，默认接收目录 `%USERPROFILE%\Downloads\Sender`（`SenderConfig.DefaultSaveDirectory`，可修改）
- Android 端：`SenderApp`（包名 `com.sender.app`），默认接收目录 `Download/Sender`
- 数据链路：**BLE 发现 + 原生 Wi‑Fi Direct P2P（Windows GO / Android P2P Client）+ P2P TCP 7788 控制与加密文件流**

### 1. 拓扑

```
                 BLE 广播/扫描 + GATT（发现、心跳、短邀请）
   Android sender App  <----------------------------------------->  Windows SenderExe
   P2P Client                                                       P2P Group Owner
   192.168.137.247                                                  192.168.137.1
                 <=== Wi‑Fi Direct P2P + TCP 7788（DFile v2 AES‑128‑GCM）===>
                        ↓                                       ↓
                 Download/Sender                      %USERPROFILE%\Downloads\Sender
```

职责划分：

| 阶段 | 承载 | 说明 |
| --- | --- | --- |
| 设备发现、心跳、取消、电脑→手机短邀请 | BLE GATT | 免系统配对弹窗，发送短 JSON 控制消息 |
| 传输握手、确认、结果、文件流 | P2P TCP 7788 | Wi‑Fi Direct 组建立后接管全部传输控制，绕开 BLE 写入僵死 |

### 2. BLE 发现与短信令

| 项 | 值 |
| --- | --- |
| Service UUID | `7A4E5C30-9D8F-4E2A-B6C1-2F3A4B5C6D7E` |
| CTRL 特征 | `7A4E5C31-9D8F-4E2A-B6C1-2F3A4B5C6D7E`（Read / Write / Notify，Plain） |
| NAME 特征 | `7A4E5C32-9D8F-4E2A-B6C1-2F3A4B5C6D7E`（Read，Plain，UTF‑8 设备名） |
| CCCD | `00002902-0000-1000-8000-00805F9B34FB` |
| 分片 | 每包 ≤ 20 B，6 字节头 `uint16 msgId, uint16 totalLen, uint16 offset`（小端）+ ≤ 14 B payload |
| 手机广播 | 128 位 Service Data（`0x21`）：16 B UUID 小端 + 8 B 持久化设备 ID（ASCII 十六进制）；扫描响应含设备名 |
| 电脑广播 | GATT 可发现+可连接广播，LocalName 带 `SDR-` 前缀（如 `SDR-DESKTOP-XXX`），系统自动加入 128 位 Service UUID |

**分片重组**：Windows 入站链路按对端 MAC 单实例复用同一个 `BleLink/BleFramer`，不能按 WinRT `GattSession` 的 RCW 对象身份键控（每次 `WriteRequested` 会产生新 RCW，导致分片撕裂）。Android 出站链路写入连续失败时断开重建；CCCD 订阅成功才算链路就绪。

**稳定身份去重**：Android 首次安装生成 8 位设备 ID 存于 `SharedPreferences("sender_identity")`；Windows 生成 8 位 ID 存于 `%LOCALAPPDATA%\Sender\device_id.txt`。双端按 `P:<设备ID>` → `N:<设备名>` → `A:<MAC>` 计算 `Identity`，图标按 `Identity` 维护，因此 BLE 随机 MAC 轮换不会造成重复设备。

**扫描权限**：Android 12+ 的 `BLUETOOTH_SCAN` 声明 `neverForLocation`；API 31/32 仍兼容申请定位权限以适配部分国产 ROM。

BLE 短消息（`t` 区分，UTF‑8 JSON 行）：

```json
{"t":"hello","name":"DESKTOP-XXX","id":"A1B2C3D4","role":"pc"}
{"t":"hello","name":"AndroidPhone","id":"B2C3D4E5","role":"phone"}
{"t":"hello_ack","name":"DESKTOP-XXX","id":"A1B2C3D4"}
{"t":"wfd_invite","dir":"c2p","sid":"e5f6a7b8","name":"DESKTOP-XXX","id":"A1B2C3D4","count":2,"files":[{"n":"a.jpg","s":123456}]}
{"t":"cancel","id":"B2C3D4E5","sid":"a1b2c3d4"}
{"t":"result","ok":true,"sid":"a1b2c3d4","id":"B2C3D4E5","msg":"已接收 3 个文件"}
```

- `id`：持久化设备唯一编码，在 `hello / hello_ack / result / cancel / wfd_invite` 中交换。
- `sid`：每会话 8 位随机十六进制串，隔离会话并作为文件加密的密钥派生输入。
- 心跳：Android 空闲时每 8 秒连接电脑 GATT 并发送 `hello`，Windows 刷新设备 TTL；电脑地址按 `id` 持久化到 `SharedPreferences("sender_pc")`。

### 3. 原生 Wi‑Fi Direct 链路（唯一数据通道）

**Windows 常驻 P2P GO**：

- `WiFiDirectAdvertisementPublisher`：`IsAutonomousGroupOwnerEnabled = true`、`ListenStateDiscoverability = Intensive`
- `WiFiDirectConnectionListener` 监听连接请求；收到 `ConnectionRequested` 立即 `WiFiDirectDevice.FromIdAsync` 接受
- 通过 `GetConnectionEndpointPairs()` 获取 GO IP 与对端 IP（典型 `192.168.137.1` ↔ `192.168.137.247`）

**Android 作为 P2P Client**：

- 常驻 `discoverPeers()` 发现 Windows GO
- 传输时 `WifiP2pManager.connect()` + `groupOwnerIntent = 0` 协商接入，**不再 `createGroup()`**
- 通过 `WifiP2pInfo.groupOwnerAddress` 获取 GO IP 与本机 P2P IP

P2P 组建立后，双方建立 TCP 7788 控制连接，所有控制消息与文件传输均在此连接上完成。传输结束后清理 P2P 连接并重启 BLE 广播与 `discoverPeers()`。

### 4. P2P TCP 控制与文件通道（端口 7788）

逐字节读到 `\n` 并以 UTF‑8 解析 JSON 行（不使用带预读缓冲的 `StreamReader`）。

#### 4.1 手机 → 电脑（p2c）

1. Android 接入 GO 后开放 TCP 服务并等待电脑连入，电脑发 `{"t":"hello","id":...,"name":...}`
2. Android 发 `start`：`{"t":"start","dir":"p2c","sid":...,"name":...,"id":...,"count":N,"files":[{"n":"...","s":...}],"ip":...,"port":...}`
3. 电脑弹接收确认框，用户接受后发 `{"t":"decision","ok":true,"sid":...}` 与 `{"t":"ready","dir":"p2c","sid":...}`
4. 进入文件帧流程（见 4.3），结束后双方交换 `result`

#### 4.2 电脑 → 手机（c2p）

1. 电脑通过 BLE `wfd_invite` 邀请平板发起 P2P 连接
2. P2P 建立后电脑连入手机 TCP 7788，发 `hello`
3. 手机发 `{"t":"ready","dir":"c2p","sid":...}`
4. 电脑发 `{"t":"start","dir":"c2p","sid":...,"name":...,"id":...,"count":N,"files":[...]}`
5. 手机弹接收确认，回 `decision`；接受后进入文件帧流程

#### 4.3 文件帧流程（双端一致）

1. 发送方：`{"t":"begin","count":N,"proto":"dfile"}\n`（v2 加密；省略 `proto` 为 v1 明文兼容）
2. 接收方：`{"t":"go"}\n`
3. 每个文件先写 `{"t":"file","n":"<文件名>","s":<字节数>}\n`
   - v2：紧接 DFile DATA 帧序列，收齐 `s` 字节后再写一帧 DFile DONE 帧
   - v1：紧接恰好 `s` 字节原始内容
4. 全部文件：`{"t":"done"}\n`
5. 接收方：`{"t":"ok"}\n`，双方再交换 `result` 确认落盘

### 5. DFile v2 帧格式

```
8 字节大端帧头：[kind:1][flags:1][session:2][transaction:2][size:2]
DATA  (kind=4): payload = [fileId:2][seq:4][ciphertext+tag][nonce:12]
                 明文     = [fileId:2][seq:4][transaction:2][content]
                 cipher   = AES-128-GCM(key, nonce12, plaintext, AAD = 64 × 'A')
                 content  ≤ 1422 字节；整帧 ≤ 1472 字节；flags = seq==0 ? 0 : 1
DONE  (kind=7): size = 0，无载荷
会话密钥 key    = SHA-256(UTF8(sid))[0..16]
```

`fileId` 从 1 起递增（文件序号），`seq` 从 0 起递增（每文件内数据块序号），`transaction = fileId`。接收端校验 GCM 标签、内外层 `fileId/seq`、连续序号与声明文件大小；错误 `sid` 会导致 AEAD 认证失败并立即中止会话。C# `DFileV2` 与 Kotlin `DFileCodec` 字节级互通。

### 6. 可靠性与进度口径

- **16 KB 批量写入**：`FrameBatchWriter` 将多个 DFile 帧合并写入 socket，线路格式不变，显著减少 Wi‑Fi Direct 小包数量。
- **25 秒停滞看门狗**：`StallGuard` / `IdleGuard` 连续无读写进展即关闭底层 socket、删除未完成文件并复位双端。
- **进度统一**：双端均按「实际已传输字节 / 总字节」计算；不通过 BLE 回传高频 progress，不做远端进度钳制。
- **进度回调节流**：按 100 ms 或 0.5% 增量上报，每文件结束与最终 `ok` 强制上报；主线程消息队列合并为最新一条，进度值单调不减；完成态统一到 100%。
- **IPC 端口**：Windows 单实例 IPC 使用 28600（避开系统保留段 7751–7850）并支持端口回退；设备间传输端口仍为 7788。

### 7. 关键修复记录

| 版本 | 问题与修复 |
| --- | --- |
| v2.0.1 | Android `lateinit instance` 崩溃：Manifest 注册 `.SenderApp`；BLE 随机 MAC 重复设备：持久化 8 位 ID + `P:<id>` 去重；手机无法发现电脑：`BLUETOOTH_SCAN` 加 `neverForLocation`、电脑名加 `SDR-` 前缀；传输结束复位任务 |
| v2.0.2 | 手机广播被系统暂停导致电脑看不到手机：权限齐备后初始化 BLE、广播看门狗；Windows 从入站 GATT 会话解析 MAC 登记设备 |
| v2.0.3 | 二次发送「无订阅」：Android 必须收到 CCCD 订阅确认才就绪；心跳加连接互斥；图标集中管理发送与点击取消 |
| v2.0.4 | 入站 BLE 分片撕裂：按对端 MAC 单实例复用 `BleLink`，不再按 RCW 身份分键；真实设备名与唯一编码随消息交换 |
| v2.0.5 | 电脑先显示发完：等待手机 `result` 确认落盘后再提示完成；系统分享进入后点击电脑不再重复弹文件选择器 |
| v2.0.6 | 多照片卡死与空文件残留：16 KB 批量写入 + 25 秒停滞看门狗 + 失败清理空/半截文件 |
| v2.0.7 | WinForms 弹窗空白/假死：先安装 `WindowsFormsSynchronizationContext` 再构造 ApplicationContext |
| v2.0.8 | 删除热点兼容模式 `WlanManager.cs`，改为 Windows GO + Android P2P Client |
| v2.0.9 | P2P 建立后控制与文件全部走 TCP 7788；双端进度统一；IPC 端口改 28600 避让系统保留段 |
| v2.0.10 | 手机→电脑进度滞后与完成态停滞：进度回调节流、UI 局部刷新、主线程消息合并、成功路径显式 100% 并复位 |
| v2.0.11 | Windows 端：异常统一复位、完成弹窗保留、P2P 握手期间 BLE 断开不误杀、WFD 自愈、空 sid 拒绝、DFile 复用加解密器与读缓冲、文件名净化、移除旧 BLE 控制路径 |

---

## English Version

This document describes the protocol actually used by both sender clients. **It is not compatible with Apple AirDrop / AWDL or Huawei Share, does not traverse the router LAN, and has no "phone creates a hotspot, PC connects" fallback.**

- Windows: `SenderExe`, default receive folder `%USERPROFILE%\Downloads\Sender` (`SenderConfig.DefaultSaveDirectory`, configurable)
- Android: `SenderApp` (package `com.sender.app`), default receive folder `Download/Sender`
- Data path: **BLE discovery + native Wi‑Fi Direct P2P (Windows GO / Android P2P Client) + P2P TCP 7788 control & encrypted file stream**

### 1. Topology

```
                 BLE advertise/scan + GATT (discovery, heartbeat, short invite)
   Android sender App  <----------------------------------------->  Windows SenderExe
   P2P Client                                                       P2P Group Owner
   192.168.137.247                                                  192.168.137.1
                 <=== Wi‑Fi Direct P2P + TCP 7788 (DFile v2 AES‑128‑GCM) ===>
                        ↓                                       ↓
                 Download/Sender                      %USERPROFILE%\Downloads\Sender
```

| Phase | Transport | Notes |
| --- | --- | --- |
| Discovery, heartbeat, cancel, PC→Phone short invite | BLE GATT | No system pairing dialog; short JSON control messages |
| Transfer handshake, decision, result, file stream | P2P TCP 7788 | Takes over all transfer control once the P2P group is up, avoiding BLE write stalls |

### 2. BLE discovery & short signaling

| Item | Value |
| --- | --- |
| Service UUID | `7A4E5C30-9D8F-4E2A-B6C1-2F3A4B5C6D7E` |
| CTRL characteristic | `7A4E5C31-9D8F-4E2A-B6C1-2F3A4B5C6D7E` (Read / Write / Notify, Plain) |
| NAME characteristic | `7A4E5C32-9D8F-4E2A-B6C1-2F3A4B5C6D7E` (Read, Plain, UTF‑8 device name) |
| CCCD | `00002902-0000-1000-8000-00805F9B34FB` |
| Fragmentation | ≤ 20 B per packet; 6‑byte little‑endian header `uint16 msgId, uint16 totalLen, uint16 offset` + ≤ 14 B payload |
| Phone advertisement | 128‑bit Service Data (`0x21`): 16 B UUID little‑endian + 8 B persistent device ID (ASCII hex); scan response holds device name |
| PC advertisement | Discoverable+connectable GATT advertising, LocalName prefixed `SDR-` (e.g. `SDR-DESKTOP-XXX`); 128‑bit Service UUID added automatically |

**Reassembly**: Windows reuses one `BleLink/BleFramer` per peer MAC for inbound fragments. Keying by WinRT `GattSession` RCW identity is broken because each `WriteRequested` produces a new RCW, tearing fragments. Android rebuilds outbound links after consecutive write failures; a link is only ready after CCCD subscription confirmation.

**Stable identity deduplication**: On first install Android generates an 8‑digit ID in `SharedPreferences("sender_identity")`; Windows generates one in `%LOCALAPPDATA%\Sender\device_id.txt`. Both sides compute `Identity = P:<deviceID> > N:<deviceName> > A:<MAC>` and key tiles by `Identity`, so BLE random MAC rotation never creates duplicates.

**Scan permissions**: Android 12+ declares `neverForLocation` on `BLUETOOTH_SCAN`; API 31/32 still request location for compatibility with some OEM ROMs.

BLE short messages (UTF‑8 JSON lines, discriminated by `t`):

```json
{"t":"hello","name":"DESKTOP-XXX","id":"A1B2C3D4","role":"pc"}
{"t":"hello","name":"AndroidPhone","id":"B2C3D4E5","role":"phone"}
{"t":"hello_ack","name":"DESKTOP-XXX","id":"A1B2C3D4"}
{"t":"wfd_invite","dir":"c2p","sid":"e5f6a7b8","name":"DESKTOP-XXX","id":"A1B2C3D4","count":2,"files":[{"n":"a.jpg","s":123456}]}
{"t":"cancel","id":"B2C3D4E5","sid":"a1b2c3d4"}
{"t":"result","ok":true,"sid":"a1b2c3d4","id":"B2C3D4E5","msg":"已接收 3 个文件"}
```

- `id`: persistent device ID exchanged in `hello / hello_ack / result / cancel / wfd_invite`.
- `sid`: 8‑digit random hex per session, isolating sessions and serving as key derivation input.
- Heartbeat: when idle, Android connects to the PC GATT every 8 s and sends `hello`, refreshing the device TTL on Windows; the PC address is persisted by `id` in `SharedPreferences("sender_pc")`.

### 3. Native Wi‑Fi Direct link (sole data channel)

**Windows persistent P2P GO**:
- `WiFiDirectAdvertisementPublisher` with `IsAutonomousGroupOwnerEnabled = true`, `ListenStateDiscoverability = Intensive`
- `WiFiDirectConnectionListener` listens for requests and immediately accepts via `WiFiDirectDevice.FromIdAsync` on `ConnectionRequested`
- `GetConnectionEndpointPairs()` yields GO and peer IPs (typically `192.168.137.1` ↔ `192.168.137.247`)

**Android as P2P Client**:
- Persistent `discoverPeers()` finds the Windows GO
- On transfer, `WifiP2pManager.connect()` with `groupOwnerIntent = 0` — **no `createGroup()`**
- `WifiP2pInfo.groupOwnerAddress` provides the GO IP and the local P2P IP

Once the group is established, both sides open a TCP 7788 control connection carrying all control messages and file transfers. After the transfer, P2P is cleaned up and BLE advertising / `discoverPeers()` restart.

### 4. P2P TCP control & file channel (port 7788)

Read byte‑by‑byte up to `\n` and parse UTF‑8 JSON lines (no `StreamReader` with read‑ahead buffering).

#### 4.1 Phone → PC (p2c)
1. After joining the GO, Android opens a TCP server; PC connects and sends `{"t":"hello","id":...,"name":...}`
2. Android sends `start`: `{"t":"start","dir":"p2c","sid":...,"name":...,"id":...,"count":N,"files":[{"n":"...","s":...}],"ip":...,"port":...}`
3. PC shows the confirmation popup; on accept sends `{"t":"decision","ok":true,"sid":...}` and `{"t":"ready","dir":"p2c","sid":...}`
4. Enter the file frame flow (4.3), then exchange `result`

#### 4.2 PC → Phone (c2p)
1. PC sends BLE `wfd_invite` to ask the phone to initiate P2P
2. After P2P is up, PC connects to the phone's TCP 7788 and sends `hello`
3. Phone sends `{"t":"ready","dir":"c2p","sid":...}`
4. PC sends `{"t":"start","dir":"c2p","sid":...,"name":...,"id":...,"count":N,"files":[...]}`
5. Phone shows the confirmation popup and replies `decision`; on accept enters the file frame flow

#### 4.3 File frame flow (same on both sides)
1. Sender: `{"t":"begin","count":N,"proto":"dfile"}\n` (v2 encrypted; omitting `proto` selects v1 plaintext compatibility)
2. Receiver: `{"t":"go"}\n`
3. For each file: `{"t":"file","n":"<filename>","s":<bytes>}\n`
   - v2: followed by DFile DATA frames until `s` bytes are received, then one DFile DONE frame
   - v1: followed by exactly `s` raw bytes
4. All files done: `{"t":"done"}\n`
5. Receiver: `{"t":"ok"}\n`, then both sides exchange `result` to confirm disk persistence

### 5. DFile v2 frame format

```
8-byte big-endian header: [kind:1][flags:1][session:2][transaction:2][size:2]
DATA  (kind=4): payload = [fileId:2][seq:4][ciphertext+tag][nonce:12]
                 plain   = [fileId:2][seq:4][transaction:2][content]
                 cipher  = AES-128-GCM(key, nonce12, plaintext, AAD = 64 × 'A')
                 content ≤ 1422 bytes; whole frame ≤ 1472 bytes; flags = seq==0 ? 0 : 1
DONE  (kind=7): size = 0, no payload
Session key      = SHA-256(UTF8(sid))[0..16]
```

`fileId` starts at 1 (file index), `seq` starts at 0 (chunk index within a file), `transaction = fileId`. The receiver verifies the GCM tag, inner/outer `fileId/seq`, contiguous sequence numbers, and declared file size; a wrong `sid` fails AEAD authentication and aborts immediately. C# `DFileV2` and Kotlin `DFileCodec` are byte‑compatible.

### 6. Reliability & progress semantics

- **16 KB batched writes**: `FrameBatchWriter` coalesces multiple DFile frames into one socket write without changing the wire format, greatly reducing Wi‑Fi Direct small packets.
- **25‑second stall watchdog**: `StallGuard` / `IdleGuard` closes the socket after 25 s without read/write progress, deletes incomplete files, and resets both sides.
- **Unified progress**: both sides compute `transferred bytes / total bytes`; no high‑frequency BLE progress feedback and no remote progress clamping.
- **Throttled callbacks**: report at most every 100 ms or 0.5% increment, forced at end of each file and on final `ok`; main‑thread messages coalesce to the latest, progress is monotonic, completion is 100%.
- **IPC port**: Windows single‑instance IPC uses 28600 (avoiding reserved range 7751–7850) with port fallback; inter‑device transfer port remains 7788.

### 7. Key fix history

| Version | Issue & fix |
| --- | --- |
| v2.0.1 | Android `lateinit instance` crash: register `.SenderApp` in Manifest; duplicate devices from BLE random MAC: persistent 8‑digit ID + `P:<id>` dedup; phone cannot discover PC: `neverForLocation` + `SDR-` prefix; reset tasks after transfer |
| v2.0.2 | Phone advertising paused by OS: initialize BLE after permissions, advertising watchdog; Windows registers devices from inbound GATT session MAC |
| v2.0.3 | "No subscription" on second send: wait for CCCD confirmation, connection mutex; icon‑centric send/cancel |
| v2.0.4 | Inbound BLE fragment tearing: single `BleLink` per peer MAC instead of RCW keying; real name & ID exchanged in messages |
| v2.0.5 | PC reported completion early: wait for phone `result`; Share entry no longer reopens file picker |
| v2.0.6 | Multi‑photo stall & empty files: 16 KB batched writes + 25 s watchdog + cleanup |
| v2.0.7 | Blank/hung WinForms popups: install `WindowsFormsSynchronizationContext` before constructing ApplicationContext |
| v2.0.8 | Remove hotspot fallback `WlanManager.cs`; Windows GO + Android P2P Client |
| v2.0.9 | All post‑P2P control and files over TCP 7788; unified progress; IPC port 28600 |
| v2.0.10 | Phone→PC progress lag & stalled completion: throttled callbacks, partial UI refresh, main‑thread coalescing, explicit 100% and reset |
| v2.0.11 | Windows: unified error reset, completion popup preserved, BLE drop during P2P handshake ignored, WFD self‑healing, empty‑sid rejection, reused cipher/read buffers, filename sanitization, legacy BLE control paths removed |
