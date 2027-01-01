using System;
using System.Collections.Generic;
using System.Runtime.Versioning;

namespace SysWeaver.MicroService.MediaStreamSource
{
    /// <summary>
    /// The screens of a Windows computer (Windows 11 / Windows Server 2022 or later), captured using desktop duplication
    /// </summary>
    public sealed unsafe class WindowsScreens : IMediaStreamScreens
    {
        static void CheckOs()
        {
            if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348))
                throw new MediaStreamSourceException("Screens can only be captured on Windows 11, Windows Server 2022 or later");
        }

        [SupportedOSPlatform("windows10.0.17763")]
        static String GetName(ref Dx.OutputDesc d)
        {
            fixed (char* n = d.DeviceName)
                return new String(n).TrimStart('\\', '.');
        }

        /// <summary>
        /// Call something for every screen
        /// </summary>
        /// <param name="use">Return true to stop. The adapter and output are released after the call</param>
        [SupportedOSPlatform("windows10.0.17763")]
        static void Enum(Func<IntPtr, IntPtr, MediaStreamScreenInfo, bool> use)
        {
            var factory = Dx.CreateFactory();
            try
            {
                int number = 0;
                for (uint a = 0; ; ++a)
                {
                    var adapter = Dx.GetAdapter(factory, a);
                    if (adapter == null)
                        return;
                    try
                    {
                        var ad = Dx.GetAdapterDesc(adapter);
                        for (uint o = 0; ; ++o)
                        {
                            var output = Dx.GetOutput(adapter, o);
                            if (output == null)
                                break;
                            try
                            {
                                var d = Dx.GetOutputDesc(output);
                                if (d.Attached == 0)
                                    continue;
                                var r = d.Desktop;
                                if (use((IntPtr)adapter, (IntPtr)output, new MediaStreamScreenInfo
                                {
                                    Number = ++number,
                                    Name = GetName(ref d),
                                    Adapter = new String(ad.Description),
                                    Width = r.Right - r.Left,
                                    Height = r.Bottom - r.Top,
                                    IsPrimary = (r.Left == 0) && (r.Top == 0),
                                }))
                                    return;
                            }
                            finally
                            {
                                Dx.Release(ref output);
                            }
                        }
                    }
                    finally
                    {
                        Dx.Release(ref adapter);
                    }
                }
            }
            finally
            {
                Dx.Release(ref factory);
            }
        }

        /// <inheritdoc/>
        public IReadOnlyList<MediaStreamScreenInfo> GetScreens()
        {
            CheckOs();
            var l = new List<MediaStreamScreenInfo>();
#pragma warning disable CA1416
            Enum((a, o, info) =>
            {
                l.Add(info);
                return false;
            });
#pragma warning restore CA1416
            return l;
        }

        /// <inheritdoc/>
        public MediaStreamScreenCapture Open(MediaStreamScreen p, bool gpu)
        {
            CheckOs();
            var want = p.Screen?.Trim();
            var any = String.IsNullOrEmpty(want);
            _ = int.TryParse(want, out var number);
            MediaStreamScreenCapture c = null;
            var count = 0;
#pragma warning disable CA1416
            Enum((a, o, info) =>
            {
                ++count;
                if (any ? !info.IsPrimary : number > 0 ? info.Number != number : !info.Name.Contains(want, StringComparison.OrdinalIgnoreCase))
                    return false;
                c = new WindowsScreenCapture((void*)a, (void*)o, info, p, gpu);
                return true;
            });
#pragma warning restore CA1416
            if (c != null)
                return c;
            if (count > 0)
                throw new MediaStreamSourceException(any ? "There is no primary screen" : "There is no screen " + want.ToQuoted());
            throw new MediaStreamSourceException(Environment.UserInteractive
                ? "This session has no screen (a disconnected remote desktop?)"
                : "A Windows service has no access to the screen: the application must run in the session of the user", "No screen available");
        }
    }
}
