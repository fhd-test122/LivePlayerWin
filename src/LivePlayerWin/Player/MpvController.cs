using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;

namespace LivePlayerWin.Player;

public sealed class MpvController : IDisposable
{
    private IntPtr _handle;
    private bool _disposed;

    public bool IsInitialized => _handle != IntPtr.Zero && !_disposed;

    public void Initialize(IntPtr windowHandle)
    {
        if (windowHandle == IntPtr.Zero)
        {
            throw new ArgumentException("معرّف نافذة العرض غير صالح.", nameof(windowHandle));
        }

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
            // قيم احتياطية متوافقة مع AMD Radeon في حال حذف ملف mpv.conf
            MpvNative.mpv_set_option_string(_handle, "vo", "gpu-next");
            MpvNative.mpv_set_option_string(_handle, "gpu-api", "d3d11");
            MpvNative.mpv_set_option_string(_handle, "hwdec", "d3d11va");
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
    }

    public void Play(string streamUrl)
    {
        EnsureReady();

        if (string.IsNullOrWhiteSpace(streamUrl))
        {
            throw new ArgumentException("أدخل رابط بث مباشر صالحاً.", nameof(streamUrl));
        }

        SendCommand("loadfile", streamUrl.Trim(), "replace");
    }

    public void Stop()
    {
        if (!IsInitialized)
        {
            return;
        }

        SendCommand("stop");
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
