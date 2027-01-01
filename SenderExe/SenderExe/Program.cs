namespace SenderExe;

internal static class Program
{
    private const string MutexName = @"Local\SenderExe_SingleInstance";

    [STAThread]
    private static void Main(string[] args)
    {
        if (args.Contains("--check"))
        {
            RunSelfCheck().GetAwaiter().GetResult();
            return;
        }
        if (args.Contains("--selftest"))
        {
            SenderSelfTest.RunAsync().GetAwaiter().GetResult();
            return;
        }
        if (args.Contains("--selftest-tcp"))
        {
            RunTcpSelfTest().GetAwaiter().GetResult();
            return;
        }

        ApplicationConfiguration.Initialize();

        using var mutex = new Mutex(true, MutexName, out bool createdNew);
        if (!createdNew)
        {
            MainApplicationContext.ForwardToRunningInstance(args);
            return;
        }

        // 必须在构造 ApplicationContext 之前安装 WinForms 同步上下文，
        // 否则 _uiContext.Post 会把弹窗/设备选择器投递到线程池，造成窗口空白或假死。
        SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
        try
        {
            Application.Run(new MainApplicationContext(args));
        }
        catch (Exception ex)
        {
            AppLog.Info("启动失败: " + ex);
            try { MessageBox.Show("sender 启动失败：" + ex.Message, "sender", MessageBoxButtons.OK, MessageBoxIcon.Error); } catch { }
        }
    }

    /// <summary>硬件自检：验证 WinRT BLE GATT 服务与广播扫描在本机是否可用。</summary>
    private static async Task RunSelfCheck()
    {
        string log = Path.Combine(AppContext.BaseDirectory, "selftest.log");
        var lines = new List<string>
        {
            $"Time: {DateTime.Now}",
            $"OS: {Environment.OSVersion}",
            $"Machine: {Environment.MachineName}",
            $"EXE: {Environment.ProcessPath}"
        };
        try
        {
            var ble = new BleManager();
            await ble.StartAsync();
            await Task.Delay(3000);
            lines.Add("BLE GATT Server + Advertiser + Watcher: OK, AdvertisementStatus = " + ble.AdvertisementStatusText);
            await Task.Delay(1500);
            lines.Add($"Discovered Sender BLE peers in 1.5s: {ble.Peers.Count}");
            foreach (var p in ble.Peers)
                lines.Add($"  peer {p.Address:X12} name='{p.Name}' rssi={p.Rssi} connectable={p.Connectable}");
            ble.Stop();
        }
        catch (Exception ex)
        {
            lines.Add("BLE ERROR: " + ex);
        }
        File.WriteAllLines(log, lines);
        Console.WriteLine(string.Join(Environment.NewLine, lines));
    }

    /// <summary>本地回环端到端自测：同时验证 SendFiles/ReceiveFiles 与 ConnectAndReceive（PC 主动连接）两种模式。</summary>
    private static async Task RunTcpSelfTest()
    {
        string baseDir = Path.Combine(Path.GetTempPath(), "sender_selftest_" + Guid.NewGuid().ToString("N")[..8]);
        string srcDir = Path.Combine(baseDir, "src"), dstDir = Path.Combine(baseDir, "dst"), dstDir2 = Path.Combine(baseDir, "dst2");
        Directory.CreateDirectory(srcDir);
        var f1 = Path.Combine(srcDir, "测试中文文件名_1.bin");
        var f2 = Path.Combine(srcDir, "hello world.txt");
        await File.WriteAllBytesAsync(f1, Enumerable.Range(0, 200_000).Select(i => (byte)(i % 251)).ToArray());
        await File.WriteAllTextAsync(f2, "hello sender 中文内容\n");
        var files = new List<string> { f1, f2 };
        var report = new List<string>();
        try
        {
            int port = 17889;
            var listen = TransferManager.ReceiveFilesAsync(System.Net.IPAddress.Loopback, dstDir, 200_000 + 18, null, default, null, port);
            await Task.Delay(400);
            var send = TransferManager.SendFilesAsync(System.Net.IPAddress.Loopback, System.Net.IPAddress.Loopback, port, files);
            var rSend = await send;
            var rRecv = await listen;
            report.Add($"Listener mode: sendOk={rSend.Ok}, recvOk={rRecv.Ok}, recvCount={rRecv.Count}, bytesMatch={VerifyDir(srcDir, dstDir)}");

            // 模式2：模拟新版手机端作为服务端先 open，PC 作为 TCP 客户端连接并接收
            int port2 = 17890;
            var phoneSide = Task.Run(async () =>
            {
                var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, port2);
                listener.Start();
                using var client = await listener.AcceptTcpClientAsync();
                using var stream = client.GetStream();
                string? ready = await Protocol.ReadLineAsync(stream);
                bool isReady = ready != null && ready.Contains("\"ready\"");
                AppLog.Info("selftest phone got ready=" + isReady);
                var items = new List<FileInfo> { new(f1), new(f2) };
                // 模拟手机端：收到 ready 后先写 begin 再等 go 再发数据（与 TransferManager.SendStreamAsync 帧一致）
                await Protocol.WriteJsonAsync(stream, new { t = "begin", count = items.Count });
                string? go = await Protocol.ReadLineAsync(stream);
                foreach (var f in items)
                {
                    await Protocol.WriteJsonAsync(stream, new { t = "file", n = f.Name, s = f.Length });
                    var bytes = await File.ReadAllBytesAsync(f.FullName);
                    await stream.WriteAsync(bytes);
                    await stream.FlushAsync();
                }
                await Protocol.WriteJsonAsync(stream, new { t = "done" });
                string? ok = await Protocol.ReadLineAsync(stream);
                listener.Stop();
                return ok != null && ok.Contains("\"ok\"");
            });
            var pcRecv = await TransferManager.ConnectAndReceiveAsync(System.Net.IPAddress.Loopback, System.Net.IPAddress.Loopback, port2, dstDir2, 200_000, null, default);
            bool phoneOk = await phoneSide;
            report.Add($"PC-connect mode: pcRecvOk={pcRecv.Ok}, phoneOk={phoneOk}, bytesMatch={VerifyDir(srcDir, dstDir2)}");
        }
        catch (Exception ex)
        {
            report.Add("SELFTEST FAILED: " + ex);
        }
        string outPath = Path.Combine(AppContext.BaseDirectory, "selftest-tcp.log");
        await File.WriteAllLinesAsync(outPath, report);
        Console.WriteLine(string.Join(Environment.NewLine, report));
        try { Directory.Delete(baseDir, true); } catch { }
    }

    private static bool VerifyDir(string srcDir, string dstDir)
    {
        foreach (var f in Directory.GetFiles(srcDir))
        {
            string name = Path.GetFileName(f);
            string dst = Path.Combine(dstDir, name);
            if (!File.Exists(dst) || new FileInfo(dst).Length != new FileInfo(f).Length)
            {
                string info = $"mismatch src={name} ({new FileInfo(f).Length}) vs dst files=[" +
                    string.Join(",", Directory.Exists(dstDir) ? Directory.GetFiles(dstDir).Select(p => Path.GetFileName(p) + ":" + new FileInfo(p).Length) : new string[0]) + "]";
                AppLog.Info("VerifyDir " + info);
            }
        }
        foreach (var f in Directory.GetFiles(srcDir))
        {
            string dst = Path.Combine(dstDir, Path.GetFileName(f));
            if (!File.Exists(dst) || !File.ReadAllBytes(dst).AsSpan().SequenceEqual(File.ReadAllBytes(f))) return false;
        }
        return true;
    }
}
