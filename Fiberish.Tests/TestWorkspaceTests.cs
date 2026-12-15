using Xunit;

namespace Fiberish.Tests;

public sealed class TestWorkspaceTests
{
    [Fact]
    public async Task InFlightWriteSurvivesRestoringStandardError()
    {
        // Model a thread preempted between fetching Console.Error and
        // invoking WriteLine. It must not observe a disposed StringWriter.
        var writer = await TestWorkspace.RedirectConsoleErrorAsync(_ => Task.FromResult(Console.Error));
        writer.WriteLine("late callback");
    }
}
