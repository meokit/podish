using System.Runtime.InteropServices;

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
        }
        catch
        {
            Unload();
            throw;
        }
    }

    internal nint Egl(string name) => NativeLibrary.GetExport(_egl, name);
    // Called once on a newly current GLES3 context; dispatch pointers alone
    // do not prove that the host implements transform feedback.
    internal bool CurrentContextSupportsTransformFeedback()
    {
        int attribs = 0;
        ((delegate* unmanaged[Cdecl]<uint, int*, void>)Gl[127 - AngleDevice.GlFirst])
            (0x8C8B, &attribs); // GL_MAX_TRANSFORM_FEEDBACK_SEPARATE_ATTRIBS
        uint error = ((delegate* unmanaged[Cdecl]<uint>)Gl[124 - AngleDevice.GlFirst])();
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
