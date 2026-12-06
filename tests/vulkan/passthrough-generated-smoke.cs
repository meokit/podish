// Standalone smoke test compiled together with PassthroughVulkanGenerated.g.cs.
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using G = Podish.Core.Graphics.PassthroughVulkanGenerated;

internal static unsafe class Smoke
{
    private static void Check(bool value)
    {
        if (!value) throw new Exception("Generated passthrough assertion failed");
    }

    private static void Throws<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new Exception("Expected " + typeof(T));
    }

    private sealed class Memory : G.IFieldTranslator, IDisposable
    {
        private readonly byte[] bytes = new byte[8192];
        private readonly List<nint> allocations = new();
        private readonly Dictionary<ulong, G.PointerPair> pairs = new();
        public void Read(ulong guest, Span<byte> destination) =>
            bytes.AsSpan(checked((int)guest), destination.Length).CopyTo(destination);
        public void Write(ulong guest, ReadOnlySpan<byte> source) =>
            source.CopyTo(bytes.AsSpan(checked((int)guest), source.Length));
        public nint Allocate(int size, int alignment)
        {
            nint address = (nint)NativeMemory.AllocZeroed((nuint)size);
            allocations.Add(address);
            return address;
        }
        public ulong MapHandle(string type, ulong value, bool output) =>
            value == 0 ? 0 : output ? value - 0x10000 : value + 0x10000;
        public bool FieldActive(G.Aggregate layout, G.Field field, ulong guest, nint host, bool output) => true;
        public int ResolveCount(G.Aggregate layout, G.Field field, int level, ulong guest, nint host, bool output) =>
            throw new NotSupportedException(field.Name);
        public void RememberPointer(ulong slot, G.PointerPair pair) => pairs[slot] = pair;
        public G.PointerPair PreparedPointer(ulong slot) => pairs[slot];
        public void TranslateChain(G.Aggregate layout, ulong guest, nint host, bool output)
        {
            // The structure smoke tests use null pNext links. The chain test
            // calls generated MarshalChainIn/Out directly.
            Check(Word(guest + 8) == 0);
        }
        public ulong Word(ulong guest) => BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan((int)guest, 8));
        public void Word(ulong guest, ulong value) => BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan((int)guest, 8), value);
        public void Int(ulong guest, int value) => BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan((int)guest, 4), value);
        public int Int(ulong guest) => BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan((int)guest, 4));
        public (int, ulong) Header(ulong guest) => (Int(guest), Word(guest + 8));
        public void Dispose() { foreach (var address in allocations) NativeMemory.Free((void*)address); }
    }

    private sealed class Call : G.ICallContext
    {
        public nint Resolve(G.Command command, ReadOnlySpan<ulong> arguments) =>
            (nint)(delegate* unmanaged<nint, float, void>)&SetLineWidth;
        public ulong Prepare(G.Command command, int parameter, ReadOnlySpan<ulong> arguments) => arguments[parameter];
        public void Complete(G.Command command, ulong result) => Check(result == 0);
        public ulong Manual(G.Command command, ReadOnlySpan<ulong> arguments) => throw new Exception("Unexpected manual");
    }

    private static bool invoked;
    [UnmanagedCallersOnly]
    private static void SetLineWidth(nint handle, float width)
    {
        invoked = handle == 42 && BitConverter.SingleToUInt32Bits(width) == 0x3fc00000;
    }

    public static void Main()
    {
        using var mem = new Memory();
        Check(G.Commands.Count > 350);
        Check(G.STypes.Count > 300);
        Check(G.DependenciesSatisfied("(A+B),C", x => x == "C"));
        Check(!G.DependenciesSatisfied("A+(B,C)", x => x == "C"));
        Check(G.DependenciesSatisfied("VkFeatures::flag", x => x == "VkFeatures::flag"));
        Check(!G.Available(G.Commands[G.Operation.CmdSetRasterizationStreamEXT].Availability,
            name => name == "VK_EXT_extended_dynamic_state3"));

        // Strings and typed handles in variable-length arrays.
        var app = G.Layout("VkApplicationInfo");
        mem.Int(64, app.SType!.Value);
        mem.Word(64 + 16, 1024);
        mem.Write(1024, "hello\0"u8);
        nint hostApp = mem.Allocate(app.Size, app.Align);
        G.MarshalIn(mem, app, 64, hostApp);
        Check(Marshal.PtrToStringUTF8(*(nint*)(hostApp + 16)) == "hello");

        var submit = G.Layout("VkSubmitInfo");
        mem.Int(256, submit.SType!.Value);
        mem.Int(256 + 16, 2);
        mem.Word(256 + 24, 1200);
        mem.Word(1200, 9);
        mem.Word(1208, 10);
        nint hostSubmit = mem.Allocate(submit.Size, submit.Align);
        G.MarshalIn(mem, submit, 256, hostSubmit);
        ulong* handles = *(ulong**)(hostSubmit + 24);
        Check(handles[0] == 0x10009 && handles[1] == 0x1000a);

        // Unknown output nodes remain untouched; known host nodes are linked
        // together, and their guest links survive output copying.
        var feature = G.Layout("VkPhysicalDevice16BitStorageFeatures");
        mem.Int(2048, feature.SType!.Value);
        mem.Word(2056, 2304);
        mem.Int(2304, -99);
        mem.Word(2312, 2560);
        mem.Int(2560, feature.SType!.Value);
        Throws<NotSupportedException>(() => G.WalkChain(2048, false, mem.Header, _ => true));
        Throws<NotSupportedException>(() => G.WalkChain(2048, false, mem.Header, _ => false));
        var chain = G.MarshalChainIn(mem, 2048, true, mem.Header, _ => true);
        Check(chain.Count == 2 && *(nint*)(chain[0].Host + 8) == chain[1].Host);
        *(int*)(chain[0].Host + 16) = 1;
        *(int*)(chain[1].Host + 16) = 2;
        G.MarshalChainOut(mem, chain);
        Check(mem.Int(2064) == 1 && mem.Int(2576) == 2);
        Check(mem.Word(2056) == 2304 && mem.Word(2312) == 2560 && mem.Int(2304) == -99);
        mem.Word(2568, 2048);
        Throws<InvalidOperationException>(() => G.WalkChain(2048, true, mem.Header, _ => true));
        Throws<InvalidOperationException>(() => G.WalkChain(1, true, x => (-99, x + 1), _ => true));
        Check(G.EnumerationCopyCount(3, 8, true) == 3);
        Check(G.EnumerationCopyCount(3, 8, false) == 0);

        G.Dispatch(new Call(), G.Operation.CmdSetLineWidth, new ulong[] {42, 0x3fc00000});
        Check(invoked);
        Console.WriteLine("Generated C# smoke: structure pointers, strings, handle arrays, dependencies, pNext and typed dispatch passed");
    }
}
