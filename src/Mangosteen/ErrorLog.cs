using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;

namespace Mangosteen;

/// <summary>
/// Keeps the app's own error traces in a small local file, so a problem on a user's computer can
/// be looked into afterwards. Nothing is sent anywhere, and no file exists until an error occurs.
/// </summary>
internal sealed class ErrorLog(string path, long maximumBytes = ErrorLog.DefaultMaximumBytes) : TraceListener
{
    internal const long DefaultMaximumBytes = 512 * 1024;
    private readonly object _gate = new();
    private readonly StringBuilder _pending = new();

    public static string DefaultPath => Path.Combine(StartupDiagnostics.GetDiagnosticsDirectory(), "errors.log");

    /// <summary>The previous log, kept when the current one reaches its size limit.</summary>
    internal string PreviousPath => Path.ChangeExtension(path, ".old.log");

    public static void Install() => Trace.Listeners.Add(new ErrorLog(DefaultPath));

    public override void Write(string? message)
    {
        lock (_gate) _pending.Append(message);
    }

    public override void WriteLine(string? message)
    {
        lock (_gate)
        {
            _pending.Append(message);
            var line = string.Create(
                CultureInfo.InvariantCulture,
                $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz} {_pending}{Environment.NewLine}");
            _pending.Clear();
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                if (File.Exists(path) && new FileInfo(path).Length >= maximumBytes)
                {
                    File.Move(path, PreviousPath, overwrite: true);
                }

                File.AppendAllText(path, line);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                // Tracing this failure would come straight back here.
            }
        }
    }
}
