using System.Runtime.InteropServices;
using Fiberish.VFS;

namespace Podish.Core.Graphics;

/// <summary>Host EGL/GLES entry points. ANGLE and direct Mesa Zink share the same dispatcher.</summary>
internal sealed unsafe class HostGlLibrary
{
    private static readonly Lock Gate = new();
    private static HostGlLibrary? _active;
    private int _users;
    private readonly Selection _selection;
    private readonly nint _egl;
    private readonly nint _gles;
    private readonly nint _vulkan;
    private readonly delegate* unmanaged[Cdecl]<void> _shutdownZink;
    private readonly delegate* unmanaged[Cdecl]<void> _resetLinearCache;
    private readonly delegate* unmanaged[Cdecl]<byte*, nint> _getProc;
    internal bool IsZink => _selection.IsZink;
    // Older external Host Zink libraries reported ASTC while corrupting
    // aligned compressed PBO transfers. The package marker qualifies that
    // implementation path; the current GL context must still report LDR.
    internal bool HasQualifiedAstcPboPath => !IsZink || _zinkAstcPboBlockCopy;
    private readonly bool _zinkAstcPboBlockCopy;

    internal const string BackendEnvironment = "PODISH_HOST_GL_BACKEND";
    internal const string ZinkLibraryEnvironment = "PODISH_HOST_ZINK_LIBRARY";
    internal const string ZinkDriverEnvironment = KosmicKrispHost.ZinkLibraryEnvironment;

    internal sealed record Selection(string Location, string? KosmicKrispLibrary = null)
    {
        internal bool IsZink => KosmicKrispLibrary != null;
    }

    internal static Selection ResolveSelection(string? angleDirectory)
    {
        var backend = Environment.GetEnvironmentVariable(BackendEnvironment);
        if (backend == "zink")
        {
            var library = Environment.GetEnvironmentVariable(ZinkLibraryEnvironment);
            var vulkan = Environment.GetEnvironmentVariable(ZinkDriverEnvironment);
            if (string.IsNullOrWhiteSpace(library) || string.IsNullOrWhiteSpace(vulkan))
                throw new InvalidOperationException($"Set {ZinkLibraryEnvironment} and {ZinkDriverEnvironment} to the absolute Host Zink and KosmicKrisp framework executables.");
            if (!Path.IsPathFullyQualified(library) || !Path.IsPathFullyQualified(vulkan))
                throw new InvalidOperationException($"{ZinkLibraryEnvironment} and {ZinkDriverEnvironment} must be absolute host paths.");
            return new(Path.GetFullPath(library), Path.GetFullPath(vulkan));
        }
        if (!string.IsNullOrEmpty(backend) && backend != "angle")
            throw new InvalidOperationException($"Unsupported {BackendEnvironment}: {backend}.");
        var directory = !string.IsNullOrWhiteSpace(angleDirectory)
            ? angleDirectory : Environment.GetEnvironmentVariable("PODISH_ANGLE_DIR");
        return new(Path.GetFullPath(!string.IsNullOrWhiteSpace(directory) ? directory
            : throw new InvalidOperationException("Set PODISH_ANGLE_DIR to the host ANGLE EGL/GLES library directory.")));
    }

    private readonly nint _nativeDisplay;
    private readonly int _nativePlatform;
    private readonly Lock _displayGate = new();

    internal readonly nint Display;
    internal readonly nint Config;
    // A second, genuinely alpha-less native pbuffer config, if available.
    // This is not evidence that the Android linear window ABI can present it.
    internal readonly nint OpaquePbufferConfig;
    internal readonly bool OpaqueAndroidCopy;
    internal readonly bool SupportsEs3;
    internal readonly bool UsesAngleVulkan;
    internal readonly bool UsesMetal;

    internal DisplayLockScope EnterDisplayLock() =>
        UsesMetal || IsZink ? new DisplayLockScope(_displayGate) : default;

    internal readonly struct DisplayLockScope : IDisposable
    {
        private readonly Lock? _gate;
        internal DisplayLockScope(Lock gate) { _gate = gate; _gate.Enter(); }
        public void Dispose() => _gate?.Exit();
    }
    internal const int Es2Bit = 0x0004, Es3Bit = 0x0040;
    internal readonly nint[] Gl;
    internal readonly nint MapBufferRange;
    internal readonly nint UnmapBuffer;
    internal readonly nint GetBufferPointer;
    private readonly delegate* unmanaged[Cdecl]<nint, uint, uint, uint, uint*, int> _copyDrawLinear;
    private readonly delegate* unmanaged[Cdecl]<nint, uint, uint, uint, uint*, int> _submitDrawLinear;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, uint, uint, uint, uint*, int> _submitWriteLinear;
    private readonly delegate* unmanaged[Cdecl]<nint, int> _waitLinear;
    private readonly delegate* unmanaged[Cdecl]<nint, int> _pollLinear;
    private readonly delegate* unmanaged[Cdecl]<nint> _submitFence;
    private readonly delegate* unmanaged[Cdecl]<nint, int> _waitFence;
    private readonly delegate* unmanaged[Cdecl]<nint, int> _pollFence;
    internal bool SupportsPollLinear => _pollLinear != null;
    internal bool SupportsPollFence => _pollFence != null;
    internal bool SupportsAsyncFence => _submitFence != null && _waitFence != null;
    internal bool SupportsAsyncDraw => _submitDrawLinear != null && _waitLinear != null;
    internal bool SupportsAsyncWriter => _submitWriteLinear != null && _waitLinear != null;
    private readonly delegate* unmanaged[Cdecl]<nint, ulong, nint> _importDrawLinear;
    private readonly delegate* unmanaged[Cdecl]<nint, int> _destroyDrawLinear;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, ulong, uint, uint, uint, uint, nint> _importMetalRead;
    private readonly delegate* unmanaged[Cdecl]<nint, void> _destroyMetalRead;
    private readonly delegate* unmanaged[Cdecl]<int> _finishNativeContext;
    private readonly delegate* unmanaged[Cdecl]<nint, ulong, nint> _importZinkRead;
    private readonly delegate* unmanaged[Cdecl]<nint, uint, uint, uint, uint, uint, int> _copyZinkRead;
    private readonly delegate* unmanaged[Cdecl]<nint, uint, uint, uint, uint, uint, int> _submitZinkRead;
    internal bool SupportsAsyncRead => IsZink ? _submitZinkRead != null && _waitLinear != null : SupportsAsyncFence;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, uint, nint, int*, nint> _createImage;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, uint> _destroyImage;
    private readonly delegate* unmanaged[Cdecl]<uint, nint, void> _bindImage;
    private readonly delegate* unmanaged[Cdecl]<uint, uint, uint, nint> _captureWriteTexture;
    private readonly delegate* unmanaged[Cdecl]<nint, void> _destroyWriteTexture;
    private readonly delegate* unmanaged[Cdecl]<nint, nint> _writeTextureClientBuffer;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, uint, uint, uint, uint*, int> _copyWriteLinear;
    internal bool SupportsLinearWriter => SupportsLinearRead && _captureWriteTexture != null &&
        _destroyWriteTexture != null && _copyWriteLinear != null && (IsZink || _writeTextureClientBuffer != null);
    internal readonly uint LinearReadFormats;
    internal bool SupportsLinearRead => LinearReadFormats != 0 && _createImage != null && _destroyImage != null && _bindImage != null &&
        (IsZink ? _importZinkRead != null && _copyZinkRead != null :
         _importMetalRead != null && _destroyMetalRead != null && _finishNativeContext != null);
    // A pathological driver wait failure must not unmap pages still in use
    // by the GPU or unload the driver. Keep them until process exit.
    private readonly List<object> _unretiredImports = [];
    internal readonly ulong LinearCopyAlignment;
    internal readonly uint LinearAndroidFormat;
    internal bool SupportsLinearCopy => _copyDrawLinear != null && _importDrawLinear != null &&
                                       _destroyDrawLinear != null && LinearCopyAlignment != 0 &&
                                       LinearCopyAlignment <= (uint)Environment.SystemPageSize;
    internal readonly delegate* unmanaged[Cdecl]<nint, nint, nint, int*, nint> CreateContext;
    internal readonly delegate* unmanaged[Cdecl]<nint, nint, uint> DestroyContext;
    internal readonly delegate* unmanaged[Cdecl]<nint, nint, int*, nint> CreatePbufferSurface;
    internal readonly delegate* unmanaged[Cdecl]<nint, nint, uint> DestroySurface;
    internal readonly delegate* unmanaged[Cdecl]<nint, nint, nint, nint, uint> MakeCurrent;
    internal readonly delegate* unmanaged[Cdecl]<nint, nint, uint> SwapBuffers;
    internal readonly delegate* unmanaged[Cdecl]<int> GetError;

    internal static HostGlLibrary Acquire(Selection selection, KmsEglWindow? window = null, bool hardwareCompositor = false)
    {
        lock (Gate)
        {
            if (_active is { } active && active._unretiredImports.Count != 0)
                throw new InvalidOperationException("A host GL backing did not retire; restart Podish before creating another display.");
            if (selection.IsZink && (window != null || hardwareCompositor))
                throw new InvalidOperationException("Direct Host Zink is surfaceless; native window presentation is not yet supported.");
            if (_active == null)
                _active = new HostGlLibrary(selection, window, hardwareCompositor);
            else if (_active._selection != selection ||
                     (window is { } requested && (_active._nativeDisplay != requested.Display ||
                                                 _active._nativePlatform != requested.Platform)))
                throw new InvalidOperationException("Active Podish containers must use the same host GL backend, library and native display.");
            _active._users++;
            return _active;
        }
    }

    internal void Release()
    {
        lock (Gate)
        {
            if (--_users != 0 || _unretiredImports.Count != 0) return;
            Unload();
            _active = null;
        }
    }

    private static nint LoadAngleModule(string directory, string baseName)
    {
        if (OperatingSystem.IsMacOS() || OperatingSystem.IsIOS())
        {
            string[] candidates =
            [
                Path.Combine(directory, $"{baseName}.framework", baseName),
                Path.Combine(directory, $"{baseName}.framework", "Versions", "A", baseName),
                Path.Combine(directory, $"{baseName}.dylib"),
                $"@rpath/{baseName}.framework/{baseName}",
                $"@rpath/{baseName}.dylib"
            ];
            Exception? lastError = null;
            foreach (var candidate in candidates)
            {
                if (NativeLibrary.TryLoad(candidate, out var handle))
                    return handle;
            }
            try
            {
                return NativeLibrary.Load(candidates[0]);
            }
            catch (Exception ex)
            {
                lastError = ex;
                throw new DllNotFoundException(
                    $"Could not load ANGLE library '{baseName}' from '{directory}'. {lastError.Message}", lastError);
            }
        }

        var fileName = OperatingSystem.IsWindows() ? $"{baseName}.dll" : $"{baseName}.so";
        return NativeLibrary.Load(Path.Combine(directory, fileName));
    }

    private HostGlLibrary(Selection selection, KmsEglWindow? window, bool hardwareCompositor)
    {
        _selection = selection;
        bool zink = selection.IsZink;
        string directory = selection.Location;
        _nativeDisplay = window?.Display ?? 0;
        _nativePlatform = window?.Platform ?? 0;
        try
        {
            if (zink)
            {
                _vulkan = KosmicKrispHost.Load(selection.KosmicKrispLibrary!, ZinkDriverEnvironment, out var resolver);
                _egl = NativeLibrary.Load(directory);
                _zinkAstcPboBlockCopy = NativeLibrary.TryGetExport(_egl,
                    "podish_zink_astc_pbo_block_copy_revision", out var revision) &&
                    ((delegate* unmanaged[Cdecl]<uint>)revision)() == 1;
                _shutdownZink = (delegate* unmanaged[Cdecl]<void>)Egl("podish_zink_shutdown_direct");
                var initializeDirect = (delegate* unmanaged[Cdecl]<nint, nint>)Egl("podish_zink_initialize_direct");
                Display = initializeDirect(resolver);
                if (Display == 0)
                    throw new InvalidOperationException("Direct Host Zink could not acquire an EGL display (driver unavailable or display lease already active).");
            }
            else
            {
                _egl = LoadAngleModule(directory, "libEGL");
                _gles = LoadAngleModule(directory, "libGLESv2");
            }
            _getProc = (delegate* unmanaged[Cdecl]<byte*, nint>)Egl("eglGetProcAddress");
            CreateContext = (delegate* unmanaged[Cdecl]<nint, nint, nint, int*, nint>)Egl("eglCreateContext");
            DestroyContext = (delegate* unmanaged[Cdecl]<nint, nint, uint>)Egl("eglDestroyContext");
            CreatePbufferSurface = (delegate* unmanaged[Cdecl]<nint, nint, int*, nint>)Egl("eglCreatePbufferSurface");
            DestroySurface = (delegate* unmanaged[Cdecl]<nint, nint, uint>)Egl("eglDestroySurface");
            MakeCurrent = (delegate* unmanaged[Cdecl]<nint, nint, nint, nint, uint>)Egl("eglMakeCurrent");
            SwapBuffers = (delegate* unmanaged[Cdecl]<nint, nint, uint>)Egl("eglSwapBuffers");
            GetError = (delegate* unmanaged[Cdecl]<int>)Egl("eglGetError");
            Gl = new nint[AngleDevice.GlNames.Length];
            for (var i = 0; i < Gl.Length; i++)
            {
                var name = AngleDevice.GlNames[i];
                Gl[i] = zink ? ResolveGl(name) : i < AngleDevice.GlEs3First - AngleDevice.GlFirst
                    ? NativeLibrary.GetExport(_gles, name)
                    : NativeLibrary.TryGetExport(_gles, name, out var entry) ? entry : 0;
            }

            var getProc = _getProc;
            fixed (byte* map = "glMapBufferRangeEXT\0"u8, unmap = "glUnmapBufferOES\0"u8,
                         pointer = "glGetBufferPointervOES\0"u8)
            {
                MapBufferRange = getProc(map);
                UnmapBuffer = getProc(unmap);
                GetBufferPointer = getProc(pointer);
            }
            if (!zink)
            {
                fixed (byte* name = "eglGetPlatformDisplayEXT\0"u8)
                {
                    var platformDisplay = (delegate* unmanaged[Cdecl]<uint, nint, int*, nint>)getProc(name);
                    if (platformDisplay == null)
                        throw new InvalidOperationException("ANGLE does not export eglGetPlatformDisplayEXT.");
                    // Keep guest EGL and native window output on the same backend.
                    int* attribs = stackalloc int[7];
                    var i = 0;
                    if (OperatingSystem.IsMacOS() || OperatingSystem.IsIOS())
                    {
                        attribs[i++] = 0x3203; // EGL_PLATFORM_ANGLE_TYPE_ANGLE
                        attribs[i++] = 0x3489; // Metal
                        UsesMetal = true;
                    }
                    else if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
                    {
                        attribs[i++] = 0x3203;
                        attribs[i++] = 0x3450; // Vulkan
                        UsesAngleVulkan = true;
                    }
                    if (hardwareCompositor && !OperatingSystem.IsIOS())
                    {
                        attribs[i++] = 0x3209; // EGL_PLATFORM_ANGLE_DEVICE_TYPE_ANGLE
                        attribs[i++] = 0x320A; // EGL_PLATFORM_ANGLE_DEVICE_TYPE_HARDWARE_ANGLE
                    }
                    if (_nativePlatform != 0)
                    {
                        attribs[i++] = 0x348F; // EGL_PLATFORM_ANGLE_NATIVE_PLATFORM_TYPE_ANGLE
                        attribs[i++] = _nativePlatform;
                    }
                    attribs[i] = 0x3038;
                    Display = platformDisplay(0x3202, _nativeDisplay, attribs);
                }

                var initialize = (delegate* unmanaged[Cdecl]<nint, int*, int*, uint>)Egl("eglInitialize");
                if (Display == 0 || initialize(Display, null, null) == 0)
                    throw new InvalidOperationException($"ANGLE{(UsesAngleVulkan ? " Vulkan" : "")} eglInitialize failed (0x{GetError():X}).");
            }
            else if (!BindGlesApi())
                throw new InvalidOperationException($"Host Zink EGL could not bind GLES (0x{GetError():X}).");
            // Native backends implement only trusted GPU transfer operations.
            // The backing identity, ownership and presentation are shared C#.
            string prefix = zink ? "podish_zink_" : "podish_angle_";
            nint native = zink ? _egl : _gles;
            if ((zink || UsesMetal) &&
                NativeLibrary.TryGetExport(native, prefix + "import_draw_linear", out var importDraw) &&
                NativeLibrary.TryGetExport(native, prefix + "destroy_draw_linear", out var destroyDraw) &&
                NativeLibrary.TryGetExport(native, prefix + "copy_draw_linear", out var copyDraw) &&
                NativeLibrary.TryGetExport(native, prefix + "linear_alignment", out var alignment))
            {
                _importDrawLinear = (delegate* unmanaged[Cdecl]<nint, ulong, nint>)importDraw;
                _destroyDrawLinear = (delegate* unmanaged[Cdecl]<nint, int>)destroyDraw;
                _copyDrawLinear = (delegate* unmanaged[Cdecl]<nint, uint, uint, uint, uint*, int>)copyDraw;
                if (NativeLibrary.TryGetExport(native, prefix + "submit_draw_linear", out var submitDraw))
                    _submitDrawLinear = (delegate* unmanaged[Cdecl]<nint, uint, uint, uint, uint*, int>)submitDraw;
                if (NativeLibrary.TryGetExport(native, prefix + "submit_write_linear", out var submitWrite))
                    _submitWriteLinear = (delegate* unmanaged[Cdecl]<nint, nint, uint, uint, uint, uint*, int>)submitWrite;
                if (NativeLibrary.TryGetExport(native, prefix + "wait_linear", out var wait))
                    _waitLinear = (delegate* unmanaged[Cdecl]<nint, int>)wait;
                if (NativeLibrary.TryGetExport(native, prefix + "poll_linear", out var pollLinear))
                    _pollLinear = (delegate* unmanaged[Cdecl]<nint, int>)pollLinear;
                if (NativeLibrary.TryGetExport(native, prefix + "submit_fence", out var queueFence))
                    _submitFence = (delegate* unmanaged[Cdecl]<nint>)queueFence;
                if (NativeLibrary.TryGetExport(native, prefix + "wait_fence", out var waitFence))
                    _waitFence = (delegate* unmanaged[Cdecl]<nint, int>)waitFence;
                if (NativeLibrary.TryGetExport(native, prefix + "poll_fence", out var pollFence))
                    _pollFence = (delegate* unmanaged[Cdecl]<nint, int>)pollFence;
                if (!zink && NativeLibrary.TryGetExport(native, prefix + "reset_linear_cache", out var reset))
                    _resetLinearCache = (delegate* unmanaged[Cdecl]<void>)reset;
                LinearCopyAlignment = zink ? ((delegate* unmanaged[Cdecl]<ulong>)alignment)()
                    : ((delegate* unmanaged[Cdecl]<nint, ulong>)alignment)(Display);
            }
            if (Array.IndexOf(Gl, (nint)0, 0, AngleDevice.GlEs3First - AngleDevice.GlFirst) >= 0)
                throw new InvalidOperationException("Host GL lacks required GLES2 entry points.");

            var select = (delegate* unmanaged[Cdecl]<nint, int*, nint*, int, int*, uint>)Egl("eglChooseConfig");
            int* configAttrs = stackalloc int[]
            {
                0x3033, 0x0001, // Pbuffer
                0x3040, Es2Bit | Es3Bit,
                0x3024, 8, 0x3023, 8, 0x3022, 8, 0x3021, 8,
                0x3025, 24, 0x3026, 8, 0x3038,
            };
            nint config = 0;
            int count;
            SupportsEs3 = Array.IndexOf(Gl, (nint)0) == -1 &&
                select(Display, configAttrs, &config, 1, &count) != 0 && count > 0;
            if (!SupportsEs3)
            {
                configAttrs[3] = Es2Bit;
                if (select(Display, configAttrs, &config, 1, &count) == 0 || count == 0)
                    throw new InvalidOperationException($"Host GL has no RGBA8 GLES pbuffer config (0x{GetError():X}).");
            }
            Config = config;
            if (SupportsEs3)
                OpaquePbufferConfig = FindOpaquePbufferConfig(select, configAttrs);
            if (SupportsLinearCopy && NativeLibrary.TryGetExport(native, prefix + "linear_android_format", out var androidFormat))
                LinearAndroidFormat = zink ? ((delegate* unmanaged[Cdecl]<nint, uint>)androidFormat)(Config)
                    : ((delegate* unmanaged[Cdecl]<nint, nint, uint>)androidFormat)(Display, Config);
            if (SupportsLinearCopy)
            {
                if (NativeLibrary.TryGetExport(native, prefix + "linear_read_formats", out var readFormats))
                    LinearReadFormats = zink ? ((delegate* unmanaged[Cdecl]<uint>)readFormats)()
                        : ((delegate* unmanaged[Cdecl]<nint, uint>)readFormats)(Display);
                _createImage = (delegate* unmanaged[Cdecl]<nint, nint, uint, nint, int*, nint>)ResolveGl("eglCreateImageKHR");
                _destroyImage = (delegate* unmanaged[Cdecl]<nint, nint, uint>)ResolveGl("eglDestroyImageKHR");
                _bindImage = (delegate* unmanaged[Cdecl]<uint, nint, void>)ResolveGl("glEGLImageTargetTexture2DOES");
                if (NativeLibrary.TryGetExport(native, prefix + "capture_write_texture", out var capture))
                    _captureWriteTexture = (delegate* unmanaged[Cdecl]<uint, uint, uint, nint>)capture;
                if (NativeLibrary.TryGetExport(native, prefix + "destroy_write_texture", out var destroySource))
                    _destroyWriteTexture = (delegate* unmanaged[Cdecl]<nint, void>)destroySource;
                if (NativeLibrary.TryGetExport(native, prefix + "copy_write_linear", out var writeCopy))
                    _copyWriteLinear = (delegate* unmanaged[Cdecl]<nint, nint, uint, uint, uint, uint*, int>)writeCopy;
                if (!zink && NativeLibrary.TryGetExport(native, prefix + "write_texture_client_buffer", out var clientBuffer))
                    _writeTextureClientBuffer = (delegate* unmanaged[Cdecl]<nint, nint>)clientBuffer;
                if (zink)
                {
                    if (NativeLibrary.TryGetExport(native, prefix + "import_read_linear", out var read))
                        _importZinkRead = (delegate* unmanaged[Cdecl]<nint, ulong, nint>)read;
                    if (NativeLibrary.TryGetExport(native, prefix + "copy_linear_to_texture", out var refresh))
                        _copyZinkRead = (delegate* unmanaged[Cdecl]<nint, uint, uint, uint, uint, uint, int>)refresh;
                    if (NativeLibrary.TryGetExport(native, prefix + "submit_linear_to_texture", out var submitRead))
                        _submitZinkRead = (delegate* unmanaged[Cdecl]<nint, uint, uint, uint, uint, uint, int>)submitRead;
                    if (NativeLibrary.TryGetExport(native, prefix + "finish_read_linear", out var finish))
                        _finishNativeContext = (delegate* unmanaged[Cdecl]<int>)finish;
                }
                else
                {
                    if (NativeLibrary.TryGetExport(native, prefix + "import_read_linear", out var read))
                        _importMetalRead = (delegate* unmanaged[Cdecl]<nint, nint, ulong, uint, uint, uint, uint, nint>)read;
                    if (NativeLibrary.TryGetExport(native, prefix + "destroy_read_linear", out var destroy))
                        _destroyMetalRead = (delegate* unmanaged[Cdecl]<nint, void>)destroy;
                    if (NativeLibrary.TryGetExport(native, prefix + "finish_read_linear", out var finish))
                        _finishNativeContext = (delegate* unmanaged[Cdecl]<int>)finish;
                }
            }
            // Mesa's format query only certifies its ordinary alpha-bearing
            // pbuffer class. RGB888 needs an independent, real GPU transfer
            // proof before it can be offered as a producer window.
            if (IsZink && OpaquePbufferConfig != 0 && LinearAndroidFormat == Pgr1Layout.Rgba8888 &&
                SupportsLinearCopy && (LinearReadFormats & (1u << (int)Pgr1Layout.Rgbx8888)) != 0)
                OpaqueAndroidCopy = ProbeOpaqueAndroidCopy() && _unretiredImports.Count == 0;
        }
        catch
        {
            Unload();
            throw;
        }
    }

    // Keep the fixed guest config attributes truthful. EGL_ALPHA_SIZE=0 in
    // eglChooseConfig is a minimum, so inspect every candidate's actual
    // attributes, rather than selecting the first (possibly RGBA8) handle.
    private nint FindOpaquePbufferConfig(
        delegate* unmanaged[Cdecl]<nint, int*, nint*, int, int*, uint> select, int* rgbaAttributes)
    {
        int* attributes = stackalloc int[17];
        new ReadOnlySpan<int>(rgbaAttributes, 17).CopyTo(new Span<int>(attributes, 17));
        attributes[11] = 0; // EGL_ALPHA_SIZE minimum; not an exact filter.
        int count = 0;
        if (select(Display, attributes, null, 0, &count) == 0 || count is <= 0 or > 4096)
            return 0;
        var candidates = new nint[count];
        fixed (nint* configs = candidates)
            if (select(Display, attributes, configs, count, &count) == 0 || count < 0 || count > candidates.Length)
                return 0;
        var get = (delegate* unmanaged[Cdecl]<nint, nint, int, int*, uint>)
            (NativeLibrary.TryGetExport(_egl, "eglGetConfigAttrib", out var entry) ? entry : ResolveGl("eglGetConfigAttrib"));
        if (get == null) return 0;
        ReadOnlySpan<int> keys = [0x3024, 0x3023, 0x3022, 0x3021, 0x3025, 0x3026,
            0x3020, 0x3031, 0x3032, 0x3033, 0x3040];
        Span<int> values = stackalloc int[keys.Length];
        for (int i = 0; i < count; i++)
        {
            bool valid = true;
            for (int j = 0; j < keys.Length; j++)
            {
                int value;
                if (get(Display, candidates[i], keys[j], &value) == 0)
                {
                    valid = false;
                    break;
                }
                values[j] = value;
            }
            if (valid && IsOpaqueEs3Pbuffer(values))
                return candidates[i];
        }
        return 0;
    }

    internal static bool IsOpaqueEs3Pbuffer(ReadOnlySpan<int> attributes) =>
        attributes.Length == 11 &&
        attributes[..9].SequenceEqual([8, 8, 8, 0, 24, 8, 24, 0, 0]) &&
        attributes[9] >= 0 && (attributes[9] & 1) != 0 &&
        attributes[10] >= 0 && (attributes[10] & (Es2Bit | Es3Bit)) == (Es2Bit | Es3Bit);

    // RGBX and RGBA have identical byte placement, not identical framebuffer
    // semantics. Transfer ABGR bytes from a *real* alpha-less pbuffer into
    // a file-backed test allocation and require opaque alpha and correct
    // top-first rows. This is a one-time capability probe, not a CPU pixel
    // relay on the presentation path.
    private bool ProbeOpaqueAndroidCopy()
    {
        const uint width = 64, height = 64, pitch = 256;
        int page = Environment.SystemPageSize;
        ulong bytes = ((ulong)pitch * height + (uint)page - 1) & ~((ulong)page - 1);
        nint context = 0, surface = 0, mapping = 0, imported = 0;
        try
        {
            if (!BindGlesApi()) return false;
            int* ctx = stackalloc int[] { 0x3098, 3, 0x3038 };
            int* pb = stackalloc int[] { 0x3057, (int)width, 0x3056, (int)height, 0x3038 };
            context = CreateContext(Display, OpaquePbufferConfig, 0, ctx);
            if (context == 0) return false;
            surface = CreatePbufferSurface(Display, OpaquePbufferConfig, pb);
            if (surface == 0 || MakeCurrent(Display, surface, surface, context) == 0) return false;

            var get = (delegate* unmanaged[Cdecl]<uint, int*, void>)Gl[Array.IndexOf(AngleDevice.GlNames, "glGetIntegerv")];
            int alpha = -1;
            get(0x0D55, &alpha); // GL_ALPHA_BITS
            if (alpha != 0) return false;

            string path = Path.Combine(Path.GetTempPath(), "podish-opaque-probe-" + Guid.NewGuid().ToString("N"));
            using var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite,
                FileShare.None, 4096, FileOptions.DeleteOnClose);
            file.SetLength((long)bytes);
            mapping = SharedGpuMappedInode.Map(file.SafeFileHandle.DangerousGetHandle().ToInt32(), (nuint)bytes);
            if (mapping is 0 or -1) { mapping = 0; return false; }
            imported = _importDrawLinear(mapping, bytes);
            if (imported == 0) return false;

            var color = (delegate* unmanaged[Cdecl]<float, float, float, float, void>)Gl[Array.IndexOf(AngleDevice.GlNames, "glClearColor")];
            var clear = (delegate* unmanaged[Cdecl]<uint, void>)Gl[Array.IndexOf(AngleDevice.GlNames, "glClear")];
            var enable = (delegate* unmanaged[Cdecl]<uint, void>)Gl[Array.IndexOf(AngleDevice.GlNames, "glEnable")];
            var disable = (delegate* unmanaged[Cdecl]<uint, void>)Gl[Array.IndexOf(AngleDevice.GlNames, "glDisable")];
            var scissor = (delegate* unmanaged[Cdecl]<int, int, int, int, void>)Gl[Array.IndexOf(AngleDevice.GlNames, "glScissor")];
            var error = (delegate* unmanaged[Cdecl]<uint>)Gl[Array.IndexOf(AngleDevice.GlNames, "glGetError")];
            color(0, 1, 0, .125f);
            clear(0x4000);
            enable(0x0C11);
            scissor(0, 0, (int)width, (int)height / 2);
            color(1, 0, 0, .25f);
            clear(0x4000);
            disable(0x0C11);
            if (error() != 0) return false;
            uint requested = DrmScanoutBuffer.Abgr8888;
            int result = SupportsAsyncDraw
                ? _submitDrawLinear(imported, width, height, pitch, &requested)
                : _copyDrawLinear(imported, width, height, pitch, &requested);
            if (result != 0 || (SupportsAsyncDraw && _waitLinear(imported) != 0) ||
                requested != DrmScanoutBuffer.Abgr8888 || error() != 0) return false;
            var pixels = new ReadOnlySpan<byte>((void*)mapping, (int)(pitch * height));
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                {
                    var pixel = pixels.Slice(y * (int)pitch + x * 4, 4);
                    bool top = y < height / 2;
                    if (pixel[0] != (top ? 0 : 255) || pixel[1] != (top ? 255 : 0) ||
                        pixel[2] != 0 || pixel[3] != 255) return false;
                }
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
        finally
        {
            // As with normal linear imports, uncertain GPU retirement must
            // never unmap pages still visible to the GPU.
            bool retired = imported == 0 || DestroyDrawLinear(imported);
            MakeCurrent(Display, 0, 0, 0);
            if (retired)
            {
                if (mapping != 0) SharedGpuMappedInode.Unmap(mapping, (nuint)bytes);
                if (surface != 0) DestroySurface(Display, surface);
                if (context != 0) DestroyContext(Display, context);
            }
            else
            {
                RetainUnretiredImport((mapping, bytes, imported, surface, context));
            }
        }
    }

    internal nint Egl(string name) => NativeLibrary.GetExport(_egl, name);
    // Called once on a newly current GLES3 context; dispatch pointers alone
    // do not prove that the host implements transform feedback.
    internal bool CurrentContextSupportsTransformFeedback()
    {
        int attribs = 0;
        ((delegate* unmanaged[Cdecl]<uint, int*, void>)Gl[GlesOp.GlGetIntegerv - AngleDevice.GlFirst])
            (0x8C8B, &attribs); // GL_MAX_TRANSFORM_FEEDBACK_SEPARATE_ATTRIBS
        uint error = ((delegate* unmanaged[Cdecl]<uint>)Gl[GlesOp.GlGetError - AngleDevice.GlFirst])();
        return error == 0 && attribs > 0;
    }

    internal nint Gles(string name) => IsZink ? ResolveGl(name) : NativeLibrary.GetExport(_gles, name);

    private nint ResolveGl(string name)
    {
        // Only host-defined names from the generated ABI or compositor are resolved.
        Span<byte> bytes = stackalloc byte[name.Length + 1];
        System.Text.Encoding.ASCII.GetBytes(name, bytes);
        bytes[^1] = 0;
        fixed (byte* p = bytes) return _getProc(p);
    }

    internal nint ImportDrawLinear(SharedGpuPrimeLease lease) =>
        _importDrawLinear == null ? 0 : _importDrawLinear(lease.Pointer, lease.Size);

    internal bool DestroyDrawLinear(nint imported) => _destroyDrawLinear(imported) == 0;

    internal void RetainUnretiredImport(object import)
    {
        lock (Gate) _unretiredImports.Add(import);
    }

    internal int CopyDrawLinear(nint imported, uint width, uint height, uint pitch, uint requestedFormat, out uint format)
    {
        uint fourcc = requestedFormat;
        int result = _copyDrawLinear == null ? -1 : _copyDrawLinear(imported, width, height, pitch, &fourcc);
        format = fourcc;
        return result;
    }

    internal int SubmitDrawLinear(nint imported, uint width, uint height, uint pitch, uint requestedFormat, out uint format)
    {
        uint fourcc = requestedFormat;
        int result = _submitDrawLinear(imported, width, height, pitch, &fourcc);
        format = fourcc;
        return result;
    }

    internal int SubmitWriteLinear(nint imported, nint source, LinearPrimeScanoutBuffer buffer, out uint format)
    {
        uint fourcc = buffer.PrimeFormat;
        int result = _submitWriteLinear(imported, source, buffer.Width, buffer.Height, buffer.Pitch, &fourcc);
        format = fourcc;
        return result;
    }

    internal int WaitLinear(nint imported) => _waitLinear(imported);
    internal int PollLinear(nint imported) => _pollLinear(imported);
    internal nint SubmitFence() => _submitFence();
    internal int WaitFence(nint fence) => _waitFence(fence);
    internal int PollFence(nint fence) => _pollFence(fence);

    internal nint ImportLinearReader(nint pointer, LinearPrimeScanoutBuffer buffer) =>
        IsZink ? _importZinkRead(pointer, buffer.BackingSize) :
        _importMetalRead(Display, pointer, buffer.BackingSize, buffer.Width, buffer.Height, buffer.Pitch, buffer.PrimeFormat);

    internal bool DestroyLinearReader(nint native)
    {
        if (IsZink) return DestroyDrawLinear(native);
        _destroyMetalRead(native);
        return true;
    }

    internal nint CreateLinearImage(nint native, nint context, uint texture)
    {
        int none = 0x3038;
        // Trusted native EGLImage target, never a guest client buffer.
        return IsZink ? _createImage(Display, context, 0x30b1, (nint)texture, &none) :
            _createImage(Display, 0, 0x34a7, native, &none);
    }

    internal bool DestroyLinearImage(nint image) => _destroyImage(Display, image) != 0;
    internal void BindLinearImage(nint image) => _bindImage(0x0de1, image);
    internal bool SubmitLinearRead(nint native, uint texture, LinearPrimeScanoutBuffer buffer) =>
        _submitZinkRead(native, texture, buffer.Width, buffer.Height, buffer.Pitch, buffer.PrimeFormat) == 0;

    internal bool RefreshLinearImage(nint native, uint texture, LinearPrimeScanoutBuffer buffer) =>
        _copyZinkRead(native, texture, buffer.Width, buffer.Height, buffer.Pitch, buffer.PrimeFormat) == 0;
    internal bool RetireLinearReadBatch() => _finishNativeContext() == 0;
    internal bool SupportsLinearFence => _finishNativeContext != null;

    internal nint CaptureWriteTexture(uint texture, uint width, uint height) => _captureWriteTexture(texture, width, height);
    internal void DestroyWriteTexture(nint source) => _destroyWriteTexture(source);

    internal nint CreateWriterImage(nint source, nint context, uint texture)
    {
        int none = 0x3038;
        // Actual native optimal renderable texture. ANGLE Metal's native
        // client-buffer extension aliases this captured MTLTexture; Mesa
        // uses a genuine texture sibling of its retained pipe_resource.
        return IsZink ? _createImage(Display, context, 0x30b1, (nint)texture, &none) :
            _createImage(Display, 0, 0x34a7, _writeTextureClientBuffer(source), &none);
    }

    internal bool CopyWriteLinear(nint imported, nint source, LinearPrimeScanoutBuffer buffer)
    {
        uint format = buffer.PrimeFormat;
        return _copyWriteLinear(imported, source, buffer.Width, buffer.Height, buffer.Pitch, &format) == 0 &&
               format == buffer.PrimeFormat;
    }

    internal bool BindGlesApi() => !IsZink ||
        ((delegate* unmanaged[Cdecl]<uint, uint>)Egl("eglBindAPI"))(0x30A0) != 0;

    private void Unload()
    {
        if (Display != 0)
        {
            if (IsZink) _shutdownZink();
            else
            {
                if (_resetLinearCache != null) _resetLinearCache();
                Terminate(Display);
            }
        }
        if (_gles != 0) NativeLibrary.Free(_gles);
        if (_egl != 0) NativeLibrary.Free(_egl);
        if (_vulkan != 0) NativeLibrary.Free(_vulkan);
    }
    private void Terminate(nint display) =>
        ((delegate* unmanaged[Cdecl]<nint, uint>)Egl("eglTerminate"))(display);
}
