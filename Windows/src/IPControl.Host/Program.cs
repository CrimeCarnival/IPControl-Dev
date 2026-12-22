namespace IPControl.Host;

static class Program
{
    /// <summary>
    ///  The main entry point for the application.
    /// </summary>
    [STAThread]
    static void Main()
    {
        // To customize application configuration such as set high DPI settings or default font,
        // see https://aka.ms/applicationconfiguration.
        ApplicationConfiguration.Initialize();
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => HostLogger.Error("Unhandled UI exception.", e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex)
            {
                HostLogger.Error("Unhandled process exception.", ex);
            }
            else
            {
                HostLogger.Error($"Unhandled process exception: {e.ExceptionObject}");
            }
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            HostLogger.Error("Unobserved task exception.", e.Exception);
            e.SetObserved();
        };
        try { Application.Run(new Form1()); }
        finally { HostLogger.Finish(); }
    }    
}
