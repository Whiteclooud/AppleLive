using System.Runtime.InteropServices;
using AppleLive.Core.Domain;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;

namespace AppleLive.App.Controls;

/// <summary>
/// Airspace-free libmpv video surface rendered directly into an Avalonia WriteableBitmap.
/// Loads libmpv-2.dll dynamically from the EngineManager-resolved path.
/// </summary>
public sealed class LibMpvVideoView : Control, IDisposable
{
    private const int MpvFormatInt64 = 4;
    private const int MpvEventIdShutdown = 1;
    private const int MpvEventIdStartFile = 6;
    private const int MpvEventIdEndFile = 7;
    private const int MpvEventIdVideoReconfig = 17;
    private const int MpvEndFileReasonEof = 0;
    private const int MpvEndFileReasonError = 4;

    private const int MpvRenderParamInvalid = 0;
    private const int MpvRenderParamApiType = 1;
    private const int MpvRenderParamBlockForTargetTime = 12;
    private const int MpvRenderParamSwSize = 17;
    private const int MpvRenderParamSwFormat = 18;
    private const int MpvRenderParamSwStride = 19;
    private const int MpvRenderParamSwPointer = 20;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr MpvCreateFn();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int MpvSetOptionStringFn(IntPtr ctx, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, [MarshalAs(UnmanagedType.LPUTF8Str)] string data);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int MpvInitializeFn(IntPtr ctx);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int MpvCommandFn(IntPtr ctx, IntPtr[] args);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int MpvSetPropertyStringFn(IntPtr ctx, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, [MarshalAs(UnmanagedType.LPUTF8Str)] string data);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int MpvGetPropertyInt64Fn(IntPtr ctx, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int format, out long data);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr MpvGetPropertyStringFn(IntPtr ctx, [MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void MpvFreeFn(IntPtr data);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr MpvWaitEventFn(IntPtr ctx, double timeoutSeconds);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void MpvTerminateDestroyFn(IntPtr ctx);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void MpvWakeupFn(IntPtr ctx);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr MpvErrorStringFn(int error);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int MpvRenderContextCreateFn(out IntPtr res, IntPtr mpv, [In] MpvRenderParam[] parameters);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void MpvRenderUpdateFn(IntPtr callbackCtx);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void MpvRenderContextSetUpdateCallbackFn(IntPtr ctx, MpvRenderUpdateFn callback, IntPtr callbackCtx);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate ulong MpvRenderContextUpdateFn(IntPtr ctx);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int MpvRenderContextRenderFn(IntPtr ctx, [In] MpvRenderParam[] parameters);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void MpvRenderContextReportSwapFn(IntPtr ctx);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void MpvRenderContextFreeFn(IntPtr ctx);

    [StructLayout(LayoutKind.Sequential)]
    private struct MpvRenderParam
    {
        public int Type;
        public IntPtr Data;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MpvEvent
    {
        public int EventId;
        public int Error;
        public ulong ReplyUserData;
        public IntPtr Data;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MpvEventEndFile
    {
        public int Reason;
        public int Error;
    }

    private sealed class NativeMpvApi
    {
        public readonly string DllPath;
        public readonly IntPtr Handle;
        public readonly MpvCreateFn Create;
        public readonly MpvSetOptionStringFn SetOptionString;
        public readonly MpvInitializeFn Initialize;
        public readonly MpvCommandFn Command;
        public readonly MpvSetPropertyStringFn SetPropertyString;
        public readonly MpvGetPropertyInt64Fn GetPropertyInt64;
        public readonly MpvGetPropertyStringFn GetPropertyString;
        public readonly MpvFreeFn Free;
        public readonly MpvWaitEventFn WaitEvent;
        public readonly MpvTerminateDestroyFn TerminateDestroy;
        public readonly MpvWakeupFn Wakeup;
        public readonly MpvErrorStringFn ErrorString;
        public readonly MpvRenderContextCreateFn RenderContextCreate;
        public readonly MpvRenderContextSetUpdateCallbackFn RenderContextSetUpdateCallback;
        public readonly MpvRenderContextUpdateFn RenderContextUpdate;
        public readonly MpvRenderContextRenderFn RenderContextRender;
        public readonly MpvRenderContextReportSwapFn RenderContextReportSwap;
        public readonly MpvRenderContextFreeFn RenderContextFree;

        public NativeMpvApi(string dllPath, IntPtr handle)
        {
            DllPath = dllPath;
            Handle = handle;
            Create = GetProc<MpvCreateFn>(handle, "mpv_create");
            SetOptionString = GetProc<MpvSetOptionStringFn>(handle, "mpv_set_option_string");
            Initialize = GetProc<MpvInitializeFn>(handle, "mpv_initialize");
            Command = GetProc<MpvCommandFn>(handle, "mpv_command");
            SetPropertyString = GetProc<MpvSetPropertyStringFn>(handle, "mpv_set_property_string");
            GetPropertyInt64 = GetProc<MpvGetPropertyInt64Fn>(handle, "mpv_get_property");
            GetPropertyString = GetProc<MpvGetPropertyStringFn>(handle, "mpv_get_property_string");
            Free = GetProc<MpvFreeFn>(handle, "mpv_free");
            WaitEvent = GetProc<MpvWaitEventFn>(handle, "mpv_wait_event");
            TerminateDestroy = GetProc<MpvTerminateDestroyFn>(handle, "mpv_terminate_destroy");
            Wakeup = GetProc<MpvWakeupFn>(handle, "mpv_wakeup");
            ErrorString = GetProc<MpvErrorStringFn>(handle, "mpv_error_string");
            RenderContextCreate = GetProc<MpvRenderContextCreateFn>(handle, "mpv_render_context_create");
            RenderContextSetUpdateCallback = GetProc<MpvRenderContextSetUpdateCallbackFn>(handle, "mpv_render_context_set_update_callback");
            RenderContextUpdate = GetProc<MpvRenderContextUpdateFn>(handle, "mpv_render_context_update");
            RenderContextRender = GetProc<MpvRenderContextRenderFn>(handle, "mpv_render_context_render");
            RenderContextReportSwap = GetProc<MpvRenderContextReportSwapFn>(handle, "mpv_render_context_report_swap");
            RenderContextFree = GetProc<MpvRenderContextFreeFn>(handle, "mpv_render_context_free");
        }

        private static T GetProc<T>(IntPtr handle, string name) where T : Delegate
        {
            var ptr = NativeLibrary.GetExport(handle, name);
            return Marshal.GetDelegateForFunctionPointer<T>(ptr);
        }
    }

    private readonly object _renderLock = new();
    private readonly object _frameSwapLock = new();
    private NativeMpvApi? _api;
    private string? _engineDllPath;
    private IntPtr _mpv;
    private IntPtr _renderCtx;
    private Thread? _eventThread;
    private Thread? _renderThread;
    private AutoResetEvent? _frameSignal;
    private MpvRenderUpdateFn? _updateCallbackDelegate;
    private WriteableBitmap? _bitmap;
    private byte[]? _backPixels;
    private byte[]? _readyPixels;
    private byte[]? _presentPixels;
    private int _readyWidth;
    private int _readyHeight;
    private bool _readyHasFrame;
    private int _videoWidth = 1280;
    private int _videoHeight = 720;
    private int _videoRotationDegrees;
    private int _maxRenderDimension = 1920;
    private bool _hasVideoDimensions;
    private bool _firstFrameRaised;
    private volatile bool _isPlaying;
    private volatile bool _disposing;
    private string? _activeFilePath;
    private int _fileStartedForSession;
    private int _presentScheduled;
    private long _sessionToken;

    public Stretch VideoStretch { get; set; } = Stretch.Uniform;
    public IBrush? StageBackground { get; set; }

    public event EventHandler? PlaybackEnded;
    public event EventHandler? FirstFrameRendered;
    public event EventHandler<string>? MediaFailed;
    public event EventHandler? EngineMissing;

    public void Play(
        string filePath,
        string? libMpvDllPath,
        double volume,
        bool isMuted,
        bool loop = false,
        int maxRenderDimension = 1920)
    {
        if (string.IsNullOrWhiteSpace(libMpvDllPath) || !File.Exists(libMpvDllPath))
        {
            Stop();
            EngineMissing?.Invoke(this, EventArgs.Empty);
            return;
        }

        if (!File.Exists(filePath))
        {
            Stop();
            MediaFailed?.Invoke(this, "原始视频文件不存在或外置硬盘当前离线");
            return;
        }

        try
        {
            if (!EnsureEngineReady(libMpvDllPath, out var api, out var mpv))
            {
                EngineMissing?.Invoke(this, EventArgs.Empty);
                return;
            }

            Interlocked.Increment(ref _sessionToken);
            lock (_renderLock)
            {
                _maxRenderDimension = Math.Max(120, maxRenderDimension);
                Volatile.Write(ref _activeFilePath, filePath);
                Volatile.Write(ref _fileStartedForSession, 0);
                Volatile.Write(ref _videoRotationDegrees, 0);
                Volatile.Write(ref _hasVideoDimensions, false);
                _firstFrameRaised = false;
                _isPlaying = true;
                Volatile.Write(ref _presentScheduled, 0);
                _bitmap?.Dispose();
                _bitmap = null;
            }

            lock (_frameSwapLock)
            {
                _readyHasFrame = false;
            }

            InvalidateVisual();

            var videoBadge = MediaBadgeInspector.TryInspectFile(filePath);
            api.SetPropertyString(mpv, "hwdec", videoBadge.IsHdr ? "auto-copy" : "no");
            if (videoBadge.IsHdr)
            {
                // libmpv sw render target ignores GPU tone-mapping; zscale+hable converts 10-bit PQ/HLG cleanly to SDR.
                var hdrCap = Math.Clamp(_maxRenderDimension, 240, 1280);
                api.SetPropertyString(
                    mpv,
                    "vf",
                    $"lavfi=[zscale=w='if(gte(iw,ih),min(iw,{hdrCap}),-2)':h='if(gte(iw,ih),-2,min(ih,{hdrCap}))':t=linear:npl=100,format=gbrpf32le,zscale=p=bt709,tonemap=hable:desat=0,zscale=t=bt709:m=bt709:r=tv,format=yuv420p]");
            }
            else
            {
                api.SetPropertyString(mpv, "vf", string.Empty);
            }

            api.SetPropertyString(mpv, "loop-file", loop ? "inf" : "no");
            api.SetPropertyString(mpv, "mute", isMuted ? "yes" : "no");
            api.SetPropertyString(mpv, "volume", ((int)Math.Round(Math.Clamp(volume, 0, 1) * 100)).ToString());

            var cmdHr = SendCommand(api, mpv, "loadfile", filePath, "replace");
            if (cmdHr < 0)
            {
                var err = Marshal.PtrToStringUTF8(api.ErrorString(cmdHr)) ?? $"code {cmdHr}";
                Stop();
                MediaFailed?.Invoke(this, $"无法打开媒体：{err}");
            }
        }
        catch (Exception ex)
        {
            MediaFailed?.Invoke(this, ex.Message);
        }
    }

    public void Stop()
    {
        Interlocked.Increment(ref _sessionToken);
        _isPlaying = false;
        Volatile.Write(ref _hasVideoDimensions, false);
        Volatile.Write(ref _fileStartedForSession, 0);
        Volatile.Write(ref _activeFilePath, null);
        Volatile.Write(ref _videoRotationDegrees, 0);
        Volatile.Write(ref _presentScheduled, 0);

        NativeMpvApi? api;
        IntPtr mpv;
        lock (_renderLock)
        {
            api = _api;
            mpv = _mpv;
            _bitmap?.Dispose();
            _bitmap = null;
            _firstFrameRaised = false;
        }

        if (api is not null && mpv != IntPtr.Zero)
        {
            try { SendCommand(api, mpv, "stop"); } catch { /* ignore */ }
        }

        lock (_frameSwapLock)
        {
            _readyHasFrame = false;
        }

        InvalidateVisual();
    }

    public void SetVolume(double volume)
    {
        lock (_renderLock)
        {
            if (_api is null || _mpv == IntPtr.Zero) return;
            var v = ((int)Math.Round(Math.Clamp(volume, 0, 1) * 100)).ToString();
            _api.SetPropertyString(_mpv, "volume", v);
        }
    }

    public void SetMuted(bool isMuted)
    {
        lock (_renderLock)
        {
            if (_api is null || _mpv == IntPtr.Zero) return;
            _api.SetPropertyString(_mpv, "mute", isMuted ? "yes" : "no");
        }
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);

        WriteableBitmap? bmp;
        lock (_renderLock)
        {
            bmp = _bitmap;
        }

        if (bmp is null || Bounds.Width <= 0 || Bounds.Height <= 0)
        {
            return;
        }

        var srcSize = bmp.Size;
        if (srcSize.Width <= 0 || srcSize.Height <= 0)
        {
            return;
        }

        var rot = Volatile.Read(ref _videoRotationDegrees);
        var layout = VideoRenderGeometry.ComputeDrawLayout(
            Bounds.Width,
            Bounds.Height,
            srcSize.Width,
            srcSize.Height,
            rot,
            VideoStretch == Stretch.UniformToFill);

        using var clip = context.PushClip(new Rect(Bounds.Size));
        if (StageBackground is not null)
        {
            context.FillRectangle(StageBackground, new Rect(Bounds.Size));
        }

        var srcRect = new Rect(0, 0, srcSize.Width, srcSize.Height);
        var dstRect = new Rect(layout.DrawX, layout.DrawY, layout.DrawWidth, layout.DrawHeight);

        if (layout.RotationDegrees != 0)
        {
            var cx = Bounds.Width / 2.0;
            var cy = Bounds.Height / 2.0;
            var transform = Matrix.CreateTranslation(-cx, -cy)
                * Matrix.CreateRotation(layout.RotationDegrees * Math.PI / 180.0)
                * Matrix.CreateTranslation(cx, cy);
            using var rotState = context.PushTransform(transform);
            context.DrawImage(bmp, srcRect, dstRect);
        }
        else
        {
            context.DrawImage(bmp, srcRect, dstRect);
        }
    }

    public void Dispose()
    {
        ShutdownEngine();
    }

    private bool EnsureEngineReady(string libMpvDllPath, out NativeMpvApi api, out IntPtr mpv)
    {
        lock (_renderLock)
        {
            if (!_disposing &&
                _api is not null &&
                _mpv != IntPtr.Zero &&
                _renderCtx != IntPtr.Zero &&
                string.Equals(_engineDllPath, libMpvDllPath, StringComparison.OrdinalIgnoreCase))
            {
                api = _api;
                mpv = _mpv;
                return true;
            }
        }

        ShutdownEngine();
        _disposing = false;

        if (!EnsureApiLoaded(libMpvDllPath, out api))
        {
            mpv = IntPtr.Zero;
            return false;
        }

        var createdMpv = api.Create();
        if (createdMpv == IntPtr.Zero)
        {
            MediaFailed?.Invoke(this, "libmpv 实例创建失败");
            mpv = IntPtr.Zero;
            return false;
        }

        try
        {
            api.SetOptionString(createdMpv, "idle", "yes");
            api.SetOptionString(createdMpv, "vo", "libmpv");
            api.SetOptionString(createdMpv, "vd-lavc-threads", "0");
            api.SetOptionString(createdMpv, "sws-scaler", "fast-bilinear");
            api.SetOptionString(createdMpv, "sws-fast", "yes");
            api.SetOptionString(createdMpv, "video-rotate", "auto");
            api.SetOptionString(createdMpv, "tone-mapping", "hable");
            api.SetOptionString(createdMpv, "keep-open", "no");
            api.SetOptionString(createdMpv, "osc", "no");
            api.SetOptionString(createdMpv, "osd-level", "0");
            api.SetOptionString(createdMpv, "audio-display", "no");

            var initHr = api.Initialize(createdMpv);
            if (initHr < 0)
            {
                var err = Marshal.PtrToStringUTF8(api.ErrorString(initHr)) ?? $"code {initHr}";
                api.TerminateDestroy(createdMpv);
                MediaFailed?.Invoke(this, $"libmpv 初始化失败：{err}");
                mpv = IntPtr.Zero;
                return false;
            }

            var swTypePtr = Marshal.StringToCoTaskMemUTF8("sw");
            IntPtr renderCtx;
            int rcHr;
            try
            {
                var createParams = new[]
                {
                    new MpvRenderParam { Type = MpvRenderParamApiType, Data = swTypePtr },
                    new MpvRenderParam { Type = MpvRenderParamInvalid, Data = IntPtr.Zero }
                };
                rcHr = api.RenderContextCreate(out renderCtx, createdMpv, createParams);
            }
            finally
            {
                Marshal.FreeCoTaskMem(swTypePtr);
            }

            if (rcHr < 0 || renderCtx == IntPtr.Zero)
            {
                var err = Marshal.PtrToStringUTF8(api.ErrorString(rcHr)) ?? $"code {rcHr}";
                api.TerminateDestroy(createdMpv);
                MediaFailed?.Invoke(this, $"libmpv 渲染上下文创建失败：{err}");
                mpv = IntPtr.Zero;
                return false;
            }

            var frameSignal = new AutoResetEvent(false);
            lock (_renderLock)
            {
                _engineDllPath = libMpvDllPath;
                _mpv = createdMpv;
                _renderCtx = renderCtx;
                _frameSignal = frameSignal;
                _updateCallbackDelegate = _ => OnMpvFrameReady();
                api.RenderContextSetUpdateCallback(renderCtx, _updateCallbackDelegate, IntPtr.Zero);
            }

            var capturedApi = api;
            _renderThread = new Thread(() => RunRenderLoop(capturedApi, renderCtx, frameSignal))
            {
                IsBackground = true,
                Name = "AppleLive-LibMpvRender"
            };
            _renderThread.Start();

            _eventThread = new Thread(() => RunEventLoop(capturedApi, createdMpv))
            {
                IsBackground = true,
                Name = "AppleLive-LibMpvEvents"
            };
            _eventThread.Start();

            mpv = createdMpv;
            return true;
        }
        catch
        {
            ShutdownEngine();
            throw;
        }
    }

    private void ShutdownEngine()
    {
        Interlocked.Increment(ref _sessionToken);
        _disposing = true;
        _isPlaying = false;
        Volatile.Write(ref _hasVideoDimensions, false);
        Volatile.Write(ref _fileStartedForSession, 0);
        Volatile.Write(ref _activeFilePath, null);
        Volatile.Write(ref _videoRotationDegrees, 0);
        Volatile.Write(ref _presentScheduled, 0);

        NativeMpvApi? api;
        IntPtr mpv;
        IntPtr renderCtx;
        Thread? eventThread;
        Thread? renderThread;
        AutoResetEvent? frameSignal;

        lock (_renderLock)
        {
            api = _api;
            mpv = _mpv;
            renderCtx = _renderCtx;
            eventThread = _eventThread;
            renderThread = _renderThread;
            frameSignal = _frameSignal;
            _mpv = IntPtr.Zero;
            _renderCtx = IntPtr.Zero;
            _engineDllPath = null;
            _eventThread = null;
            _renderThread = null;
            _frameSignal = null;
            _updateCallbackDelegate = null;
        }

        if (frameSignal is not null)
        {
            try { frameSignal.Set(); } catch { /* ignore */ }
        }

        if (api is not null && mpv != IntPtr.Zero)
        {
            try { api.Wakeup(mpv); } catch { /* ignore */ }
        }

        if (renderThread is not null && renderThread.IsAlive && Thread.CurrentThread != renderThread)
        {
            renderThread.Join(800);
        }

        if (eventThread is not null && eventThread.IsAlive && Thread.CurrentThread != eventThread)
        {
            eventThread.Join(800);
        }

        lock (_renderLock)
        {
            if (api is not null)
            {
                if (renderCtx != IntPtr.Zero)
                {
                    try { api.RenderContextFree(renderCtx); } catch { /* ignore */ }
                }

                if (mpv != IntPtr.Zero)
                {
                    try { api.TerminateDestroy(mpv); } catch { /* ignore */ }
                }
            }

            _bitmap?.Dispose();
            _bitmap = null;
            _firstFrameRaised = false;
        }

        lock (_frameSwapLock)
        {
            _backPixels = null;
            _readyPixels = null;
            _presentPixels = null;
            _readyWidth = 0;
            _readyHeight = 0;
            _readyHasFrame = false;
        }

        frameSignal?.Dispose();
        InvalidateVisual();
    }

    private void OnMpvFrameReady()
    {
        if (_disposing || !_isPlaying) return;
        try
        {
            _frameSignal?.Set();
        }
        catch (ObjectDisposedException)
        {
            // Engine is shutting down; ignore late callback.
        }
    }

    private void RunRenderLoop(NativeMpvApi api, IntPtr renderCtx, AutoResetEvent signal)
    {
        var sizeBuf = new int[2];
        var sizeHandle = GCHandle.Alloc(sizeBuf, GCHandleType.Pinned);
        var stridePtr = Marshal.AllocHGlobal(IntPtr.Size);
        var blockPtr = Marshal.AllocHGlobal(4);
        Marshal.WriteInt32(blockPtr, 0);
        var formatPtr = Marshal.StringToCoTaskMemUTF8("bgra");

        try
        {
            while (!_disposing)
            {
                signal.WaitOne(_isPlaying ? 25 : 100);
                if (_disposing)
                {
                    break;
                }

                if (!_isPlaying || !Volatile.Read(ref _hasVideoDimensions))
                {
                    continue;
                }

                var renderSessionToken = Interlocked.Read(ref _sessionToken);
                var updateFlags = api.RenderContextUpdate(renderCtx);
                if ((updateFlags & 1UL) == 0)
                {
                    continue;
                }

                var w = Math.Max(64, Volatile.Read(ref _videoWidth) & ~1);
                var h = Math.Max(64, Volatile.Read(ref _videoHeight) & ~1);
                var stride = w * 4;
                var requiredBytes = stride * h;

                var back = _backPixels;
                if (back is null || back.Length != requiredBytes)
                {
                    back = new byte[requiredBytes];
                    _backPixels = back;
                }

                sizeBuf[0] = w;
                sizeBuf[1] = h;
                Marshal.WriteIntPtr(stridePtr, (IntPtr)stride);

                var pixelHandle = GCHandle.Alloc(back, GCHandleType.Pinned);
                int hr;
                try
                {
                    var renderParams = new[]
                    {
                        new MpvRenderParam { Type = MpvRenderParamSwSize, Data = sizeHandle.AddrOfPinnedObject() },
                        new MpvRenderParam { Type = MpvRenderParamSwFormat, Data = formatPtr },
                        new MpvRenderParam { Type = MpvRenderParamSwStride, Data = stridePtr },
                        new MpvRenderParam { Type = MpvRenderParamSwPointer, Data = pixelHandle.AddrOfPinnedObject() },
                        new MpvRenderParam { Type = MpvRenderParamBlockForTargetTime, Data = blockPtr },
                        new MpvRenderParam { Type = MpvRenderParamInvalid, Data = IntPtr.Zero }
                    };

                    hr = api.RenderContextRender(renderCtx, renderParams);
                }
                finally
                {
                    pixelHandle.Free();
                }

                api.RenderContextReportSwap(renderCtx);
                if (hr < 0 || _disposing || !_isPlaying || Interlocked.Read(ref _sessionToken) != renderSessionToken)
                {
                    continue;
                }

                lock (_frameSwapLock)
                {
                    if (!_isPlaying || Interlocked.Read(ref _sessionToken) != renderSessionToken)
                    {
                        continue;
                    }

                    _backPixels = _readyPixels;
                    _readyPixels = back;
                    _readyWidth = w;
                    _readyHeight = h;
                    _readyHasFrame = true;
                }

                if (Interlocked.CompareExchange(ref _presentScheduled, 1, 0) == 0)
                {
                    Dispatcher.UIThread.Post(PresentLatestFrame, DispatcherPriority.Render);
                }
            }
        }
        finally
        {
            sizeHandle.Free();
            Marshal.FreeHGlobal(stridePtr);
            Marshal.FreeHGlobal(blockPtr);
            Marshal.FreeCoTaskMem(formatPtr);
        }
    }

    private void PresentLatestFrame()
    {
        Interlocked.Exchange(ref _presentScheduled, 0);
        if (_disposing || !_isPlaying) return;

        byte[]? pixels;
        int w;
        int h;
        lock (_frameSwapLock)
        {
            if (!_readyHasFrame || _readyPixels is null || _readyWidth <= 0 || _readyHeight <= 0)
            {
                return;
            }

            pixels = _readyPixels;
            _readyPixels = _presentPixels;
            _presentPixels = pixels;
            w = _readyWidth;
            h = _readyHeight;
            _readyHasFrame = false;
        }

        var presented = false;
        var raiseFirstFrame = false;
        lock (_renderLock)
        {
            if (_disposing || !_isPlaying || _renderCtx == IntPtr.Zero)
            {
                return;
            }

            if (_bitmap is null || _bitmap.PixelSize.Width != w || _bitmap.PixelSize.Height != h)
            {
                _bitmap?.Dispose();
                _bitmap = new WriteableBitmap(
                    new PixelSize(w, h),
                    new Vector(96, 96),
                    PixelFormat.Bgra8888,
                    AlphaFormat.Premul);
            }

            var srcStride = w * 4;
            using var fb = _bitmap.Lock();
            if (fb.RowBytes == srcStride)
            {
                Marshal.Copy(pixels, 0, fb.Address, srcStride * h);
            }
            else
            {
                var rowBytes = Math.Min(srcStride, fb.RowBytes);
                for (var y = 0; y < h; y++)
                {
                    Marshal.Copy(pixels, y * srcStride, fb.Address + y * fb.RowBytes, rowBytes);
                }
            }

            presented = true;
            if (!_firstFrameRaised)
            {
                _firstFrameRaised = true;
                raiseFirstFrame = true;
            }
        }

        if (presented)
        {
            InvalidateVisual();
            if (raiseFirstFrame)
            {
                FirstFrameRendered?.Invoke(this, EventArgs.Empty);
            }
        }

        bool hasMore;
        lock (_frameSwapLock)
        {
            hasMore = _readyHasFrame;
        }

        if (hasMore && !_disposing && _isPlaying && Interlocked.CompareExchange(ref _presentScheduled, 1, 0) == 0)
        {
            Dispatcher.UIThread.Post(PresentLatestFrame, DispatcherPriority.Render);
        }
    }

    private void RunEventLoop(NativeMpvApi api, IntPtr mpv)
    {
        while (!_disposing)
        {
            var evPtr = api.WaitEvent(mpv, 0.2);
            if (evPtr == IntPtr.Zero || _disposing) break;

            var ev = Marshal.PtrToStructure<MpvEvent>(evPtr);
            if (ev.EventId == 0) continue;

            if (ev.EventId == MpvEventIdStartFile)
            {
                var expectedPath = Volatile.Read(ref _activeFilePath);
                var currentPath = TryGetPropertyString(api, mpv, "path");
                if (_isPlaying && PathsMatch(currentPath, expectedPath))
                {
                    Volatile.Write(ref _fileStartedForSession, 1);
                }
            }
            else if (ev.EventId == MpvEventIdVideoReconfig)
            {
                var expectedPath = Volatile.Read(ref _activeFilePath);
                var currentPath = TryGetPropertyString(api, mpv, "path");
                if (_isPlaying &&
                    PathsMatch(currentPath, expectedPath) &&
                    api.GetPropertyInt64(mpv, "dwidth", MpvFormatInt64, out var dw) >= 0 &&
                    api.GetPropertyInt64(mpv, "dheight", MpvFormatInt64, out var dh) >= 0 &&
                    dw > 0 && dh > 0)
                {
                    var maxDim = Math.Max(dw, dh);
                    var cap = Math.Max(120, _maxRenderDimension);
                    var scale = maxDim > cap ? (double)cap / maxDim : 1.0;
                    Volatile.Write(ref _videoWidth, Math.Max(64, (int)Math.Round(dw * scale)));
                    Volatile.Write(ref _videoHeight, Math.Max(64, (int)Math.Round(dh * scale)));
                    if (api.GetPropertyInt64(mpv, "video-out-params/rotate", MpvFormatInt64, out var rawRot) < 0 &&
                        api.GetPropertyInt64(mpv, "video-params/rotate", MpvFormatInt64, out rawRot) < 0)
                    {
                        rawRot = 0;
                    }
                    Volatile.Write(ref _videoRotationDegrees, VideoRenderGeometry.NormalizeRotationDegrees(rawRot));
                    Volatile.Write(ref _hasVideoDimensions, true);
                    OnMpvFrameReady();
                }
            }
            else if (ev.EventId == MpvEventIdEndFile)
            {
                if (ev.Data != IntPtr.Zero &&
                    _isPlaying &&
                    Volatile.Read(ref _fileStartedForSession) == 1)
                {
                    var endInfo = Marshal.PtrToStructure<MpvEventEndFile>(ev.Data);
                    var playToken = Interlocked.Read(ref _sessionToken);
                    if (endInfo.Reason == MpvEndFileReasonEof)
                    {
                        Dispatcher.UIThread.Post(() =>
                        {
                            if (!_disposing && _isPlaying && Interlocked.Read(ref _sessionToken) == playToken)
                            {
                                PlaybackEnded?.Invoke(this, EventArgs.Empty);
                            }
                        });
                    }
                    else if (endInfo.Reason == MpvEndFileReasonError)
                    {
                        var errText = Marshal.PtrToStringUTF8(api.ErrorString(endInfo.Error)) ?? $"错误码 {endInfo.Error}";
                        Dispatcher.UIThread.Post(() =>
                        {
                            if (!_disposing && _isPlaying && Interlocked.Read(ref _sessionToken) == playToken)
                            {
                                MediaFailed?.Invoke(this, errText);
                            }
                        });
                    }
                }
            }
            else if (ev.EventId == MpvEventIdShutdown)
            {
                break;
            }
        }
    }

    private static string? TryGetPropertyString(NativeMpvApi api, IntPtr mpv, string name)
    {
        var ptr = api.GetPropertyString(mpv, name);
        if (ptr == IntPtr.Zero) return null;
        try
        {
            return Marshal.PtrToStringUTF8(ptr);
        }
        finally
        {
            api.Free(ptr);
        }
    }

    private static bool PathsMatch(string? actualPath, string? expectedPath)
    {
        if (string.IsNullOrWhiteSpace(actualPath) || string.IsNullOrWhiteSpace(expectedPath))
        {
            return false;
        }

        if (string.Equals(actualPath, expectedPath, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        try
        {
            return string.Equals(
                Path.GetFullPath(actualPath),
                Path.GetFullPath(expectedPath),
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private bool EnsureApiLoaded(string dllPath, out NativeMpvApi api)
    {
        if (_api is not null && string.Equals(_api.DllPath, dllPath, StringComparison.OrdinalIgnoreCase))
        {
            api = _api;
            return true;
        }

        if (!NativeLibrary.TryLoad(dllPath, out var handle))
        {
            api = null!;
            return false;
        }

        _api = new NativeMpvApi(dllPath, handle);
        api = _api;
        return true;
    }

    private static int SendCommand(NativeMpvApi api, IntPtr mpv, params string[] args)
    {
        var ptrs = new IntPtr[args.Length + 1];
        try
        {
            for (var i = 0; i < args.Length; i++)
            {
                ptrs[i] = Marshal.StringToCoTaskMemUTF8(args[i]);
            }
            ptrs[args.Length] = IntPtr.Zero;
            return api.Command(mpv, ptrs);
        }
        finally
        {
            for (var i = 0; i < args.Length; i++)
            {
                if (ptrs[i] != IntPtr.Zero)
                {
                    Marshal.FreeCoTaskMem(ptrs[i]);
                }
            }
        }
    }
}
