namespace Podish.Core.Graphics;

internal static class GraphicsFileSnapshot
{
    internal static byte[] Record(byte device) => [0x50, 0x47, 0x53, 1, device];
    internal static void Validate(ReadOnlySpan<byte> record, byte device)
    {
        if (!record.SequenceEqual(Record(device)))
            throw new InvalidDataException("Invalid graphics file snapshot record.");
    }

    internal sealed record Gles(uint NextId, HashSet<uint> Contexts, HashSet<uint> Surfaces,
        HashSet<uint> Images, HashSet<uint> Bindings);

    internal static byte[] CaptureGles(uint nextId, IEnumerable<uint> contexts,
        IEnumerable<uint> surfaces, IEnumerable<uint> images, IEnumerable<uint> bindings)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(Record(1));
        writer.Write(nextId);
        static void WriteIds(BinaryWriter writer, IEnumerable<uint> ids)
        {
            var values = ids.ToArray();
            writer.Write(values.Length);
            foreach (uint id in values) writer.Write(id);
        }
        WriteIds(writer, contexts);
        WriteIds(writer, surfaces);
        WriteIds(writer, images);
        WriteIds(writer, bindings);
        return stream.ToArray();
    }

    internal static Gles ReadGles(ReadOnlySpan<byte> record)
    {
        if (record.Length < 9) throw new InvalidDataException("Invalid GLES snapshot record.");
        Validate(record[..5], 1);
        using var stream = new MemoryStream(record[5..].ToArray(), writable: false);
        using var reader = new BinaryReader(stream);
        uint nextId = reader.ReadUInt32();
        static HashSet<uint> ReadIds(BinaryReader reader)
        {
            if (reader.BaseStream.Length - reader.BaseStream.Position < 4)
                throw new InvalidDataException("Truncated GLES snapshot IDs.");
            int count = reader.ReadInt32();
            if (count < 0 || count > 65536 || count > (reader.BaseStream.Length - reader.BaseStream.Position) / 4)
                throw new InvalidDataException("Invalid GLES snapshot IDs.");
            var ids = new HashSet<uint>();
            for (int i = 0; i < count; ++i)
                if (!ids.Add(reader.ReadUInt32())) throw new InvalidDataException("Duplicate GLES snapshot ID.");
            return ids;
        }
        var contexts = ReadIds(reader);
        var surfaces = ReadIds(reader);
        var images = ReadIds(reader);
        var bindings = ReadIds(reader);
        var objectIds = contexts.Concat(surfaces).Concat(images).ToArray();
        if (nextId == 0 || stream.Position != stream.Length ||
            objectIds.Any(id => id == 0 || id >= nextId) ||
            objectIds.Distinct().Count() != objectIds.Length || bindings.Contains(0))
            throw new InvalidDataException("Invalid GLES snapshot state.");
        return new Gles(nextId, contexts, surfaces, images, bindings);
    }
}
