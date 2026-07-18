namespace VirtualDesktopNumberIndicator;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        // Single instance guard.
        using var mutex = new Mutex(true, "VirtualDesktopNumberIndicator.SingleInstance", out bool isNew);
        if (!isNew)
            return;

        ApplicationConfiguration.Initialize();
        Application.Run(new TrayAppContext());

        GC.KeepAlive(mutex);
    }
}
