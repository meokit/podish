namespace Podish.Core.Graphics;

/// <summary>The host window and native display owned by the UI thread.</summary>
public readonly record struct KmsEglWindow(nint Handle, nint Display = 0, int Platform = 0,
    Func<bool>? CanPresent = null);

/// <summary>
/// Optional physical output proof for EGL windows. An EGL swap/virtual flip
/// alone never confirms scanout. EGL_ANDROID_get_frame_timestamps supplies
/// DISPLAY_PRESENT_TIME for a specific reserved frame ID when supported.
/// </summary>
internal sealed unsafe class EglPhysicalPresentFeedback
{
    private const int DisplayPresentTime = 0x343a;
    private const long TimestampPending = -2;
    private readonly nint _display, _surface;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, ulong*, uint> _next;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, ulong, int, int*, long*, uint> _timestamps;
    private readonly List<(ulong Id, ulong EarliestNs, long Deadline, Action<ulong> Complete)> _pending = [];

    private EglPhysicalPresentFeedback(nint display, nint surface, nint next, nint timestamps)
    {
        _display = display;
        _surface = surface;
        _next = (delegate* unmanaged[Cdecl]<nint, nint, ulong*, uint>)next;
        _timestamps = (delegate* unmanaged[Cdecl]<nint, nint, ulong, int, int*, long*, uint>)timestamps;
    }

    internal static EglPhysicalPresentFeedback? TryCreate(HostGlLibrary egl, nint surface)
    {
        var query = (delegate* unmanaged[Cdecl]<nint, int, nint>)egl.Egl("eglQueryString");
        string? extensions = System.Runtime.InteropServices.Marshal.PtrToStringUTF8(query(egl.Display, 0x3055));
        if (extensions?.Split(' ').Contains("EGL_ANDROID_get_frame_timestamps") != true)
            return null;

        var proc = (delegate* unmanaged[Cdecl]<byte*, nint>)egl.Egl("eglGetProcAddress");
        nint next, support, timestamps;
        fixed (byte* name = "eglGetNextFrameIdANDROID\0"u8) next = proc(name);
        fixed (byte* name = "eglGetFrameTimestampSupportedANDROID\0"u8) support = proc(name);
        fixed (byte* name = "eglGetFrameTimestampsANDROID\0"u8) timestamps = proc(name);
        if (next == 0 || support == 0 || timestamps == 0)
            return null;
        var supported = (delegate* unmanaged[Cdecl]<nint, nint, int, uint>)support;
        var attrib = (delegate* unmanaged[Cdecl]<nint, nint, int, int, uint>)egl.Egl("eglSurfaceAttrib");
        if (supported(egl.Display, surface, DisplayPresentTime) == 0 ||
            attrib(egl.Display, surface, 0x3430 /* EGL_TIMESTAMPS_ANDROID */, 1) == 0)
            return null;
        return new EglPhysicalPresentFeedback(egl.Display, surface, next, timestamps);
    }

    internal (ulong Id, ulong EarliestNs)? Reserve()
    {
        ulong id;
        return _next(_display, _surface, &id) == 0 ? null : (id, NowNs());
    }

    internal void Track((ulong Id, ulong EarliestNs)? frame, Action<ulong> complete)
    {
        if (frame is not { } reserved)
        {
            complete(0);
            return;
        }
        _pending.Add((reserved.Id, reserved.EarliestNs, Environment.TickCount64 + 2000, complete));
    }

    internal bool HasPending => _pending.Count != 0;

    internal void Poll()
    {
        int name = DisplayPresentTime;
        for (int i = _pending.Count - 1; i >= 0; i--)
        {
            var frame = _pending[i];
            long time = 0;
            bool queried = _timestamps(_display, _surface, frame.Id, 1, &name, &time) != 0;
            if (queried && time == TimestampPending && Environment.TickCount64 < frame.Deadline)
                continue;
            _pending.RemoveAt(i);
            ulong now = NowNs();
            // Reject a mismatched clock domain, missing/invalid timestamps, and
            // any time predating this frame's swap. Never replace with 'now'.
            frame.Complete(queried && time > 0 && (ulong)time >= frame.EarliestNs && (ulong)time <= now
                ? (ulong)time : 0);
        }
    }

    internal void Discard()
    {
        foreach (var frame in _pending)
            frame.Complete(0);
        _pending.Clear();
    }

    private static ulong NowNs()
    {
        long ticks = System.Diagnostics.Stopwatch.GetTimestamp(), frequency = System.Diagnostics.Stopwatch.Frequency;
        return (ulong)(ticks / frequency * 1_000_000_000L + ticks % frequency * 1_000_000_000L / frequency);
    }
}
