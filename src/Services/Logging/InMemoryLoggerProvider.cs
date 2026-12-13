namespace Mendako.Services
{
    [ProviderAlias("InMemory")]
    public sealed class InMemoryLoggerProvider(InMemoryLogStore store) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName)
        {
            return new InMemoryLogger(store, categoryName);
        }

        public void Dispose()
        {
            // Store lifetime is managed by DI container.
        }

        private sealed class InMemoryLogger(InMemoryLogStore store, string categoryName) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull
            {
                return null;
            }

            public bool IsEnabled(LogLevel logLevel)
            {
                return logLevel != LogLevel.None;
            }

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (!IsEnabled(logLevel))
                {
                    return;
                }

                ArgumentNullException.ThrowIfNull(formatter);

                var message = formatter(state, exception);
                if (string.IsNullOrEmpty(message) && exception is null)
                {
                    return;
                }

                store.Add(logLevel, categoryName, eventId.Id, message, exception);
            }
        }
    }
}
