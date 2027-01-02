# 更新日志 / Changelog

> **中文**：本项目由 AI 辅助完成，欢迎社区持续完善；变更记录按版本倒序排列。
> **English**: This project is AI‑assisted and open to community improvements. Entries are listed newest first.

---

## 中文版

### v2.0.13（新电脑发现与 GATT 死锁修复）

- **Windows GATT 死锁根因修复**：`BleManager` 的 GATT 服务端事件（CTRL 读/写、设备名读）补齐 `GetDeferral()/Complete()`；此前缺少 deferral 导致写请求无人应答、对端 ATT 通道死锁，表现为「read GATT services failed: Unreachable / 0x8000FFFF」
- **Windows 扫描加固**：`ConnectAsync` 增加连接状态等待、12 秒服务发现超时与最多 4 次重试，并解包 `AggregateException` 让重试过滤器正确识别 `COMException`
- **可配置自主 GO 模式**：`NativeWfdManager` 支持 `%LOCALAPPDATA%\Sender\wfd_mode.txt` 写入 `autonomous` 时启用 Autonomous GO，兼容 Intel AX200 等在传统协商/监听模式下忽略探测帧、导致 Android 发现不到电脑的无线网卡；默认仍为标准 GO Negotiation
- **电脑真实名称**：`MainApplicationContext` 在入站链路上也发送 `hello`，让手机获知电脑的真实 WFD 设备名；发送超时由 15 秒放宽至 75 秒
- **Android 设备名优先与匹配**：`SenderRuntime` 三处调用 `connectToPc` 均传入电脑名称而非空串；`WifiDirectManager` 在按名称未找到设备时优先选择非 `DIRECT-` 前缀的设备（Windows 电脑通常直接用主机名，`DIRECT-` 多为打印机等外设）
- **版本**：Android `versionCode = 14`、`versionName = "2.0.13"`，Windows 安装包 `2.0.13`

### v2.0.12（电脑→手机握手回归修复）

- **修复 v2.0.11 回归**：`StartSendToPhoneAsync` 以 `CancellationTokenSource.Cancel()` 来「解除」120 秒阶段超时，但超时回调对任何取消都会执行 `EndSessionIfCurrent` → P2P TCP 建链成功瞬间就取消会话，电脑端 `ReadLineAsync(ready)` 立刻 `TaskCanceledException`，手机端报「未收到电脑文件列表」。现改为独立 `System.Threading.Timer`：解除超时只 `Dispose`，不再误触发回调
- **握手任务代数 `_wfdHandlerEpoch`**：Windows 对同一次接入可能多次回调 `OnPhoneConnected`，旧任务失败时安静退出，不再结束新任务的会话
- **握手早期断链保活**：电脑→手机方向在 P2P TCP 建立前的链路闪断保持会话，等待手机重新接入，35 秒兜底（总超时仍为 120 秒），到点恢复初始状态
- **超时提示区分**：`ready`/`decision` 阶段超时转为 `IOException`，分别提示「手机未发送就绪信号」「等待手机接收确认超时」，不再误报「传输已取消」
- **Android `acceptC2pViaP2p`**：失败路径关闭局部 `ServerSocket`/`Socket`，修复 7788 监听端口泄漏；复用现成 P2P 组的等待窗口由 8 秒收敛到 1.5 秒不再拖慢每次接入
- **诊断日志**：电脑端 BLE `CTRL` 写入异常写入 `sender-pc.log`；`FromIdAsync` 失败日志附带 `HRESULT`，重试 3→5 次
- **原生 WFD 协商模式**：`IsAutonomousGroupOwnerEnabled` 由 `true` 改为 `false`，改用标准 GO Negotiation。Autonomous GO 的 PD 响应不带 GO 工作频率（`Go oper freq = [0]`），且会拒绝无持久组设备的 GO Negotiation（`status 1`），导致新设备无法加入；标准协商可完成首次建组
- **接收端缓冲**：Android `saveToDownloadsDFile` 写入 MediaStore 时增加 64 KB `BufferedOutputStream`，避免逐帧 1422 字节跨进程 Binder 写造成消费慢于发送、链路积压
- **空闲看门狗**：Windows `IdleGuard` 由 25 秒放宽到 60 秒，给低速接收端留出缓冲消费与落盘时间，同时仍防止链路停滞永久挂起
- **验证**：离线自检 12 项、`--selftest-tcp` 两种模式通过；真机双向回归全部通过——电脑→手机 3 文件（14,650,464 字节）MD5 逐字节一致、手机→电脑 13 文件与单文件通过，双端进度与状态自动复位

### v2.0.11（Windows 稳定性 / 安全 / 性能修复）

- **会话复位**：`HandleNativePhoneAsync` 异常分支统一报错、通知对端并 `EndSession`，修复异常后永久卡在「当前已有传输任务进行中」的问题
- **完成提示**：电脑端接收成功后先解除「会话取消自动关窗」绑定再 `ShowFinished`，恢复「接收完成 / 保存位置」弹窗
- **P2P 握手**：新增 `_p2pInvited`，电脑→手机方向发出 `wfd_invite` 后 BLE 断开不再误取消会话；TCP 的 ready/decision/result/start 读取全部增加超时
- **WFD 自愈**：原生 Wi‑Fi Direct GO 广告增加看门狗，`Aborted/Stopped` 后自动重建
- **启动兜底**：IPC 端口全被占用时降级继续运行；注册表操作全部 try/catch；`Program` 捕获启动异常并提示
- **开机自启**：首次运行默认开启，之后完全以托盘菜单开关为准；安装器写入确认标记，不覆盖安装时的选择
- **清理旧路径**：移除 BLE `progress` 旧进度分支、`SendBleProgress` 死代码，以及旧版经 BLE 的 `start/decision/wifi` 兼容路径（约 300 行）
- **会话安全**：会话内消息必须属于当前活动会话且 `sid` 非空，拒绝空 `sid` 的取消/结果消息
- **DFile v2 性能**：发送端复用 `FrameWriter`，接收端复用 `FrameReader`（会话级 `AesGcm` 与缓冲区，消除逐帧分配）；接收流加 64 KB `BufferedStream`
- **文件处理**：发送端按打开后的实际文件长度声明；文件名净化处理 Windows 保留名（CON/NUL/COM1…）与结尾空格/点
- **其他**：`BleFramer` 增加残留分片超时与数量上限；`BleManager._stopping` 改为 `volatile`；接收弹窗显示发送方名称；两个窗体启用 DPI 缩放；默认接收目录改为 `%USERPROFILE%\Downloads\Sender`
- 离线自检新增「非法/保留文件名净化」，共 **12 项**通过；`--selftest-tcp` 两种模式通过

### v2.0.10（Android 进度修复）

- 修复手机→电脑方向手机端进度条滞后、电脑接收完成后手机进度条停在低位的问题：
  - 发送与接收进度回调按 100 ms 或 0.5% 增量节流，每文件结束与收到 `ok` 强制上报，完成后上报 100%
  - `SenderRuntime.status()` 合并主线程待处理进度消息，进度值单调不减
  - `MainActivity.onStatus()` 改为局部刷新进度条、圆环与标签，不再每次重建设备列表
  - `sendToPc()` 成功路径显式置 100%、复位 `busy/phase` 并 `resetTaskState()`；`onFinished()` 成功时图标恢复初始态，顶部进度条保持 100% 约 1.5 秒后复位
- 真机回归：14.1 MB 单文件进度 65% → 84% → 99% → 100%，与电脑端接收完成同步

### v2.0.9（原生 Wi‑Fi Direct 与进度统一）

- 删除热点兼容模式 `WlanManager.cs` 及所有回退调用，仅保留原生 Wi‑Fi Direct
- Windows 常驻 P2P GO 广告 + `WiFiDirectConnectionListener`；Android 改为 P2P Client 接入
- P2P 组建立后控制消息与文件全部走 TCP 7788，绕开 BLE 写入僵死
- 双端进度统一按实际已传输字节 / 总字节计算，取消 BLE `progress` 钳制
- Windows IPC 端口改为 28600，避让系统保留段 7751–7850，增加端口回退

### v2.0.8（移除热点兼容模式）

- 移除「手机建组/热点、电脑连接」的兼容路径，重构为 Windows GO / Android P2P Client
- 消除 Wi‑Fi Direct 名称与蓝牙名称不一致导致的候选匹配失败

### v2.0.7（WinForms UI 线程修复）

- 在 `Program.cs` 先安装 `WindowsFormsSynchronizationContext` 再构造 `MainApplicationContext`
- 修复设备选择器与接收确认弹窗空白/假死

### v2.0.6（稳定性与可靠性）

- 16 KB 批量写入（`FrameBatchWriter`），减少 Wi‑Fi Direct 小包数量
- 双端 25 秒停滞看门狗，主动关闭卡住 socket
- 接收失败删除未完成空/半截文件及 Android MediaStore 待定记录
- 进度未收到最终确认前封顶 99.9%
- 离线自检新增 13 文件批量加密传输逐字节一致性校验

### v2.0.5（完成时机与分享入口）

- 电脑→手机等待手机 `result` 确认落盘后再提示发送完成
- 系统分享进入 sender 后点击电脑图标不再重复弹出文件选择器

### v2.0.4（入站分片与设备身份）

- Windows 入站 BLE 链路按对端 MAC 单实例复用，修复分片撕裂导致的「一直待接收」
- 双端持久化 8 位设备 ID，所有控制消息携带 `id` 与真实设备名，界面显示真实名称与 `ID:` 编码

### v2.0.3（心跳、订阅确认与图标取消）

- Android 空闲心跳每 8 秒连接电脑 GATT 并发送 `hello`
- CCCD 订阅确认才认为链路就绪，连接互斥，杜绝二次发送「无订阅」
- 图标集中管理发送与取消：等待接收/发送中再点图标即取消，双端复位

### v2.0.2（广播自愈）

- Android 权限齐备后初始化 BLE，失败释放 GattServer，增加广播看门狗
- Windows 从入站 GATT 会话解析 MAC 登记设备，广播短暂中断时仍可见

### v2.0.1（首个自研版本）

- 移除华为分享与 NekoDrop 相关代码，改名为 sender
- 自研 BLE + Wi‑Fi Direct + TCP 7788 协议，DFile v2 AES‑128‑GCM 加密
- 修复 Android `SenderApp` 初始化崩溃、BLE 随机 MAC 重复设备、手机发现电脑、传输结束复位

---

## English Version

### v2.0.13 (Device discovery and GATT deadlock fix on new PCs)

- **Windows GATT deadlock root cause**: `BleManager` now calls `GetDeferral()/Complete()` in every GATT server event handler (CTRL read/write, device name read). Missing deferrals left write requests unanswered and deadlocked the peer's ATT channel, surfacing as "read GATT services failed: Unreachable / 0x8000FFFF"
- **Hardened `ConnectAsync`**: waits for connection status, adds a 12 s service-discovery timeout and up to 4 retries; unwraps `AggregateException` so retry filters see `COMException`
- **Configurable autonomous GO mode**: `NativeWfdManager` enables Autonomous GO when `%LOCALAPPDATA%\Sender\wfd_mode.txt` contains `autonomous`, for adapters such as Intel AX200 that ignore probes in standard negotiation/listen mode so Android peers cannot discover the PC. Standard GO Negotiation remains the default
- **Real PC name**: `MainApplicationContext` also sends `hello` on inbound links so the phone learns the PC's real WFD device name; send timeout relaxed from 15 s to 75 s
- **Android peer-name preference**: `SenderRuntime` passes the PC name to `connectToPc` at all three call sites; `WifiDirectManager` prefers non `DIRECT-` prefixed devices when the named peer is not found (Windows PCs advertise bare hostnames; `DIRECT-` is typically printers/peripherals)
- **Version**: Android `versionCode = 14`, `versionName = "2.0.13"`; Windows installer `2.0.13`

### v2.0.12 (PC → Phone handshake regression fix)

- **Fixes the v2.0.11 regression**: the 120 s phase timeout was "released" with `CancellationTokenSource.Cancel()`, but the timeout callback treated any cancellation as expiry and called `EndSessionIfCurrent` — so the session was cancelled the instant the P2P TCP link came up (`ReadLineAsync(ready)` threw `TaskCanceledException`, phone reported "no file list from PC"). Replaced with a standalone `System.Threading.Timer` that is simply disposed when released
- **Handler epoch `_wfdHandlerEpoch`**: Windows may raise `OnPhoneConnected` multiple times for one connection; stale tasks now exit quietly instead of tearing down the newer session
- **Keep session during early link drops**: PC → Phone keeps the session alive if the P2P link drops before TCP is up, waiting for the phone to reconnect (35 s backoff, 120 s total), then resets cleanly
- **Clearer timeout errors**: `ready`/`decision` timeouts are converted to `IOException` ("phone did not send ready", "timed out waiting for phone confirmation") instead of the misleading "transfer cancelled"
- **Android `acceptC2pViaP2p`**: failure paths now close the local `ServerSocket`/`Socket` (fixes port 7788 listener leak); existing-group wait reduced from 8 s to 1.5 s
- **Diagnostics**: BLE `CTRL` write exceptions are logged to `sender-pc.log`; `FromIdAsync` failures log the `HRESULT` and retry 5 times
- **Native WFD negotiation mode**: `IsAutonomousGroupOwnerEnabled` changed from `true` to `false` to use standard GO Negotiation. Autonomous GO omits the GO operating frequency in PD responses (`Go oper freq = [0]`) and rejects GO Negotiation from devices without a persistent group (`status 1`), blocking first-time joins; standard negotiation establishes the group reliably
- **Receive-side buffering**: Android `saveToDownloadsDFile` now wraps the MediaStore output stream in a 64 KB `BufferedOutputStream`, avoiding thousands of 1422-byte cross-process Binder writes that made the receiver slower than the sender
- **Idle guard**: Windows `IdleGuard` relaxed from 25 s to 60 s so slow receivers can drain buffered data and flush to disk, while still preventing permanent hangs
- **Verification**: offline self-test (12 checks) and `--selftest-tcp` pass; two-way device regressions all pass — PC → Phone 3 files (14,650,464 bytes) with byte-identical MD5, Phone → PC 13-file and single-file transfers, and automatic state reset on both ends

### v2.0.11 (Windows stability / security / performance fixes)

- **Session reset**: `HandleNativePhoneAsync` error path now reports the failure, notifies the peer, and calls `EndSession` — no more permanent "transfer in progress" lock‑up after an exception
- **Completion dialog**: detach the cancel‑closes‑popup registration before `ShowFinished`, restoring the "received / save location" dialog
- **P2P handshake**: new `_p2pInvited` flag so BLE drop after `wfd_invite` no longer cancels PC→Phone sessions; timeouts added to ready/decision/result/start reads on TCP
- **WFD self‑healing**: watchdog re‑creates the native Wi‑Fi Direct GO advertisement after `Aborted/Stopped`
- **Startup fallback**: degrade gracefully when all IPC ports are busy; registry calls wrapped in try/catch; `Program` catches startup exceptions
- **Auto‑start**: enabled by default on first run only, afterwards follows the tray menu toggle; installer writes a marker so install choices are respected
- **Legacy cleanup**: removed the old BLE `progress` branch, dead `SendBleProgress`, and legacy BLE `start/decision/wifi` handlers (~300 lines)
- **Session security**: in‑session messages require an active session and non‑empty matching `sid`, rejecting empty‑`sid` cancel/result injections
- **DFile v2 performance**: reusable `FrameWriter`/`FrameReader` (session‑scoped `AesGcm` and buffers, no per‑frame allocations); 64 KB `BufferedStream` for receiving
- **File handling**: sender declares the file length after opening; filename sanitization handles Windows reserved names (CON/NUL/COM1…) and trailing spaces/dots
- **Misc**: `BleFramer` stale/limit eviction; `BleManager._stopping` is `volatile`; receive popup shows sender name; DPI scaling on both forms; default save dir is `%USERPROFILE%\Downloads\Sender`
- Offline self‑test adds reserved‑filename sanitization; **12 checks** pass, plus `--selftest-tcp` in both modes

### v2.0.10 (Android progress fix)

- Fixed phone‑side progress lag in Phone → PC transfers, where the phone bar stalled after the PC had finished:
  - Progress callbacks throttled to 100 ms or 0.5% increments; forced report at end of each file and on `ok`; 100% on completion
  - `SenderRuntime.status()` coalesces pending main‑thread progress messages with monotonic progress
  - `MainActivity.onStatus()` now updates only the progress bar, ring, and label instead of rebuilding the device list
  - `sendToPc()` success path explicitly sets 100%, resets `busy/phase` and calls `resetTaskState()`; `onFinished()` restores the initial tile state and keeps the top bar at 100% for ~1.5 s
- Real‑device regression: 14.1 MB single file progressed 65% → 84% → 99% → 100% in sync with PC completion

### v2.0.9 (Native Wi‑Fi Direct & unified progress)

- Removed the hotspot compatibility mode `WlanManager.cs` and all fallback calls; native Wi‑Fi Direct only
- Windows persistent P2P GO advertisement + `WiFiDirectConnectionListener`; Android joins as P2P Client
- After P2P setup, all control messages and files run over TCP 7788, bypassing BLE write stalls
- Unified progress on both sides as actual transferred bytes / total bytes; removed BLE `progress` clamping
- Windows IPC port moved to 28600 to avoid reserved range 7751–7850, with port fallback

### v2.0.8 (Remove hotspot fallback)

- Removed the "phone creates group/hotspot, PC connects" path; refactored to Windows GO / Android P2P Client
- Eliminated candidate matching failures caused by Wi‑Fi Direct name differing from Bluetooth name

### v2.0.7 (WinForms UI thread fix)

- Install `WindowsFormsSynchronizationContext` in `Program.cs` before constructing `MainApplicationContext`
- Fixed blank/hung device picker and receive confirmation popup

### v2.0.6 (Stability & reliability)

- 16 KB batched writes (`FrameBatchWriter`) reducing Wi‑Fi Direct small packets
- 25‑second stall watchdog on both sides closing stuck sockets
- Cleanup of incomplete empty/partial files and Android MediaStore pending entries on failure
- Progress capped at 99.9% until final confirmation
- Offline self‑test added 13‑file encrypted batch byte‑for‑byte verification

### v2.0.5 (Completion timing & Share entry)

- PC → Phone now waits for the phone's `result` confirmation before reporting completion
- System Share entry no longer reopens the file picker when tapping the PC tile

### v2.0.4 (Inbound fragmentation & device identity)

- Windows inbound BLE links reused per peer MAC, fixing fragmented‑message tearing and perpetual "waiting for acceptance"
- Persistent 8‑digit device ID on both sides; all control messages carry `id` and real device name; UI shows real name and `ID:` code

### v2.0.3 (Heartbeat, CCCD confirmation & icon cancel)

- Android idle heartbeat connects to PC GATT every 8 s and sends `hello`
- Link is ready only after CCCD subscription confirmation; connection mutex prevents "no subscription" on second send
- Icon‑centric send/cancel: tap again while waiting or sending cancels and resets both sides

### v2.0.2 (Advertising self‑healing)

- Android initializes BLE only after permissions are granted; releases GattServer on failure; advertising watchdog added
- Windows registers devices from inbound GATT session MAC so they remain visible during brief advertising interruptions

### v2.0.1 (First custom‑protocol release)

- Removed Huawei Share and NekoDrop code; renamed to sender
- Custom BLE + Wi‑Fi Direct + TCP 7788 protocol with DFile v2 AES‑128‑GCM encryption
- Fixed Android `SenderApp` init crash, duplicate devices from BLE random MAC, phone discovering PC, and post‑transfer reset
