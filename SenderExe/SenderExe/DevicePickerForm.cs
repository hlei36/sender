using System.Drawing.Drawing2D;
using SenderExe;

namespace SenderExe;

public sealed class DevicePickerForm : Form
{
    private readonly FlowLayoutPanel _panel;
    private readonly Label _status;
    private readonly Func<BlePeer, Task> _onPick;
    private readonly Dictionary<string, DeviceTile> _tiles = new();
    private int _fileCount;
    private string _activePeerIdentity = "";
    private bool _sessionActive;

    public DevicePickerForm(int fileCount, Func<BlePeer, Task> onPick)
    {
        _fileCount = fileCount;
        _onPick = onPick;
        Text = "sender · 选择手机";
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96F, 96F);
        Size = new Size(560, 440);
        MinimumSize = new Size(440, 340);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.White;
        Font = new Font("Microsoft YaHei UI", 9F);

        var header = new Panel { Dock = DockStyle.Top, Height = 64, BackColor = Color.FromArgb(24, 118, 210), Padding = new Padding(16, 10, 16, 8) };
        var title = new Label
        {
            Text = "选择要发送的手机",
            ForeColor = Color.White,
            Font = new Font("Microsoft YaHei UI", 13F, FontStyle.Bold),
            Dock = DockStyle.Top,
            AutoSize = false,
            Height = 26
        };
        var hint = new Label
        {
            Text = "点击手机图标：有预选文件直接发送，无预选文件则先选择文件（可多选）",
            ForeColor = Color.FromArgb(225, 240, 255),
            Dock = DockStyle.Top,
            AutoSize = false,
            Height = 20
        };
        header.Controls.Add(hint);
        header.Controls.Add(title);

        _panel = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = true,
            AutoScroll = true,
            Padding = new Padding(14, 16, 14, 10)
        };
        _status = new Label
        {
            Dock = DockStyle.Bottom,
            Height = 34,
            Padding = new Padding(14, 8, 14, 4),
            ForeColor = Color.Gray,
            Text = "正在通过蓝牙搜索附近手机…"
        };

        var footer = new Panel { Dock = DockStyle.Bottom, Height = 46, Padding = new Padding(12, 8, 12, 6) };
        var btnPickFiles = new Button
        {
            Text = "选择文件…",
            FlatStyle = FlatStyle.Flat,
            Width = 100,
            Height = 28,
            Location = new Point(12, 7),
            BackColor = Color.FromArgb(232, 242, 253),
            ForeColor = Color.FromArgb(24, 118, 210)
        };
        btnPickFiles.FlatAppearance.BorderColor = Color.FromArgb(160, 200, 240);
        btnPickFiles.Click += async (_, _) => await PickFilesOnlyAsync();

        var btnClose = new Button
        {
            Text = "关闭",
            DialogResult = DialogResult.Cancel,
            FlatStyle = FlatStyle.Flat,
            Width = 86,
            Height = 28,
            Location = new Point(440, 7)
        };
        btnClose.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        btnClose.FlatAppearance.BorderColor = Color.LightGray;
        btnClose.Click += (_, _) => Close();
        footer.Controls.Add(btnPickFiles);
        footer.Controls.Add(btnClose);

        Controls.Add(_panel);
        Controls.Add(footer);
        Controls.Add(_status);
        Controls.Add(header);

        var empty = new Label
        {
            Name = "lblEmpty",
            Text = "等待发现附近设备…\r\n请确认手机端 sender 已打开且蓝牙已开启",
            ForeColor = Color.Gray,
            AutoSize = true,
            Margin = new Padding(20, 40, 0, 0)
        };
        _panel.Controls.Add(empty);
    }

    public Func<Task>? OnPickFilesRequested;

    private async Task PickFilesOnlyAsync()
    {
        if (_sessionActive) { SetStatus("当前正在发送中，请稍候"); return; }
        if (OnPickFilesRequested != null) await OnPickFilesRequested();
    }

    internal static OpenFileDialog CreateFileDialog() => new()
    {
        Title = "选择要发送的文件（可多选）",
        Multiselect = true,
        CheckFileExists = true,
        Filter = "所有文件 (*.*)|*.*"
    };

    public void SetFileCount(int count)
    {
        RunOnUi(() => _fileCount = count);
    }

    private readonly List<Action> _pendingUi = new();
    private readonly object _pendingLock = new();

    /// <summary>
    /// 线程安全的 UI 刷新：所有更新排入队列，由 UI 线程的 PumpUi() 统一执行。
    /// 不依赖 BeginInvoke（本环境下 WinForms BeginInvoke 消息偶发不被分发，导致窗口空白/假死）。
    /// </summary>
    private void RunOnUi(Action action)
    {
        if (IsDisposed || Disposing) return;
        lock (_pendingLock) _pendingUi.Add(action);
        if (!InvokeRequired) PumpUi();
    }

    /// <summary>由 UI 线程定时（及打开窗口时）调用，执行排队的 UI 更新。</summary>
    public void PumpUi()
    {
        if (IsDisposed || Disposing || InvokeRequired) return;
        List<Action> batch;
        lock (_pendingLock)
        {
            if (_pendingUi.Count == 0) return;
            batch = _pendingUi.ToList();
            _pendingUi.Clear();
        }
        foreach (var a in batch)
        {
            try { a(); }
            catch (Exception ex) { AppLog.Info("DevicePickerForm UI 更新异常: " + ex.Message); }
        }
    }

    public void SetPeers(IEnumerable<BlePeer> peers)
    {
        var snapshot = peers.ToList();
        RunOnUi(() =>
        {
            var list = snapshot.Where(p => !string.IsNullOrWhiteSpace(p.Name)).ToList();
            var empty = _panel.Controls.Find("lblEmpty", false).FirstOrDefault();
            if (list.Count == 0)
            {
                foreach (var kv in _tiles.ToList())
                {
                    if (kv.Key != _activePeerIdentity)
                    {
                        _panel.Controls.Remove(kv.Value);
                        kv.Value.Dispose();
                        _tiles.Remove(kv.Key);
                    }
                }
                if (empty != null && !empty.Visible) empty.Visible = true;
                if (!_sessionActive) _status.Text = "暂未发现手机，请确认手机端 sender 已打开且蓝牙已开启";
                return;
            }

            if (empty != null) empty.Visible = false;

            // 移除已离线且非发送中的图标
            var alive = new HashSet<string>(list.Select(p => p.Identity));
            foreach (var kv in _tiles.ToList())
            {
                if (!alive.Contains(kv.Key) && kv.Key != _activePeerIdentity)
                {
                    _panel.Controls.Remove(kv.Value);
                    kv.Value.Dispose();
                    _tiles.Remove(kv.Key);
                }
            }

            // 原位更新已有图标（含 BLE 随机 MAC 轮换后的新地址），避免重复瓦片或闪烁
            foreach (var peer in list)
            {
                if (_tiles.TryGetValue(peer.Identity, out var tile))
                {
                    tile.SetPeer(peer);
                }
                else
                {
                    var created = new DeviceTile(peer, OnTileClicked);
                    _tiles[peer.Identity] = created;
                    _panel.Controls.Add(created);
                }
            }

            // 按信号强度排序（仅在无活动发送时重排控件顺序）
            if (!_sessionActive)
            {
                var ordered = list.OrderByDescending(p => p.Rssi).ToList();
                for (int i = 0; i < ordered.Count; i++)
                {
                    if (_tiles.TryGetValue(ordered[i].Identity, out var t))
                        _panel.Controls.SetChildIndex(t, i);
                }
                if (!_status.IsHandleCreated || _status.Text.StartsWith("发现") || _status.Text.StartsWith("暂未发现") || _status.Text.Contains("搜索"))
                    _status.Text = $"发现 {list.Count} 台可用手机，点击图标即可选择文件并发送";
            }
        });
    }

    private void OnTileClicked(BlePeer peer)
    {
        if (_sessionActive)
        {
            SetStatus("当前正在发送中，请等待本次任务完成");
            return;
        }
        _ = _onPick(peer);
    }

    public void SetStatus(string text)
    {
        RunOnUi(() => _status.Text = text);
    }

    /// <summary>开始某台手机的发送状态（外圈出现旋转进度环）。</summary>
    public void BeginSendRing(string peerIdentity)
    {
        RunOnUi(() =>
        {
            _sessionActive = true;
            _activePeerIdentity = peerIdentity;
            foreach (var kv in _tiles)
                kv.Value.SetProgressState(kv.Key == peerIdentity, false, 0);
        });
    }

    /// <summary>更新环形进度：ratio &lt; 0 表示转圈动画（不确定进度），0~1 表示实际百分比。</summary>
    public void UpdateSendRing(string peerIdentity, double ratio, string? statusText = null)
    {
        RunOnUi(() =>
        {
            if (_tiles.TryGetValue(peerIdentity, out var tile))
            {
                bool indeterminate = ratio < 0;
                tile.SetProgressState(true, indeterminate, indeterminate ? 0 : Math.Clamp(ratio, 0, 1));
            }
            if (statusText != null) _status.Text = statusText;
        });
    }

    /// <summary>发送结束（成功/失败/拒绝/取消）：所有图标恢复初始蓝色圆形状态并清空预选任务。</summary>
    public void ResetSendRing()
    {
        RunOnUi(() =>
        {
            _sessionActive = false;
            _activePeerIdentity = "";
            _fileCount = 0;
            foreach (var kv in _tiles)
                kv.Value.SetProgressState(false, false, 0);
        });
    }

    /// <summary>任务完成后恢复初始提示文案。</summary>
    public void ResetIdleStatus()
    {
        RunOnUi(() =>
        {
            _status.Text = _tiles.Count > 0
                ? $"发现 {_tiles.Count} 台可用手机，点击图标即可选择文件并发送"
                : "点击手机图标即可选择文件（可多选）并发送";
        });
    }

    private sealed class DeviceTile : Panel
    {
        private readonly Label _label;
        private readonly Label _idLabel;
        private readonly CirclePhoneIcon _circle;
        private readonly System.Windows.Forms.Timer _animTimer;
        private BlePeer _peer;

        public DeviceTile(BlePeer peer, Action<BlePeer> onClick)
        {
            _peer = peer;
            Size = new Size(126, 146);
            Margin = new Padding(6, 4, 6, 4);
            Cursor = Cursors.Hand;
            BackColor = Color.White;

            _circle = new CirclePhoneIcon
            {
                Size = new Size(92, 92),
                Location = new Point(17, 4)
            };
            _label = new Label
            {
                Text = peer.Name,
                Location = new Point(4, 98),
                Size = new Size(118, 20),
                TextAlign = ContentAlignment.TopCenter,
                ForeColor = Color.FromArgb(40, 48, 60),
                Font = new Font("Microsoft YaHei UI", 9F),
                AutoEllipsis = true
            };
            _idLabel = new Label
            {
                Text = string.IsNullOrEmpty(peer.DeviceId) ? "" : "ID: " + peer.DeviceId,
                Location = new Point(4, 118),
                Size = new Size(118, 16),
                TextAlign = ContentAlignment.TopCenter,
                ForeColor = Color.Gray,
                Font = new Font("Microsoft YaHei UI", 7.5F)
            };

            _animTimer = new System.Windows.Forms.Timer { Interval = 40 };
            _animTimer.Tick += (_, _) => _circle.StepAngle();

            Controls.Add(_idLabel);
            Controls.Add(_label);
            Controls.Add(_circle);

            Click += (_, _) => onClick(_peer);
            _circle.Click += (_, _) => onClick(_peer);
            _label.Click += (_, _) => onClick(_peer);
            _idLabel.Click += (_, _) => onClick(_peer);
        }

        public void SetPeer(BlePeer peer)
        {
            _peer = peer;
            if (_label.Text != peer.Name) _label.Text = peer.Name;
            string idText = string.IsNullOrEmpty(peer.DeviceId) ? "" : "ID: " + peer.DeviceId;
            if (_idLabel.Text != idText) _idLabel.Text = idText;
        }

        public void SetProgressState(bool active, bool indeterminate, double ratio)
        {
            _circle.Active = active;
            _circle.Indeterminate = indeterminate;
            _circle.Ratio = ratio;
            _circle.Invalidate();
            if (active && indeterminate)
            {
                if (!_animTimer.Enabled) _animTimer.Start();
            }
            else
            {
                _animTimer.Stop();
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _animTimer.Stop();
                _animTimer.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    private sealed class CirclePhoneIcon : Control
    {
        private float _angle;
        public bool Active { get; set; }
        public bool Indeterminate { get; set; }
        public double Ratio { get; set; }

        public CirclePhoneIcon()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Color.White;
        }

        public void StepAngle()
        {
            _angle = (_angle + 12) % 360;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;

            int pad = Active ? 10 : 8;
            int d = Math.Min(Width, Height) - pad * 2;
            int x = (Width - d) / 2, y = (Height - d) / 2;

            // 主圆形背景：发送中略微变浅蓝，恢复后为标准蓝
            using var bg = new SolidBrush(Active ? Color.FromArgb(33, 135, 232) : Color.FromArgb(24, 118, 210));
            e.Graphics.FillEllipse(bg, x, y, d, d);

            // 手机图标
            using var pen = new Pen(Color.White, 2.6F) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            int w = 24, h = 40;
            int px = (Width - w) / 2, py = (Height - h) / 2;
            e.Graphics.DrawRectangle(pen, px, py, w, h);
            e.Graphics.DrawLine(pen, px + 4, py + 7, px + w - 4, py + 7);
            e.Graphics.DrawLine(pen, px + 4, py + h - 6, px + w - 4, py + h - 6);

            // 外圈环形进度条
            if (Active)
            {
                var ringRect = new Rectangle(3, 3, Width - 7, Height - 7);
                using var track = new Pen(Color.FromArgb(210, 230, 248), 5F);
                e.Graphics.DrawEllipse(track, ringRect);

                using var arc = new Pen(Color.FromArgb(24, 118, 210), 5F)
                {
                    StartCap = LineCap.Round,
                    EndCap = LineCap.Round
                };
                if (Indeterminate)
                {
                    e.Graphics.DrawArc(arc, ringRect, _angle, 110);
                }
                else
                {
                    float sweep = (float)(Math.Clamp(Ratio, 0, 1) * 360.0);
                    if (sweep > 1) e.Graphics.DrawArc(arc, ringRect, -90f, sweep);
                }

                if (!Indeterminate && Ratio > 0)
                {
                    // 圆内底部显示百分比小字
                    using var font = new Font("Microsoft YaHei UI", 7.5F, FontStyle.Bold);
                    using var brush = new SolidBrush(Color.White);
                    string pct = ((int)Math.Round(Ratio * 100)).ToString() + "%";
                    var sz = e.Graphics.MeasureString(pct, font);
                    e.Graphics.DrawString(pct, font, brush, (Width - sz.Width) / 2, y + d - sz.Height - 3);
                }
            }
        }
    }
}
