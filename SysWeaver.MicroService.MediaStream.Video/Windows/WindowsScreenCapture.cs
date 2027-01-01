using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using FFmpeg.AutoGen.Abstractions;

namespace SysWeaver.MicroService.MediaStreamSource
{
    /// <summary>
    /// Captures a screen using desktop duplication (<see cref="ScreenDuplication"/>) and makes video pictures of it (<see cref="DxConverter"/>)
    /// </summary>
    [SupportedOSPlatform("windows10.0.17763")]
    sealed unsafe partial class WindowsScreenCapture : MediaStreamScreenCapture
    {
        public WindowsScreenCapture(void* adapter, void* output, MediaStreamScreenInfo info, MediaStreamScreen p, bool gpu)
        {
            Cursor = p.Cursor;
            Screen = ScreenDuplication.Join(adapter, output, info.Name);
            try
            {
                var d = Screen.Desc;
                InternalInfo = String.Concat(info.Name, " ", d.Width, "x", d.Height);
                Converter = new DxConverter(Screen.Device, Screen.Context, Screen.Vendor, d, p, gpu);
                Timer = CreateWaitableTimerExW(null, null, 2, 0x1F0003);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        readonly bool Cursor;
        readonly String InternalInfo;
        readonly DxConverter Converter;
        ScreenDuplication Screen;

        long PictureVersion = -1;
        long PointerVersion = -1;
        long ShapeVersion = -1;

        public override String Info => InternalInfo;
        public override int Width => Converter.Width;
        public override int Height => Converter.Height;
        public override AVBufferRef* HwFrames => Converter.HwFrames;
        public override IReadOnlyList<String> Encoders => Converter.Encoders;

        public override MediaStreamScreenChanges Wait(int timeoutMs) => Screen.Wait(ref PictureVersion, ref PointerVersion, Cursor, timeoutMs);

        public override void Render(AVFrame* to)
        {
            var s = Screen;
            lock (s.Lock)
            {
                //  Somebody else lost it since the wait: the next one tells
                var texture = s.Texture;
                if (texture == null)
                    throw new MediaStreamSourceException("The screen is gone");
                if (Cursor)
                {
                    if ((s.Pointer != null) && (ShapeVersion != s.ShapeVersion))
                    {
                        ShapeVersion = s.ShapeVersion;
                        Converter.SetPointerShape(s.Pointer, s.PointerWidth, s.PointerHeight);
                    }
                    Converter.SetPointer(s.PointerVisible, s.PointerX - 1, s.PointerY - 1);
                }
                Converter.Render(texture, to);
            }
        }

        #region Sleep

        IntPtr Timer;

        [LibraryImport("kernel32.dll")]
        private static partial IntPtr CreateWaitableTimerExW(void* security, void* name, uint flags, uint access);

        [LibraryImport("kernel32.dll")]
        private static partial int SetWaitableTimer(IntPtr timer, long* due, int period, void* callback, void* arg, int resume);

        [LibraryImport("kernel32.dll")]
        private static partial uint WaitForSingleObject(IntPtr handle, uint ms);

        [LibraryImport("kernel32.dll")]
        private static partial int CloseHandle(IntPtr handle);

        /// <summary>
        /// The normal timers have steps of 16 ms, this one is exact without changing them for the whole computer
        /// </summary>
        public override void Sleep(double ms)
        {
            var due = -(long)(ms * 10000);
            if ((due < 0) && (Timer != IntPtr.Zero) && (SetWaitableTimer(Timer, &due, 0, null, null, 0) != 0))
                WaitForSingleObject(Timer, (uint)ms + 50);
            else
                base.Sleep(ms);
        }

        #endregion//Sleep

        public override void Dispose()
        {
            Converter?.Dispose();
            var s = Screen;
            Screen = null;
            s?.Leave();
            if (Timer != IntPtr.Zero)
                CloseHandle(Timer);
            Timer = IntPtr.Zero;
        }
    }
}
