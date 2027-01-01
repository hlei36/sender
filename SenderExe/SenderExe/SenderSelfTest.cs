using System.Net;
using System.Net.Sockets;
using System.Text;

namespace SenderExe;

/// <summary>sender v2 离线自检：验证 DFile 加解密、错误 sid 拒绝与回环完整文件传输。</summary>
internal static class SenderSelfTest
{
    public static async Task RunAsync()
    {
        Console.WriteLine("sender v2 离线自检");
        int pass = 0, fail = 0;
        void Check(bool ok, string name)
        {
            Console.WriteLine($"  [{(ok ? "OK" : "FAIL")}] {name}");
            if (ok) pass++; else fail++;
        }

        string sid = "A1B2C3D4";
        var key = DFileV2.DeriveKey(sid);
        var wrongKey = DFileV2.DeriveKey("WRONG-SID");
        Check(key.Length == 16, "sid 派生 16 字节 AES 密钥");
        Check(!key.SequenceEqual(wrongKey), "不同 sid 派生不同密钥");

        var content = Encoding.UTF8.GetBytes("sender v2 中文内容，DFile AES-128-GCM 加密测试！");
        var frame = DFileV2.BuildDataFrame(1, 0, 1, content, key);
        Check(DFileV2.Header.TryRead(frame, out var h) && h.Kind == DFileV2.KindData && h.Size == frame.Length - 8,
            "DFile DATA 帧头格式");
        var (fid, seq, plain) = DFileV2.ParseDataFrame(frame.AsSpan(8), key);
        Check(fid == 1 && seq == 0 && plain.SequenceEqual(content), "DFile DATA 加解密往返");
        bool rejected = false;
        try { DFileV2.ParseDataFrame(frame.AsSpan(8), wrongKey); }
        catch (System.Security.Cryptography.CryptographicException) { rejected = true; }
        catch (FormatException) { rejected = true; }
        Check(rejected, "错误 sid 的密文被 AEAD 拒绝");

        string baseDir = Path.Combine(Path.GetTempPath(), "sender_v2_selftest_" + Guid.NewGuid().ToString("N")[..8]);
        string srcDir = Path.Combine(baseDir, "src"), dstDir = Path.Combine(baseDir, "dst"), dstV1 = Path.Combine(baseDir, "dst_v1");
        Directory.CreateDirectory(srcDir);
        try
        {
            var f1 = Path.Combine(srcDir, "测试中文文件名_1.bin");
            var f2 = Path.Combine(srcDir, "hello sender.txt");
            await File.WriteAllBytesAsync(f1, Enumerable.Range(0, 250_000).Select(i => (byte)(i % 251)).ToArray());
            await File.WriteAllTextAsync(f2, "sender v2 加密回环\n");
            var files = new[] { f1, f2 };

            // v2 加密回环
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var recvTask = Task.Run(async () =>
            {
                using var client = await listener.AcceptTcpClientAsync();
                using var stream = client.GetStream();
                return await TransferManager.ReceiveStreamAsync(stream, dstDir, 0, null, default, sid);
            });
            using (var client = new TcpClient())
            {
                await client.ConnectAsync(IPAddress.Loopback, port);
                using var stream = client.GetStream();
                var sendResult = await TransferManager.SendStreamAsync(stream, files, null, default, sid);
                Check(sendResult.Ok, "v2 发送端完成");
            }
            var recvResult = await recvTask;
            listener.Stop();
            Check(recvResult.Ok && recvResult.Count == 2, "v2 接收端完成（2 个文件）");
            Check(files.All(f => File.ReadAllBytes(f).SequenceEqual(File.ReadAllBytes(Path.Combine(dstDir, Path.GetFileName(f))))),
                "v2 加密传输逐字节一致");

            // v1 明文回退
            var listener2 = new TcpListener(IPAddress.Loopback, 0);
            listener2.Start();
            int port2 = ((IPEndPoint)listener2.LocalEndpoint).Port;
            var recvTask2 = Task.Run(async () =>
            {
                using var client = await listener2.AcceptTcpClientAsync();
                using var stream = client.GetStream();
                return await TransferManager.ReceiveStreamAsync(stream, dstV1, 0, null, default, "");
            });
            using (var client = new TcpClient())
            {
                await client.ConnectAsync(IPAddress.Loopback, port2);
                using var stream = client.GetStream();
                await TransferManager.SendStreamAsync(stream, files, null, default, "");
            }
            var recv2 = await recvTask2;
            listener2.Stop();
            Check(recv2.Ok && files.All(f => File.ReadAllBytes(f).SequenceEqual(File.ReadAllBytes(Path.Combine(dstV1, Path.GetFileName(f))))),
                "v1 明文回退兼容");

            // 13 个文件批量传输回归：验证多文件帧序号、批量写入与无空文件残留
            string dst13 = Path.Combine(baseDir, "dst_13");
            var many = new List<string>();
            for (int i = 0; i < 13; i++)
            {
                string p = Path.Combine(srcDir, $"photo_{i:D2}.jpg");
                await File.WriteAllBytesAsync(p, Enumerable.Range(0, 200_000 + i * 371).Select(j => (byte)(j % 241 + i)).ToArray());
                many.Add(p);
            }
            var listener3 = new TcpListener(IPAddress.Loopback, 0);
            listener3.Start();
            int port3 = ((IPEndPoint)listener3.LocalEndpoint).Port;
            var recvTask3 = Task.Run(async () =>
            {
                using var client = await listener3.AcceptTcpClientAsync();
                using var stream = client.GetStream();
                return await TransferManager.ReceiveStreamAsync(stream, dst13, 0, null, default, sid);
            });
            using (var client = new TcpClient())
            {
                await client.ConnectAsync(IPAddress.Loopback, port3);
                using var stream = client.GetStream();
                await TransferManager.SendStreamAsync(stream, many, null, default, sid);
            }
            var recv3 = await recvTask3;
            listener3.Stop();
            Check(recv3.Ok && recv3.Count == 13 &&
                many.All(f => File.ReadAllBytes(f).SequenceEqual(File.ReadAllBytes(Path.Combine(dst13, Path.GetFileName(f))))),
                "13 个文件批量加密传输逐字节一致（无空文件）");

            Directory.CreateDirectory(SenderConfig.DefaultSaveDirectory);
            Check(Directory.Exists(SenderConfig.DefaultSaveDirectory), $"默认接收目录 {SenderConfig.DefaultSaveDirectory} 可用");

            // 文件名净化：Windows 保留设备名、结尾空格/点、路径穿越
            Check(TransferManager.SanitizeFileName("CON.txt") == "_CON.txt"
                  && TransferManager.SanitizeFileName("nul") == "_nul"
                  && TransferManager.SanitizeFileName("a. ") == "a"
                  && TransferManager.SanitizeFileName("..\\evil.txt") == "evil.txt"
                  && TransferManager.SanitizeFileName("...") == "file",
                "非法/保留文件名净化");
        }
        finally
        {
            try { Directory.Delete(baseDir, true); } catch { }
        }

        Console.WriteLine("====================");
        Console.WriteLine(fail == 0 ? $"全部 {pass} 项自检通过" : $"自检失败 {fail}/{pass + fail}");
        if (fail != 0) Environment.ExitCode = 1;
    }
}
