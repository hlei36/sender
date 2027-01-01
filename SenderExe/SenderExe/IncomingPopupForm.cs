namespace SenderExe;

/// <summary>右下角弹出的接收确认框；返回 null=拒绝，""=默认下载目录，其他=另存为目录。</summary>
public sealed class IncomingPopupForm : Form
{
    private readonly Label _title;
    private readonly Label _detail;
    private readonly Panel _actions;
    private readonly Panel _progressPanel;
    private readonly ProgressBar _bar;
    private readonly Label _progressText;
    private readonly string _senderName;
    private readonly int _fileCount;
    private readonly long _totalBytes;
    private readonly TaskCompletionSource<string?> _decision = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task<string?> Decision => _decision.Task;

    public IncomingPopupForm(string senderName, int fileCount, long totalBytes)
    {
        _senderName = string.IsNullOrWhiteSpace(senderName) ? "手机" : senderName;
        _fileCount = fileCount;
        _totalBytes = totalBytes;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        BackColor = Color.White;
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96F, 96F);
        Size = new Size(400, 226);
        Font = new Font("Microsoft YaHei UI", 9F);

        var area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
        Location = new Point(area.Right - Width - 18, area.Bottom - Height - 14);

        var accent = new Panel { Dock = DockStyle.Top, Height = 46, BackColor = Color.FromArgb(24, 118, 210), Padding = new Padding(14, 10, 14, 6) };
        _title = new Label
        {
            Text = "收到文件发送请求",
            ForeColor = Color.White,
            Font = new Font("Microsoft YaHei UI", 12F, FontStyle.Bold),
            Dock = DockStyle.Fill
        };
        accent.Controls.Add(_title);

        _detail = new Label
        {
            Text = $"「{senderName}」发送来 {fileCount} 个文件（{FormatBytes(totalBytes)}）",
            Dock = DockStyle.Top,
            Height = 52,
            Padding = new Padding(16, 14, 16, 4),
            ForeColor = Color.FromArgb(40, 48, 60),
            Font = new Font("Microsoft YaHei UI", 10.5F)
        };

        _actions = new Panel { Dock = DockStyle.Fill, Padding = new Padding(16, 6, 16, 10) };
        var btnAccept = MakeButton($"接受（{SenderConfig.DefaultSaveDirectory}）", Color.FromArgb(24, 118, 210), true);
        var btnSaveAs = MakeButton("另存为…", Color.FromArgb(238, 243, 250), false);
        var btnReject = MakeButton("拒绝", Color.FromArgb(245, 245, 245), false);
        btnAccept.Location = new Point(16, 8);
        btnSaveAs.Location = new Point(16, 46);
        btnReject.Location = new Point(16, 84);
        btnAccept.Click += (_, _) => Decide("");
        btnSaveAs.Click += BtnSaveAs_Click;
        btnReject.Click += (_, _) => Decide(null);
        _actions.Controls.AddRange(new Control[] { btnAccept, btnSaveAs, btnReject });

        _progressPanel = new Panel { Dock = DockStyle.Fill, Visible = false, Padding = new Padding(16, 20, 16, 10) };
        _progressText = new Label { Text = "正在接收…", Dock = DockStyle.Top, Height = 26, ForeColor = Color.FromArgb(60, 70, 85) };
        _bar = new ProgressBar { Dock = DockStyle.Top, Height = 14, Maximum = 1000, Minimum = 0, Style = ProgressBarStyle.Continuous };
        _progressPanel.Controls.Add(_bar);
        _progressPanel.Controls.Add(_progressText);

        Controls.Add(_actions);
        Controls.Add(_progressPanel);
        Controls.Add(_detail);
        Controls.Add(accent);
    }

    private static Button MakeButton(string text, Color back, bool primary)
    {
        return new Button
        {
            Text = text,
            Dock = DockStyle.None,
            Size = new Size(366, 32),
            FlatStyle = FlatStyle.Flat,
            BackColor = back,
            ForeColor = primary ? Color.White : Color.FromArgb(45, 55, 70),
            Font = new Font("Microsoft YaHei UI", 10F),
            Cursor = Cursors.Hand
        };
    }

    private void BtnSaveAs_Click(object? sender, EventArgs e)
    {
        using var dlg = new FolderBrowserDialog
        {
            Description = "选择接收文件的保存文件夹",
            UseDescriptionForTitle = true,
            ShowNewFolderButton = true
        };
        if (dlg.ShowDialog(this) == DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.SelectedPath))
            Decide(dlg.SelectedPath);
    }

    private void Decide(string? path)
    {
        _decision.TrySetResult(path);
    }

    private readonly List<Action> _pendingUi = new();
    private readonly object _pendingLock = new();

    private void RunOnUi(Action action)
    {
        if (IsDisposed || Disposing) return;
        lock (_pendingLock)
        {
            if (!IsHandleCreated)
            {
                _pendingUi.Add(action);
                return;
            }
        }
        try { BeginInvoke(action); } catch (InvalidOperationException) { }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        List<Action> batch;
        lock (_pendingLock)
        {
            if (_pendingUi.Count == 0) return;
            batch = _pendingUi.ToList();
            _pendingUi.Clear();
        }
        foreach (var a in batch) BeginInvoke(a);
    }

    public void SetDetail(string text)
    {
        RunOnUi(() => _detail.Text = text);
    }

    public void ShowReceiving()
    {
        RunOnUi(() =>
        {
            _title.Text = "正在接收文件";
            _detail.Text = $"来自「{_senderName}」 · {_fileCount} 个文件（{FormatBytes(_totalBytes)}）";
            _actions.Visible = false;
            _progressPanel.Visible = true;
            _progressPanel.BringToFront();
        });
    }

    public void UpdateProgress(double ratio)
    {
        RunOnUi(() =>
        {
            _bar.Value = (int)Math.Clamp(ratio * 1000, 0, 1000);
            _progressText.Text = $"正在接收… {Math.Clamp((int)(ratio * 100), 0, 100)}%";
        });
    }

    public void ShowFinished(string message, string saveDir)
    {
        RunOnUi(() =>
        {
            _title.Text = "接收完成";
            _detail.Text = message + Environment.NewLine + "保存位置：" + saveDir;
            _detail.Height = 70;
            _actions.Visible = false;
            _progressPanel.Visible = false;
            var btn = MakeButton("关闭", Color.FromArgb(24, 118, 210), true);
            btn.Location = new Point(16, 8);
            btn.Click += (_, _) => Close();
            _actions.Controls.Clear();
            _actions.Controls.Add(btn);
            _actions.Visible = true;
            var timer = new System.Windows.Forms.Timer { Interval = 3500 };
            timer.Tick += (_, _) => { timer.Stop(); timer.Dispose(); if (!IsDisposed) Close(); };
            timer.Start();
        });
    }

    public void ShowError(string message)
    {
        RunOnUi(() =>
        {
            _title.Text = "接收失败";
            _detail.Text = message;
            _actions.Visible = false;
            _progressPanel.Visible = false;
            var btn = MakeButton("关闭", Color.FromArgb(230, 80, 80), true);
            btn.Location = new Point(16, 8);
            btn.Click += (_, _) => Close();
            _actions.Controls.Clear();
            _actions.Controls.Add(btn);
            _actions.Visible = true;
            var timer = new System.Windows.Forms.Timer { Interval = 4000 };
            timer.Tick += (_, _) => { timer.Stop(); timer.Dispose(); if (!IsDisposed) Close(); };
            timer.Start();
        });
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return bytes + " B";
        if (bytes < 1024 * 1024) return (bytes / 1024.0).ToString("F1") + " KB";
        if (bytes < 1024L * 1024 * 1024) return (bytes / (1024.0 * 1024)).ToString("F1") + " MB";
        return (bytes / (1024.0 * 1024 * 1024)).ToString("F2") + " GB";
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        base.OnFormClosing(e);
        _decision.TrySetResult(null); // 关闭窗口视为拒绝
    }
}
