using System;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace SysWeaver.MicroService.MediaStreamSource
{
    /// <summary>
    /// The small part of DXGI and Direct3D 11 that is needed. The methods are called by their index in the COM interfaces (dxgi.h, dxgi1_2.h, d3d11.h).
    /// </summary>
    [SupportedOSPlatform("windows10.0.17763")]
    static unsafe partial class Dx
    {
        #region Results

        public const int WaitTimeout = unchecked((int)0x887A0027);
        public const int AccessLost = unchecked((int)0x887A0026);
        public const int InvalidCall = unchecked((int)0x887A0001);
        public const int Unsupported = unchecked((int)0x887A0004);
        public const int NotCurrentlyAvailable = unchecked((int)0x887A0022);
        public const int SessionDisconnected = unchecked((int)0x887A0028);
        public const int AccessDenied = unchecked((int)0x80070005);
        public const int InvalidArgument = unchecked((int)0x80070057);

        public static void Check(int hr, String what)
        {
            if (hr < 0)
                throw new MediaStreamSourceException(String.Concat(what, " (0x", ((uint)hr).ToString("X8"), ")"));
        }

        #endregion//Results

        #region Structures

        [StructLayout(LayoutKind.Sequential)]
        public struct Rect
        {
            public int Left, Top, Right, Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct AdapterDesc
        {
            public fixed char Description[128];
            public uint VendorId, DeviceId, SubSysId, Revision;
            public nuint VideoMemory, SystemMemory, SharedMemory;
            public long Luid;
            public uint Flags;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct OutputDesc
        {
            public fixed char DeviceName[32];
            public Rect Desktop;
            public int Attached;
            public int Rotation;
            public IntPtr Monitor;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct DuplicationDesc
        {
            public uint Width, Height, RefreshNum, RefreshDen, Format, ScanLines, Scaling;
            public int Rotation;
            public int InSystemMemory;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct FrameInfo
        {
            public long PresentTime, MouseTime;
            public uint Frames;
            public int RectsCoalesced, ProtectedMasked;
            public int PointerX, PointerY, PointerVisible;
            public uint MetadataSize, PointerShapeSize;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct ShapeInfo
        {
            //  1 = monochrome, 2 = color, 4 = masked color
            public uint Type, Width, Height, Pitch;
            public int HotX, HotY;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct TextureDesc
        {
            public uint Width, Height, MipLevels, ArraySize, Format, SampleCount, SampleQuality, Usage, BindFlags, CpuFlags, MiscFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct SubresourceData
        {
            public void* Data;
            public uint Pitch, SlicePitch;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct ProcessorDesc
        {
            public uint FrameFormat, InNum, InDen, InWidth, InHeight, OutNum, OutDen, OutWidth, OutHeight, Usage;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct ProcessorCaps
        {
            public uint Device, Feature, Filter, InputFormat, AutoStream, Stereo, RateConversions, MaxInputStreams, MaxStreamStates;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct InputViewDesc
        {
            public uint FourCC, Dimension, MipSlice, ArraySlice;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct OutputViewDesc
        {
            public uint Dimension, MipSlice, FirstArraySlice, ArraySize;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct ProcessorStream
        {
            public int Enable;
            public uint OutputIndex, InputIndex, PastFrames, FutureFrames;
            public void* Past;
            public void* Input;
            public void* Future;
            public void* PastRight;
            public void* InputRight;
            public void* FutureRight;
        }

        public const uint FormatBgra = 87;
        public const uint FormatNv12 = 103;
        public const uint BindRenderTarget = 0x20;
        public const uint BindShaderResource = 8;
        public const uint UsageDefault = 0;
        public const uint UsageStaging = 3;
        public const uint CpuRead = 0x20000;

        //  D3D11_VIDEO_PROCESSOR_COLOR_SPACE
        public const uint ColorRgbFull = 0;
        public const uint ColorBt709Limited = (1 << 2) | (1 << 4);

        #endregion//Structures

        #region Interfaces

        static readonly Guid IFactory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");
        static readonly Guid IMultithread = new("9b7e4e00-342c-4106-a19f-4f2704f689f0");
        static readonly Guid IOutput1 = new("00cddea8-939b-4b83-a340-a685226666cc");
        public static readonly Guid ITexture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
        public static readonly Guid IVideoDevice = new("10ec4d5b-975a-4689-b9e4-d0aac30fe333");
        public static readonly Guid IVideoContext = new("61f21c45-3c0e-4a74-9cea-67100d9ad5e4");

        [LibraryImport("dxgi.dll")]
        private static partial int CreateDXGIFactory1(Guid* iid, void** factory);

        [LibraryImport("d3d11.dll")]
        private static partial int D3D11CreateDevice(void* adapter, int driverType, void* software, uint flags, void* levels, uint levelCount, uint sdk, void** device, int* level, void** context);

        static void* Method(void* o, int index) => (*(void***)o)[index];

        /// <summary>
        /// Release an interface and forget it
        /// </summary>
        public static void Release(ref void* o)
        {
            var p = o;
            o = null;
            if (p != null)
                ((delegate* unmanaged[Stdcall]<void*, uint>)Method(p, 2))(p);
        }

        public static void AddRef(void* o) => ((delegate* unmanaged[Stdcall]<void*, uint>)Method(o, 1))(o);

        /// <summary>
        /// Get another interface of an object, null if it isn't implemented
        /// </summary>
        public static void* Query(void* o, Guid iid)
        {
            void* r = null;
            return ((delegate* unmanaged[Stdcall]<void*, Guid*, void**, int>)Method(o, 0))(o, &iid, &r) < 0 ? null : r;
        }

        public static void* CreateFactory()
        {
            void* f = null;
            var iid = IFactory1;
            Check(CreateDXGIFactory1(&iid, &f), "Can't use DXGI");
            return f;
        }

        public static void* GetAdapter(void* factory, uint index)
        {
            void* r = null;
            return ((delegate* unmanaged[Stdcall]<void*, uint, void**, int>)Method(factory, 12))(factory, index, &r) < 0 ? null : r;
        }

        public static AdapterDesc GetAdapterDesc(void* adapter)
        {
            AdapterDesc d;
            Check(((delegate* unmanaged[Stdcall]<void*, AdapterDesc*, int>)Method(adapter, 10))(adapter, &d), "Can't read the graphics card");
            return d;
        }

        /// <summary>
        /// Get an IDXGIOutput1 of an adapter, null if there are no more
        /// </summary>
        public static void* GetOutput(void* adapter, uint index)
        {
            void* r = null;
            if (((delegate* unmanaged[Stdcall]<void*, uint, void**, int>)Method(adapter, 7))(adapter, index, &r) < 0)
                return null;
            var o = Query(r, IOutput1);
            Release(ref r);
            return o;
        }

        public static OutputDesc GetOutputDesc(void* output)
        {
            OutputDesc d;
            Check(((delegate* unmanaged[Stdcall]<void*, OutputDesc*, int>)Method(output, 7))(output, &d), "Can't read the screen");
            return d;
        }

        public static void CreateDevice(void* adapter, out void* device, out void* context)
        {
            void* d = null;
            void* c = null;
            int level;
            //  BGRA and video support, video isn't available everywhere (ex: without a graphics card)
            var hr = D3D11CreateDevice(adapter, 0, null, 0x20 | 0x800, null, 0, 7, &d, &level, &c);
            if (hr < 0)
                hr = D3D11CreateDevice(adapter, 0, null, 0x20, null, 0, 7, &d, &level, &c);
            Check(hr, "Can't use the graphics card");
            device = d;
            context = c;
            //  The encoders use the device from threads of their own (Quick Sync refuses it without this)
            var m = Query(c, IMultithread);
            if (m == null)
                m = Query(d, IMultithread);
            if (m != null)
                ((delegate* unmanaged[Stdcall]<void*, int, int>)Method(m, 5))(m, 1);
            Release(ref m);
        }

        public static int Duplicate(void* output, void* device, out void* duplication)
        {
            void* r = null;
            var hr = ((delegate* unmanaged[Stdcall]<void*, void*, void**, int>)Method(output, 22))(output, device, &r);
            duplication = r;
            return hr;
        }

        public static DuplicationDesc GetDuplicationDesc(void* dup)
        {
            DuplicationDesc d;
            ((delegate* unmanaged[Stdcall]<void*, DuplicationDesc*, void>)Method(dup, 7))(dup, &d);
            return d;
        }

        public static int AcquireFrame(void* dup, uint timeoutMs, out FrameInfo info, out void* resource)
        {
            void* r = null;
            FrameInfo i;
            var hr = ((delegate* unmanaged[Stdcall]<void*, uint, FrameInfo*, void**, int>)Method(dup, 8))(dup, timeoutMs, &i, &r);
            info = i;
            resource = r;
            return hr;
        }

        public static int GetPointerShape(void* dup, Byte[] to, out ShapeInfo info)
        {
            uint need;
            ShapeInfo i;
            fixed (Byte* p = to)
            {
                var hr = ((delegate* unmanaged[Stdcall]<void*, uint, void*, uint*, ShapeInfo*, int>)Method(dup, 11))(dup, (uint)to.Length, p, &need, &i);
                info = i;
                return hr;
            }
        }

        public static int ReleaseFrame(void* dup) => ((delegate* unmanaged[Stdcall]<void*, int>)Method(dup, 14))(dup);

        public static void* CreateTexture(void* device, TextureDesc desc, SubresourceData* data = null)
        {
            void* r = null;
            Check(((delegate* unmanaged[Stdcall]<void*, TextureDesc*, SubresourceData*, void**, int>)Method(device, 5))(device, &desc, data, &r), "Can't create a texture");
            return r;
        }

        public static void Copy(void* context, void* to, void* from)
            => ((delegate* unmanaged[Stdcall]<void*, void*, void*, void>)Method(context, 47))(context, to, from);

        /// <summary>
        /// Get the data of a staging texture, waits until the graphics card is done
        /// </summary>
        public static SubresourceData Map(void* context, void* texture)
        {
            SubresourceData d;
            Check(((delegate* unmanaged[Stdcall]<void*, void*, uint, uint, uint, SubresourceData*, int>)Method(context, 14))(context, texture, 0, 1, 0, &d), "Can't read the picture");
            return d;
        }

        public static void Unmap(void* context, void* texture)
            => ((delegate* unmanaged[Stdcall]<void*, void*, uint, void>)Method(context, 15))(context, texture, 0);

        #endregion//Interfaces

        #region Video processor

        public static int CreateEnumerator(void* videoDevice, ProcessorDesc desc, out void* enumerator)
        {
            void* r = null;
            var hr = ((delegate* unmanaged[Stdcall]<void*, ProcessorDesc*, void**, int>)Method(videoDevice, 10))(videoDevice, &desc, &r);
            enumerator = r;
            return hr;
        }

        public static ProcessorCaps GetCaps(void* enumerator)
        {
            ProcessorCaps c = default;
            ((delegate* unmanaged[Stdcall]<void*, ProcessorCaps*, int>)Method(enumerator, 9))(enumerator, &c);
            return c;
        }

        public static int CreateProcessor(void* videoDevice, void* enumerator, out void* processor)
        {
            void* r = null;
            var hr = ((delegate* unmanaged[Stdcall]<void*, void*, uint, void**, int>)Method(videoDevice, 4))(videoDevice, enumerator, 0, &r);
            processor = r;
            return hr;
        }

        public static int CreateInputView(void* videoDevice, void* texture, void* enumerator, out void* view)
        {
            var d = new InputViewDesc { Dimension = 1 };
            void* r = null;
            var hr = ((delegate* unmanaged[Stdcall]<void*, void*, void*, InputViewDesc*, void**, int>)Method(videoDevice, 8))(videoDevice, texture, enumerator, &d, &r);
            view = r;
            return hr;
        }

        public static int CreateOutputView(void* videoDevice, void* texture, uint index, void* enumerator, out void* view)
        {
            var d = new OutputViewDesc { Dimension = 2, FirstArraySlice = index, ArraySize = 1 };
            void* r = null;
            var hr = ((delegate* unmanaged[Stdcall]<void*, void*, void*, OutputViewDesc*, void**, int>)Method(videoDevice, 9))(videoDevice, texture, enumerator, &d, &r);
            view = r;
            return hr;
        }

        public static void SetOutputColor(void* videoContext, void* processor, uint color)
            => ((delegate* unmanaged[Stdcall]<void*, void*, uint*, void>)Method(videoContext, 15))(videoContext, processor, &color);

        public static void SetStreamProgressive(void* videoContext, void* processor, uint stream)
            => ((delegate* unmanaged[Stdcall]<void*, void*, uint, uint, void>)Method(videoContext, 27))(videoContext, processor, stream, 0);

        public static void SetStreamColor(void* videoContext, void* processor, uint stream, uint color)
            => ((delegate* unmanaged[Stdcall]<void*, void*, uint, uint*, void>)Method(videoContext, 28))(videoContext, processor, stream, &color);

        public static void SetStreamRects(void* videoContext, void* processor, uint stream, Rect source, Rect dest)
        {
            ((delegate* unmanaged[Stdcall]<void*, void*, uint, int, Rect*, void>)Method(videoContext, 30))(videoContext, processor, stream, 1, &source);
            ((delegate* unmanaged[Stdcall]<void*, void*, uint, int, Rect*, void>)Method(videoContext, 31))(videoContext, processor, stream, 1, &dest);
        }

        public static void SetStreamAlpha(void* videoContext, void* processor, uint stream)
            => ((delegate* unmanaged[Stdcall]<void*, void*, uint, int, float, void>)Method(videoContext, 32))(videoContext, processor, stream, 1, 1f);

        /// <summary>
        /// No automatic "improvements" (noise reduction, sharpening ..)
        /// </summary>
        public static void DisableAutoProcessing(void* videoContext, void* processor, uint stream)
            => ((delegate* unmanaged[Stdcall]<void*, void*, uint, int, void>)Method(videoContext, 37))(videoContext, processor, stream, 0);

        /// <param name="videoContext">The video context</param>
        /// <param name="processor">The processor</param>
        /// <param name="stream">The stream</param>
        /// <param name="rotation">Quarters clockwise, 0 - 3</param>
        public static void SetStreamRotation(void* videoContext, void* processor, uint stream, int rotation)
            => ((delegate* unmanaged[Stdcall]<void*, void*, uint, int, int, void>)Method(videoContext, 63))(videoContext, processor, stream, rotation != 0 ? 1 : 0, rotation);

        public static int Blt(void* videoContext, void* processor, void* outputView, ProcessorStream* streams, uint count)
            => ((delegate* unmanaged[Stdcall]<void*, void*, void*, uint, uint, ProcessorStream*, int>)Method(videoContext, 53))(videoContext, processor, outputView, 0, count, streams);

        #endregion//Video processor
    }
}
