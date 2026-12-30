# 安全说明 / Security

> **中文**：本项目由 AI 辅助完成，安全设计仍有提升空间（如设备认证与配对确认），欢迎提出改进。
> **English**: This project is AI‑assisted; security hardening (e.g. device authentication and pairing confirmation) is welcome.

---

## 中文版

### 1. 数据加密

- 文件内容采用 **DFile v2** 帧格式：`AES‑128‑GCM`，会话密钥 `key = SHA‑256(UTF8(sid))[0..16]`，AAD 为 `64 × 'A'`。
- `sid` 为每次传输随机生成的 8 位十六进制串，通过控制通道交换；不同会话使用不同密钥。
- 每个数据帧独立校验 GCM 标签，并校验内外层 `fileId`、`seq`、连续序号与声明文件大小；错误 `sid` 或篡改会导致认证失败并立即中止会话。
- 同时保留 v1 明文帧兼容路径（发送方不写 `proto:"dfile"` 时启用），正常双端互通默认使用 v2 加密。

### 2. 控制信令

- BLE GATT 控制消息（`hello`、`wfd_invite`、`cancel`、`result`）为明文 JSON，仅承载设备名、设备 ID、文件清单与会话 ID，不承载文件内容。
- Wi‑Fi Direct 组由 P2P WPA2 保护；TCP 7788 监听在 P2P 组 IP 上，不暴露到路由器局域网。

### 3. 威胁模型与限制

本工具设计目标是**受信任设备间的便捷直传**，并非高安全等级传输工具：

- 无设备身份证书、无用户配对确认码（PIN/扫码），同一无线电范围内的设备可发现彼此并尝试发起传输；接收端弹窗需用户手动确认。
- 设备名与设备 ID 在 BLE 中明文广播，请勿在敏感场景使用真实姓名作为设备名。
- 无端到端前向保密，`sid` 随会话明文交换；不应传输机密资料。
- 接收端对单文件大小设有上限（Android 侧 50 GB），文件名会做路径穿越字符清理。

### 4. 漏洞报告

如发现安全问题，请优先在 GitHub 仓库通过 **Security → Report a vulnerability** 私下报告，不要在公开 Issue 中披露细节。报告建议包含受影响版本、复现步骤与影响范围。

### 5. 用户建议

- 仅在自己信任的环境与设备间使用，接收弹窗出现时核对发送方设备名与 ID。
- 传输完成后留意双端提示与接收目录，异常中断时程序会自动清理未完成文件。

---

## English Version

### 1. Payload encryption

- File contents use the **DFile v2** frame format: `AES‑128‑GCM`, session key `key = SHA‑256(UTF8(sid))[0..16]`, AAD `64 × 'A'`.
- `sid` is a random 8‑digit hex string generated per transfer and exchanged over the control channel; every session uses a distinct key.
- Each data frame verifies its GCM tag independently, along with inner/outer `fileId`, `seq`, contiguous sequence numbers, and the declared file size. A wrong `sid` or tampering causes authentication failure and immediately aborts the session.
- A v1 plaintext compatibility path is retained (used when the sender omits `proto:"dfile"`); normal sender ↔ sender transfers default to v2 encryption.

### 2. Control signaling

- BLE GATT control messages (`hello`, `wfd_invite`, `cancel`, `result`) are plaintext JSON carrying only device names, device IDs, file manifests, and session IDs — never file contents.
- The Wi‑Fi Direct group is protected by P2P WPA2; TCP 7788 listens on the P2P group IP and is not exposed to the LAN.

### 3. Threat model & limitations

This tool is designed for **convenient direct transfer between trusted devices**, not for high‑assurance security:

- No device certificates and no user pairing confirmation (PIN/QR). Devices within radio range can discover each other and attempt transfers; the receiver must manually confirm in a popup.
- Device name and ID are advertised in plaintext over BLE — avoid using your real name as a device name in sensitive contexts.
- No forward secrecy: `sid` is exchanged in plaintext with the session. Do not transfer confidential material.
- Receivers cap single file size (50 GB check on Android), and path‑traversal characters are stripped from filenames.

### 4. Vulnerability reporting

Please report security issues privately via **Security → Report a vulnerability** on GitHub rather than in a public issue. Include the affected version, reproduction steps, and impact.

### 5. User recommendations

- Use only among devices and in environments you trust; verify the sender's device name and ID in the receive popup.
- Check both sides' completion notices and the receive folder; incomplete files are cleaned up automatically after abnormal interruption.
