using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace Ni9239
{
    internal static class FolderPicker
    {
        private const int Cancelled = unchecked((int)0x800704C7);
        private const uint PickFolders = 0x20, ForceFileSystem = 0x40, PathMustExist = 0x800,
            DontAddToRecent = 0x02000000, NoChangeDirectory = 0x8;
        private const uint FileSystemPath = 0x80058000;

        internal static string Choose(IWin32Window owner, string initialDirectory, string title)
        {
            if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
                throw new InvalidOperationException("文件夹选择需要在 GUI 的 STA 线程中执行。");

            int initialized = CoInitializeEx(IntPtr.Zero, 0x2 | 0x4);
            Check(initialized);
            IFileOpenDialog dialog = null;
            IShellItem initial = null, selected = null;
            IntPtr pathPointer = IntPtr.Zero;
            try
            {
                dialog = (IFileOpenDialog)new FileOpenDialog();
                uint options;
                Check(dialog.GetOptions(out options));
                Check(dialog.SetOptions(options | PickFolders | ForceFileSystem | PathMustExist |
                    DontAddToRecent | NoChangeDirectory));
                Check(dialog.SetTitle(String.IsNullOrWhiteSpace(title) ? "选择保存目录" : title));
                Check(dialog.SetOkButtonLabel("选择文件夹"));
                Check(dialog.SetFileNameLabel("文件夹"));

                if (!String.IsNullOrWhiteSpace(initialDirectory) && Directory.Exists(initialDirectory))
                {
                    Guid itemId = typeof(IShellItem).GUID;
                    int created = SHCreateItemFromParsingName(Path.GetFullPath(initialDirectory),
                        IntPtr.Zero, ref itemId, out initial);
                    if (created >= 0 && initial != null) Check(dialog.SetFolder(initial));
                }

                int shown = dialog.Show(owner == null ? IntPtr.Zero : owner.Handle);
                if (shown == Cancelled) return null;
                Check(shown);
                Check(dialog.GetResult(out selected));
                Check(selected.GetDisplayName(FileSystemPath, out pathPointer));
                string path = Marshal.PtrToStringUni(pathPointer);
                if (String.IsNullOrWhiteSpace(path)) throw new InvalidOperationException("没有取得有效的文件夹路径。");
                return Path.GetFullPath(path);
            }
            finally
            {
                if (pathPointer != IntPtr.Zero) Marshal.FreeCoTaskMem(pathPointer);
                Release(selected); Release(initial); Release(dialog);
                CoUninitialize();
            }
        }

        private static void Check(int result) { if (result < 0) Marshal.ThrowExceptionForHR(result); }
        private static void Release(object value)
        { if (value != null && Marshal.IsComObject(value)) Marshal.ReleaseComObject(value); }

        [DllImport("ole32.dll", ExactSpelling = true)]
        private static extern int CoInitializeEx(IntPtr reserved, uint apartmentOptions);
        [DllImport("ole32.dll", ExactSpelling = true)]
        private static extern void CoUninitialize();
        [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int SHCreateItemFromParsingName([MarshalAs(UnmanagedType.LPWStr)] string path,
            IntPtr bindContext, [In] ref Guid interfaceId, [MarshalAs(UnmanagedType.Interface)] out IShellItem item);

        [ComImport, Guid("DC1C5A9C-E88A-4DDE-A5A1-60F82A20AEF7"), ClassInterface(ClassInterfaceType.None)]
        private class FileOpenDialog { }

        // Flatten inherited COM slots in their SDK order: IModalWindow, IFileDialog, IFileOpenDialog.
        // https://learn.microsoft.com/windows/win32/api/shobjidl_core/nn-shobjidl_core-ifileopendialog
        [ComImport, Guid("D57C7288-D4AD-4768-BE02-9D969532D960"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IFileOpenDialog
        {
            [PreserveSig] int Show(IntPtr owner);
            [PreserveSig] int SetFileTypes(uint count, IntPtr specifications);
            [PreserveSig] int SetFileTypeIndex(uint index);
            [PreserveSig] int GetFileTypeIndex(out uint index);
            [PreserveSig] int Advise(IntPtr events, out uint cookie);
            [PreserveSig] int Unadvise(uint cookie);
            [PreserveSig] int SetOptions(uint options);
            [PreserveSig] int GetOptions(out uint options);
            [PreserveSig] int SetDefaultFolder([MarshalAs(UnmanagedType.Interface)] IShellItem folder);
            [PreserveSig] int SetFolder([MarshalAs(UnmanagedType.Interface)] IShellItem folder);
            [PreserveSig] int GetFolder([MarshalAs(UnmanagedType.Interface)] out IShellItem folder);
            [PreserveSig] int GetCurrentSelection([MarshalAs(UnmanagedType.Interface)] out IShellItem item);
            [PreserveSig] int SetFileName([MarshalAs(UnmanagedType.LPWStr)] string name);
            [PreserveSig] int GetFileName(out IntPtr name);
            [PreserveSig] int SetTitle([MarshalAs(UnmanagedType.LPWStr)] string title);
            [PreserveSig] int SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string text);
            [PreserveSig] int SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string label);
            [PreserveSig] int GetResult([MarshalAs(UnmanagedType.Interface)] out IShellItem item);
            [PreserveSig] int AddPlace([MarshalAs(UnmanagedType.Interface)] IShellItem folder, uint placement);
            [PreserveSig] int SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string extension);
            [PreserveSig] int Close(int result);
            [PreserveSig] int SetClientGuid([In] ref Guid clientId);
            [PreserveSig] int ClearClientData();
            [PreserveSig] int SetFilter(IntPtr filter);
            [PreserveSig] int GetResults(out IntPtr items);
            [PreserveSig] int GetSelectedItems(out IntPtr items);
        }

        [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellItem
        {
            [PreserveSig] int BindToHandler(IntPtr bindContext, [In] ref Guid handlerId, [In] ref Guid interfaceId, out IntPtr handler);
            [PreserveSig] int GetParent([MarshalAs(UnmanagedType.Interface)] out IShellItem parent);
            [PreserveSig] int GetDisplayName(uint format, out IntPtr name);
            [PreserveSig] int GetAttributes(uint mask, out uint attributes);
            [PreserveSig] int Compare([MarshalAs(UnmanagedType.Interface)] IShellItem item, uint hint, out int order);
        }
    }
}
