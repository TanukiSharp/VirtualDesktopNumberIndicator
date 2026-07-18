using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace VirtualDesktopNumberIndicator;

/// <summary>
/// Information about the current virtual desktop state.
/// </summary>
public sealed record DesktopState(int Index, int Count, string Name);

/// <summary>
/// Watches the registry for virtual-desktop changes and raises <see cref="Changed"/>
/// whenever the active desktop, desktop count, or a desktop name changes.
/// Uses RegNotifyChangeKeyValue for instant updates plus a polling fallback.
/// </summary>
public sealed class DesktopWatcher : IDisposable
{
    // HKCU\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\VirtualDesktops -> VirtualDesktopIDs (ordered GUID blob)
    private const string VirtualDesktopsSubKey =
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\VirtualDesktops";

    // HKCU\...\Explorer\SessionInfo\<sessionId>\VirtualDesktops -> CurrentVirtualDesktop (GUID)
    private static string SessionSubKey =>
        $@"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\SessionInfo\{Process.GetCurrentProcess().SessionId}\VirtualDesktops";

    private const string DesktopsSubKey = VirtualDesktopsSubKey + @"\Desktops";

    private readonly SynchronizationContext _sync;
    private readonly System.Windows.Forms.Timer? _pollTimer;
    private Thread? _notifyThread;
    private volatile bool _disposed;
    private DesktopState? _last;

    public event Action<DesktopState>? Changed;

    public DesktopWatcher(SynchronizationContext sync)
    {
        _sync = sync;

        // Polling fallback (safety net in case a notification is missed).
        _pollTimer = new System.Windows.Forms.Timer { Interval = 1000 };
        _pollTimer.Tick += (_, _) => Poll();
    }

    public void Start()
    {
        _notifyThread = new Thread(NotifyLoop) { IsBackground = true, Name = "DesktopWatcher" };
        _notifyThread.Start();
        _pollTimer!.Start();
        Poll(); // initial read
    }

    /// <summary>Reads current state and raises the event if it changed.</summary>
    public void Poll()
    {
        if (_disposed) return;
        try
        {
            var state = Read();
            if (state is not null && !state.Equals(_last))
            {
                _last = state;
                _sync.Post(_ => Changed?.Invoke(state), null);
            }
        }
        catch
        {
            // Registry layout can vary; ignore transient read errors.
        }
    }

    private static DesktopState? Read()
    {
        Guid current = ReadCurrentDesktopId();

        Guid[] order = ReadDesktopOrder();
        int count = order.Length;

        int index = 1;
        if (current != Guid.Empty && count > 0)
        {
            int found = Array.IndexOf(order, current);
            if (found >= 0) index = found + 1;
        }
        if (count == 0) count = 1;

        string name = ReadDesktopName(current, index);
        return new DesktopState(index, count, name);
    }

    private static Guid ReadCurrentDesktopId()
    {
        // Location varies by Windows build: newer builds (25H2/26200) store
        // CurrentVirtualDesktop under the main VirtualDesktops key, older ones
        // under the per-session key. Try session first, then fall back.
        using (var sessionKey = Registry.CurrentUser.OpenSubKey(SessionSubKey))
        {
            if (sessionKey?.GetValue("CurrentVirtualDesktop") is byte[] { Length: 16 } sb)
                return new Guid(sb);
        }
        using (var mainKey = Registry.CurrentUser.OpenSubKey(VirtualDesktopsSubKey))
        {
            if (mainKey?.GetValue("CurrentVirtualDesktop") is byte[] { Length: 16 } mb)
                return new Guid(mb);
        }
        return Guid.Empty;
    }

    private static Guid[] ReadDesktopOrder()
    {
        using var key = Registry.CurrentUser.OpenSubKey(VirtualDesktopsSubKey);
        if (key?.GetValue("VirtualDesktopIDs") is byte[] blob && blob.Length >= 16)
        {
            int n = blob.Length / 16;
            var guids = new Guid[n];
            for (int i = 0; i < n; i++)
            {
                var g = new byte[16];
                Array.Copy(blob, i * 16, g, 0, 16);
                guids[i] = new Guid(g);
            }
            return guids;
        }
        return Array.Empty<Guid>();
    }

    private static string ReadDesktopName(Guid id, int index)
    {
        if (id != Guid.Empty)
        {
            using var key = Registry.CurrentUser.OpenSubKey($@"{DesktopsSubKey}\{{{id}}}");
            if (key?.GetValue("Name") is string s && !string.IsNullOrWhiteSpace(s))
                return s;
        }
        return $"Desktop {index}";
    }

    // --- RegNotifyChangeKeyValue based instant notifications ---

    private void NotifyLoop()
    {
        while (!_disposed)
        {
            try
            {
                if (!WaitForChange())
                {
                    // Key not present yet; back off briefly and retry.
                    Thread.Sleep(500);
                    continue;
                }
                Poll();
            }
            catch
            {
                Thread.Sleep(500);
            }
        }
    }

    /// <summary>Blocks until either watched key changes. Returns false if keys can't be opened.</summary>
    private bool WaitForChange()
    {
        using var sessionEvent = new ManualResetEvent(false);
        using var listEvent = new ManualResetEvent(false);

        SafeRegistryHandle? sessionKey = OpenKey(SessionSubKey);
        SafeRegistryHandle? listKey = OpenKey(VirtualDesktopsSubKey);

        try
        {
            bool any = false;
            if (sessionKey is { IsInvalid: false })
            {
                RegNotifyChangeKeyValue(sessionKey.DangerousGetHandle(), true,
                    RegNotifyFilter.LastSet, sessionEvent.SafeWaitHandle.DangerousGetHandle(), true);
                any = true;
            }
            if (listKey is { IsInvalid: false })
            {
                RegNotifyChangeKeyValue(listKey.DangerousGetHandle(), true,
                    RegNotifyFilter.LastSet | RegNotifyFilter.Name, listEvent.SafeWaitHandle.DangerousGetHandle(), true);
                any = true;
            }
            if (!any) return false;

            var handles = new WaitHandle[] { sessionEvent, listEvent };
            WaitHandle.WaitAny(handles, 2000); // wake at least every 2s as a backstop
            return true;
        }
        finally
        {
            sessionKey?.Dispose();
            listKey?.Dispose();
        }
    }

    private static SafeRegistryHandle? OpenKey(string subKey)
    {
        int result = RegOpenKeyEx(HKEY_CURRENT_USER, subKey, 0, KEY_NOTIFY, out IntPtr handle);
        if (result != 0) return null;
        return new SafeRegistryHandle(handle, ownsHandle: true);
    }

    public void Dispose()
    {
        _disposed = true;
        _pollTimer?.Stop();
        _pollTimer?.Dispose();
    }

    // --- P/Invoke ---

    private const int HKEY_CURRENT_USER = unchecked((int)0x80000001);
    private const int KEY_NOTIFY = 0x0010;

    [Flags]
    private enum RegNotifyFilter
    {
        Name = 0x00000001,
        Attributes = 0x00000002,
        LastSet = 0x00000004,
        Security = 0x00000008,
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegOpenKeyEx(int hKey, string subKey, int options, int samDesired, out IntPtr result);

    [DllImport("advapi32.dll")]
    private static extern int RegNotifyChangeKeyValue(
        IntPtr hKey, bool watchSubtree, RegNotifyFilter notifyFilter, IntPtr hEvent, bool asynchronous);

    private sealed class SafeRegistryHandle : SafeHandle
    {
        public SafeRegistryHandle(IntPtr handle, bool ownsHandle) : base(IntPtr.Zero, ownsHandle) => SetHandle(handle);
        public override bool IsInvalid => handle == IntPtr.Zero;
        protected override bool ReleaseHandle() => RegCloseKey(handle) == 0;

        [DllImport("advapi32.dll")]
        private static extern int RegCloseKey(IntPtr hKey);
    }
}
