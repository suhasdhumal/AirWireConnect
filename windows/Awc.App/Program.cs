namespace Awc.App;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        bool tray = args.Any(a => a.Equals("/tray", StringComparison.OrdinalIgnoreCase) || a == "--tray");

        // One AWC per user: a second start just brings the window up.
        using var mutex = new Mutex(true, @"Local\AWCAppMutex", out bool first);
        using var showEvt = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\AWCAppShow");
        if (!first)
        {
            if (!tray) showEvt.Set();
            return 0;
        }

        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm(showEvt, showNow: !tray));
        return 0;
    }
}
