using Microsoft.Win32;

namespace VirtualDesktopNumberIndicator;

/// <summary>
/// Application context: owns the tray icon, context menu, and wires the desktop
/// watcher to icon/tooltip updates.
/// </summary>
public sealed class TrayAppContext : ApplicationContext
{
    private const string FirstRunFlag = "FirstRunShown";
    private const string SettingsKey = @"SOFTWARE\VirtualDesktopNumberIndicator";

    private readonly NotifyIcon _tray;
    private readonly IconRenderer _renderer = new();
    private readonly DesktopWatcher _watcher;
    private readonly ToolStripMenuItem _startupItem;

    public TrayAppContext()
    {
        _startupItem = new ToolStripMenuItem("Start with Windows", null, OnToggleStartup)
        {
            Checked = StartupManager.IsEnabled(),
            CheckOnClick = true,
        };

        var menu = new ContextMenuStrip();
        menu.Items.Add(_startupItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("Exit", null, (_, _) => ExitThread()));

        _tray = new NotifyIcon
        {
            Visible = true,
            ContextMenuStrip = menu,
            Text = "Virtual Desktop Indicator",
            Icon = _renderer.GetIcon(1),
        };

        _watcher = new DesktopWatcher(SynchronizationContext.Current!);
        _watcher.Changed += OnDesktopChanged;
        _watcher.Start();

        SystemEvents.SessionSwitch += OnSessionSwitch;

        MaybeShowFirstRunHint();
    }

    private void OnDesktopChanged(DesktopState state)
    {
        _tray.Icon = _renderer.GetIcon(state.Index);
        string tip = $"Desktop {state.Index}/{state.Count} — {state.Name}";
        _tray.Text = tip.Length > 63 ? tip[..63] : tip; // NotifyIcon.Text limit
    }

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason is SessionSwitchReason.SessionUnlock or SessionSwitchReason.ConsoleConnect)
            _watcher.Poll();
    }

    private void OnToggleStartup(object? sender, EventArgs e)
    {
        try
        {
            StartupManager.SetEnabled(_startupItem.Checked);
        }
        catch (Exception ex)
        {
            _startupItem.Checked = StartupManager.IsEnabled();
            MessageBox.Show($"Could not change startup setting:\n{ex.Message}",
                "Virtual Desktop Indicator", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void MaybeShowFirstRunHint()
    {
        using var key = Registry.CurrentUser.CreateSubKey(SettingsKey);
        if (key.GetValue(FirstRunFlag) is not null)
            return;
        key.SetValue(FirstRunFlag, 1);

        _tray.BalloonTipTitle = "Virtual Desktop Indicator is running";
        _tray.BalloonTipText =
            "To keep the number always visible, drag this icon from the tray overflow onto the taskbar " +
            "(or Settings ▸ Personalization ▸ Taskbar ▸ Other system tray icons). Windows will remember it.";
        _tray.BalloonTipIcon = ToolTipIcon.Info;
        _tray.ShowBalloonTip(10000);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            SystemEvents.SessionSwitch -= OnSessionSwitch;
            _watcher.Dispose();
            _tray.Visible = false;
            _tray.Dispose();
            _renderer.Dispose();
        }
        base.Dispose(disposing);
    }
}
