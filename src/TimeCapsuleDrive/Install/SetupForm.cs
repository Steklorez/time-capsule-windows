using System.Drawing;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Windows.Forms;
using TimeCapsuleDrive.Afp;

namespace TimeCapsuleDrive.Install;

/// <summary>The one window of the setup program: pick the Time Capsule, sign in, choose a drive letter, install.</summary>
sealed class SetupForm : Form
{
    sealed record ServerItem(string Host, string Text)
    {
        public override string ToString() => Text;
    }

    readonly ComboBox _server = new() { DropDownStyle = ComboBoxStyle.DropDown };
    readonly TextBox _login = new(), _password = new() { UseSystemPasswordChar = true }, _shareName = new() { Text = "TimeCapsule" };
    readonly ComboBox _volume = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    readonly ComboBox _drive = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    readonly CheckBox _share = new() { AutoSize = true };
    readonly Label _shareHint = new(), _status = new(), _state = new();
    readonly System.Windows.Forms.Timer _stateTimer = new() { Interval = 3000 };
    readonly Button _connect = new(), _install = new(), _remove = new(), _close = new();
    readonly TextBox _log = new() { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical };
    readonly LinkLabel _update = new() { UseMnemonic = false };
    readonly Button _check = new();
    readonly ProgressBar _progress = new() { Visible = false, Maximum = 1000 };
    Version? _newer; // a published version newer than this program
    CancellationTokenSource? _download;
    readonly Config? _existing;
    bool _changing; // installing or removing: closing the window now would leave that half done
    readonly float _scale;
    readonly int _fullHeight; // of the client area, scaled; Windows may already have cut a taller window short
    // For tests of small screens, set by reflection inside their own process: the scale, working area and height of
    // the window's title bar and border to lay the window out for.
    internal static Tuple<float, Rectangle, int>? TestScreen = null;

    public SetupForm()
    {
        try { _existing = Installer.IsInstalled ? Config.Load(Config.InstalledPath) : null; } catch (Exception) { }

        // The layout below is written for 96 dpi and scaled to the screen by hand at the end.
        SuspendLayout();
        AutoScaleMode = AutoScaleMode.None;
        Text = T.Title;
        Font = new Font("Segoe UI", 9f);
        try { Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!); } catch (Exception) { }
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        const int formH = 754;
        ClientSize = new Size(560, formH);

        const int left = 16, labelW = 170, fieldX = left + labelW, fieldW = 560 - fieldX - 16;
        int y = 14;
        Add(new Label { Text = T.Intro, Location = new Point(left, y), Size = new Size(528, 38) });
        y += 48;

        // What the installed drive is doing right now (hidden until there is an installation to report on).
        _state.SetBounds(left, y - 6, 528, 54);
        Add(_state);
        y += 58;

        Row(T.Server, _server, ref y);
        Add(new Label { Text = T.ServerHint, Location = new Point(fieldX, y - 4), Size = new Size(fieldW, 54), ForeColor = SystemColors.GrayText });
        y += 58;
        Row(T.Login, _login, ref y);
        Row(T.Password, _password, ref y);
        Add(new Label { Text = T.LoginHint, Location = new Point(fieldX, y - 4), Size = new Size(fieldW, 52), ForeColor = SystemColors.GrayText });
        y += 54;
        _connect.Text = T.Connect;
        _connect.SetBounds(fieldX, y, 140, 28);
        Add(_connect);
        y += 34;
        _status.SetBounds(fieldX, y, fieldW, 34);
        Add(_status);
        y += 38;

        Row(T.Volume, _volume, ref y);
        Row(T.Drive, _drive, ref y, 80);

        _share.Text = T.ShareCheck;
        _share.Location = new Point(left, y + 4);
        Add(_share);
        y += 28;
        _shareName.SetBounds(left + 20, y, 200, 24);
        Add(_shareName);
        y += 28;
        _shareHint.SetBounds(left + 20, y, 520, 52);
        _shareHint.ForeColor = SystemColors.GrayText;
        Add(_shareHint);
        y += 58;

        // The version of this program, and whether there is a newer one.
        _update.SetBounds(left, y, 340, 38); // two lines, with a link in the second
        _update.LinkClicked += (_, _) => NewVersion.OpenReleasePage();
        Add(_update);
        _progress.SetBounds(left, y + 20, 340, 10);
        Add(_progress);
        _check.Text = T.CheckUpdates;
        _check.SetBounds(560 - 16 - 172, y, 172, 28);
        Add(_check);
        Say(T.VersionFmt, Installer.Version);
        y += 40;
        _log.SetBounds(left, y, 528, formH - y - 56);
        Add(_log);

        // Over an older installation this is an update: the button says "Install", not "Apply".
        _install.Text = _existing != null && !(Installer.InstalledVersion() < Version.Parse(Installer.Version)) ? T.UpdateButton : T.InstallButton;
        _install.SetBounds(560 - 16 - 130 - 100, formH - 44, 124, 30);
        _close.Text = T.CloseButton;
        _close.SetBounds(560 - 16 - 96, formH - 44, 96, 30);
        _remove.Text = T.RemoveButton;
        _remove.SetBounds(left, formH - 44, 150, 30);
        _remove.Visible = _existing != null;
        Add(_install); Add(_close); Add(_remove);
        AcceptButton = _install;

        foreach (var d in Installer.FreeDriveLetters(_existing?.Drive)) _drive.Items.Add(d);
        string wanted = _existing?.Drive ?? "T:";
        _drive.SelectedItem = _drive.Items.Contains(wanted) ? wanted : (_drive.Items.Count > 0 ? _drive.Items[0] : null);

        if (_existing != null)
        {
            _server.Text = _existing.Host;
            _login.Text = _existing.Login;
            _password.Text = _existing.Password;
            _volume.Items.Add(_existing.Volume);
            _volume.SelectedIndex = 0;
            _share.Checked = _existing.Share.Length > 0;
            if (_existing.Share.Length > 0) _shareName.Text = _existing.Share;
        }

        _share.CheckedChanged += (_, _) => UpdateShareHint();
        _shareName.TextChanged += (_, _) => UpdateShareHint();
        UpdateShareHint();
        _connect.Click += async (_, _) => await ConnectAsync();
        _install.Click += async (_, _) => await InstallAsync();
        _remove.Click += async (_, _) => await RemoveAsync();
        _close.Click += (_, _) => Close();
        _check.Click += async (_, _) =>
        {
            if (_download != null) _download.Cancel();
            else if (_newer != null) await UpdateAsync(_newer);
            else await CheckUpdateAsync();
        };
        FormClosing += (_, e) =>
        {
            e.Cancel = _changing && e.CloseReason != CloseReason.WindowsShutDown;
            if (!e.Cancel) _download?.Cancel();
        };
        if (Installer.IsElevated()) Releases.CleanUp();
        Shown += async (_, _) => await DiscoverAsync();
        Shown += async (_, _) => await CheckUpdateAsync();
        _stateTimer.Tick += (_, _) => ShowState();
        _stateTimer.Start();
        ShowState();
        float k;
        using (var g = Graphics.FromHwnd(IntPtr.Zero)) k = g.DpiX / 96f; // works on Windows 7 too
        if (TestScreen != null) { Font = new Font("Segoe UI", 9f * TestScreen.Item1 / k); k = TestScreen.Item1; }
        _scale = k;
        foreach (Control c in Controls)
            c.SetBounds((int)(c.Left * k), (int)(c.Top * k), (int)(c.Width * k), (int)(c.Height * k));
        ClientSize = new Size((int)(560 * k), _fullHeight = (int)(formH * k));
        ResumeLayout(false);
        PerformLayout();

        void Add(Control c) => Controls.Add(c);
        void Row(string label, Control field, ref int top, int width = 0)
        {
            Add(new Label { Text = label, Location = new Point(left, top + 4), Size = new Size(labelW - 6, 20) });
            field.SetBounds(fieldX, top, width > 0 ? width : fieldW, 24);
            Add(field);
            top += 32;
        }
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        Fit(TestScreen?.Item2 ?? Screen.FromControl(this).WorkingArea, TestScreen?.Item3 ?? Height - ClientSize.Height);
    }

    /// <summary>
    /// On a screen too low for the whole window (1366×768, or 1920×1080 at 150 %) the log gives up height first,
    /// then the spare space between the fields, and if that is still not enough the part above the buttons
    /// scrolls. The buttons at the bottom stay in view. Where the window fits, nothing changes.
    /// </summary>
    void Fit(Rectangle work, int frame)
    {
        int excess = _fullHeight + frame - work.Height;
        if (excess <= 0) return;
        int S(int v) => (int)(v * _scale);
        SuspendLayout();
        var footer = new Control[] { _install, _close, _remove };
        var fields = Controls.Cast<Control>().Where(c => !footer.Contains(c)).ToList();

        // Spare space first. A gap is closed by moving up everything below it.
        int saved = 0;
        void Close(int below, int by)
        {
            foreach (var c in fields.Where(c => c.Top >= below)) c.Top -= by;
            saved += by;
        }
        void Tighten(Label label, string text)
        {
            int need = TextRenderer.MeasureText(text, Font, new Size(label.Width - S(4), 0), TextFormatFlags.WordBreak).Height + S(2);
            int spare = label.Height - need, bottom = label.Bottom;
            if (spare <= 0) return;
            label.Height = need;
            Close(bottom, spare);
        }
        // Texts of several lines were given room to spare; the two that change are measured at their longest.
        var tall = fields.OfType<Label>().Where(l => l.Text == T.Intro || l.Text == T.ServerHint || l.Text == T.LoginHint)
            .Select(l => (label: l, text: l.Text))
            .Append((label: _state, text: string.Format(T.StateShadowed, "Z:")))
            .Append((label: _shareHint, text: string.Format(T.ShareHint, Environment.MachineName, _shareName.Text.Trim())))
            .OrderBy(t => t.label.Top).ToList();
        foreach (var (label, text) in tall) Tighten(label, text);
        foreach (var c in new Control[] { _server, _login, _password, _volume, _drive }) Close(c.Bottom, S(3));
        Close(_connect.Bottom, S(4));
        Close(_status.Bottom, S(4));
        Close(0, S(6)); // the top margin
        // Still short: the two hints under the fields take the whole width and so need fewer lines.
        if (excess - saved > _log.Height - S(38))
            foreach (var label in fields.OfType<Label>().Where(l => l.Text == T.ServerHint || l.Text == T.LoginHint).OrderBy(l => l.Top).ToList())
            {
                label.Left = _state.Left;
                label.Width = _state.Width;
                Tighten(label, label.Text);
            }
        // Then the log; it also gets back whatever was freed beyond what was needed.
        int log = Math.Max(S(38), _log.Height - (excess - saved));
        saved += _log.Height - log;
        _log.Height = log;

        int height = Math.Max(S(200), work.Height - frame);
        if (saved < excess)
        {
            int bar = SystemInformation.VerticalScrollBarWidth;
            var body = new Panel { TabIndex = 0 };
            body.SetBounds(0, 0, ClientSize.Width + bar, height - S(52));
            foreach (var c in fields) body.Controls.Add(c); // they keep their places and their Tab order
            body.AutoScroll = true;
            Controls.Add(body);
            ClientSize = new Size(body.Width, height);
            for (int i = 0; i < footer.Length; i++) footer[i].TabIndex = i + 1;
            _install.Left += bar;
            _close.Left += bar;
        }
        else ClientSize = new Size(ClientSize.Width, height = _fullHeight - excess);
        foreach (var c in footer) c.Top = height - S(44);
        ResumeLayout(true);
        Location = new Point(work.Left + Math.Max(0, (work.Width - Width) / 2), work.Top + Math.Max(0, (work.Height - height - frame) / 2));
    }

    /// <summary>Shows in plain words whether the installed drive is connected, and if not, why.</summary>
    void ShowState()
    {
        var s = Status.Read();
        if (s == null) { _state.Text = ""; return; }
        if (s.Drive.Length > 0 && Installer.UserLetters.Contains(char.ToUpperInvariant(s.Drive[0])))
        {
            _state.Text = string.Format(T.StateShadowed, s.Drive);
            _state.ForeColor = Color.FromArgb(180, 30, 30);
            return;
        }
        bool up = s.State == Status.Connected && Installer.IsOurDrive(s.Drive);
        // A status file that says "connected" while the drive is gone means the background program is not running.
        _state.Text = up ? string.Format(T.StateConnected, s.Drive)
            : s.State switch
            {
                Status.Connected => T.StateStopped,
                Status.Connecting => string.Format(T.StateConnecting, s.Host),
                Status.Unreachable => string.Format(T.StateUnreachable, s.Host),
                Status.WrongPassword => T.StateWrongPassword,
                _ => string.Format(T.StateError, s.Detail),
            };
        _state.ForeColor = up ? Color.FromArgb(0, 110, 40) : s.State == Status.Connecting ? SystemColors.ControlText : Color.FromArgb(180, 30, 30);
    }

    /// <summary>The line about versions; with a link to the download page when there is something to do there.</summary>
    void Say(string format, object first, object? second = null, bool page = false)
    {
        string text = string.Format(format, first, second);
        // The link needs both lines: the label gets its height back before the text, which is what it lays out by.
        if (page)
        {
            _progress.Visible = false;
            _update.Height = _check.Height * 38 / 28;
        }
        _update.Text = page ? text + " " + T.OpenPage : text;
        _update.LinkArea = page ? new LinkArea(text.Length + 1, T.OpenPage.Length) : new LinkArea(0, 0);
    }

    async Task CheckUpdateAsync()
    {
        _check.Enabled = false;
        Say(T.CheckingFmt, Installer.Version);
        var latest = await Task.Run(NewVersion.Latest);
        if (IsDisposed) return;
        _check.Enabled = !_changing;
        if (latest == null) Say(T.CheckFailedFmt, Installer.Version);
        else if (!NewVersion.IsNewer(latest, Installer.Version)) Say(T.UpToDateFmt, Installer.Version);
        else
        {
            _newer = latest;
            _check.Text = string.Format(T.UpdateToFmt, latest);
            Say(T.AvailableFmt, latest, Installer.Version);
        }
    }

    /// <summary>Downloads the new setup file, verifies it and hands over to its window. Only ever on a click.</summary>
    async Task UpdateAsync(Version version)
    {
        if (!Releases.Allowed) { Say("{0}", T.NeedAdmin, page: true); return; }
        using var cancel = _download = new CancellationTokenSource();
        var others = new Control[] { _connect, _install, _remove };
        foreach (var c in others) c.Enabled = false;
        _check.Text = T.CancelButton;
        Say(T.DownloadingFmt, version, "");
        _progress.Value = 0;
        _update.Height = _progress.Top - _update.Top;
        _progress.Visible = true;
        bool started = false;
        try
        {
            var shown = System.Diagnostics.Stopwatch.StartNew();
            // Progress comes back on the window's thread: the download is awaited from it.
            using var file = await Releases.DownloadAsync(version, (got, total) =>
            {
                if (IsDisposed || (shown.ElapsedMilliseconds < 100 && got != total)) return;
                shown.Restart();
                if (total > 0) _progress.Value = (int)Math.Min(1000, got * 1000 / total);
                Say(T.DownloadingFmt, version, string.Format(T.MegabytesFmt, got / 1048576.0, total / 1048576.0));
            }, cancel.Token);
            if (IsDisposed) return;
            file.Run(Installer.UserLetters.Count > 0 ? new string(Installer.UserLetters.ToArray()) : "-");
            started = true;
        }
        catch (OperationCanceledException) { if (!IsDisposed) Say(T.AvailableFmt, version, Installer.Version); }
        catch (Releases.Rejected e)
        {
            Log(e.Message);
            if (!IsDisposed) Say("{0}", T.UpdateRejected, page: true);
        }
        catch (Exception e)
        {
            Log(string.Format(T.FailedFmt, e.GetBaseException().Message));
            if (!IsDisposed) Say("{0}", T.DownloadFailed, page: true);
        }
        finally { _download = null; }
        if (IsDisposed) return;
        if (started) { Close(); return; }
        _progress.Visible = false;
        _update.Height = _check.Height * 38 / 28;
        _check.Text = string.Format(T.UpdateToFmt, version);
        foreach (var c in others) c.Enabled = true;
    }

    void UpdateShareHint()
    {
        _shareName.Enabled = _share.Checked;
        _shareHint.Text = _share.Checked ? string.Format(T.ShareHint, Environment.MachineName, _shareName.Text.Trim()) : "";
    }

    string Host => (_server.SelectedItem as ServerItem)?.Host ?? _server.Text.Trim();

    void Log(string line)
    {
        if (IsDisposed) return;
        BeginInvoke(() => _log.AppendText(line + Environment.NewLine));
    }

    void Busy(bool busy)
    {
        // On a low screen the fields sit in a scrolling panel, which itself stays enabled.
        foreach (Control c in Controls.Cast<Control>().SelectMany(c => c is Panel p ? p.Controls.Cast<Control>() : new[] { c }).ToList())
            if (c is not Label && !ReferenceEquals(c, _log)) c.Enabled = !busy;
        if (!busy) UpdateShareHint();
        UseWaitCursor = busy;
    }

    // ---------------------------------------------------------------- finding servers on the local network

    async Task DiscoverAsync()
    {
        _status.Text = T.Searching;
        var found = await Task.Run(() => Discovery.FindServers()
            .Select(f => new ServerItem(f.Host, f.Info != null ? $"{f.Info.Name} ({f.Host})" : f.Host)).ToList());
        if (IsDisposed) return;
        string typed = _server.Text;
        foreach (var s in found) _server.Items.Add(s);
        if (typed.Length == 0 && found.Count > 0) _server.SelectedIndex = 0;
        if (_status.Text == T.Searching)
            _status.Text = found.Count == 0 ? T.NotFound : string.Format(T.FoundFmt, string.Join(", ", found.Select(f => f.Text)));
    }

    // ---------------------------------------------------------------- actions

    async Task ConnectAsync()
    {
        string host = Host, user = _login.Text.Trim(), pass = _password.Text;
        if (host.Length == 0) { _status.Text = T.NeedServer; return; }
        Busy(true);
        _status.Text = T.Connecting;
        try
        {
            var vols = await Task.Run(() => AfpClient.ListVolumes(host, 548, user, pass));
            string? keep = _volume.SelectedItem as string;
            _volume.Items.Clear();
            foreach (var v in vols) _volume.Items.Add(v);
            if (vols.Count > 0) _volume.SelectedItem = keep != null && vols.Contains(keep) ? keep : vols[0];
            _status.Text = vols.Count > 0 ? string.Format(T.ConnectedFmt, vols.Count) : T.NoVolumes;
        }
        catch (AfpException e) when (e.Code is AfpError.UserNotAuth or AfpError.ParamErr or AfpError.AccessDenied)
        {
            _status.Text = T.WrongPassword;
        }
        catch (Exception e)
        {
            _status.Text = string.Format(T.CannotReachFmt, host, e.Message);
        }
        finally { Busy(false); }
    }

    async Task InstallAsync()
    {
        if (Host.Length == 0) { _status.Text = T.NeedServer; return; }
        // Pressing Install straight away is fine: sign in first and take the disk if there is only one choice.
        if (_volume.SelectedItem is not string) await ConnectAsync();
        if (_volume.SelectedItem is not string volume)
        {
            if (_volume.Items.Count > 0 || _status.Text.Length == 0) _status.Text = T.NeedVolume;
            return;
        }
        if (_share.Checked && _shareName.Text.Trim().Length == 0) { _status.Text = T.NeedShareName; return; }
        var cfg = new Config
        {
            Host = Host, Volume = volume, Login = _login.Text.Trim(), Password = _password.Text,
            Drive = _drive.SelectedItem as string ?? "T:", Share = _share.Checked ? _shareName.Text.Trim() : "",
        };
        Busy(true);
        _status.Text = "";
        _changing = true;
        try
        {
            bool restart = await Task.Run(() => Installer.Install(cfg, Log));
            _changing = false;
            _status.Text = restart ? T.RestartNeeded : string.Format(T.InstalledFmt, cfg.Drive);
            MessageBox.Show(this, _status.Text, T.Title, MessageBoxButtons.OK, MessageBoxIcon.Information);
            _install.Text = T.UpdateButton;
            _remove.Visible = true;
        }
        catch (Exception e)
        {
            Log(string.Format(T.FailedFmt, e.Message));
            MessageBox.Show(this, string.Format(T.FailedFmt, e.Message), T.Title, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally { _changing = false; Busy(false); }
    }

    async Task RemoveAsync()
    {
        if (MessageBox.Show(this, T.ConfirmRemove, T.Title, MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
        Busy(true);
        _changing = true;
        try
        {
            await Task.Run(() => Installer.Uninstall(Log));
            _changing = false;
            MessageBox.Show(this, T.Removed, T.Title, MessageBoxButtons.OK, MessageBoxIcon.Information);
            Close();
        }
        catch (Exception e)
        {
            MessageBox.Show(this, string.Format(T.FailedFmt, e.Message), T.Title, MessageBoxButtons.OK, MessageBoxIcon.Error);
            _changing = false;
            Busy(false);
        }
    }
}
