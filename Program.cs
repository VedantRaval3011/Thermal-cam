using System.Runtime.InteropServices;
using System.Text;
using OpenCvSharp;

NativeLibraryPathSetup.Configure();

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSingleton<VideoGateway>();
builder.Services.AddSingleton<CameraGateway>();

var app = builder.Build();
app.UseDefaultFiles();
app.UseStaticFiles();

app.MapGet("/api/health", () => Results.Ok(new ApiResult(true, "Portal is running")));

app.MapPost("/api/camera/connect", (ConnectRequest request, CameraGateway gateway) =>
{
    var pid = request.Pid ?? 0x43E2;
    var vid = request.Vid ?? 0x3474;
    var idx = request.Index ?? 0;
    var result = gateway.Connect(pid, vid, idx);
    return result.Success ? Results.Ok(result) : Results.BadRequest(result);
});

app.MapPost("/api/camera/disconnect", (CameraGateway gateway) =>
{
    gateway.Disconnect();
    return Results.Ok(new ApiResult(true, "Camera disconnected"));
});

app.MapPost("/api/camera/command", (CommandRequest request, CameraGateway gateway) =>
{
    var result = gateway.Execute(request.Command, request.Value);
    return result.Success ? Results.Ok(result) : Results.BadRequest(result);
});

app.MapPost("/api/video/start", (VideoStartRequest request, CameraGateway gateway) =>
{
    var width = request.Width ?? 640;
    var height = request.Height ?? 512;
    var fps = request.Fps ?? 60;
    var includeTemp = request.IncludeTemp ?? false;
    var infoLines = request.InfoLines ?? 0;
    var mode = request.Mode ?? -1;
    var timeoutMs = request.TimeoutMs ?? 5000;
    var sendPreviewCmd = request.SendPreviewCmd ?? false;
    var result = gateway.StartStream(width, height, fps, includeTemp, infoLines, mode, timeoutMs, sendPreviewCmd);
    return result.Success ? Results.Ok(result) : Results.BadRequest(result);
});

app.MapPost("/api/video/stop", (CameraGateway gateway) =>
{
    var result = gateway.StopStream();
    return Results.Ok(result);
});

app.MapGet("/api/video/status", (VideoGateway video) => Results.Ok(video.Status()));

app.MapGet("/api/video/stream", async (HttpContext ctx, VideoGateway video) =>
{
    await video.WriteMjpegAsync(ctx);
});

app.MapGet("/api/video/snapshot", (VideoGateway video) =>
{
    var bytes = video.LatestJpeg();
    if (bytes == null)
    {
        return Results.NotFound(new ApiResult(false, "No frame available. Start preview first."));
    }
    return Results.File(bytes, "image/jpeg");
});

app.Lifetime.ApplicationStopping.Register(() =>
{
    app.Services.GetRequiredService<CameraGateway>().Disconnect();
});

app.Run();

internal sealed class CameraGateway
{
    private const int MaxConsecutiveFrameFailures = 5;
    private readonly object _sync = new();
    private readonly VideoGateway _video;
    private CameraSession? _session;
    private CancellationTokenSource? _streamCts;
    private Thread? _streamThread;
    private int _streamWidth;
    private int _streamImageHeight;
    private int _streamTotalHeight;
    private int _streamFps;
    private bool _streamIncludesTemp;
    private int _streamInfoLines;

    public CameraGateway(VideoGateway video)
    {
        _video = video;
    }

    public bool IsStreaming
    {
        get
        {
            lock (_sync)
            {
                return _streamThread != null;
            }
        }
    }

    public ApiResult Connect(uint pid, uint vid, uint idx)
    {
        lock (_sync)
        {
            if (_session != null)
            {
                return new ApiResult(true, "Camera already connected", new { pid, vid, idx });
            }

            var session = new CameraSession();
            int ret;
            try
            {
                ret = session.Open(pid, vid, idx);
            }
            catch (DllNotFoundException ex)
            {
                session.Dispose();
                return new ApiResult(false, $"Native DLL load failed: {ex.Message}");
            }
            catch (BadImageFormatException ex)
            {
                session.Dispose();
                return new ApiResult(false, $"DLL architecture mismatch (x64/x86): {ex.Message}");
            }

            if (ret != Native.IRLIB_SUCCESS)
            {
                session.Dispose();
                return new ApiResult(false, "Open camera failed", null, ret);
            }

            _session = session;
            return new ApiResult(true, "Camera connected", new { pid, vid, idx });
        }
    }

    public void Disconnect()
    {
        InternalStopStream();
        lock (_sync)
        {
            _session?.Dispose();
            _session = null;
        }
        _video.Reset();
    }

    public ApiResult Execute(string command, int? value)
    {
        lock (_sync)
        {
            if (_session == null)
            {
                return new ApiResult(false, "Camera is not connected. Connect first.");
            }

            if (string.IsNullOrWhiteSpace(command))
            {
                return new ApiResult(false, "Command is required.");
            }

            var cmd = command.Trim().ToLowerInvariant();
            if (_streamThread != null && ChangesVideoOutput(cmd))
            {
                return new ApiResult(false, $"Stop preview before running '{command}'. Changing camera video output while streaming can stall frame capture.");
            }

            return cmd switch
            {
                "get-name" => GetName(_session),
                "get-fw" => GetFirmware(_session),
                "get-temp" => GetTemp(_session),
                "get-fps" => GetFps(_session),
                "set-fps" => SetFps(_session, value),
                "ffc" => TriggerFfc(_session),
                "get-palette" => GetPalette(_session),
                "set-palette" => SetPalette(_session, value),
                _ => new ApiResult(false, $"Unsupported command: {command}")
            };
        }
    }

    public ApiResult StartStream(int width, int imageHeight, int fps, bool includeTemp, int infoLines, int mode, int timeoutMs, bool sendPreviewCmd)
    {
        CameraSession session;
        lock (_sync)
        {
            if (_session == null)
            {
                return new ApiResult(false, "Camera is not connected. Connect first.");
            }
            if (_streamThread != null)
            {
                return new ApiResult(true, "Stream already running",
                    new { width = _streamWidth, height = _streamImageHeight, fps = _streamFps, includeTemp = _streamIncludesTemp, infoLines = _streamInfoLines });
            }
            session = _session;
        }

        if (width <= 0 || imageHeight <= 0)
        {
            return new ApiResult(false, "width and height must be positive");
        }

        var tempHeight = includeTemp ? imageHeight : 0;
        var totalHeight = imageHeight + tempHeight + infoLines;
        var frameSize = width * totalHeight * 2;

        int basicRet = int.MinValue;
        int advRet = int.MinValue;

        var formatHandle = Marshal.StringToHGlobalAnsi("YUYV");
        try
        {
            if (sendPreviewCmd && mode != -1)
            {
                var outputInfo = new Native.VideoOutputInfo
                {
                    video_output_status = 1,
                    video_output_format = 0,
                    video_output_fps = fps,
                    video_output_num = includeTemp ? 1 : 0,
                    video_output_mode = mode,
                    video_output_info_sw = infoLines > 0 ? 1 : 0
                };

                advRet = Native.adv_digital_video_output_set(session.CommandHandle, outputInfo);
                if (advRet != Native.IRLIB_SUCCESS)
                {
                    return new ApiResult(false, "adv_digital_video_output_set failed", null, advRet);
                }
            }

            var streamParams = new Native.IruvcCamStreamParams
            {
                camera_param = new Native.CameraParam
                {
                    format = formatHandle,
                    width = (uint)width,
                    height = (uint)totalHeight,
                    frame_size = (uint)frameSize,
                    fps = (uint)fps,
                    timeout_ms_delay = (uint)timeoutMs
                },
                usr_callback = new Native.UserCallback
                {
                    iruvc_handle = session.UvcHandle,
                    usr_func = IntPtr.Zero,
                    usr_param = IntPtr.Zero
                },
                reserved = new byte[48]
            };

            var streamRet = Native.iruvc_camera_start_stream(session.UvcHandle, ref streamParams);
            if (streamRet != Native.IRLIB_SUCCESS)
            {
                return new ApiResult(false, "ir_video_start_stream failed", null, streamRet);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(formatHandle);
        }

        var cts = new CancellationTokenSource();
        var token = cts.Token;
        var thread = new Thread(() => StreamLoop(session, width, imageHeight, totalHeight, frameSize, token))
        {
            IsBackground = true,
            Name = "ThermalStream"
        };

        lock (_sync)
        {
            _streamCts = cts;
            _streamThread = thread;
            _streamWidth = width;
            _streamImageHeight = imageHeight;
            _streamTotalHeight = totalHeight;
            _streamFps = fps;
            _streamIncludesTemp = includeTemp;
            _streamInfoLines = infoLines;
        }

        _video.NotifyStreamStarted(width, imageHeight);
        thread.Start();

        return new ApiResult(true, "Stream started",
            new { width, imageHeight, totalHeight, fps, includeTemp, infoLines, mode, timeoutMs, frameSize, sendPreviewCmd, basicPreviewStartRet = basicRet, advDigitalVideoOutputSetRet = advRet });
    }

    public ApiResult StopStream()
    {
        InternalStopStream();
        return new ApiResult(true, "Stream stopped");
    }

    private void InternalStopStream()
    {
        CancellationTokenSource? cts;
        Thread? thread;
        CameraSession? session;
        lock (_sync)
        {
            cts = _streamCts;
            thread = _streamThread;
            session = _session;
            _streamCts = null;
            _streamThread = null;
        }

        try { cts?.Cancel(); } catch { }
        try { thread?.Join(2500); } catch { }
        try { cts?.Dispose(); } catch { }

        if (session != null)
        {
            try
            {
                var stopParams = new Native.IruvcStreamStopParams
                {
                    stop_mode = 0,
                    reserved = new byte[60]
                };
                Native.iruvc_camera_stop_stream(session.UvcHandle, ref stopParams);
            }
            catch { }
        }

        _video.NotifyStreamStopped();
    }

    private void StreamLoop(CameraSession session, int width, int imageHeight, int totalHeight, int frameSize, CancellationToken token)
    {
        var rawBuf = Marshal.AllocHGlobal(frameSize);
        var imageByteSize = width * imageHeight * 2;
        var managed = new byte[imageByteSize];
        var jpegParams = new int[] { (int)ImwriteFlags.JpegQuality, 80 };
        var failures = 0;
        string? streamError = null;

        try
        {
            using var yuyv = new Mat(imageHeight, width, MatType.CV_8UC2);
            using var bgr = new Mat();

            while (!token.IsCancellationRequested)
            {
                int ret;
                try
                {
                    ret = Native.iruvc_camera_frame_get(session.UvcHandle, IntPtr.Zero, rawBuf, frameSize);
                }
                catch (Exception ex)
                {
                    failures++;
                    if (failures >= MaxConsecutiveFrameFailures)
                    {
                        streamError = $"Frame capture failed repeatedly: {ex.Message}";
                        break;
                    }
                    Thread.Sleep(250);
                    continue;
                }

                if (ret != Native.IRLIB_SUCCESS)
                {
                    failures++;
                    if (failures >= MaxConsecutiveFrameFailures)
                    {
                        streamError = $"Frame capture timed out repeatedly. Last SDK code: {ret}. Check camera PID/VID, resolution/FPS, and whether preview command is required.";
                        break;
                    }
                    Thread.Sleep(250);
                    continue;
                }

                failures = 0;
                Marshal.Copy(rawBuf, managed, 0, imageByteSize);
                Marshal.Copy(managed, 0, yuyv.Data, imageByteSize);
                Cv2.CvtColor(yuyv, bgr, ColorConversionCodes.YUV2BGR_YUYV);
                Cv2.ImEncode(".jpg", bgr, out var jpeg, jpegParams);
                _video.SetLatestJpeg(jpeg);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(rawBuf);
            if (!token.IsCancellationRequested && streamError != null)
            {
                CompleteFailedStream(session, streamError);
            }
        }
    }

    private void CompleteFailedStream(CameraSession session, string error)
    {
        CancellationTokenSource? cts = null;
        lock (_sync)
        {
            if (_streamThread != Thread.CurrentThread)
            {
                return;
            }

            cts = _streamCts;
            _streamCts = null;
            _streamThread = null;
        }

        try { cts?.Dispose(); } catch { }
        try
        {
            var stopParams = new Native.IruvcStreamStopParams
            {
                stop_mode = 0,
                reserved = new byte[60]
            };
            Native.iruvc_camera_stop_stream(session.UvcHandle, ref stopParams);
        }
        catch { }

        _video.NotifyStreamStopped(error);
    }

    private static bool ChangesVideoOutput(string command)
    {
        return command is "set-fps" or "set-palette";
    }

    private static ApiResult GetName(CameraSession session)
    {
        var data = new StringBuilder(100);
        var ret = Native.basic_device_info_get(session.CommandHandle, Native.BASIC_DEV_NAME, data);
        return ret == Native.IRLIB_SUCCESS
            ? new ApiResult(true, "OK", new { name = data.ToString() })
            : new ApiResult(false, "get-name failed", null, ret);
    }

    private static ApiResult GetFirmware(CameraSession session)
    {
        var data = new StringBuilder(100);
        var ret = Native.basic_device_info_get(session.CommandHandle, Native.BASIC_DEV_FW_RELEASE_VERSION, data);
        return ret == Native.IRLIB_SUCCESS
            ? new ApiResult(true, "OK", new { firmware = data.ToString() })
            : new ApiResult(false, "get-fw failed", null, ret);
    }

    private static ApiResult GetTemp(CameraSession session)
    {
        var ret = Native.basic_device_temp_get(session.CommandHandle, out var tempC);
        return ret == Native.IRLIB_SUCCESS
            ? new ApiResult(true, "OK", new { tempC })
            : new ApiResult(false, "get-temp failed", null, ret);
    }

    private static ApiResult GetFps(CameraSession session)
    {
        var ret = Native.adv_output_frame_rate_get(session.CommandHandle, out var fps);
        return ret == Native.IRLIB_SUCCESS
            ? new ApiResult(true, "OK", new { fps })
            : new ApiResult(false, "get-fps failed", null, ret);
    }

    private static ApiResult SetFps(CameraSession session, int? value)
    {
        if (!value.HasValue || (value != 30 && value != 60))
        {
            return new ApiResult(false, "set-fps requires value 30 or 60");
        }

        var ret = Native.adv_output_frame_rate_set(session.CommandHandle, value.Value);
        return ret == Native.IRLIB_SUCCESS
            ? new ApiResult(true, "FPS updated", new { fps = value.Value })
            : new ApiResult(false, "set-fps failed", null, ret);
    }

    private static ApiResult TriggerFfc(CameraSession session)
    {
        var ret = Native.basic_ffc_update(session.CommandHandle);
        return ret == Native.IRLIB_SUCCESS
            ? new ApiResult(true, "FFC sent")
            : new ApiResult(false, "ffc failed", null, ret);
    }

    private static ApiResult GetPalette(CameraSession session)
    {
        var ret = Native.basic_palette_idx_get(session.CommandHandle, out var palette);
        return ret == Native.IRLIB_SUCCESS
            ? new ApiResult(true, "OK", new { palette })
            : new ApiResult(false, "get-palette failed", null, ret);
    }

    private static ApiResult SetPalette(CameraSession session, int? value)
    {
        if (!value.HasValue || value < 0)
        {
            return new ApiResult(false, "set-palette requires a non-negative value");
        }

        var ret = Native.basic_palette_idx_set(session.CommandHandle, value.Value);
        return ret == Native.IRLIB_SUCCESS
            ? new ApiResult(true, "Palette updated", new { palette = value.Value })
            : new ApiResult(false, "set-palette failed", null, ret);
    }
}

internal static class NativeLibraryPathSetup
{
    public static void Configure()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var locations = new[]
        {
            AppContext.BaseDirectory,
            Directory.GetCurrentDirectory()
        };

        var currentPath = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        var segments = currentPath.Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Trim())
            .Where(Directory.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var location in locations)
        {
            if (string.IsNullOrWhiteSpace(location) || !Directory.Exists(location))
            {
                continue;
            }

            if (!segments.Contains(location, StringComparer.OrdinalIgnoreCase))
            {
                segments.Insert(0, location);
            }
        }

        Environment.SetEnvironmentVariable("PATH", string.Join(';', segments));
    }
}

internal sealed class CameraSession : IDisposable
{
    private IntPtr _control = IntPtr.Zero;
    private IntPtr _uvc = IntPtr.Zero;
    private IntPtr _cmd = IntPtr.Zero;
    private IntPtr _video = IntPtr.Zero;
    private Native.IrVideoHandle _videoFns;
    private Native.IruvcDevParam _devParam;
    private bool _videoOpened;
    private bool _videoInitialized;
    private bool _controlBound;

    public IntPtr CommandHandle => _cmd;
    public IntPtr UvcHandle => _uvc;
    public Native.IrVideoHandle VideoFns => _videoFns;

    public int Open(uint pid, uint vid, uint idx)
    {
        Native.ircam_log_register(1, IntPtr.Zero, IntPtr.Zero);
        Native.ircmd_log_register(1, IntPtr.Zero, IntPtr.Zero);
        Native.iruvc_log_register(1, IntPtr.Zero, IntPtr.Zero);

        _devParam = new Native.IruvcDevParam
        {
            pid = pid,
            vid = vid,
            same_idx = idx
        };

        var ret = Native.ir_video_handle_create(out _video);
        if (ret != Native.IRLIB_SUCCESS || _video == IntPtr.Zero)
        {
            return ret == Native.IRLIB_SUCCESS ? -10 : ret;
        }

        _uvc = Native.iruvc_camera_handle_create(_video);
        if (_uvc == IntPtr.Zero)
        {
            return -12;
        }

        var dev = _devParam;
        ret = Native.iruvc_camera_open(_uvc, ref dev);
        if (ret != Native.IRLIB_SUCCESS) return ret;
        _videoOpened = true;

        ret = Native.iruvc_camera_init(_uvc, ref dev);
        if (ret != Native.IRLIB_SUCCESS) return ret;
        _videoInitialized = true;

        ret = Native.ir_control_handle_create(out _control);
        if (ret != Native.IRLIB_SUCCESS || _control == IntPtr.Zero)
        {
            return ret == Native.IRLIB_SUCCESS ? -13 : ret;
        }

        ret = Native.iruvc_usb_handle_create_with_exist_instance(_control, _uvc);
        if (ret != Native.IRLIB_SUCCESS)
        {
            return ret;
        }
        _controlBound = true;

        _cmd = Native.ircmd_create_handle(_control);
        if (_cmd == IntPtr.Zero)
        {
            return -14;
        }

        return Native.IRLIB_SUCCESS;
    }

    public void Dispose()
    {
        if (_cmd != IntPtr.Zero)
        {
            try { Native.ircmd_delete_handle(_cmd); } catch { }
            _cmd = IntPtr.Zero;
        }

        if (_control != IntPtr.Zero)
        {
            try { Native.ir_control_handle_delete(ref _control); } catch { }
            _control = IntPtr.Zero;
        }

        if (_uvc != IntPtr.Zero)
        {
            if (_videoOpened)
            {
                try
                {
                    var dev = _devParam;
                    Native.iruvc_camera_release(_uvc, ref dev);
                }
                catch { }
                try { Native.iruvc_camera_close(_uvc); } catch { }
            }
            try { Native.iruvc_camera_handle_delete(_uvc); } catch { }
            _uvc = IntPtr.Zero;
        }

        if (_video != IntPtr.Zero)
        {
            try { Native.ir_video_handle_delete(ref _video); } catch { }
            _video = IntPtr.Zero;
        }

        _videoOpened = false;
        _videoInitialized = false;
        _controlBound = false;
        _videoFns = default;
    }
}

internal static class Native
{
    public const int IRLIB_SUCCESS = 0;
    public const int BASIC_DEV_NAME = 1;
    public const int BASIC_DEV_FW_RELEASE_VERSION = 2;

    [StructLayout(LayoutKind.Sequential)]
    public struct IruvcDevParam
    {
        public uint pid;
        public uint vid;
        public uint same_idx;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct VideoOutputInfo
    {
        public int video_output_status;
        public int video_output_format;
        public int video_output_fps;
        public int video_output_num;
        public int video_output_mode;
        public int video_output_info_sw;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct IrVideoHandle
    {
        public IntPtr ir_video_handle;
        public IntPtr ir_video_open;
        public IntPtr ir_video_init;
        public IntPtr ir_video_start_stream;
        public IntPtr ir_video_frame_get;
        public IntPtr ir_video_stop_stream;
        public IntPtr ir_video_release;
        public IntPtr ir_video_close;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct CameraParam
    {
        public IntPtr format;
        public uint width;
        public uint height;
        public uint frame_size;
        public uint fps;
        public uint timeout_ms_delay;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct UserCallback
    {
        public IntPtr iruvc_handle;
        public IntPtr usr_func;
        public IntPtr usr_param;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct IruvcCamStreamParams
    {
        public CameraParam camera_param;
        public UserCallback usr_callback;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 48)] public byte[] reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct IruvcStreamStopParams
    {
        public int stop_mode;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 60)] public byte[] reserved;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate int VideoFuncWithParams(IntPtr deviceHandle, IntPtr funcParams);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate int VideoFrameGet(IntPtr deviceHandle, IntPtr funcParams, IntPtr frameData, int len);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate int VideoClose(IntPtr deviceHandle);

    [DllImport("libircam.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern void ircam_log_register(int logLevel, IntPtr callback, IntPtr privData);

    [DllImport("libircam.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int ir_control_handle_create(out IntPtr handle);

    [DllImport("libircam.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int ir_control_handle_delete(ref IntPtr handle);

    [DllImport("libircam.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int ir_video_handle_create(out IntPtr handle);

    [DllImport("libircam.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int ir_video_handle_delete(ref IntPtr handle);

    [DllImport("libiruvc.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern void iruvc_log_register(int logLevel, IntPtr callback, IntPtr privData);

    [DllImport("libiruvc.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr iruvc_usb_handle_create(IntPtr irControlHandle);

    [DllImport("libiruvc.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int iruvc_usb_handle_create_with_exist_instance(IntPtr irControlHandle, IntPtr iruvcHandle);

    [DllImport("libiruvc.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int iruvc_usb_device_open(IntPtr iruvcHandle, ref IruvcDevParam devParam);

    [DllImport("libiruvc.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int iruvc_usb_device_close(IntPtr iruvcHandle);

    [DllImport("libiruvc.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int iruvc_usb_handle_delete(IntPtr iruvcHandle);

    [DllImport("libiruvc.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr iruvc_camera_handle_create(IntPtr irVideoHandle);

    [DllImport("libiruvc.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int iruvc_camera_handle_create_with_exist_instance(IntPtr irVideoHandle, IntPtr iruvcHandle);

    [DllImport("libiruvc.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int iruvc_camera_handle_delete(IntPtr iruvcHandle);

    [DllImport("libiruvc.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int iruvc_camera_open(IntPtr iruvcHandle, ref IruvcDevParam devParam);

    [DllImport("libiruvc.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int iruvc_camera_init(IntPtr iruvcHandle, ref IruvcDevParam devParam);

    [DllImport("libiruvc.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int iruvc_camera_start_stream(IntPtr iruvcHandle, ref IruvcCamStreamParams streamParams);

    [DllImport("libiruvc.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int iruvc_camera_frame_get(IntPtr iruvcHandle, IntPtr getParams, IntPtr frameData, int len);

    [DllImport("libiruvc.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int iruvc_camera_stop_stream(IntPtr iruvcHandle, ref IruvcStreamStopParams stopParams);

    [DllImport("libiruvc.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int iruvc_camera_release(IntPtr iruvcHandle, ref IruvcDevParam devParam);

    [DllImport("libiruvc.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int iruvc_camera_close(IntPtr iruvcHandle);

    [DllImport("libircmd.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern void ircmd_log_register(int logLevel, IntPtr callback, IntPtr privData);

    [DllImport("libircmd.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr ircmd_create_handle(IntPtr irControlHandle);

    [DllImport("libircmd.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int ircmd_delete_handle(IntPtr ircmdHandle);

    [DllImport("libircmd.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int basic_device_info_get(IntPtr ircmdHandle, int infoType, StringBuilder data);

    [DllImport("libircmd.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int basic_ffc_update(IntPtr ircmdHandle);

    [DllImport("libircmd.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int basic_device_temp_get(IntPtr ircmdHandle, out float tempC);

    [DllImport("libircmd.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int adv_output_frame_rate_get(IntPtr ircmdHandle, out int fps);

    [DllImport("libircmd.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int adv_output_frame_rate_set(IntPtr ircmdHandle, int fps);

    [DllImport("libircmd.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int basic_palette_idx_get(IntPtr ircmdHandle, out int palette);

    [DllImport("libircmd.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int basic_palette_idx_set(IntPtr ircmdHandle, int palette);

    [DllImport("libircmd.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int basic_preview_start(IntPtr ircmdHandle, VideoOutputInfo info);

    [DllImport("libircmd.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int adv_digital_video_output_set(IntPtr ircmdHandle, VideoOutputInfo info);
}

internal sealed class VideoGateway
{
    private readonly object _sync = new();
    private byte[]? _latestJpeg;
    private DateTime _lastFrameAt = DateTime.MinValue;
    private long _frameCounter;
    private bool _streamRunning;
    private int _streamWidth;
    private int _streamHeight;
    private string? _lastError;

    public void NotifyStreamStarted(int width, int height)
    {
        lock (_sync)
        {
            _streamRunning = true;
            _streamWidth = width;
            _streamHeight = height;
            _frameCounter = 0;
            _latestJpeg = null;
            _lastError = null;
        }
    }

    public void NotifyStreamStopped(string? error = null)
    {
        lock (_sync)
        {
            _streamRunning = false;
            _streamWidth = 0;
            _streamHeight = 0;
            _latestJpeg = null;
            _lastError = error;
        }
    }

    public void Reset() => NotifyStreamStopped();

    public void SetLatestJpeg(byte[] data)
    {
        lock (_sync)
        {
            _latestJpeg = data;
            _lastFrameAt = DateTime.UtcNow;
            _frameCounter++;
        }
    }

    public byte[]? LatestJpeg()
    {
        lock (_sync)
        {
            return _latestJpeg;
        }
    }

    public object Status()
    {
        lock (_sync)
        {
            return new
            {
                running = _streamRunning,
                width = _streamWidth,
                height = _streamHeight,
                frames = _frameCounter,
                lastFrameAt = _lastFrameAt == DateTime.MinValue ? null : _lastFrameAt.ToString("o"),
                lastError = _lastError
            };
        }
    }

    public async Task WriteMjpegAsync(HttpContext ctx)
    {
        const string boundary = "frame";
        ctx.Response.Headers.CacheControl = "no-cache, no-store, must-revalidate";
        ctx.Response.Headers.Pragma = "no-cache";
        ctx.Response.Headers.Connection = "close";
        ctx.Response.ContentType = $"multipart/x-mixed-replace; boundary={boundary}";

        var cancel = ctx.RequestAborted;
        var crlf = Encoding.ASCII.GetBytes("\r\n");
        while (!cancel.IsCancellationRequested)
        {
            byte[]? jpeg;
            lock (_sync)
            {
                jpeg = _latestJpeg;
            }

            if (jpeg == null)
            {
                try { await Task.Delay(100, cancel); } catch { break; }
                continue;
            }

            var headerText = $"--{boundary}\r\nContent-Type: image/jpeg\r\nContent-Length: {jpeg.Length}\r\n\r\n";
            var headerBytes = Encoding.ASCII.GetBytes(headerText);
            try
            {
                await ctx.Response.Body.WriteAsync(headerBytes, cancel);
                await ctx.Response.Body.WriteAsync(jpeg, cancel);
                await ctx.Response.Body.WriteAsync(crlf, cancel);
                await ctx.Response.Body.FlushAsync(cancel);
                await Task.Delay(33, cancel);
            }
            catch
            {
                break;
            }
        }
    }
}

internal sealed record ConnectRequest(uint? Pid, uint? Vid, uint? Index);
internal sealed record CommandRequest(string Command, int? Value);
internal sealed record VideoStartRequest(int? Width, int? Height, int? Fps, bool? IncludeTemp, int? InfoLines, int? Mode, int? TimeoutMs, bool? SendPreviewCmd);
internal sealed record ApiResult(bool Success, string Message, object? Data = null, int? Code = null);
