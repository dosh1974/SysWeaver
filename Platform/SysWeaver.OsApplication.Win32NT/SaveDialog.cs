using System;
using System.IO;
using System.Runtime.InteropServices;

namespace SysWeaver.OsApplication
{
    /// <summary>
    /// The "Save as" dialog of the OS (IFileSaveDialog)
    /// </summary>
    static class SaveDialog
    {
        /// <summary>
        /// Ask where to save a file (modal to the owner window, must be called on an STA thread).
        /// The dialog starts in the given folder, else in the folder that the application last saved to (the OS remembers it per application),
        /// the first time in the folder of the suggested path.
        /// </summary>
        /// <param name="owner">The owner window</param>
        /// <param name="suggestedPath">The suggested file path (the file name is suggested, its folder is the default folder)</param>
        /// <param name="startFolder">Optional folder to start in (ex: the folder last saved to)</param>
        /// <returns>The chosen path, or null if the user cancelled</returns>
        public static String Show(IntPtr owner, String suggestedPath, String startFolder = null)
        {
            var name = Path.GetFileName(suggestedPath ?? "");
            if (String.IsNullOrWhiteSpace(name))
                name = "download";
            var folder = Path.GetDirectoryName(suggestedPath ?? "");
            var ext = Path.GetExtension(name);
            if (!String.IsNullOrEmpty(ext))
                ext = ext.Substring(1);
            var d = (IFileDialog)new FileSaveDialog();
            try
            {
                d.GetOptions(out var o);
                d.SetOptions(o | FOS_OVERWRITEPROMPT | FOS_NOCHANGEDIR | FOS_PATHMUSTEXIST | FOS_FORCEFILESYSTEM | FOS_NOREADONLYRETURN);
                var all = new COMDLG_FILTERSPEC { pszName = "All files (*.*)", pszSpec = "*.*" };
                var types = String.IsNullOrEmpty(ext)
                    ? new[] { all }
                    : new[] { new COMDLG_FILTERSPEC { pszName = GetTypeName(name, ext) + " (*." + ext + ")", pszSpec = "*." + ext }, all };
                d.SetFileTypes((uint)types.Length, types);
                d.SetFileTypeIndex(1);
                if (!String.IsNullOrEmpty(ext))
                    d.SetDefaultExtension(ext);
                d.SetFileName(name);
                var iid = typeof(IShellItem).GUID;
                if (!String.IsNullOrEmpty(folder) && Directory.Exists(folder) && (SHCreateItemFromParsingName(folder, IntPtr.Zero, ref iid, out var item) == 0))
                {
                    d.SetDefaultFolder(item);
                    Marshal.ReleaseComObject(item);
                }
                if (!String.IsNullOrEmpty(startFolder) && Directory.Exists(startFolder) && (SHCreateItemFromParsingName(startFolder, IntPtr.Zero, ref iid, out var start) == 0))
                {
                    d.SetFolder(start);
                    Marshal.ReleaseComObject(start);
                }
                var hr = d.Show(owner);
                if (hr == ERROR_CANCELLED)
                    return null;
                Marshal.ThrowExceptionForHR(hr);
                d.GetResult(out var res);
                try
                {
                    res.GetDisplayName(SIGDN_FILESYSPATH, out var p);
                    try
                    {
                        var path = Marshal.PtrToStringUni(p);
                        return String.IsNullOrEmpty(path) ? null : path;
                    }
                    finally
                    {
                        Marshal.FreeCoTaskMem(p);
                    }
                }
                finally
                {
                    Marshal.ReleaseComObject(res);
                }
            }
            finally
            {
                Marshal.ReleaseComObject(d);
            }
        }

        /// <summary>
        /// The OS name of a file type (ex: "PNG File"), from the extension only (the file need not exist)
        /// </summary>
        static String GetTypeName(String name, String ext)
        {
            var info = new SHFILEINFOW();
            if (SHGetFileInfoW(name, FILE_ATTRIBUTE_NORMAL, ref info, (uint)Marshal.SizeOf<SHFILEINFOW>(), SHGFI_TYPENAME | SHGFI_USEFILEATTRIBUTES) != IntPtr.Zero)
            {
                var t = info.szTypeName?.Trim();
                if (!String.IsNullOrEmpty(t))
                    return t;
            }
            return ext.ToUpperInvariant() + " file";
        }

        const uint FOS_OVERWRITEPROMPT = 0x2;
        const uint FOS_NOCHANGEDIR = 0x8;
        const uint FOS_FORCEFILESYSTEM = 0x40;
        const uint FOS_PATHMUSTEXIST = 0x800;
        const uint FOS_NOREADONLYRETURN = 0x8000;
        const int ERROR_CANCELLED = unchecked((int)0x800704C7);
        const uint SIGDN_FILESYSPATH = 0x80058000;

        const uint FILE_ATTRIBUTE_NORMAL = 0x80;
        const uint SHGFI_TYPENAME = 0x400;
        const uint SHGFI_USEFILEATTRIBUTES = 0x10;

        [ComImport, Guid("C0B4E2F3-BA21-4773-8DBA-335EC946EB8B")]
        class FileSaveDialog
        {
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct COMDLG_FILTERSPEC
        {
            [MarshalAs(UnmanagedType.LPWStr)]
            public String pszName;
            [MarshalAs(UnmanagedType.LPWStr)]
            public String pszSpec;
        }

        [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IShellItem
        {
            void BindToHandler(IntPtr pbc, [In] ref Guid bhid, [In] ref Guid riid, out IntPtr ppv);
            void GetParent(out IShellItem ppsi);
            void GetDisplayName(uint sigdnName, out IntPtr ppszName);
            void GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
            void Compare(IShellItem psi, uint hint, out int piOrder);
        }

        /// <summary>
        /// IFileDialog (with IModalWindow.Show first), the members up to SetDefaultExtension
        /// </summary>
        [ComImport, Guid("42F85136-DB7E-439C-85F1-E4075D135FC8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IFileDialog
        {
            [PreserveSig]
            int Show(IntPtr parent);
            void SetFileTypes(uint cFileTypes, [In, MarshalAs(UnmanagedType.LPArray)] COMDLG_FILTERSPEC[] rgFilterSpec);
            void SetFileTypeIndex(uint iFileType);
            void GetFileTypeIndex(out uint piFileType);
            void Advise(IntPtr pfde, out uint pdwCookie);
            void Unadvise(uint dwCookie);
            void SetOptions(uint fos);
            void GetOptions(out uint pfos);
            void SetDefaultFolder(IShellItem psi);
            void SetFolder(IShellItem psi);
            void GetFolder(out IShellItem ppsi);
            void GetCurrentSelection(out IShellItem ppsi);
            void SetFileName([MarshalAs(UnmanagedType.LPWStr)] String pszName);
            void GetFileName([MarshalAs(UnmanagedType.LPWStr)] out String pszName);
            void SetTitle([MarshalAs(UnmanagedType.LPWStr)] String pszTitle);
            void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] String pszText);
            void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] String pszLabel);
            void GetResult(out IShellItem ppsi);
            void AddPlace(IShellItem psi, int fdap);
            void SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] String pszDefaultExtension);
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct SHFILEINFOW
        {
            public IntPtr hIcon;
            public int iIcon;
            public uint dwAttributes;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public String szDisplayName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
            public String szTypeName;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        static extern int SHCreateItemFromParsingName(String pszPath, IntPtr pbc, [In] ref Guid riid, out IShellItem ppv);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr SHGetFileInfoW(String pszPath, uint dwFileAttributes, ref SHFILEINFOW psfi, uint cbFileInfo, uint uFlags);
    }
}
