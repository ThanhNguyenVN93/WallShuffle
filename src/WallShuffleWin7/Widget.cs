using System.Drawing.Drawing2D;
using Microsoft.Win32;

namespace WallShuffle;

sealed class DesktopWidget : Form
{
    readonly ToolTip tip = new();
    readonly InfoPopup popup;
    readonly Action<Point> onMoved;
    Point dragStart;
    Point winStart;
    bool dragging;
    bool moved;
    bool customPos;

    string curTitle = "WallShuffle";
    string curDesc = "";
    bool curHasLink, curCanFav, curCanBlock;

    public DesktopWidget(Point? savedPos, Action<Point> onMoved, Action onOpenLink, Action onNext, Action onFav, Action onBlock)
    {
        this.onMoved = onMoved;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        Size = new Size(36, 36);
        BackColor = Color.FromArgb(24, 24, 28);
        Opacity = 0.72;
        TopMost = true;
        Cursor = Cursors.Hand;
        DoubleBuffered = true;

        using (var path = new GraphicsPath())
        {
            path.AddEllipse(0, 0, Width, Height);
            Region = new Region(path);
        }

        popup = new InfoPopup(onOpenLink, onNext, onFav, onBlock);

        if (savedPos is Point p && IsVisibleOnAnyScreen(p))
        {
            Location = p;
            customPos = true;
        }
        else
        {
            SnapToDefaultCorner();
        }

        SystemEvents.DisplaySettingsChanged += OnDisplayChanged;
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x00000080 /* WS_EX_TOOLWINDOW */ | 0x08000000 /* WS_EX_NOACTIVATE */;
            return cp;
        }
    }

    protected override bool ShowWithoutActivation => true;

    protected override void WndProc(ref Message m)
    {
        const int WM_SYSCOMMAND = 0x0112;
        const int SC_MINIMIZE = 0xF020;
        if (m.Msg == WM_SYSCOMMAND && ((int)m.WParam & 0xFFF0) == SC_MINIMIZE)
            return;
        base.WndProc(ref m);
    }

    void OnDisplayChanged(object? s, EventArgs e)
    {
        if (IsDisposed) return;
        if (!customPos || !IsVisibleOnAnyScreen(Location))
            BeginInvoke(new Action(SnapToDefaultCorner));
    }

    void SnapToDefaultCorner()
    {
        var wa = (Screen.PrimaryScreen ?? (Screen.AllScreens.Length > 0 ? Screen.AllScreens[0] : null))?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
        Location = new Point(wa.Right - Width - 18, wa.Bottom - Height - 18);
    }

    static bool IsVisibleOnAnyScreen(Point p)
    {
        var rect = new Rectangle(p, new Size(36, 36));
        return Screen.AllScreens.Any(s => s.WorkingArea.IntersectsWith(rect));
    }

    public void UpdateInfo(string title, string desc, bool hasLink, bool canFav, bool canBlock)
    {
        curTitle = string.IsNullOrWhiteSpace(title) ? "WallShuffle" : title;
        curDesc = desc;
        curHasLink = hasLink;
        curCanFav = canFav;
        curCanBlock = canBlock;
        tip.SetToolTip(this, curTitle);
        if (popup.Visible)
            popup.SetContent(curTitle, curDesc, curHasLink, curCanFav, curCanBlock);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var pen = new Pen(Color.FromArgb(110, 255, 255, 255), 1.5f);
        g.DrawEllipse(pen, 1, 1, Width - 3, Height - 3);
        using var font = new Font("Segoe UI", 12.5f, FontStyle.Bold);
        using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        g.DrawString("?", font, Brushes.White, new RectangleF(0, 0, Width, Height), sf);
    }

    protected override void OnMouseEnter(EventArgs e) { Opacity = 0.95; base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { Opacity = 0.72; base.OnMouseLeave(e); }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left)
        {
            dragging = true;
            moved = false;
            dragStart = Cursor.Position;
            winStart = Location;
        }
        base.OnMouseDown(e);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (dragging)
        {
            var cur = Cursor.Position;
            int dx = cur.X - dragStart.X, dy = cur.Y - dragStart.Y;
            if (!moved && (Math.Abs(dx) > 4 || Math.Abs(dy) > 4)) moved = true;
            if (moved) Location = new Point(winStart.X + dx, winStart.Y + dy);
        }
        base.OnMouseMove(e);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left && dragging)
        {
            dragging = false;
            if (moved)
            {
                customPos = true;
                onMoved(Location);
            }
            else
            {
                TogglePopup();
            }
        }
        base.OnMouseUp(e);
    }

    static int Clamp(int v, int min, int max) => v < min ? min : (v > max ? max : v);

    public void TogglePopup()
    {
        if (popup.Visible) { popup.Hide(); return; }
        if (!IsVisibleOnAnyScreen(Location)) SnapToDefaultCorner();
        popup.SetContent(curTitle, curDesc, curHasLink, curCanFav, curCanBlock);
        var wa = Screen.FromPoint(Location).WorkingArea;
        int x = Clamp(Left + Width - popup.Width, wa.Left + 8, Math.Max(wa.Left + 8, wa.Right - popup.Width - 8));
        int y = Top - popup.Height - 8;
        if (y < wa.Top + 8) y = Bottom + 8;
        popup.Location = new Point(x, y);
        popup.Show();
        popup.Activate();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            SystemEvents.DisplaySettingsChanged -= OnDisplayChanged;
            tip.Dispose();
            popup.Dispose();
        }
        base.Dispose(disposing);
    }
}

sealed class InfoPopup : Form
{
    readonly Label lblTitle;
    readonly Label lblDesc;
    readonly Button btnLink;
    readonly Button btnFav;
    readonly Button btnBlock;

    public InfoPopup(Action onOpenLink, Action onNext, Action onFav, Action onBlock)
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        BackColor = Color.FromArgb(30, 30, 34);
        Opacity = 0.95;
        Width = 360;
        Padding = new Padding(14);

        lblTitle = new Label
        {
            AutoSize = true,
            MaximumSize = new Size(332, 0),
            ForeColor = Color.White,
            Font = new Font("Segoe UI", 10f, FontStyle.Bold),
            Location = new Point(14, 14)
        };
        lblDesc = new Label
        {
            AutoSize = true,
            MaximumSize = new Size(332, 0),
            ForeColor = Color.FromArgb(200, 200, 205),
            Font = new Font("Segoe UI", 8.75f)
        };

        Button MakeBtn(string text, Action onClick)
        {
            var b = new Button
            {
                Text = text,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(52, 52, 58),
                ForeColor = Color.White,
                Font = new Font("Segoe UI", 8.5f),
                Cursor = Cursors.Hand,
                Padding = new Padding(6, 3, 6, 3),
                Margin = new Padding(0, 0, 6, 0)
            };
            b.FlatAppearance.BorderSize = 0;
            b.Click += (_, _) => { Hide(); onClick(); };
            return b;
        }

        var btnNext = MakeBtn("Đổi ảnh", onNext);
        btnFav = MakeBtn("★ Yêu thích", onFav);
        btnBlock = MakeBtn("✕ Chặn", onBlock);
        btnLink = MakeBtn("Nguồn ↗", onOpenLink);

        var row = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            Margin = Padding.Empty,
            Padding = Padding.Empty,
            BackColor = Color.Transparent
        };
        row.Controls.AddRange(new Control[] { btnNext, btnFav, btnBlock, btnLink });
        Controls.AddRange(new Control[] { lblTitle, lblDesc, row });

        Deactivate += (_, _) => Hide();
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x00000080;
            return cp;
        }
    }

    public void SetContent(string title, string desc, bool hasLink, bool canFav, bool canBlock)
    {
        SuspendLayout();
        lblTitle.Text = title;
        lblDesc.Text = desc;
        lblDesc.Visible = !string.IsNullOrWhiteSpace(desc);
        btnLink.Visible = hasLink;
        btnFav.Visible = canFav;
        btnBlock.Visible = canBlock;

        var titleSize = lblTitle.GetPreferredSize(new Size(332, 0));
        lblTitle.SetBounds(14, 14, titleSize.Width, titleSize.Height);

        int y = lblTitle.Bottom + 6;
        if (lblDesc.Visible)
        {
            var descSize = lblDesc.GetPreferredSize(new Size(332, 0));
            lblDesc.SetBounds(14, y, descSize.Width, descSize.Height);
            y = lblDesc.Bottom + 12;
        }
        else y += 6;

        var row = Controls[2];
        var rowSize = row.GetPreferredSize(new Size(332, 0));
        int width = Math.Max(360, rowSize.Width + 28);
        Width = width;
        row.SetBounds(14, y, rowSize.Width, rowSize.Height);
        Height = row.Bottom + 14;
        ResumeLayout(true);

        using var path = new GraphicsPath();
        int r = 10;
        path.AddArc(0, 0, r * 2, r * 2, 180, 90);
        path.AddArc(Width - r * 2, 0, r * 2, r * 2, 270, 90);
        path.AddArc(Width - r * 2, Height - r * 2, r * 2, r * 2, 0, 90);
        path.AddArc(0, Height - r * 2, r * 2, r * 2, 90, 90);
        path.CloseFigure();
        Region?.Dispose();
        Region = new Region(path);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        using var pen = new Pen(Color.FromArgb(70, 255, 255, 255), 1f);
        e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
    }
}
