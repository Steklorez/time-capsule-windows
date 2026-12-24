using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

namespace TimeCapsuleDrive.Install;

/// <summary>
/// The running part of the update check: asks for the newest version (again, after growing pauses, when that
/// fails), and while there is one the user has not declined, keeps an icon in the notification area. A new
/// version also gets a small card next to it. The process ends as soon as there is nothing to show.
/// </summary>
sealed class UpdateNotice : ApplicationContext
{
    // Not constants, so that tests can shorten them.
    internal static int[] RetryMinutes = { 1, 5, 15, 30 };
    internal static int MinuteMs = 60_000;
    internal static Func<Version?> Ask = NewVersion.Latest;

    public int ExitCode;
    readonly string _current;
    readonly bool _force, _preview;
    readonly System.Windows.Forms.Timer _start = new() { Interval = 1 }, _retry = new(), _watch = new() { Interval = 500 };
    readonly EventWaitHandle _close = new(false, EventResetMode.ManualReset, NewVersion.CloseEventName);
    NotifyIcon? _icon;
    UpdateCard? _card;
    Version? _latest, _carded;
    bool _checking, _cardPending, _ended;
    int _failures;
    DateTime _lastTry = DateTime.UtcNow, _opened, _cardTried;

    public UpdateNotice(string current, bool force, bool preview, Version? known)
    {
        _current = current;
        _force = force;
        _preview = preview;
        // No window exists yet to set this up by itself, and everything after an await must stay on this thread.
        SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
        _retry.Tick += async (_, _) => { _retry.Stop(); await CheckAsync(); };
        _watch.Tick += async (_, _) => await WatchAsync();
        _start.Tick += async (_, _) =>
        {
            _start.Stop();
            _watch.Start();
            if (known != null) { _latest = _carded = known; ShowIcon(); } // announced earlier today: icon only
            else await CheckAsync();
        };
        _start.Start();
    }

    static RegistryKey Key() => Registry.CurrentUser.CreateSubKey(NewVersion.UserKey);

    async Task CheckAsync()
    {
        if (_checking || _ended) return;
        _checking = true;
        _lastTry = DateTime.UtcNow;
        var latest = await Task.Run(Ask);
        _checking = false;
        if (_ended) return;
        if (latest == null)
        {
            if (_failures < RetryMinutes.Length)
            {
                _retry.Interval = RetryMinutes[_failures++] * MinuteMs;
                _retry.Start();
            }
            else
            {
                _failures = 0;
                if (_icon == null) End(2);
            }
            return;
        }
        _failures = 0;
        using (var key = Key())
        {
            key.SetValue("LastCheck", DateTime.UtcNow.ToString("o"));
            key.SetValue("LatestVersion", latest.ToString());
            if (_force ? !NewVersion.IsNewer(latest, _current) : !NewVersion.Wanted(key, latest, _current)) { End(0); return; }
        }
        _latest = latest;
        ShowIcon();
        if (_carded != latest)
        {
            _carded = latest;
            _cardPending = true;
            ShowCard();
        }
    }

    async Task WatchAsync()
    {
        if (_close.WaitOne(0)) { End(0); return; }
        if (_cardPending && DateTime.UtcNow - _cardTried > TimeSpan.FromMinutes(1)) ShowCard();
        // The icon may stay for days: look again once a day, so that a later version is announced too.
        if (_icon != null && !_retry.Enabled && DateTime.UtcNow - _lastTry > TimeSpan.FromHours(24)) await CheckAsync();
    }

    void ShowIcon()
    {
        if (_icon == null)
        {
            var menu = new ContextMenuStrip();
            menu.Items.Add(T.NoticeOpen, null, (_, _) => Open());
            menu.Items.Add(T.NoticeSkip, null, (_, _) => Skip());
            menu.Items.Add(T.NoticeNever, null, (_, _) => Never());
            menu.Items[0].Font = new Font(menu.Items[0].Font, FontStyle.Bold);
            _icon = new NotifyIcon { ContextMenuStrip = menu, Icon = AppIcon(SystemInformation.SmallIconSize) };
            _icon.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) Open(); };
        }
        _icon.Text = string.Format(T.NoticeTipFmt, _latest);
        _icon.Visible = true;
    }

    internal static Icon AppIcon(Size size)
    {
        try
        {
            using var whole = Icon.ExtractAssociatedIcon(Environment.ProcessPath!)!;
            return new Icon(whole, size);
        }
        catch (Exception) { return SystemIcons.Information; }
    }

    [DllImport("shell32.dll")]
    static extern int SHQueryUserNotificationState(out int state);

    /// <summary>Not over a full-screen game, film or presentation: the card waits, the icon is there already.</summary>
    static bool UserBusy()
    {
        try { return SHQueryUserNotificationState(out int s) == 0 && s is 2 or 3 or 4; }
        catch (Exception) { return false; }
    }

    void ShowCard()
    {
        _cardTried = DateTime.UtcNow;
        if (!_force && UserBusy()) return;
        _cardPending = false;
        _card?.Dispose();
        _card = new UpdateCard(_latest!.ToString());
        _card.Opened += Open;
        _card.Declined += Skip;
        _card.Show();
    }

    void Open()
    {
        _cardPending = false;
        _card?.Dispose();
        _card = null;
        // A double click must not ask for administrator rights twice.
        if (DateTime.UtcNow - _opened < TimeSpan.FromSeconds(3)) return;
        _opened = DateTime.UtcNow;
        if (_preview)
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!, "setup --preview") { UseShellExecute = false });
            return;
        }
        // Through Explorer: started directly, the window would belong to this scheduled task, and installing an
        // update ends that task together with everything it started.
        NewVersion.OpenWithExplorer(Environment.ProcessPath!);
    }

    void Skip()
    {
        using (var key = Key()) key.SetValue("SkipVersion", _latest!.ToString());
        End(0);
    }

    void Never()
    {
        using (var key = Key()) key.SetValue("NoUpdateCheck", 1, RegistryValueKind.DWord);
        End(0);
    }

    void End(int code)
    {
        if (_ended) return;
        _ended = true;
        ExitCode = code;
        _retry.Stop();
        _watch.Stop();
        ExitThread();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _card?.Dispose();
            if (_icon != null)
            {
                _icon.Visible = false; // otherwise the picture stays until the mouse passes over it
                _icon.ContextMenuStrip?.Dispose();
                _icon.Dispose();
                _icon = null;
            }
            _start.Dispose();
            _retry.Dispose();
            _watch.Dispose();
            _close.Dispose();
        }
        base.Dispose(disposing);
    }
}

/// <summary>
/// The small card in the corner by the notification area. It never takes the keyboard focus (from the keyboard,
/// the same choices are in the icon's menu), and goes away by itself after a while unless the mouse is on it.
/// </summary>
sealed class UpdateCard : Form
{
    internal static int ShownMs = 20_000;
    public event Action? Opened, Declined;
    readonly System.Windows.Forms.Timer _timer = new() { Interval = 30 };
    readonly ToolTip _tip = new() { ShowAlways = true }; // the card is never the active window
    int _age;
    bool _leaving;

    // For tests of other screen scales, set by reflection inside their own process.
    internal static float? TestScale = null;

    public UpdateCard(string version)
    {
        SuspendLayout();
        AutoScaleMode = AutoScaleMode.None;
        Text = "Time Capsule Drive";
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        BackColor = SystemColors.Window;
        ForeColor = SystemColors.WindowText;
        Cursor = Cursors.Hand;
        Opacity = 0;
        float k;
        using (var g = Graphics.FromHwnd(IntPtr.Zero)) k = g.DpiX / 96f;
        Font = new Font("Segoe UI", 9f * (TestScale / k ?? 1));
        k = TestScale ?? k;
        int S(int v) => (int)(v * k);

        // One line: icon, "Version X is available", close. The program's name is in the tooltip.
        var picture = new PictureBox { Bounds = new Rectangle(S(10), S(10), S(20), S(20)), SizeMode = PictureBoxSizeMode.Zoom };
        using (var icon = UpdateNotice.AppIcon(new Size(S(20), S(20)))) picture.Image = icon.ToBitmap();
        var head = new Label { Text = string.Format(T.NoticeHeadFmt, version), UseMnemonic = false, TextAlign = ContentAlignment.MiddleLeft };
        head.SetBounds(S(36), S(8), TextRenderer.MeasureText(head.Text, Font).Width + S(2), S(24));
        var x = new Button { Text = "✕", FlatStyle = FlatStyle.Flat, AccessibleName = T.NoticeSkip, TabStop = false, Cursor = Cursors.Default };
        x.FlatAppearance.BorderSize = 0;
        x.Bounds = new Rectangle(head.Right + S(4), S(7), S(26), S(26));
        Controls.AddRange(new Control[] { picture, head, x });
        ClientSize = new Size(x.Right + S(6), S(40));
        AccessibleName = "Time Capsule Drive: " + head.Text;
        x.Click += (_, _) => Declined?.Invoke();
        foreach (Control c in new Control[] { this, picture, head })
        {
            c.Click += (_, _) => Opened?.Invoke();
            _tip.SetToolTip(c, "Time Capsule Drive");
        }
        ResumeLayout(false);

        _timer.Tick += (_, _) => Step();
        _timer.Start();
    }

    void Step()
    {
        bool under = Bounds.Contains(Cursor.Position);
        if (under) { _age = 0; _leaving = false; }
        else if ((_age += _timer.Interval) >= ShownMs) _leaving = true;
        if (_leaving)
        {
            if (Opacity <= 0.1) { _timer.Stop(); Close(); }
            else Opacity -= 0.1;
        }
        else if (Opacity < 1) Opacity += 0.15;
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var p = base.CreateParams;
            p.ExStyle |= 0x08000000 /* WS_EX_NOACTIVATE */ | 0x80 /* WS_EX_TOOLWINDOW: not in Alt+Tab */;
            p.ClassStyle |= 0x00020000; // CS_DROPSHADOW
            return p;
        }
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        // The notification area is on the primary screen; its corner depends on where the taskbar is.
        var screen = Screen.PrimaryScreen!;
        Location = Corner(screen.Bounds, screen.WorkingArea, Size, Taskbar(), Math.Max(8, Width / 30));
    }

    [StructLayout(LayoutKind.Sequential)]
    struct AppBarData { public int Size; public IntPtr Window; public int Message, Edge, Left, Top, Right, Bottom; public IntPtr Param; }

    [DllImport("shell32.dll")]
    static extern IntPtr SHAppBarMessage(int message, ref AppBarData data);

    /// <summary>Edge of the taskbar (0 left, 1 top, 2 right, 3 bottom) and its thickness.</summary>
    static (int edge, int thickness) Taskbar()
    {
        var d = new AppBarData { Size = Marshal.SizeOf<AppBarData>() };
        if (SHAppBarMessage(5 /* ABM_GETTASKBARPOS */, ref d) == IntPtr.Zero) return (3, 0);
        return (d.Edge, d.Edge is 0 or 2 ? d.Right - d.Left : d.Bottom - d.Top);
    }

    internal static Point Corner(Rectangle bounds, Rectangle work, Size card, (int edge, int thickness) bar, int gap)
    {
        // A taskbar that hides itself does not shrink the working area; keep clear of it all the same.
        if (work == bounds)
        {
            if (bar.edge == 0) work = Rectangle.FromLTRB(work.Left + bar.thickness, work.Top, work.Right, work.Bottom);
            else if (bar.edge == 1) work = Rectangle.FromLTRB(work.Left, work.Top + bar.thickness, work.Right, work.Bottom);
            else if (bar.edge == 2) work = Rectangle.FromLTRB(work.Left, work.Top, work.Right - bar.thickness, work.Bottom);
            else work = Rectangle.FromLTRB(work.Left, work.Top, work.Right, work.Bottom - bar.thickness);
        }
        return new Point(bar.edge == 0 ? work.Left + gap : work.Right - card.Width - gap,
            bar.edge == 1 ? work.Top + gap : work.Bottom - card.Height - gap);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        using var pen = new Pen(SystemColors.ControlDark);
        e.Graphics.DrawRectangle(pen, 0, 0, ClientSize.Width - 1, ClientSize.Height - 1);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _timer.Dispose();
            _tip.Dispose();
        }
        base.Dispose(disposing);
    }
}
