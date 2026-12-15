using System;
using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace VirtoCommerce.OrdersModule.Tests;

/// <summary>A minimal <see cref="ILogger"/> double that records every formatted message - used to assert a
/// static proxy class actually logged something, without pulling in a mocking library's own ILogger quirks.</summary>
internal sealed class LogSpy : ILogger
{
    public ConcurrentQueue<string> Messages { get; } = new();

    public IDisposable BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
        => Messages.Enqueue(formatter(state, exception));
}
