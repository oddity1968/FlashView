using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace FlashView.Services;

public static class FileAssociationService
{
    private const string AppName = "FlashView";
    private const string ProgId = "FlashView.Image";
    private const string CapabilitiesPath = @"Software\FlashView\Capabilities";
    private const string RegisteredAppsPath = @"Software\RegisteredApplications";

    public static readonly string[] StandardExtensions =
        [".jpg", ".jpeg", ".jfif", ".png", ".bmp", ".gif", ".tif", ".tiff", ".ico", ".wdp", ".jxr"];

    public static readonly string[] ModernExtensions =
        [".webp", ".heic", ".heif", ".avif", ".jxl"];

    public static readonly string[] RawExtensions =
        [".cr2", ".cr3", ".nef", ".arw", ".dng", ".orf", ".rw2", ".raf", ".pef", ".srw", ".raw"];

    public static readonly string[] DesignExtensions =
        [".psd", ".tga", ".dds"];

    [DllImport("shell32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern void SHChangeNotify(uint wEventId, uint uFlags, IntPtr dwItem1, IntPtr dwItem2);

    private const uint SHCNE_ASSOCCHANGED = 0x08000000;
    private const uint SHCNF_IDLIST = 0x0000;

    public static string GetExecutablePath()
    {
        return Environment.ProcessPath
               ?? Process.GetCurrentProcess().MainModule?.FileName
               ?? throw new InvalidOperationException("실행 파일 경로를 찾을 수 없습니다.");
    }

    public static bool IsRegistered()
    {
        if (OperatingSystem.IsWindows())
            return IsRegisteredWindows();
        if (OperatingSystem.IsLinux())
            return File.Exists(GetLinuxDesktopFilePath());
        return false;
    }

    [SupportedOSPlatform("windows")]
    private static bool IsRegisteredWindows()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RegisteredAppsPath);
        return key?.GetValue(AppName) is string;
    }

    public static HashSet<string> GetRegisteredExtensions()
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!OperatingSystem.IsWindows()) return result;
        return GetRegisteredExtensionsWindows();
    }

    [SupportedOSPlatform("windows")]
    private static HashSet<string> GetRegisteredExtensionsWindows()
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var key = Registry.CurrentUser.OpenSubKey($@"{CapabilitiesPath}\FileAssociations");
        if (key is null) return result;
        foreach (string name in key.GetValueNames())
        {
            if (name.StartsWith('.')) result.Add(name);
        }
        return result;
    }

    public static bool IsContextMenuEnabled()
    {
        if (!OperatingSystem.IsWindows()) return false;
        return IsContextMenuEnabledWindows();
    }

    [SupportedOSPlatform("windows")]
    private static bool IsContextMenuEnabledWindows()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Classes\SystemFileAssociations\image\shell\FlashView");
        return key is not null;
    }

    public static void RegisterFileAssociations(IEnumerable<string> extensions)
    {
        if (OperatingSystem.IsWindows())
        {
            RegisterWindows(extensions);
        }
        else if (OperatingSystem.IsLinux())
        {
            RegisterLinuxDesktopFile();
        }
        else if (OperatingSystem.IsMacOS())
        {
            throw new PlatformNotSupportedException("macOS에서는 Finder에서 이미지 우클릭 → '정보 가져오기' → '다음으로 열기: FlashView' → '모두 변경'을 사용해 주세요.");
        }
    }

    [SupportedOSPlatform("windows")]
    private static void RegisterWindows(IEnumerable<string> extensions)
    {
        string exePath = GetExecutablePath();
        string openCommand = $"\"{exePath}\" \"%1\"";

        using (var progKey = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{ProgId}"))
        {
            progKey.SetValue("", "FlashView 이미지");
            progKey.SetValue("FriendlyTypeName", "FlashView 이미지");
        }
        using (var iconKey = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{ProgId}\DefaultIcon"))
            iconKey.SetValue("", $"\"{exePath}\",0");
        using (var cmdKey = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{ProgId}\shell\open\command"))
            cmdKey.SetValue("", openCommand);

        using (var appKey = Registry.CurrentUser.CreateSubKey(@"Software\Classes\Applications\FlashView.exe"))
            appKey.SetValue("FriendlyAppName", "FlashView");
        using (var appCmd = Registry.CurrentUser.CreateSubKey(@"Software\Classes\Applications\FlashView.exe\shell\open\command"))
            appCmd.SetValue("", openCommand);

        using (var capKey = Registry.CurrentUser.CreateSubKey(CapabilitiesPath))
        {
            capKey.SetValue("ApplicationName", "FlashView");
            capKey.SetValue("ApplicationDescription", "초고속 크로스플랫폼 사진 뷰어");
        }

        Registry.CurrentUser.DeleteSubKeyTree($@"{CapabilitiesPath}\FileAssociations", throwOnMissingSubKey: false);

        using (var assocKey = Registry.CurrentUser.CreateSubKey($@"{CapabilitiesPath}\FileAssociations"))
        using (var supportedTypes = Registry.CurrentUser.CreateSubKey(@"Software\Classes\Applications\FlashView.exe\SupportedTypes"))
        {
            foreach (string ext in extensions.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                string norm = ext.StartsWith('.') ? ext.ToLowerInvariant() : "." + ext.ToLowerInvariant();
                assocKey.SetValue(norm, ProgId);
                supportedTypes.SetValue(norm, "");

                using var openWithProgIds = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{norm}\OpenWithProgids");
                openWithProgIds.SetValue(ProgId, Array.Empty<byte>(), RegistryValueKind.None);
            }
        }

        using (var regApps = Registry.CurrentUser.CreateSubKey(RegisteredAppsPath))
            regApps.SetValue(AppName, CapabilitiesPath);

        SHChangeNotify(SHCNE_ASSOCCHANGED, SHCNF_IDLIST, IntPtr.Zero, IntPtr.Zero);
    }

    private static string GetLinuxDesktopFilePath() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".local", "share", "applications", "flashview.desktop");

    private static void RegisterLinuxDesktopFile()
    {
        string path = GetLinuxDesktopFilePath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string exe = GetExecutablePath();
        string desktop = $"""
            [Desktop Entry]
            Type=Application
            Name=FlashView
            Comment=Ultra-fast cross-platform photo viewer
            Exec="{exe}" %f
            Terminal=false
            Categories=Graphics;Viewer;
            MimeType=image/jpeg;image/png;image/gif;image/webp;image/bmp;image/tiff;image/heif;image/avif;
            """;
        File.WriteAllText(path, desktop);
        try
        {
            Process.Start(new ProcessStartInfo("update-desktop-database", Path.GetDirectoryName(path)!) { UseShellExecute = false });
        }
        catch { }
    }

    public static void SetContextMenu(bool enabled)
    {
        if (!OperatingSystem.IsWindows()) return;
        SetContextMenuWindows(enabled);
    }

    [SupportedOSPlatform("windows")]
    private static void SetContextMenuWindows(bool enabled)
    {
        const string imgShell = @"Software\Classes\SystemFileAssociations\image\shell\FlashView";
        const string dirShell = @"Software\Classes\Directory\shell\FlashView";
        const string dirBgShell = @"Software\Classes\Directory\Background\shell\FlashView";

        if (enabled)
        {
            string exePath = GetExecutablePath();
            using (var k = Registry.CurrentUser.CreateSubKey(imgShell)) { k.SetValue("", "FlashView로 보기"); k.SetValue("Icon", $"\"{exePath}\",0"); }
            using (var c = Registry.CurrentUser.CreateSubKey($@"{imgShell}\command")) c.SetValue("", $"\"{exePath}\" \"%1\"");
            using (var k = Registry.CurrentUser.CreateSubKey(dirShell)) { k.SetValue("", "FlashView로 폴더 보기"); k.SetValue("Icon", $"\"{exePath}\",0"); }
            using (var c = Registry.CurrentUser.CreateSubKey($@"{dirShell}\command")) c.SetValue("", $"\"{exePath}\" \"%1\"");
            using (var k = Registry.CurrentUser.CreateSubKey(dirBgShell)) { k.SetValue("", "FlashView로 이 폴더 보기"); k.SetValue("Icon", $"\"{exePath}\",0"); }
            using (var c = Registry.CurrentUser.CreateSubKey($@"{dirBgShell}\command")) c.SetValue("", $"\"{exePath}\" \"%V\"");
        }
        else
        {
            Registry.CurrentUser.DeleteSubKeyTree(imgShell, throwOnMissingSubKey: false);
            Registry.CurrentUser.DeleteSubKeyTree(dirShell, throwOnMissingSubKey: false);
            Registry.CurrentUser.DeleteSubKeyTree(dirBgShell, throwOnMissingSubKey: false);
        }

        SHChangeNotify(SHCNE_ASSOCCHANGED, SHCNF_IDLIST, IntPtr.Zero, IntPtr.Zero);
    }

    public static void UnregisterAll()
    {
        if (OperatingSystem.IsWindows())
            UnregisterAllWindows();
        else if (OperatingSystem.IsLinux())
        {
            string path = GetLinuxDesktopFilePath();
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [SupportedOSPlatform("windows")]
    private static void UnregisterAllWindows()
    {
        SetContextMenuWindows(false);
        using (var regApps = Registry.CurrentUser.OpenSubKey(RegisteredAppsPath, writable: true))
            regApps?.DeleteValue(AppName, throwOnMissingValue: false);
        Registry.CurrentUser.DeleteSubKeyTree(@"Software\FlashView", throwOnMissingSubKey: false);
        Registry.CurrentUser.DeleteSubKeyTree($@"Software\Classes\{ProgId}", throwOnMissingSubKey: false);
        Registry.CurrentUser.DeleteSubKeyTree(@"Software\Classes\Applications\FlashView.exe", throwOnMissingSubKey: false);
        SHChangeNotify(SHCNE_ASSOCCHANGED, SHCNF_IDLIST, IntPtr.Zero, IntPtr.Zero);
    }

    public static void OpenSystemDefaultAppsSettings()
    {
        if (OperatingSystem.IsWindows())
        {
            Process.Start(new ProcessStartInfo("ms-settings:defaultapps") { UseShellExecute = true });
        }
        else if (OperatingSystem.IsMacOS())
        {
            var psi = new ProcessStartInfo("open") { UseShellExecute = false };
            psi.ArgumentList.Add("x-apple.systempreferences:com.apple.preference.general");
            Process.Start(psi);
        }
        else if (OperatingSystem.IsLinux())
        {
            var psi = new ProcessStartInfo("gnome-control-center") { UseShellExecute = false };
            psi.ArgumentList.Add("default-apps");
            Process.Start(psi);
        }
    }
}
