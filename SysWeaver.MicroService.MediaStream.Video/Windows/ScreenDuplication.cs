using System;
using System.Collections.Generic;
using System.Runtime.Versioning;
using System.Threading;

namespace SysWeaver.MicroService.MediaStreamSource
{
    /// <summary>
    /// The desktop duplication of a screen. Windows only allows one per screen in a process, so all captures of a screen share it (each has its own thread, size and speed).
    /// A single user reads the picture directly from Windows, several read a copy of it (in graphics memory).
    /// </summary>
    [SupportedOSPlatform("windows10.0.17763")]
    sealed unsafe class ScreenDuplication
    {
        #region Shared

        static readonly Dictionary<String, ScreenDuplication> All = new(StringComparer.Ordinal);

        /// <summary>
        /// Get the duplication of a screen, <see cref="Leave"/> must be called when done
        /// </summary>
        public static ScreenDuplication Join(void* adapter, void* output, String name)
        {
            lock (All)
            {
                if (All.TryGetValue(name, out var d))
                {
                    if (d.AddUser())
                        return d;
                    All.Remove(name);
                }
                d = new ScreenDuplication(adapter, output, name);
                All.Add(name, d);
                return d;
            }
        }

        public void Leave()
        {
            lock (All)
            {
                lock (Lock)
                {
                    if (--Users > 0)
                        return;
                    Lost = true;
                    Release();
                    Dx.Release(ref Context);
                    Dx.Release(ref Device);
                    Dx.Release(ref Output);
                }
                if (All.TryGetValue(Name, out var d) && (d == this))
                    All.Remove(Name);
            }
        }

        bool AddUser()
        {
            lock (Lock)
            {
                if (Lost)
                    return false;
                ++Users;
                if (Users > 2)
                    return true;
                //  From now on there must be a copy, a new duplication starts with a complete picture
                try
                {
                    Release();
                    var old = Desc;
                    Start();
                    if (Desc.Equals(old))
                        return true;
                    //  It just changed: the others have to start over too
                    --Users;
                    Lost = true;
                    Release();
                    return false;
                }
                catch
                {
                    --Users;
                    Lost = true;
                    Release();
                    throw;
                }
            }
        }

        #endregion//Shared

        ScreenDuplication(void* adapter, void* output, String name)
        {
            Name = name;
            Vendor = Dx.GetAdapterDesc(adapter).VendorId;
            Dx.AddRef(output);
            Output = output;
            try
            {
                Dx.CreateDevice(adapter, out Device, out Context);
                Start();
            }
            catch
            {
                Release();
                Dx.Release(ref Context);
                Dx.Release(ref Device);
                Dx.Release(ref Output);
                throw;
            }
        }

        readonly String Name;

        /// <summary>
        /// The PCI vendor id of the graphics card
        /// </summary>
        public readonly uint Vendor;

        /// <summary>
        /// Must be held when the picture is used
        /// </summary>
        public readonly Object Lock = new Object();

        int Users = 1;
        int Waiting;
        bool Lost;
        void* Output;
        void* Duplication;
        bool HaveFrame;
        bool First;
        void* Current;
        void* Copy;

        /// <summary>
        /// The Direct3D 11 device, valid until <see cref="Leave"/>
        /// </summary>
        public void* Device;

        /// <summary>
        /// The immediate context
        /// </summary>
        public void* Context;

        /// <summary>
        /// The size, format and rotation
        /// </summary>
        public Dx.DuplicationDesc Desc;

        /// <summary>
        /// The picture (null if there is none yet), use it with the <see cref="Lock"/> held
        /// </summary>
        public void* Texture => Copy != null ? Copy : Current;

        /// <summary>
        /// Changed when the picture is
        /// </summary>
        public long PictureVersion;

        /// <summary>
        /// Changed when the pointer has moved, is hidden or shown, or looks different
        /// </summary>
        public long PointerVersion;

        /// <summary>
        /// Changed when the pointer looks different
        /// </summary>
        public long ShapeVersion;

        /// <summary>
        /// The pointer (see <see cref="PointerShape.Get"/>), null if unknown
        /// </summary>
        public uint[] Pointer;
        public int PointerWidth;
        public int PointerHeight;
        public int PointerX;
        public int PointerY;
        public bool PointerVisible;

        void Start()
        {
            var hr = Dx.Duplicate(Output, Device, out Duplication);
            if (hr < 0)
                throw hr switch
                {
                    Dx.AccessDenied => new MediaStreamSourceException("The screen can't be captured now: the computer is locked or shows a secure prompt", "The screen is locked"),
                    Dx.SessionDisconnected => new MediaStreamSourceException("The session is disconnected", "No screen available"),
                    Dx.NotCurrentlyAvailable => new MediaStreamSourceException("Too many programs capture this screen"),
                    Dx.InvalidArgument => new MediaStreamSourceException("Something else in this process already captures the screen"),
                    Dx.Unsupported => new MediaStreamSourceException("The screen can't be captured with this graphics card (0x887A0004): on a computer with two, set the application to use the one that the screen is connected to"),
                    _ => new MediaStreamSourceException("The screen can't be captured (0x" + ((uint)hr).ToString("X8") + ")"),
                };
            Desc = Dx.GetDuplicationDesc(Duplication);
            First = true;
            //  (nobody has the picture of this one)
            ++PictureVersion;
        }

        /// <summary>
        /// As long as the frame is kept, Windows doesn't have to copy changes for us: it's released just before the next is wanted
        /// </summary>
        int ReleaseFrame()
        {
            Dx.Release(ref Current);
            if (!HaveFrame)
                return 0;
            HaveFrame = false;
            return Dx.ReleaseFrame(Duplication);
        }

        void Release()
        {
            if (Duplication != null)
                ReleaseFrame();
            Dx.Release(ref Copy);
            Dx.Release(ref Duplication);
        }

        /// <summary>
        /// Wait until something is different from what the caller knows
        /// </summary>
        /// <param name="picture">The <see cref="PictureVersion"/> that the caller has, updated</param>
        /// <param name="pointer">The <see cref="PointerVersion"/> that the caller has, updated</param>
        /// <param name="usePointer">False if the pointer doesn't matter</param>
        /// <param name="timeoutMs">The longest time to wait</param>
        public MediaStreamScreenChanges Wait(ref long picture, ref long pointer, bool usePointer, int timeoutMs)
        {
            var end = MediaStream.Now + timeoutMs;
            for (; ; )
            {
                Interlocked.Increment(ref Waiting);
                lock (Lock)
                {
                    Interlocked.Decrement(ref Waiting);
                    if (Lost)
                        return MediaStreamScreenChanges.Lost;
                    for (int i = 0; i < 2; ++i)
                    {
                        if ((Texture != null) && ((picture != PictureVersion) || (usePointer && (pointer != PointerVersion))))
                        {
                            picture = PictureVersion;
                            pointer = PointerVersion;
                            return MediaStreamScreenChanges.Changed;
                        }
                        if (i > 0)
                            break;
                        var left = (int)Math.Max(0, Math.Ceiling(end - MediaStream.Now));
                        //  (the others must get a turn)
                        if (!Acquire(Users > 1 ? Math.Min(left, 8) : left))
                        {
                            Lost = true;
                            Release();
                            return MediaStreamScreenChanges.Lost;
                        }
                    }
                }
                if (MediaStream.Now >= end)
                    return MediaStreamScreenChanges.None;
                //  (a lock isn't fair)
                if (Volatile.Read(ref Waiting) > 0)
                    Thread.Sleep(1);
            }
        }

        /// <returns>False if the screen is lost</returns>
        bool Acquire(int timeoutMs)
        {
            if (ReleaseFrame() < 0)
                return false;
            var hr = Dx.AcquireFrame(Duplication, (uint)timeoutMs, out var info, out var resource);
            if (hr == Dx.WaitTimeout)
                return true;
            if (hr < 0)
                return false;
            HaveFrame = true;
            Current = Dx.Query(resource, Dx.ITexture2D);
            Dx.Release(ref resource);
            if (Current == null)
                return false;
            if (First || (info.PresentTime != 0))
            {
                First = false;
                ++PictureVersion;
                if (Users > 1)
                {
                    if (Copy == null)
                    {
                        var rotated = (Desc.Rotation == 2) || (Desc.Rotation == 4);
                        Copy = Dx.CreateTexture(Device, new Dx.TextureDesc
                        {
                            Width = rotated ? Desc.Height : Desc.Width, Height = rotated ? Desc.Width : Desc.Height, MipLevels = 1, ArraySize = 1, Format = Desc.Format, SampleCount = 1,
                            BindFlags = Dx.BindRenderTarget | Dx.BindShaderResource,
                        });
                    }
                    Dx.Copy(Context, Copy, Current);
                }
                else
                    //  (alone again)
                    Dx.Release(ref Copy);
            }
            if (UpdatePointer(info))
                ++PointerVersion;
            return true;
        }

        Byte[] ShapeData = [];

        /// <returns>True if it looks different</returns>
        bool UpdatePointer(in Dx.FrameInfo info)
        {
            var changed = false;
            if (info.PointerShapeSize > 0)
            {
                if (ShapeData.Length < info.PointerShapeSize)
                    ShapeData = new Byte[info.PointerShapeSize];
                if (Dx.GetPointerShape(Duplication, ShapeData, out var s) >= 0)
                {
                    Pointer = PointerShape.Get(ShapeData, s.Type, (int)s.Width, (int)s.Height, (int)s.Pitch, out var h);
                    PointerWidth = (int)s.Width + 2;
                    PointerHeight = h + 2;
                    ++ShapeVersion;
                    changed = PointerVisible;
                }
            }
            if (info.MouseTime == 0)
                return changed;
            var visible = info.PointerVisible != 0;
            //  (the position is only valid when it's visible)
            changed |= visible != PointerVisible || (visible && ((info.PointerX != PointerX) || (info.PointerY != PointerY)));
            PointerVisible = visible;
            if (visible)
            {
                PointerX = info.PointerX;
                PointerY = info.PointerY;
            }
            return changed;
        }
    }
}
