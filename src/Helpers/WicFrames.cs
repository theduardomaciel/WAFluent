using System.Runtime.InteropServices;

namespace WhatsAppNative.Helpers;

/// <summary>
/// Animated WebP frames through WIC (Windows Imaging Component) directly, into a buffer this
/// worker owns and reuses.
///
/// The WinRT decoder hands each frame back as a freshly allocated byte array — DetachPixelData
/// detaches by contract, so there is no way to give it somewhere to write. At a sticker's shown
/// size that is a few hundred kilobytes per frame, over the 85 KB line above which the managed
/// heap keeps large objects in the big-object part, which only a full collection empties: a
/// sticker at twenty frames a second was a sticker asking the collector for a large object twenty
/// times a second, which was most of the bytes a scroll allocated and the pauses that came with
/// them.
///
/// WIC's frames answer exactly one way, measured rather than assumed: the codec's transform, at
/// the size the file draws its canvas at. This machine's codec will not scale (its closest size is
/// the file's own, whatever is asked), its frames refuse a format converter outright, and WIC's
/// scaler refuses even a bitmap over a buffer of ours. So this reads the native canvas, and
/// <see cref="AreaScale"/> takes it to the shown size — which is also a pixel-exact match for what
/// WinRT produced *before* it scaled, with only the filter differing.
///
/// Everything here is COM, released in the reverse order it was taken, on the worker thread that
/// took it. Nothing is left to a finalizer: a frame's decoder object is released as soon as the
/// frame has been copied out, and the decoder and factory when the worker ends (<see cref="Dispose"/>).
/// </summary>
internal sealed class WicFrames : IDisposable
{
    /// <summary>GENERIC_READ, for CreateDecoderFromFilename.</summary>
    private const uint GenericRead = 0x80000000;

    /// <summary>WICDecodeOptions: read every frame's metadata up front, which FrameCount needs.</summary>
    private const int CacheOnLoad = 1;

    /// <summary>WICBitmapTransformOptions: no rotation, so a frame is taken as it lies.</summary>
    private const int NoRotate = 0;

    /// <summary>32bppBGRA: the byte order and straight alpha the compositor already works in.</summary>
    private static Guid Bgra = new("6fddc324-4e03-4bfe-b185-3d77768dc90f");

    private readonly IWICImagingFactory _factory;
    private readonly IWICBitmapDecoder _decoder;
    private readonly GCHandle _pinned;
    private readonly uint _stride;
    private readonly int _size;
    private readonly int _width;
    private readonly int _height;
    private bool _disposed;

    /// <summary>Where the frame last read lies: the file's canvas, BGRA, straight alpha.</summary>
    public byte[] Pixels { get; }

    /// <summary>The canvas the file draws at, in pixels.</summary>
    public int Width => _width;
    public int Height => _height;

    /// <summary>How many frames the file holds.</summary>
    public int FrameCount { get; }

    /// <summary>What the last <see cref="Read"/> failed on, with the HRESULT — the self-test prints it.</summary>
    public string? LastError { get; private set; }

    /// <summary>Why the last <see cref="TryOpen"/> gave up — the self-test prints it.</summary>
    internal static string? LastOpenError { get; private set; }

    private WicFrames(IWICImagingFactory factory, IWICBitmapDecoder decoder, byte[] pixels, GCHandle pinned,
                      int frameCount, int width, int height)
    {
        _factory = factory;
        _decoder = decoder;
        _width = width;
        _height = height;
        _size = pixels.Length;
        _stride = (uint)(width * 4);
        Pixels = pixels;
        _pinned = pinned;
        FrameCount = frameCount;
    }

    /// <summary>
    /// Opens <paramref name="path"/> for reading frames at the size its canvas is drawn at, or null
    /// when this machine's WIC can't (no WebP codec, a file it refuses, pixels not in the format the
    /// compositor reads): the caller then keeps the WinRT decoder it had.
    /// </summary>
    public static WicFrames? TryOpen(string path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        LastOpenError = null;
        var com = Native.CoInitializeEx(IntPtr.Zero, Native.CoInitMultithreaded);
        var ownsCom = com >= 0;   // S_FALSE counts: this thread hadn't been initialized either
        IWICImagingFactory? factory = null;
        IWICBitmapDecoder? decoder = null;
        var pin = default(GCHandle);
        try
        {
            factory = (IWICImagingFactory)new WicImageFactory();
            if (factory.CreateDecoderFromFilename(path, IntPtr.Zero, GenericRead, CacheOnLoad, out decoder) < 0 || decoder is null)
                throw new InvalidOperationException("no decoder");
            if (decoder.GetFrameCount(out var count) < 0 || count == 0) throw new InvalidOperationException("no frames");

            if (decoder.GetFrame(0, out var first) < 0 || first is null) throw new InvalidOperationException("no frame 0");
            uint width, height;
            try
            {
                if (first.GetSize(out width, out height) < 0) throw new InvalidOperationException("no size");
                if (first.GetPixelFormat(out var format) < 0) throw new InvalidOperationException("no pixel format");
                if (format != Bgra) throw new InvalidOperationException($"pixels are {format}, not 32bppBGRA");
                if (first is not IWICBitmapSourceTransform) throw new InvalidOperationException("no transform");
            }
            finally
            {
                Marshal.ReleaseComObject(first);
            }

            var pixels = new byte[(int)width * (int)height * 4];
            pin = GCHandle.Alloc(pixels, GCHandleType.Pinned);
            var frames = new WicFrames(factory, decoder, pixels, pin, (int)count, (int)width, (int)height);
            // Proven, not assumed: frame 0 is read now, and a file that fails keeps the WinRT path.
            if (!frames.Read(0))
            {
                LastOpenError = frames.LastError;
                frames.Dispose();
                return null;
            }
            factory = null; decoder = null; pin = default;   // the object owns them now
            return frames;
        }
        catch (Exception e)
        {
            LastOpenError = e.Message;
            return null;
        }
        finally
        {
            if (pin.IsAllocated) pin.Free();
            if (decoder is not null) Marshal.ReleaseComObject(decoder);
            if (factory is not null) Marshal.ReleaseComObject(factory);
            if (ownsCom) Native.CoUninitialize();
        }
    }

    /// <summary>Reads frame <paramref name="index"/> into <see cref="Pixels"/>, at the file's canvas size.</summary>
    public bool Read(int index)
    {
        if (_disposed) return false;
        LastError = null;
        IWICBitmapSource? frame = null;
        try
        {
            var hr = _decoder.GetFrame((uint)index, out frame);
            if (hr < 0 || frame is null) return Fail("GetFrame", hr);
            if (frame is not IWICBitmapSourceTransform transform) return Fail("no transform", 0);
            var format = Bgra;
            hr = transform.CopyPixels(IntPtr.Zero, (uint)_width, (uint)_height, ref format, NoRotate,
                                      _stride, (uint)_size, _pinned.AddrOfPinnedObject());
            return hr >= 0 || Fail("CopyPixels", hr);
        }
        finally
        {
            if (frame is not null) Marshal.ReleaseComObject(frame);
        }
    }

    private bool Fail(string step, int hr)
    {
        LastError = $"{step} failed: 0x{hr:X8}";
        return false;
    }

    /// <summary>
    /// Lets go of every COM object, newest first. Called on the worker thread that made them, when
    /// its loop ends — never left to a finalizer, which would run on a thread that never
    /// initialized COM.
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Marshal.ReleaseComObject(_decoder);
        Marshal.ReleaseComObject(_factory);
        if (_pinned.IsAllocated) _pinned.Free();
    }

    private static class Native
    {
        internal const uint CoInitMultithreaded = 0x0;

        [DllImport("ole32.dll")]
        internal static extern int CoInitializeEx(IntPtr reserved, uint apartment);

        [DllImport("ole32.dll")]
        internal static extern void CoUninitialize();
    }

    // ───────── The sliver of WIC this needs, declared in the order its vtables are ─────────

    [ComImport, Guid("cacaf262-9370-4615-a13b-9f5539da4c0a")]
    private class WicImageFactory { }

    [ComImport, Guid("ec5ec8a9-c395-4314-9c77-54d7a935ff70"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICImagingFactory
    {
        [PreserveSig] int CreateDecoderFromFilename([MarshalAs(UnmanagedType.LPWStr)] string filename, IntPtr vendor,
                                                   uint access, int metadataOptions, out IWICBitmapDecoder? decoder);
        [PreserveSig] int CreateDecoderFromStream(IntPtr stream, IntPtr vendor, int metadataOptions, out IWICBitmapDecoder? decoder);
        [PreserveSig] int CreateDecoderFromFileHandle(IntPtr file, IntPtr vendor, int metadataOptions, out IWICBitmapDecoder? decoder);
        [PreserveSig] int CreateComponentInfo(ref Guid clsid, out IntPtr info);
        [PreserveSig] int CreateDecoder(ref Guid clsid, IntPtr vendor, out IWICBitmapDecoder? decoder);
        [PreserveSig] int CreateEncoder(ref Guid clsid, IntPtr vendor, out IntPtr encoder);
        [PreserveSig] int CreatePalette(out IntPtr palette);
        [PreserveSig] int CreateFormatConverter(out IntPtr converter);
        [PreserveSig] int CreateBitmapScaler(out IntPtr scaler);
    }

    [ComImport, Guid("9edde9e7-8dee-47ea-99df-e6faf2ed44bf"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICBitmapDecoder
    {
        [PreserveSig] int QueryCapability(IntPtr stream, out uint capability);
        [PreserveSig] int Initialize(IntPtr stream, int metadataOptions);
        [PreserveSig] int GetContainerFormat(out Guid format);
        [PreserveSig] int GetDecoderInfo(out IntPtr info);
        [PreserveSig] int CopyPalette(IntPtr palette);
        [PreserveSig] int GetMetadataQueryReader(out IntPtr reader);
        [PreserveSig] int GetPreview(out IntPtr preview);
        [PreserveSig] int GetColorContexts(uint count, IntPtr contexts, out uint actual);
        [PreserveSig] int GetThumbnail(out IntPtr thumbnail);
        [PreserveSig] int GetFrameCount(out uint count);
        [PreserveSig] int GetFrame(uint index, out IWICBitmapSource? frame);
    }

    [ComImport, Guid("00000120-a8f2-4877-ba0a-fd2b6645fb94"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICBitmapSource
    {
        [PreserveSig] int GetSize(out uint width, out uint height);
        [PreserveSig] int GetPixelFormat(out Guid format);
        [PreserveSig] int GetResolution(out double dpiX, out double dpiY);
        [PreserveSig] int CopyPalette(IntPtr palette);
        [PreserveSig] int CopyPixels(IntPtr rect, uint stride, uint size, IntPtr buffer);
    }

    /// <summary>The codec's own frame reader: the only call its WebP frames answer.</summary>
    [ComImport, Guid("3b16811b-6a43-4ec9-b713-3d5a0c13b940"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICBitmapSourceTransform
    {
        [PreserveSig] int CopyPixels(IntPtr rect, uint width, uint height, ref Guid format, int options,
                                     uint stride, uint size, IntPtr buffer);
        [PreserveSig] int GetClosestSize(ref uint width, ref uint height);
        [PreserveSig] int GetClosestPixelFormat(ref Guid format);
        [PreserveSig] int DoesSupportTransform(int options, out int supported);
    }
}
