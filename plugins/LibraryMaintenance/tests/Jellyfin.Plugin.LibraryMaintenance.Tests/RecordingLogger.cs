using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.LibraryMaintenance.Tests;

/// <summary>
/// A logger that keeps each line's level and rendered text, for tests that assert what the plugin logs.
/// </summary>
/// <typeparam name="T">The category.</typeparam>
internal sealed class RecordingLogger<T> : ILogger<T>
{
    private readonly ConcurrentQueue<(LogLevel Level, string Text, Exception? Exception)> _lines = new();

    /// <summary>Gets the lines written so far, in order.</summary>
    public IReadOnlyList<(LogLevel Level, string Text, Exception? Exception)> Lines => _lines.ToList();

    /// <summary>Gets the text of the lines at a level.</summary>
    /// <param name="level">The level.</param>
    /// <returns>The texts.</returns>
    public IReadOnlyList<string> At(LogLevel level) => Lines.Where(l => l.Level == level).Select(l => l.Text).ToList();

    /// <inheritdoc />
    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    /// <inheritdoc />
    public bool IsEnabled(LogLevel logLevel) => true;

    /// <inheritdoc />
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        ArgumentNullException.ThrowIfNull(formatter);
        _lines.Enqueue((logLevel, formatter(state, exception), exception));
    }
}
