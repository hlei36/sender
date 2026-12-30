# 更新日志 / Changelog

> **中文**：本项目由 AI 辅助完成，欢迎社区持续完善；变更记录按版本倒序排列。
> **English**: This project is AI‑assisted and open to community improvements. Entries are listed newest first.

---

## 中文版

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
