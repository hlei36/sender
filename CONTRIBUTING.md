# 贡献指南 / Contributing

> **中文**：本项目由 AI 辅助完成，仍有大量可完善空间。欢迎所有人通过 Issue、Pull Request、真机测试、文档改进参与共建。
> **English**: This project was built with AI assistance and has plenty of room to grow. Everyone is welcome to contribute via issues, pull requests, real‑device testing, and documentation improvements.

---

## 中文版

### 1. 提交前检查

- Windows 端：`dotnet build SenderExe/SenderExe.sln -c Release` 与 `SenderExe.exe --selftest` 通过
- Android 端：`cd SenderApp && ./gradlew assembleDebug` 通过
- 如修改协议，同步更新 `docs/PROTOCOL.md` 与 `CHANGELOG.md`
- 如新增/变更用户可见行为，同步更新 `README.md` 与 `docs/FEATURES.md`
- 文档尽量保持中英双语一致
- 不要提交构建产物、运行日志、个人照片或二进制安装包

### 2. 分支与 PR

1. 从 `main` 创建特性分支，例如 `fix/progress-sync` 或 `docs/readme`
2. 保持提交粒度清晰，提交信息说明「改了什么、为什么」
3. 发起 PR 时描述：问题现象、根因、改动点、验证方式（含真机型号与字节数/进度验证结果）
4. 协议变更需说明双端兼容性与版本号影响

### 3. 代码约定

- Windows（C#）：.NET 8、`Nullable enable`；WinForms 控件只能在 UI 线程创建/访问；BLE 入站链路必须按对端 MAC 单实例复用
- Android（Kotlin）：minSdk 26 / targetSdk 34；UI 更新走主线程，进度回调需节流与合并；BLE 写操作需自愈与连接互斥
- 双端文件帧格式、JSON 字段名与端口常量必须保持一致（见 `docs/PROTOCOL.md`）

### 4. 真机回归建议

至少覆盖：
- 手机 → 电脑、电脑 → 手机双向单文件与多文件
- 系统分享入口进入后点击电脑图标
- 等待接收期间再次点击图标取消，双端复位
- 双端进度条同步与完成态 100%
- 接收后文件逐字节一致（MD5/字节数核对），无空文件或半截文件

### 5. 安全问题

请勿在公开 Issue 中披露安全漏洞细节，按 `docs/SECURITY.md` 中的方式私下报告。

### 6. 特别欢迎的改进方向

- 彻底去除电脑→手机方向对 BLE `wfd_invite` 短消息的依赖
- 增加设备认证 / 配对确认码与更完整的威胁防护
- 跨平台支持（macOS / Linux / iOS）
- 自动化测试、CI 工作流与多语言界面
- 协议文档与故障排查案例补充

---

## English Version

### 1. Pre‑submission checklist

- Windows: `dotnet build SenderExe/SenderExe.sln -c Release` and `SenderExe.exe --selftest` pass
- Android: `cd SenderApp && ./gradlew assembleDebug` passes
- If you change the protocol, update `docs/PROTOCOL.md` and `CHANGELOG.md` accordingly
- If you change user‑visible behavior, update `README.md` and `docs/FEATURES.md`
- Keep documentation bilingual (Chinese + English) where practical
- Do not commit build artifacts, runtime logs, personal photos, or binary installers

### 2. Branches & pull requests

1. Create a feature branch from `main`, e.g. `fix/progress-sync` or `docs/readme`
2. Keep commits focused; explain **what** changed and **why**
3. In the PR description, include the symptom, root cause, changes, and verification (device model, byte counts, progress observations)
4. Protocol changes must state cross‑platform compatibility and version impact

### 3. Coding conventions

- Windows (C#): .NET 8, `Nullable enable`; WinForms controls must be created/accessed on the UI thread; inbound BLE links must be reused as a single instance per peer MAC
- Android (Kotlin): minSdk 26 / targetSdk 34; UI updates on the main thread; progress callbacks throttled and coalesced; BLE writes need self‑healing and a connection mutex
- Frame format, JSON field names, and port constants must stay in sync across both platforms (see `docs/PROTOCOL.md`)

### 4. Recommended real‑device regression

Cover at least:
- Both directions, single and multiple files
- System Share entry followed by tapping the PC tile
- Tap‑to‑cancel while waiting for acceptance, with both sides resetting
- Synchronized progress on both sides and 100% completion
- Byte‑for‑byte integrity (MD5 / byte count), no empty or partial files

### 5. Security issues

Please do not disclose vulnerability details in public issues; report privately as described in `docs/SECURITY.md`.

### 6. High‑value improvement ideas

- Eliminate the remaining BLE `wfd_invite` dependency for PC → Phone
- Add device authentication / pairing confirmation and stronger threat protection
- Port to additional platforms (macOS / Linux / iOS)
- Automated tests, CI workflows, and additional localizations
- More protocol documentation and troubleshooting case studies
