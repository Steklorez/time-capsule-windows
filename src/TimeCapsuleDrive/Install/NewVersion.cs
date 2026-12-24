using System.Diagnostics;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using Microsoft.Win32;

namespace TimeCapsuleDrive.Install;

/// <summary>
/// Tells the user when a newer version has been published. It only tells: nothing is downloaded or installed
/// without a click in the program's window. The check asks github.com where "the latest release" points to
/// and sends nothing about this computer.
///
/// The background drive runs without a screen, so the notice comes from a separate scheduled task that runs
/// in the signed-in user's session (at sign-in and once a day). While there is something to tell, that process
/// stays, with an icon in the notification area (see UpdateNotice). The user's answers are remembered per user.
/// </summary>
static class NewVersion
{
    public const string TaskName = "TimeCapsuleDrive update check";
    public const string ReleasePage = "https://github.com/Steklorez/time-capsule-windows/releases/latest";
    /// <summary>Set by the installer to make a notice that is showing go away (and take its icon with it).</summary>
    public const string CloseEventName = @"Local\TimeCapsuleDrive.UpdateNotice.Close";
    const string OneNoticeName = @"Local\TimeCapsuleDrive.UpdateNotice";
    public const string UserKey = @"Software\TimeCapsuleDrive";

    /// <summary>The newest published version, or null when it cannot be found out (no internet, GitHub changed, …).</summary>
    public static Version? Latest()
    {
        try
        {
            // "releases/latest" answers with a redirect to "releases/tag/v1.2.3"; the address is all that is needed.
            using var http = Releases.Client(TimeSpan.FromSeconds(15));
            using var reply = http.SendAsync(new HttpRequestMessage(HttpMethod.Head, ReleasePage)).GetAwaiter().GetResult();
            return Parse(reply.Headers.Location?.ToString());
        }
        catch (Exception) { return null; }
    }

    public static Version? Parse(string? address)
    {
        var m = Regex.Match(address ?? "", @"/releases/tag/v(\d+\.\d+(?:\.\d+){0,2})$");
        return m.Success && Version.TryParse(m.Groups[1].Value, out var v) ? v : null;
    }

    public static bool IsNewer(Version latest, string current) => Version.TryParse(current, out var mine) && latest > mine;

    /// <summary>Opens the download page in the user's browser (through Explorer, so that a setup window running
    /// as administrator does not start the browser as administrator too).</summary>
    public static void OpenReleasePage() => OpenWithExplorer(ReleasePage);

    public static void OpenWithExplorer(string what)
    {
        try { Process.Start(new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), "\"" + what + "\"") { UseShellExecute = false }); }
        catch (Exception) { }
    }

    /// <summary>
    /// The scheduled check. Shows a notice when there is a newer version the user has not declined.
    /// </summary>
    /// <param name="force">Testing aid: ignore "checked recently", "remind me later", "skip" and "never".</param>
    /// <param name="asVersion">Testing aid: behave as if this version were installed.</param>
    /// <param name="preview">Testing aid: "Open" shows the window without asking for administrator rights.</param>
    public static int Check(bool force, string? asVersion, bool preview)
    {
        // One notice per signed-in user: a second start (the daily run while the icon is showing) has nothing to do.
        using var one = new Mutex(false, OneNoticeName);
        try { if (!one.WaitOne(0)) return 0; }
        catch (AbandonedMutexException) { }
        try
        {
            string current = asVersion ?? Installer.Version;
            Version? known = null;
            using (var key = Registry.CurrentUser.CreateSubKey(UserKey))
            {
                if (!force)
                {
                    if (Off(key)) return 0;
                    DateTime now = DateTime.UtcNow;
                    // Sign-in and the daily run may come close together; one question to github.com a day is enough.
                    // An unanswered version found then still gets its icon back.
                    if (Time(key, "LastCheck") is DateTime last && now - last < TimeSpan.FromHours(20) && now >= last)
                    {
                        if (!Version.TryParse(key.GetValue("LatestVersion") as string, out known) || !Wanted(key, known, current)) return 0;
                    }
                }
            }

            Application.SetHighDpiMode(HighDpiMode.SystemAware);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            using var notice = new UpdateNotice(current, force, preview, known);
            Application.Run(notice);
            return notice.ExitCode;
        }
        finally { one.ReleaseMutex(); }
    }

    public static bool Off(RegistryKey key) => key.GetValue("NoUpdateCheck") is int off && off != 0;

    /// <summary>True when this version is newer than the installed one and the user has not declined it.</summary>
    public static bool Wanted(RegistryKey key, Version latest, string current) =>
        IsNewer(latest, current) && !Off(key) && key.GetValue("SkipVersion") as string != latest.ToString()
        // Written by the notice of earlier versions ("Remind me later").
        && !(Time(key, "RemindAfter") is DateTime later && DateTime.UtcNow < later);

    public static DateTime? Time(RegistryKey k, string name) =>
        DateTime.TryParse(k.GetValue(name) as string, null, System.Globalization.DateTimeStyles.RoundtripKind, out var t) ? t.ToUniversalTime() : null;

    /// <summary>The task that runs the check for whoever is signed in. Registered by the installer.</summary>
    public static string TaskXml(string exe, string dir)
    {
        static string X(string s) => System.Security.SecurityElement.Escape(s);
        // No time limit: the process stays as long as its icon does. Parallel, so that one user's icon does not
        // stop the check for another; within one session the program itself keeps to a single notice.
        return $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo>
                <Description>Tells you when a newer version of Time Capsule Drive is available. It only shows a notice; nothing is downloaded or installed.</Description>
              </RegistrationInfo>
              <Triggers>
                <LogonTrigger><Enabled>true</Enabled><Delay>PT3M</Delay></LogonTrigger>
                <CalendarTrigger>
                  <StartBoundary>2026-01-01T13:00:00</StartBoundary>
                  <Enabled>true</Enabled>
                  <RandomDelay>PT2H</RandomDelay>
                  <ScheduleByDay><DaysInterval>1</DaysInterval></ScheduleByDay>
                </CalendarTrigger>
              </Triggers>
              <Principals>
                <Principal id="Author"><GroupId>S-1-5-32-545</GroupId><RunLevel>LeastPrivilege</RunLevel></Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>Parallel</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <AllowHardTerminate>true</AllowHardTerminate>
                <StartWhenAvailable>true</StartWhenAvailable>
                <RunOnlyIfNetworkAvailable>true</RunOnlyIfNetworkAvailable>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>7</Priority>
                <Enabled>true</Enabled>
              </Settings>
              <Actions Context="Author">
                <Exec>
                  <Command>{X(exe)}</Command>
                  <Arguments>update-check</Arguments>
                  <WorkingDirectory>{X(dir)}</WorkingDirectory>
                </Exec>
              </Actions>
            </Task>
            """;
    }
}
