namespace WENSoundCleaner.App.ViewModels;

/// <summary>
/// 把字节数格式化成人类可读的大小（B / KB / MB / GB / TB）。
///
/// 抽成公共类是因为文件列表和重复组列表都要用，
/// 两边各写一份格式化逻辑迟早会出现「同一个大小在两处显示不一样」。
/// </summary>
internal static class SizeText
{
    private static readonly string[] Units = ["B", "KB", "MB", "GB", "TB"];

    public static string Format(long bytes)
    {
        double value = bytes;
        var unit = 0;

        while (value >= 1024 && unit < Units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0 ? $"{bytes} B" : $"{value:0.##} {Units[unit]}";
    }
}
