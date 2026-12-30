using System.Text;

namespace WENSoundCleaner.Core.Platform;

/// <summary>
/// 轻量线程安全滚动文件日志（写入 <c>Logs\cleaner.log</c>）。
/// <para>
/// 单文件上限 <see cref="MaxFileBytes"/>（默认 5 MB），最多保留 <see cref="MaxBackupCount"/> 份历史归档；
/// 轮转仅使用 <c>File.Move(..., overwrite: true)</c>，不调用任何永久删除 API；
/// 所有 IO 异常内部兜住，绝不因日志写入失败影响业务主流程。
/// </para>
/// </summary>
public sealed class FilePlatformLogger : IPlatformLogger
{
    public const long DefaultMaxFileBytes = 5 * 1024 * 1024;
    public const int DefaultMaxBackupCount = 3;

    private static readonly UTF8Encoding Utf8NoBom = new(false);

    private readonly string _logFilePath;
    private readonly long _maxFileBytes;
    private readonly int _maxBackupCount;
    private readonly Lock _lock = new();

    public FilePlatformLogger(
        string logsDirectory,
        string fileName = "cleaner.log",
        long maxFileBytes = DefaultMaxFileBytes,
        int maxBackupCount = DefaultMaxBackupCount)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(logsDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);

        LogsDirectory = logsDirectory;
        _logFilePath = Path.Combine(logsDirectory, fileName);
        _maxFileBytes = Math.Max(64 * 1024, maxFileBytes);
        _maxBackupCount = Math.Clamp(maxBackupCount, 1, 10);
    }

    public string LogsDirectory { get; }

    public string LogFilePath => _logFilePath;

    public void Info(string message) => Write("INFO", message, exception: null);

    public void Warn(string message, Exception? exception = null) => Write("WARN", message, exception);

    public void Error(string message, Exception? exception = null) => Write("ERROR", message, exception);

    private void Write(string level, string message, Exception? exception)
    {
        try
        {
            var sb = new StringBuilder(256);
            sb.Append(DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss.fff zzz"));
            sb.Append(" [");
            sb.Append(level);
            sb.Append("] ");
            sb.Append(message);

            if (exception is not null)
            {
                sb.AppendLine();
                sb.Append(exception);
            }

            sb.AppendLine();
            var payload = sb.ToString();

            lock (_lock)
            {
                Directory.CreateDirectory(LogsDirectory);
                RotateIfNeeded();
                File.AppendAllText(_logFilePath, payload, Utf8NoBom);
            }
        }
        catch (Exception)
        {
            // 日志自身不可用时绝不抛出异常打断主流程或崩溃处理路径。
        }
    }

    private void RotateIfNeeded()
    {
        var info = new FileInfo(_logFilePath);
        if (!info.Exists || info.Length < _maxFileBytes)
        {
            return;
        }

        for (var i = _maxBackupCount; i >= 1; i--)
        {
            var dst = GetBackupPath(i);
            var src = i == 1 ? _logFilePath : GetBackupPath(i - 1);
            if (File.Exists(src))
            {
                File.Move(src, dst, overwrite: true);
            }
        }
    }

    private string GetBackupPath(int index)
    {
        var name = Path.GetFileNameWithoutExtension(_logFilePath);
        var ext = Path.GetExtension(_logFilePath);
        return Path.Combine(LogsDirectory, $"{name}.{index}{ext}");
    }
}
