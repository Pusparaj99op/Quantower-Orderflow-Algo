// LucidGoldFlowScalper — Strategy Logger
// Thread-safe structured file logger writing pipe-delimited log entries.
// All strategy activity is recorded for audit trail and debugging.

#nullable enable

using System;
using System.IO;
using System.Text.Json;

namespace LucidGoldFlowScalper
{
    /// <summary>
    /// Log severity levels for the strategy logger.
    /// </summary>
    public enum LogLevel
    {
        /// <summary>Finest-grained diagnostic output (every tick, every DOM update).</summary>
        TRACE,
        /// <summary>Detailed diagnostic output (footprint bars, swing points, delta values).</summary>
        DEBUG,
        /// <summary>Normal operational events (state transitions, signals, orders).</summary>
        INFO,
        /// <summary>Potentially harmful situations that do not stop trading (score miss, near limit).</summary>
        WARN,
        /// <summary>Error events that impair operation (order rejection, exception, DOM gap).</summary>
        ERROR,
        /// <summary>Severe events that require immediate attention (emergency shutdown, CB trigger).</summary>
        CRITICAL
    }

    /// <summary>
    /// Thread-safe structured file logger for the LucidGoldFlowScalper strategy.
    /// Writes pipe-delimited log entries to a dated file in C:\QuantowerLogs\.
    /// Format: {timestamp}|{level}|{state}|{message}|{context_json}
    /// </summary>
    public sealed class StrategyLogger : IDisposable
    {
        // ── State ────────────────────────────────────────────────────────────
        private readonly object _lock = new();
        private StreamWriter? _writer;
        private string _currentState = "INIT";
        private readonly bool _verbose;
        private readonly string _filePath;
        private bool _disposed = false;

        // ── JSON serializer options (reused, no per-call allocation) ─────────
        private static readonly JsonSerializerOptions _jsonOptions = new()
        {
            WriteIndented = false
        };

        // ── Constructor ───────────────────────────────────────────────────────

        /// <summary>
        /// Creates a new StrategyLogger. Opens (or appends to) the log file for today's date.
        /// </summary>
        /// <param name="strategyName">Name of the strategy, used only in startup banner.</param>
        /// <param name="verbose">When true, DEBUG and TRACE entries are written. False suppresses them.</param>
        public StrategyLogger(string strategyName, bool verbose)
        {
            _verbose = verbose;

            // Ensure log directory exists
            if (!Directory.Exists(StrategyParameters.LOG_DIRECTORY))
            {
                Directory.CreateDirectory(StrategyParameters.LOG_DIRECTORY);
            }

            string dateStamp = DateTime.Now.ToString("yyyy-MM-dd");
            _filePath = Path.Combine(
                StrategyParameters.LOG_DIRECTORY,
                $"{StrategyParameters.LOG_FILE_PREFIX}_{dateStamp}.log");

            try
            {
                // Append to existing file (supports strategy restarts within the same day)
                _writer = new StreamWriter(_filePath, append: true)
                {
                    AutoFlush = true
                };

                // Write session separator on first open
                _writer.WriteLine($"# ── {strategyName} session started {DateTime.UtcNow:O} (verbose={verbose}) ──");
            }
            catch (Exception ex)
            {
                // If we cannot open the log file, write to console as fallback
                Console.Error.WriteLine($"[LucidLogger] WARN: Cannot open log file '{_filePath}': {ex.Message}");
                _writer = null;
            }
        }

        // ── State ─────────────────────────────────────────────────────────────

        /// <summary>
        /// Updates the current strategy state label used in every subsequent log entry.
        /// </summary>
        /// <param name="state">State name string (e.g., "Ready", "InTrade", "Shutdown").</param>
        public void SetState(string state)
        {
            lock (_lock)
            {
                _currentState = state ?? "UNKNOWN";
            }
        }

        // ── Core logging method ───────────────────────────────────────────────

        /// <summary>
        /// Writes a structured log entry. Thread-safe.
        /// </summary>
        /// <param name="level">Severity level of this entry.</param>
        /// <param name="message">Human-readable message.</param>
        /// <param name="context">Optional object serialized to JSON for the context column. Use anonymous types.</param>
        public void Log(LogLevel level, string message, object? context = null)
        {
            // Suppress DEBUG/TRACE when not in verbose mode (hot-path fast exit)
            if (!_verbose && (level == LogLevel.DEBUG || level == LogLevel.TRACE))
                return;

            string timestamp = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss.fff");
            string state;

            lock (_lock)
            {
                state = _currentState;
            }

            string contextJson = string.Empty;
            if (context != null)
            {
                try
                {
                    contextJson = JsonSerializer.Serialize(context, _jsonOptions);
                }
                catch
                {
                    contextJson = context.ToString() ?? string.Empty;
                }
            }

            // Sanitize message — replace any pipe characters to preserve format
            string safeMessage = message?.Replace('|', '¦') ?? string.Empty;

            string line = $"{timestamp}|{level}|{state}|{safeMessage}|{contextJson}";

            lock (_lock)
            {
                try
                {
                    _writer?.WriteLine(line);

                    // Also echo WARN and above to stderr for operator visibility
                    if (level >= LogLevel.WARN)
                        Console.Error.WriteLine(line);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[LucidLogger] Failed to write log: {ex.Message}");
                }
            }
        }

        // ── Convenience overloads ─────────────────────────────────────────────

        /// <summary>Logs an INFO-level entry.</summary>
        public void Info(string message, object? context = null)
            => Log(LogLevel.INFO, message, context);

        /// <summary>Logs a WARN-level entry.</summary>
        public void Warn(string message, object? context = null)
            => Log(LogLevel.WARN, message, context);

        /// <summary>Logs an ERROR-level entry.</summary>
        public void Error(string message, object? context = null)
            => Log(LogLevel.ERROR, message, context);

        /// <summary>Logs a CRITICAL-level entry.</summary>
        public void Critical(string message, object? context = null)
            => Log(LogLevel.CRITICAL, message, context);

        /// <summary>Logs a DEBUG-level entry (only written when VerboseLogging is true).</summary>
        public void Debug(string message, object? context = null)
            => Log(LogLevel.DEBUG, message, context);

        /// <summary>Logs a TRACE-level entry (only written when VerboseLogging is true).</summary>
        public void Trace(string message, object? context = null)
            => Log(LogLevel.TRACE, message, context);

        // ── Exception helper ──────────────────────────────────────────────────

        /// <summary>
        /// Logs a full exception with stack trace at ERROR level.
        /// </summary>
        /// <param name="context">Description of what was happening when the exception occurred.</param>
        /// <param name="ex">The exception to log.</param>
        public void LogException(string context, Exception ex)
        {
            Log(LogLevel.ERROR, $"{context}: {ex.GetType().Name}: {ex.Message}",
                new { stackTrace = ex.StackTrace, innerMessage = ex.InnerException?.Message });
        }

        // ── File management ───────────────────────────────────────────────────

        /// <summary>
        /// Flushes any buffered log data to disk. Call before shutdown.
        /// </summary>
        public void Flush()
        {
            lock (_lock)
            {
                try { _writer?.Flush(); }
                catch { /* best effort */ }
            }
        }

        /// <summary>Returns the full path of the current log file.</summary>
        public string LogFilePath => _filePath;

        // ── IDisposable ───────────────────────────────────────────────────────

        /// <summary>Flushes and closes the log file.</summary>
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            lock (_lock)
            {
                try
                {
                    _writer?.Flush();
                    _writer?.Dispose();
                    _writer = null;
                }
                catch { /* best effort */ }
            }
        }
    }
}
