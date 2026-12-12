namespace Podish.Cli;

internal sealed class CliStorage
{
    public CliStorage(string? rootOverride)
    {
        var prefix = rootOverride ?? Environment.GetEnvironmentVariable("PODISH_PREFIX");
        if (string.IsNullOrWhiteSpace(prefix))
        {
            var home = Environment.GetEnvironmentVariable("HOME");
            if (string.IsNullOrWhiteSpace(home))
                home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrWhiteSpace(home))
                throw new InvalidOperationException("Cannot resolve the home directory. Set PODISH_PREFIX or use --root.");
            prefix = Path.Combine(home, ".podish");
        }

        Root = Path.GetFullPath(prefix);
    }

    public string Root { get; }
    public string Containers => Path.Combine(Root, "containers");
    public string OciImages => Path.Combine(Root, "oci", "images");
    public string ExtractedImages => Path.Combine(Root, "images");
    public string Logs => Path.Combine(Root, "logs");
    public string Events => Path.Combine(Root, "events.jsonl");
}
