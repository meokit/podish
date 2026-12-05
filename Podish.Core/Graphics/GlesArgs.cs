using Fiberish.Native;

namespace Podish.Core.Graphics;

/// <summary>
/// The common GLES word frame. Scalar words (including the two halves of
/// GLuint64) are zero-extended; only pointer-sized operands use full LP64
/// width. No implicit truncation of a received guest address is permitted.
/// </summary>
internal readonly ref struct GlesArgs
{
    private readonly ReadOnlySpan<ulong> _words;
    private readonly bool _wide;

    internal GlesArgs(ReadOnlySpan<ulong> words, bool wide)
    {
        _words = words;
        _wide = wide;
    }

    internal uint this[int index] => _words[index] <= uint.MaxValue
        ? (uint)_words[index] : throw new GuestTransferException(Errno.EINVAL);

    internal ulong Pointer(int index) => _words[index];

    // GLsync is a guest token, never a native pointer. Oversized values
    // cannot alias a live token, even if their low word matches.
    internal uint Token(int index) => _words[index] <= uint.MaxValue ? (uint)_words[index] : 0;

    internal nint NativeInt(int index) => _wide
        ? unchecked((nint)(long)_words[index])
        : (nint)(int)this[index];

    internal int TransferLength(int index)
    {
        nint size = NativeInt(index);
        if (size < 0) throw new GuestTransferException(Errno.EINVAL);
        if (size > GuestMemory.MaxTransfer) throw new GuestTransferException(Errno.E2BIG);
        return (int)size;
    }
}
