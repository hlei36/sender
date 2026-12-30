# 系统架构与模块设计 / Architecture & Module Design

> **中文**：本架构文档由 AI 辅助整理，欢迎社区持续完善。
> **English**: This architecture document was prepared with AI assistance; improvements are welcome.

---

## 中文版

### 1. 分层总览

```
┌────────────────────────────── Windows (SenderExe) ──────────────────────────────┐
│ Program.cs                 WinForms 主线程、SynchronizationContext 建立、CLI 入口    │
│ MainApplicationContext     托盘、设备选择器、BLE 消息路由、P2P TCP 控制、会话状态机    │
│ ├── BleManager             BLE 广播/扫描/GATT Server+Client、BleLink/BleFramer     │
│ ├── NativeWfdManager       WinRT P2P GO 广告、ConnectionListener、NativeLink       │
│ ├── TransferManager        TCP 文件流、16KB 批量写入、停滞看门狗                   │
│ ├── DevicePickerForm       设备瓦片、发送进度环                                    │
│ ├── IncomingPopupForm      接收确认弹窗、另存为、进度条                            │
│ └── ShellIntegration       右键菜单、开机自启                                     │
│ Protocol.cs / DFileV2.cs / SenderConfig.cs / AppLog / SenderSelfTest              │
└──────────────────────────────────────────────────────────────────────────────────┘

┌────────────────────────────── Android (SenderApp) ──────────────────────────────┐
│ SenderApp                  Application：持久化身份、ensureInstance()              │
│ MainActivity               UI、设备瓦片、文件选择、系统分享入口、进度局部刷新          │
│ SenderService              前台服务（connectedDevice），保活                       │
│ SenderRuntime              传输状态机、心跳、取消、复位、UI 回调                    │
│ ├── BleManager             BLE 广播/扫描/GATT Server+Client、CCCD 确认、自愈        │
│ ├── WifiDirectManager      discoverPeers()、P2P Client connect()                 │
│ └── TransferManager        TCP Server/Socket、文件流、MediaStore 落盘              │
│ Protocol.kt / DFileCodec.kt / DbgLog                                             │
└──────────────────────────────────────────────────────────────────────────────────┘
```

### 2. Windows 端模块职责

| 文件 | 职责 |
| --- | --- |
| `Program.cs` | 单实例 IPC（端口 28600 + 回退）、安装 `WindowsFormsSynchronizationContext`、CLI 参数 `--share`、`--selftest`、`--selftest-tcp`、`--check` |
| `MainApplicationContext.cs` | 托盘菜单、设备列表刷新、BLE 消息分发；`OnPhoneConnected` 触发 P2P TCP 控制通道；管理会话 CTS、进度环与接收弹窗；双端完成确认 |
| `BleManager.cs` | WinRT BLE 广播/扫描；`BleLink` 封装 GATT 读写，`BleFramer` 负责 14 字节分片重组；入站链路按对端 MAC 单实例复用；按 `P:<id>` 维护 `BlePeer` 身份 |
| `NativeWfdManager.cs` | `WiFiDirectAdvertisementPublisher` 常驻 GO 广告；`WiFiDirectConnectionListener` 立即接受连接；`NativeLink` 保存 GO/Client IP |
| `TransferManager.cs` | `SendStreamAsync` / `ReceiveStreamAsync`；`FrameBatchWriter` 16 KB 批量写入；`IdleGuard` 25 秒停滞看门狗；失败删除半截文件 |
| `DFileV2.cs` | DFile v2 帧头编解码、AES‑128‑GCM 加密/解密、密钥派生 |
| `DevicePickerForm.cs` | 设备瓦片按 `Identity` 键控（MAC 轮换原位更新），显示真实设备名与 ID，圆形发送进度环 |
| `IncomingPopupForm.cs` | 接收确认弹窗（接受/另存为/拒绝）与接收进度条 |
| `Protocol.cs` | UUID、端口、分片大小、本地设备 ID 持久化、JSON 解析、BLE 分片器、日志 |
| `SenderConfig.cs` | 默认接收目录、应用名、协议版本 |
| `ShellIntegration.cs` | 文件/文件夹右键菜单与开机自启注册表项 |
| `SenderSelfTest.cs` | 离线自检：密钥派生、DFile 帧、错误 sid 拒绝、回环加密传输、13 文件批量逐字节校验 |

### 3. Android 端模块职责

| 文件 | 职责 |
| --- | --- |
| `SenderApp.kt` | 自定义 `Application`，持久化 8 位设备 ID；`ensureInstance()` 防止早期访问 `instance` 崩溃 |
| `MainActivity.kt` | 主界面、附近电脑瓦片、点击发送/取消、系统分享入口；进度更新只局部刷新视图避免主线程积压 |
| `SenderService.kt` | 前台服务，保持 BLE/WFD 在后台可用 |
| `SenderRuntime.kt` | 核心状态机：`hello` 心跳、`wfd_invite` 响应、`sendToPc()` / 接收确认、图标状态、取消与复位；主线程进度消息合并 |
| `BleManager.kt` | BLE 广播（含 8 位 ID Service Data）、扫描、GATT Server/Client；CCCD 订阅确认、连接互斥、写入失败自愈与广播看门狗 |
| `WifiDirectManager.kt` | 常驻 `discoverPeers()`；传输时以 `groupOwnerIntent=0` 接入 Windows GO；获取 GO IP 与本机 P2P IP；清理 P2P 状态 |
| `TransferManager.kt` | TCP Server/Socket、`sendFilesStream` / `receiveOnStream`、`FrameBatchWriter`、`StallGuard`、MediaStore 落盘与失败清理 |
| `DFileCodec.kt` | 与 C# `DFileV2.cs` 字节级互通的 DFile v2 编解码 |
| `Protocol.kt` | UUID、端口、分片重组 `BleFramer`、`DbgLog` |

### 4. 关键设计决策

#### 4.1 为什么是 Windows GO / Android P2P Client
早期版本由 Android `createGroup()` 建组、Windows 枚举 WFD 候选接入，但蓝牙设备名与 Wi‑Fi Direct 名称常不一致（例如蓝牙名无空格、WFD 名带空格与型号后缀），且部分 Windows 网卡枚举不稳定。v2.0.8 改为 Windows 常驻 GO 广告、Android 用标准 P2P 协商主动接入，彻底移除热点兼容模式，电脑原 Wi‑Fi 不断开。

#### 4.2 为什么 P2P 建立后控制与文件都走 TCP 7788
实测 Wi‑Fi Direct 组建立期间，Windows ↔ Android 的 BLE GATT 写入偶发僵死（`GATT_ERR_UNLIKELY`），导致 `start` 等控制帧发不出。v2.0.9 将组建立后的全部控制与文件流迁到 P2P TCP，BLE 仅保留发现、心跳与电脑→手机方向的短邀请 `wfd_invite`。

#### 4.3 线程与 UI 同步
- **Windows**：`Program.cs` 先建立 `WindowsFormsSynchronizationContext` 再构造 `MainApplicationContext`，`_uiContext.Post` 必定投递到 WinForms UI 线程；进度通过 `Progress<double>` 自动合并到 UI 线程。
- **Android**：传输在后台线程执行，UI 更新经 `Handler(Looper.getMainLooper())`。`SenderRuntime.status()` 对进度消息做 remove+post 合并，队列里最多一条待处理进度；`MainActivity.onStatus()` 只更新进度条与圆环 `ratio`，不重建设备列表。

#### 4.4 身份与去重
BLE 随机 MAC 会随广播重启变化，故两端各自生成并持久化 8 位十六进制 ID，通过广播 Service Data 与 `hello` 消息交换。`Identity = P:<id> > N:<name> > A:<mac>`，设备选择器按 `Identity` 原位更新瓦片；Android 心跳按已保存的电脑 ID 解析当前 MAC。

#### 4.5 可靠性
- 16 KB 批量写入减少 Wi‑Fi Direct 小包数量（线路 DFile 帧不变）。
- 25 秒停滞看门狗主动关闭卡住的 socket，避免双端永久挂起。
- 接收失败一律删除本次未完成的空/半截文件及 Android MediaStore 待定记录。
- 进度在收到最终 `done`/`ok` 前封顶 99.9%，确认后统一 100%。

### 5. 传输状态机（简化）

```
idle
 ├─ 手机点击电脑图标 / 系统分享 ──> connecting（P2P Client 接入 Windows GO）
 │                                   └─> prompt（等待电脑接收确认，图标显示「待接收」）
 │                                        ├─ 电脑接受 ──> transferring（TCP 文件流）
 │                                        │                 ├─ ok ──> finished（100% → 1.5s 复位）
 │                                        │                 └─ 失败/超时 ──> 清理并复位
 │                                        ├─ 电脑拒绝 ──> 复位
 │                                        └─ 再点图标 ──> cancel ──> 双端复位
 └─ 电脑发 wfd_invite ──> P2P 接入 ──> ready/start ──> 手机确认 ──> receiving ──> 落盘并回 result
```

---

## English Version

### 1. Layered overview

See the diagram in section 1 above (platform blocks and file names are identical in both languages).

### 2. Windows module responsibilities

| File | Responsibility |
| --- | --- |
| `Program.cs` | Single‑instance IPC (port 28600 + fallback), installs `WindowsFormsSynchronizationContext`, CLI args `--share`, `--selftest`, `--selftest-tcp`, `--check` |
| `MainApplicationContext.cs` | Tray menu, device list refresh, BLE message routing; `OnPhoneConnected` triggers the P2P TCP control channel; session CTS, progress ring, receive popup; two‑sided completion confirmation |
| `BleManager.cs` | WinRT BLE advertise/scan; `BleLink` wraps GATT I/O; `BleFramer` reassembles 14‑byte fragments; inbound links reused per peer MAC; `BlePeer` identity keyed by `P:<id>` |
| `NativeWfdManager.cs` | Persistent GO advertisement via `WiFiDirectAdvertisementPublisher`; `WiFiDirectConnectionListener` accepts immediately; `NativeLink` holds GO/Client IPs |
| `TransferManager.cs` | `SendStreamAsync` / `ReceiveStreamAsync`; `FrameBatchWriter` 16 KB batched writes; `IdleGuard` 25 s stall watchdog; deletes partial files on failure |
| `DFileV2.cs` | DFile v2 header codec, AES‑128‑GCM encrypt/decrypt, key derivation |
| `DevicePickerForm.cs` | Tiles keyed by `Identity` (in‑place update across MAC rotation), real device name & ID, circular send progress ring |
| `IncomingPopupForm.cs` | Receive confirmation popup (accept / save as / decline) and progress bar |
| `Protocol.cs` | UUIDs, ports, fragment size, persistent local device ID, JSON parsing, BLE framer, logging |
| `SenderConfig.cs` | Default receive folder, app name, protocol version |
| `ShellIntegration.cs` | File/folder context menu and auto‑start registry entries |
| `SenderSelfTest.cs` | Offline self‑test: key derivation, DFile frames, bad `sid` rejection, loopback encrypted transfer, 13‑file byte‑for‑byte check |

### 3. Android module responsibilities

| File | Responsibility |
| --- | --- |
| `SenderApp.kt` | Custom `Application`, persistent 8‑digit device ID; `ensureInstance()` prevents early `instance` access crashes |
| `MainActivity.kt` | Main UI, nearby PC tiles, tap‑to‑send/cancel, system Share entry; partial view refresh for progress to avoid main‑thread backlog |
| `SenderService.kt` | Foreground service keeping BLE/WFD alive in the background |
| `SenderRuntime.kt` | Core state machine: `hello` heartbeat, `wfd_invite` response, `sendToPc()` / receive confirmation, tile states, cancel & reset; main‑thread progress coalescing |
| `BleManager.kt` | BLE advertising (with 8‑digit ID Service Data), scanning, GATT Server/Client; CCCD confirmation, connection mutex, write‑failure self‑healing, advertising watchdog |
| `WifiDirectManager.kt` | Persistent `discoverPeers()`; joins Windows GO with `groupOwnerIntent=0`; resolves GO IP and local P2P IP; cleans up P2P state |
| `TransferManager.kt` | TCP Server/Socket, `sendFilesStream` / `receiveOnStream`, `FrameBatchWriter`, `StallGuard`, MediaStore persistence and failure cleanup |
| `DFileCodec.kt` | DFile v2 codec byte‑compatible with C# `DFileV2.cs` |
| `Protocol.kt` | UUIDs, ports, `BleFramer` reassembly, `DbgLog` |

### 4. Key design decisions

#### 4.1 Why Windows GO / Android P2P Client
Earlier versions had Android call `createGroup()` and Windows enumerate WFD candidates, but Bluetooth names often differ from Wi‑Fi Direct names (e.g. spaces and model suffixes), and WFD candidate enumeration is unstable on some Windows adapters. v2.0.8 switched to a persistent Windows GO advertisement that Android joins via standard P2P negotiation, fully removing hotspot fallback and keeping the PC's Wi‑Fi connected.

#### 4.2 Why all post‑P2P control and files use TCP 7788
Real‑device testing showed that BLE GATT writes between Windows and Android intermittently stall (`GATT_ERR_UNLIKELY`) while a Wi‑Fi Direct group is active, blocking control frames such as `start`. v2.0.9 moved all post‑setup control and file streams onto P2P TCP; BLE is kept only for discovery, heartbeat, and the short PC→Phone `wfd_invite`.

#### 4.3 Threading & UI synchronization
- **Windows**: `Program.cs` installs `WindowsFormsSynchronizationContext` before constructing `MainApplicationContext`, so `_uiContext.Post` always lands on the WinForms UI thread; `Progress<double>` marshals progress automatically.
- **Android**: transfers run on background threads, UI updates go through `Handler(Looper.getMainLooper())`. `SenderRuntime.status()` coalesces progress messages (remove + post, at most one pending); `MainActivity.onStatus()` updates only the bar and ring `ratio` without rebuilding the device list.

#### 4.4 Identity & deduplication
BLE random MACs change on advertising restarts, so both sides generate and persist an 8‑digit hex ID exchanged via Service Data and `hello`. `Identity = P:<id> > N:<name> > A:<mac>` keys tiles in place; Android resolves the PC's current MAC from the saved PC ID during heartbeat.

#### 4.5 Reliability
- 16 KB batched writes reduce Wi‑Fi Direct small packets (wire DFile frames unchanged).
- 25‑second stall watchdog closes stuck sockets to prevent permanent hangs.
- Failed receptions always delete incomplete empty/partial files and pending Android MediaStore entries.
- Progress is capped at 99.9% until final `done`/`ok`, then unified to 100%.

### 5. Transfer state machine (simplified)

```
idle
 ├─ Phone taps PC tile / system Share ──> connecting (P2P Client joins Windows GO)
 │                                   └─> prompt (awaiting PC acceptance, tile shows "waiting")
 │                                        ├─ PC accepts ──> transferring (TCP file stream)
 │                                        │                 ├─ ok ──> finished (100% → 1.5 s reset)
 │                                        │                 └─ fail/timeout ──> cleanup & reset
 │                                        ├─ PC declines ──> reset
 │                                        └─ tap tile again ──> cancel ──> reset both sides
 └─ PC sends wfd_invite ──> P2P join ──> ready/start ──> phone confirms ──> receiving ──> persist & result
```
