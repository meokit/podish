using Microsoft.Extensions.Logging;
using Xunit;

namespace Fiberish.Tests.Core;

public sealed class DeferredLoggingTests
{
    [Theory]
    [InlineData(LogLevel.Trace)]
    [InlineData(LogLevel.Debug)]
    [InlineData(LogLevel.Information)]
    [InlineData(LogLevel.Warning)]
    [InlineData(LogLevel.Error)]
    [InlineData(LogLevel.Critical)]
    public void DisabledArgumentsAreNotEvaluated(LogLevel level)
    {
        var logger = new RecordingLogger(LogLevel.None);
        int evaluations = 0;
        int Value() => ++evaluations;
        switch (level)
        {
            case LogLevel.Trace: logger.LogTraceDeferred("{Value}", $"{Value()}"); break;
            case LogLevel.Debug: logger.LogDebugDeferred("{Value}", $"{Value()}"); break;
            case LogLevel.Information: logger.LogInformationDeferred("{Value}", $"{Value()}"); break;
            case LogLevel.Warning: logger.LogWarningDeferred("{Value}", $"{Value()}"); break;
            case LogLevel.Error: logger.LogErrorDeferred("{Value}", $"{Value()}"); break;
            case LogLevel.Critical: logger.LogCriticalDeferred("{Value}", $"{Value()}"); break;
        }
        logger.LogDeferred(level, "{Value}", $"{Value()}");
        Assert.Equal(0, evaluations);
        Assert.Empty(logger.Entries);
    }

    [Fact]
    public void DisabledArgumentsDoNotAllocateOrBox()
    {
        var logger = new RecordingLogger(LogLevel.None);
        logger.LogDebugDeferred("{Value}", $"{1}"); // warm up
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10000; i++)
            logger.LogDebugDeferred("{Value} {Other}", $"{i}{i + 1}");
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public void EnabledCallPreservesTemplateFormattingFieldsAndException()
    {
        var original = new RecordingLogger(LogLevel.Trace);
        var deferred = new RecordingLogger(LogLevel.Trace);
        var error = new InvalidOperationException("sample");
        const string template = "{{literal}} {Hex:X8} {Name,-8} {Null} {Array}";
        var array = new[] { 1, 2 };
        original.LogDebug(error, template, 42, "hi", null, array);
        int count = 0;
        int Value() { count++; return 42; }
        deferred.LogDebugDeferred(error, template, $"{Value()}{"hi"}{(object?)null}{array}");
        Assert.Equal(1, count);
        Assert.Equal(original.Entries.Single().Text, deferred.Entries.Single().Text);
        Assert.Equal(original.Entries.Single().Fields, deferred.Entries.Single().Fields);
        Assert.Same(error, deferred.Entries.Single().Exception);
        Assert.Equal(LogLevel.Debug, deferred.Entries.Single().Level);
    }

    [Fact]
    public void ArgumentsEvaluateInOrderAndReceiverOnce()
    {
        var logger = new RecordingLogger(LogLevel.Trace);
        var order = new List<int>();
        ILogger Receiver() { order.Add(0); return logger; }
        int Value(int value) { order.Add(value); return value; }
        Receiver().LogInformationDeferred("{A} {B}", $"{Value(1)}{Value(2)}");
        Assert.Equal(new[] { 0, 1, 2 }, order);
        ILogger? missing = null;
        missing?.LogInformationDeferred("{A}", $"{Value(3)}");
        Assert.Equal(new[] { 0, 1, 2 }, order);
    }

    private sealed class RecordingLogger(LogLevel minimum) : ILogger
    {
        public readonly List<Entry> Entries = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => level >= minimum && level != LogLevel.None;
        public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Entries.Add(new(level, formatter(state, exception), exception,
                ((IEnumerable<KeyValuePair<string, object?>>)(object)state!).ToArray()));
        }
    }

    private sealed record Entry(LogLevel Level, string Text, Exception? Exception,
        KeyValuePair<string, object?>[] Fields);
}
