using System.IO;
using System.Text;

namespace ClipFox.App.Infrastructure;

/// <summary>
/// Minimal file logger in %LOCALAPPDATA%\ClipFox\logs (7 days kept). Never pass clip contents, passwords,
/// passphrases or file names of copied files: log event names, counts, sizes and exception types only.
/// </summary>
internal static class Log
{
    private static readonly object Gate = new();
    private static string? _file;
    private static bool _disabled;

    /// <summary>G7 R6: file logging is opt-in (UiSettings.DiagnosticLogging, off by default). Off: no log line and no
    /// crash report is written to disk.</summary>
    public static bool FileLogging { get; private set; }
    public static void SetFileLogging(bool on) => FileLogging = on;

    public static void Init()
    {
        try
        {
            Directory.CreateDirectory(Paths.LogDir);
            _file = Path.Combine(Paths.LogDir, $"clipfox-{DateTime.Now:yyyyMMdd}.log");
            foreach (var old in Directory.EnumerateFiles(Paths.LogDir, "clipfox-*.log"))
            {
                try { if (File.GetLastWriteTime(old) < DateTime.Now.AddDays(-7)) File.Delete(old); } catch { }
            }
            foreach (var old in Directory.EnumerateFiles(Paths.LogDir, "crash-*.txt"))
            {
                try { if (File.GetLastWriteTime(old) < DateTime.Now.AddDays(-30)) File.Delete(old); } catch { }
            }
        }
        catch { _disabled = true; }
    }

    /// <summary>Self-test and other headless runs keep the log off so they leave no state behind.</summary>
    public static void Disable() => _disabled = true;

    public static void Info(string message) => Write("INFO", message);
    public static void Warn(string message) => Write("WARN", message);
    public static void Error(string message, Exception? ex = null) =>
        Write("ERROR", ex is null ? message : $"{message}: {LogRedact.ExceptionForLog(ex)}"); // G7 R1: type chain + HResult, never ex.Message

    private static void Write(string level, string message)
    {
        if (_disabled || _file is null || !FileLogging) return;
        try
        {
            lock (Gate)
            {
                // G7 R3: belt and braces - every line is redacted (paths, URLs, e-mail, file/exe names, custom format names).
                File.AppendAllText(_file, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {LogRedact.Text(message)}{Environment.NewLine}", Encoding.UTF8);
            }
        }
        catch { /* logging must never throw */ }
    }

    /// <summary>Writes a crash report (exception chain with stack traces, no clip data) and returns its path.</summary>
    public static string? WriteCrash(string source, Exception? ex)
    {
        if (!FileLogging) return null;
        try
        {
            Directory.CreateDirectory(Paths.LogDir);
            var path = Path.Combine(Paths.LogDir, $"crash-{DateTime.Now:yyyyMMdd-HHmmss}.txt");
            var sb = new StringBuilder();
            sb.AppendLine($"ClipFox {typeof(Log).Assembly.GetName().Version} crash ({source})");
            sb.AppendLine($"Time: {DateTimeOffset.Now:O}");
            sb.AppendLine($"OS: {Environment.OSVersion} {(Environment.Is64BitProcess ? "64-bit" : "32-bit")} {System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture}");
            sb.AppendLine($".NET: {Environment.Version}");
            sb.AppendLine();
            sb.AppendLine(LogRedact.CrashText(ex)); // G7 R2: type chain + HResult + method frames; no message text, no file paths
            File.WriteAllText(path, sb.ToString(), Encoding.UTF8);
            Error($"Crash ({source}) written to {Path.GetFileName(path)}", ex);
            return path;
        }
        catch { return null; }
    }
}
