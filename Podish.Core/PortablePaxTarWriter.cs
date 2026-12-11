using System.Globalization;
using System.Text;

namespace Podish.Core;

/// <summary>
/// Minimal sequential POSIX PAX writer, including WebAssembly where the
/// runtime's System.Formats.Tar implementation is unavailable. The caller
/// supplies normalized guest paths and a seekable logical file stream.
/// </summary>
internal sealed class PortablePaxTarWriter(Stream output)
{
    private const int BlockSize = 512;
    private static readonly byte[] ZeroBlock = new byte[BlockSize];
    private readonly UTF8Encoding _utf8 = new(false, true);

    public void WriteEntry(string path, byte kind, int mode, uint uid, uint gid, string mtime,
        Dictionary<string, string> attributes, string? link, int major, int minor, Stream? data)
    {
        var size = data?.Length ?? 0;
        if (size < 0) throw new IOException("Negative TAR entry size.");
        attributes["path"] = path;
        attributes["uid"] = uid.ToString(CultureInfo.InvariantCulture);
        attributes["gid"] = gid.ToString(CultureInfo.InvariantCulture);
        attributes["mtime"] = mtime;
        if (link != null) attributes["linkpath"] = link;
        if (size > 0x1FFFFFFFFL) attributes["size"] = size.ToString(CultureInfo.InvariantCulture);
        using var pax = new MemoryStream();
        foreach (var (key, value) in attributes)
            WritePaxRecord(pax, key, value);
        // PAX metadata carries the full UTF-8 names and large numbers; the
        // following ustar headers use safe ASCII fallback names.
        WriteHeader("PaxHeaders/entry", (byte)'x', 0x1A4, 0, 0, pax.Length, 0, 0, null);
        pax.Position = 0;
        pax.CopyTo(output);
        Pad(pax.Length);

        WriteHeader(path, kind, mode, uid, gid, size, major, minor, link);
        if (data == null) return;
        byte[] buffer = new byte[64 * 1024];
        long remaining = size;
        while (remaining > 0)
        {
            int read = data.Read(buffer, 0, (int)Math.Min(remaining, buffer.Length));
            if (read <= 0) throw new EndOfStreamException("Unexpected EOF during TAR export.");
            output.Write(buffer, 0, read);
            remaining -= read;
        }
        Pad(size);
    }

    public void Finish()
    {
        output.Write(ZeroBlock);
        output.Write(ZeroBlock);
    }

    private void WritePaxRecord(Stream stream, string key, string value)
    {
        if (key.Contains('=') || key.Contains('\n') || key.Contains('\0') || value.Contains('\0'))
            throw new IOException("Invalid PAX field.");
        byte[] body = _utf8.GetBytes($" {key}={value}\n");
        int length = body.Length + 1;
        while (true)
        {
            int next = checked(body.Length + length.ToString(CultureInfo.InvariantCulture).Length);
            if (next == length) break;
            length = next;
        }
        stream.Write(Encoding.ASCII.GetBytes(length.ToString(CultureInfo.InvariantCulture)));
        stream.Write(body);
    }

    private void WriteHeader(string name, byte kind, int mode, uint uid, uint gid,
        long size, int major, int minor, string? link)
    {
        Span<byte> header = stackalloc byte[BlockSize];
        header.Clear();
        WriteName(header[..100], name);
        Octal(header.Slice(100, 8), mode & 0xFFF);
        Octal(header.Slice(108, 8), uid);
        Octal(header.Slice(116, 8), gid);
        Octal(header.Slice(124, 12), size);
        // Real timestamp is in the PAX extension.
        Octal(header.Slice(136, 12), 0);
        header.Slice(148, 8).Fill((byte)' ');
        header[156] = kind;
        // Some PAX readers (including libarchive) identify hard links from
        // a nonempty underlying ustar linkname before applying linkpath.
        if (link != null) WriteName(header.Slice(157, 100), link);
        "ustar\0"u8.CopyTo(header[257..]);
        "00"u8.CopyTo(header[263..]);
        Octal(header.Slice(329, 8), major);
        Octal(header.Slice(337, 8), minor);
        int checksum = 0;
        foreach (byte value in header) checksum += value;
        Octal(header.Slice(148, 7), checksum);
        header[155] = (byte)' ';
        output.Write(header);
    }

    private void WriteName(Span<byte> field, string name)
    {
        if (_utf8.GetByteCount(name) <= field.Length)
            _utf8.GetBytes(name, field);
        else
            "entry"u8.CopyTo(field); // PAX path/linkpath carries the full name
    }

    private static void Octal(Span<byte> field, long value)
    {
        string text = Convert.ToString(value, 8);
        if (value < 0 || text.Length >= field.Length)
            text = "0"; // PAX carries large UID/GID/size values.
        field.Fill((byte)'0');
        Encoding.ASCII.GetBytes(text, field.Slice(field.Length - 1 - text.Length));
        field[^1] = 0;
    }

    private void Pad(long length)
    {
        int padding = (int)((BlockSize - length % BlockSize) % BlockSize);
        if (padding != 0) output.Write(ZeroBlock, 0, padding);
    }
}
