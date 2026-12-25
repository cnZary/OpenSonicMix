using System.Globalization;
using System.Text.RegularExpressions;
using SonicCube.Tray.Localization;

namespace SonicCube.Protocol.Tests;

[TestClass]
public sealed class TrayStringsTests
{
    [TestMethod]
    [DataRow((ushort)0x0804, "zh")] // zh-CN
    [DataRow((ushort)0x0404, "zh")] // zh-TW
    [DataRow((ushort)0x0C04, "zh")] // zh-HK
    [DataRow((ushort)0x0409, "en")] // en-US
    [DataRow((ushort)0x0411, "en")] // ja-JP
    [DataRow((ushort)0x0000, "en")]
    public void LanguageId_MapsEveryChineseVariantToChinese(ushort languageId, string expected) =>
        Assert.AreEqual(expected, TrayStrings.FromLanguageId(languageId));

    [TestMethod]
    public void AutoLanguage_DoesNotDependOnDotNetCulture()
    {
        // The published Tray always runs with the invariant culture, so the result must not follow it.
        var original = CultureInfo.CurrentUICulture;
        try
        {
            var detected = new[] { CultureInfo.InvariantCulture, new CultureInfo("en-US"), new CultureInfo("zh-CN") }
                .Select(culture =>
                {
                    CultureInfo.CurrentUICulture = culture;
                    return TrayStrings.Resolve("auto");
                })
                .Distinct().ToArray();
            Assert.HasCount(1, detected);
        }
        finally { CultureInfo.CurrentUICulture = original; }
    }

    [TestMethod]
    public void ExplicitLanguage_OverridesTheSystemLanguage()
    {
        Assert.AreEqual("zh", TrayStrings.Resolve("zh-CN"));
        Assert.AreEqual("en", TrayStrings.Resolve("en-US"));
    }

    [TestMethod]
    [DataRow("not_found", TrayStrings.Key.ErrNotFound)]
    [DataRow("open_failed", TrayStrings.Key.ErrOpenFailedHint)]
    [DataRow("timeout", TrayStrings.Key.ErrTimeout)]
    [DataRow("verify", TrayStrings.Key.ErrVerify)]
    [DataRow("error", TrayStrings.Key.ErrDevice)]
    [DataRow("unknown", TrayStrings.Key.ErrDevice)]
    [DataRow(null, TrayStrings.Key.ErrDevice)]
    public void EveryErrorCode_HasATranslatedExplanation(string? errorCode, TrayStrings.Key expected) =>
        Assert.AreEqual(expected, TrayStrings.ErrorMessage(errorCode));

    [TestMethod]
    public void EveryText_IsTranslatedAndFitsIntoANotification()
    {
        foreach (var key in Enum.GetValues<TrayStrings.Key>())
        {
            string english = TrayStrings.Get(key, "en"), chinese = TrayStrings.Get(key, "zh");
            Assert.IsFalse(Regex.IsMatch(english, @"\p{IsCJKUnifiedIdeographs}|[\uFF00-\uFFEF]"), $"{key}: {english}");
            foreach (string text in new[] { english, chinese })
                Assert.IsTrue(text.Length is > 0 and <= 255, $"{key}: {text}"); // Windows cuts off longer ones.
        }
    }
}
