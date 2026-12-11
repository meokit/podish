#if PODISH_NATIVE_VULKAN
using System.Buffers;
using System.Runtime.InteropServices;
using System.Text;
using Fiberish.Core;
using G = Podish.Core.Graphics.PassthroughVulkanGenerated;

namespace Podish.Core.Graphics;

internal sealed unsafe partial class DirectVulkanDevice
{
    // The descriptor type belongs only to the current write's image-info
    // array. Other structures and completed writes must not inherit it.
    internal struct DescriptorFieldSelection
    {
        private uint? _imageType;

        internal bool IsActive(string command, string layout, string field, uint descriptorType = 0)
        {
            if (layout == "VkWriteDescriptorSet")
            {
                _imageType = null;
                if (field == "dstSet" && (command is "vkCmdPushDescriptorSet" or "vkCmdPushDescriptorSet2"))
                    return false; // The native command ignores dstSet.
                if (field == "pImageInfo")
                {
                    if (descriptorType is not (0 or 1 or 2 or 3 or 10)) return false;
                    _imageType = descriptorType;
                }
                else if (field == "pBufferInfo") return descriptorType is 6 or 7 or 8 or 9;
                else if (field == "pTexelBufferView") return descriptorType is 4 or 5;
            }
            else if (layout == "VkDescriptorImageInfo")
            {
                if (_imageType is uint type)
                {
                    if (field == "sampler") return type is 0 or 1;
                    if (field == "imageView") return type != 0;
                }
            }
            else _imageType = null;
            return true;
        }

        internal void EndAggregate(string layout)
        {
            if (layout == "VkWriteDescriptorSet") _imageType = null;
        }
    }

    // A synchronous native call owns its scratch graph. Stack pages cover
    // common commands; pooled pinned slabs cover variable arrays. All guest
    // pointer translation happens before entering the driver.
    private sealed class BumpArena(byte* stack, int length) : IDisposable
    {
        private nint _current = (nint)stack;
        private int _remaining = length;
        private long _allocated;
        private readonly List<(byte[] Array, GCHandle Pin)> _slabs = [];
        internal nint Allocate(int bytes, int alignment)
        {
            if (bytes < 0 || alignment <= 0 || (alignment & (alignment - 1)) != 0) throw new ArgumentException();
            // An ABI scratch bound, not a Vulkan resource or command budget.
            _allocated = checked(_allocated + bytes + alignment);
            if (_allocated > 256L * 1024 * 1024) throw new OutOfMemoryException();
            bytes = Math.Max(bytes, 1);
            nint aligned = (_current + alignment - 1) & ~(nint)(alignment - 1);
            int padding = (int)(aligned - _current);
            if (padding > _remaining || bytes > _remaining - padding)
            {
                byte[] slab = ArrayPool<byte>.Shared.Rent(Math.Max(16384, checked(bytes + alignment)));
                var pin = GCHandle.Alloc(slab, GCHandleType.Pinned);
                _slabs.Add((slab, pin));
                _current = pin.AddrOfPinnedObject(); _remaining = slab.Length;
                aligned = (_current + alignment - 1) & ~(nint)(alignment - 1);
                padding = (int)(aligned - _current);
            }
            _current = aligned + bytes; _remaining -= padding + bytes;
            new Span<byte>((void*)aligned, bytes).Clear();
            return aligned;
        }
        public void Dispose()
        {
            foreach (var (array, pin) in _slabs) { pin.Free(); ArrayPool<byte>.Shared.Return(array); }
        }
    }

    private sealed class CallContext : G.ICallContext, G.IFieldTranslator, IDisposable
    {
        internal readonly DirectVulkanDevice Owner;
        internal readonly Session Session;
        internal readonly FiberTask Task;
        internal readonly G.Command Command;
        internal readonly BumpArena Arena;
        internal Handle? Root, Device, Physical, Pool;
        internal HashSet<string>? Requested;
        internal uint RequestedApi;
        internal bool QueryOutput, SkipAndroidChain, ImportableResource;
        internal ulong[] Original = [];
        private readonly HashSet<Handle> _pins = [];
        private readonly HashSet<Handle> _retiring = [];
        private bool _retirementMarked;
        private readonly Dictionary<ulong, G.PointerPair> _pointers = [];
        private readonly Dictionary<ulong, List<G.MarshalledChainNode>> _chains = [];
        private readonly List<(int Index, ulong Guest, nint Host, int Count)> _outputs = [];
        private readonly Dictionary<int, nint> _prepared = [];
        private List<(G.Aggregate Layout, G.Field Field, ulong Guest, nint Host)>? _fieldOutputs;
        private List<ulong>? _androidPresentation;
        private DescriptorFieldSelection _descriptorFields;

        internal CallContext(DirectVulkanDevice owner, Session session, FiberTask task, G.Command command, byte* scratch, int length)
        {
            Owner = owner; Session = session; Task = task; Command = command; Arena = new(scratch, length);
        }
        internal Handle Pin(ulong id, string kind, Handle? device = null)
        {
            lock (Owner._lifecycleGate)
            {
                Handle h = Owner.Lookup(Session, id, G.TypeShapes.GetValueOrDefault(kind)?.Canonical ?? kind, device);
                if (_pins.Add(h)) h.Pins++;
                return h;
            }
        }
        internal void Begin(ReadOnlySpan<ulong> arguments)
        {
            if (Original.Length != 0) return;
            Original = arguments.ToArray();
            if (Command.Dispatch != "None")
            {
                Root = Pin(arguments[0], "Vk" + Command.Dispatch);
                Device = Root.Device;
                Physical = Root.Kind == "VkPhysicalDevice" ? Root : Device?.Parent;
            }
            if (Command.Canonical is "vkAllocateCommandBuffers" or "vkAllocateDescriptorSets")
            {
                string kind = Command.Canonical == "vkAllocateCommandBuffers" ? "VkCommandPool" : "VkDescriptorPool";
                Pool = Pin(Read64(Task, arguments[1] + 16), kind, Device);
            }
        }
        public nint Resolve(G.Command command, ReadOnlySpan<ulong> arguments)
        {
            Begin(arguments);
            if (!Owner.CommandAvailable(this, command)) throw new VkFailure(-7);
            return Device != null ? Owner.DeviceProc(Device, command.Name) : Owner.Proc(Session.Instance?.Native ?? 0, command.Name);
        }
        internal ulong Auto(ReadOnlySpan<ulong> args) => G.DispatchAutomatic(this, Command, args);
        internal ulong Manual(ReadOnlySpan<ulong> args) => Owner.Manual(this, args);
        ulong G.ICallContext.Manual(G.Command command, ReadOnlySpan<ulong> args) => Manual(args);

        public ulong Prepare(G.Command command, int index, ReadOnlySpan<ulong> arguments)
        {
            Begin(arguments);
            var p = command.Parameters[index];
            ulong raw = arguments[index];
            ulong translated;
            if (p.Type == "VkAllocationCallbacks") translated = 0;
            else if (p.PointerDepth == 0 && p.Dimensions.Length == 0)
            {
                if (p.Kind == G.FieldKind.Handle) translated = MapHandle(p.Type, raw, false);
                else if (p.Name == "objectHandle" && command.Canonical is "vkGetPrivateData" or "vkSetPrivateData")
                    translated = MapHandle(ObjectKind((uint)arguments[index - 1]), raw, false);
                else translated = p.Type == "VkImageLayout" && raw == PresentLayout ? 1ul : raw;
            }
            else if (raw == 0) translated = 0;
            else
            {
                if (p.PointerDepth > 1) throw new NotSupportedException(p.Name);
                int count = ArgumentCount(p, arguments, false);
                var shape = G.TypeShapes[p.Type];
                nint memory = Allocate(checked(count * shape.Size), shape.Align);
                bool output = !p.Const;
                if (output) _outputs.Add((index, raw, memory, count));
                bool seed = !output || command.Canonical == "vkGetQueryPoolResults" && p.Name == "pData";
                for (int i = 0; !seed && i < command.Parameters.Length; i++)
                    seed = command.Parameters[i].Length == p.Name && arguments[i] != 0;
                for (int i = 0; i < count; i++)
                {
                    ulong g = checked(raw + (ulong)i * (ulong)shape.Size);
                    nint h = memory + i * shape.Size;
                    if (shape.Kind == G.FieldKind.Aggregate)
                    {
                        QueryOutput = output;
                        G.MarshalIn(this, G.Layout(p.Type), g, h);
                        QueryOutput = false;
                    }
                    else if (seed)
                    {
                        if (shape.Kind == G.FieldKind.Handle) *(ulong*)h = MapHandle(p.Type, Read64(Task, g), false);
                        else
                        {
                            Read(g, new Span<byte>((void*)h, shape.Size));
                            if (G.Structures.ContainsKey(p.Type) || G.StructureAliases.ContainsKey(p.Type)) AfterInput(G.Layout(p.Type), h);
                        }
                    }
                }
                translated = (ulong)memory;
                _prepared[index] = memory;
            }
            if (index == command.Parameters.Length - 1) PrepareRetirement();
            return translated;
        }

        private static string ObjectKind(uint kind) => kind switch
        {
            1 => "VkInstance", 2 => "VkPhysicalDevice", 3 => "VkDevice", 4 => "VkQueue", 5 => "VkSemaphore",
            6 => "VkCommandBuffer", 7 => "VkFence", 8 => "VkDeviceMemory", 9 => "VkBuffer", 10 => "VkImage",
            11 => "VkEvent", 12 => "VkQueryPool", 13 => "VkBufferView", 14 => "VkImageView", 15 => "VkShaderModule",
            16 => "VkPipelineCache", 17 => "VkPipelineLayout", 18 => "VkRenderPass", 19 => "VkPipeline",
            20 => "VkDescriptorSetLayout", 21 => "VkSampler", 22 => "VkDescriptorPool", 23 => "VkDescriptorSet",
            24 => "VkFramebuffer", 25 => "VkCommandPool", 1000085000 => "VkDescriptorUpdateTemplate",
            1000156000 => "VkSamplerYcbcrConversion", 1000295000 => "VkPrivateDataSlot",
            _ => throw new VkFailure(FeatureNotPresent)
        };
        internal int ArgumentCount(G.Parameter p, ReadOnlySpan<ulong> args, bool output)
        {
            if (p.Dimensions.Length != 0) return int.Parse(p.Dimensions[0]);
            string? length = p.AltLength ?? p.Length;
            if (length == "null-terminated")
            {
                int index = Array.IndexOf(Command.Parameters, p);
                return StringLength(args[index]);
            }
            if (length == "(samples + 31) / 32" || length?.Contains("mathit{samples}") == true)
            {
                int i = Array.FindIndex(Command.Parameters, p => p.Name == "samples");
                return checked((int)((args[i] + 31) / 32));
            }
            if (length == null)
            {
                if (p.Type == "void") return Owner.OpaqueArgumentCount(this, p, args);
                return 1;
            }
            string[] path = length.Split("->");
            int at = Array.FindIndex(Command.Parameters, p => p.Name == path[0]);
            if (at < 0) throw new NotSupportedException(length);
            var count = Command.Parameters[at];
            ulong value = args[at];
            if (path.Length == 2)
            {
                var member = G.Layout(count.Type).Fields.First(f => f.Name == path[1]);
                if (output && _prepared.TryGetValue(at, out var prepared))
                    value = member.Size == 8 ? *(ulong*)(prepared + member.Offset) : *(uint*)(prepared + member.Offset);
                else value = member.Size == 8 ? Read64(Task, checked(value + (ulong)member.Offset)) :
                    Read32(Task, checked(value + (ulong)member.Offset));
            }
            else if (count.PointerDepth != 0)
            {
                int size = G.TypeShapes[count.Type].Size;
                if (output && _prepared.TryGetValue(at, out var h)) value = size == 8 ? *(ulong*)h : *(uint*)h;
                else value = size == 8 ? Read64(Task, value) : Read32(Task, value);
            }
            return checked((int)value);
        }
        internal int StringLength(ulong address)
        {
            Span<byte> b = stackalloc byte[1];
            for (int i = 0; i < 1024 * 1024; i++)
            { Read(checked(address + (ulong)i), b); if (b[0] == 0) return i + 1; }
            throw new ArgumentException("Unterminated guest string");
        }
        internal string GuestString(ulong address)
        {
            int n = StringLength(address); byte[] b = new byte[n - 1]; Read(address, b); return Encoding.UTF8.GetString(b);
        }
        internal nint NativeStrings(IEnumerable<string> strings, out uint count)
        {
            var array = strings.ToArray(); count = (uint)array.Length;
            if (count == 0) return 0;
            nint result = Allocate(checked(array.Length * 8), 8);
            for (int i = 0; i < array.Length; i++)
            {
                int len = Encoding.UTF8.GetByteCount(array[i]) + 1;
                nint text = Allocate(len, 1);
                Encoding.UTF8.GetBytes(array[i], new Span<byte>((void*)text, len - 1));
                ((nint*)result)[i] = text;
            }
            return result;
        }
        public void Complete(G.Command command, ulong result)
        {
            bool success = command.ReturnType != "VkResult" || unchecked((int)result) >= 0;
            if (success)
            {
                foreach (var h in _retiring) Owner.Retire(h);
                _retiring.Clear();
            }
            // Pipeline creation can return partial handles even on an error.
            bool partial = command.Canonical is "vkCreateGraphicsPipelines" or "vkCreateComputePipelines";
            if (!success && !partial) return;
            if (_fieldOutputs != null)
                foreach (var (layout, field, guest, host) in _fieldOutputs)
                    G.CopyOutputField(this, layout, field, guest, host);
            foreach (var (index, guest, host, capacity) in _outputs)
            {
                var p = command.Parameters[index]; var shape = G.TypeShapes[p.Type];
                int count = Math.Min(capacity, ArgumentCount(p, Original, true));
                for (int i = 0; i < count; i++)
                {
                    ulong g = checked(guest + (ulong)i * (ulong)shape.Size);
                    nint h = host + i * shape.Size;
                    if (shape.Kind == G.FieldKind.Handle) Write64(Task, g, MapHandle(p.Type, *(ulong*)h, true));
                    else if (shape.Kind == G.FieldKind.Aggregate) G.MarshalOut(this, G.Layout(p.Type), g, h);
                    else
                    {
                        if (G.Structures.ContainsKey(p.Type) || G.StructureAliases.ContainsKey(p.Type)) BeforeOutput(G.Layout(p.Type), h);
                        Write(g, new ReadOnlySpan<byte>((void*)h, shape.Size));
                    }
                }
            }
        }

        internal void PrepareRetirement()
        {
            string cmd = Command.Canonical;
            bool destroy = cmd.StartsWith("vkDestroy", StringComparison.Ordinal) || cmd == "vkFreeMemory";
            bool children = cmd is "vkDestroyCommandPool" or "vkDestroyDescriptorPool" or "vkResetDescriptorPool" or "vkDestroyDevice" or "vkDestroyInstance";
            bool freeArray = cmd is "vkFreeCommandBuffers" or "vkFreeDescriptorSets";
            lock (Owner._lifecycleGate)
            {
                foreach (var h in _pins)
                {
                    if (destroy && (h != Root || cmd is "vkDestroyDevice" or "vkDestroyInstance") ||
                        freeArray && h.Kind == (cmd == "vkFreeCommandBuffers" ? "VkCommandBuffer" : "VkDescriptorSet"))
                        _retiring.Add(h);
                }
                if (children)
                    foreach (var h in Session.Objects)
                        if (_retiring.Contains(h.Parent!) || cmd == "vkResetDescriptorPool" && h.Parent?.Id == Original[1] ||
                            cmd == "vkDestroyDevice" && h.Device == Device || cmd == "vkDestroyInstance" && h.Kind == "VkPhysicalDevice")
                            _retiring.Add(h);
                foreach (var h in _retiring)
                    if (h.Destroying || h.Pins > (_pins.Contains(h) ? 1 : 0))
                        throw new VkFailure(InitializationFailed);
                foreach (var h in _retiring) h.Destroying = true;
                _retirementMarked = true;
            }
        }
        public ulong MapHandle(string type, ulong value, bool output)
        {
            if (value == 0) return 0;
            string kind = G.TypeShapes.GetValueOrDefault(type)?.Canonical ?? type;
            if (!output) return (ulong)Pin(value, kind, Device).Native;
            Handle? parent = kind switch { "VkPhysicalDevice" => Session.Instance, "VkDevice" => Physical,
                "VkCommandBuffer" or "VkDescriptorSet" => Pool, _ => Device };
            var h = Owner.Register(Session, Task, kind, (nint)value, Device, parent);
            if (kind is "VkBuffer" or "VkImage") h.ImportableResource = ImportableResource;
            if (kind == "VkQueue" && Device != null && Device.FirstQueue == 0) Device.FirstQueue = h.Native;
            return h.Id;
        }
        public void Read(ulong guest, Span<byte> destination) => DirectVulkanDevice.Read(Task, guest, destination);
        public void Write(ulong guest, ReadOnlySpan<byte> source) => DirectVulkanDevice.Write(Task, guest, source);
        public nint Allocate(int bytes, int align) => Arena.Allocate(bytes, align);
        public bool ReadInput(G.Aggregate layout, G.Field field, ulong guest, nint host)
        {
            if (!QueryOutput) return field.Name is not ("pPipelineCreationFeedback" or "pPipelineStageCreationFeedbacks" or "pResult");
            // Output arrays may contain caller capacities, not input values.
            return field.Name == "sType" || layout.Fields.Any(f => f.Length == field.Name);
        }
        public bool FieldActive(G.Aggregate layout, G.Field field, ulong guest, nint host, bool output)
        {
            if (!_descriptorFields.IsActive(Command.Canonical, layout.Name, field.Name,
                layout.Name == "VkWriteDescriptorSet" ? Read32(Task, guest + 36) : 0)) return false;
            if (layout.Name == "VkPushDescriptorSetWithTemplateInfo" && field.Name == "pData") return false;
            if (layout.Name == "VkDescriptorSetLayoutBinding" && field.Name == "pImmutableSamplers")
                return Read32(Task, guest + 4) is 0 or 1;
            if (layout.Name == "VkDescriptorUpdateTemplateCreateInfo")
            {
                uint type = Read32(Task, guest + 32);
                if (field.Name == "descriptorSetLayout") return type == 0;
                if (field.Name == "pipelineLayout") return type == 1;
            }
            if ((layout.Name is "VkGraphicsPipelineCreateInfo" or "VkComputePipelineCreateInfo") && field.Name == "basePipelineHandle")
                return (Read32(Task, guest + 16) & 4) != 0;
            return true;
        }
        public int ResolveCount(G.Aggregate layout, G.Field field, int level, ulong guest, nint host, bool output) =>
            Owner.OpaqueFieldCount(this, layout, field, guest);
        public void RememberPointer(ulong slot, G.PointerPair pair) => _pointers[slot] = pair;
        public G.PointerPair PreparedPointer(ulong slot) => _pointers.GetValueOrDefault(slot);
        public void TranslateChain(G.Aggregate layout, ulong guest, nint host, bool output)
        {
            if (output)
            {
                if (_chains.TryGetValue(guest, out var nodes)) G.MarshalChainOut(this, nodes);
                if (_androidPresentation != null)
                    foreach (ulong p in _androidPresentation) Write32(Task, p + 16, 0);
                return;
            }
            ulong head = Read64(Task, guest + 8);
            if (head == 0) return;
            var privateSeen = new HashSet<ulong>();
            ulong Skip(ulong next)
            {
                while (SkipAndroidChain && next != 0 && Read32(Task, next) is NativeBufferSType or SwapchainBufferSType)
                {
                    if (privateSeen.Count == 64 || !privateSeen.Add(next)) throw new VkFailure(InitializationFailed);
                    next = Read64(Task, next + 8);
                }
                return next;
            }
            head = Skip(head);
            var chain = G.MarshalChainIn(this, head, QueryOutput,
                address =>
                {
                    uint stype = Read32(Task, address);
                    if (QueryOutput && stype == 1000010002 && Physical?.AvailableExtensions?.ContainsKey("VK_ANDROID_native_buffer") == true)
                        (_androidPresentation ??= []).Add(address);
                    return (unchecked((int)stype), Skip(Read64(Task, address + 8)));
                },
                node => (node.Extends.Contains(layout.Name) || node.Extends.Any(n => G.StructureAliases.GetValueOrDefault(n) == layout.Name)) && Owner.StructureAvailable(this, node));
            _chains[guest] = chain;
            *(nint*)(host + 8) = chain.Count == 0 ? 0 : chain[0].Host;
        }
        public void RememberOutputField(G.Aggregate layout, G.Field field, ulong guest, nint host)
        {
            if (!QueryOutput) (_fieldOutputs ??= []).Add((layout, field, guest, host));
        }
        public void BeforeOutput(G.Aggregate layout, nint host) => Owner.FilterOutput(this, layout, host);
        public void AfterInput(G.Aggregate layout, nint host)
        {
            _descriptorFields.EndAggregate(layout.Name);
            if (layout.SType is int type && *(int*)host != type)
                throw new VkFailure(InitializationFailed);
            if (Device?.HostImport == true && (layout.Name is "VkBufferCreateInfo" or "VkImageCreateInfo"))
                Owner.PrepareExternalResource(this, layout, host);
            foreach (var field in layout.Fields)
            {
                if (field.Type == "VkImageLayout" && field.PointerDepth == 0 && field.Size == 4 &&
                    *(uint*)(host + field.Offset) == PresentLayout) *(uint*)(host + field.Offset) = 1;
                if (field.PointerDepth == 0 && field.Kind == G.FieldKind.Pod && G.Structures.TryGetValue(field.Type, out var nested))
                    for (int i = 0; i < field.Size / nested.Size; i++) AfterInput(nested, host + field.Offset + i * nested.Size);
            }
        }
        internal bool DetachedRecordingSafe => _outputs.Count == 0 && _fieldOutputs == null && _retiring.Count == 0;
        internal Handle[] PinnedHandles() => _pins.ToArray();
        public void Dispose()
        {
            lock (Owner._lifecycleGate)
            {
                if (_retirementMarked) foreach (var h in _retiring) h.Destroying = false;
                foreach (var h in _pins) h.Pins--;
            }
            Arena.Dispose();
        }
    }
}
#endif
