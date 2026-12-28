using WowzaSample.Services;

using Xunit;

namespace WowzaSample.Tests.Services;

/// <summary>R4 i18n: the code-first dictionary + language resolution.</summary>
public class UiTextTests
{
    [Fact]
    public void DefaultsToEnglish_AndFallsBackPerKey()
    {
        var saved = UiText.Lang;
        try
        {
            UiText.Lang = UiText.DefaultLang;
            Assert.Equal("Hang Up", UiText.T("ui_hangup"));
            Assert.Equal("Calling Bob...", UiText.F("status_calling", "Bob"));
            Assert.Equal("no_such_key", UiText.T("no_such_key"));
        }
        finally
        {
            UiText.Lang = saved;
        }
    }

    [Fact]
    public void Chinese_CoversTheEnglishKeys()
    {
        var saved = UiText.Lang;
        try
        {
            UiText.Lang = "zh";
            Assert.Equal("挂断", UiText.T("ui_hangup"));
            Assert.Equal("正在呼叫 Bob…", UiText.F("status_calling", "Bob"));
            Assert.Equal("已断开", UiText.T("status_disconnected"));
        }
        finally
        {
            UiText.Lang = saved;
        }
    }

    [Theory]
    [InlineData(null, null, "en")]
    [InlineData(null, "zh-CN,zh;q=0.9", "zh")]
    [InlineData(null, "fr-FR", "en")]
    [InlineData("zh", "en-US", "zh")]
    [InlineData("auto", "zh-TW", "zh")]
    [InlineData("EN", null, "en")]
    public void Normalize_ResolvesConfigThenAcceptLanguage(string? configured, string? accept, string expected)
        => Assert.Equal(expected, UiText.Normalize(configured, accept));
}
