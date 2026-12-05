using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace CodeWalker
{
    public enum AppLogLevel
    {
        Error = 0,
        Warn = 1,
        Info = 2,
        Debug = 3
    }

    public static class AppLogger
    {
        private static readonly object sinkLock = new object();
        private static Action<string> consoleSink;

        public static bool IsConsoleOpen => consoleSink != null;
        public static bool IsDebugEnabled => IsEnabled(AppLogLevel.Debug);

        public static bool IsEnabled(AppLogLevel level)
        {
            return consoleSink != null;
        }

        public static void AttachConsole(Action<string> sink)
        {
            if (sink == null) return;

            lock (sinkLock)
            {
                consoleSink = sink;
            }
        }

        public static void DetachConsole(Action<string> sink)
        {
            lock (sinkLock)
            {
                if ((sink == null) || ReferenceEquals(consoleSink, sink))
                {
                    consoleSink = null;
                }
            }
        }

        public static void Error(string category, string message, Exception exception = null, string context = null)
        {
            Log(AppLogLevel.Error, category, message, exception, context);
        }

        public static void Warn(string category, string message, Exception exception = null, string context = null)
        {
            Log(AppLogLevel.Warn, category, message, exception, context);
        }

        public static void Info(string category, string message, string context = null)
        {
            Log(AppLogLevel.Info, category, message, null, context);
        }

        public static void Debug(string category, string message, string context = null)
        {
            Log(AppLogLevel.Debug, category, message, null, context);
        }

        public static void Debug(string category, Func<string> messageFactory)
        {
            if (!IsDebugEnabled || messageFactory == null) return;
            Log(AppLogLevel.Debug, category, messageFactory(), null, null);
        }

        public static void Log(AppLogLevel level, string category, string message, Exception exception = null, string context = null)
        {
            var sink = consoleSink;
            if (sink == null) return;

            try
            {
                var line = FormatLine(level, category, message, exception, context);
                System.Diagnostics.Debug.WriteLine(line);
                sink(line);
            }
            catch
            {
            }
        }

        private static string FormatLine(AppLogLevel level, string category, string message, Exception exception, string context)
        {
            var builder = new StringBuilder(256);
            builder.Append('[').Append(DateTime.Now.ToString("HH:mm:ss.fff")).Append("] ");
            builder.Append('[').Append(level.ToString().ToUpperInvariant()).Append(']');

            if (!string.IsNullOrWhiteSpace(category))
            {
                builder.Append(" [").Append(category.Trim()).Append(']');
            }

            if (!string.IsNullOrWhiteSpace(message))
            {
                builder.Append(' ').Append(message.Trim());
            }

            if (!string.IsNullOrWhiteSpace(context))
            {
                builder.Append(" | ").Append(context.Trim());
            }

            if (exception != null)
            {
                AppendException(builder, exception);
            }

            return builder.ToString();
        }

        private static void AppendException(StringBuilder builder, Exception exception)
        {
            builder.Append(" | exception=").Append(exception.GetType().FullName);
            if (!string.IsNullOrWhiteSpace(exception.Message))
            {
                builder.Append(": ").Append(exception.Message);
            }

            builder.Append(" | hresult=0x").Append(exception.HResult.ToString("X8"));

            if (exception is Win32Exception win32Exception)
            {
                builder.Append(" | win32=").Append(win32Exception.NativeErrorCode);
            }

            if (!string.IsNullOrWhiteSpace(exception.StackTrace))
            {
                builder.Append(" | stack=").Append(exception.StackTrace);
            }
        }
    }
}
