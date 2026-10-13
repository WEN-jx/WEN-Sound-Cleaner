using System.Runtime.CompilerServices;
using System.Text;

namespace WENSoundCleaner.Tests;

/// <summary>
/// 「读源码、做断言」这类测试的公共工具。
///
/// ============================================================
/// 【为什么要共用一份，而不是每个测试各写一份】
/// ============================================================
/// 有几条安全规则没法用行为测出来 —— 它们要守的是「某段代码根本没被写过」：
///   · 全项目不许出现永久删除类的 API（<c>NoPermanentDeleteTests</c>）；
///   · 空文件夹扫描必须是流式的，不许一次性物化整棵树（<c>Stage9Tests</c>）。
///
/// 这些测试都要做同一件麻烦事：把 C# 源码里的注释和字符串字面量剥掉。
/// 剥错了不会报错，只会让断言【悄悄失效】—— 比如把注释里
/// 「不要用 File.Delete」那句当成了真的调用。
///
/// 所以剥注释这件事只有一份实现：一份写错，所有依赖它的测试一起错，
/// 而不是「这一条失效了、那一条还灵」。
/// </summary>
internal static class SourceScanner
{
    /// <summary>
    /// 测试文件自己在仓库里的位置：<c>tests/WENSoundCleaner.Tests/xxx.cs</c>，
    /// 往上两层就是仓库根目录。
    /// </summary>
    public static string RepositoryRoot([CallerFilePath] string thisFile = "")
    {
        var directory = Path.GetDirectoryName(thisFile)
            ?? throw new InvalidOperationException("拿不到测试文件的目录。");

        return Path.GetFullPath(Path.Combine(directory, "..", ".."));
    }

    /// <summary>
    /// 枚举一个目录下的所有 <c>.cs</c> 源码（跳过 bin / obj），按路径排序。
    /// </summary>
    public static IEnumerable<string> EnumerateSourceFiles(string directory) =>
        Directory
            .EnumerateFiles(directory, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains(
                $"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(path => !path.Contains(
                $"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .OrderBy(path => path, StringComparer.Ordinal);

    /// <summary>
    /// 把 C# 源码里的注释全部去掉，只留下真正的代码。
    ///
    /// 【为什么必须做这一步】本项目的注释里到处都在讨论「不要用 File.Delete」
    /// 「不要用 AllDirectories」，直接 grep 源码会把这些说明文字也算成命中 ——
    /// 那这些测试就成了噪声。
    ///
    /// 字符串和字符字面量要原样跳过，否则一个含 "//" 的字符串
    /// （比如 URL）会被当成行注释，把后面的代码整段吃掉。
    /// </summary>
    public static string StripComments(string source)
    {
        var builder = new StringBuilder(source.Length);
        var index = 0;

        while (index < source.Length)
        {
            var current = source[index];
            var next = index + 1 < source.Length ? source[index + 1] : '\0';

            // 行注释：一直吃到行尾
            if (current == '/' && next == '/')
            {
                while (index < source.Length && source[index] != '\n')
                {
                    index++;
                }

                continue;
            }

            // 块注释：吃到 */
            if (current == '/' && next == '*')
            {
                index += 2;

                while (index < source.Length - 1
                       && !(source[index] == '*' && source[index + 1] == '/'))
                {
                    index++;
                }

                index = Math.Min(index + 2, source.Length);

                // 用一个空格顶替，避免把前后两个词粘成一个
                builder.Append(' ');
                continue;
            }

            // 逐字字符串 @"..."
            if (current == '@' && next == '"')
            {
                builder.Append(current).Append(next);
                index += 2;

                while (index < source.Length)
                {
                    if (source[index] == '"')
                    {
                        if (index + 1 < source.Length && source[index + 1] == '"')
                        {
                            builder.Append("\"\"");
                            index += 2;
                            continue;
                        }

                        builder.Append('"');
                        index++;
                        break;
                    }

                    builder.Append(source[index]);
                    index++;
                }

                continue;
            }

            // 普通字符串 "..."
            if (current == '"')
            {
                builder.Append(current);
                index++;

                while (index < source.Length)
                {
                    if (source[index] == '\\' && index + 1 < source.Length)
                    {
                        builder.Append(source[index]).Append(source[index + 1]);
                        index += 2;
                        continue;
                    }

                    if (source[index] == '"')
                    {
                        builder.Append('"');
                        index++;
                        break;
                    }

                    builder.Append(source[index]);
                    index++;
                }

                continue;
            }

            // 字符字面量 '...'
            if (current == '\'')
            {
                builder.Append(current);
                index++;

                while (index < source.Length)
                {
                    if (source[index] == '\\' && index + 1 < source.Length)
                    {
                        builder.Append(source[index]).Append(source[index + 1]);
                        index += 2;
                        continue;
                    }

                    if (source[index] == '\'')
                    {
                        builder.Append('\'');
                        index++;
                        break;
                    }

                    builder.Append(source[index]);
                    index++;
                }

                continue;
            }

            builder.Append(current);
            index++;
        }

        return builder.ToString();
    }
}
