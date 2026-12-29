using System.Runtime.InteropServices;
using HyperVManagerTray.Helpers;

namespace HyperVManagerTray.UI;

/// <summary>The Windows folder dialog, which can refuse a folder while it is open; the Windows App SDK picker
/// cannot. Neither can hide a drive.</summary>
internal static class FolderDialog
{
    /// <summary>The folder that lists the PC's drives.</summary>
    public const string ThisPc = "::{20D04FE0-3AEA-1069-A2D8-08002B30309D}";

    private const int  Ok = 0, Refused = 1, AccessDenied = unchecked((int)0x80070005), Cancelled = unchecked((int)0x800704C7);
    private const uint PickFolders = 0x20, ForceFileSystem = 0x40, DontAddToRecent = 0x02000000;
    private const uint FileSystemPath = 0x80058000;

    /// <summary>Shows the dialog on a thread of its own, so its message loop does not nest in the XAML one.</summary>
    /// <param name="start">Where to open, or This PC when that folder is gone; null leaves it to Windows.</param>
    /// <param name="refusal">Why a folder is refused, or null when it is not. May block.</param>
    /// <returns>The chosen folder, or null when nothing was chosen.</returns>
    public static Task<string?> PickAsync(nint owner, string title, string button, string? start = null,
        Func<string, string?>? refusal = null)
    {
        var result = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { result.SetResult(Pick(owner, title, button, start, refusal)); }
            catch (Exception ex) { result.SetException(ex); }
        }) { IsBackground = true, Name = "Folder dialog" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return result.Task;
    }

    private static string? Pick(nint owner, string title, string button, string? start, Func<string, string?>? refusal)
    {
        var dialog = (IFileDialog)new FileOpenDialog();
        try
        {
            dialog.GetOptions(out var options);
            dialog.SetOptions(options | PickFolders | ForceFileSystem | DontAddToRecent);
            dialog.SetTitle(title);
            dialog.SetOkButtonLabel(button);
            if (start is not null && (ItemAt(start) ?? ItemAt(ThisPc)) is { } folder) dialog.SetFolder(folder);
            if (refusal is not null) dialog.Advise(new Events(refusal), out _);

            var shown = dialog.Show(owner);
            if (shown == Cancelled) return null;
            Marshal.ThrowExceptionForHR(shown);
            dialog.GetResult(out var chosen);
            return PathOf(chosen);
        }
        finally { Marshal.FinalReleaseComObject(dialog); }
    }

    private static IShellItem? ItemAt(string path) =>
        SHCreateItemFromParsingName(path, 0, typeof(IShellItem).GUID, out var item) == Ok ? item : null;

    /// <summary>The item's path, or null for a folder without one, such as This PC.</summary>
    private static string? PathOf(IShellItem item) => item.GetDisplayName(FileSystemPath, out var path) == Ok ? path : null;

    private sealed class Events(Func<string, string?> refusal) : IFileDialogEvents
    {
        // Network paths stay open to browsing: a server on its own is no destination, but its shares are.
        public int OnFolderChanging(IFileDialog dialog, IShellItem folder) =>
            PathOf(folder) is { } path && !path.StartsWith(@"\\", StringComparison.Ordinal) && Refuse(path) ? AccessDenied : Ok;

        public int OnFileOk(IFileDialog dialog)
        {
            dialog.GetResult(out var chosen);
            return PathOf(chosen) is { } path && Refuse(path) ? Refused : Ok;
        }

        private bool Refuse(string path)
        {
            if (refusal(path) is not { } reason) return false;
            NativeMethods.Warn(reason, AppInfo.Name);
            return true;
        }

        public int OnFolderChange(IFileDialog dialog) => Ok;
        public int OnSelectionChange(IFileDialog dialog) => Ok;
        public int OnShareViolation(IFileDialog dialog, IShellItem item, out int response) { response = 0; return Ok; }
        public int OnTypeChange(IFileDialog dialog) => Ok;
        public int OnOverwrite(IFileDialog dialog, IShellItem item, out int response) { response = 0; return Ok; }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHCreateItemFromParsingName(string path, nint bindContext, in Guid interfaceId,
        [MarshalAs(UnmanagedType.Interface)] out IShellItem? item);

    [ComImport, Guid("DC1C5A9C-E88A-4DDE-A5A1-60F82A20AEF7")]
    private class FileOpenDialog;

    // Every method up to the last one called is declared, because the order is the interface. Those named
    // "Slot" are never called.
    [ComImport, Guid("42F85136-DB7E-439C-85F1-E4075D135FC8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IFileDialog
    {
        [PreserveSig] int Show(nint owner);
        void SlotSetFileTypes();
        void SlotSetFileTypeIndex();
        void SlotGetFileTypeIndex();
        void Advise(IFileDialogEvents events, out uint cookie);
        void SlotUnadvise();
        void SetOptions(uint options);
        void GetOptions(out uint options);
        void SlotSetDefaultFolder();
        void SetFolder(IShellItem folder);
        void SlotGetFolder();
        void SlotGetCurrentSelection();
        void SlotSetFileName();
        void SlotGetFileName();
        void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string title);
        void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string text);
        void SlotSetFileNameLabel();
        void GetResult(out IShellItem item);
    }

    [ComImport, Guid("973510DB-7D7F-452B-8975-74A85828D354"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IFileDialogEvents
    {
        [PreserveSig] int OnFileOk(IFileDialog dialog);
        [PreserveSig] int OnFolderChanging(IFileDialog dialog, IShellItem folder);
        [PreserveSig] int OnFolderChange(IFileDialog dialog);
        [PreserveSig] int OnSelectionChange(IFileDialog dialog);
        [PreserveSig] int OnShareViolation(IFileDialog dialog, IShellItem item, out int response);
        [PreserveSig] int OnTypeChange(IFileDialog dialog);
        [PreserveSig] int OnOverwrite(IFileDialog dialog, IShellItem item, out int response);
    }

    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IShellItem
    {
        void SlotBindToHandler();
        void SlotGetParent();
        [PreserveSig] int GetDisplayName(uint form, [MarshalAs(UnmanagedType.LPWStr)] out string? name);
    }
}
