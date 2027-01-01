using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Styling;
using FlashView.Models;

namespace FlashView;

public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = new MainWindow(Program.InitialPath);
        }

        base.OnFrameworkInitializationCompleted();
    }

    public static void ApplyTheme(AppTheme theme)
    {
        if (Current is null) return;
        Current.RequestedThemeVariant = theme == AppTheme.Light ? ThemeVariant.Light : ThemeVariant.Dark;

        var res = Current.Resources;
        if (theme == AppTheme.Light)
        {
            res["BgCanvas"] = new SolidColorBrush(Color.Parse("#F8FAFC"));
            res["BgPanel"] = new SolidColorBrush(Color.Parse("#FFFFFF"));
            res["BgPanelHover"] = new SolidColorBrush(Color.Parse("#F1F5F9"));
            res["BgPanelActive"] = new SolidColorBrush(Color.Parse("#EEF2FF"));
            res["BorderSubtle"] = new SolidColorBrush(Color.Parse("#E2E8F0"));
            res["TextPrimary"] = new SolidColorBrush(Color.Parse("#0F172A"));
            res["TextSecondary"] = new SolidColorBrush(Color.Parse("#64748B"));
            res["AccentBrush"] = new SolidColorBrush(Color.Parse("#4338CA"));
            res["DangerBrush"] = new SolidColorBrush(Color.Parse("#DC2626"));
        }
        else
        {
            res["BgCanvas"] = new SolidColorBrush(Color.Parse("#0E1117"));
            res["BgPanel"] = new SolidColorBrush(Color.Parse("#161B24"));
            res["BgPanelHover"] = new SolidColorBrush(Color.Parse("#1F2633"));
            res["BgPanelActive"] = new SolidColorBrush(Color.Parse("#252E42"));
            res["BorderSubtle"] = new SolidColorBrush(Color.Parse("#262E3D"));
            res["TextPrimary"] = new SolidColorBrush(Color.Parse("#F1F5F9"));
            res["TextSecondary"] = new SolidColorBrush(Color.Parse("#94A3B8"));
            res["AccentBrush"] = new SolidColorBrush(Color.Parse("#6366F1"));
            res["DangerBrush"] = new SolidColorBrush(Color.Parse("#EF4444"));
        }
    }
}
