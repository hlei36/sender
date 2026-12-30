# 程序功能说明 / Feature Reference

> **中文**：本项目由 AI 辅助完成，欢迎持续完善。以下为双端全部功能与操作说明。
> **English**: This project is AI‑assisted and open for community improvements. Below is the complete feature and usage reference for both clients.

---

## 中文版

### 1. Windows 端（`SenderExe.exe`）

#### 1.1 启动与托盘
- 运行后驻留系统托盘，无主窗口；自动常驻原生 Wi‑Fi Direct GO 广告与 BLE 广播/扫描。
- 托盘菜单：
  - **选择手机发送文件**：打开设备选择器，点击手机瓦片发起发送
  - **打开接收目录 `<默认目录>`**：打开默认接收文件夹（不存在则创建）
  - **开机自动启动**：切换当前用户的自启项
  - **退出**：停止 BLE/WFD、清理会话并退出
- 单实例：重复启动会把参数通过本机 IPC（端口 28600，支持回退）转发给已运行实例，不重复拉起托盘。

#### 1.2 设备选择器
- 显示附近已发现的 Android 设备：真实设备名 + `ID: XXXXXXXX`。
- 按稳定身份 `Identity` 维护瓦片，蓝牙随机 MAC 轮换时原位更新，不会出现重复设备。
- 选中文件后点击设备瓦片开始发送，圆形进度环按实际传输字节百分比推进；电脑→手机完成需等待手机 `result` 确认落盘后才提示完成。

#### 1.3 接收确认弹窗
- 手机发来文件时弹出：「`<设备名>` 发送来 N 个文件（总大小）」。
- 三个操作：
  - **接受（`<默认目录>`）**：直接接收
  - **另存为…**：选择目标文件夹
  - **拒绝**：发送 `decision ok=false`，双端复位
- 接收中显示进度条；完成后显示保存结果并给出托盘提示。

#### 1.4 右键菜单与命令行
安装后（或运行 `ShellIntegration.RegisterShellMenu`）会在 HKCU 注册：
- 文件右键 → **sender**
- 文件夹右键 → **sender**

命令行参数：

| 参数 | 说明 |
| --- | --- |
| `--share <文件1> [<文件2> ...]` | 从右键菜单/命令行带文件启动，打开设备选择器并预置待发送文件 |
| `--check` | 硬件自检：验证 WinRT BLE GATT Server / 广播 / 扫描，结果写入 `selftest.log` |
| `--selftest` | 离线协议自检（密钥派生、DFile 帧、错误 sid 拒绝、回环加密传输逐字节一致、13 文件批量、默认目录） |
| `--selftest-tcp` | TCP v1 明文回环自检（监听与主动连接两种模式） |

#### 1.5 接收目录与运行日志
- 默认接收目录：`%USERPROFILE%\Downloads\Sender`（在 `SenderConfig.cs` 中修改）。
- 运行日志：`%LOCALAPPDATA%\Sender\sender-pc.log`
- 持久化设备 ID：`%LOCALAPPDATA%\Sender\device_id.txt`
- IPC 实际端口：`%LOCALAPPDATA%\Sender\ipc_port.txt`

---

### 2. Android 端（`SenderApp.apk`）

#### 2.1 主界面
- 顶部标题、状态文本与横向进度条；下方为附近电脑瓦片（显示真实设备名与 `ID: XXXXXXXX`）。
- 首次打开申请「附近设备」（Android 12+）、Wi‑Fi 状态、通知等权限；权限齐备后初始化 BLE 并开始搜索。
- 空列表时显示已扫描广播条数，便于判断是权限问题还是电脑未启动。

#### 2.2 手机 → 电脑
1. 点击电脑图标 → 系统文件选择器（支持多选）→ 选中后立即建立 P2P 连接并发送。
2. 图标状态：
   - **待接收 · 再点取消**：橙色起始弧，等待电脑点击「接受」
   - **发送中 xx% · 再点取消**：蓝色进度弧，按实际已传输字节推进
3. 传输中再次点击同一图标 → 发送 `cancel`、关闭 TCP/Wi‑Fi Direct，双端回到初始状态。
4. 完成后 Toast 提示，顶部进度条走到 100% 并停留约 1.5 秒，图标恢复初始态。

#### 2.3 系统分享入口
在相册/文件管理器中选择文件 → 分享 → 选择「sender」→ 进入主界面后**直接点击电脑图标即开始发送**，不会再次弹出文件选择器。

#### 2.4 电脑 → 手机
- 电脑发起邀请后，手机收到 P2P 接入并弹出接收确认面板：「`<电脑名>` 发送来 N 个文件（总大小），是否接收？」。
- 接受后文件保存到 `Download/Sender/<文件名>`，通过 MediaStore 落盘；同名文件自动追加 `(1)`、`(2)` 后缀。
- 接收失败或取消时删除未完成文件与 MediaStore 待定记录。

#### 2.5 后台保活与自愈
- `SenderService` 前台服务（`connectedDevice` 类型）保持进程活跃。
- 空闲时每 8 秒主动连接电脑 GATT 并发送 `hello` 心跳，即使手机广播被系统暂停，电脑仍能看到手机。
- BLE 广播看门狗、连接互斥、CCCD 订阅确认、写入失败重建链路，保障二次发送可用。

#### 2.6 应用日志
```bash
adb shell run-as com.sender.app cat /data/data/com.sender.app/files/sender-android.log
```

---

### 3. 进度显示规则（双端一致）
- 进度 = 实际已传输字节 / 总字节，发送端与接收端使用同一口径。
- 收到最终 `done`/`ok` 前最高显示 99.9%，确认完成后统一 100%。
- Android 端进度回调按 100 ms 或 0.5% 增量节流，主线程合并为最新一条消息，进度值单调不减；界面只做局部刷新，避免大量消息积压导致进度条滞后或卡住。

### 4. 已知限制
- 仅支持 sender Windows ↔ sender Android 互通；不支持 Apple AirDrop、华为分享或第三方快传协议。
- 电脑→手机方向需先通过一条 BLE 短消息 `wfd_invite` 触发平板发起 P2P 连接；部分蓝牙栈在 P2P 期间 BLE 写入偶发僵死，心跳与重连机制可缓解，但不如手机→电脑方向稳定。
- 单文件上限受接收端实现约束（Android 侧校验不超过 50 GB）。

---

## English Version

### 1. Windows client (`SenderExe.exe`)

#### 1.1 Startup & tray
- Runs in the system tray with no main window; keeps native Wi‑Fi Direct GO advertisement and BLE advertise/scan active.
- Tray menu:
  - **Select phone to send files**: opens the device picker; tap a phone tile to start sending
  - **Open receive folder `<default>`**: opens (or creates) the default receive directory
  - **Start with Windows**: toggles per‑user auto‑start
  - **Exit**: stops BLE/WFD, cleans up sessions, and exits
- Single instance: relaunching forwards arguments over local IPC (port 28600 with fallback) to the running instance.

#### 1.2 Device picker
- Shows discovered Android devices with real device name + `ID: XXXXXXXX`.
- Tiles are keyed by stable `Identity` and updated in place across BLE random MAC rotations; no duplicate devices.
- Pick files then tap a device tile to send; the circular ring reflects actual transferred bytes. PC → Phone waits for the phone's `result` confirmation before reporting completion.

#### 1.3 Receive confirmation popup
- Shown when the phone sends files: "`<device name>` sent N files (total size)".
- Actions:
  - **Accept (`<default folder>`)**: receive directly
  - **Save as…**: choose a target folder
  - **Decline**: sends `decision ok=false` and resets both sides
- Shows a progress bar during reception and a tray notification on completion.

#### 1.4 Context menu & CLI
Installation (or `ShellIntegration.RegisterShellMenu`) registers under HKCU:
- File right‑click → **sender**
- Folder right‑click → **sender**

CLI arguments:

| Argument | Description |
| --- | --- |
| `--share <file1> [<file2> ...]` | Launch with files from context menu/CLI, preloading the device picker |
| `--check` | Hardware self‑test: WinRT BLE GATT Server / advertise / scan; writes `selftest.log` |
| `--selftest` | Offline protocol self‑test (key derivation, DFile frames, bad `sid` rejection, loopback AES‑GCM byte equality, 13‑file batch, default folder) |
| `--selftest-tcp` | TCP v1 plaintext loopback self‑test (listen and connect modes) |

#### 1.5 Receive folder & logs
- Default receive folder: `%USERPROFILE%\Downloads\Sender` (edit `SenderConfig.cs`).
- Runtime log: `%LOCALAPPDATA%\Sender\sender-pc.log`
- Persistent device ID: `%LOCALAPPDATA%\Sender\device_id.txt`
- Actual IPC port: `%LOCALAPPDATA%\Sender\ipc_port.txt`

---

### 2. Android client (`SenderApp.apk`)

#### 2.1 Main screen
- Title, status text, horizontal progress bar; nearby PC tiles below showing real device name and `ID: XXXXXXXX`.
- On first launch requests Nearby Devices (Android 12+), Wi‑Fi state, and notification permissions; BLE initializes once permissions are granted.
- Empty list shows the scanned advertisement count to help distinguish permission issues from a PC that is not running.

#### 2.2 Phone → PC
1. Tap the PC tile → system file picker (multi‑select) → P2P connection and transfer start immediately after selection.
2. Tile states:
   - **Waiting for acceptance · tap to cancel**: orange starting arc while waiting for the PC to accept
   - **Sending xx% · tap to cancel**: blue progress arc driven by actual transferred bytes
3. Tap the same tile again during transfer → sends `cancel`, closes TCP/Wi‑Fi Direct, and resets both sides.
4. On completion a Toast appears, the top bar holds 100% for ~1.5 s, and the tile returns to its initial state.

#### 2.3 System Share entry
Select files in Gallery/Files → Share → "sender" → **tap the PC tile directly to send**; the file picker is not shown again.

#### 2.4 PC → Phone
- After the PC invites, the phone joins P2P and shows a confirmation panel: "`<PC name>` sent N files (total size). Receive?"
- Accepted files are saved to `Download/Sender/<filename>` via MediaStore; duplicate names get `(1)`, `(2)` suffixes.
- Failed or cancelled transfers delete incomplete files and pending MediaStore entries.

#### 2.5 Background keep‑alive & self‑healing
- `SenderService` foreground service (`connectedDevice`) keeps the process alive.
- Every 8 s when idle the phone connects to the PC GATT and sends a `hello` heartbeat, so the PC still sees the phone even if Android pauses advertising.
- Advertising watchdog, connection mutex, CCCD subscription confirmation, and link rebuild on write failures keep repeat sends working.

#### 2.6 Application log
```bash
adb shell run-as com.sender.app cat /data/data/com.sender.app/files/sender-android.log
```

---

### 3. Progress rules (identical on both sides)
- Progress = actual transferred bytes / total bytes, using the same definition on sender and receiver.
- Capped at 99.9% until final `done`/`ok`; 100% once confirmed.
- Android throttles progress callbacks to 100 ms or 0.5% increments, coalesces main‑thread messages to the latest one, keeps progress monotonic, and updates only affected views to avoid queue buildup and lag.

### 4. Known limitations
- Only sender Windows ↔ sender Android is supported; Apple AirDrop, Huawei Share, and other quick‑share protocols are not compatible.
- PC → Phone still requires a short BLE `wfd_invite` to trigger the phone to initiate P2P; some Bluetooth stacks intermittently stall BLE writes during P2P. Heartbeat and reconnection mitigate this, but this direction is less robust than Phone → PC.
- Maximum single file size is constrained by the receiver (50 GB check on Android).
