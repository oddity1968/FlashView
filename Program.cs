using Avalonia;

namespace FlashView;

internal sealed class Program
{
    public static string? InitialPath { get; private set; }

    [STAThread]
    public static void Main(string[] args)
    {
        if (args.Length > 0)
            InitialPath = args[0];

        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
