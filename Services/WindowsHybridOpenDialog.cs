using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace FlashView.Services;

public sealed record HybridOpenResult(string? FolderPath, IReadOnlyList<string> FilePaths);

[SupportedOSPlatform("windows")]
public static class WindowsHybridOpenDialog
{
    public const string FolderPlaceholder = "[현재 폴더 전체 열기]";

    private const uint FOS_OVERWRITEPROMPT = 0x00000002;
    private const uint FOS_NOCHANGEDIR = 0x00000008;
    private const uint FOS_FORCEFILESYSTEM = 0x00000040;
    private const uint FOS_NOVALIDATE = 0x00000100;
    private const uint FOS_ALLOWMULTISELECT = 0x00000200;
    private const uint FOS_PATHMUSTEXIST = 0x00000800;
    private const uint FOS_FILEMUSTEXIST = 0x00001000;

    private const uint SIGDN_FILESYSPATH = 0x80058000;
    private const uint SFGAO_FOLDER = 0x20000000;

    private static readonly Guid CLSID_FileOpenDialog = new("DC1C5A9C-E88A-4dde-A5A1-60F82A20AEF7");
    private static readonly Guid IID_IShellItem = new("43826d1e-e718-42ee-bc55-a1e261c37bfe");

    /// <summary>
    /// Verifies COM instantiation and hybrid file+folder option configuration without opening UI.
    /// Used by automated tests.
    /// </summary>
    public static uint VerifyDialogConfiguration()
    {
        var dialogType = Type.GetTypeFromCLSID(CLSID_FileOpenDialog, throwOnError: true)!;
        var instance = (IFileOpenDialog)Activator.CreateInstance(dialogType)!;
        try
        {
            ConfigureDialog(instance, initialDirectory: null, out var eventsHandler, out uint cookie);
            if (cookie != 0)
                instance.Unadvise(cookie);
            GC.KeepAlive(eventsHandler);

            Marshal.ThrowExceptionForHR(instance.GetOptions(out uint effectiveOptions));
            return effectiveOptions;
        }
        finally
        {
            Marshal.FinalReleaseComObject(instance);
        }
    }

    public static HybridOpenResult? Show(nint ownerHwnd, string? initialDirectory)
    {
        var dialogType = Type.GetTypeFromCLSID(CLSID_FileOpenDialog, throwOnError: false);
        if (dialogType is null) return null;

        var dialog = (IFileOpenDialog?)Activator.CreateInstance(dialogType);
        if (dialog is null) return null;

        uint cookie = 0;
        DialogEventsHandler? events = null;
        try
        {
            ConfigureDialog(dialog, initialDirectory, out events, out cookie);

            int hr = dialog.Show(ownerHwnd);

            // If OnFileOk captured a folder and closed the dialog via Close(0), or user picked files:
            if (events.CapturedFiles.Count > 0)
                return new HybridOpenResult(null, events.CapturedFiles);

            if (!string.IsNullOrWhiteSpace(events.CapturedFolder) && Directory.Exists(events.CapturedFolder))
                return new HybridOpenResult(events.CapturedFolder, []);

            if (hr < 0)
                return null; // User cancelled (ERROR_CANCELLED = 0x800704C7)

            // Fallback extraction if dialog returned S_OK directly
            if (dialog.GetResults(out var resultsArray) >= 0 && resultsArray is not null)
            {
                var files = ExtractFilesFromArray(resultsArray);
                if (files.Count > 0)
                    return new HybridOpenResult(null, files);
            }

            if (dialog.GetResult(out var singleItem) >= 0 && singleItem is not null)
            {
                string? path = TryGetFileSystemPath(singleItem);
                if (!string.IsNullOrWhiteSpace(path))
                {
                    if (File.Exists(path))
                        return new HybridOpenResult(null, [path]);
                    if (Directory.Exists(path))
                        return new HybridOpenResult(path, []);
                    string? parent = Path.GetDirectoryName(path);
                    if (!string.IsNullOrWhiteSpace(parent) && Directory.Exists(parent))
                        return new HybridOpenResult(parent, []);
                }
            }

            if (dialog.GetFolder(out var folderItem) >= 0 && folderItem is not null)
            {
                string? folderPath = TryGetFileSystemPath(folderItem);
                if (!string.IsNullOrWhiteSpace(folderPath) && Directory.Exists(folderPath))
                    return new HybridOpenResult(folderPath, []);
            }

            return null;
        }
        finally
        {
            if (cookie != 0)
                dialog.Unadvise(cookie);
            GC.KeepAlive(events);
            Marshal.FinalReleaseComObject(dialog);
        }
    }

    private static void ConfigureDialog(
        IFileOpenDialog dialog,
        string? initialDirectory,
        out DialogEventsHandler eventsHandler,
        out uint cookie)
    {
        Marshal.ThrowExceptionForHR(dialog.GetOptions(out uint opts));

        uint desired = (opts | FOS_FORCEFILESYSTEM | FOS_NOCHANGEDIR | FOS_PATHMUSTEXIST | FOS_NOVALIDATE | FOS_ALLOWMULTISELECT)
                       & ~FOS_FILEMUSTEXIST
                       & ~FOS_OVERWRITEPROMPT;

        int setHr = dialog.SetOptions(desired);
        if (setHr < 0)
        {
            // Fallback without multiselect if OS build rejects multiselect + ~FILEMUSTEXIST
            desired = (opts | FOS_FORCEFILESYSTEM | FOS_NOCHANGEDIR | FOS_PATHMUSTEXIST | FOS_NOVALIDATE)
                      & ~FOS_FILEMUSTEXIST
                      & ~FOS_OVERWRITEPROMPT;
            Marshal.ThrowExceptionForHR(dialog.SetOptions(desired));
        }

        string allPatterns = string.Join(";", FolderScannerService.SupportedExtensions.Select(e => "*" + e)) + ";*.zip;*.cbz";
        var filters = new[]
        {
            new ComDlgFilterSpec { pszName = "모든 지원 이미지 · 만화 압축 (*.zip;*.cbz)", pszSpec = allPatterns },
            new ComDlgFilterSpec { pszName = "만화/압축 파일 (*.zip;*.cbz)", pszSpec = "*.zip;*.cbz" },
            new ComDlgFilterSpec { pszName = "모든 파일 (*.*)", pszSpec = "*.*" }
        };
        Marshal.ThrowExceptionForHR(dialog.SetFileTypes((uint)filters.Length, filters));
        Marshal.ThrowExceptionForHR(dialog.SetFileTypeIndex(1));
        Marshal.ThrowExceptionForHR(dialog.SetTitle("사진 또는 폴더 열기 (파일 선택 없이 '열기'를 누르면 현재 폴더가 열립니다)"));
        Marshal.ThrowExceptionForHR(dialog.SetFileName(FolderPlaceholder));

        if (!string.IsNullOrWhiteSpace(initialDirectory) && Directory.Exists(initialDirectory))
        {
            var iid = IID_IShellItem;
            if (SHCreateItemFromParsingName(initialDirectory, 0, in iid, out var folderItem) >= 0 && folderItem is not null)
            {
                dialog.SetFolder(folderItem);
                Marshal.ReleaseComObject(folderItem);
            }
        }

        eventsHandler = new DialogEventsHandler(dialog);
        if (dialog.Advise(eventsHandler, out cookie) < 0)
            cookie = 0;
    }

    private static List<string> ExtractFilesFromArray(IShellItemArray array)
    {
        var list = new List<string>();
        try
        {
            if (array.GetCount(out uint count) >= 0)
            {
                for (uint i = 0; i < count; i++)
                {
                    if (array.GetItemAt(i, out var item) >= 0 && item is not null)
                    {
                        try
                        {
                            if (item.GetAttributes(SFGAO_FOLDER, out uint attr) >= 0 && (attr & SFGAO_FOLDER) != 0)
                                continue;

                            string? path = TryGetFileSystemPath(item);
                            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                                list.Add(path);
                        }
                        finally
                        {
                            Marshal.ReleaseComObject(item);
                        }
                    }
                }
            }
        }
        finally
        {
            Marshal.ReleaseComObject(array);
        }
        return list;
    }

    private static string? TryGetFileSystemPath(IShellItem item)
    {
        if (item.GetDisplayName(SIGDN_FILESYSPATH, out nint ptr) >= 0 && ptr != 0)
        {
            try
            {
                return Marshal.PtrToStringUni(ptr);
            }
            finally
            {
                Marshal.FreeCoTaskMem(ptr);
            }
        }
        return null;
    }

    private sealed class DialogEventsHandler(IFileOpenDialog openDialog) : IFileDialogEvents
    {
        public string? CapturedFolder { get; private set; }
        public List<string> CapturedFiles { get; } = [];

        public int OnFileOk(IFileDialog pfd)
        {
            try
            {
                // 1. Check if real image file(s) are selected in the view
                if (openDialog.GetSelectedItems(out var selectedArray) >= 0 && selectedArray is not null)
                {
                    var selectedFiles = ExtractFilesFromArray(selectedArray);
                    if (selectedFiles.Count > 0)
                    {
                        // Also check that the filename box wasn't manually reset to placeholder
                        string? typed = GetCurrentFileNameText(pfd);
                        if (!string.Equals(typed, FolderPlaceholder, StringComparison.Ordinal))
                        {
                            CapturedFiles.Clear();
                            CapturedFiles.AddRange(selectedFiles);
                            return 0; // S_OK
                        }
                    }
                }

                // 2. Check if user manually typed an existing file name in the current folder
                string? currentFolder = null;
                if (pfd.GetFolder(out var folderItem) >= 0 && folderItem is not null)
                {
                    try { currentFolder = TryGetFileSystemPath(folderItem); }
                    finally { Marshal.ReleaseComObject(folderItem); }
                }

                string? fileBox = GetCurrentFileNameText(pfd);
                if (!string.IsNullOrWhiteSpace(fileBox) &&
                    !fileBox.Contains(FolderPlaceholder, StringComparison.Ordinal) &&
                    !string.IsNullOrWhiteSpace(currentFolder))
                {
                    string candidate = Path.IsPathRooted(fileBox) ? fileBox : Path.Combine(currentFolder, fileBox);
                    if (File.Exists(candidate))
                    {
                        CapturedFiles.Clear();
                        CapturedFiles.Add(candidate);
                        return 0; // S_OK
                    }
                }

                // 3. No individual photo file selected -> Open current folder directly!
                if (!string.IsNullOrWhiteSpace(currentFolder) && Directory.Exists(currentFolder))
                {
                    CapturedFolder = currentFolder;
                    pfd.Close(0);
                    return 1; // S_FALSE (already closed cleanly)
                }
            }
            catch
            {
                // Fall back to default dialog handling
            }
            return 0;
        }

        public int OnFolderChanging(IFileDialog pfd, IShellItem psiFolder) => 0;

        public int OnFolderChange(IFileDialog pfd)
        {
            try
            {
                pfd.SetFileName(FolderPlaceholder);
            }
            catch { }
            return 0;
        }

        public int OnSelectionChange(IFileDialog pfd)
        {
            try
            {
                if (openDialog.GetSelectedItems(out var selectedArray) >= 0 && selectedArray is not null)
                {
                    uint count = 0;
                    bool hasRealFile = false;
                    try
                    {
                        if (selectedArray.GetCount(out count) >= 0 && count > 0)
                        {
                            for (uint i = 0; i < count; i++)
                            {
                                if (selectedArray.GetItemAt(i, out var item) >= 0 && item is not null)
                                {
                                    try
                                    {
                                        if (item.GetAttributes(SFGAO_FOLDER, out uint attr) >= 0 && (attr & SFGAO_FOLDER) == 0)
                                        {
                                            hasRealFile = true;
                                            break;
                                        }
                                    }
                                    finally
                                    {
                                        Marshal.ReleaseComObject(item);
                                    }
                                }
                            }
                        }
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(selectedArray);
                    }

                    if (!hasRealFile && count == 0)
                    {
                        string? text = GetCurrentFileNameText(pfd);
                        if (string.IsNullOrWhiteSpace(text))
                            pfd.SetFileName(FolderPlaceholder);
                    }
                }
                else
                {
                    string? text = GetCurrentFileNameText(pfd);
                    if (string.IsNullOrWhiteSpace(text))
                        pfd.SetFileName(FolderPlaceholder);
                }
            }
            catch { }
            return 0;
        }

        public int OnShareViolation(IFileDialog pfd, IShellItem psi, out int pResponse) { pResponse = 0; return 0; }
        public int OnTypeChange(IFileDialog pfd) => 0;
        public int OnOverwrite(IFileDialog pfd, IShellItem psi, out int pResponse) { pResponse = 0; return 0; }

        private static string? GetCurrentFileNameText(IFileDialog pfd)
        {
            if (pfd.GetFileName(out nint ptr) >= 0 && ptr != 0)
            {
                try { return Marshal.PtrToStringUni(ptr)?.Trim(); }
                finally { Marshal.FreeCoTaskMem(ptr); }
            }
            return null;
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHCreateItemFromParsingName(
        [MarshalAs(UnmanagedType.LPWStr)] string pszPath,
        nint pbc,
        in Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItem? ppv);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ComDlgFilterSpec
    {
        [MarshalAs(UnmanagedType.LPWStr)] public string pszName;
        [MarshalAs(UnmanagedType.LPWStr)] public string pszSpec;
    }

    [ComImport]
    [Guid("42f85136-db7e-439c-85f1-e4075d135fc8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileDialog
    {
        [PreserveSig] int Show(nint parent);
        [PreserveSig] int SetFileTypes(uint cFileTypes, [In, MarshalAs(UnmanagedType.LPArray)] ComDlgFilterSpec[] rgFilterSpec);
        [PreserveSig] int SetFileTypeIndex(uint iFileType);
        [PreserveSig] int GetFileTypeIndex(out uint piFileType);
        [PreserveSig] int Advise([MarshalAs(UnmanagedType.Interface)] IFileDialogEvents pfde, out uint pdwCookie);
        [PreserveSig] int Unadvise(uint dwCookie);
        [PreserveSig] int SetOptions(uint fos);
        [PreserveSig] int GetOptions(out uint pfos);
        [PreserveSig] int SetDefaultFolder([MarshalAs(UnmanagedType.Interface)] IShellItem psi);
        [PreserveSig] int SetFolder([MarshalAs(UnmanagedType.Interface)] IShellItem psi);
        [PreserveSig] int GetFolder([MarshalAs(UnmanagedType.Interface)] out IShellItem? ppsi);
        [PreserveSig] int GetCurrentSelection([MarshalAs(UnmanagedType.Interface)] out IShellItem? ppsi);
        [PreserveSig] int SetFileName([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        [PreserveSig] int GetFileName(out nint pszName);
        [PreserveSig] int SetTitle([MarshalAs(UnmanagedType.LPWStr)] string pszTitle);
        [PreserveSig] int SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string pszText);
        [PreserveSig] int SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string pszLabel);
        [PreserveSig] int GetResult([MarshalAs(UnmanagedType.Interface)] out IShellItem? ppsi);
        [PreserveSig] int AddPlace([MarshalAs(UnmanagedType.Interface)] IShellItem psi, int fdap);
        [PreserveSig] int SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string pszDefaultExtension);
        [PreserveSig] int Close(int hr);
        [PreserveSig] int SetClientGuid(in Guid guid);
        [PreserveSig] int ClearClientData();
        [PreserveSig] int SetFilter(nint pFilter);
    }

    [ComImport]
    [Guid("d57c7288-d4ad-4768-be02-9d969532d960")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOpenDialog
    {
        [PreserveSig] int Show(nint parent);
        [PreserveSig] int SetFileTypes(uint cFileTypes, [In, MarshalAs(UnmanagedType.LPArray)] ComDlgFilterSpec[] rgFilterSpec);
        [PreserveSig] int SetFileTypeIndex(uint iFileType);
        [PreserveSig] int GetFileTypeIndex(out uint piFileType);
        [PreserveSig] int Advise([MarshalAs(UnmanagedType.Interface)] IFileDialogEvents pfde, out uint pdwCookie);
        [PreserveSig] int Unadvise(uint dwCookie);
        [PreserveSig] int SetOptions(uint fos);
        [PreserveSig] int GetOptions(out uint pfos);
        [PreserveSig] int SetDefaultFolder([MarshalAs(UnmanagedType.Interface)] IShellItem psi);
        [PreserveSig] int SetFolder([MarshalAs(UnmanagedType.Interface)] IShellItem psi);
        [PreserveSig] int GetFolder([MarshalAs(UnmanagedType.Interface)] out IShellItem? ppsi);
        [PreserveSig] int GetCurrentSelection([MarshalAs(UnmanagedType.Interface)] out IShellItem? ppsi);
        [PreserveSig] int SetFileName([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        [PreserveSig] int GetFileName(out nint pszName);
        [PreserveSig] int SetTitle([MarshalAs(UnmanagedType.LPWStr)] string pszTitle);
        [PreserveSig] int SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string pszText);
        [PreserveSig] int SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string pszLabel);
        [PreserveSig] int GetResult([MarshalAs(UnmanagedType.Interface)] out IShellItem? ppsi);
        [PreserveSig] int AddPlace([MarshalAs(UnmanagedType.Interface)] IShellItem psi, int fdap);
        [PreserveSig] int SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string pszDefaultExtension);
        [PreserveSig] int Close(int hr);
        [PreserveSig] int SetClientGuid(in Guid guid);
        [PreserveSig] int ClearClientData();
        [PreserveSig] int SetFilter(nint pFilter);
        [PreserveSig] int GetResults([MarshalAs(UnmanagedType.Interface)] out IShellItemArray? ppenum);
        [PreserveSig] int GetSelectedItems([MarshalAs(UnmanagedType.Interface)] out IShellItemArray? ppsai);
    }

    [ComImport]
    [Guid("973510db-7d7f-452b-8975-74a85828d354")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileDialogEvents
    {
        [PreserveSig] int OnFileOk([MarshalAs(UnmanagedType.Interface)] IFileDialog pfd);
        [PreserveSig] int OnFolderChanging([MarshalAs(UnmanagedType.Interface)] IFileDialog pfd, [MarshalAs(UnmanagedType.Interface)] IShellItem psiFolder);
        [PreserveSig] int OnFolderChange([MarshalAs(UnmanagedType.Interface)] IFileDialog pfd);
        [PreserveSig] int OnSelectionChange([MarshalAs(UnmanagedType.Interface)] IFileDialog pfd);
        [PreserveSig] int OnShareViolation([MarshalAs(UnmanagedType.Interface)] IFileDialog pfd, [MarshalAs(UnmanagedType.Interface)] IShellItem psi, out int pResponse);
        [PreserveSig] int OnTypeChange([MarshalAs(UnmanagedType.Interface)] IFileDialog pfd);
        [PreserveSig] int OnOverwrite([MarshalAs(UnmanagedType.Interface)] IFileDialog pfd, [MarshalAs(UnmanagedType.Interface)] IShellItem psi, out int pResponse);
    }

    [ComImport]
    [Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        [PreserveSig] int BindToHandler(nint pbc, in Guid bhid, in Guid riid, out nint ppv);
        [PreserveSig] int GetParent([MarshalAs(UnmanagedType.Interface)] out IShellItem? ppsi);
        [PreserveSig] int GetDisplayName(uint sigdnName, out nint ppszName);
        [PreserveSig] int GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
        [PreserveSig] int Compare([MarshalAs(UnmanagedType.Interface)] IShellItem psi, uint hint, out int piOrder);
    }

    [ComImport]
    [Guid("b63ea76d-1f85-456f-a19c-48159efa858b")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemArray
    {
        [PreserveSig] int BindToHandler(nint pbc, in Guid bhid, in Guid riid, out nint ppv);
        [PreserveSig] int GetPropertyStore(int flags, in Guid riid, out nint ppv);
        [PreserveSig] int GetPropertyDescriptionList(nint keyType, in Guid riid, out nint ppv);
        [PreserveSig] int GetAttributes(int attribFlags, uint sfgaoMask, out uint psfgaoAttribs);
        [PreserveSig] int GetCount(out uint pdwNumItems);
        [PreserveSig] int GetItemAt(uint dwIndex, [MarshalAs(UnmanagedType.Interface)] out IShellItem? ppsi);
        [PreserveSig] int EnumItems(out nint ppenumShellItems);
    }
}
