using WENSoundCleaner.Core.Audio;

namespace WENSoundCleaner.Tests;

/// <summary>支持的音频格式测试。</summary>
public class AudioFileExtensionsTests
{
    [Fact]
    public void Supported_ContainsTheFiveRequiredFormats()
    {
        var supported = AudioFileExtensions.Supported;

        Assert.Contains(".wav", supported);
        Assert.Contains(".aiff", supported);
        Assert.Contains(".aif", supported);
        Assert.Contains(".flac", supported);
        Assert.Contains(".mp3", supported);
        Assert.Contains(".m4a", supported);
    }

    [Theory]
    [InlineData("a.wav")]
    [InlineData("a.WAV")]
    [InlineData("a.Wav")]
    [InlineData("a.aiff")]
    [InlineData("a.AIF")]
    [InlineData("a.flac")]
    [InlineData("a.FLAC")]
    [InlineData("a.mp3")]
    [InlineData("a.MP3")]
    [InlineData("a.m4a")]
    [InlineData("a.M4A")]
    public void IsSupportedFile_AcceptsSupportedFormatsIgnoringCase(string fileName)
    {
        Assert.True(AudioFileExtensions.IsSupportedFile(@"E:\SFX\" + fileName));
    }

    [Theory]
    [InlineData("a.txt")]
    [InlineData("a.ogg")]
    [InlineData("a.wavx")]
    [InlineData("a")]
    [InlineData("a.mp3.bak")]
    [InlineData("readme.md")]
    public void IsSupportedFile_RejectsUnsupportedFiles(string fileName)
    {
        Assert.False(AudioFileExtensions.IsSupportedFile(@"E:\SFX\" + fileName));
    }

    [Theory]
    [InlineData("wav", ".wav")]
    [InlineData(".WAV", ".wav")]
    [InlineData("  .Wav  ", ".wav")]
    [InlineData("AIFF", ".aiff")]
    [InlineData("", "")]
    public void Normalize_ProducesLowercaseWithDot(string input, string expected)
    {
        Assert.Equal(expected, AudioFileExtensions.Normalize(input));
    }

    [Fact]
    public void IsSupportedFile_ReturnsFalseForEmptyPath()
    {
        Assert.False(AudioFileExtensions.IsSupportedFile(""));
        Assert.False(AudioFileExtensions.IsSupportedFile("   "));
    }
}
