using System;
using Microsoft.Extensions.Logging;

namespace SysWeaver.Db.MySql
{
    /// <summary>
    /// MySqlConnector's logging (Microsoft.Extensions.Logging) into the Database's IMessageHost: Warning and above only (the connector logs every
    /// pool operation at Debug / Trace). MySqlConnector never logs passwords (connection strings are logged without them).
    /// </summary>
    internal sealed class MySqlLogBridge : ILoggerFactory
    {
        public MySqlLogBridge(IMessageHost host) => Host = host;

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
                Prefix = String.Concat("[", category ?? "MySqlConnector", "] ");
            }

            readonly IMessageHost Host;
            readonly String Prefix;

            public IDisposable BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning && logLevel != LogLevel.None;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, String> formatter)
            {
                if (!IsEnabled(logLevel))
                    return;
                var text = String.Concat(Prefix, formatter == null ? state?.ToString() : formatter(state, exception));
                var level = logLevel >= LogLevel.Error ? MessageLevels.Error : MessageLevels.Warning;
                if (exception != null)
                    Host.AddMessage(text, exception, level);
                else
                    Host.AddMessage(text, level);
            }
        }

#if DEBUG
        public override String ToString() => "MySqlConnector log -> IMessageHost (Warning and above)";
#endif//DEBUG
    }
}
