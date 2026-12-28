using System.Runtime.InteropServices;

namespace WhatsAppNative.Helpers;

/// <summary>
/// Animated WebP frames through WIC (Windows Imaging Component) directly, into buffers this
/// worker owns and reuses.
///
/// The WinRT decoder used before hands each frame back as a freshly allocated byte array —
/// DetachPixelData detaches by contract, so there is no way to give it somewhere to write. At a
/// sticker's shown size that is a few hundred kilobytes per frame, over the 85 KB line above
/// which the managed heap keeps large objects in the big-object part, which only a full
/// collection empties. A sticker at twenty frames a second was therefore a sticker asking the
/// collector for a large object twenty times a second: most of the bytes a scroll allocated, and
/// the pauses that came with them.
///
/// WIC's own interface is the part of the decoder that can write where it is told, and its frames
/// answer exactly one way: the codec's transform, at the size the file says the canvas is. It
/// will not scale (its closest size is the file's own, whatever is asked) and its frames refuse a
/// plain format converter, so this asks for the native size into a buffer of its own and scales
/// with WIC's own scaler over a bitmap that wraps that buffer — the Fant filter WinRT's
/// BitmapTransform asked for, on the same pixels, so the picture is the one WinRT drew.
///
/// Everything here is COM, released in the reverse order it was taken, on the worker thread that
/// took it. Nothing is left to a finalizer: a frame's decoder object is released as soon as the
/// frame has been copied out, and the rest when the worker ends (see <see cref="Dispose"/>).
/// </summary>
internal sealed class WicFrames : IDisposable
{
    /// <summary>GENERIC_READ, for CreateDecoderFromFilename.</summary>
    private const uint GenericRead = 0x80000000;

    /// <summary>WICDecodeOptions: read every frame's metadata up front, which FrameCount needs.</summary>
    private const int CacheOnLoad = 1;

    /// <summary>WICBitmapInterpolationModeFant, the filter WinRT's BitmapTransform uses.</summary>
    private const int Fant = 3;

    /// <summary>WICBitmapTransformOptions: no rotation, so a frame is taken as it lies.</summary>
    private const int NoRotate = 0;

    /// <summary>32bppBGRA: the byte order and straight alpha the compositor already works in.</summary>
    private static Guid Bgra = new("6fddc324-4e03-4bfe-b185-3d77768dc90f");

    private readonly IWICImagingFactory _factory;
    private readonly IWICBitmapDecoder _decoder;
    private readonly IWICBitmapSource? _bitmap;      // wraps the native-size buffer, for the scaler
    private readonly IWICBitmapScaler? _scaler;     // null when the canvas is already the shown size
    private readonly GCHandle _nativePin;
    private readonly GCHandle _shownPin;
    private readonly int _nativeSize;
    private readonly int _shownSize;
    private readonly uint _nativeStride;
    private readonly uint _shownStride;
    private readonly int _nativeWidth;
    private readonly int _nativeHeight;
    private readonly int _width;
    private readonly int _height;
    private bool _disposed;

    /// <summary>The bytes of the frame last read, at the shown size: the buffer, written in place.</summary>
    public byte[] Pixels { get; }

    /// <summary>How many frames the file holds.</summary>
    public int FrameCount { get; }

    /// <summary>What the last <see cref="Read"/> failed on, with the HRESULT — the self-test prints it.</summary>
    public string? LastError { get; private set; }

    /// <summary>Why the last <see cref="TryOpen"/> gave up — the self-test prints it.</summary>
    internal static string? LastOpenError { get; private set; }

    /// <summary>What the codec said about itself when the last open looked — the self-test prints it.</summary>
    internal static string? Probe { get; private set; }

    private WicFrames(IWICImagingFactory factory, IWICBitmapDecoder decoder, IWICBitmapSource? bitmap, IWICBitmapScaler? scaler,
                      byte[] native, GCHandle nativePin, byte[] shown, GCHandle shownPin, int frameCount,
                      int nativeWidth, int nativeHeight, int width, int height, bool scaling)
    {
        _factory = factory;
        _decoder = decoder;
        _bitmap = bitmap;
        _scaler = scaler;
        _nativeWidth = nativeWidth;
        _nativeHeight = nativeHeight;
        _width = width;
        _height = height;
        _nativeSize = scaling ? native.Length : 0;
        _shownSize = shown.Length;
        _nativeStride = (uint)(nativeWidth * 4);
        _shownStride = (uint)(width * 4);
        _nativePin = nativePin;
        _shownPin = shownPin;
        Pixels = shown;
        FrameCount = frameCount;
    }

    /// <summary>
    /// Opens <paramref name="path"/> for reading frames at <paramref name="width"/> by
    /// <paramref name="height"/>, or null when this machine's WIC can't do that (no WebP codec, a
    /// file it refuses, pixels not in the format the compositor reads): the caller then keeps the
    /// WinRT decoder it had. What the file can do is not assumed — frame 0 is read here.
    /// </summary>
    public static WicFrames? TryOpen(string path, int width, int height)
    {
        if (width <= 0 || height <= 0 || string.IsNullOrEmpty(path)) return null;
        LastOpenError = null;
        Probe = null;
        var com = Native.CoInitializeEx(IntPtr.Zero, Native.CoInitMultithreaded);
        var ownsCom = com >= 0;   // S_FALSE counts: this thread hadn't been initialized either
        IWICImagingFactory? factory = null;
        IWICBitmapDecoder? decoder = null;
        IWICBitmapSource? bitmap = null;
        IWICBitmapScaler? scaler = null;
        var nativePin = default(GCHandle);
        var shownPin = default(GCHandle);
        try
        {
            factory = (IWICImagingFactory)new WicImageFactory();
            if (factory.CreateDecoderFromFilename(path, IntPtr.Zero, GenericRead, CacheOnLoad, out decoder) < 0 || decoder is null)
                throw new InvalidOperationException("no decoder");
            if (decoder.GetFrameCount(out var count) < 0 || count == 0) throw new InvalidOperationException("no frames");

            // A frame's size is the canvas the file draws on, and the format it decodes to has to
            // be the one the compositor reads: BGRA with straight alpha.
            if (decoder.GetFrame(0, out var first) < 0 || first is null) throw new InvalidOperationException("no frame 0");
            uint nativeWidth, nativeHeight;
            try
            {
                if (first.GetSize(out nativeWidth, out nativeHeight) < 0) throw new InvalidOperationException("no size");
                if (first.GetPixelFormat(out var format) < 0) throw new InvalidOperationException("no pixel format");
                Probe = $"frame 0 is {nativeWidth}x{nativeHeight}, {Describe(format)}";
                if (format != Bgra) throw new InvalidOperationException($"pixels are {Describe(format)}, not 32bppBGRA");
            }
            finally
            {
                Marshal.ReleaseComObject(first);
            }

            var shown = new byte[width * height * 4];
            shownPin = GCHandle.Alloc(shown, GCHandleType.Pinned);
            var scaling = nativeWidth != width || nativeHeight != height;
            var native = scaling ? new byte[(int)nativeWidth * (int)nativeHeight * 4] : shown;
            if (scaling) nativePin = GCHandle.Alloc(native, GCHandleType.Pinned);

            if (scaling)
            {
                // A bitmap over the buffer the frames are read into: the scaler can read that (a
                // WebP frame can't be read in rectangles, which is what made every other path
                // fail), and it is only a wrapper, so nothing is copied twice.
                if (factory.CreateBitmapFromMemory(nativeWidth, nativeHeight, ref Bgra, (uint)(nativeWidth * 4), (uint)native.Length,
                                                   nativePin.AddrOfPinnedObject(), out bitmap) < 0 || bitmap is null)
                    throw new InvalidOperationException("no bitmap over the buffer");
                if (factory.CreateBitmapScaler(out scaler) < 0 || scaler is null) throw new InvalidOperationException("no scaler");
                var scaleHr = scaler.Initialize(bitmap, (uint)width, (uint)height, Fant);
                if (scaleHr < 0) throw new InvalidOperationException($"scaler refuses 0x{scaleHr:X8} for {nativeWidth}x{nativeHeight} to {width}x{height}");
            }

            var frames = new WicFrames(factory, decoder, bitmap, scaler, native, nativePin, shown, shownPin, (int)count,
                                       (int)nativeWidth, (int)nativeHeight, width, height, scaling);
            if (!frames.Read(0))
            {
                LastOpenError = frames.LastError;
                frames.Dispose();
                return null;
            }
            factory = null; decoder = null; bitmap = null; scaler = null;   // the object owns them now
            nativePin = default; shownPin = default;
            return frames;
        }
        catch (Exception e)
        {
            LastOpenError = e.Message;   // the self-test prints it; the app only falls back
            return null;                 // to the decoder it already had: this is a fast path
        }
        finally
        {
            if (nativePin.IsAllocated) nativePin.Free();
            if (shownPin.IsAllocated) shownPin.Free();
            if (scaler is not null) Marshal.ReleaseComObject(scaler);
            if (bitmap is not null) Marshal.ReleaseComObject(bitmap);
            if (decoder is not null) Marshal.ReleaseComObject(decoder);
            if (factory is not null) Marshal.ReleaseComObject(factory);
            if (ownsCom) Native.CoUninitialize();
        }
    }

    /// <summary>
    /// Reads frame <paramref name="index"/> into <see cref="Pixels"/>: canvas-sized, BGRA, straight
    /// alpha, scaled to the size the sticker is shown at. False when WIC refused the frame.
    /// </summary>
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
            // The codec's one trick: the whole canvas, at the size it is drawn at, straight into a
            // buffer this worker already owns — the shown one when there is no scaling to do.
            var scaled = _scaler is not null;
            hr = transform.CopyPixels(IntPtr.Zero, (uint)_nativeWidth, (uint)_nativeHeight, ref format, NoRotate,
                                      scaled ? _nativeStride : _shownStride, (uint)(scaled ? _nativeSize : _shownSize),
                                      scaled ? _nativePin.AddrOfPinnedObject() : _shownPin.AddrOfPinnedObject());
            if (hr < 0) return Fail("transform CopyPixels", hr);
            if (!scaled) return true;
            hr = _scaler.Initialize(_bitmap!, (uint)_width, (uint)_height, Fant);
            if (hr < 0) return Fail("scaler", hr);
            hr = _scaler.CopyPixels(IntPtr.Zero, _shownStride, (uint)_shownSize, _shownPin.AddrOfPinnedObject());
            return hr >= 0 || Fail("scaler CopyPixels", hr);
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

    private static string Describe(Guid format) => format == Bgra ? "32bppBGRA" : format.ToString();

    /// <summary>
    /// Lets go of every COM object, newest first. Called on the worker thread that made them,
    /// when its loop ends — never left to a finalizer, which would run on a thread that never
    /// initialized COM.
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_scaler is not null) Marshal.ReleaseComObject(_scaler);
        if (_bitmap is not null) Marshal.ReleaseComObject(_bitmap);
        Marshal.ReleaseComObject(_decoder);
        Marshal.ReleaseComObject(_factory);
        if (_nativePin.IsAllocated) _nativePin.Free();
        if (_shownPin.IsAllocated) _shownPin.Free();   // one buffer when nothing is scaled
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
        [PreserveSig] int CreateBitmapScaler(out IWICBitmapScaler? scaler);
        [PreserveSig] int CreateBitmapClipper(out IntPtr clipper);
        [PreserveSig] int CreateBitmapFlipRotator(out IntPtr rotator);
        [PreserveSig] int CreateStream(out IntPtr stream);
        [PreserveSig] int CreateColorContext(out IntPtr context);
        [PreserveSig] int CreateColorTransformer(out IntPtr transform);
        [PreserveSig] int CreateBitmap(uint width, uint height, ref Guid format, int options, out IntPtr bitmap);
        [PreserveSig] int CreateBitmapFromSource(IntPtr source, int options, out IntPtr bitmap);
        [PreserveSig] int CreateBitmapFromSourceRect(IntPtr source, uint x, uint y, uint width, uint height, out IntPtr bitmap);
        [PreserveSig] int CreateBitmapFromMemory(uint width, uint height, ref Guid format, uint stride, uint size,
                                                IntPtr buffer, out IWICBitmapSource? bitmap);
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

    [ComImport, Guid("00000302-a8f2-4877-ba0a-fd2b6645fb94"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICBitmapScaler : IWICBitmapSource
    {
        [PreserveSig] int Initialize(IWICBitmapSource source, uint width, uint height, int mode);
    }
}
