# 一键重新编译并打包 SenderExe 安装包（自包含 .NET 8 运行时，无需目标电脑安装 .NET）
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$iscc = if ($env:ISCC) { $env:ISCC } else { (Get-Command ISCC.exe -ErrorAction SilentlyContinue).Source }

if (-not $iscc -or -not (Test-Path $iscc)) {
    throw "找不到 Inno Setup 编译器：请设置环境变量 ISCC 指向 ISCC.exe，或将其加入 PATH（例如 C:\Program Files (x86)\Inno Setup 6）"
}

Write-Host "1/2 发布自包含单文件 SenderExe.exe（内置 .NET 8 Desktop Runtime + WinRT 支持）..."
dotnet publish "$root\SenderExe\SenderExe.csproj" `
    -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -p:DebugType=none -p:DebugSymbols=false `
    -o "$root\publish"
if ($LASTEXITCODE -ne 0) { throw "dotnet publish 失败" }

$log = Join-Path $root "publish\selftest.log"
if (Test-Path $log) { Remove-Item $log -Force }

Write-Host "2/2 编译 Inno Setup 安装包..."
& $iscc "$root\installer.iss"
if ($LASTEXITCODE -ne 0) { throw "ISCC 编译失败" }

$setup = Resolve-Path "$root\..\installer\sender-setup-*.exe" | Sort-Object LastWriteTime -Descending | Select-Object -First 1
Write-Host "完成：$($setup.Path)" -ForegroundColor Green
