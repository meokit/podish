using System.Text;
using Podish.Core;
using Xunit;

namespace Fiberish.Tests.Podish;

public sealed class CompressedCheckpointPayloadTests
{
    [Fact]
    public void VersionFiveRoundTripsStreamingAndRejectsCorruptFrames()
    {
        var random = new Random(123); var bytes = new byte[180000]; random.NextBytes(bytes);
        using var frame = new MemoryStream();
        CompressedCheckpointPayload.Write(frame, output =>
        {
            for (int i = 0; i < bytes.Length; i += 997)
                output.Write(bytes, i, Math.Min(997, bytes.Length - i));
        }, 1000000, 200000);
        var encoded = frame.ToArray();
        Assert.Equal((long)bytes.Length, BitConverter.ToInt64(encoded, 0));
        using (var source = new MemoryStream(encoded))
        using (var reader = CompressedCheckpointPayload.Open(source, 1000000, 200000))
        using (var result = new MemoryStream())
        {
            reader.CopyTo(result, 17); reader.Complete(); Assert.Equal(bytes, result.ToArray());
        }
        static void Reject(byte[] input, long rawLimit = 200000)
        {
            Assert.Throws<InvalidDataException>(() =>
            {
                using var source = new MemoryStream(input);
                using var reader = CompressedCheckpointPayload.Open(source, 1000000, rawLimit);
                reader.CopyTo(Stream.Null); reader.Complete();
            });
        }
        Reject(encoded[..^1]);
        var wrongLength = (byte[])encoded.Clone(); BitConverter.GetBytes((long)bytes.Length - 1).CopyTo(wrongLength, 0); Reject(wrongLength);
        var oversizedLength = (byte[])encoded.Clone(); BitConverter.GetBytes(200001L).CopyTo(oversizedLength, 0); Reject(oversizedLength);
        var wrongDigest = (byte[])encoded.Clone(); wrongDigest[16] ^= 1; Reject(wrongDigest);
        var corrupted = (byte[])encoded.Clone(); corrupted[encoded.Length / 2] ^= 0x80; Reject(corrupted);
        var trailing = encoded.Concat(new byte[] { 0 }).ToArray(); BitConverter.GetBytes((long)encoded.Length - 48 + 1).CopyTo(trailing, 8); Reject(trailing);
        var partial = encoded[..^1]; BitConverter.GetBytes((long)partial.Length - 48).CopyTo(partial, 8); Reject(partial);
        using var shortFrame = new MemoryStream();
        Assert.Throws<InvalidDataException>(() => CompressedCheckpointPayload.Write(shortFrame, output => output.Write(bytes), 1000000, 100));
        using var tooSmallFile = new MemoryStream();
        Assert.Throws<InvalidDataException>(() => CompressedCheckpointPayload.Write(tooSmallFile, output => output.Write(bytes), 100, 200000));
    }

    [Fact]
    public void PayloadLargerThanOldFileLimitStreamsWithinCompressedBudget()
    {
        var block = new byte[1024 * 1024];
        for (int i = 0; i < block.Length; i += 4096) block[i] = (byte)(i >> 12);
        using var frame = new MemoryStream();
        CompressedCheckpointPayload.Write(frame, output =>
        {
            for (int i = 0; i < 513; i++) output.Write(block);
        }, ContainerCheckpointFile.MaximumFileBytes, ContainerCheckpointFile.MaximumUncompressedBytes);
        Assert.True(BitConverter.ToInt64(frame.GetBuffer(), 0) > ContainerCheckpointFile.MaximumFileBytes);
        Assert.True(frame.Length < ContainerCheckpointFile.MaximumFileBytes);
        frame.Position = 0;
        using var reader = CompressedCheckpointPayload.Open(frame, ContainerCheckpointFile.MaximumFileBytes, ContainerCheckpointFile.MaximumUncompressedBytes);
        reader.CopyTo(Stream.Null); reader.Complete();
    }

    [Fact]
    public void PrivatePublicationUsesV5AndNeverOverwritesOrLeavesPartialFile()
    {
        if (OperatingSystem.IsWindows()) return;
        string directory = Path.Combine(Path.GetTempPath(), "podish-compressed-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string path = Path.Combine(directory, "image");
            var expected = Config() with { AndroidBinder = true, AndroidStrictIdentityCapabilities = true, PrivateAndroidNetwork = true };
            var actual = expected with { ResolvContent = "nameserver 1.1.1.1\n" };
            Assert.True(actual.PrivateAndroidNetwork);
            ContainerCheckpointFile.Publish(path, actual, output => output.Write("{\"ok\":true}"u8), processGraph: true);
            using (var input = File.OpenRead(path))
            {
                var header = new byte[9]; Assert.Equal(9, input.Read(header)); Assert.Equal("PODISHCP\x05"u8.ToArray(), header);
                input.Position = 0;
                var read = ContainerCheckpointFile.VerifyHeader(input, expected, out var graph, out var compressed);
                Assert.True(graph); Assert.True(compressed); Assert.Equal(actual.ResolvContent, read.ResolvContent);
                using var payload = CompressedCheckpointPayload.Open(input, ContainerCheckpointFile.MaximumFileBytes, ContainerCheckpointFile.MaximumUncompressedBytes);
                using var memory = new MemoryStream(); payload.CopyTo(memory); payload.Complete(); Assert.Equal("{\"ok\":true}"u8.ToArray(), memory.ToArray());
            }
            var before = File.ReadAllBytes(path);
            Assert.Throws<IOException>(() => ContainerCheckpointFile.Publish(path, actual, output => output.Write("other"u8), true));
            Assert.Equal(before, File.ReadAllBytes(path));
            Assert.Throws<InvalidOperationException>(() => ContainerCheckpointFile.Publish(Path.Combine(directory, "failed"), actual,
                _ => throw new InvalidOperationException("writer failed"), true));
            Assert.Single(Directory.GetFiles(directory));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Theory]
    [InlineData(1, false, false)]
    [InlineData(2, false, false)]
    [InlineData(3, true, false)]
    [InlineData(4, true, true)]
    public void ExistingHeadersRemainReadable(int version, bool graph, bool privateNetwork)
    {
        using var input = new MemoryStream();
        using (var writer = new BinaryWriter(input, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write("PODISHCP"u8); writer.Write((byte)version);
            void WriteString(string value) { var bytes = Encoding.UTF8.GetBytes(value); writer.Write(bytes.Length); writer.Write(bytes); }
            WriteString("/root"); writer.Write(false);
            for (int i = 0; i < 5; i++) WriteString("");
            writer.Write(false); writer.Write(false); writer.Write(false); writer.Write(true); WriteString("dns");
            if (version != 1) { writer.Write(privateNetwork); writer.Write(privateNetwork); }
            writer.Write("payload"u8);
        }
        input.Position = 0;
        var expected = Config() with { AndroidBinder = privateNetwork, AndroidStrictIdentityCapabilities = privateNetwork, PrivateAndroidNetwork = privateNetwork };
        var config = ContainerCheckpointFile.VerifyHeader(input, expected, out bool actualGraph, out bool compressed);
        Assert.Equal(graph, actualGraph); Assert.False(compressed); Assert.Equal("dns", config.ResolvContent);
        using var payload = new StreamReader(input); Assert.Equal("payload", payload.ReadToEnd());
    }

    private static ContainerCheckpointFile.Configuration Config() => new("/root", false, "", "", "", "", "", null);

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    [InlineData(false, 4)]
    [InlineData(true, 4)]
    public void WaylandEnvelopePreservesDisplayNetworkAndCpuConfiguration(bool privateAndroidNetwork, int vcpus)
    {
        if (OperatingSystem.IsWindows()) return;
        var directory = Directory.CreateTempSubdirectory("podish-wayland-");
        try
        {
            string file = Path.Combine(directory.FullName, "wayland.checkpoint");
            var wayland = new ContainerCheckpointFile.WaylandConfiguration(540, 960, 240, false, false, true, "/compositor");
            var expected = Config() with { Gles = true, AndroidBinder = privateAndroidNetwork,
                PrivateAndroidNetwork = privateAndroidNetwork, Wayland = wayland, VirtualCpuCount = vcpus };
            ContainerCheckpointFile.Publish(file, expected with { ResolvContent = "dns" },
                payload => payload.Write("wayland graph"u8), processGraph: true);
            using var stream = File.OpenRead(file);
            Span<byte> magic = stackalloc byte[9];
            stream.ReadExactly(magic);
            Assert.True(magic.SequenceEqual(vcpus == 1 ? "PODISHCP\x06"u8 : "PODISHCP\x07"u8));
            stream.Position = 0;
            var actual = ContainerCheckpointFile.VerifyHeader(stream, expected, out bool graph, out bool compressed);
            Assert.True(graph);
            Assert.True(compressed);
            Assert.Equal(privateAndroidNetwork, actual.PrivateAndroidNetwork);
            Assert.Equal(wayland, actual.Wayland);
            Assert.Equal(vcpus, actual.VirtualCpuCount);
            using (var payload = CompressedCheckpointPayload.Open(stream, ContainerCheckpointFile.MaximumFileBytes,
                       ContainerCheckpointFile.MaximumUncompressedBytes))
            using (var text = new StreamReader(payload))
                Assert.Equal("wayland graph", text.ReadToEnd());
            stream.Position = 0;
            Assert.Throws<InvalidDataException>(() => ContainerCheckpointFile.VerifyHeader(stream,
                expected with { Wayland = wayland with { Scale120 = 120 } }, out _));
            stream.Position = 0;
            var resized = ContainerCheckpointFile.VerifyHeader(stream,
                expected with { VirtualCpuCount = vcpus == 1 ? 4 : 1 }, out _);
            Assert.Equal(vcpus, resized.VirtualCpuCount);
        }
        finally { directory.Delete(recursive: true); }
    }
}
