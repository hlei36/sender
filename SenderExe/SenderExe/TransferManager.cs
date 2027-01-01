using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace SenderExe;

public sealed class TransferResult
{
    public bool Ok { get; init; }
    public int Count { get; init; }
    public string Message { get; init; } = "";
    public List<string> SavedFiles { get; init; } = new();
}

public static class TransferManager
{
    /// <summary>发送方：绑定 P2P 网卡 IP，连接接收方指定 TCP 端口并推送文件。</summary>
    public static async Task<TransferResult> SendFilesAsync(
        IPAddress localIp, IPAddress remoteIp, int remotePort, IReadOnlyList<string> filePaths,
        IProgress<double>? progress = null, CancellationToken ct = default, string sid = "")
    {
        using var client = await ConnectTcpAsync(localIp, remoteIp, remotePort, attempts: 6, perTrySeconds: 6, ct);
        using var stream = client.GetStream();
        return await SendStreamAsync(stream, filePaths, progress, ct, sid);
    }

    // 兼容旧调用签名
    public static Task<TransferResult> SendFilesAsync(
        IPAddress localIp, IPAddress remoteIp, IReadOnlyList<string> filePaths,
        IProgress<double>? progress = null, CancellationToken ct = default, string sid = "")
        => SendFilesAsync(localIp, remoteIp, Protocol.TcpPort, filePaths, progress, ct, sid);

    /// <summary>每次重试都创建全新的 TcpClient（旧实现复用同一实例，超时取消后底层 socket 被释放导致后续重试直接抛异常）。</summary>
    public static async Task<TcpClient> ConnectTcpAsync(
        IPAddress localIp, IPAddress remoteIp, int port, int attempts, int perTrySeconds, CancellationToken ct)
    {
        Exception? lastError = null;
        for (int attempt = 0; attempt < attempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var client = new TcpClient { NoDelay = true };
            try
            {
                try { client.Client.Bind(new IPEndPoint(localIp, 0)); }
                catch (SocketException bindEx)
                {
                    // P2P 网卡 IP 可能在重连瞬间变化，退回由系统按路由自动选择源地址
                    AppLog.Info($"TCP 绑定 {localIp} 失败({bindEx.SocketErrorCode})，改由系统自动选源地址");
                }
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(perTrySeconds));
                await client.ConnectAsync(remoteIp, port, timeoutCts.Token);
                AppLog.Info($"TCP 已连接 {localIp} -> {remoteIp}:{port} (attempt {attempt + 1})");
                return client;
            }
            catch (Exception ex) when (ex is SocketException || ex is OperationCanceledException || ex is InvalidOperationException)
            {
                client.Dispose();
                lastError = ex;
                AppLog.Info($"TCP 连接尝试 {attempt + 1}/{attempts} 失败 ({remoteIp}:{port}): {ex.Message}");
                if (ct.IsCancellationRequested) ct.ThrowIfCancellationRequested();
                if (attempt < attempts - 1) await Task.Delay(700, ct);
            }
        }
        throw new IOException("无法连接对方 TCP 端口 " + remoteIp + ":" + port + "：" + DescribeNetException(lastError));
    }

    /// <summary>在已连接的流上执行文件发送协议（与手机端完全一致的 begin/go/file/done/ok 帧）。</summary>
    public static async Task<TransferResult> SendStreamAsync(
        Stream stream, IReadOnlyList<string> filePaths, IProgress<double>? progress, CancellationToken ct, string sid = "")
    {
        using var idle = new IdleGuard(ct, 60);
        var t = idle.Token;
        try
        {
            var items = filePaths.Select(p => new FileInfo(p)).Where(f => f.Exists).ToList();
            if (items.Count == 0) throw new FileNotFoundException("没有可发送的文件");
            long total = items.Sum(f => f.Length);
            bool dfile = !string.IsNullOrWhiteSpace(sid);
            byte[]? key = dfile ? DFileV2.DeriveKey(sid) : null;

            await Protocol.WriteJsonAsync(stream, dfile
                ? new { t = "begin", count = items.Count, proto = DFileV2.ProtoName }
                : new { t = "begin", count = items.Count }, t);
            idle.Bump();
            string? go = await Protocol.ReadLineAsync(stream, t);
            idle.Bump();
            if (go == null) throw new IOException("连接提前关闭，对方未确认开始传输");
            if (!go.Contains("\"go\"")) throw new IOException("接收方未确认开始传输");

            long sent = 0;
            var buffer = new byte[dfile ? DFileV2.ContentChunk : 64 * 1024];
            ushort fileId = 0;
            var writer = new FrameBatchWriter(stream);
            // 会话级复用加密器：整次传输只做一次密钥导入，帧密文写入复用缓冲，避免每帧分配
            using var encoder = dfile ? new DFileV2.FrameWriter(key!) : null;
            foreach (var file in items)
            {
                t.ThrowIfCancellationRequested();
                fileId++;
                using var fs = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                // 以实际打开后的文件长度作为声明大小，避免 FileInfo 缓存长度与真实内容不一致导致接收端帧错位
                long declaredSize = fs.Length;
                await Protocol.WriteJsonAsync(stream, new { t = "file", n = file.Name, s = declaredSize }, t);
                idle.Bump();
                uint seq = 0;
                int read;
                while ((read = await fs.ReadAsync(buffer, t)) > 0)
                {
                    if (dfile)
                    {
                        int len = encoder!.WriteDataFrame(fileId, seq++, fileId, buffer.AsSpan(0, read));
                        await writer.WriteAsync(encoder.Buffer, len, t);
                    }
                    else
                    {
                        await stream.WriteAsync(buffer.AsMemory(0, read), t);
                    }
                    idle.Bump();
                    sent += read;
                    progress?.Report(total > 0 ? Math.Min(0.999, (double)sent / total) : 0.999);
                }
                if (dfile)
                {
                    int doneLen = encoder!.WriteDoneFrame(fileId);
                    await writer.WriteAsync(encoder.Buffer, doneLen, t);
                }
                await writer.FlushAsync(t);
                idle.Bump();
                AppLog.Info($"发送完成文件 {fileId}/{items.Count} {file.Name} ({declaredSize} 字节) 累计={sent}");
            }
            await Protocol.WriteJsonAsync(stream, new { t = "done" }, t);
            idle.Bump();
            string? ok = await Protocol.ReadLineAsync(stream, t);
            idle.Bump();
            if (ok == null) throw new IOException("等待对方完成确认时连接关闭");
            bool okFlag = ok.Contains("\"ok\"") && !ok.Contains("\"ok\":false");
            return new TransferResult
            {
                Ok = okFlag,
                Count = items.Count,
                Message = okFlag ? "已发送 " + items.Count + " 个文件" : "对方未确认全部接收完成"
            };
        }
        catch (OperationCanceledException) when (idle.TimedOut && !ct.IsCancellationRequested)
        {
            throw new IOException("传输中断：Wi‑Fi Direct 链路长时间无响应，已自动取消");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is IOException || ex is SocketException)
        {
            AppLog.Info("SendStreamAsync error: " + ex);
            throw new IOException(DescribeNetException(ex), ex);
        }
    }

    /// <summary>接收方：在 P2P 网卡 IP 上监听端口并保存文件（兼容旧版手机端主动连接电脑）。</summary>
    public static async Task<TransferResult> ReceiveFilesAsync(
        IPAddress localIp, string saveDir, long expectedBytes = 0,
        IProgress<double>? progress = null, CancellationToken ct = default,
        Action? onListening = null, int port = Protocol.TcpPort, string sid = "")
    {
        Directory.CreateDirectory(saveDir);
        var listener = new TcpListener(new IPEndPoint(localIp, port));
        listener.Start();
        onListening?.Invoke();
        AppLog.Info($"TCP 开始监听 {localIp}:{port}");
        try
        {
            using var acceptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            acceptCts.CancelAfter(TimeSpan.FromSeconds(90));
            using var client = await listener.AcceptTcpClientAsync(acceptCts.Token);
            AppLog.Info("TCP 对端已接入: " + client.Client.RemoteEndPoint);
            client.NoDelay = true;
            using var stream = client.GetStream();
            return await ReceiveStreamAsync(stream, saveDir, expectedBytes, progress, ct, sid);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("等待对方连接 TCP 超时");
        }
        finally
        {
            try { listener.Stop(); } catch { }
        }
    }

    /// <summary>新版模式：电脑主动连接手机端已开放的 TCP 端口接收文件（避免电脑端防火墙拦截入站连接）。</summary>
    public static async Task<TransferResult> ConnectAndReceiveAsync(
        IPAddress localIp, IPAddress remoteIp, int remotePort, string saveDir, long expectedBytes,
        IProgress<double>? progress, CancellationToken ct, string sid = "")
    {
        Directory.CreateDirectory(saveDir);
        using var client = await ConnectTcpAsync(localIp, remoteIp, remotePort, attempts: 12, perTrySeconds: 4, ct);
        using var stream = client.GetStream();
        // 先发送 ready 告知手机端电脑已就绪，随后手机端按 begin/go 标准帧发送文件
        await Protocol.WriteJsonAsync(stream, new { t = "ready", dir = "p2c" }, ct);
        return await ReceiveStreamAsync(stream, saveDir, expectedBytes, progress, ct, sid);
    }

    /// <summary>在已连接的流上执行文件接收协议（读取 begin -> 回 go -> 收文件 -> 回 ok）。</summary>
    public static async Task<TransferResult> ReceiveStreamAsync(
        Stream stream, string saveDir, long expectedBytes, IProgress<double>? progress, CancellationToken ct, string sid = "")
    {
        using var idle = new IdleGuard(ct, 60);
        var t = idle.Token;
        // 读方向加 64 KB 缓冲：JSON 控制行与 DFile 帧头/载荷都从缓冲读取，显著减少 socket 读次数。
        // 这里故意不 Dispose（BufferedStream.Dispose 会关闭底层流），调用方在接收结束后还要在同一流上写 result。
        var input = new BufferedStream(stream, 64 * 1024);
        try
        {
            Directory.CreateDirectory(saveDir);
            string? beginLine = await Protocol.ReadLineAsync(input, t);
            idle.Bump();
            if (beginLine == null) throw new IOException("连接已断开，未收到开始帧");
            using var beginDoc = JsonDocument.Parse(beginLine);
            int count = Protocol.GetInt(beginDoc.RootElement, "count");
            if (count < 0 || count > 100000) throw new IOException("文件数量异常: " + count);
            bool dfile = Protocol.GetString(beginDoc.RootElement, "proto") == DFileV2.ProtoName
                         && !string.IsNullOrWhiteSpace(sid);
            byte[]? key = dfile ? DFileV2.DeriveKey(sid) : null;
            await Protocol.WriteJsonAsync(stream, new { t = "go" }, t);
            idle.Bump();

            long received = 0;
            var saved = new List<string>();
            var buffer = new byte[dfile ? DFileV2.ContentChunk : 64 * 1024];
            // 会话级复用解密器：整次传输只做一次密钥导入，密文解密写入复用缓冲，避免每帧分配
            using var reader = dfile ? new DFileV2.FrameReader(key!) : null;
            for (int i = 0; i < count; i++)
            {
                t.ThrowIfCancellationRequested();
                string? headerLine = await Protocol.ReadLineAsync(input, t)
                    ?? throw new IOException("接收文件头时连接断开");
                idle.Bump();
                using var header = JsonDocument.Parse(headerLine);
                if (Protocol.GetString(header.RootElement, "t") != "file")
                    throw new IOException("协议错误：期望 file 帧");
                string name = SanitizeFileName(Protocol.GetString(header.RootElement, "n", "file"));
                long size = Protocol.GetLong(header.RootElement, "s", 0);
                if (size < 0 || size > 50L * 1024 * 1024 * 1024)
                    throw new IOException("文件大小异常: " + name);

                string path = MakeUniquePath(saveDir, name);
                try
                {
                    using var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
                    long left = size;
                    if (dfile)
                    {
                        uint expectedSeq = 0;
                        ushort fileId = (ushort)(i + 1);
                        while (left > 0)
                        {
                            if (!await reader!.ReadFrameAsync(input, t))
                                throw new IOException("DFile 数据帧提前结束");
                            idle.Bump();
                            if (reader.Header.Kind != DFileV2.KindData)
                                throw new IOException("协议错误：期望 DFile DATA 帧");
                            int n = reader.DecryptData(fileId, expectedSeq);
                            expectedSeq++;
                            if (n > left) throw new IOException("DFile 数据超出声明文件大小");
                            await fs.WriteAsync(reader.Content, t);
                            left -= n;
                            received += n;
                            if (expectedBytes > 0) progress?.Report(Math.Min(0.999, (double)received / expectedBytes));
                        }
                        if (!await reader!.ReadFrameAsync(input, t))
                            throw new IOException("DFile DONE 帧缺失");
                        idle.Bump();
                        if (reader.Header.Kind != DFileV2.KindDoneAck)
                            throw new IOException("协议错误：期望 DFile DONE 帧");
                    }
                    else
                    {
                        while (left > 0)
                        {
                            int toRead = (int)Math.Min(buffer.Length, left);
                            await Protocol.ReadExactlyAsync(input, buffer, toRead, t);
                            idle.Bump();
                            await fs.WriteAsync(buffer.AsMemory(0, toRead), t);
                            left -= toRead;
                            received += toRead;
                            if (expectedBytes > 0) progress?.Report(Math.Min(0.999, (double)received / expectedBytes));
                        }
                    }
                    await fs.FlushAsync(t);
                    idle.Bump();
                }
                catch (Exception ioEx)
                {
                    // 当前文件未完整接收（含空文件与半截文件）：一律删除，避免目录里留下 0 字节或损坏文件
                    try { if (File.Exists(path)) File.Delete(path); } catch { }
                    if (ioEx is IOException or SocketException or UnauthorizedAccessException)
                        throw new IOException($"保存文件「{name}」失败：{ioEx.Message}", ioEx);
                    throw;
                }
                saved.Add(path);
                AppLog.Info($"接收完成文件 {saved.Count}/{count} {name} ({size} 字节) 累计={received}");
            }

            string? doneLine = await Protocol.ReadLineAsync(input, t)
                ?? throw new IOException("等待传输结束帧时断开");
            idle.Bump();
            using var doneDoc = JsonDocument.Parse(doneLine);
            if (Protocol.GetString(doneDoc.RootElement, "t") != "done")
                throw new IOException("协议错误：期望 done 帧");
            await Protocol.WriteJsonAsync(stream, new { t = "ok" }, t);
            await stream.FlushAsync(t);
            progress?.Report(1.0);
            return new TransferResult { Ok = true, Count = saved.Count, SavedFiles = saved, Message = "已接收 " + saved.Count + " 个文件" };
        }
        catch (OperationCanceledException) when (idle.TimedOut && !ct.IsCancellationRequested)
        {
            throw new IOException("接收中断：Wi‑Fi Direct 链路长时间无响应，已自动取消并清理未完成文件");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is IOException || ex is SocketException)
        {
            AppLog.Info("ReceiveStreamAsync error: " + ex);
            // 已是中文包装的错误不再重复包装
            if (ex.InnerException == null && ex.Message.StartsWith("无法连接")) throw;
            if (ex is SocketException || ex.Message.StartsWith("Unable to") || ex.Message.Contains("强迫关闭") || ex.Message.Contains("Established") || ex.Message.Contains("existing connection"))
                throw new IOException(DescribeNetException(ex), ex);
            throw;
        }
    }

    /// <summary>空闲看门狗：连续 60 秒没有任何读写进展就取消传输，防止 Wi‑Fi Direct 链路停滞导致双端永久挂起，同时给低速接收端留出缓冲消费与落盘时间。</summary>
    private sealed class IdleGuard : IDisposable
    {
        private readonly CancellationTokenSource _idle = new();
        private readonly CancellationTokenSource _linked;
        private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
        private long _lastBumpMs = -10000;
        public bool TimedOut => _idle.IsCancellationRequested;
        public CancellationToken Token => _linked.Token;

        public IdleGuard(CancellationToken outer, int seconds)
        {
            _linked = CancellationTokenSource.CreateLinkedTokenSource(outer, _idle.Token);
            Bump(seconds);
        }

        public void Bump(int seconds = 60)
        {
            if (_idle.IsCancellationRequested) return;
            long now = _clock.ElapsedMilliseconds;
            if (now - _lastBumpMs < 2000) return; // 高频数据帧只需每 2 秒续期一次，避免每帧重建计时器
            _lastBumpMs = now;
            try { _idle.CancelAfter(TimeSpan.FromSeconds(seconds)); } catch { }
        }

        public void Dispose()
        {
            try { _linked.Dispose(); _idle.Dispose(); } catch { }
        }
    }

    /// <summary>将多个 DFile 帧打包成一次 socket 写入（帧格式不变），大幅减少 Wi‑Fi Direct 小包与系统调用数量。</summary>
    private sealed class FrameBatchWriter
    {
        private const int BatchLimit = 16 * 1024;
        private readonly Stream _stream;
        private readonly MemoryStream _buffer = new(BatchLimit);

        public FrameBatchWriter(Stream stream) => _stream = stream;

        public async Task WriteAsync(byte[] frame, int length, CancellationToken ct)
        {
            if (_buffer.Length + length > BatchLimit)
                await FlushAsync(ct);
            _buffer.Write(frame, 0, length);
        }

        public async Task FlushAsync(CancellationToken ct)
        {
            if (_buffer.Length == 0) return;
            await _stream.WriteAsync(_buffer.GetBuffer().AsMemory(0, (int)_buffer.Length), ct);
            _buffer.SetLength(0);
            await _stream.FlushAsync(ct);
        }
    }

    /// <summary>把英文传输层异常和原始 Winsock 报错转换成清晰的中文原因。</summary>
    public static string DescribeNetException(Exception? ex)
    {
        if (ex == null) return "未知网络错误";
        for (Exception? cur = ex; cur != null; cur = cur.InnerException)
        {
            if (cur is SocketException se)
            {
                return se.SocketErrorCode switch
                {
                    SocketError.ConnectionReset => "对方强制断开了连接（手机端可能提前结束接收或 Wi-Fi Direct 组被关闭）",
                    SocketError.ConnectionAborted => "连接被中止（对方关闭连接）",
                    SocketError.TimedOut => "网络读写超时",
                    SocketError.ConnectionRefused => "对方端口拒绝连接（服务尚未就绪或已关闭）",
                    SocketError.HostUnreachable or SocketError.NetworkUnreachable => "无法到达对方网络地址",
                    _ => "网络套接字错误(" + (int)se.SocketErrorCode + ")：" + se.Message
                };
            }
            if (cur is TimeoutException) return cur.Message;
        }
        string m = ex.Message;
        if (m.Contains("远程主机强迫关闭") || m.Contains("forcibly closed"))
            return "对方强制断开了连接（手机端可能提前结束接收或 Wi-Fi Direct 组被关闭）";
        return m;
    }

    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    internal static string SanitizeFileName(string name)
    {
        name = Path.GetFileName(name.Replace('\\', '/'));
        foreach (char c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        // Windows 不允许文件名以空格或点结尾，且 CON/NUL/COM1 等保留名无法创建文件
        name = name.TrimEnd(' ', '.');
        if (string.IsNullOrWhiteSpace(name) || name is "." or "..") return "file";
        string stem = Path.GetFileNameWithoutExtension(name);
        if (ReservedDeviceNames.Contains(stem)) name = "_" + name;
        return name;
    }

    private static string MakeUniquePath(string dir, string name)
    {
        string path = Path.Combine(dir, name);
        if (!File.Exists(path)) return path;
        string stem = Path.GetFileNameWithoutExtension(name);
        string ext = Path.GetExtension(name);
        for (int i = 1; ; i++)
        {
            path = Path.Combine(dir, $"{stem} ({i}){ext}");
            if (!File.Exists(path)) return path;
        }
    }
}
