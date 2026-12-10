using Avalonia;
using Hermjoll.OS.Host;

namespace Laeradr.Workbench;

internal static class Program
{
    public static HermjollOsHostOptions StartupOsOptions { get; private set; } = new();

    [STAThread]
    public static void Main(string[] args)
    {
        StartupOsOptions = HermjollOsHostOptions.ParseCommandLine(args);
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .LogToTrace();
}
