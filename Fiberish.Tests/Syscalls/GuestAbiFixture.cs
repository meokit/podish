using System.Buffers.Binary;
using Fiberish.Core;

namespace Fiberish.Tests.Syscalls;

internal static class GuestAbiFixture
{
    public static int WordSize(Engine engine) => engine.IsAArch64 ? sizeof(ulong) : sizeof(uint);

    public static byte[] EncodeIovecs(Engine engine, params (uint Address, uint Length)[] vectors)
    {
        var wordSize = WordSize(engine);
        var vectorSize = 2 * wordSize;
        var bytes = new byte[vectors.Length * vectorSize];
        for (var i = 0; i < vectors.Length; i++)
        {
            var vector = bytes.AsSpan(i * vectorSize, vectorSize);
            WriteWord(vector, wordSize, vectors[i].Address);
            WriteWord(vector[wordSize..], wordSize, vectors[i].Length);
        }
        return bytes;
    }

    public static byte[] EncodeWords(Engine engine, params ulong[] words)
    {
        var wordSize = WordSize(engine);
        var bytes = new byte[words.Length * wordSize];
        for (var i = 0; i < words.Length; i++)
            WriteWord(bytes.AsSpan(i * wordSize, wordSize), wordSize, words[i]);
        return bytes;
    }

    private static void WriteWord(Span<byte> destination, int wordSize, ulong value)
    {
        if (wordSize == sizeof(ulong))
            BinaryPrimitives.WriteUInt64LittleEndian(destination, value);
        else
            BinaryPrimitives.WriteUInt32LittleEndian(destination, checked((uint)value));
    }
}
