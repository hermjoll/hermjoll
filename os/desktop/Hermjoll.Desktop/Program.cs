using Avalonia;
using Hermjoll.OS.Host;

namespace Hermjoll.Desktop;

internal static class Program
{
    public static HermjollOsHostOptions StartupOptions { get; private set; } = new();

    [STAThread]
    public static void Main(string[] args)
    {
        StartupOptions = HermjollOsHostOptions.ParseCommandLine(args);
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .LogToTrace();
}
