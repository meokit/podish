using System.Diagnostics;
using System.Text.Json;
using Fiberish.Memory;
using Fiberish.SilkFS;
using Fiberish.VFS;

namespace Podish.Benchmarks;

/// <summary>Bounded, fresh-store native SilkFS comparison including durable writes.</summary>
internal static class SilkFsNativeMatrix
{
    public static int Run(string output)
    {
        const int smallCount = 1024;
        const int bulkMiB = 32;
        var root = Path.GetFullPath(output);
        if (Directory.Exists(root)) throw new IOException("Use a new benchmark output directory.");
        Directory.CreateDirectory(root);

        var results = new List<object>();
        foreach (var (threshold, mode) in new[]
                 {
                     (0, SilkFsPageCacheMode.HostMapped), (4096, SilkFsPageCacheMode.HostMapped),
                     (4096, SilkFsPageCacheMode.Software), (0, SilkFsPageCacheMode.Software)
                 })
        {
            var path = Path.Combine(root, $"{threshold}-{mode}");
            using var memory = new MemoryRuntimeContext();
            var type = new FileSystemType { Name = "silkfs" };
            var options = new SilkFsOptions { RootPath = path, InlineThresholdBytes = threshold, PageCacheMode = mode };
            using var sb = (SilkSuperBlock)new SilkFileSystem(new DeviceNumberManager(), memory)
                .ReadSuper(type, 0, path, options);

            var small = new byte[512];
            var clock = Stopwatch.StartNew();
            for (var i = 0; i < smallCount; i++)
            {
                var file = Create(sb, $"file-{i}");
                using var handle = new LinuxFile(file, FileFlags.O_RDWR, null);
                Check(file.Inode!.WriteFromHost(null, handle, small, 0), small.Length);
                file.Inode.Sync(handle);
            }
            var smallSeconds = clock.Elapsed.TotalSeconds;
            var smallLiveFiles = Directory.EnumerateFiles(options.LiveDataPath, "*.bin").Count();

            var chunk = new byte[64 * 1024];
            Array.Fill(chunk, (byte)0x5A);
            clock.Restart();
            var bulk = Create(sb, "bulk");
            using (var handle = new LinuxFile(bulk, FileFlags.O_RDWR, null))
            {
                for (var offset = 0; offset < bulkMiB * 1024 * 1024; offset += chunk.Length)
                    Check(bulk.Inode!.WriteFromHost(null, handle, chunk, offset), chunk.Length);
                bulk.Inode!.Sync(handle);
            }
            var bulkSeconds = clock.Elapsed.TotalSeconds;
            var row = new
            {
                threshold, mode = mode.ToString(), smallCount, smallSeconds,
                smallFilesPerSecond = smallCount / smallSeconds, smallLiveFiles,
                bulkMiB, bulkSeconds, bulkMiBPerSecond = bulkMiB / bulkSeconds,
                totalLiveFiles = Directory.EnumerateFiles(options.LiveDataPath, "*.bin").Count()
            };
            results.Add(row);
            Console.WriteLine(JsonSerializer.Serialize(row));
        }
        File.WriteAllText(Path.Combine(root, "results.json"),
            JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }

    private static Dentry Create(SilkSuperBlock sb, string name)
    {
        var entry = new Dentry(FsName.FromString(name), null, sb.Root, sb);
        Check(sb.Root.Inode!.Create(entry, 0x1A4, 0, 0), 0);
        return entry;
    }

    private static void Check(int actual, int expected)
    {
        if (actual != expected) throw new IOException($"Expected {expected}, got {actual}.");
    }
}
