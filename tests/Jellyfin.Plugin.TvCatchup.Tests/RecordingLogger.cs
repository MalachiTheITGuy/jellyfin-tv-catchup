using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TvCatchup.Tests;

/// <summary>Captures log entries so tests can assert on what the pipeline actually reported.</summary>
public sealed class RecordingLogger<T> : ILogger<T>
{
    public List<(LogLevel Level, string Message)> Entries { get; } = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter) =>
        Entries.Add((logLevel, formatter(state, exception)));

    /// <summary>True when an entry at the given level contains the fragment.</summary>
    public bool Contains(LogLevel level, string fragment) =>
        Entries.Any(entry => entry.Level == level && entry.Message.Contains(fragment, StringComparison.Ordinal));

    /// <summary>Every captured line, for assertion messages.</summary>
    public string Dump() => string.Join("\n", Entries.Select(entry => $"{entry.Level}: {entry.Message}"));
}
