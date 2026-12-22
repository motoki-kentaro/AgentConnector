namespace AgentConnector.Tray;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        using var instanceGuard = new TraySingleInstanceGuard();
        if (!instanceGuard.IsPrimaryInstance)
            return;

        Application.SetHighDpiMode(HighDpiMode.SystemAware);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        if (SynchronizationContext.Current is not WindowsFormsSynchronizationContext)
            SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
        Application.Run(new TrayApplicationContext());
    }
}
