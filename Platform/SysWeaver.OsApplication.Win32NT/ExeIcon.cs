using System;
using System.Runtime.InteropServices;

namespace SysWeaver.OsApplication
{
    /// <summary>
    /// The application icon: the first icon group in the resources of the executable (the "ApplicationIcon" of the project),
    /// as window icons of any size and as a data url for the loading screen.
    /// </summary>
    static class ExeIcon
    {
        static readonly IntPtr Module = Win32.GetModuleHandleW(null);
        static readonly IntPtr Group;
        static readonly uint GroupSize;

        static ExeIcon()
        {
            try
            {
                IntPtr name = IntPtr.Zero;
                Win32.EnumResourceNamesW(Module, Win32.RT_GROUP_ICON, (h, t, n, l) =>
                {
                    //  An integer id, or a string that is only valid during the callback (kept for the process lifetime)
                    name = ((ulong)n >> 16) == 0 ? n : Marshal.StringToHGlobalUni(Marshal.PtrToStringUni(n));
                    return false;
                }, IntPtr.Zero);
                if (name == IntPtr.Zero)
                    return;
                Group = Lock(name, Win32.RT_GROUP_ICON, out GroupSize);
            }
            catch
            {
                Group = IntPtr.Zero;
            }
        }

        static IntPtr Lock(IntPtr name, IntPtr type, out uint size)
        {
            size = 0;
            var r = Win32.FindResourceW(Module, name, type);
            if (r == IntPtr.Zero)
                return IntPtr.Zero;
            var d = Win32.LoadResource(Module, r);
            if (d == IntPtr.Zero)
                return IntPtr.Zero;
            size = Win32.SizeofResource(Module, r);
            return Win32.LockResource(d);
        }

        /// <summary>
        /// Get the best icon image for a size
        /// </summary>
        static IntPtr GetImage(int size, out int id, out uint len)
        {
            id = 0;
            len = 0;
            if (Group == IntPtr.Zero)
                return IntPtr.Zero;
            id = Win32.LookupIconIdFromDirectoryEx(Group, true, size, size, 0);
            if (id == 0)
                return IntPtr.Zero;
            return Lock(new IntPtr(id), Win32.RT_ICON, out len);
        }

        /// <summary>
        /// Create an icon of a size (destroy it with DestroyIcon), the system application icon if the executable has none
        /// </summary>
        /// <param name="size">The width and height in pixels</param>
        /// <returns>The icon handle</returns>
        public static IntPtr Create(int size)
        {
            var p = GetImage(size, out var _, out var len);
            if (p != IntPtr.Zero)
            {
                var h = Win32.CreateIconFromResourceEx(p, len, true, 0x00030000, size, size, 0);
                if (h != IntPtr.Zero)
                    return h;
            }
            return Win32.LoadIconW(IntPtr.Zero, Win32.IDI_APPLICATION);
        }

        /// <summary>
        /// Get the largest icon image as a data url (png images as is, others as a .ico with that image only)
        /// </summary>
        /// <returns>The data url, null if the executable has no icon</returns>
        public static String GetDataUrl()
        {
            try
            {
                var p = GetImage(256, out var id, out var len);
                if ((p == IntPtr.Zero) || (len < 8))
                    return null;
                var img = new byte[len];
                Marshal.Copy(p, img, 0, (int)len);
                if ((img[0] == 0x89) && (img[1] == (byte)'P') && (img[2] == (byte)'N') && (img[3] == (byte)'G'))
                    return "data:image/png;base64," + Convert.ToBase64String(img);
                //  A DIB: find the entry of the group (GRPICONDIRENTRY: 14 bytes, the id last) and write a .ico with the one image
                var group = new byte[GroupSize];
                Marshal.Copy(Group, group, 0, (int)GroupSize);
                var count = BitConverter.ToUInt16(group, 4);
                for (int i = 0; i < count; ++i)
                {
                    var o = 6 + i * 14;
                    if (o + 14 > group.Length)
                        break;
                    if (BitConverter.ToUInt16(group, o + 12) != id)
                        continue;
                    var ico = new byte[22 + img.Length];
                    ico[2] = 1;
                    ico[4] = 1;
                    Array.Copy(group, o, ico, 6, 12);
                    BitConverter.GetBytes(22u).CopyTo(ico, 18);
                    img.CopyTo(ico, 22);
                    return "data:image/x-icon;base64," + Convert.ToBase64String(ico);
                }
            }
            catch
            {
            }
            return null;
        }
    }
}
