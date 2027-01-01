# 构建、自检与发布指南 / Build, Self‑Test & Release Guide

> **中文**：本项目由 AI 辅助完成，欢迎持续完善与补充构建脚本 / CI。
> **English**: This project is AI‑assisted; improvements to build scripts and CI are welcome.

---

## 中文版

### 1. 环境要求

| 端 | 工具 |
| --- | --- |
| Windows | Windows 10 19041+ / 11；[.NET 8 SDK](https://dotnet.microsoft.com/download)（目标框架 `net8.0-windows10.0.22621.0`）；可选 [Inno Setup 6](https://jrsoftware.org/isinfo.php) 用于生成安装包 |
| Android | JDK 17+（本项目实测 JDK 21）；Android SDK Platform 34；Android Studio 或命令行 `gradlew` |

### 2. Windows 端构建

```powershell
# 调试构建
dotnet build SenderExe/SenderExe.sln -c Debug

# 发布构建
dotnet build SenderExe/SenderExe.sln -c Release
```

#### 自包含单文件发布（无需目标电脑安装 .NET）

```powershell
dotnet publish SenderExe/SenderExe/SenderExe.csproj `
  -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true `
  -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:EnableCompressionInSingleFile=true `
  -p:DebugType=none -p:DebugSymbols=false `
  -o SenderExe/publish
```

输出：`SenderExe/publish/SenderExe.exe`。

#### 生成 Inno Setup 安装包

设置 `ISCC` 环境变量指向 `ISCC.exe`（或将其加入 PATH），然后运行：

```powershell
$env:ISCC = "C:\Program Files (x86)\Inno Setup 6\ISCC.exe"
.\SenderExe\build-installer.ps1
```

脚本会依次完成自包含发布和 `installer.iss` 编译，输出 `sender-setup-<version>.exe`（默认输出到上一级 `installer` 目录，可在 `installer.iss` 的 `OutputDir` 修改）。

### 3. Android 端构建

```bash
cd SenderApp
# Windows CMD/PowerShell 使用 gradlew.bat
./gradlew assembleDebug     # 输出 app/build/outputs/apk/debug/app-debug.apk
./gradlew assembleRelease   # 需要配置签名密钥后发布
```

Gradle Wrapper 已包含在仓库中（`gradle/wrapper/gradle-wrapper.jar.b64` 与 `gradle-wrapper.properties`），无需单独安装 Gradle。首次运行 `gradlew` / `gradlew.bat` 时会自动把 base64 文本还原为 `gradle-wrapper.jar`（该 jar 被 `.gitignore` 忽略）。确保 `ANDROID_HOME` 指向 Android SDK，或由 Android Studio 自动配置。

安装到真机：

```bash
adb install -r app/build/outputs/apk/debug/app-debug.apk
```

### 4. 自检命令

```powershell
# 离线协议自检（12 项：密钥派生、DFile 帧、错误 sid 拒绝、回环 AES-GCM、
# v1 回退、13 文件批量逐字节一致、默认接收目录、非法/保留文件名净化）
./SenderExe.exe --selftest

# TCP v1 明文回环自检（监听与主动连接两种模式）
./SenderExe.exe --selftest-tcp

# 硬件自检（WinRT BLE GATT 服务/广播/扫描，写入 selftest.log）
./SenderExe.exe --check
```

Android 侧日志（真机调试）：

```bash
adb shell run-as com.sender.app cat /data/data/com.sender.app/files/sender-android.log
```

### 5. 版本号维护位置

| 位置 | 当前值 | 说明 |
| --- | --- | --- |
| `SenderApp/app/build.gradle.kts` | `versionCode = 12`, `versionName = "2.0.10"` | Android 版本 |
| `SenderExe/installer.iss` | `#define MyAppVersion "2.0.11"` | Windows 安装包版本（Windows 端代码 2.0.11） |
| `CHANGELOG.md` | 最新 v2.0.11 | 变更记录 |

### 6. 推送到 GitHub 与发布

```bash
git remote add origin https://github.com/<用户名>/<仓库名>.git
git push -u origin main
```

二进制产物建议放在 GitHub Releases，不要提交到仓库：

1. 在 GitHub 仓库页面点击 **Releases → Draft a new release**
2. 打标签 `v2.0.11`，填写 `CHANGELOG.md` 中对应内容
3. 上传 `SenderExe.exe`（或 `sender-setup-2.0.11.exe`）与 `SenderApp.apk`
4. 发布

> 注意：本仓库刻意不包含任何测试照片、截图、运行日志或个人文件；`.gitignore` 已排除构建产物与日志。

---

## English Version

### 1. Requirements

| Platform | Tools |
| --- | --- |
| Windows | Windows 10 19041+ / 11; [.NET 8 SDK](https://dotnet.microsoft.com/download) (target `net8.0-windows10.0.22621.0`); optional [Inno Setup 6](https://jrsoftware.org/isinfo.php) for the installer |
| Android | JDK 17+ (JDK 21 used for development); Android SDK Platform 34; Android Studio or command‑line `gradlew` |

### 2. Build the Windows client

```powershell
dotnet build SenderExe/SenderExe.sln -c Debug
dotnet build SenderExe/SenderExe.sln -c Release
```

#### Self‑contained single‑file publish (no .NET runtime needed on target PC)

```powershell
dotnet publish SenderExe/SenderExe/SenderExe.csproj `
  -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true `
  -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:EnableCompressionInSingleFile=true `
  -p:DebugType=none -p:DebugSymbols=false `
  -o SenderExe/publish
```

Output: `SenderExe/publish/SenderExe.exe`.

#### Build the Inno Setup installer

Set `ISCC` to `ISCC.exe` (or put it on PATH), then run:

```powershell
$env:ISCC = "C:\Program Files (x86)\Inno Setup 6\ISCC.exe"
.\SenderExe\build-installer.ps1
```

This publishes the self‑contained executable and compiles `installer.iss`, producing `sender-setup-<version>.exe` (by default in the parent `installer` directory; adjust `OutputDir` in `installer.iss`).

### 3. Build the Android client

```bash
cd SenderApp
# On Windows CMD/PowerShell use gradlew.bat
./gradlew assembleDebug     # app/build/outputs/apk/debug/app-debug.apk
./gradlew assembleRelease   # requires signing configuration
```

The Gradle Wrapper is included as text (`gradle/wrapper/gradle-wrapper.jar.b64` and `gradle-wrapper.properties`); no separate Gradle install is needed. The first `gradlew` / `gradlew.bat` run automatically restores `gradle-wrapper.jar` from the base64 copy (the jar itself is gitignored). Set `ANDROID_HOME` to your Android SDK or let Android Studio configure it.

Install on a device:

```bash
adb install -r app/build/outputs/apk/debug/app-debug.apk
```

### 4. Self‑test commands

```powershell
# Offline protocol self‑test (12 checks: key derivation, DFile frames, bad sid rejection,
# loopback AES‑GCM, v1 fallback, 13‑file batch byte equality, default folder, reserved names)
./SenderExe.exe --selftest

# TCP v1 plaintext loopback self‑test (listen & connect modes)
./SenderExe.exe --selftest-tcp

# Hardware self‑test (WinRT BLE GATT server / advertise / scan, writes selftest.log)
./SenderExe.exe --check
```

Android log for real‑device debugging:

```bash
adb shell run-as com.sender.app cat /data/data/com.sender.app/files/sender-android.log
```

### 5. Version locations

| Location | Current value | Notes |
| --- | --- | --- |
| `SenderApp/app/build.gradle.kts` | `versionCode = 12`, `versionName = "2.0.10"` | Android version |
| `SenderExe/installer.iss` | `#define MyAppVersion "2.0.11"` | Windows installer version (Windows code 2.0.11) |
| `CHANGELOG.md` | latest v2.0.11 | Release notes |

### 6. Push to GitHub & release

```bash
git remote add origin https://github.com/<username>/<repo>.git
git push -u origin main
```

Keep binaries in GitHub Releases rather than in the repository:

1. On the repository page, choose **Releases → Draft a new release**
2. Tag `v2.0.11` and paste the matching `CHANGELOG.md` section
3. Attach `SenderExe.exe` (or `sender-setup-2.0.11.exe`) and `SenderApp.apk`
4. Publish

> This repository intentionally contains no test photos, screenshots, runtime logs, or personal files; `.gitignore` excludes build outputs and logs.
