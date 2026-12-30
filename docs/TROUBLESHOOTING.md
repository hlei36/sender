# 常见问题与排查 / Troubleshooting

> **中文**：本项目由 AI 辅助完成，欢迎把你遇到的新问题与排查经验通过 Issue / PR 补充进来。
> **English**: This project is AI‑assisted — please share new issues and your debugging findings via issues or pull requests.

---

## 中文版

### 1. 日志位置

| 端 | 路径 |
| --- | --- |
| Windows | `%LOCALAPPDATA%\Sender\sender-pc.log` |
| Android | `adb shell run-as com.sender.app cat /data/data/com.sender.app/files/sender-android.log` |
| 硬件自检 | `SenderExe.exe --check` 输出同目录 `selftest.log` |

### 2. 发现类问题

| 现象 | 常见原因 | 处理 |
| --- | --- | --- |
| 手机看不到电脑 | 电脑端未启动；蓝牙未开；Android 未授予「附近设备」权限；Android 12+ 未开定位且 ROM 过滤扫描 | 确认托盘运行中；授予所有附近设备权限；必要时开启定位；运行 `SenderExe.exe --check` 验证 BLE |
| 电脑看不到手机 | 手机 BLE 广播被系统暂停；权限授予前初始化 BLE 导致 GattServer 句柄泄漏 | 手机重启应用；等待 8 秒心跳让电脑刷新 TTL；确认手机端状态显示「蓝牙已就绪」 |
| 同一手机显示两个图标 | BLE 随机 MAC 轮换 | 正常应自动按 `P:<id>` 去重；若仍重复，检查两端是否为同一版本，并更新到最新 |
| 设备显示「设备-xxxx」而非真实名称 | BLE 分片未完整重组，`hello` 中的 `name/id` 丢失 | 更新到 v2.0.4+；重启蓝牙与应用；查看 PC 日志是否有 `BLE 收到消息 t=hello` |

### 3. 连接与传输问题

| 现象 | 常见原因 | 处理 |
| --- | --- | --- |
| 一直「待接收」，电脑不弹确认框 | 旧版入站 BLE 分片被 RCW 键撕裂；或 P2P 未建立 | 确认 v2.0.4+；电脑日志查看 `TCP 收到手机 start`；重启双端 |
| 二次发送报「无订阅」 | Android 未等 CCCD 订阅成功即认为就绪，Windows 复用已关闭链路 | 更新到 v2.0.3+，等待应用自动重建链路 |
| 进度条两端不一致 / 手机进度滞后 | 旧版 BLE progress 回报钳制；或主线程被高频进度回调淹没 | 更新到 v2.0.9+（进度统一）/ v2.0.10+（节流与局部刷新） |
| 电脑显示已接收，手机仍停在发送中 | 旧版电脑未等手机 `result` 落盘确认 | 更新到 v2.0.5+ |
| 多照片传输卡住、出现空文件 | DFile 逐帧 flush 产生大量小包、链路停滞无超时 | 更新到 v2.0.6+（16 KB 批量写入 + 25 秒看门狗 + 失败清理） |
| 电脑→手机触发不了 P2P | BLE 写入偶发僵死影响 `wfd_invite` | 等待心跳自愈或重启应用；手机→电脑方向不依赖 BLE 写入 |
| 设备选择器或接收弹窗空白/假死 | WinForms 同步上下文未建立 | 更新到 v2.0.7+ |

### 4. 环境与权限

- **Wi‑Fi Direct 不可用**：确认无线网卡驱动支持 Microsoft Wi‑Fi Direct Virtual Adapter；部分企业/虚拟网卡或飞行模式会禁用 P2P。
- **Windows IPC 端口冲突**：原 7789 落入 Windows 保留段 7751–7850，现改为 28600 并支持回退；实际端口见 `%LOCALAPPDATA%\Sender\ipc_port.txt`。
- **Android 后台被杀**：将 sender 加入电池优化白名单，允许前台服务与通知权限。

### 5. 提交 Issue 时建议附带

1. Windows 与 Android 版本号
2. 双端设备型号、系统版本、无线网卡型号
3. 复现步骤与传输方向（手机→电脑 / 电脑→手机）
4. `sender-pc.log` 与 `sender-android.log` 中失败时间点前后各 30 行
5. `SenderExe.exe --check` 输出（若为发现类问题）

---

## English Version

### 1. Log locations

| Platform | Path |
| --- | --- |
| Windows | `%LOCALAPPDATA%\Sender\sender-pc.log` |
| Android | `adb shell run-as com.sender.app cat /data/data/com.sender.app/files/sender-android.log` |
| Hardware self‑test | `SenderExe.exe --check` writes `selftest.log` in the same directory |

### 2. Discovery issues

| Symptom | Common cause | Resolution |
| --- | --- | --- |
| Phone cannot see PC | PC not running; Bluetooth off; Android lacks Nearby Devices permission; Android 12+ location off with OEM scan filtering | Confirm tray process is running; grant all Nearby Devices permissions; enable location if needed; run `SenderExe.exe --check` |
| PC cannot see phone | Phone BLE advertising paused by OS; BLE initialized before permissions granted leaking GattServer handle | Restart the phone app; wait 8 s for heartbeat to refresh TTL; confirm status shows "Bluetooth ready" |
| Same phone appears twice | BLE random MAC rotation | Should be deduplicated by `P:<id>`; if not, ensure both sides are on the latest version |
| Device shown as "Device-xxxx" instead of real name | BLE fragments not fully reassembled, losing `name/id` in `hello` | Update to v2.0.4+; restart Bluetooth and apps; check PC log for `BLE 收到消息 t=hello` |

### 3. Connection & transfer issues

| Symptom | Common cause | Resolution |
| --- | --- | --- |
| Stuck at "Waiting for acceptance", no PC popup | Old inbound BLE fragments torn by RCW keying; or P2P not established | Confirm v2.0.4+; check PC log for `TCP 收到手机 start`; restart both sides |
| "No subscription" error on second send | Android assumed ready before CCCD confirmation; Windows reused a closed link | Update to v2.0.3+ and wait for automatic link rebuild |
| Progress mismatched / phone progress lagging | Old BLE progress clamping; or main thread flooded by high‑frequency callbacks | Update to v2.0.9+ (unified progress) / v2.0.10+ (throttling & partial refresh) |
| PC says received while phone still sending | Old PC did not wait for phone `result` confirmation | Update to v2.0.5+ |
| Multi‑photo transfer stalls, empty files left behind | DFile per‑frame flush produced many small packets with no stall timeout | Update to v2.0.6+ (16 KB batching + 25 s watchdog + cleanup) |
| PC → Phone fails to trigger P2P | Intermittent BLE write stalls affecting `wfd_invite` | Wait for heartbeat self‑healing or restart apps; Phone → PC does not depend on BLE writes |
| Device picker or receive popup blank/hung | WinForms synchronization context not installed | Update to v2.0.7+ |

### 4. Environment & permissions

- **Wi‑Fi Direct unavailable**: verify the Wi‑Fi adapter driver supports Microsoft Wi‑Fi Direct Virtual Adapter; some enterprise/virtual adapters or airplane mode disable P2P.
- **Windows IPC port conflict**: the old 7789 fell into the reserved range 7751–7850; now 28600 with fallback. Actual port is in `%LOCALAPPDATA%\Sender\ipc_port.txt`.
- **Android killed in background**: exempt sender from battery optimization and allow foreground service & notification permissions.

### 5. What to include in an issue

1. Windows and Android app versions
2. Device models, OS versions, and Wi‑Fi adapter model
3. Reproduction steps and transfer direction (Phone → PC / PC → Phone)
4. 30 lines before and after the failure timestamp from `sender-pc.log` and `sender-android.log`
5. Output of `SenderExe.exe --check` (for discovery problems)
