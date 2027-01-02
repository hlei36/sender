# sender — 跨平台原生 Wi‑Fi Direct 文件直传 / Cross‑Platform Native Wi‑Fi Direct File Transfer

> **中文**：这是一个**由 AI 辅助完成**的开源项目，从协议设计、双端实现到文档编写与真机调试均由 AI 协作完成。项目仍在演进，**非常欢迎大家提交 Issue、Pull Request、测试反馈与改进建议，一起持续完善**。
>
> **English**: This is an **AI‑assisted open‑source project** — protocol design, both client implementations, documentation, and real‑device debugging were carried out with AI assistance. The project is still evolving, and **issues, pull requests, test reports, and improvement suggestions are warmly welcome**.

---

## 中文版

Windows ↔ Android 点对点文件传输：蓝牙发现 + 原生 Wi‑Fi Direct P2P 直连 + TCP 7788 加密传输。**不经过路由器局域网，不依赖互联网，不模拟 Apple AirDrop，不兼容华为分享协议。**

### 核心特性

| 特性 | 说明 |
| --- | --- |
| **真·原生 Wi‑Fi Direct** | Windows 常驻 P2P GO 广告，Android 以标准 P2P Client 协商接入；**没有「手机开热点、电脑连热点」兼容模式**，电脑原 Wi‑Fi 保持不断开 |
| **蓝牙免配对发现** | BLE GATT 广播/扫描 + 分片 JSON 信令，无需系统蓝牙配对弹窗 |
| **双向传输** | 手机 → 电脑、电脑 → 手机均支持单文件与多文件批量发送；Android 支持系统分享菜单直接发送 |
| **端到端加密** | DFile v2 帧格式：AES‑128‑GCM，会话密钥由每次传输随机 `sid` 派生，逐帧校验 GCM 标签与序号 |
| **稳定设备身份** | 双端持久化 8 位设备 ID，BLE 随机 MAC 轮换仍只显示一个设备，图标显示真实设备名与 `ID: XXXXXXXX` |
| **图标集中管理** | 所有发送/等待/取消操作集中在电脑图标上；等待接收显示「待接收」，再点图标即取消并双端复位 |
| **进度口径一致** | 双端均按「实际已传输字节 / 总字节」计算，进度回调节流 + 主线程消息合并，完成态统一走到 100% |
| **可靠性保护** | 16 KB 批量写入减少小包、25 秒停滞看门狗、失败自动清理空/半截文件、1.5 秒后界面自动复位 |
| **Windows 集成** | 系统托盘常驻、文件/文件夹右键菜单「sender」、开机自启可选、接收确认弹窗 |

### 架构一览

```
              BLE 广播 / 扫描 / GATT（发现、心跳、电脑→手机 wfd_invite）
   Android sender App  <-------------------------------------------->  Windows SenderExe
   P2P Client                                                          P2P Group Owner
   192.168.137.247                                                     192.168.137.1
              <====== 原生 Wi‑Fi Direct P2P 组 + TCP 7788（DFile v2 AES‑128‑GCM）======>
                     ↓                                              ↓
              Download/Sender                              用户下载的 Sender 目录
```

Wi‑Fi Direct 组建立后，**控制消息（`hello` / `start` / `decision` / `ready` / `result`）与文件流全部走 P2P TCP 7788**，绕开 P2P 运行期间 BLE GATT 写入偶发僵死问题。BLE 仅保留设备发现、空闲心跳与电脑→手机方向的短邀请。

详细协议见 [`docs/PROTOCOL.md`](docs/PROTOCOL.md)，模块设计见 [`docs/ARCHITECTURE.md`](docs/ARCHITECTURE.md)，完整功能说明见 [`docs/FEATURES.md`](docs/FEATURES.md)。

### 环境要求

| 端 | 要求 |
| --- | --- |
| Windows | Windows 10 19041+ / Windows 11；支持 BLE 4.0+ 与 Wi‑Fi Direct（Microsoft Wi‑Fi Direct Virtual Adapter）的无线网卡；编译需 .NET 8 SDK（`net8.0-windows10.0.22621.0`） |
| Android | Android 8.0（API 26）+；支持 Wi‑Fi Direct 与 BLE；需授予「附近设备」、Wi‑Fi 状态与通知权限；编译需 JDK 17+、Android SDK 34 |

### 快速开始

1. **安装**：Windows 从 [Releases](../../releases) 下载 `sender-setup-2.0.13.exe` 或单文件 `SenderExe.exe`；Android 安装 `SenderApp.apk` 并授予附近设备权限。
2. **手机 → 电脑**：手机点击电脑图标选择文件（或从系统分享进入后直接点电脑图标）→ 图标显示「待接收 · 再点取消」→ 电脑弹接收确认框点击「接受」→ 双端进度同步到 100% 后自动复位。
3. **电脑 → 手机**：电脑托盘「选择手机发送文件」（或右键文件 →「sender」）→ 点击手机瓦片 → 手机确认接收 → 文件保存到 `Download/Sender`。
4. **取消**：传输中（含等待接收确认）再次点击手机上的电脑图标，即发送 `cancel`、关闭 TCP/Wi‑Fi Direct 并让双端回到初始状态。

### 目录结构

```
sender/
├── README.md                  项目总览与快速开始（中英双语）
├── LICENSE                    MIT 许可证
├── CHANGELOG.md               版本演进与修复记录（中英双语）
├── CONTRIBUTING.md            贡献指南（中英双语）
├── .gitignore                 忽略构建产物与运行日志
├── docs/
│   ├── PROTOCOL.md            自研协议完整规范（BLE / WFD / TCP / DFile v2）
│   ├── ARCHITECTURE.md        系统架构、模块职责、线程与状态机
│   ├── FEATURES.md            程序功能说明（双端交互、命令行、右键菜单）
│   ├── BUILD.md               双端编译、自检、安装包打包与发布指南
│   ├── TROUBLESHOOTING.md     常见问题与日志诊断
│   └── SECURITY.md            加密设计、威胁模型与漏洞报告
├── SenderExe/                 Windows 端（C# / .NET 8 / WinForms / WinRT）
└── SenderApp/                 Android 端（Kotlin / Gradle）
```

### 构建

```bash
# Windows（.NET 8 SDK）
dotnet build SenderExe/SenderExe.sln -c Release
SenderExe/SenderExe/bin/Release/net8.0-windows10.0.22621.0/SenderExe.exe --selftest

# Android（JDK 17+，ANDROID_HOME 指向 Android SDK）
cd SenderApp
./gradlew assembleDebug          # Windows: gradlew.bat assembleDebug
```

详见 [`docs/BUILD.md`](docs/BUILD.md)。

### 安全与限制

- 文件数据使用 AES‑128‑GCM 逐帧加密，密钥由每会话随机 `sid` 派生；BLE 控制信令为明文，**仅用于发现与握手，不承载文件内容**。
- 本工具面向受信任设备间传输，不含设备身份认证或用户配对确认码；请勿在不可信公共环境使用。
- 电脑→手机方向仍通过一条 BLE 短消息 `wfd_invite` 触发平板发起 P2P 连接；部分蓝牙栈在 P2P 运行期间可能出现 BLE 写入僵死，已通过心跳与重连自愈缓解。
- 不支持 Apple AirDrop / AWDL，也不支持华为分享协议；仅支持 sender 双端互通。

### 欢迎参与完善

本项目由 AI 辅助生成，仍有很多可以改进的地方：例如彻底去除电脑→手机方向对 BLE 短消息的依赖、增加设备配对认证、支持更多平台、完善自动化测试与多语言界面。欢迎通过 Issue 讨论方案，或直接提交 Pull Request。请先阅读 [`CONTRIBUTING.md`](CONTRIBUTING.md)。

### 许可证

[MIT License](LICENSE) — 可自由使用、修改、分发，保留版权与许可声明即可。

---

## English Version

`sender` is an open‑source peer‑to‑peer file transfer tool between Windows and Android. It uses BLE for discovery, **native Wi‑Fi Direct P2P** (Windows as Group Owner, Android as P2P Client) for the link, and an AES‑128‑GCM encrypted TCP channel on port 7788. **No LAN router, no cloud, no hotspot fallback.**

### Key Features

| Feature | Description |
| --- | --- |
| **True native Wi‑Fi Direct** | Windows advertises a persistent P2P GO; Android joins via standard P2P Client negotiation. **No "phone creates a hotspot, PC connects to it" fallback**; the PC's existing Wi‑Fi stays connected |
| **Pairing‑free BLE discovery** | BLE GATT advertise/scan with fragmented JSON signaling, no system pairing dialog |
| **Bidirectional transfer** | Phone → PC and PC → Phone, single or multiple files; Android system Share menu supported |
| **Encrypted payload** | DFile v2 frames with AES‑128‑GCM; key derived from a per‑transfer random `sid`; GCM tag and sequence verified per frame |
| **Stable device identity** | Persistent 8‑digit device ID on both sides; BLE random MAC rotation still shows one device, with real device name and `ID: XXXXXXXX` |
| **Icon‑centric control** | All send / wait / cancel actions live on the PC tile; tap again while waiting or sending to cancel and reset both sides |
| **Consistent progress** | Both sides compute `transferred bytes / total bytes`; throttled callbacks + main‑thread message coalescing; completion always reaches 100% |
| **Reliability guards** | 16 KB batched writes, 25‑second stall watchdog, automatic cleanup of empty/partial files, 1.5 s UI reset |
| **Windows integration** | System tray, file/folder context menu "sender", optional auto‑start, receive confirmation popup |

### Architecture

```
              BLE advertise / scan / GATT (discovery, heartbeat, PC→Phone wfd_invite)
   Android sender App  <-------------------------------------------->  Windows SenderExe
   P2P Client                                                          P2P Group Owner
   192.168.137.247                                                     192.168.137.1
              <====== Native Wi‑Fi Direct P2P + TCP 7788 (DFile v2 AES‑128‑GCM) ======>
                     ↓                                              ↓
              Download/Sender                              User's Downloads/Sender folder
```

Once the P2P group is established, **all control messages (`hello` / `start` / `decision` / `ready` / `result`) and file streams run over P2P TCP 7788**, avoiding intermittent BLE GATT write stalls during P2P operation. BLE is retained only for discovery, idle heartbeat, and the short PC→Phone invitation.

See [`docs/PROTOCOL.md`](docs/PROTOCOL.md) for the full protocol spec, [`docs/ARCHITECTURE.md`](docs/ARCHITECTURE.md) for module design, and [`docs/FEATURES.md`](docs/FEATURES.md) for complete feature documentation.

### Requirements

| Platform | Requirements |
| --- | --- |
| Windows | Windows 10 19041+ / 11; BLE 4.0+ and Wi‑Fi Direct capable Wi‑Fi adapter (Microsoft Wi‑Fi Direct Virtual Adapter); .NET 8 SDK (`net8.0-windows10.0.22621.0`) to build |
| Android | Android 8.0 (API 26)+ with Wi‑Fi Direct and BLE; Nearby Devices, Wi‑Fi state, and notification permissions; JDK 17+ and Android SDK 34 to build |

### Quick Start

1. **Install**: On Windows, download `sender-setup-2.0.13.exe` or the single‑file `SenderExe.exe` from [Releases](../../releases). On Android, install `SenderApp.apk` and grant Nearby Devices permissions.
2. **Phone → PC**: Tap the PC tile and pick files (or share into sender and tap the PC tile directly) → tile shows "Waiting for acceptance · tap to cancel" → accept on the PC → both progress bars reach 100% and reset.
3. **PC → Phone**: Right‑click the tray → "Select phone to send files" (or right‑click a file → "sender") → tap the phone tile → confirm on the phone → files are saved to `Download/Sender`.
4. **Cancel**: Tap the PC tile again while waiting or sending to send `cancel`, close TCP/Wi‑Fi Direct, and reset both sides.

### Project Layout

```
sender/
├── README.md                  Overview and quick start (bilingual)
├── LICENSE                    MIT License
├── CHANGELOG.md               Version history (bilingual)
├── CONTRIBUTING.md            Contribution guide (bilingual)
├── docs/
│   ├── PROTOCOL.md            Custom protocol specification (BLE / WFD / TCP / DFile v2)
│   ├── ARCHITECTURE.md        Architecture, module responsibilities, threading & state machine
│   ├── FEATURES.md            Feature reference (UI, CLI, context menu)
│   ├── BUILD.md               Build, self‑test, packaging, and release guide
│   ├── TROUBLESHOOTING.md     Common issues and log diagnostics
│   └── SECURITY.md            Encryption design, threat model, vulnerability reporting
├── SenderExe/                 Windows client (C# / .NET 8 / WinForms / WinRT)
└── SenderApp/                 Android client (Kotlin / Gradle)
```

### Build

```bash
# Windows (.NET 8 SDK)
dotnet build SenderExe/SenderExe.sln -c Release
SenderExe/SenderExe/bin/Release/net8.0-windows10.0.22621.0/SenderExe.exe --selftest

# Android (JDK 17+, ANDROID_HOME pointing to Android SDK)
cd SenderApp
./gradlew assembleDebug          # Windows: gradlew.bat assembleDebug
```

See [`docs/BUILD.md`](docs/BUILD.md) for details.

### Security & Limitations

- File payloads are encrypted frame‑by‑frame with AES‑128‑GCM using a key derived from a per‑session random `sid`. BLE control signaling is plaintext JSON **used only for discovery and handshake, never for file contents**.
- Designed for trusted devices; no device certificate or user pairing PIN is implemented. Do not use in untrusted public environments.
- PC → Phone still relies on a short BLE `wfd_invite` message to trigger the phone to initiate P2P. Some Bluetooth stacks intermittently stall BLE writes during P2P; heartbeat and link recovery mitigate this.
- Apple AirDrop / AWDL and Huawei Share are **not** supported; only sender ↔ sender interoperability is provided.

### Contributions Welcome

This project was created with AI assistance and has plenty of room to grow — e.g. removing the remaining BLE dependency for PC → Phone, adding device authentication, porting to more platforms, automated tests, and localization. Open an issue to discuss ideas or submit a pull request. Please read [`CONTRIBUTING.md`](CONTRIBUTING.md) first.

### License

[MIT License](LICENSE) — free to use, modify, and distribute with the copyright and license notice preserved.
