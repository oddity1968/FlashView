using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace FlashView.Services;

public static class FileOperationService
{
    #region Windows P/Invoke

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCT
    {
        public IntPtr hwnd;
        public uint wFunc;
        public string pFrom;
        public string? pTo;
        public ushort fFlags;
        public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperation(ref SHFILEOPSTRUCT lpFileOp);

    private const uint FO_DELETE = 0x0003;
    private const ushort FOF_ALLOWUNDO = 0x0040;
    private const ushort FOF_NOCONFIRMATION = 0x0010;
    private const ushort FOF_SILENT = 0x0004;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SystemParametersInfo(int uAction, int uParam, string lpvParam, int fuWinIni);

    private const int SPI_SETDESKWALLPAPER = 0x0014;
    private const int SPIF_UPDATEINIFILE = 0x01;
    private const int SPIF_SENDCHANGE = 0x02;

    #endregion

    public static void DeleteToRecycleBin(string filePath)
    {
        if (OperatingSystem.IsWindows())
        {
            var op = new SHFILEOPSTRUCT
            {
                wFunc = FO_DELETE,
                pFrom = filePath + "\0\0",
                fFlags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT
            };
            int res = SHFileOperation(ref op);
            if (res != 0)
                throw new IOException($"휴지통 이동 실패 (오류 코드: {res})");
            return;
        }

        if (OperatingSystem.IsMacOS())
        {
            string trashDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".Trash");
            Directory.CreateDirectory(trashDir);
            string dest = GetUniqueDestinationPath(trashDir, Path.GetFileName(filePath));
            File.Move(filePath, dest);
            return;
        }

        // Linux: try `gio trash`, fallback to FreeDesktop Trash folder
        try
        {
            var psi = new ProcessStartInfo("gio") { UseShellExecute = false, CreateNoWindow = true };
            psi.ArgumentList.Add("trash");
            psi.ArgumentList.Add(filePath);
            using var p = Process.Start(psi);
            p?.WaitForExit(3000);
            if (!File.Exists(filePath)) return;
        }
        catch { }

        string linuxTrash = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".local", "share", "Trash", "files");
        Directory.CreateDirectory(linuxTrash);
        File.Move(filePath, GetUniqueDestinationPath(linuxTrash, Path.GetFileName(filePath)));
    }

    public static void RevealInFileManager(string filePath)
    {
        if (OperatingSystem.IsWindows())
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{filePath}\"") { UseShellExecute = true });
        }
        else if (OperatingSystem.IsMacOS())
        {
            var psi = new ProcessStartInfo("open") { UseShellExecute = false };
            psi.ArgumentList.Add("-R");
            psi.ArgumentList.Add(filePath);
            Process.Start(psi);
        }
        else
        {
            string dir = Path.GetDirectoryName(filePath) ?? "/";
            var psi = new ProcessStartInfo("xdg-open") { UseShellExecute = false };
            psi.ArgumentList.Add(dir);
            Process.Start(psi);
        }
    }

    public static void SetAsDesktopWallpaper(string imagePath)
    {
        if (OperatingSystem.IsWindows())
        {
            if (!SystemParametersInfo(SPI_SETDESKWALLPAPER, 0, imagePath, SPIF_UPDATEINIFILE | SPIF_SENDCHANGE))
                throw new InvalidOperationException("바탕 화면 배경을 변경할 수 없습니다.");
            return;
        }

        if (OperatingSystem.IsMacOS())
        {
            string escaped = imagePath.Replace("\\", "\\\\").Replace("\"", "\\\"");
            var psi = new ProcessStartInfo("osascript") { UseShellExecute = false };
            psi.ArgumentList.Add("-e");
            psi.ArgumentList.Add($"tell application \"Finder\" to set desktop picture to POSIX file \"{escaped}\"");
            Process.Start(psi);
            return;
        }

        // Linux (GNOME)
        string uri = new Uri(imagePath).AbsoluteUri;
        var linuxPsi = new ProcessStartInfo("gsettings") { UseShellExecute = false };
        linuxPsi.ArgumentList.Add("set");
        linuxPsi.ArgumentList.Add("org.gnome.desktop.background");
        linuxPsi.ArgumentList.Add("picture-uri");
        linuxPsi.ArgumentList.Add(uri);
        Process.Start(linuxPsi);
    }

    public static string MoveFile(string sourcePath, string destinationFolder)
    {
        Directory.CreateDirectory(destinationFolder);
        string destPath = GetUniqueDestinationPath(destinationFolder, Path.GetFileName(sourcePath));
        File.Move(sourcePath, destPath);
        return destPath;
    }

    public static string CopyFile(string sourcePath, string destinationFolder)
    {
        Directory.CreateDirectory(destinationFolder);
        string destPath = GetUniqueDestinationPath(destinationFolder, Path.GetFileName(sourcePath));
        File.Copy(sourcePath, destPath);
        return destPath;
    }

    public static string RenameFile(string sourcePath, string newFileName)
    {
        string dir = Path.GetDirectoryName(sourcePath) ?? throw new InvalidOperationException("Invalid path");
        string destPath = Path.Combine(dir, newFileName);
        if (File.Exists(destPath))
            throw new IOException($"이미 같은 이름의 파일이 존재합니다: {newFileName}");
        File.Move(sourcePath, destPath);
        return destPath;
    }

    private static string GetUniqueDestinationPath(string folder, string fileName)
    {
        string destPath = Path.Combine(folder, fileName);
        if (!File.Exists(destPath)) return destPath;

        string name = Path.GetFileNameWithoutExtension(fileName);
        string ext = Path.GetExtension(fileName);
        int counter = 1;
        while (File.Exists(destPath))
        {
            destPath = Path.Combine(folder, $"{name} ({counter++}){ext}");
        }
        return destPath;
    }
}
