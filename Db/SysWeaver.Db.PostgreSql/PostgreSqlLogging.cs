using System;
using Microsoft.Extensions.Logging;

namespace SysWeaver.Db.PostgreSql
{
    /// <summary>
    /// Bridges the Npgsql logging (Microsoft.Extensions.Logging) to the SysWeaver message host: Information and above only (Npgsql logs every
    /// command at Debug, the statement log of the layer owns that), parameter values are never logged by Npgsql unless enabled, and the layer never enables it.
    /// </summary>
    internal sealed class PostgreSqlLogging : ILoggerFactory
    {
        public PostgreSqlLogging(IMessageHost host) => Host = host;

        readonly IMessageHost Host;

        public ILogger CreateLogger(String categoryName) => new Logger(Host, categoryName);

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }

        sealed class Logger : ILogger
        {
            public Logger(IMessageHost host, String category)
            {
                Host = host;
                Category = category;
            }

            readonly IMessageHost Host;
            readonly String Category;

            public IDisposable BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information && logLevel != LogLevel.None;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, String> formatter)
            {
                if (!IsEnabled(logLevel))
                    return;
                var text = String.Concat("Npgsql: ", formatter(state, exception));
                var level = logLevel switch
                {
                    LogLevel.Information => MessageLevels.Info,
                    LogLevel.Warning => MessageLevels.Warning,
                    _ => MessageLevels.Error,
                };
                if (exception == null)
                    Host.AddMessage(text, level);
                else
                    Host.AddMessage(text, exception, level);
            }

#if DEBUG
            /// <summary>
            /// Debug only: the Npgsql category this logger writes for
            /// </summary>
            public override String ToString() => String.Concat("Npgsql logger ", Category);
#endif//DEBUG
        }

#if DEBUG
        /// <summary>
        /// Debug only: what this factory feeds
        /// </summary>
        public override String ToString() => String.Concat("Npgsql log bridge to ", Host?.GetType().Name);
#endif//DEBUG
    }
}
