using System.Runtime.InteropServices;

namespace LivePlayerWin.Player;

internal static class MpvNative
{
    private const string LibraryName = "libmpv-2.dll";

    internal const int MpvFormatInt64 = 4;

    // رموز أحداث libmpv الأساسية
    internal const int MpvEventNone = 0;
    internal const int MpvEventShutdown = 1;
    internal const int MpvEventLogMessage = 2;
    internal const int MpvEventStartFile = 6;
    internal const int MpvEventEndFile = 7;
    internal const int MpvEventFileLoaded = 8;
    internal const int MpvEventVideoReconfig = 17;
    internal const int MpvEventPlaybackRestart = 21;

    // أسباب توقف أو انتهاء البث
    internal const int MpvEndFileReasonEof = 0;
    internal const int MpvEndFileReasonStop = 2;
    internal const int MpvEndFileReasonQuit = 3;
    internal const int MpvEndFileReasonError = 4;
    internal const int MpvEndFileReasonRedirect = 5;

    [StructLayout(LayoutKind.Sequential)]
    internal struct MpvEvent
    {
        public int EventId;
        public int Error;
        public ulong ReplyUserdata;
        public IntPtr Data;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MpvEventEndFileData
    {
        public int Reason;
        public int Error;
        public long PlaylistEntryId;
        public long PlaylistInsertId;
        public int PlaylistInsertNumEntries;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MpvEventLogMessageData
    {
        public IntPtr Prefix;
        public IntPtr Level;
        public IntPtr Text;
        public int LogLevel;
    }

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr mpv_create();

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int mpv_initialize(IntPtr ctx);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void mpv_terminate_destroy(IntPtr ctx);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int mpv_load_config_file(
        IntPtr ctx,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string filename);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int mpv_set_option(
        IntPtr ctx,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        int format,
        ref long data);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int mpv_set_option_string(
        IntPtr ctx,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string data);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int mpv_set_property_string(
        IntPtr ctx,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string data);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr mpv_get_property_string(
        IntPtr ctx,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void mpv_free(IntPtr data);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int mpv_command(IntPtr ctx, IntPtr[] args);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr mpv_wait_event(IntPtr ctx, double timeout);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void mpv_wakeup(IntPtr ctx);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int mpv_request_log_messages(
        IntPtr ctx,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string minLevel);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr mpv_error_string(int error);

    internal static string GetErrorString(int error)
    {
        var ptr = mpv_error_string(error);
        return ptr == IntPtr.Zero
            ? $"رمز خطأ mpv غير معروف ({error})"
            : Marshal.PtrToStringUTF8(ptr) ?? $"خطأ ({error})";
    }

    internal static string? GetPropertyString(IntPtr ctx, string name)
    {
        var ptr = mpv_get_property_string(ctx, name);
        if (ptr == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            return Marshal.PtrToStringUTF8(ptr);
        }
        finally
        {
            mpv_free(ptr);
        }
    }
}
