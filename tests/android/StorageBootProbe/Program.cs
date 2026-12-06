using System.Text;
using Fiberish.Core.Net;
using Podish.Core;

if (args.Length != 2)
    throw new ArgumentException("Usage: StorageBootProbe PREPARED_IMAGE OUTPUT_DIRECTORY");
var image = Path.GetFullPath(args[0]);
var output = Path.GetFullPath(args[1]);
Directory.CreateDirectory(output);

using var context = new PodishContext(new PodishContextOptions { WorkDir = output, LogLevel = "info" });
for (var boot = 1; boot <= 2; boot++)
{
    var session = await context.StartAsync(new PodishRunSpec
    {
        Image = image, FileSystemBackend = "layerfs", Exe = "/init",
        ExeArgs = ["androidboot.hardware=redroid", "androidboot.podish=1", "androidboot.use_memfd=1",
            "androidboot.redroid_gpu_mode=guest"],
        DataVolume = Path.Combine(output, "data") + ":/data",
        MemoryQuotaBytes = 1536L * 1024 * 1024, AndroidBinder = true,
        Interactive = true, Tty = true, AutoRemove = true, NetworkMode = NetworkMode.Private
    });
    var signal = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    var text = new StringBuilder();
    context.SetLogObserver((_, message) =>
    {
        if (!message.Contains("[guest kmsg]")) return;
        lock (text)
        {
            text.AppendLine(message);
            if (message.Contains("PHASE_C_VALIDATION_PASS") || message.Contains("PHASE_C_VALIDATION_FAIL"))
                signal.TrySetResult(text.ToString());
        }
    });
    var run = session.WaitAsync();
    string? report = null;
    try
    {
        var first = await Task.WhenAny(run, signal.Task).WaitAsync(TimeSpan.FromMinutes(5));
        if (first == signal.Task) report = await signal.Task;
        else throw new InvalidOperationException($"Android exited early: {await run}");
    }
    finally
    {
        session.ForceStop();
        await run.WaitAsync(TimeSpan.FromSeconds(30));
        File.WriteAllText(Path.Combine(output, $"boot-{boot}.log"), text.ToString());
    }
    if (report == null || !report.Contains("PHASE_C_VALIDATION_PASS") ||
        !report.Contains(boot == 1 ? "PHASE_C_FIRST_BOOT_OK" : "PHASE_C_REOPEN_OK"))
        throw new InvalidOperationException($"Android storage probe failed on boot {boot}.");
    Console.WriteLine($"ANDROID_STORAGE_BOOT_PASS boot={boot}");
}
