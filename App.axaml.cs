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
            res["BgCanvas"] = new SolidColorBrush(Color.Parse("#F3F4F8"));
            res["BgPanel"] = new SolidColorBrush(Color.Parse("#FFFFFF"));
            res["BgPanelHover"] = new SolidColorBrush(Color.Parse("#EAECEF"));
            res["BgPanelActive"] = new SolidColorBrush(Color.Parse("#DCE5F8"));
            res["BorderSubtle"] = new SolidColorBrush(Color.Parse("#D9DCE3"));
            res["TextPrimary"] = new SolidColorBrush(Color.Parse("#18181F"));
            res["TextSecondary"] = new SolidColorBrush(Color.Parse("#5B6070"));
            res["AccentBrush"] = new SolidColorBrush(Color.Parse("#2563EB"));
            res["DangerBrush"] = new SolidColorBrush(Color.Parse("#DC2626"));
        }
        else
        {
            res["BgCanvas"] = new SolidColorBrush(Color.Parse("#0C0C0F"));
            res["BgPanel"] = new SolidColorBrush(Color.Parse("#15151A"));
            res["BgPanelHover"] = new SolidColorBrush(Color.Parse("#22222B"));
            res["BgPanelActive"] = new SolidColorBrush(Color.Parse("#2B2B38"));
            res["BorderSubtle"] = new SolidColorBrush(Color.Parse("#262630"));
            res["TextPrimary"] = new SolidColorBrush(Color.Parse("#F2F2F7"));
            res["TextSecondary"] = new SolidColorBrush(Color.Parse("#9898A6"));
            res["AccentBrush"] = new SolidColorBrush(Color.Parse("#4F8CFF"));
            res["DangerBrush"] = new SolidColorBrush(Color.Parse("#FF5A5F"));
        }
    }
}
