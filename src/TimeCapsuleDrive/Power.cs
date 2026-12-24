using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace TimeCapsuleDrive;

/// <summary>
/// Tells the program when the computer is about to sleep and when it has woken up.
/// Uses the callback form of the Windows power notifications, which needs no window and therefore also works
/// in a background process started by the task scheduler. Windows 7 has no such call; there the same
/// notifications are received by a window that is never shown.
/// </summary>
static class Power
{
    const int DeviceNotifyCallback = 2, WmPowerBroadcast = 0x218;
    const uint PbtApmSuspend = 4, PbtApmResumeAutomatic = 18;

    delegate uint Callback(IntPtr context, uint type, IntPtr setting);

    [StructLayout(LayoutKind.Sequential)]
    struct Params
    {
        public Callback Callback;
        public IntPtr Context;
    }

    [DllImport("powrprof.dll", SetLastError = true)]
    static extern uint PowerRegisterSuspendResumeNotification(int flags, ref Params recipient, out IntPtr handle);

    static Callback? _keepAlive; // the delegate must outlive the registration
    static Params _params;
    static IntPtr _handle;
    static Window? _window; // a window nothing refers to is destroyed by the garbage collector

    public static void Watch(Action onSuspend, Action onResume, Action<string> log)
    {
        _keepAlive = (_, type, _) =>
        {
            try
            {
                if (type == PbtApmSuspend) { log("computer is going to sleep"); onSuspend(); }
                else if (type == PbtApmResumeAutomatic) { log("computer woke up"); onResume(); }
            }
            catch (Exception e) { log("power event: " + e.Message); }
            return 0;
        };
        _params = new Params { Callback = _keepAlive };
        try
        {
            uint err = PowerRegisterSuspendResumeNotification(DeviceNotifyCallback, ref _params, out _handle);
            if (err != 0) log("sleep notifications are not available (code " + err + ")");
        }
        catch (EntryPointNotFoundException) { WatchWithWindow(log); }
    }

    static void WatchWithWindow(Action<string> log)
    {
        var thread = new Thread(() =>
        {
            try
            {
                _window = new Window();
                _window.CreateHandle(new CreateParams()); // top level: broadcasts skip message-only windows
                Application.Run();
            }
            catch (Exception e) { log("sleep notifications are not available: " + e.Message); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    sealed class Window : NativeWindow
    {
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WmPowerBroadcast) _keepAlive!(IntPtr.Zero, (uint)m.WParam.ToInt64(), IntPtr.Zero);
            base.WndProc(ref m);
        }
    }
}
