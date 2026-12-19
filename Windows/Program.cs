namespace LanShare;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        // An interactive scheduled task can pass Below Normal priority to the
        // capture and send threads, delaying their return from the encoder.
        using (var process = System.Diagnostics.Process.GetCurrentProcess())
        {
            if (process.PriorityClass == System.Diagnostics.ProcessPriorityClass.BelowNormal)
                process.PriorityClass = System.Diagnostics.ProcessPriorityClass.Normal;
        }
        ApplicationConfiguration.Initialize();
        Application.Run(new ShareWindow());
    }
}
