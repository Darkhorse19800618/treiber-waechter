namespace TreiberWaechter.App;

internal static class Program
{
    private const string MutexName = @"Local\TreiberWaechter.App";
    private const string ShowEventName = @"Local\TreiberWaechter.App.Anzeigen";

    [STAThread]
    private static void Main(string[] args)
    {
        // Mit Windows gestartet (Autostart): nur das Symbol im Infobereich. Von Hand gestartet: Fenster öffnen.
        var background = args.Contains("--hintergrund", StringComparer.OrdinalIgnoreCase);

        using var mutex = new Mutex(initiallyOwned: true, MutexName, out var isFirst);
        using var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        if (!isFirst)
        {
            // Läuft schon: vorhandenes Fenster nach vorne holen.
            showEvent.Set();
            return;
        }

        ApplicationConfiguration.Initialize();
        var tray = new TrayIcon(showWindow: !background);

        var listener = new Thread(() =>
        {
            while (true)
            {
                showEvent.WaitOne();
                tray.ShowWindow();
            }
        }) { IsBackground = true, Name = "Anzeigen-Signal" };
        listener.Start();

        Application.Run(tray);
    }
}
