using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Runtime.Versioning;

namespace SysWeaver.MicroService.MediaStreamSource
{
    /// <summary>
    /// The cameras of a Windows computer
    /// </summary>
    [SupportedOSPlatform("windows")]
    static class DirectShowDevices
    {
        [ComImport, Guid("29840822-5B84-11D0-BD3B-00A0C911CE86"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface ICreateDevEnum
        {
            [PreserveSig]
            int CreateClassEnumerator(in Guid category, out IEnumMoniker monikers, int flags);
        }

        [ComImport, Guid("55272A00-42CB-11CE-8135-00AA004BB851"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IPropertyBag
        {
            [PreserveSig]
            int Read([MarshalAs(UnmanagedType.LPWStr)] String name, [MarshalAs(UnmanagedType.Struct)] ref Object value, IntPtr errorLog);
        }

        static readonly Guid SystemDeviceEnum = new Guid("62BE5D10-60EB-11D0-BD3B-00A0C911CE86");
        static readonly Guid VideoInput = new Guid("860BB310-5D01-11D0-BD3B-00A0C911CE86");

        /// <summary>
        /// Get all cameras
        /// </summary>
        /// <returns>The id (as ffmpeg wants it) and the name</returns>
        public static (String Id, String Name)[] GetCameras()
        {
            var res = new List<(String, String)>();
            var devices = Activator.CreateInstance(Type.GetTypeFromCLSID(SystemDeviceEnum, true));
            try
            {
                //  (1 = there are none)
                if ((((ICreateDevEnum)devices).CreateClassEnumerator(VideoInput, out var all, 0) != 0) || (all == null))
                    return [];
                var item = new IMoniker[1];
                while (all.Next(1, item, IntPtr.Zero) == 0)
                {
                    var m = item[0];
                    m.GetDisplayName(null, null, out var id);
                    Object name = null;
                    var bagId = typeof(IPropertyBag).GUID;
                    try
                    {
                        m.BindToStorage(null, null, ref bagId, out var bag);
                        ((IPropertyBag)bag).Read("FriendlyName", ref name, IntPtr.Zero);
                        Marshal.ReleaseComObject(bag);
                    }
                    catch (COMException)
                    {
                        //  (a camera that was just removed)
                    }
                    Marshal.ReleaseComObject(m);
                    //  ffmpeg uses ':' as a separator, and has '_' instead in the ids
                    id = id.Replace(':', '_');
                    res.Add((id, name as String ?? id));
                }
                Marshal.ReleaseComObject(all);
            }
            finally
            {
                Marshal.ReleaseComObject(devices);
            }
            return res.ToArray();
        }
    }
}
