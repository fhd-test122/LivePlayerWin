using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace LivePlayerWin.Player;

public sealed class MpvController : IDisposable
{
    private readonly object _logLock = new();
    private readonly string _logFilePath = Path.Combine(AppContext.BaseDirectory, "mpv.log");

    private IntPtr _handle;
    private Thread? _eventThread;
    private volatile bool _stopEvents;
    private bool _disposed;
    private string? _currentChannelName;
    private string? _lastErrorDetail;

    public bool IsInitialized => _handle != IntPtr.Zero && !_disposed;

    public event Action<string>? StatusChanged;

    public void Initialize(IntPtr windowHandle)
    {
        if (windowHandle == IntPtr.Zero)
        {
            throw new ArgumentException("معرّف نافذة العرض غير صالح.", nameof(windowHandle));
        }

        ResetLogFile();

        _handle = MpvNative.mpv_create();
        if (_handle == IntPtr.Zero)
        {
            throw new InvalidOperationException("فشل إنشاء محرك libmpv.");
        }

        var configPath = Path.Combine(AppContext.BaseDirectory, "config", "mpv.conf");
        if (File.Exists(configPath))
        {
            var cfgResult = MpvNative.mpv_load_config_file(_handle, configPath);
            if (cfgResult < 0)
            {
                DestroyHandle();
                throw new InvalidOperationException(
                    $"تعذّر تحميل ملف الإعدادات: {MpvNative.GetErrorString(cfgResult)}");
            }
        }
        else
        {
            // قيم احتياطية متوافقة مع AMD Radeon وسيرفرات IPTV في حال حذف mpv.conf
            MpvNative.mpv_set_option_string(_handle, "vo", "gpu-next");
            MpvNative.mpv_set_option_string(_handle, "gpu-api", "d3d11");
            MpvNative.mpv_set_option_string(_handle, "hwdec", "d3d11va");
            MpvNative.mpv_set_option_string(_handle, "force-window", "yes");
            MpvNative.mpv_set_option_string(_handle, "user-agent", "VLC/3.0.20 LibVLC/3.0.20");
            MpvNative.mpv_set_option_string(_handle, "tls-verify", "no");
            MpvNative.mpv_set_option_string(_handle, "osd-level", "0");
            MpvNative.mpv_set_option_string(_handle, "osc", "no");
        }

        long wid = windowHandle.ToInt64();
        var widResult = MpvNative.mpv_set_option(_handle, "wid", MpvNative.MpvFormatInt64, ref wid);
        if (widResult < 0)
        {
            DestroyHandle();
            throw new InvalidOperationException(
                $"تعذّر ربط نافذة العرض بـ mpv: {MpvNative.GetErrorString(widResult)}");
        }

        var initResult = MpvNative.mpv_initialize(_handle);
        if (initResult < 0)
        {
            DestroyHandle();
            throw new InvalidOperationException(
                $"فشل تهيئة libmpv: {MpvNative.GetErrorString(initResult)}");
        }

        MpvNative.mpv_request_log_messages(_handle, "info");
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

        SendCommand("loadfile", trimmedUrl, "replace");
    }

    public void Stop()
    {
        if (!IsInitialized)
        {
            return;
        }

        _currentChannelName = null;
        SendCommand("stop");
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
        CheckResult(MpvNative.mpv_set_property_string(_handle, "volume", value), "ضبط الصوت");
    }

    public void SetMute(bool muted)
    {
        if (!IsInitialized)
        {
            return;
        }

        var value = muted ? "yes" : "no";
        CheckResult(MpvNative.mpv_set_property_string(_handle, "mute", value), "كتم الصوت");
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
        while (!_stopEvents && _handle != IntPtr.Zero)
        {
            var eventPtr = MpvNative.mpv_wait_event(_handle, 0.25);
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
        var level = Marshal.PtrToStringUTF8(msg.Level) ?? "info";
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
        if (_handle == IntPtr.Zero)
        {
            return;
        }

        var width = MpvNative.GetPropertyString(_handle, "video-params/w");
        var height = MpvNative.GetPropertyString(_handle, "video-params/h");
        var fpsRaw = MpvNative.GetPropertyString(_handle, "container-fps")
                     ?? MpvNative.GetPropertyString(_handle, "estimated-vf-fps");

        var details = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(width) && !string.IsNullOrWhiteSpace(height))
        {
            details.Append($"{width}x{height}");
        }

        if (double.TryParse(fpsRaw, NumberStyles.Any, CultureInfo.InvariantCulture, out var fps) && fps > 0)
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

    private void SendCommand(params string[] args)
    {
        var pointers = new IntPtr[args.Length + 1];
        try
        {
            for (var i = 0; i < args.Length; i++)
            {
                pointers[i] = Marshal.StringToCoTaskMemUTF8(args[i]);
            }

            pointers[^1] = IntPtr.Zero;
            var result = MpvNative.mpv_command(_handle, pointers);
            CheckResult(result, args[0]);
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
            // تجاهل خطأ الكتابة في السجل حتى لا يتعطل تشغيل البرنامج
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

        if (_handle != IntPtr.Zero)
        {
            MpvNative.mpv_wakeup(_handle);
        }

        if (_eventThread is not null && _eventThread.IsAlive && Thread.CurrentThread != _eventThread)
        {
            _eventThread.Join(1500);
        }

        _eventThread = null;

        if (_handle != IntPtr.Zero)
        {
            MpvNative.mpv_terminate_destroy(_handle);
            _handle = IntPtr.Zero;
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
