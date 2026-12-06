#if PODISH_NATIVE_VULKAN
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;

namespace Podish.Core.Graphics;

/// <summary>
/// The native SPIRV-Tools validator decides SPIR-V/Vulkan legality. Its
/// grammar-aware binary parser supplies instructions to a much narrower
/// pipeline policy; this is not a second SPIR-V parser or validator.
/// </summary>
internal sealed unsafe class DirectVulkanShaderValidator : IDisposable
{
    internal const string LibraryEnvironment = "PODISH_DIRECT_VULKAN_SPIRV_TOOLS_LIBRARY";
    // Same pinned Khronos revision as scripts/apple/prepare-kosmickrisp.sh.
    internal const string Revision = "ef96ed763b43b59b33b31b362f09a02b729fa1c9";
    internal const int MaxModuleBytes = 64 * 1024;
    private const uint MaxIds = 4096;
    private const int Valid = 0, Unsupported = 1, Invalid = -4, NativeOutOfMemory = -2;
    internal readonly record struct DescriptorAddress(uint Set, uint Binding, uint Element);
    internal readonly record struct UniformRequirement(DescriptorAddress Address, uint DeclaredCount, uint MinimumBytes, bool RobustEligible, uint Stages);

    // The same descriptor element may be read by multiple stages with
    // different statically validated block declarations. Stage visibility,
    // largest declared array extent and largest required byte range must
    // all survive reflection; a shared resource is staged only once.
    internal static UniformRequirement[] MergeUniforms(ReadOnlySpan<UniformRequirement> vertex, ReadOnlySpan<UniformRequirement> fragment)
    {
        var merged = new Dictionary<DescriptorAddress, UniformRequirement>();
        void Add(UniformRequirement requirement)
        {
            if (merged.TryGetValue(requirement.Address, out var prior))
                requirement = new(requirement.Address, Math.Max(prior.DeclaredCount, requirement.DeclaredCount),
                    Math.Max(prior.MinimumBytes, requirement.MinimumBytes), prior.RobustEligible && requirement.RobustEligible,
                    prior.Stages | requirement.Stages);
            merged[requirement.Address] = requirement;
        }
        foreach (var requirement in vertex) Add(requirement);
        foreach (var requirement in fragment) Add(requirement);
        return merged.Values.ToArray();
    }
    internal readonly record struct StorageAccess(uint Offset, uint Length, bool Read, bool Write);
    internal sealed record StorageRequirement(DescriptorAddress Address, uint DeclaredCount, uint MinimumBytes,
        StorageAccess[] Accesses, bool RobustEligible, uint Stages = 32);
    internal static StorageRequirement[] MergeStorageReads(ReadOnlySpan<StorageRequirement> vertex, ReadOnlySpan<StorageRequirement> fragment)
    {
        var merged = new Dictionary<DescriptorAddress, StorageRequirement>();
        void Add(StorageRequirement requirement)
        {
            if (merged.TryGetValue(requirement.Address, out var prior))
                requirement = new(requirement.Address, Math.Max(prior.DeclaredCount, requirement.DeclaredCount),
                    Math.Max(prior.MinimumBytes, requirement.MinimumBytes), prior.Accesses.Concat(requirement.Accesses).Distinct().ToArray(),
                    prior.RobustEligible && requirement.RobustEligible, prior.Stages | requirement.Stages);
            merged[requirement.Address] = requirement;
        }
        foreach (var requirement in vertex) Add(requirement);
        foreach (var requirement in fragment) Add(requirement);
        return merged.Values.ToArray();
    }
    internal readonly record struct InputAttachmentRequirement(DescriptorAddress Address, uint Index);
    internal readonly record struct StorageImageRequirement(DescriptorAddress Address, bool Global, bool Read, bool Write);
    internal readonly record struct SampleRequirement(DescriptorAddress Image, DescriptorAddress? Sampler, uint ViewType, uint Stages, uint ImageCount = 1, bool Compare = false);
    internal static SampleRequirement[] MergeSamples(ReadOnlySpan<SampleRequirement> vertex, ReadOnlySpan<SampleRequirement> fragment)
    {
        var merged = new Dictionary<(DescriptorAddress Image, DescriptorAddress? Sampler, uint ViewType, bool Compare), SampleRequirement>();
        void Add(SampleRequirement sample)
        {
            var key = (sample.Image, sample.Sampler, sample.ViewType, sample.Compare);
            if (merged.TryGetValue(key, out var prior)) sample = sample with { Stages = sample.Stages | prior.Stages, ImageCount = Math.Max(sample.ImageCount, prior.ImageCount) };
            merged[key] = sample;
        }
        foreach (var sample in vertex) Add(sample);
        foreach (var sample in fragment) Add(sample);
        return merged.Values.ToArray();
    }
    internal enum Interpolation : byte { Smooth, Flat, NoPerspective }
    internal readonly record struct InterfaceVariable(uint Location, uint Components,
        Interpolation Mode = Interpolation.Smooth);
    internal sealed record Shader(uint Stage, byte[] EntryPoint, UniformRequirement[] Uniforms, SampleRequirement[] Samples, InterfaceVariable[] Inputs, InterfaceVariable[] Outputs, StorageRequirement[] Storages, uint PushBytes, bool Multiview, bool RequiresInstanceZero, uint FragmentOutputMask, uint? LayerIndex = null, bool WritesViewportIndex = false, bool PointSizeOne = false, uint PushMask = 0, DirectVulkanComputeDomain? ComputeDomain = null, StorageImageRequirement[]? StorageImages = null, uint SharedBytes = 0, InputAttachmentRequirement[]? InputAttachments = null);

    internal static bool VaryingsCompatible(ReadOnlySpan<InterfaceVariable> vertex, ReadOnlySpan<InterfaceVariable> fragment)
    {
        // Vulkan monolithic pipeline stage matching excludes interpolation
        // decorations; the consuming fragment input determines interpolation.
        foreach (var input in fragment)
        {
            bool matched = false;
            foreach (var output in vertex)
                if (output.Location == input.Location && output.Components == input.Components)
                { matched = true; break; }
            if (!matched) return false;
        }
        return true; // unused vertex outputs are legal
    }

    internal static bool InterfaceFits(ReadOnlySpan<InterfaceVariable> values, uint limit)
    {
        foreach (var value in values)
            if ((ulong)value.Location * 4 + value.Components > limit) return false;
        return true;
    }

    private readonly nint _library, _context10, _context11, _relaxedLayoutOptions;
    private readonly delegate* unmanaged[Cdecl]<nint, void> _destroyContext, _destroyDiagnostic, _destroyOptions;
    private readonly delegate* unmanaged[Cdecl]<nint, uint*, nuint, nint*, int> _validate;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, ConstBinary*, nint*, int> _validateOptions;

    [StructLayout(LayoutKind.Sequential)]
    private struct ConstBinary
    {
        internal uint* Code;
        internal nuint WordCount;
    }
    private readonly delegate* unmanaged[Cdecl]<nint, void*, uint*, nuint,
        delegate* unmanaged[Cdecl]<void*, int, uint, uint, uint, uint, uint, int>,
        delegate* unmanaged[Cdecl]<void*, ParsedInstruction*, int>, nint*, int> _parse;

    [StructLayout(LayoutKind.Explicit, Size = 20)]
    private struct ParsedOperand
    {
        [FieldOffset(0)] internal ushort Offset;
        [FieldOffset(2)] internal ushort WordCount;
        [FieldOffset(4)] internal int Kind;
    }

    // LP64 libspirv.h layout for the pinned revision. Operands/words are
    // owned by SPIRV-Tools and valid only during the synchronous callback.
    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct ParsedInstruction
    {
        [FieldOffset(0)] internal uint* Words;
        [FieldOffset(8)] internal ushort WordCount;
        [FieldOffset(10)] internal ushort Opcode;
        [FieldOffset(16)] internal uint TypeId;
        [FieldOffset(20)] internal uint ResultId;
        [FieldOffset(24)] internal ParsedOperand* Operands;
        [FieldOffset(32)] internal ushort OperandCount;
    }

    internal static DirectVulkanShaderValidator? TryLoad(string? path, ILogger logger)
    {
        if (string.IsNullOrEmpty(path)) return null;
        try
        {
            if (!Path.IsPathFullyQualified(path)) throw new ArgumentException("Validator path must be an absolute host path.");
            var validator = new DirectVulkanShaderValidator(path);
            logger.LogInformation("Loaded pinned SPIRV-Tools for direct Vulkan shader validation");
            return validator;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or
            ArgumentException or InvalidOperationException)
        {
            logger.LogWarning(ex, "Direct Vulkan shader validation unavailable; shader module creation is disabled.");
            return null;
        }
    }

    private DirectVulkanShaderValidator(string path)
    {
        _library = NativeLibrary.Load(path);
        try
        {
            var version = (delegate* unmanaged[Cdecl]<nint>)Export("spvSoftwareVersionDetailsString");
            if (Marshal.PtrToStringUTF8(version()) != "SPIRV-Tools v2026.4 " + Revision)
                throw new InvalidOperationException("SPIRV-Tools revision does not match the configured ABI.");
            var createContext = (delegate* unmanaged[Cdecl]<int, nint>)Export("spvContextCreate");
            _destroyContext = (delegate* unmanaged[Cdecl]<nint, void>)Export("spvContextDestroy");
            _destroyDiagnostic = (delegate* unmanaged[Cdecl]<nint, void>)Export("spvDiagnosticDestroy");
            _validate = (delegate* unmanaged[Cdecl]<nint, uint*, nuint, nint*, int>)Export("spvValidateBinary");
            _validateOptions = (delegate* unmanaged[Cdecl]<nint, nint, ConstBinary*, nint*, int>)Export("spvValidateWithOptions");
            var createOptions = (delegate* unmanaged[Cdecl]<nint>)Export("spvValidatorOptionsCreate");
            _destroyOptions = (delegate* unmanaged[Cdecl]<nint, void>)Export("spvValidatorOptionsDestroy");
            var setRelaxLayout = (delegate* unmanaged[Cdecl]<nint, byte, void>)Export("spvValidatorOptionsSetRelaxBlockLayout");
            _relaxedLayoutOptions = createOptions();
            if (_relaxedLayoutOptions == 0) throw new InvalidOperationException("SPIRV-Tools validator options initialization failed.");
            setRelaxLayout(_relaxedLayoutOptions, 1);
            _parse = (delegate* unmanaged[Cdecl]<nint, void*, uint*, nuint,
                delegate* unmanaged[Cdecl]<void*, int, uint, uint, uint, uint, uint, int>,
                delegate* unmanaged[Cdecl]<void*, ParsedInstruction*, int>, nint*, int>)Export("spvBinaryParse");
            _context10 = createContext((int)ShaderTarget.Vulkan10);
            _context11 = createContext((int)ShaderTarget.Vulkan11);
            if (_context10 == 0 || _context11 == 0) throw new InvalidOperationException("SPIRV-Tools context initialization failed.");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private nint Export(string name) => NativeLibrary.GetExport(_library, name);

    public void Dispose()
    {
        if (_relaxedLayoutOptions != 0) _destroyOptions(_relaxedLayoutOptions);
        if (_context10 != 0) _destroyContext(_context10);
        if (_context11 != 0) _destroyContext(_context11);
        NativeLibrary.Free(_library);
    }

    // Called only with a single bounded guest snapshot under the device gate.
    // Exact same snapshot is passed to the real driver after both checks.
    internal int Check(ReadOnlySpan<byte> bytes, bool multiview, bool deviceGroup, bool storageClass, ShaderTarget target, bool subgroupBasic, out Shader? shader, bool storage16 = false, bool relaxedLayout = false, bool drawParameters = false, bool shaderViewportIndexLayer = false)
    {
        shader = null;
        if (bytes.Length < 20 || (bytes.Length & 3) != 0) return -3;
        if (bytes.Length > MaxModuleBytes) return -8;
        var words = MemoryMarshal.Cast<byte, uint>(bytes);
        if (!BitConverter.IsLittleEndian || words[0] != 0x07230203 || words[4] != 0 || words[3] == 0) return -3;
        if (!DirectVulkanCapabilityPolicy.SpirvVersionSupported(target, words[1]) || words[3] > MaxIds) return -8;
        nint context = target == ShaderTarget.Vulkan11 ? _context11 : _context10;
        bool core11 = target == ShaderTarget.Vulkan11;
        fixed (uint* code = words)
        {
            nint diagnostic = 0;
            int result;
            try
            {
                if (relaxedLayout && !core11)
                {
                    var binary = new ConstBinary { Code = code, WordCount = (nuint)words.Length };
                    result = _validateOptions(context, _relaxedLayoutOptions, &binary, &diagnostic);
                }
                else result = _validate(context, code, (nuint)words.Length, &diagnostic);
            }
            finally { if (diagnostic != 0) _destroyDiagnostic(diagnostic); }
            if (result != Valid) return result == NativeOutOfMemory ? -1 : -3;

            var policy = new PipelinePolicy((int)words[3], multiview, deviceGroup, storageClass || core11, core11 && subgroupBasic, storage16, relaxedLayout || core11, drawParameters, shaderViewportIndexLayer);
            var handle = GCHandle.Alloc(policy);
            diagnostic = 0;
            try
            {
                result = _parse(context, (void*)GCHandle.ToIntPtr(handle), code, (nuint)words.Length,
                    null, &Visit, &diagnostic);
                if (result != Valid) return result == Unsupported ? -8 : result == NativeOutOfMemory ? -1 : -3;
                shader = policy.Finish();
                return shader == null ? -8 : 0;
            }
            finally
            {
                if (diagnostic != 0) _destroyDiagnostic(diagnostic);
                handle.Free();
            }
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Visit(void* data, ParsedInstruction* instruction)
    {
        // Never allow a managed exception to cross the native C callback.
        try
        {
            var policy = (PipelinePolicy)GCHandle.FromIntPtr((nint)data).Target!;
            return policy.Visit(instruction->Opcode, instruction->TypeId, instruction->ResultId,
                new ReadOnlySpan<uint>(instruction->Words, instruction->WordCount),
                new ReadOnlySpan<ParsedOperand>(instruction->Operands, instruction->OperandCount)) ? Valid : Unsupported;
        }
        catch (OutOfMemoryException) { return NativeOutOfMemory; }
        catch (Exception) { return Invalid; }
    }

    // Only the metadata required by the present fixed pipeline: entry point,
    // capability/storage class, and input/output declarations. SPIRV-Tools
    // owns binary decoding, instruction grammar, ID/type/control-flow rules,
    // and Vulkan environment validation. Unknown features fail closed.
    private sealed class PipelinePolicy(int bound, bool multiview, bool deviceGroup, bool storageClass, bool subgroupBasic, bool storage16, bool relaxedLayout, bool drawParameters, bool shaderViewportIndexLayer)
    {
        private const uint UniformConstant = 0, Input = 1, Uniform = 2, Output = 3, Workgroup = 4, Private = 6, Function = 7, PushConstant = 9, StorageBuffer = 12;
        private const uint ShaderCapability = 1, MatrixCapability = 0, MultiViewCapability = 4439, DeviceGroupCapability = 4437, GroupNonUniformCapability = 61, StorageBuffer16BitCapability = 4433, DrawParametersCapability = 4427, ShaderViewportIndexLayerCapability = 5254;
        private const uint Vertex = 0, Fragment = 4, Compute = 5, OriginUpperLeft = 7, LocalSize = 17;
        private const uint Position = 0, PointSize = 1, ClipDistance = 3, CullDistance = 4,
            Layer = 9, ViewportIndex = 10, FragCoord = 15, FrontFacing = 17, WorkgroupSize = 25, VertexIndex = 42, InstanceIndex = 43, ViewIndex = 4440, DeviceIndex = 4438, WorkgroupId = 26, LocalInvocationId = 27, GlobalInvocationId = 28, BaseVertex = 4424, BaseInstance = 4425, DrawIndex = 4426,
            SubgroupSize = 36, NumSubgroups = 38, SubgroupId = 40, SubgroupLocalInvocationId = 41;
        private const uint BuiltIn = 11, Location = 30, None = uint.MaxValue;
        // Core opcodes from SPIRV-Headers; parsed instructions, not raw stream offsets.
        private enum Op : ushort
        {
            Extension = 10, ExtInstImport = 11, MemoryModel = 14, EntryPoint = 15, ExecutionMode = 16, Capability = 17,
            TypeBool = 20, TypeInt = 21, TypeFloat = 22, TypeVector = 23, TypeMatrix = 24,
            TypeImage = 25, TypeSampler = 26, TypeSampledImage = 27, TypeArray = 28, TypeRuntimeArray = 29,
            TypeStruct = 30, TypeOpaque = 31, TypePointer = 32, TypeForwardPointer = 39, Constant = 43, ConstantComposite = 44, ConstantNull = 46,
            SpecConstantTrue = 48, SpecConstantFalse = 49, SpecConstant = 50, SpecConstantComposite = 51, SpecConstantOp = 52,
            Function = 54, FunctionEnd = 56, FunctionCall = 57, Variable = 59, Load = 61, Store = 62,
            AccessChain = 65, InBoundsAccessChain = 66, PtrAccessChain = 67, InBoundsPtrAccessChain = 70,
            VectorExtractDynamic = 77, VectorInsertDynamic = 78, VectorShuffle = 79, CompositeConstruct = 80, CompositeExtract = 81, CopyObject = 83, Bitcast = 124,
            ImageRead = 98, ImageWrite = 99,
            IAdd = 128, IMul = 132, ULessThan = 176, SLessThan = 177,
            SampledImage = 86, ImageSampleImplicitLod = 87, ImageSampleExplicitLod = 88, ImageSampleDrefImplicitLod = 89, ImageSampleDrefExplicitLod = 90,
            Decorate = 71, MemberDecorate = 72,
            DecorationGroup = 73, GroupDecorate = 74, GroupMemberDecorate = 75,
            ControlBarrier = 224, MemoryBarrier = 225, LoopMerge = 246, SelectionMerge = 247, Label = 248, Branch = 249, BranchConditional = 250, Switch = 251, Return = 253, Unreachable = 255, GroupNonUniformElect = 333
        }
        private readonly record struct Type(Op Kind, uint A, uint B, uint[]? Members = null);
        private readonly record struct Variable(uint TypeId, uint Storage);
        private readonly record struct Decoration(uint Kind, uint Value);
        private readonly Type[] _types = new Type[bound];
        private readonly uint[] _valueTypes = new uint[bound];
        private readonly Dictionary<uint, uint> _boundedIndices = [];
        private readonly HashSet<uint> _instanceIndexValues = [];
        private bool _requiresInstanceZero, _usesMultiview, _usesSubgroup;
        private readonly Variable[] _variables = new Variable[bound];
        private readonly Dictionary<uint, uint> _constants = [];
        private readonly Dictionary<uint, float> _floatConstants = [];
        private readonly Dictionary<uint, Decoration> _decorations = [];
        private readonly Dictionary<uint, Interpolation> _interpolation = [];
        private readonly Dictionary<uint, (uint Root, uint Type, uint Component, bool Writable)> _interfacePointers = [];
        private readonly Dictionary<uint, uint> _varyingWrites = [];
        private readonly Dictionary<(uint Type, uint Member), uint> _memberBuiltIns = [];
        private readonly HashSet<uint> _blocks = [], _bufferBlocks = [];
        private readonly HashSet<(uint Type, uint Member)> _nonWritableMembers = [];
        private readonly Dictionary<uint, uint> _descriptorSets = [], _bindings = [];
        private readonly Dictionary<(uint Type, uint Member), uint> _offsets = [];
        private readonly Dictionary<(uint Type, uint Member), uint> _matrixStrides = [];
        private readonly Dictionary<uint, uint> _arrayStrides = [];
        private readonly Dictionary<uint, (bool Global, uint Component)> _invocationPointers = [];
        private readonly Dictionary<uint, bool> _invocationVectors = [], _invocationCoords = [], _coordLocals = [];
        private readonly HashSet<uint> _storageImageTypes = [], _nonReadableImages = [], _nonWritableImages = [], _coordLocalEscapes = [];
        private readonly Dictionary<uint, (bool Global, bool Read, bool Write)> _storageImageAccesses = [];
        private readonly Dictionary<uint, DirectVulkanWorkgroupArrayState> _sharedArrays = [];
        private readonly Dictionary<uint, (uint Root, uint ElementType, bool Lane)> _sharedPointers = [];
        private uint _sharedBytes;
        private int _sharedBarriers;
        private readonly Dictionary<uint, DirectVulkanComputeIndex> _invocationIndices = [], _indexLocals = [];
        private readonly Dictionary<(uint Root, uint Element, uint Member), DirectVulkanComputeIndex> _arrayIndices = [];
        private readonly HashSet<(uint Type, uint Member)> _columnMajor = [];
        private readonly Dictionary<uint, (uint Root, uint Element, uint Block, uint Member, bool Writable, uint MemberType, DirectVulkanComputeIndex? Index)> _resourcePointers = [];
        private readonly Dictionary<(uint Root, uint Element, uint Member), uint> _resourceAccesses = [];
        private readonly Dictionary<uint, uint> _imageLoads = [];
        private readonly Dictionary<uint, (uint Root, uint Element)> _opaquePointers = [];
        private readonly HashSet<uint> _inputAttachmentTypes = [], _inputAttachmentReads = [], _zeroInt2 = [];
        private readonly Dictionary<uint, uint> _inputAttachmentIndices = [];
        private bool _inputAttachmentCapability;
        private readonly Dictionary<uint, (uint Image, uint Sampler, uint Element)> _sampledValues = [];
        private readonly HashSet<(uint Image, uint Sampler, uint Element)> _samples = [];
        private readonly HashSet<uint> _shadowImageTypes = [];
        private const uint CombinedArrayCap = 48;
        private uint _model = None, _entryId;
        private byte[]? _entry;
        private uint[]? _interface;
        private uint _modeTarget, _workgroupSizeId;
        private readonly DirectVulkanComputeFlow _computeFlow = new();
        private readonly Dictionary<uint, (uint Local, uint Block)> _loopLoads = [];
        private readonly List<(uint Local, uint Value, uint Block)> _loopStores = [];
        private readonly Dictionary<uint, (Op Opcode, uint Left, uint Right, uint Block)> _loopOps = [];
        private bool _originUpperLeft, _hasLocalSize, _insideFunction;
        private DirectVulkanComputeWorkgroup _localSize;
        private bool MultiCompute => _model == Compute && _hasLocalSize && _localSize.Multi;
        private int _instructions, _functionCount, _labelCount;
        private readonly Dictionary<uint, uint> _layerOutputStores = [];
        private uint? _layerIndex;
        private bool _writesViewportIndex, _pointSizeOne;
        private readonly HashSet<uint> _pointSizePointers = [];


        private bool Storage(uint value) => value is UniformConstant or Input or Uniform or Output or Private or Function or PushConstant || storageClass && value == StorageBuffer || MultiCompute && value == Workgroup;
        private static bool Literal(ReadOnlySpan<uint> words, ReadOnlySpan<byte> expected) =>
            MemoryMarshal.AsBytes(words).StartsWith(expected) &&
            MemoryMarshal.AsBytes(words)[expected.Length..].IndexOfAnyExcept((byte)0) < 0;

        private bool WritePointSizeOne(Op op, uint id, ReadOnlySpan<uint> w)
        {
            if (_model != Vertex || _pointSizeOne || op != Op.Store || w.Length != 3 || w[1] != id ||
                !_floatConstants.TryGetValue(w[2], out float size) || size != 1f) return false;
            _pointSizeOne = true;
            return true;
        }

        private bool PositionOnlyBlockAccess(Op op, uint typeId, uint resultId, ReadOnlySpan<uint> w, ReadOnlySpan<ParsedOperand> operands)
        {
            // gl_PerVertex can declare optional PointSize/ClipDistance/
            // CullDistance even when the associated features are disabled.
            // Only Position or an explicit constant-one PointSize store is allowed;
            // copying/loading or aliasing the entire output block is not.
            // The official parser identifies actual ID operands (not literals).
            foreach (var operand in operands)
            {
                if (operand.Kind != 1 || operand.WordCount != 1) continue; // SPV_OPERAND_TYPE_ID
                uint id = w[operand.Offset];
                if (_pointSizePointers.Contains(id))
                {
                    if (!WritePointSizeOne(op, id, w)) return false;
                    continue;
                }
                var variable = _variables[id];
                if (variable.TypeId == 0 || variable.Storage != Output) continue;
                if (_decorations.TryGetValue(id, out var point) && point.Kind == BuiltIn && point.Value == PointSize)
                {
                    if (!WritePointSizeOne(op, id, w)) return false;
                    continue;
                }
                if (_decorations.TryGetValue(id, out var output) && output.Kind == BuiltIn && output.Value is Layer or ViewportIndex)
                {
                    // Direct constant stores only; no pointer aliasing or conditional
                    // writes. Official validation establishes type/control flow.
                    if (!shaderViewportIndexLayer || _model != Vertex || op != Op.Store ||
                        w.Length != 3 || w[1] != id || !_constants.TryGetValue(w[2], out uint value) ||
                        (output.Value == Layer ? value >= DirectVulkanPhysicalProfile.ArrayLayerCap : value != 0) ||
                        !_layerOutputStores.TryAdd(id, value)) return false;
                    continue;
                }
                uint pointee = _types[variable.TypeId].A;
                if (_types[pointee].Kind != Op.TypeStruct) continue;
                if (op is not (Op.AccessChain or Op.InBoundsAccessChain) || w.Length < 5 || w[3] != id ||
                    !_constants.TryGetValue(w[4], out uint member) ||
                    !_memberBuiltIns.TryGetValue((pointee, member), out uint builtin))
                    return false;
                if (builtin == PointSize)
                {
                    if (_model != Vertex || w.Length != 5 || _types[typeId].Kind != Op.TypePointer ||
                        _types[typeId].B != Output || !Float32(_types[typeId].A) ||
                        !_pointSizePointers.Add(resultId)) return false;
                }
                else if (builtin != Position) return false;
            }
            return true;
        }

        // Ordinary user interfaces are scalar/vector float32 values. A
        // constant component access is fine; pointer aliases, array/matrix
        // interfaces, dynamic component addressing and pointer escapes are not.
        private bool UserInterfaceAccess(Op op, uint typeId, uint resultId, ReadOnlySpan<uint> w,
            ReadOnlySpan<ParsedOperand> operands)
        {
            foreach (var operand in operands)
            {
                if (operand.Kind != 1 || operand.WordCount != 1) continue;
                uint id = w[operand.Offset];
                var variable = _variables[id];
                if (variable.TypeId != 0 && (variable.Storage == Input || variable.Storage == Output && _model == Vertex) &&
                    _decorations.TryGetValue(id, out var location) && location.Kind == Location)
                {
                    bool writable = variable.Storage == Output;
                    uint value = _types[variable.TypeId].A, components = FloatInterfaceComponents(value);
                    if (components == 0) return false;
                    if (!writable && op == Op.Load && w.Length == 4 && w[3] == id && typeId == value) continue;
                    if (writable && op == Op.Store && w.Length == 3 && w[1] == id && _valueTypes[w[2]] == value)
                    {
                        _varyingWrites[id] = (1u << (int)components) - 1;
                        continue;
                    }
                    if (components > 1 && (op is Op.AccessChain or Op.InBoundsAccessChain) &&
                        w.Length == 5 && w[3] == id && _constants.TryGetValue(w[4], out uint component) && component < components &&
                        _types[typeId].Kind == Op.TypePointer && _types[typeId].B == variable.Storage &&
                        _types[typeId].A == _types[value].A)
                    {
                        _interfacePointers.Add(resultId, (id, _types[value].A, component, writable));
                        continue;
                    }
                    return false;
                }
                if (_interfacePointers.TryGetValue(id, out var pointer))
                {
                    if (!pointer.Writable && op == Op.Load && w.Length == 4 && w[3] == id && typeId == pointer.Type) continue;
                    if (pointer.Writable && op == Op.Store && w.Length == 3 && w[1] == id && _valueTypes[w[2]] == pointer.Type)
                    {
                        _varyingWrites[pointer.Root] = _varyingWrites.GetValueOrDefault(pointer.Root) | (1u << (int)pointer.Component);
                        continue;
                    }
                    return false;
                }
            }
            return true;
        }

        // Track only actual invocation-ID components and straight-line positive
        // affine integer expressions. No pointer escapes or unknown local
        // mutations can establish an index proof.
        private bool InvocationAccess(Op op, uint typeId, uint resultId, ReadOnlySpan<uint> w,
            ReadOnlySpan<ParsedOperand> operands)
        {
            if (!MultiCompute) return true;
            void Component(bool global, uint component)
            {
                if (component < 2) _invocationIndices[resultId] = new(global, component == 0 ? 1u : 0, component == 1 ? 1u : 0);
            }
            foreach (var operand in operands)
            {
                if (operand.Kind != 1 || operand.WordCount != 1) continue;
                uint id = w[operand.Offset];
                var variable = _variables[id];
                if (variable.TypeId != 0 && variable.Storage == Input &&
                    _decorations.TryGetValue(id, out var builtin) && builtin.Kind == BuiltIn &&
                    builtin.Value is GlobalInvocationId or LocalInvocationId)
                {
                    bool global = builtin.Value == GlobalInvocationId;
                    uint vector = _types[variable.TypeId].A;
                    if (_types[vector].Kind != Op.TypeVector || _types[vector].B != 3 || !Int32(_types[vector].A)) return false;
                    if (op == Op.Load && w.Length == 4 && w[3] == id && typeId == vector)
                    {
                        _invocationVectors.Add(resultId, global); continue;
                    }
                    if (op is Op.AccessChain or Op.InBoundsAccessChain && w.Length == 5 && w[3] == id &&
                        _constants.TryGetValue(w[4], out uint component) && component < 3 &&
                        _types[typeId].Kind == Op.TypePointer && _types[typeId].B == Input && _types[typeId].A == _types[vector].A)
                    {
                        _invocationPointers.Add(resultId, (global, component)); continue;
                    }
                    return false;
                }
                if (_invocationPointers.TryGetValue(id, out var pointer))
                {
                    if (op != Op.Load || w.Length != 4 || w[3] != id || !Int32(typeId)) return false;
                    Component(pointer.Global, pointer.Component);
                }
                // An unoptimized GLSL shader often stores the ID into a
                // function scalar. Only direct loads/stores of these locals
                // are accepted. Forward control-flow joins intersect their
                // index facts; no branch-local assignment can prove a
                // different path's resource index.
                if (variable.TypeId != 0 && variable.Storage == Function && (Int32(_types[variable.TypeId].A) || Int2(_types[variable.TypeId].A)))
                {
                    if (op == Op.Load && w.Length == 4 && w[3] == id && (Int32(typeId) || Int2(typeId)))
                    {
                        if (Int32(typeId)) _loopLoads.Add(resultId, (id, _computeFlow.CurrentLabel));
                        if (_indexLocals.TryGetValue(id, out var index)) _invocationIndices[resultId] = index;
                        if (!_coordLocalEscapes.Contains(id) && _coordLocals.TryGetValue(id, out bool coord)) _invocationCoords[resultId] = coord;
                    }
                    else if (op == Op.Store && w.Length == 3 && w[1] == id)
                    {
                        if (Int32(_types[variable.TypeId].A)) _loopStores.Add((id, w[2], _computeFlow.CurrentLabel));
                        if (_invocationIndices.TryGetValue(w[2], out var index)) _indexLocals[id] = index;
                        else _indexLocals.Remove(id);
                        if (!_coordLocalEscapes.Contains(id) && _invocationCoords.TryGetValue(w[2], out bool coord)) _coordLocals[id] = coord;
                        else _coordLocals.Remove(id);
                    }
                    else if (Int2(_types[variable.TypeId].A))
                    {
                        // Preserve ordinary local vector operations, but
                        // an escaped pointer must never prove coordinates.
                        _coordLocals.Remove(id); _coordLocalEscapes.Add(id);
                    }
                    else return false;
                }
            }
            if (op is Op.IAdd or Op.ULessThan or Op.SLessThan && w.Length == 5)
                _loopOps.Add(resultId, (op, w[3], w[4], _computeFlow.CurrentLabel));
            if (Int32(typeId))
            {
                if (op == Op.CompositeExtract && w.Length == 5 && _invocationVectors.TryGetValue(w[3], out bool global))
                    Component(global, w[4]);
                else if (op is Op.CopyObject or Op.Bitcast && w.Length == 4 && Int32(_valueTypes[w[3]]) && _invocationIndices.TryGetValue(w[3], out var copy))
                    _invocationIndices[resultId] = copy;
                else if (op == Op.IAdd && w.Length == 5 && _invocationIndices.TryGetValue(w[3], out var a) &&
                    _invocationIndices.TryGetValue(w[4], out var b) && DirectVulkanComputeIndex.TryAdd(a, b, out var sum))
                    _invocationIndices[resultId] = sum;
                else if (op == Op.IMul && w.Length == 5)
                {
                    if (_invocationIndices.TryGetValue(w[3], out var index) && _constants.TryGetValue(w[4], out uint scale) &&
                        index.TryScale(scale, out var product) ||
                        _invocationIndices.TryGetValue(w[4], out index) && _constants.TryGetValue(w[3], out scale) &&
                        index.TryScale(scale, out product)) _invocationIndices[resultId] = product;
                }
            }
            if (Int2(typeId))
            {
                if (op == Op.VectorShuffle && w.Length == 7 && w[5] == 0 && w[6] == 1 &&
                    _invocationVectors.TryGetValue(w[3], out bool source))
                    _invocationCoords[resultId] = source;
                else if (op is Op.CopyObject or Op.Bitcast && w.Length == 4 && Int2(_valueTypes[w[3]]) &&
                    _invocationCoords.TryGetValue(w[3], out source))
                    _invocationCoords[resultId] = source;
                else if (op == Op.CompositeConstruct && w.Length == 5 &&
                    _invocationIndices.TryGetValue(w[3], out var x) && _invocationIndices.TryGetValue(w[4], out var y) &&
                    x.X == 1 && x.Y == 0 && y.X == 0 && y.Y == 1 && x.Global == y.Global)
                    _invocationCoords[resultId] = x.Global;
            }
            return true;
        }

        private bool SharedArrayType(uint id, out uint count, out uint element)
        {
            var t = _types[id]; count = 0; element = t.A;
            return MultiCompute && t.Kind == Op.TypeArray && (Int32(t.A) || Float32(t.A)) &&
                _constants.TryGetValue(t.B, out count) && count == _localSize.X * _localSize.Y * _localSize.Z;
        }

        private bool WorkgroupAccess(Op op, uint typeId, uint resultId, ReadOnlySpan<uint> w, ReadOnlySpan<ParsedOperand> operands)
        {
            bool sharedResult = typeId != 0 && _types[typeId].Kind == Op.TypePointer && _types[typeId].B == Workgroup;
            if (sharedResult && op is not (Op.AccessChain or Op.InBoundsAccessChain)) return false;
            bool found = false;
            foreach (var operand in operands)
            {
                if (operand.Kind != 1 || operand.WordCount != 1) continue;
                uint id = w[operand.Offset];
                var variable = _variables[id];
                if (variable.TypeId != 0 && variable.Storage == Workgroup)
                {
                    if (!sharedResult || found || w.Length != 5 || w[3] != id ||
                        !_sharedArrays.ContainsKey(id) || !SharedArrayType(_types[variable.TypeId].A, out uint count, out uint element) ||
                        _types[typeId].A != element) return false;
                    bool lane = _invocationIndices.TryGetValue(w[4], out var index) &&
                        DirectVulkanWorkgroupArrayState.IsLaneIndex(_localSize, index);
                    if (!lane && (!_constants.TryGetValue(w[4], out uint constant) || constant >= count)) return false;
                    _sharedPointers.Add(resultId, (id, element, lane));
                    found = true;
                }
                else if (_sharedPointers.TryGetValue(id, out var pointer))
                {
                    var state = _sharedArrays[pointer.Root];
                    if (op == Op.Load && w.Length == 4 && w[3] == id && typeId == pointer.ElementType)
                    {
                        if (!state.TryRead()) return false;
                    }
                    else if (op == Op.Store && w.Length == 3 && w[1] == id &&
                        _valueTypes[w[2]] == pointer.ElementType && pointer.Lane)
                    {
                        if (!state.TryWrite()) return false;
                    }
                    else return false;
                }
            }
            return !sharedResult || found;
        }

        private bool WorkgroupBarrier(ReadOnlySpan<uint> w)
        {
            // Workgroup execution and memory scope, AcquireRelease |
            // WorkgroupMemory. Single basic block + no divergent exit is
            // required by Finish, so every invocation reaches this barrier.
            if (!MultiCompute || _sharedArrays.Count == 0 || _sharedBarriers == DirectVulkanWorkgroupArrayState.BarrierCap ||
                w.Length != 4 || !_constants.TryGetValue(w[1], out uint execution) || execution != 2 ||
                !_constants.TryGetValue(w[2], out uint memory) || memory != 2 ||
                !_constants.TryGetValue(w[3], out uint semantics) || semantics != 0x108) return false;
            _sharedBarriers++;
            foreach (var state in _sharedArrays.Values) state.Barrier();
            return true;
        }

        private bool UniformAccess(Op op, uint typeId, uint resultId, ReadOnlySpan<uint> w,
            ReadOnlySpan<ParsedOperand> operands)
        {
            bool uniformResult = typeId != 0 && _types[typeId].Kind == Op.TypePointer && _types[typeId].B is Uniform or PushConstant or StorageBuffer;
            if (uniformResult && op is not (Op.AccessChain or Op.InBoundsAccessChain)) return false;
            (uint Root, uint Element, uint Block, uint Member, bool Writable, uint MemberType, DirectVulkanComputeIndex? Index)? chain = null;
            foreach (var operand in operands)
            {
                if (operand.Kind != 1 || operand.WordCount != 1) continue;
                uint id = w[operand.Offset];
                if (_variables[id].TypeId != 0 && _variables[id].Storage is Uniform or PushConstant or StorageBuffer)
                {
                    if (op is not (Op.AccessChain or Op.InBoundsAccessChain) || w.Length is < 5 or > 7 ||
                        w[3] != id || !uniformResult) return false;
                    uint blockId = _types[_variables[id].TypeId].A, element = 0;
                    int memberWord = 4;
                    bool push = _variables[id].Storage == PushConstant;
                    if (_types[blockId].Kind == Op.TypeArray)
                    {
                        if (push || w.Length < 6 ||
                            !DescriptorArray(_types[blockId], out uint count) ||
                            !_constants.TryGetValue(w[4], out element) || element >= count) return false;
                        blockId = _types[blockId].A; memberWord++;
                    }
                    if (!_constants.TryGetValue(w[memberWord], out uint member)) return false;
                    var block = _types[blockId];
                    bool writable = !push && (_variables[id].Storage == StorageBuffer || _bufferBlocks.Contains(blockId));

                    if (_model is not (Vertex or Fragment or Compute) ||
                        block.Kind != Op.TypeStruct || member >= block.Members!.Length ||
                        writable && _model != Compute && (!_nonWritableMembers.Contains((blockId, member)) || !Vector4_32(block.Members[member])) ||
                        MemberBytes(blockId, member, block.Members[member], writable, push) == 0 ||
                        _types[typeId].B != _variables[id].Storage) return false;
                    uint memberType = block.Members[member];
                    DirectVulkanComputeIndex? arrayIndex = null;
                    if (writable && ComputeArray(memberType, out _))
                    {
                        if (w.Length != memberWord + 2 || !_invocationIndices.TryGetValue(w[memberWord + 1], out var index) ||
                            !index.IsLinear) return false;
                        arrayIndex = index; memberType = _types[memberType].A;
                    }
                    else if (w.Length != memberWord + 1) return false;
                    if (_types[typeId].A != memberType) return false;
                    chain = (id, element, blockId, member, writable, memberType, arrayIndex);
                }
                else if (_resourcePointers.TryGetValue(id, out var pointer))
                {
                    bool load = op == Op.Load && w.Length == 4 && w[3] == id &&
                        typeId == pointer.MemberType;
                    bool store = pointer.Writable && _model == Compute && op == Op.Store && w.Length == 3 && w[1] == id &&
                        _valueTypes[w[2]] == pointer.MemberType;
                    if (!load && !store || store && (_nonWritableMembers.Contains((pointer.Block, pointer.Member)) || MultiCompute && pointer.Index == null)) return false;
                    // Validated direct resource member only, no pointer
                    // escape, atomics or arbitrary accesses. Reflect both
                    // conditional and unconditional accesses conservatively.
                    var key = (pointer.Root, pointer.Element, pointer.Member);
                    if (pointer.Index is { } index)
                    {
                        // Every access to a given array member uses the
                        // same injective expression; no cross-invocation
                        // read/write indexing of that member.
                        if (_arrayIndices.TryGetValue(key, out var prior) && prior != index) return false;
                        _arrayIndices[key] = index;
                    }
                    _resourceAccesses[key] = _resourceAccesses.GetValueOrDefault(key) | (load ? 1u : 2u);
                }
            }
            if (uniformResult)
            {
                if (chain is not { } member) return false;
                _resourcePointers.Add(resultId, member);
            }
            return true;
        }

        private bool OpaqueType(uint id) => _types[id].Kind is Op.TypeImage or Op.TypeSampler or Op.TypeSampledImage;

        private bool CombinedArray(Type type, out uint count)
        {
            count = 0;
            return type.Kind == Op.TypeArray && _types[type.A].Kind == Op.TypeSampledImage &&
                _constants.TryGetValue(type.B, out count) && count is > 0 and <= CombinedArrayCap;
        }

        // Direct graphics loads from scalar descriptor variables or constant
        // elements of a combined sampler array, plus scalar compute loads.
        // optional pairing of separate image/sampler, and normalized
        // 2D/2D-array/cube implicit sampling, scalar explicit LOD or
        // dimension-matched explicit gradients. The
        // native normalized sampler clamps LOD to the finite configured range
        // and to the validated image view. No opaque value escapes this SSA chain.
        private bool SampleAccess(Op op, uint typeId, uint resultId, ReadOnlySpan<uint> w,
            ReadOnlySpan<ParsedOperand> operands)
        {
            bool opaqueResult = typeId != 0 && OpaqueType(typeId);
            if (typeId != 0 && _types[typeId].Kind == Op.TypePointer && _types[typeId].B == UniformConstant)
            {
                if (_model is not (Vertex or Fragment) || op is not (Op.AccessChain or Op.InBoundsAccessChain) ||
                    w.Length != 5 || _variables[w[3]] is not { TypeId: not 0, Storage: UniformConstant } variable)
                    return false;
                var array = _types[_types[variable.TypeId].A];
                if (!CombinedArray(array, out uint count) || !_constants.TryGetValue(w[4], out uint element) ||
                    element >= count || _types[typeId].A != array.A) return false;
                _opaquePointers.Add(resultId, (w[3], element));
                return true;
            }
            if (_model == Fragment && op == Op.ImageRead)
            {
                if (w.Length != 5 || !Float4(typeId) ||
                    !_imageLoads.TryGetValue(w[3], out uint input) ||
                    !_inputAttachmentTypes.Contains(_valueTypes[w[3]]) || !_zeroInt2.Contains(w[4])) return false;
                _inputAttachmentReads.Add(input);
                return true;
            }
            if (MultiCompute && (opaqueResult && _storageImageTypes.Contains(typeId) || op is Op.ImageRead or Op.ImageWrite))
            {
                if (op == Op.Load && opaqueResult && _storageImageTypes.Contains(typeId) && w.Length == 4 &&
                    _variables[w[3]] is { TypeId: not 0, Storage: UniformConstant } variable && _types[variable.TypeId].A == typeId)
                {
                    _imageLoads.Add(resultId, w[3]);
                    return true;
                }
                bool read = op == Op.ImageRead;
                if (!(read ? w.Length == 5 && Float4(typeId) : op == Op.ImageWrite && w.Length == 4 && Float4(_valueTypes[w[3]])))
                    return false;
                uint image = w[read ? 3 : 1], coordinate = w[read ? 4 : 2];
                if (!_imageLoads.TryGetValue(image, out uint root) || !_storageImageTypes.Contains(_valueTypes[image]) ||
                    !_invocationCoords.TryGetValue(coordinate, out bool global) ||
                    read && !_nonWritableImages.Contains(root) || !read && !_nonReadableImages.Contains(root) ||
                    _storageImageAccesses.ContainsKey(root)) return false;
                // One straight-line access to each declared image; typed
                // image reads and writes are separated, no opaque escape.
                _storageImageAccesses.Add(root, (global, read, !read));
                return true;
            }
            if (opaqueResult || op is Op.SampledImage or Op.ImageSampleImplicitLod or Op.ImageSampleExplicitLod or Op.ImageSampleDrefImplicitLod or Op.ImageSampleDrefExplicitLod)
            {
                if (_model is not (Vertex or Fragment or Compute)) return false;
                switch (op)
                {
                    case Op.Load:
                        if (!opaqueResult || w.Length != 4 || _storageImageTypes.Contains(typeId)) return false;
                        if (_opaquePointers.TryGetValue(w[3], out var pointer))
                        {
                            if (_types[typeId].Kind != Op.TypeSampledImage ||
                                _types[_valueTypes[w[3]]].A != typeId) return false;
                            _sampledValues.Add(resultId, (pointer.Root, 0, pointer.Element));
                            return true;
                        }
                        if (_variables[w[3]] is not { TypeId: not 0, Storage: UniformConstant } variable ||
                            _types[variable.TypeId].A != typeId) return false;
                        if (_types[typeId].Kind == Op.TypeSampledImage)
                            _sampledValues.Add(resultId, (w[3], 0, 0));
                        else _imageLoads.Add(resultId, w[3]);
                        return true;
                    case Op.SampledImage:
                        if (w.Length != 5 || _types[typeId].Kind != Op.TypeSampledImage ||
                            !_imageLoads.TryGetValue(w[3], out uint image) || !_imageLoads.TryGetValue(w[4], out uint sampler) ||
                            _types[_valueTypes[w[3]]].Kind != Op.TypeImage || _types[_valueTypes[w[4]]].Kind != Op.TypeSampler ||
                            _types[typeId].A != _valueTypes[w[3]] || _inputAttachmentTypes.Contains(_valueTypes[w[3]])) return false;
                        _sampledValues.Add(resultId, (image, sampler, 0));
                        return true;
                    case Op.ImageSampleDrefImplicitLod:
                    case Op.ImageSampleDrefExplicitLod:
                        bool explicitCompare = op == Op.ImageSampleDrefExplicitLod;
                        if (_model != Fragment || w.Length != (explicitCompare ? 8 : 6) || !Float32(typeId) ||
                            explicitCompare && (w[6] != 2 || !_floatConstants.TryGetValue(w[7], out float compareLod) || compareLod != 0) ||
                            !_sampledValues.TryGetValue(w[3], out var shadow) ||
                            !_shadowImageTypes.Contains(_types[_valueTypes[w[3]]].A) ||
                            !ShadowCoordinates(_types[_types[_valueTypes[w[3]]].A].B, FloatInterfaceComponents(_valueTypes[w[4]])) ||
                            !Float32(_valueTypes[w[5]])) return false;
                        _samples.Add(shadow);
                        return _samples.Count <= CombinedArrayCap;
                    case Op.ImageSampleImplicitLod:
                    case Op.ImageSampleExplicitLod:
                        bool explicitLod = op == Op.ImageSampleExplicitLod;
                        if (w.Length < 5 || (!explicitLod && w.Length != 5) ||
                            !Float4(typeId) ||
                            !_sampledValues.TryGetValue(w[3], out var sample)) return false;
                        uint imageType = _types[_valueTypes[w[3]]].A;
                        if (_shadowImageTypes.Contains(imageType)) return false;
                        uint viewType = _types[imageType].B;
                        // Reviewed vertex/compute profile: 2D and 2D-array views and
                        // explicit finite constant LOD, never derivatives
                        // or dynamic opaque descriptor indexing.
                        if (_model is Vertex or Compute && (!explicitLod || viewType is not (1 or 5) || w.Length != 7 || w[5] != 2 ||
                            !_floatConstants.TryGetValue(w[6], out float vertexLod) || !float.IsFinite(vertexLod) || vertexLod < 0 || vertexLod > 3))
                            return false;
                        if (FloatInterfaceComponents(_valueTypes[w[4]]) != (viewType == 1 ? 2u : 3u) ||
                            explicitLod && !ExplicitSampleOperands(w, viewType)) return false;
                        _samples.Add(sample);
                        return _samples.Count <= CombinedArrayCap;
                    default: return false;
                }
            }
            foreach (var operand in operands)
            {
                if (operand.Kind != 1 || operand.WordCount != 1) continue;
                uint id = w[operand.Offset];
                if (_variables[id] is { TypeId: not 0, Storage: UniformConstant } ||
                    _opaquePointers.ContainsKey(id) || OpaqueType(_valueTypes[id])) return false;
            }
            return true;
        }

        private static bool ShadowCoordinates(uint viewType, uint components) =>
            viewType == 1 ? components is 2 or 3 : viewType == 5 && components is 3 or 4;

        private bool ExplicitSampleOperands(ReadOnlySpan<uint> w, uint viewType)
        {
            // The official validator checks operand grammar. Accept only Lod
            // or Grad, never offsets, bias, sparse or other operand masks.
            // Runtime floating values are native GPU arithmetic, not guest
            // pointers or integer resource indices; all view levels are bound
            // and retained independently of the selected LOD.
            if (w.Length == 7 && w[5] == 2)
                return Float32(_valueTypes[w[6]]) &&
                    (!_floatConstants.TryGetValue(w[6], out float lod) || float.IsFinite(lod));
            return w.Length == 8 && w[5] == 4 &&
                FloatInterfaceComponents(_valueTypes[w[6]]) == (viewType == 3 ? 3u : 2u) &&
                FloatInterfaceComponents(_valueTypes[w[7]]) == (viewType == 3 ? 3u : 2u);
        }

        private bool BoundedIndex(uint id, uint length)
        {
            if (_constants.TryGetValue(id, out uint value)) return value < length;
            if (!_boundedIndices.TryGetValue(id, out value) || value >= length) return false;
            // An assumed InstanceIndex=0 bound is part of the pipeline
            // draw contract, not an unchecked shader assumption.
            if (_instanceIndexValues.Contains(id)) _requiresInstanceZero = true;
            return true;
        }

        private bool BoundedAggregateAccess(Op op, ReadOnlySpan<uint> w)
        {
            // This is a bound check on already validated/decoded type and ID
            // metadata, not a new SPIR-V grammar parser. Nonconstant
            // indices require either an earlier bounded draw builtin proof
            // or a reviewed storage array pointer whose invocation grid
            // will be checked at every direct compute dispatch.
            if (op is Op.AccessChain or Op.InBoundsAccessChain)
            {
                uint baseType = _valueTypes[w[3]];
                if (_types[baseType].Kind != Op.TypePointer) return false;
                uint pointee = _types[baseType].A;
                for (int i = 4; i < w.Length; i++)
                {
                    var t = _types[pointee];
                    switch (t.Kind)
                    {
                        case Op.TypeStruct:
                            if (!_constants.TryGetValue(w[i], out uint member) || member >= t.Members!.Length) return false;
                            pointee = t.Members[member]; break;
                        case Op.TypeArray:
                            if (DescriptorArray(t, out uint descriptors) || CombinedArray(t, out descriptors))
                            {
                                if (!_constants.TryGetValue(w[i], out uint element) || element >= descriptors) return false;
                            }
                            else
                            {
                                bool resourceIndex = i == w.Length - 1 &&
                                    _resourcePointers.TryGetValue(w[2], out var resource) && resource.Index != null;
                                bool sharedPointer = _sharedPointers.TryGetValue(w[2], out var shared) && i == w.Length - 1;
                                if (!(ArrayLength(t, out uint count) ||
                                      resourceIndex && ComputeArray(pointee, out count) ||
                                      sharedPointer && SharedArrayType(pointee, out count, out _)) ||
                                    !BoundedIndex(w[i], count) && !resourceIndex && !(sharedPointer && shared.Lane)) return false;
                            }
                            pointee = t.A; break;
                        case Op.TypeVector: case Op.TypeMatrix:
                            if (!BoundedIndex(w[i], t.B)) return false;
                            pointee = t.A; break;
                        default: return false;
                    }
                }
            }
            else if (op is Op.VectorExtractDynamic or Op.VectorInsertDynamic)
            {
                var t = _types[_valueTypes[w[3]]];
                if (t.Kind != Op.TypeVector || !BoundedIndex(w[op == Op.VectorExtractDynamic ? 4 : 5], t.B)) return false;
            }
            return true;
        }

        internal bool Visit(ushort opcode, uint typeId, uint resultId, ReadOnlySpan<uint> w, ReadOnlySpan<ParsedOperand> operands)
        {
            if (++_instructions > 4096 || (_insideFunction && (!PositionOnlyBlockAccess((Op)opcode, typeId, resultId, w, operands) ||
                !UserInterfaceAccess((Op)opcode, typeId, resultId, w, operands) || !InvocationAccess((Op)opcode, typeId, resultId, w, operands) || !WorkgroupAccess((Op)opcode, typeId, resultId, w, operands) || !UniformAccess((Op)opcode, typeId, resultId, w, operands) || !SampleAccess((Op)opcode, typeId, resultId, w, operands) || !BoundedAggregateAccess((Op)opcode, w)))) return false;
            if (resultId != 0 && typeId != 0) _valueTypes[resultId] = typeId;
            if ((Op)opcode == Op.Load && w.Length == 4 && Int32(typeId) &&
                _variables[w[3]].Storage == Input && _decorations.TryGetValue(w[3], out var builtin) && builtin.Kind == BuiltIn)
            {
                if (_model == Vertex && builtin.Value is VertexIndex or InstanceIndex)
                {
                    _boundedIndices[resultId] = builtin.Value == VertexIndex ? 2u : 0u;
                    if (builtin.Value == InstanceIndex) _instanceIndexValues.Add(resultId);
                }
                else if (deviceGroup && builtin.Value == DeviceIndex) _boundedIndices[resultId] = 0;
                else if (multiview && builtin.Value == ViewIndex && _model is Vertex or Fragment)
                    _boundedIndices[resultId] = DirectVulkanCapabilityPolicy.MultiviewMinimumViews - 1;
            }
            // This subset does not accept general loops, indirect calls,
            // specialization, addressing extensions, or resource-binding groups.
            // Validator verifies any remaining core instruction's legality.
            if (opcode is >= 333 and <= 366 && opcode != (ushort)Op.GroupNonUniformElect) return false;
            switch ((Op)opcode)
            {
                case Op.Capability:
                    if (w[1] == 40) { _inputAttachmentCapability = true; return true; }
                    if (shaderViewportIndexLayer && w[1] == ShaderViewportIndexLayerCapability) return true;
                    if (drawParameters && w[1] == DrawParametersCapability) return true;
                    if (storage16 && w[1] == StorageBuffer16BitCapability) return true;
                    if (subgroupBasic && w[1] == GroupNonUniformCapability) { _usesSubgroup = true; return true; }
                    if (multiview && w[1] == MultiViewCapability) { _usesMultiview = true; return true; }
                    return w[1] is ShaderCapability or MatrixCapability || deviceGroup && w[1] == DeviceGroupCapability;
                case Op.Extension: return shaderViewportIndexLayer && Literal(w[1..], "SPV_EXT_shader_viewport_index_layer\0"u8) || drawParameters && Literal(w[1..], "SPV_KHR_shader_draw_parameters\0"u8) || storage16 && Literal(w[1..], "SPV_KHR_16bit_storage\0"u8) || storageClass && Literal(w[1..], "SPV_KHR_storage_buffer_storage_class\0"u8) || multiview && Literal(w[1..], "SPV_KHR_multiview\0"u8) || deviceGroup && Literal(w[1..], "SPV_KHR_device_group\0"u8);
                case Op.ExtInstImport: return Literal(w[2..], "GLSL.std.450\0"u8);
                case Op.MemoryModel: return w[1] == 0 && w[2] == 1; // Logical / GLSL450
                case Op.EntryPoint:
                    if (_entry != null || w[1] is not (Vertex or Fragment or Compute)) return false;
                    var text = MemoryMarshal.AsBytes(w[3..]);
                    int length = text.IndexOf((byte)0);
                    if (length is < 1 or > 63) return false;
                    // This pipeline accepts ASCII entry names and stores the
                    // exact name, including terminator, for native stage creation.
                    foreach (byte c in text[..length]) if (c < 0x21 || c > 0x7e) return false;
                    _model = w[1]; _entryId = w[2]; _entry = text[..(length + 1)].ToArray();
                    _interface = w[(3 + (length + 4) / 4)..].ToArray();
                    // The entrypoint list includes user inputs, outputs and builtins.
                    // Keep this allocation/validation bound independent of the number of attributes.
                    uint interfaceCap = _model switch
                    {
                        Vertex => DirectVulkanPhysicalProfile.VertexAttributeCap + DirectVulkanPhysicalProfile.VaryingLocationCap + 8,
                        Fragment => DirectVulkanPhysicalProfile.VaryingLocationCap + DirectVulkanPhysicalProfile.ColorAttachmentCap + 4,
                        _ => 16
                    };
                    return _interface.Length <= interfaceCap;
                case Op.ExecutionMode:
                    if (_originUpperLeft || _hasLocalSize) return false;
                    if (w[2] == OriginUpperLeft) _originUpperLeft = true;
                    else if (w[2] == LocalSize && w.Length == 6)
                    {
                        _localSize = new(w[3], w[4], w[5]);
                        if (!_localSize.Reviewed) return false;
                        _hasLocalSize = true;
                    }
                    else return false;
                    _modeTarget = w[1]; return true;
                case Op.TypeBool: _types[resultId] = new Type(Op.TypeBool, 0, 0); return true;
                case Op.TypeInt:
                case Op.TypeFloat:
                    if (w[2] != 32 && !(storage16 && w[2] == 16)) return false;
                    _types[resultId] = new Type((Op)opcode, w[2], 0); return true;
                case Op.TypeVector:
                case Op.TypeMatrix:
                case Op.TypeArray:
                    _types[resultId] = new Type((Op)opcode, w[2], w[3]); return true;
                case Op.TypeStruct:
                    if (w.Length > 18) return false;
                    _types[resultId] = new Type(Op.TypeStruct, 0, 0, w[2..].ToArray()); return true;
                case Op.TypePointer:
                    if (!Storage(w[2]) || (w[2] == UniformConstant) != (OpaqueType(w[3]) || CombinedArray(_types[w[3]], out _))) return false;
                    _types[resultId] = new Type(Op.TypePointer, w[3], w[2]); return true;
                case Op.TypeImage:
                    if (_model == Fragment && w.Length == 9 && Float32(w[2]) && w[3] == 6 &&
                        w[4] == 0 && w[5] == 0 && w[6] == 0 && w[7] == 2 && w[8] == 0)
                    {
                        _types[resultId] = new Type(Op.TypeImage, w[2], 1);
                        _inputAttachmentTypes.Add(resultId);
                        return true;
                    }
                    // float, 2D, 2D array or non-array cube, non-depth, single sample,
                    // sampled (not storage), Unknown image format.
                    if (MultiCompute && w.Length == 9 && Float32(w[2]) && w[3] == 1 && w[4] == 0 &&
                        w[5] == 0 && w[6] == 0 && w[7] == 2 && w[8] == 4)
                    {
                        _types[resultId] = new Type(Op.TypeImage, w[2], 1);
                        _storageImageTypes.Add(resultId);
                        return true;
                    }
                    if (_model == Fragment && w.Length == 9 && Float32(w[2]) && w[3] == 1 &&
                        w[4] == 1 && w[5] <= 1 && w[6] == 0 && w[7] == 1 && w[8] == 0)
                    {
                        _types[resultId] = new Type(Op.TypeImage, w[2], w[5] == 0 ? 1u : 5u);
                        _shadowImageTypes.Add(resultId);
                        return true;
                    }
                    if (w.Length != 9 || !Float32(w[2]) || w[3] is not (1 or 3) || w[4] != 0 ||
                        w[5] > 1 || w[3] == 3 && w[5] != 0 || w[6] != 0 || w[7] != 1 || w[8] != 0) return false;
                    _types[resultId] = new Type(Op.TypeImage, w[2], w[3] == 3 ? 3u : w[5] == 0 ? 1u : 5u); return true;
                case Op.TypeSampler:
                    _types[resultId] = new Type(Op.TypeSampler, 0, 0); return true;
                case Op.TypeSampledImage:
                    if (_types[w[2]].Kind != Op.TypeImage) return false;
                    _types[resultId] = new Type(Op.TypeSampledImage, w[2], 0); return true;
                case Op.TypeRuntimeArray: case Op.TypeOpaque: case Op.TypeForwardPointer: return false;
                case Op.Constant:
                    if (w.Length == 4 && Int32(typeId)) _constants[resultId] = w[3];
                    if (w.Length == 4 && Float32(typeId)) _floatConstants[resultId] = BitConverter.UInt32BitsToSingle(w[3]);
                    return true;
                case Op.ConstantComposite:
                    if (Int2(typeId) && w.Length == 5 && _constants.TryGetValue(w[3], out uint zeroX) && zeroX == 0 &&
                        _constants.TryGetValue(w[4], out uint zeroY) && zeroY == 0) _zeroInt2.Add(resultId);
                    // In Vulkan 1.0 the WorkgroupSize builtin may override
                    // LocalSize. Both encodings must agree on the reviewed size,
                    // not just the execution mode.
                    if (_decorations.TryGetValue(resultId, out var workgroup) &&
                        workgroup.Kind == BuiltIn && workgroup.Value == WorkgroupSize)
                    {
                        var t = _types[typeId];
                        if (_model != Compute || _workgroupSizeId != 0 || w.Length != 6 ||
                            t.Kind != Op.TypeVector || t.B != 3 || !Int32(t.A) ||
                            !_hasLocalSize || !_constants.TryGetValue(w[3], out uint x) || x != _localSize.X ||
                            !_constants.TryGetValue(w[4], out uint y) || y != _localSize.Y ||
                            !_constants.TryGetValue(w[5], out uint z) || z != _localSize.Z) return false;
                        _workgroupSizeId = resultId;
                    }
                    return true;
                case Op.ConstantNull:
                    if (Int2(typeId)) _zeroInt2.Add(resultId);
                    if (Int32(typeId)) _constants[resultId] = 0;
                    if (Float32(typeId)) _floatConstants[resultId] = 0;
                    return true;
                case Op.Function: _functionCount++; _insideFunction = true; return true;
                case Op.Label:
                    _labelCount++;
                    return !MultiCompute || _computeFlow.Label(resultId, _indexLocals, _coordLocals);
                case Op.SelectionMerge:
                    return !MultiCompute || w.Length == 3 && _computeFlow.SelectionMerge(w[1], w[2]);
                case Op.Branch:
                    return !MultiCompute || w.Length == 2 && _computeFlow.Branch(w[1], _indexLocals, _coordLocals);
                case Op.BranchConditional:
                    return !MultiCompute || w.Length is 4 or 6 && _computeFlow.Conditional(w[2], w[3], _indexLocals, _coordLocals, w[1]);
                case Op.Switch:
                    return !MultiCompute;
                case Op.Return: return !MultiCompute || _computeFlow.Return();
                case Op.Unreachable: return !MultiCompute;
                case Op.FunctionEnd: _insideFunction = false; return true;
                case Op.Variable:
                    if (!Storage(w[3])) return false;
                    if (w[3] == Workgroup)
                    {
                        if (w.Length != 4 || _insideFunction || !SharedArrayType(_types[typeId].A, out uint count, out _) ||
                            count * 4 > DirectVulkanWorkgroupArrayState.ByteCap(_localSize) - _sharedBytes) return false;
                        _sharedBytes += count * 4;
                        _sharedArrays.Add(resultId, new());
                    }
                    _variables[resultId] = new Variable(typeId, w[3]); return true;
                case Op.Decorate:
                    switch (w[2])
                    {
                        case BuiltIn: case Location:
                            return _decorations.TryAdd(w[1], new Decoration(w[2], w[3]));
                        case 2: _blocks.Add(w[1]); return true; // Block
                        case 3: _bufferBlocks.Add(w[1]); return true; // Vulkan 1.0 BufferBlock
                        case 6: return _arrayStrides.TryAdd(w[1], w[3]); // ArrayStride
                        case 33: return _bindings.TryAdd(w[1], w[3]); // Binding
                        case 24: return MultiCompute && _nonWritableImages.Add(w[1]);
                        case 25: return MultiCompute && _nonReadableImages.Add(w[1]);
                        case 34: return _descriptorSets.TryAdd(w[1], w[3]); // DescriptorSet
                        case 43: return w.Length == 4 && w[3] < DirectVulkanPhysicalProfile.InputAttachmentCap && _inputAttachmentIndices.TryAdd(w[1], w[3]);
                        case 13: return _interpolation.TryAdd(w[1], Interpolation.NoPerspective);
                        case 14: return _interpolation.TryAdd(w[1], Interpolation.Flat);
                        case 0: case 18: case 42: return true; // precision/invariant/no contraction
                        default: return false;
                    }
                case Op.MemberDecorate:
                    switch (w[3])
                    {
                        case BuiltIn: return _memberBuiltIns.TryAdd((w[1], w[2]), w[4]);
                        case 35: return _offsets.TryAdd((w[1], w[2]), w[4]); // Offset
                        case 5: return _columnMajor.Add((w[1], w[2])); // ColMajor
                        case 7: return _matrixStrides.TryAdd((w[1], w[2]), w[4]); // MatrixStride
                        case 24: return _nonWritableMembers.Add((w[1], w[2])); // NonWritable
                        case 0: case 18: return true;
                        default: return false;
                    }
                case Op.GroupNonUniformElect:
                    return subgroupBasic && !MultiCompute && _model == Compute && w.Length == 4 &&
                        _constants.TryGetValue(w[3], out uint scope) && scope == 3;
                case Op.DecorationGroup: case Op.GroupDecorate: case Op.GroupMemberDecorate:
                case Op.SpecConstantTrue: case Op.SpecConstantFalse: case Op.SpecConstant: case Op.SpecConstantComposite: case Op.SpecConstantOp:
                    return false;
                case Op.ControlBarrier:
                    if (MultiCompute) return WorkgroupBarrier(w);
                    // Core1.1 compute-only, one invocation. The standard
                    // subgroupBarrier() encoding uses constant subgroup scopes
                    // and AcquireRelease with all GLSL subgroup memory classes.
                    return subgroupBasic && !MultiCompute && _model == Compute && w.Length == 4 &&
                        _constants.TryGetValue(w[1], out uint execScope) && execScope == 3 &&
                        _constants.TryGetValue(w[2], out uint memoryScope) && memoryScope == 3 &&
                        _constants.TryGetValue(w[3], out uint semantics) && semantics == 0xd48;
                case Op.MemoryBarrier:
                    // Only the buffer or complete subgroup memory barrier
                    // encodings. No workgroup/device-wide or unbounded waits.
                    return subgroupBasic && !MultiCompute && _model == Compute && w.Length == 3 &&
                        _constants.TryGetValue(w[1], out uint barrierScope) && barrierScope == 3 &&
                        _constants.TryGetValue(w[2], out uint memorySemantics) && memorySemantics is 0x48 or 0xd48;
                case Op.LoopMerge:
                    return MultiCompute && w.Length == 4 && _computeFlow.LoopMerge(w[1], w[2], w[3]);
                case Op.FunctionCall:
                case Op.PtrAccessChain: case Op.InBoundsPtrAccessChain:
                    return false;
                default: return true;
            }
        }

        private bool Scalar(uint id) => _types[id].Kind is Op.TypeBool or Op.TypeInt or Op.TypeFloat;
        private bool Float32(uint id) => _types[id].Kind == Op.TypeFloat && _types[id].A == 32;
        private uint FloatVertexComponents(uint id) => Float32(id) ? 1u : _types[id].Kind == Op.TypeVector &&
            _types[id].B is >= 2 and <= 4 && Float32(_types[id].A) ? _types[id].B : 0;
        private uint FloatInterfaceComponents(uint id) => Float32(id) ? 1u : FloatVertexComponents(id);
        private bool Float2(uint id) => _types[id].Kind == Op.TypeVector && _types[id].B == 2 && Float32(_types[id].A);
        private bool Vector4_32(uint id) => _types[id].Kind == Op.TypeVector && _types[id].B == 4 &&
            (Float32(_types[id].A) || Int32(_types[id].A));
        private bool Float4(uint id) => _types[id].Kind == Op.TypeVector && _types[id].B == 4 && Float32(_types[id].A);
        private bool Mat4(uint id) => _types[id].Kind == Op.TypeMatrix && _types[id].B == 4 && Float4(_types[id].A);
        private bool Int2(uint id) => _types[id].Kind == Op.TypeVector && _types[id].B == 2 && Int32(_types[id].A);
        private bool Int32(uint id) => _types[id].Kind == Op.TypeInt && _types[id].A == 32;
        private bool Scalar16(uint id) => _types[id].Kind is Op.TypeInt or Op.TypeFloat && _types[id].A == 16;

        // Only flat, statically addressed members. Official SPIRV-Tools
        // validates layout and capability restrictions, including no 16-bit
        // arithmetic with only StorageBuffer16BitAccess enabled.
        private uint MemberBytes(uint block, uint member, uint id, bool writable, bool push)
        {
            // Read-only vertex mat4, explicit static column-major 16-byte
            // strides. The resource pointer may load only the entire member.
            var key = (block, member);
            if (_columnMajor.Contains(key) || _matrixStrides.ContainsKey(key))
                return !writable && _model == Vertex && Mat4(id) &&
                    _columnMajor.Contains(key) && _matrixStrides.GetValueOrDefault(key) == 16 ? 64u : 0u;
            if (writable && ComputeArray(id, out uint count)) return count * 4;
            if (writable || push ? Vector4_32(id) : Float4(id)) return 16;
            var t = _types[id];
            if (relaxedLayout)
            {
                bool typed = writable || push;
                bool Valid32(uint scalar) => Float32(scalar) || typed && Int32(scalar);
                if (Valid32(id)) return 4;
                if (t.Kind == Op.TypeVector && t.B is >= 2 and <= 4 && Valid32(t.A)) return t.B * 4;
            }
            if (!writable || !storage16) return 0;
            if (Scalar16(id)) return 2;
            return t.Kind == Op.TypeVector && t.B is >= 2 and <= 4 && Scalar16(t.A) ? t.B * 2 : 0;
        }
        private bool MemberOffset(uint memberType, uint offset, uint length, uint limit)
        {
            if (length == 0 || length > limit || offset > limit - length) return false;
            var type = _types[memberType];
            bool narrow = Scalar16(memberType) || type.Kind == Op.TypeVector && Scalar16(type.A);
            uint alignment = Mat4(memberType) ? 16u : narrow ? 2u : relaxedLayout || ComputeArray(memberType, out _) ? 4u : 16u;
            // Full block layout rules (including vector straddling) were
            // checked by the official validator before this byte reflection.
            return (offset & (alignment - 1)) == 0;
        }

        private bool DescriptorArray(Type t, out uint count)
        {
            count = 0;
            return t.Kind == Op.TypeArray && _types[t.A].Kind == Op.TypeStruct &&
                (_blocks.Contains(t.A) || _bufferBlocks.Contains(t.A)) &&
                _constants.TryGetValue(t.B, out count) && count > 0 && count <= DirectVulkanPhysicalProfile.DescriptorSlotsCap;
        }
        private bool ComputeArray(uint id, out uint count)
        {
            count = 0;
            var t = _types[id];
            return MultiCompute && t.Kind == Op.TypeArray && (Int32(t.A) || Float32(t.A)) &&
                _arrayStrides.GetValueOrDefault(id) == 4 && _constants.TryGetValue(t.B, out count) &&
                count > 0 && count <= _localSize.DispatchCap;
        }
        private bool ArrayLength(Type t, out uint count) => _constants.TryGetValue(t.B, out count) && count is > 0 and <= 64;
        // Bound aggregate storage without implementing arbitrary recursive type
        // analysis: simple vectors/matrices, one-dimensional arrays of scalars
        // or vectors, and flat structures of those. SPIRV-Tools checks type legality.
        private int SimpleBytes(uint id)
        {
            var t = _types[id];
            if (Scalar(id)) return Scalar16(id) ? 2 : 4;
            if (t.Kind == Op.TypeVector && Scalar(t.A) && t.B is >= 2 and <= 4) return (int)t.B * SimpleBytes(t.A);
            if (t.Kind == Op.TypeMatrix && _types[t.A].Kind == Op.TypeVector && t.B is >= 2 and <= 4)
            {
                int column = SimpleBytes(t.A);
                return column > 0 ? column * (int)t.B : 0;
            }
            if (t.Kind == Op.TypeArray && (Scalar(t.A) || _types[t.A].Kind == Op.TypeVector) &&
                (ArrayLength(t, out uint count) || ComputeArray(id, out count) || SharedArrayType(id, out count, out _)))
            {
                int element = SimpleBytes(t.A);
                return element > 0 ? element * (int)count : 0;
            }
            return 0;
        }
        private int StorageBytes(uint id)
        {
            var t = _types[id];
            if (DescriptorArray(t, out _)) return StorageBytes(t.A);
            if (t.Kind != Op.TypeStruct) return SimpleBytes(id);
            int size = 0;
            foreach (uint member in t.Members!)
            {
                int n = SimpleBytes(member);
                if (n == 0) return 0;
                size += n;
            }
            return size;
        }

        private bool VertexOutput(uint id, uint pointee, ref int positions)
        {
            if (_decorations.TryGetValue(id, out var d))
            {
                if (shaderViewportIndexLayer && d.Kind == BuiltIn && d.Value is Layer or ViewportIndex)
                {
                    if (!Int32(pointee) || !_layerOutputStores.TryGetValue(id, out uint value) ||
                        _functionCount != 1 || _labelCount != 1) return false;
                    if (d.Value == Layer)
                    {
                        if (_layerIndex != null) return false;
                        _layerIndex = value;
                    }
                    else
                    {
                        if (_writesViewportIndex) return false;
                        _writesViewportIndex = true;
                    }
                    return true;
                }
                if (d.Kind == BuiltIn && d.Value == PointSize) return _pointSizeOne && Float32(pointee);
                if (d.Kind != BuiltIn || d.Value != Position || !Float4(pointee)) return false;
                positions++; return true;
            }
            var type = _types[pointee];
            if (type.Kind != Op.TypeStruct || !_blocks.Contains(pointee)) return false;
            // Normal GLSL gl_PerVertex declares the core position and optional
            // unused PointSize/ClipDistance/CullDistance members. Actual use
            // of clip/cull requires capabilities rejected above.
            for (int member = 0; member < type.Members!.Length; member++)
            {
                if (!_memberBuiltIns.TryGetValue((pointee, (uint)member), out uint builtin)) return false;
                switch (builtin)
                {
                    case Position: if (!Float4(type.Members[member])) return false; positions++; break;
                    case PointSize: if (!Float32(type.Members[member])) return false; break;
                    case ClipDistance: case CullDistance:
                        var array = _types[type.Members[member]];
                        if (array.Kind != Op.TypeArray || !Float32(array.A) || !ArrayLength(array, out uint length) || length > 8) return false;
                        break;
                    default: return false;
                }
            }
            return true;
        }

        private bool ProveConstantLoop()
        {
            if (!_computeFlow.TryLoopShape(out var loop) ||
                !_loopOps.TryGetValue(loop.ConditionValue, out var test) || test.Block != loop.Condition ||
                test.Opcode is not (Op.ULessThan or Op.SLessThan) ||
                !_loopLoads.TryGetValue(test.Left, out var load) || load.Block != loop.Condition ||
                !_constants.TryGetValue(test.Right, out uint bound) || bound is 0 or > 16)
                return false;
            var stores = _loopStores.Where(store => store.Local == load.Local).ToArray();
            if (stores.Length != 2) return false;
            var initial = stores.FirstOrDefault(store => store.Block == loop.Preheader);
            var step = stores.FirstOrDefault(store => store.Block == loop.Continue);
            if (initial.Local == 0 || step.Local == 0 ||
                !_constants.TryGetValue(initial.Value, out uint zero) || zero != 0 ||
                !_loopOps.TryGetValue(step.Value, out var increment) || increment.Block != loop.Continue ||
                increment.Opcode != Op.IAdd) return false;
            bool CounterLoad(uint id) => _loopLoads.TryGetValue(id, out var source) &&
                source.Local == load.Local && source.Block == loop.Continue;
            bool One(uint id) => _constants.TryGetValue(id, out uint one) && one == 1;
            return CounterLoad(increment.Left) && One(increment.Right) || CounterLoad(increment.Right) && One(increment.Left);
        }

        internal Shader? Finish()
        {
            if (_entry == null || _interface == null || _model == None ||
                (_model == Fragment ? !_originUpperLeft || _modeTarget != _entryId :
                 _model == Compute ? !_hasLocalSize || _modeTarget != _entryId : _originUpperLeft || _hasLocalSize)) return null;
            if (MultiCompute && (_functionCount != 1 || !_computeFlow.Complete || _usesSubgroup || _usesMultiview ||
                _computeFlow.HasLoop && !ProveConstantLoop())) return null;
            // Image definition and shared memory phase proof still require
            // every operation to execute in one straight-line block. A
            // conditional buffer store preserves its prior bytes instead.
            if (MultiCompute && _labelCount != 1 && (_sharedArrays.Count != 0 || _storageImageAccesses.Count != 0)) return null;
            if (_sharedArrays.Count != 0 && (_sharedBarriers == 0 || _sharedArrays.Values.Any(state => !state.Used))) return null;
            foreach (uint array in _arrayStrides.Keys)
                if (!ComputeArray(array, out _)) return null;
            var computeArrays = new List<DirectVulkanComputeArrayAccess>();
            foreach (var decoration in _decorations)
                if (decoration.Value.Kind == BuiltIn && decoration.Value.Value == WorkgroupSize &&
                    decoration.Key != _workgroupSizeId) return null;
            foreach (var pair in _interpolation)
            {
                uint id = pair.Key;
                var variable = _variables[id];
                if (variable.TypeId == 0 || !_decorations.TryGetValue(id, out var target)) return null;
                if (target.Kind == Location && (_model == Vertex && variable.Storage == Output ||
                    _model == Fragment && variable.Storage == Input)) continue;
                // The earlier integer builtin decoration domains are not
                // user-defined varying inputs. No other builtin is enabled.
                if (pair.Value == Interpolation.Flat && target.Kind == BuiltIn &&
                    (multiview && target.Value == ViewIndex || deviceGroup && target.Value == DeviceIndex)) continue;
                return null;
            }
            // A matrix layout decoration is only accepted for an actual
            // Block struct's reviewed mat4 member; no row-major, larger
            // stride, nested matrices, or unrelated decorated pointers.
            if (_columnMajor.Count != _matrixStrides.Count) return null;
            foreach (var key in _columnMajor)
                if (_model != Vertex || !_blocks.Contains(key.Type) ||
                    _types[key.Type].Kind != Op.TypeStruct ||
                    key.Member >= _types[key.Type].Members!.Length ||
                    !Mat4(_types[key.Type].Members![key.Member]) ||
                    _matrixStrides.GetValueOrDefault(key) != 16) return null;

            // Bound even unused aggregate types; no arbitrarily-sized private or
            // local arrays can reach the driver compiler. Total declared storage
            // is a conservative scalar-byte estimate, not a GPU allocation ABI.
            for (uint id = 1; id < _types.Length; id++)
            {
                var t = _types[id];
                if (t.Kind is Op.TypeArray or Op.TypeStruct && StorageBytes(id) == 0 && !CombinedArray(t, out _)) return null;
            }
            int storage = 0, positions = 0, vertexBuiltins = 0;
            var inputs = new List<InterfaceVariable>();
            var outputs = new List<InterfaceVariable>();
            uint fragmentOutputs = 0;
            var uniforms = new List<UniformRequirement>();
            var storages = new List<StorageRequirement>();
            var storageImages = new List<StorageImageRequirement>();
            var inputAttachments = new List<InputAttachmentRequirement>();
            var opaqueAddresses = new Dictionary<uint, (DescriptorAddress Address, uint Count, uint ValueType)>();
            var resources = new HashSet<DescriptorAddress>();
            var declaredBindings = new HashSet<(uint Set, uint Binding)>();
            const int storageCap = 56, opaqueCap = 96; // at most 48 image + sampler pairs
            const int bindingCap = (int)DirectVulkanPhysicalProfile.UniformDescriptorCap + storageCap + opaqueCap;
            int storageResources = 0; uint opaqueResources = 0;
            bool storageWrites = false;
            uint pushBytes = 0, pushMask = 0;
            for (uint id = 1; id < _variables.Length; id++)
            {
                var variable = _variables[id];
                if (variable.TypeId == 0) continue;
                var pointer = _types[variable.TypeId];
                if (pointer.Kind != Op.TypePointer || pointer.B != variable.Storage) return null;
                if (variable.Storage == UniformConstant)
                {
                    uint opaqueType = pointer.A, opaqueCount = 1;
                    if (CombinedArray(_types[opaqueType], out uint arrayCount))
                    {
                        opaqueCount = arrayCount;
                        opaqueType = _types[opaqueType].A;
                    }
                    bool storageImage = _storageImageTypes.Contains(opaqueType);
                    if ((_model is not (Vertex or Fragment or Compute) ||
                        storageImage && (!MultiCompute || opaqueCount != 1) ||
                        _model == Compute && (opaqueCount != 1 || _inputAttachmentTypes.Contains(opaqueType))) || !OpaqueType(opaqueType) ||
                        !_descriptorSets.TryGetValue(id, out uint sampleSet) || sampleSet >= DirectVulkanPhysicalProfile.DescriptorSetsCap ||
                        !_bindings.TryGetValue(id, out uint sampleBinding) || sampleBinding >= 32 ||
                        declaredBindings.Count >= bindingCap || !declaredBindings.Add((sampleSet, sampleBinding))) return null;
                    var address = new DescriptorAddress(sampleSet, sampleBinding, 0);
                    if (!resources.Add(address)) return null;
                    if (storageImage ? ++storageResources > storageCap : (opaqueResources += opaqueCount) > opaqueCap) return null;
                    if (_inputAttachmentTypes.Contains(opaqueType))
                    {
                        if (_model != Fragment || opaqueCount != 1 || inputAttachments.Count >= DirectVulkanPhysicalProfile.InputAttachmentCap ||
                            !_inputAttachmentIndices.TryGetValue(id, out uint index) ||
                            inputAttachments.Any(prior => prior.Index == index) ||
                            !_inputAttachmentReads.Contains(id)) return null;
                        inputAttachments.Add(new(address, index));
                    }
                    else if (storageImage)
                    {
                        if (!_storageImageAccesses.TryGetValue(id, out var access) ||
                            _nonWritableImages.Contains(id) == _nonReadableImages.Contains(id)) return null;
                        storageImages.Add(new(address, access.Global, access.Read, access.Write));
                        storageWrites |= access.Write;
                    }
                    else opaqueAddresses.Add(id, (address, opaqueCount, opaqueType));
                    continue;
                }
                if (DescriptorArray(_types[pointer.A], out _) && variable.Storage is not (Uniform or StorageBuffer)) return null;
                int bytes = StorageBytes(pointer.A);
                if (bytes == 0 || (storage += bytes) > 16 * 1024) return null;
                if (variable.Storage == Workgroup)
                {
                    if (!_sharedArrays.ContainsKey(id) || !SharedArrayType(pointer.A, out _, out _)) return null;
                    continue;
                }
                if (variable.Storage == PushConstant)
                {
                    var block = _types[pointer.A];
                    if (_model is not (Vertex or Compute or Fragment) || pushBytes != 0 || block.Kind != Op.TypeStruct ||
                        !_blocks.Contains(pointer.A) || block.Members!.Length is < 1 or > 8) return null;
                    for (uint member = 0; member < block.Members.Length; member++)
                    {
                        uint length = MemberBytes(pointer.A, member, block.Members[member], false, true);
                        if (!_offsets.TryGetValue((pointer.A, member), out uint offset) ||
                            !MemberOffset(block.Members[member], offset, length, 128)) return null;
                        pushBytes = Math.Max(pushBytes, offset + length);
                        if (_resourceAccesses.GetValueOrDefault((id, 0u, member)) != 0)
                        {
                            if (!DirectVulkanPushCoverage.TryWords(offset, length, 128, out uint words)) return null;
                            pushMask |= words;
                        }
                    }
                    if (pushMask == 0) return null;
                    continue;
                }
                if (variable.Storage is Uniform or StorageBuffer)
                {
                    uint blockId = pointer.A, declaredCount = 1;
                    if (_types[blockId].Kind == Op.TypeArray)
                    {
                        if (!DescriptorArray(_types[blockId], out declaredCount)) return null;
                        blockId = _types[blockId].A;
                    }
                    var block = _types[blockId];
                    bool writable = variable.Storage == StorageBuffer || _bufferBlocks.Contains(blockId);
                    if (variable.Storage == StorageBuffer && (!storageClass || !_blocks.Contains(blockId))) return null;
                    if (_model is not (Vertex or Fragment or Compute) || !writable && !_blocks.Contains(blockId))
                        return null;
                    if (block.Kind != Op.TypeStruct || block.Members!.Length is < 1 or > 4 ||
                        !_descriptorSets.TryGetValue(id, out uint set) || set >= DirectVulkanPhysicalProfile.DescriptorSetsCap ||
                        !_bindings.TryGetValue(id, out uint binding) || binding >= 32 || declaredBindings.Count >= bindingCap || !declaredBindings.Add((set, binding))) return null;
                    uint required = 0;
                    uint blockLimit = writable && _localSize.Wide && block.Members.Any(member => ComputeArray(member, out uint elements) && elements > 64)
                        ? 1024u : 256u;
                    bool robustEligible = true;
                    var lengths = new uint[block.Members.Length];
                    var offsets = new uint[block.Members.Length];
                    for (uint member = 0; member < block.Members.Length; member++)
                    {
                        if (writable && _model != Compute &&
                            (!_nonWritableMembers.Contains((blockId, member)) || !Vector4_32(block.Members[member]))) return null;
                        uint length = MemberBytes(blockId, member, block.Members[member], writable, false);
                        if (!_offsets.TryGetValue((blockId, member), out uint offset) ||
                            !MemberOffset(block.Members[member], offset, length, blockLimit)) return null;
                        lengths[member] = length; offsets[member] = offset;
                        robustEligible &= length == 16 && (offset & 15) == 0 && !ComputeArray(block.Members[member], out _);
                        required = Math.Max(required, offset + length);
                    }
                    // A statically indexed descriptor array can be large,
                    // but the number of accessed elements remains bounded.
                    bool used = false;
                    for (uint element = 0; element < declaredCount; element++)
                    {
                        List<StorageAccess>? accesses = null;
                        bool writes = false;
                        for (uint member = 0; member < block.Members.Length; member++)
                        {
                            var key = (id, element, member);
                            uint access = _resourceAccesses.GetValueOrDefault(key);
                            if (access == 0) continue;
                            if (_arrayIndices.TryGetValue(key, out var arrayIndex))
                            {
                                if (!ComputeArray(block.Members[member], out uint count)) return null;
                                computeArrays.Add(new(arrayIndex, count));
                            }
                            (accesses ??= new List<StorageAccess>(4)).Add(new StorageAccess(offsets[member], lengths[member], (access & 1) != 0, (access & 2) != 0));
                            writes |= (access & 2) != 0;
                        }
                        if (accesses == null) continue;
                        used = true;
                        var address = new DescriptorAddress(set, binding, element);
                        if (!resources.Add(address) ||
                            (writable ? ++storageResources > storageCap : uniforms.Count >= DirectVulkanPhysicalProfile.UniformDescriptorCap)) return null;
                        if (writable)
                        {
                            if (_model != Compute && writes) return null;
                            storageWrites |= writes;
                            storages.Add(new StorageRequirement(address, declaredCount, required, accesses.ToArray(),
                                robustEligible, _model == Vertex ? 1u : _model == Fragment ? 16u : 32u));
                        }
                        else uniforms.Add(new UniformRequirement(address, declaredCount, required, robustEligible, _model == Vertex ? 1u : _model == Fragment ? 16u : 32u));
                    }
                    if (!used) return null;
                    continue;
                }
                if (variable.Storage is not (Input or Output)) continue;
                if (!_interface.Contains(id)) return null;
                if (variable.Storage == Input && deviceGroup &&
                    _decorations.TryGetValue(id, out var groupBuiltin) && groupBuiltin.Kind == BuiltIn)
                {
                    if (groupBuiltin.Value == DeviceIndex && Int32(pointer.A)) continue;
                    if (_model == Compute && groupBuiltin.Value == WorkgroupId &&
                        _types[pointer.A].Kind == Op.TypeVector && _types[pointer.A].B == 3 &&
                        Int32(_types[pointer.A].A)) continue;
                }
                if (_model == Compute && subgroupBasic && variable.Storage == Input &&
                    _decorations.TryGetValue(id, out var subgroupBuiltin) && subgroupBuiltin.Kind == BuiltIn &&
                    subgroupBuiltin.Value is SubgroupSize or NumSubgroups or SubgroupId or SubgroupLocalInvocationId &&
                    Int32(pointer.A)) continue;
                if (MultiCompute && variable.Storage == Input && _decorations.TryGetValue(id, out var invocation) &&
                    invocation.Kind == BuiltIn && invocation.Value is GlobalInvocationId or LocalInvocationId &&
                    _types[pointer.A].Kind == Op.TypeVector && _types[pointer.A].B == 3 && Int32(_types[pointer.A].A)) continue;
                if (_model == Compute) return null;
                if (_model == Vertex && variable.Storage == Output)
                {
                    if (_decorations.TryGetValue(id, out var location) && location.Kind == Location)
                    {
                        uint components = FloatInterfaceComponents(pointer.A);
                        if (location.Value >= DirectVulkanPhysicalProfile.VaryingLocationCap || components == 0 ||
                            outputs.Any(output => output.Location == location.Value) ||
                            _varyingWrites.GetValueOrDefault(id) != (1u << (int)components) - 1) return null;
                        outputs.Add(new(location.Value, components, _interpolation.GetValueOrDefault(id)));
                    }
                    else if (!VertexOutput(id, pointer.A, ref positions)) return null;
                    continue;
                }
                if (!_decorations.TryGetValue(id, out var decoration)) return null;
                if (_model == Vertex)
                {
                    if (decoration.Kind == Location && decoration.Value < DirectVulkanPhysicalProfile.VertexAttributeCap &&
                        FloatVertexComponents(pointer.A) != 0 &&
                        !inputs.Any(input => input.Location == decoration.Value))
                        inputs.Add(new(decoration.Value, FloatVertexComponents(pointer.A)));
                    else if (decoration.Kind == BuiltIn && decoration.Value == VertexIndex && Int32(pointer.A)) vertexBuiltins++;
                    else if (decoration.Kind == BuiltIn && decoration.Value == InstanceIndex && Int32(pointer.A)) { }
                    else if (drawParameters && decoration.Kind == BuiltIn &&
                        decoration.Value is BaseVertex or BaseInstance or DrawIndex && Int32(pointer.A)) { }
                    else if (multiview && decoration.Kind == BuiltIn && decoration.Value == ViewIndex && Int32(pointer.A)) _usesMultiview = true;
                    else return null;
                }
                else if (variable.Storage == Input)
                {
                    if (decoration.Kind == Location)
                    {
                        uint components = FloatInterfaceComponents(pointer.A);
                        if (decoration.Value >= DirectVulkanPhysicalProfile.VaryingLocationCap || components == 0 ||
                            inputs.Any(input => input.Location == decoration.Value)) return null;
                        inputs.Add(new(decoration.Value, components, _interpolation.GetValueOrDefault(id)));
                        continue;
                    }
                    if (decoration.Kind != BuiltIn || !(decoration.Value == FragCoord && Float4(pointer.A) ||
                        decoration.Value == FrontFacing && _types[pointer.A].Kind == Op.TypeBool ||
                        multiview && decoration.Value == ViewIndex && Int32(pointer.A))) return null;
                    if (decoration.Value == ViewIndex) _usesMultiview = true;
                }
                else
                {
                    if (decoration.Kind != Location || decoration.Value >= DirectVulkanPhysicalProfile.ColorAttachmentCap ||
                        !Float4(pointer.A) || (fragmentOutputs & (1u << (int)decoration.Value)) != 0) return null;
                    fragmentOutputs |= 1u << (int)decoration.Value;
                }
            }
            var samples = new List<SampleRequirement>();
            var usedOpaque = new HashSet<uint>();
            foreach (var sample in _samples)
            {
                if (!opaqueAddresses.TryGetValue(sample.Image, out var image) || sample.Element >= image.Count) return null;
                usedOpaque.Add(sample.Image);
                DescriptorAddress? sampler = null;
                if (sample.Sampler != 0)
                {
                    if (!opaqueAddresses.TryGetValue(sample.Sampler, out var address)) return null;
                    usedOpaque.Add(sample.Sampler); sampler = address.Address;
                }
                uint imageType = image.ValueType;
                if (_types[imageType].Kind == Op.TypeSampledImage) imageType = _types[imageType].A;
                samples.Add(new SampleRequirement(image.Address with { Element = sample.Element }, sampler, _types[imageType].B, _model == Vertex ? 1u : _model == Fragment ? 16u : 32u, image.Count, _shadowImageTypes.Contains(imageType)));
            }
            if (_inputAttachmentCapability != (inputAttachments.Count != 0) ||
                inputAttachments.Count != _inputAttachmentIndices.Count || inputAttachments.Count != _inputAttachmentReads.Count ||
                usedOpaque.Count != opaqueAddresses.Count || storageImages.Count != _storageImageAccesses.Count ||
                _nonWritableImages.Count + _nonReadableImages.Count != storageImages.Count) return null;
            // Bounded plain float user inputs and reviewed varying modes, no
            // fragment depth/sample output. The attribute profile
            // excludes VertexIndex (the separate procedural profile has a fixed
            // three-vertex proof). InstanceIndex is a value; aggregate accesses
            // using its old zero bound still require firstInstance=0,count=1.
            if (_pointSizeOne && (_functionCount != 1 || _labelCount != 1)) return null;
            if (inputs.Count != 0 && vertexBuiltins != 0 || _usesMultiview && _model == Compute || _usesSubgroup && _model != Compute) return null;
            DirectVulkanComputeDomain? computeDomain = _model == Compute ? new(_localSize, computeArrays.ToArray(), storageImages.Count != 0) : null;
            if (computeDomain is { Multi: true } && !computeDomain.Allows(1, 1, 1)) return null;
            return _model == Vertex && positions == 1 || _model == Fragment && fragmentOutputs != 0 && (fragmentOutputs & (fragmentOutputs + 1)) == 0 ||
                _model == Compute && storageWrites
                ? new Shader(_model == Vertex ? 1u : _model == Fragment ? 16u : 32u, _entry, uniforms.ToArray(), samples.ToArray(), inputs.ToArray(), outputs.ToArray(), storages.ToArray(), pushBytes, _usesMultiview, _requiresInstanceZero, fragmentOutputs, _layerIndex, _writesViewportIndex, _pointSizeOne, pushMask, computeDomain, storageImages.ToArray(), _sharedBytes, inputAttachments.ToArray()) : null;
        }
    }
}
#endif
