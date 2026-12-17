using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace LivePlayerWin.Player;

public enum UpscalePreset
{
    Original = 0,
    SportBalanced = 1,
    Ultra4K = 2
}

public enum FrameBoostMode
{
    Off = 0,
    SharpOversample = 1,
    SmoothMitchell = 2
}

public sealed record PlaybackStats(
    bool IsPlaying,
    int SourceWidth,
    int SourceHeight,
    int OutputWidth,
    int OutputHeight,
    double SourceFps,
    double OutputFps,
    double DisplayFps,
    double VideoBitrateKbps,
    long DroppedFrames,
    string HwDecCurrent,
    UpscalePreset UpscalePreset,
    FrameBoostMode FrameBoostMode,
    bool IsInterpolationActive,
    bool IsSmartBypassTriggered,
    string ActiveShaderName);

public sealed class MpvController : IDisposable
{
    private const double SmartBypassFpsThreshold = 45.0;

    private readonly object _handleLock = new();
    private readonly object _logLock = new();
    private readonly string _logFilePath = Path.Combine(AppContext.BaseDirectory, "mpv.log");
    private readonly string _shadersDir = Path.Combine(AppContext.BaseDirectory, "shaders");

    private IntPtr _handle;
    private Thread? _eventThread;
    private volatile bool _stopEvents;
    private bool _disposed;
    private string? _currentChannelName;
    private string? _lastErrorDetail;

    private UpscalePreset _upscalePreset = UpscalePreset.Original;
    private FrameBoostMode _frameBoostMode = FrameBoostMode.Off;
    private bool _smartBypassEnabled = true;
    private bool _isInterpolationActive;
    private bool _isSmartBypassTriggered;
    private string _activeShaderName = "بدون";
    private string? _lastAppliedTscale;

    public bool IsInitialized
    {
        get
        {
            lock (_handleLock)
            {
                return _handle != IntPtr.Zero && !_disposed;
            }
        }
    }

    public UpscalePreset CurrentUpscalePreset => _upscalePreset;
    public FrameBoostMode CurrentFrameBoostMode => _frameBoostMode;
    public bool SmartBypassEnabled => _smartBypassEnabled;

    public event Action<string>? StatusChanged;

    public void Initialize(IntPtr windowHandle)
    {
        if (windowHandle == IntPtr.Zero)
        {
            throw new ArgumentException("معرّف نافذة العرض غير صالح.", nameof(windowHandle));
        }

        ResetLogFile();

        var handle = MpvNative.mpv_create();
        if (handle == IntPtr.Zero)
        {
            throw new InvalidOperationException("فشل إنشاء محرك libmpv.");
        }

        var configPath = Path.Combine(AppContext.BaseDirectory, "config", "mpv.conf");
        if (File.Exists(configPath))
        {
            var cfgResult = MpvNative.mpv_load_config_file(handle, configPath);
            if (cfgResult < 0)
            {
                MpvNative.mpv_terminate_destroy(handle);
                throw new InvalidOperationException(
                    $"تعذّر تحميل ملف الإعدادات: {MpvNative.GetErrorString(cfgResult)}");
            }
        }
        else
        {
            // قيم احتياطية متوافقة مع AMD Radeon وسيرفرات IPTV في حال حذف mpv.conf
            MpvNative.mpv_set_option_string(handle, "vo", "gpu-next");
            MpvNative.mpv_set_option_string(handle, "gpu-api", "d3d11");
            MpvNative.mpv_set_option_string(handle, "hwdec", "d3d11va");
            MpvNative.mpv_set_option_string(handle, "user-agent", "VLC/3.0.20 LibVLC/3.0.20");
            MpvNative.mpv_set_option_string(handle, "tls-verify", "no");
            MpvNative.mpv_set_option_string(handle, "osd-level", "0");
            MpvNative.mpv_set_option_string(handle, "osc", "no");
        }

        long wid = windowHandle.ToInt64();
        var widResult = MpvNative.mpv_set_option(handle, "wid", MpvNative.MpvFormatInt64, ref wid);
        if (widResult < 0)
        {
            MpvNative.mpv_terminate_destroy(handle);
            throw new InvalidOperationException(
                $"تعذّر ربط نافذة العرض بـ mpv: {MpvNative.GetErrorString(widResult)}");
        }

        var initResult = MpvNative.mpv_initialize(handle);
        if (initResult < 0)
        {
            MpvNative.mpv_terminate_destroy(handle);
            throw new InvalidOperationException(
                $"فشل تهيئة libmpv: {MpvNative.GetErrorString(initResult)}");
        }

        lock (_handleLock)
        {
            _handle = handle;
        }

        // تسجيل التحذيرات والأخطاء فقط لمنع إبطاء حلقة الأحداث
        MpvNative.mpv_request_log_messages(handle, "warn");
        StartEventLoop();
    }

    public void Play(string streamUrl, string? channelName = null)
    {
        EnsureReady();

        if (string.IsNullOrWhiteSpace(streamUrl))
        {
            throw new ArgumentException("أدخل رابط بث مباشر صالحاً.", nameof(streamUrl));
        }

        _currentChannelName = string.IsNullOrWhiteSpace(channelName) ? null : channelName.Trim();
        _lastErrorDetail = null;

        var trimmedUrl = streamUrl.Trim();
        WriteLog($"[APP] Play requested: {_currentChannelName ?? "Direct URL"}");
        RaiseStatus(_currentChannelName is null
            ? "جاري الاتصال بالبث..."
            : $"جاري الاتصال بقناة: {_currentChannelName}...");

        SendCommandAsync("loadfile", trimmedUrl, "replace");
    }

    public void Stop()
    {
        if (!IsInitialized)
        {
            return;
        }

        _currentChannelName = null;
        SendCommandAsync("stop");
        RaiseStatus("تم إيقاف البث.");
    }

    public void SetVolume(double volume)
    {
        if (!IsInitialized)
        {
            return;
        }

        var clamped = Math.Clamp(Math.Round(volume), 0, 100);
        var value = clamped.ToString(CultureInfo.InvariantCulture);
        TrySendCommandAsync("set", "volume", value);
    }

    public void SetMute(bool muted)
    {
        if (!IsInitialized)
        {
            return;
        }

        var value = muted ? "yes" : "no";
        TrySendCommandAsync("set", "mute", value);
    }

    public string ApplyUpscalePreset(UpscalePreset preset)
    {
        _upscalePreset = preset;

        if (!IsInitialized)
        {
            return "محرك التشغيل غير جاهز.";
        }

        // مسح أي شيدر سابق قبل تطبيق الوضع الجديد
        TrySendCommandAsync("change-list", "glsl-shaders", "clr", string.Empty);

        switch (preset)
        {
            case UpscalePreset.Original:
                TrySendCommandAsync("set", "scale", "bilinear");
                TrySendCommandAsync("set", "cscale", "bilinear");
                TrySendCommandAsync("set", "dscale", "bilinear");
                TrySendCommandAsync("set", "scale-antiring", "0");
                TrySendCommandAsync("set", "deband", "no");
                _activeShaderName = "بدون";
                WriteLog("[UPSCALE] Preset applied: Original");
                return "وضع الصورة: أصلي (بدون معالجة 4K — للمقارنة)";

            case UpscalePreset.SportBalanced:
                TrySendCommandAsync("set", "scale", "spline36");
                TrySendCommandAsync("set", "cscale", "spline36");
                TrySendCommandAsync("set", "dscale", "mitchell");
                TrySendCommandAsync("set", "scale-antiring", "0.5");
                TrySendCommandAsync("set", "deband", "yes");
                TrySendCommandAsync("set", "deband-iterations", "1");
                TrySendCommandAsync("set", "deband-threshold", "32");
                TrySendCommandAsync("set", "deband-range", "16");
                TrySendCommandAsync("set", "deband-grain", "0");
                ApplyShaderIfExists("cas-sport.glsl");
                WriteLog($"[UPSCALE] Preset applied: SportBalanced (shader={_activeShaderName})");
                return $"وضع الصورة: رياضي 4K متوازن (Spline36 + Deband + {_activeShaderName})";

            case UpscalePreset.Ultra4K:
                TrySendCommandAsync("set", "scale", "ewa_lanczossharp");
                TrySendCommandAsync("set", "cscale", "ewa_lanczossharp");
                TrySendCommandAsync("set", "dscale", "mitchell");
                TrySendCommandAsync("set", "scale-antiring", "0.7");
                TrySendCommandAsync("set", "deband", "yes");
                TrySendCommandAsync("set", "deband-iterations", "2");
                TrySendCommandAsync("set", "deband-threshold", "48");
                TrySendCommandAsync("set", "deband-range", "16");
                TrySendCommandAsync("set", "deband-grain", "0");
                ApplyShaderIfExists("cas-ultra.glsl");
                WriteLog($"[UPSCALE] Preset applied: Ultra4K (shader={_activeShaderName})");
                return $"وضع الصورة: أقصى جودة 4K (EWA Lanczos + {_activeShaderName})";

            default:
                _activeShaderName = "بدون";
                return "وضع الصورة: افتراضي";
        }
    }

    public string ApplyFrameBoost(FrameBoostMode mode, bool smartBypassEnabled)
    {
        _frameBoostMode = mode;
        _smartBypassEnabled = smartBypassEnabled;

        if (!IsInitialized)
        {
            return "محرك التشغيل غير جاهز.";
        }

        var sourceFps = ReadSourceFps();
        EvaluateAndApplyFrameBoost(sourceFps, forceApply: true);

        if (mode == FrameBoostMode.Off)
        {
            return "رفع الفريمات: متوقف (فريمات القناة الأصلية)";
        }

        if (_isSmartBypassTriggered)
        {
            return $"التجاوز الذكي مفعّل: القناة أصلية ({Math.Round(sourceFps, 1).ToString(CultureInfo.InvariantCulture)}fps) ولا تحتاج تنعيم";
        }

        var modeLabel = mode == FrameBoostMode.SharpOversample
            ? "تنعيم حاد (Oversample)"
            : "تنعيم ناعم (Mitchell)";

        return $"رفع الفريمات مفعّل: {modeLabel}";
    }

    public PlaybackStats GetLiveStats()
    {
        lock (_handleLock)
        {
            if (_handle == IntPtr.Zero || _disposed)
            {
                return CreateEmptyStats();
            }

            var idleRaw = MpvNative.GetPropertyString(_handle, "idle-active");
            var isIdle = string.Equals(idleRaw, "yes", StringComparison.OrdinalIgnoreCase);

            var srcW = ParseInt(MpvNative.GetPropertyString(_handle, "video-params/w"));
            var srcH = ParseInt(MpvNative.GetPropertyString(_handle, "video-params/h"));
            var outW = ParseInt(MpvNative.GetPropertyString(_handle, "osd-width"));
            var outH = ParseInt(MpvNative.GetPropertyString(_handle, "osd-height"));

            var containerFps = ParseDouble(MpvNative.GetPropertyString(_handle, "container-fps"));
            var estimatedFps = ParseDouble(MpvNative.GetPropertyString(_handle, "estimated-vf-fps"));
            var displayFps = ParseDouble(MpvNative.GetPropertyString(_handle, "display-fps"));
            var sourceFps = containerFps > 0 ? containerFps : estimatedFps;

            var bitrateBits = ParseDouble(MpvNative.GetPropertyString(_handle, "video-bitrate"));
            var bitrateKbps = bitrateBits > 0 ? bitrateBits / 1000.0 : 0.0;

            var voDropped = ParseLong(MpvNative.GetPropertyString(_handle, "frame-drop-count"));
            var decDropped = ParseLong(MpvNative.GetPropertyString(_handle, "decoder-frame-drop-count"));
            var totalDropped = Math.Max(0, voDropped) + Math.Max(0, decDropped);

            var hwdec = MpvNative.GetPropertyString(_handle, "hwdec-current");
            if (string.IsNullOrWhiteSpace(hwdec) || string.Equals(hwdec, "no", StringComparison.OrdinalIgnoreCase))
            {
                hwdec = "CPU";
            }

            if (!isIdle && sourceFps > 0)
            {
                EvaluateAndApplyFrameBoostLocked(sourceFps, forceApply: false);
            }

            return new PlaybackStats(
                IsPlaying: !isIdle && srcW > 0 && srcH > 0,
                SourceWidth: srcW,
                SourceHeight: srcH,
                OutputWidth: outW,
                OutputHeight: outH,
                SourceFps: sourceFps,
                OutputFps: estimatedFps > 0 ? estimatedFps : sourceFps,
                DisplayFps: displayFps,
                VideoBitrateKbps: bitrateKbps,
                DroppedFrames: totalDropped,
                HwDecCurrent: hwdec,
                UpscalePreset: _upscalePreset,
                FrameBoostMode: _frameBoostMode,
                IsInterpolationActive: _isInterpolationActive,
                IsSmartBypassTriggered: _isSmartBypassTriggered,
                ActiveShaderName: _activeShaderName);
        }
    }

    private PlaybackStats CreateEmptyStats() => new(
        IsPlaying: false,
        SourceWidth: 0,
        SourceHeight: 0,
        OutputWidth: 0,
        OutputHeight: 0,
        SourceFps: 0,
        OutputFps: 0,
        DisplayFps: 0,
        VideoBitrateKbps: 0,
        DroppedFrames: 0,
        HwDecCurrent: "-",
        UpscalePreset: _upscalePreset,
        FrameBoostMode: _frameBoostMode,
        IsInterpolationActive: _isInterpolationActive,
        IsSmartBypassTriggered: _isSmartBypassTriggered,
        ActiveShaderName: _activeShaderName);

    private void ApplyShaderIfExists(string fileName)
    {
        var fullPath = Path.Combine(_shadersDir, fileName);
        if (!File.Exists(fullPath))
        {
            _activeShaderName = "غير موجود";
            WriteLog($"[WARN][UPSCALE] Shader file not found: {fullPath}");
            return;
        }

        var normalizedPath = fullPath.Replace('\\', '/');
        TrySendCommandAsync("change-list", "glsl-shaders", "append", normalizedPath);
        _activeShaderName = fileName;
    }

    private double ReadSourceFps()
    {
        lock (_handleLock)
        {
            if (_handle == IntPtr.Zero || _disposed)
            {
                return 0;
            }

            var containerFps = ParseDouble(MpvNative.GetPropertyString(_handle, "container-fps"));
            if (containerFps > 0)
            {
                return containerFps;
            }

            return ParseDouble(MpvNative.GetPropertyString(_handle, "estimated-vf-fps"));
        }
    }

    private void EvaluateAndApplyFrameBoost(double sourceFps, bool forceApply)
    {
        lock (_handleLock)
        {
            if (_handle == IntPtr.Zero || _disposed)
            {
                return;
            }

            EvaluateAndApplyFrameBoostLocked(sourceFps, forceApply);
        }
    }

    private void EvaluateAndApplyFrameBoostLocked(double sourceFps, bool forceApply)
    {
        var shouldBypass = _frameBoostMode != FrameBoostMode.Off
                           && _smartBypassEnabled
                           && sourceFps >= SmartBypassFpsThreshold;

        var wantInterpolation = _frameBoostMode != FrameBoostMode.Off && !shouldBypass;
        var targetTscale = _frameBoostMode == FrameBoostMode.SmoothMitchell ? "mitchell" : "oversample";

        var stateChanged = forceApply
                           || wantInterpolation != _isInterpolationActive
                           || shouldBypass != _isSmartBypassTriggered
                           || (wantInterpolation && !string.Equals(targetTscale, _lastAppliedTscale, StringComparison.Ordinal));

        _isInterpolationActive = wantInterpolation;
        _isSmartBypassTriggered = shouldBypass;

        if (!stateChanged)
        {
            return;
        }

        if (wantInterpolation)
        {
            _lastAppliedTscale = targetTscale;
            SendCommandAsyncLocked("set", "video-sync", "display-resample");
            SendCommandAsyncLocked("set", "tscale", targetTscale);
            SendCommandAsyncLocked("set", "interpolation", "yes");
            WriteLog($"[FPS] Interpolation ON (tscale={targetTscale}, sourceFps={sourceFps:F1})");
        }
        else
        {
            _lastAppliedTscale = null;
            SendCommandAsyncLocked("set", "interpolation", "no");
            SendCommandAsyncLocked("set", "video-sync", "audio");
            WriteLog($"[FPS] Interpolation OFF (smartBypass={shouldBypass}, sourceFps={sourceFps:F1})");
        }
    }

    private void StartEventLoop()
    {
        _stopEvents = false;
        _eventThread = new Thread(EventLoop)
        {
            Name = "MpvEventLoop",
            IsBackground = true
        };
        _eventThread.Start();
    }

    private void EventLoop()
    {
        while (!_stopEvents)
        {
            IntPtr handle;
            lock (_handleLock)
            {
                handle = _handle;
            }

            if (handle == IntPtr.Zero)
            {
                return;
            }

            var eventPtr = MpvNative.mpv_wait_event(handle, 0.25);
            if (eventPtr == IntPtr.Zero)
            {
                continue;
            }

            var ev = Marshal.PtrToStructure<MpvNative.MpvEvent>(eventPtr);
            switch (ev.EventId)
            {
                case MpvNative.MpvEventNone:
                    break;

                case MpvNative.MpvEventShutdown:
                    return;

                case MpvNative.MpvEventLogMessage:
                    HandleLogMessage(ev.Data);
                    break;

                case MpvNative.MpvEventStartFile:
                    RaiseStatus(_currentChannelName is null
                        ? "جاري فتح رابط البث المباشر..."
                        : $"جاري فتح القناة: {_currentChannelName}...");
                    break;

                case MpvNative.MpvEventFileLoaded:
                case MpvNative.MpvEventVideoReconfig:
                case MpvNative.MpvEventPlaybackRestart:
                    ReportPlayingStreamInfo();
                    break;

                case MpvNative.MpvEventEndFile:
                    HandleEndFile(ev.Data);
                    break;
            }
        }
    }

    private void HandleLogMessage(IntPtr dataPtr)
    {
        if (dataPtr == IntPtr.Zero)
        {
            return;
        }

        var msg = Marshal.PtrToStructure<MpvNative.MpvEventLogMessageData>(dataPtr);
        var prefix = Marshal.PtrToStringUTF8(msg.Prefix) ?? "mpv";
        var level = Marshal.PtrToStringUTF8(msg.Level) ?? "warn";
        var text = (Marshal.PtrToStringUTF8(msg.Text) ?? string.Empty).Trim();

        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        WriteLog($"[{level.ToUpperInvariant()}][{prefix}] {text}");

        if (level is "error" or "fatal")
        {
            _lastErrorDetail = text;
        }
    }

    private void ReportPlayingStreamInfo()
    {
        string? width;
        string? height;
        double fps;

        lock (_handleLock)
        {
            if (_handle == IntPtr.Zero || _disposed)
            {
                return;
            }

            width = MpvNative.GetPropertyString(_handle, "video-params/w");
            height = MpvNative.GetPropertyString(_handle, "video-params/h");
            var containerFps = ParseDouble(MpvNative.GetPropertyString(_handle, "container-fps"));
            var estimatedFps = ParseDouble(MpvNative.GetPropertyString(_handle, "estimated-vf-fps"));
            fps = containerFps > 0 ? containerFps : estimatedFps;

            if (fps > 0)
            {
                EvaluateAndApplyFrameBoostLocked(fps, forceApply: false);
            }
        }

        var details = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(width) && !string.IsNullOrWhiteSpace(height))
        {
            details.Append($"{width}x{height}");
        }

        if (fps > 0)
        {
            if (details.Length > 0)
            {
                details.Append(" @ ");
            }

            details.Append($"{Math.Round(fps, 1).ToString(CultureInfo.InvariantCulture)}fps");
        }

        var prefix = _currentChannelName is null
            ? "البث يعمل"
            : $"يعمل الآن: {_currentChannelName}";

        RaiseStatus(details.Length > 0 ? $"{prefix} ({details})" : prefix);
    }

    private void HandleEndFile(IntPtr dataPtr)
    {
        if (dataPtr == IntPtr.Zero)
        {
            return;
        }

        var endInfo = Marshal.PtrToStructure<MpvNative.MpvEventEndFileData>(dataPtr);
        WriteLog($"[EVENT] EndFile reason={endInfo.Reason}, error={endInfo.Error}");

        switch (endInfo.Reason)
        {
            case MpvNative.MpvEndFileReasonError:
                var errorText = !string.IsNullOrWhiteSpace(_lastErrorDetail)
                    ? _lastErrorDetail
                    : MpvNative.GetErrorString(endInfo.Error);
                RaiseStatus($"فشل تشغيل البث: {errorText} (راجع ملف mpv.log)");
                break;

            case MpvNative.MpvEndFileReasonEof:
                RaiseStatus("انقطع البث من السيرفر أو انتهى الاتصال.");
                break;

            case MpvNative.MpvEndFileReasonRedirect:
                RaiseStatus("تمت إعادة توجيه رابط البث...");
                break;

            case MpvNative.MpvEndFileReasonStop:
                RaiseStatus("تم إيقاف البث.");
                break;
        }
    }

    private void SendCommandAsync(params string[] args)
    {
        int result;
        lock (_handleLock)
        {
            if (_handle == IntPtr.Zero || _disposed)
            {
                throw new InvalidOperationException("محرك التشغيل غير مهيأ.");
            }

            result = SendCommandAsyncLocked(args);
        }

        CheckResult(result, args[0]);
    }

    private void TrySendCommandAsync(params string[] args)
    {
        int result;
        lock (_handleLock)
        {
            if (_handle == IntPtr.Zero || _disposed)
            {
                return;
            }

            result = SendCommandAsyncLocked(args);
        }

        if (result < 0)
        {
            WriteLog($"[WARN][CMD] Failed '{string.Join(' ', args)}': {MpvNative.GetErrorString(result)}");
        }
    }

    private int SendCommandAsyncLocked(params string[] args)
    {
        var pointers = new IntPtr[args.Length + 1];
        try
        {
            for (var i = 0; i < args.Length; i++)
            {
                pointers[i] = Marshal.StringToCoTaskMemUTF8(args[i]);
            }

            pointers[^1] = IntPtr.Zero;
            return MpvNative.mpv_command_async(_handle, 0, pointers);
        }
        finally
        {
            for (var i = 0; i < args.Length; i++)
            {
                if (pointers[i] != IntPtr.Zero)
                {
                    Marshal.FreeCoTaskMem(pointers[i]);
                }
            }
        }
    }

    private static int ParseInt(string? raw)
    {
        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var val)
            ? val
            : 0;
    }

    private static long ParseLong(string? raw)
    {
        return long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var val)
            ? val
            : 0;
    }

    private static double ParseDouble(string? raw)
    {
        return double.TryParse(raw, NumberStyles.Any, CultureInfo.InvariantCulture, out var val)
            ? val
            : 0.0;
    }

    private void RaiseStatus(string message)
    {
        StatusChanged?.Invoke(message);
    }

    private void ResetLogFile()
    {
        try
        {
            lock (_logLock)
            {
                File.WriteAllText(
                    _logFilePath,
                    $"=== LivePlayerWin Log ({DateTime.Now:yyyy-MM-dd HH:mm:ss}) ==={Environment.NewLine}",
                    Encoding.UTF8);
            }
        }
        catch
        {
            // تجاهل خطأ الكتابة في السجل
        }
    }

    private void WriteLog(string line)
    {
        try
        {
            lock (_logLock)
            {
                File.AppendAllText(
                    _logFilePath,
                    $"{DateTime.Now:HH:mm:ss} {line}{Environment.NewLine}",
                    Encoding.UTF8);
            }
        }
        catch
        {
            // تجاهل خطأ الكتابة في السجل
        }
    }

    private void EnsureReady()
    {
        if (!IsInitialized)
        {
            throw new InvalidOperationException("محرك التشغيل غير مهيأ.");
        }
    }

    private static void CheckResult(int result, string action)
    {
        if (result < 0)
        {
            throw new InvalidOperationException(
                $"فشل الأمر ({action}): {MpvNative.GetErrorString(result)}");
        }
    }

    private void DestroyHandle()
    {
        _stopEvents = true;

        IntPtr handleToWake;
        lock (_handleLock)
        {
            handleToWake = _handle;
        }

        if (handleToWake != IntPtr.Zero)
        {
            MpvNative.mpv_wakeup(handleToWake);
        }

        if (_eventThread is not null && _eventThread.IsAlive && Thread.CurrentThread != _eventThread)
        {
            _eventThread.Join(1500);
        }

        _eventThread = null;

        lock (_handleLock)
        {
            if (_handle != IntPtr.Zero)
            {
                MpvNative.mpv_terminate_destroy(_handle);
                _handle = IntPtr.Zero;
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        DestroyHandle();
        _disposed = true;
    }
}
