namespace WENSoundCleaner.Core.Audio;

/// <summary>
/// 本项目支持的音频格式。
///
/// V1 只支持这几种。扩展名一律按「小写 + 带点」的形式处理，
/// 例如 .WAV 和 .wav 会被看成同一种格式。
/// </summary>
public static class AudioFileExtensions
{
    public const string Wav = ".wav";
    public const string Aiff = ".aiff";
    public const string Aif = ".aif";
    public const string Flac = ".flac";
    public const string Mp3 = ".mp3";
    public const string M4a = ".m4a";

    /// <summary>全部支持的扩展名（小写、带点）。</summary>
    public static IReadOnlyList<string> Supported { get; } =
        [Wav, Aiff, Aif, Flac, Mp3, M4a];

    private static readonly HashSet<string> SupportedSet =
        new(Supported, StringComparer.OrdinalIgnoreCase);

    /// <summary>把扩展名统一成小写带点的形式。传入 ".WAV"、"WAV"、"wav" 都会得到 ".wav"。</summary>
    public static string Normalize(string extension)
    {
        if (string.IsNullOrWhiteSpace(extension))
        {
            return string.Empty;
        }

        var trimmed = extension.Trim();
        if (!trimmed.StartsWith('.'))
        {
            trimmed = "." + trimmed;
        }

        return trimmed.ToLowerInvariant();
    }

    /// <summary>判断这个扩展名是否被支持（忽略大小写）。</summary>
    public static bool IsSupportedExtension(string extension)
    {
        var normalized = Normalize(extension);
        return normalized.Length > 0 && SupportedSet.Contains(normalized);
    }

    /// <summary>判断这个文件路径是否是支持的音频文件。</summary>
    public static bool IsSupportedFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return false;
        }

        return IsSupportedExtension(Path.GetExtension(filePath));
    }
}
