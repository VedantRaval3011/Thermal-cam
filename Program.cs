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

app.MapGet("/api/camera/palettes", (CameraGateway gateway) =>
{
    var result = gateway.GetPalettes();
    return result.Success ? Results.Ok(result) : Results.BadRequest(result);
});

app.MapPost("/api/camera/palette", (PaletteRequest request, CameraGateway gateway) =>
{
    var result = gateway.SetPalette(request.Name, request.Index);
    return result.Success ? Results.Ok(result) : Results.BadRequest(result);
});

app.MapGet("/api/camera/image-settings", (CameraGateway gateway) =>
{
    var result = gateway.GetImageSettings();
    return result.Success ? Results.Ok(result) : Results.BadRequest(result);
});

app.MapPost("/api/camera/image-settings", (ImageSettingsRequest request, CameraGateway gateway) =>
{
    var result = gateway.UpdateImageSettings(request);
    return result.Success ? Results.Ok(result) : Results.BadRequest(result);
});

app.MapPost("/api/temperature/point", (PointTempRequest request, CameraGateway gateway) =>
{
    var result = gateway.GetPointTemperature(request.X, request.Y);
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
    private delegate int IntGetter(IntPtr handle, out int value);
    private const int MaxConsecutiveFrameFailures = 5;
    private const int JpegQuality = 100;
    private static readonly string[] CanonicalPalettes =
    {
        "white_hot",
        "sepia",
        "rainbow",
        "ironhead",
        "glimmer",
        "aurora",
        "red_hot",
        "jungle",
        "medical",
        "black_hot"
    };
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
    private int _streamMode = -1;
    private int _streamTimeoutMs = 5000;
    private bool _streamSendPreviewCmd;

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

    public ApiResult GetPalettes()
    {
        lock (_sync)
        {
            if (_session == null)
            {
                return new ApiResult(false, "Camera is not connected. Connect first.");
            }

            var list = ReadPaletteList(_session);
            var currentRet = Native.basic_palette_idx_get(_session.CommandHandle, out var currentIndex);
            if (currentRet != Native.IRLIB_SUCCESS)
            {
                return new ApiResult(false, "get-palette failed", null, currentRet);
            }

            var active = list.FirstOrDefault(x => x.Index == currentIndex)?.Name ?? $"palette-{currentIndex}";
            return new ApiResult(true, "OK", new { currentIndex, currentName = active, palettes = list });
        }
    }

    public ApiResult SetPalette(string? name, int? index)
    {
        lock (_sync)
        {
            if (_session == null)
            {
                return new ApiResult(false, "Camera is not connected. Connect first.");
            }

            if (!TryResolvePaletteIndex(_session, name, index, out var targetIndex, out var targetName))
            {
                return new ApiResult(false, "Unknown palette. Use /api/camera/palettes to list supported palettes.");
            }

            if (_streamThread == null)
            {
                var ret = Native.basic_palette_idx_set(_session.CommandHandle, targetIndex);
                return ret == Native.IRLIB_SUCCESS
                    ? new ApiResult(true, "Palette updated", new { palette = targetIndex, name = targetName })
                    : new ApiResult(false, "set-palette failed", null, ret);
            }

            var resume = new StreamResumeConfig(
                _streamWidth,
                _streamImageHeight,
                _streamFps,
                _streamIncludesTemp,
                _streamInfoLines,
                _streamMode,
                _streamTimeoutMs,
                _streamSendPreviewCmd);

            InternalStopStream();
            var paletteRet = Native.basic_palette_idx_set(_session.CommandHandle, targetIndex);
            if (paletteRet != Native.IRLIB_SUCCESS)
            {
                var restore = StartStream(
                    resume.Width,
                    resume.ImageHeight,
                    resume.Fps,
                    resume.IncludeTemp,
                    resume.InfoLines,
                    resume.Mode,
                    resume.TimeoutMs,
                    resume.SendPreviewCmd);

                return new ApiResult(false, "set-palette failed (preview restore attempted)", new
                {
                    palette = targetIndex,
                    name = targetName,
                    previewRestored = restore.Success,
                    restoreMessage = restore.Message
                }, paletteRet);
            }

            var restart = StartStream(
                resume.Width,
                resume.ImageHeight,
                resume.Fps,
                resume.IncludeTemp,
                resume.InfoLines,
                resume.Mode,
                resume.TimeoutMs,
                resume.SendPreviewCmd);

            if (!restart.Success)
            {
                return new ApiResult(false, "Palette updated, but failed to restart preview", new
                {
                    palette = targetIndex,
                    name = targetName,
                    restartMessage = restart.Message,
                    restartData = restart.Data
                }, restart.Code);
            }

            return new ApiResult(true, "Palette updated and preview restarted", new
            {
                palette = targetIndex,
                name = targetName,
                restarted = true,
                stream = restart.Data
            });
        }
    }

    public ApiResult GetImageSettings()
    {
        lock (_sync)
        {
            if (_session == null)
            {
                return new ApiResult(false, "Camera is not connected. Connect first.");
            }

            var data = new Dictionary<string, object?>();
            var errors = new Dictionary<string, int>();

            ReadIntSetting(_session.CommandHandle, "brightness", Native.basic_current_brightness_level_get, data, errors);
            ReadIntSetting(_session.CommandHandle, "contrast", Native.basic_current_contrast_level_get, data, errors);
            ReadIntSetting(_session.CommandHandle, "snr", Native.basic_space_noise_reduce_level_get, data, errors);
            ReadIntSetting(_session.CommandHandle, "tnr", Native.basic_time_noise_reduce_level_get, data, errors);
            ReadIntSetting(_session.CommandHandle, "dde", Native.basic_current_detail_enhance_level_get, data, errors);
            ReadIntSetting(_session.CommandHandle, "gamma", Native.basic_current_gamma_level_get, data, errors);
            ReadIntSetting(_session.CommandHandle, "sceneMode", Native.basic_scene_mode_get, data, errors);
            ReadIntSetting(_session.CommandHandle, "paletteIndex", Native.basic_palette_idx_get, data, errors);

            var zoomRet = Native.basic_center_zoom_get(_session.CommandHandle, out var zoom);
            if (zoomRet == Native.IRLIB_SUCCESS) data["zoom"] = zoom;
            else errors["zoom"] = zoomRet;

            var mirrorRet = Native.basic_mirror_and_flip_status_get(_session.CommandHandle, out var mirrorFlip);
            if (mirrorRet == Native.IRLIB_SUCCESS)
            {
                data["mirror"] = mirrorFlip is 1 or 3;
                data["flip"] = mirrorFlip is 2 or 3;
            }
            else
            {
                errors["mirrorFlip"] = mirrorRet;
            }

            if (data.TryGetValue("paletteIndex", out var paletteObj) && paletteObj is int paletteIndex)
            {
                var palettes = ReadPaletteList(_session);
                data["paletteName"] = palettes.FirstOrDefault(x => x.Index == paletteIndex)?.Name ?? $"palette-{paletteIndex}";
            }

            data["streaming"] = _streamThread != null;
            data["readErrors"] = errors;
            return new ApiResult(true, "OK", data);
        }
    }

    public ApiResult UpdateImageSettings(ImageSettingsRequest request)
    {
        lock (_sync)
        {
            if (_session == null)
            {
                return new ApiResult(false, "Camera is not connected. Connect first.");
            }

            var changed = new Dictionary<string, object?>();
            var cmd = _session.CommandHandle;

            var brightnessRet = TryApplyPercentSetting("brightness", request.Brightness, Native.basic_image_brightness_level_set, changed, cmd);
            if (brightnessRet != Native.IRLIB_SUCCESS) return new ApiResult(false, "brightness update failed", null, brightnessRet);

            var contrastRet = TryApplyPercentSetting("contrast", request.Contrast, Native.basic_image_contrast_level_set, changed, cmd);
            if (contrastRet != Native.IRLIB_SUCCESS) return new ApiResult(false, "contrast update failed", null, contrastRet);

            var snrRet = TryApplyPercentSetting("snr", request.Snr, Native.basic_space_noise_reduce_level_set, changed, cmd);
            if (snrRet != Native.IRLIB_SUCCESS) return new ApiResult(false, "snr update failed", null, snrRet);

            var tnrRet = TryApplyPercentSetting("tnr", request.Tnr, Native.basic_time_noise_reduce_level_set, changed, cmd);
            if (tnrRet != Native.IRLIB_SUCCESS) return new ApiResult(false, "tnr update failed", null, tnrRet);

            var ddeRet = TryApplyPercentSetting("dde", request.Dde, Native.basic_image_detail_enhance_level_set, changed, cmd);
            if (ddeRet != Native.IRLIB_SUCCESS) return new ApiResult(false, "dde update failed", null, ddeRet);

            var gammaRet = TryApplyPercentSetting("gamma", request.Gamma, Native.basic_gamma_rate_set, changed, cmd);
            if (gammaRet != Native.IRLIB_SUCCESS) return new ApiResult(false, "gamma update failed", null, gammaRet);

            if (request.Zoom.HasValue)
            {
                if (request.Zoom.Value < 0.0f || request.Zoom.Value > 8.0f)
                {
                    return new ApiResult(false, "zoom must be between 0.0 and 8.0");
                }

                if (request.Zoom.Value <= 0.0f)
                {
                    // 0 means keep/reset UI value without forcing SDK zoom set.
                    changed["zoom"] = 0.0f;
                }
                else
                {
                    var ret = Native.basic_center_zoom_set(cmd, request.Zoom.Value);
                    if (ret != Native.IRLIB_SUCCESS) return new ApiResult(false, "zoom update failed", null, ret);
                    changed["zoom"] = request.Zoom.Value;
                }
            }

            if (request.SceneMode.HasValue)
            {
                var ret = Native.basic_scene_mode_set(cmd, request.SceneMode.Value);
                if (ret != Native.IRLIB_SUCCESS) return new ApiResult(false, "scene mode update failed", null, ret);
                changed["sceneMode"] = request.SceneMode.Value;
            }

            if (request.Mirror.HasValue || request.Flip.HasValue)
            {
                var stateRet = Native.basic_mirror_and_flip_status_get(cmd, out var mirrorFlipState);
                if (stateRet != Native.IRLIB_SUCCESS) return new ApiResult(false, "cannot read current mirror/flip state", null, stateRet);

                var mirror = request.Mirror ?? (mirrorFlipState is 1 or 3);
                var flip = request.Flip ?? (mirrorFlipState is 2 or 3);
                var targetState = mirror && flip ? 3 : mirror ? 1 : flip ? 2 : 0;
                var setRet = Native.basic_mirror_and_flip_status_set(cmd, targetState);
                if (setRet != Native.IRLIB_SUCCESS) return new ApiResult(false, "mirror/flip update failed", null, setRet);
                changed["mirror"] = mirror;
                changed["flip"] = flip;
            }

            if (!string.IsNullOrWhiteSpace(request.PaletteName) || request.PaletteIndex.HasValue)
            {
                var paletteResult = SetPalette(request.PaletteName, request.PaletteIndex);
                if (!paletteResult.Success) return paletteResult;
                changed["palette"] = paletteResult.Data;
            }

            return new ApiResult(true, "Image settings updated", changed);
        }
    }

    public ApiResult GetPointTemperature(int x, int y)
    {
        lock (_sync)
        {
            if (_session == null)
            {
                return new ApiResult(false, "Camera is not connected. Connect first.");
            }

            if (_streamThread == null)
            {
                return new ApiResult(false, "Preview is not running. Start preview first.");
            }

            var width = _streamWidth > 0 ? _streamWidth : 640;
            var height = _streamImageHeight > 0 ? _streamImageHeight : 512;
            if (x < 0 || y < 0 || x >= width || y >= height)
            {
                return new ApiResult(false, $"Point out of range. Valid range is x:[0,{width - 1}], y:[0,{height - 1}].");
            }

            var mapX = x;
            var mapY = y;
            var mirrorFlipRet = Native.basic_mirror_and_flip_status_get(_session.CommandHandle, out var mirrorFlipState);
            if (mirrorFlipRet == Native.IRLIB_SUCCESS)
            {
                var mirror = mirrorFlipState is 1 or 3;
                var flip = mirrorFlipState is 2 or 3;
                if (mirror) mapX = width - 1 - mapX;
                if (flip) mapY = height - 1 - mapY;
            }

            var point = new Native.IrcmdPoint
            {
                x = (ushort)mapX,
                y = (ushort)mapY
            };

            var pointRet = Native.basic_point_temp_info_get(_session.CommandHandle, point, out var pointTempRaw);
            if (pointRet != Native.IRLIB_SUCCESS)
            {
                return new ApiResult(false, "point temperature read failed", null, pointRet);
            }

            // Use a small neighborhood average to avoid unstable single-pixel spikes.
            const int radius = 2;
            var sx = Math.Max(0, mapX - radius);
            var sy = Math.Max(0, mapY - radius);
            var ex = Math.Min(width - 1, mapX + radius);
            var ey = Math.Min(height - 1, mapY + radius);
            var rect = new Native.IrcmdRect
            {
                start_point = new Native.IrcmdPoint { x = (ushort)sx, y = (ushort)sy },
                end_point = new Native.IrcmdPoint { x = (ushort)ex, y = (ushort)ey }
            };

            var rectRet = Native.basic_rect_temp_info_get(_session.CommandHandle, rect, out var rectTempInfo);
            var avgTemp = rectRet == Native.IRLIB_SUCCESS ? rectTempInfo.ave_temp : pointTempRaw;
            var maxTemp = rectRet == Native.IRLIB_SUCCESS ? rectTempInfo.max_min_temp_info.max_temp : pointTempRaw;
            var minTemp = rectRet == Native.IRLIB_SUCCESS ? rectTempInfo.max_min_temp_info.min_temp : pointTempRaw;

            return new ApiResult(true, "OK", new
            {
                x,
                y,
                measuredX = mapX,
                measuredY = mapY,
                mirrorFlipState = mirrorFlipRet == Native.IRLIB_SUCCESS ? mirrorFlipState : -1,
                tempC = pointTempRaw,
                pointTempRaw = pointTempRaw,
                areaAvgTempC = avgTemp,
                areaMinTempC = minTemp,
                areaMaxTempC = maxTemp,
                areaSize = $"{ex - sx + 1}x{ey - sy + 1}",
                source = "Camera SDK command channel (basic_point_temp_info_get + basic_rect_temp_info_get)",
                note = "Displayed tempC is direct SDK point temperature (unmodified). Area stats are additional SDK reads."
            });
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
            _streamMode = mode;
            _streamTimeoutMs = timeoutMs;
            _streamSendPreviewCmd = sendPreviewCmd;
        }

        _video.NotifyStreamStarted(width, imageHeight, fps);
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
        var jpegParams = new int[] { (int)ImwriteFlags.JpegQuality, JpegQuality, (int)ImwriteFlags.JpegOptimize, 1 };
        var failures = 0;
        string? streamError = null;

        try
        {
            using var yuyv = Mat.FromPixelData(imageHeight, width, MatType.CV_8UC2, rawBuf);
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

    private sealed record StreamResumeConfig(
        int Width,
        int ImageHeight,
        int Fps,
        bool IncludeTemp,
        int InfoLines,
        int Mode,
        int TimeoutMs,
        bool SendPreviewCmd);

    private static int TryApplyPercentSetting(string key, int? value, Func<IntPtr, int, int> setter, IDictionary<string, object?> changed, IntPtr cmdHandle)
    {
        if (!value.HasValue)
        {
            return Native.IRLIB_SUCCESS;
        }

        if (value.Value < 0 || value.Value > 100)
        {
            return -1;
        }

        var ret = setter(cmdHandle, value.Value);
        if (ret == Native.IRLIB_SUCCESS)
        {
            changed[key] = value.Value;
        }
        return ret;
    }

    private static void ReadIntSetting(IntPtr cmdHandle, string key, IntGetter getter, IDictionary<string, object?> values, IDictionary<string, int> errors)
    {
        var ret = getter(cmdHandle, out var value);
        if (ret == Native.IRLIB_SUCCESS)
        {
            values[key] = value;
        }
        else
        {
            errors[key] = ret;
        }
    }

    private static bool TryResolvePaletteIndex(CameraSession session, string? name, int? index, out int targetIndex, out string targetName)
    {
        targetIndex = -1;
        targetName = string.Empty;

        var all = ReadPaletteList(session);
        if (index.HasValue)
        {
            targetIndex = index.Value;
            var selectedIndex = targetIndex;
            targetName = all.FirstOrDefault(x => x.Index == selectedIndex)?.Name ?? $"palette-{targetIndex}";
            return targetIndex >= 0;
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        var normalized = NormalizePaletteName(name);
        var alias = BuildPaletteAliasMap(all);
        if (alias.TryGetValue(normalized, out var preferredIndex))
        {
            targetIndex = preferredIndex;
            var selectedIndex = targetIndex;
            targetName = all.FirstOrDefault(x => x.Index == selectedIndex)?.Name ?? name.Trim();
            return true;
        }

        var canonicalIdx = Array.FindIndex(CanonicalPalettes, p => NormalizePaletteName(p) == normalized);
        if (canonicalIdx >= 0 && canonicalIdx < all.Count)
        {
            var fallback = all.OrderBy(p => p.Index).ElementAt(canonicalIdx);
            targetIndex = fallback.Index;
            targetName = fallback.Name;
            return true;
        }

        var match = all.FirstOrDefault(p => NormalizePaletteName(p.Name) == normalized);
        if (match is not null)
        {
            targetIndex = match.Index;
            targetName = match.Name;
            return true;
        }

        return false;
    }

    private static Dictionary<string, int> BuildPaletteAliasMap(IReadOnlyCollection<PaletteItem> palettes)
    {
        var map = palettes.ToDictionary(p => NormalizePaletteName(p.Name), p => p.Index, StringComparer.Ordinal);

        void AddIfFound(string alias, params string[] hints)
        {
            if (map.ContainsKey(alias))
            {
                return;
            }

            var match = palettes.FirstOrDefault(p =>
            {
                var normalized = NormalizePaletteName(p.Name);
                return hints.Any(h => normalized.Contains(h, StringComparison.Ordinal));
            });

            if (match is not null)
            {
                map[alias] = match.Index;
            }
        }

        AddIfFound("whitehot", "whitehot", "white");
        AddIfFound("blackhot", "blackhot", "black");
        AddIfFound("rainbow", "rainbow");
        AddIfFound("sepia", "sepia");
        AddIfFound("ironhead", "iron", "hotiron");
        AddIfFound("glimmer", "glimmer");
        AddIfFound("aurora", "aurora", "aroura", "auroura");
        AddIfFound("aroura", "aurora", "aroura", "auroura");
        AddIfFound("redhot", "redhot", "red");
        AddIfFound("jungle", "jungle");
        AddIfFound("medical", "medical", "med");
        AddIfFound("iron", "iron", "hotiron");
        return map;
    }

    private static List<PaletteItem> ReadPaletteList(CameraSession session)
    {
        var list = new Dictionary<int, PaletteItem>();

        var paletteNumRet = Native.basic_palette_num_get(session.CommandHandle, out var count);
        if (paletteNumRet == Native.IRLIB_SUCCESS && count > 0)
        {
            for (var i = 0; i < count; i++)
            {
                var nameBuffer = new StringBuilder(32);
                var nameRet = Native.basic_palette_name_get(session.CommandHandle, i, nameBuffer);
                if (nameRet == Native.IRLIB_SUCCESS)
                {
                    var sdkName = nameBuffer.ToString().Trim();
                    if (!string.IsNullOrWhiteSpace(sdkName))
                    {
                        list[i] = new PaletteItem(i, sdkName);
                    }
                }
            }
        }

        if (list.Count > 0)
        {
            return list.Values.OrderBy(p => p.Index).ToList();
        }

        return CanonicalPalettes.Select((name, i) => new PaletteItem(i, name)).ToList();
    }

    private static string NormalizePaletteName(string value)
    {
        return new string(value.Where(c => !char.IsWhiteSpace(c) && c != '_' && c != '-').ToArray()).ToLowerInvariant();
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
    public struct IrcmdPoint
    {
        public ushort x;
        public ushort y;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct IrcmdRect
    {
        public IrcmdPoint start_point;
        public IrcmdPoint end_point;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MaxMinTempInfo
    {
        public float max_temp;
        public float min_temp;
        public IrcmdPoint max_temp_point;
        public IrcmdPoint min_temp_point;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct LineRectTempInfo
    {
        public float ave_temp;
        public MaxMinTempInfo max_min_temp_info;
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
    public static extern int basic_palette_num_get(IntPtr ircmdHandle, out int colorNumber);

    [DllImport("libircmd.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int basic_palette_name_get(IntPtr ircmdHandle, int colorIndex, StringBuilder colorName);

    [DllImport("libircmd.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int basic_point_temp_info_get(IntPtr ircmdHandle, IrcmdPoint pointPos, out float pointTempValue);

    [DllImport("libircmd.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int basic_rect_temp_info_get(IntPtr ircmdHandle, IrcmdRect rectPos, out LineRectTempInfo rectTempInfo);

    [DllImport("libircmd.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int basic_image_brightness_level_set(IntPtr ircmdHandle, int level);

    [DllImport("libircmd.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int basic_current_brightness_level_get(IntPtr ircmdHandle, out int level);

    [DllImport("libircmd.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int basic_image_contrast_level_set(IntPtr ircmdHandle, int level);

    [DllImport("libircmd.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int basic_current_contrast_level_get(IntPtr ircmdHandle, out int level);

    [DllImport("libircmd.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int basic_image_detail_enhance_level_set(IntPtr ircmdHandle, int level);

    [DllImport("libircmd.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int basic_current_detail_enhance_level_get(IntPtr ircmdHandle, out int level);

    [DllImport("libircmd.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int basic_time_noise_reduce_level_set(IntPtr ircmdHandle, int level);

    [DllImport("libircmd.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int basic_time_noise_reduce_level_get(IntPtr ircmdHandle, out int level);

    [DllImport("libircmd.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int basic_space_noise_reduce_level_set(IntPtr ircmdHandle, int level);

    [DllImport("libircmd.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int basic_space_noise_reduce_level_get(IntPtr ircmdHandle, out int level);

    [DllImport("libircmd.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int basic_gamma_rate_set(IntPtr ircmdHandle, int rate);

    [DllImport("libircmd.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int basic_current_gamma_level_get(IntPtr ircmdHandle, out int rate);

    [DllImport("libircmd.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int basic_center_zoom_set(IntPtr ircmdHandle, float scale);

    [DllImport("libircmd.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int basic_center_zoom_get(IntPtr ircmdHandle, out float scale);

    [DllImport("libircmd.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int basic_mirror_and_flip_status_set(IntPtr ircmdHandle, int value);

    [DllImport("libircmd.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int basic_mirror_and_flip_status_get(IntPtr ircmdHandle, out int value);

    [DllImport("libircmd.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int basic_scene_mode_set(IntPtr ircmdHandle, int mode);

    [DllImport("libircmd.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int basic_scene_mode_get(IntPtr ircmdHandle, out int mode);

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
    private int _streamFps;
    private string? _lastError;

    public void NotifyStreamStarted(int width, int height, int fps)
    {
        lock (_sync)
        {
            _streamRunning = true;
            _streamWidth = width;
            _streamHeight = height;
            _streamFps = fps <= 0 ? 30 : fps;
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
            _streamFps = 0;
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
                fps = _streamFps,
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
            int streamFps;
            lock (_sync)
            {
                jpeg = _latestJpeg;
                streamFps = _streamFps <= 0 ? 30 : _streamFps;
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
                await Task.Delay(Math.Max(1, 1000 / streamFps), cancel);
            }
            catch
            {
                break;
            }
        }
    }
}

internal sealed record PaletteItem(int Index, string Name);
internal sealed record ConnectRequest(uint? Pid, uint? Vid, uint? Index);
internal sealed record CommandRequest(string Command, int? Value);
internal sealed record PaletteRequest(string? Name, int? Index);
internal sealed record PointTempRequest(int X, int Y);
internal sealed record ImageSettingsRequest(
    int? Brightness,
    int? Contrast,
    int? Snr,
    int? Tnr,
    int? Dde,
    int? Gamma,
    float? Zoom,
    bool? Mirror,
    bool? Flip,
    int? SceneMode,
    string? PaletteName,
    int? PaletteIndex);
internal sealed record VideoStartRequest(int? Width, int? Height, int? Fps, bool? IncludeTemp, int? InfoLines, int? Mode, int? TimeoutMs, bool? SendPreviewCmd);
internal sealed record ApiResult(bool Success, string Message, object? Data = null, int? Code = null);
