using System.Globalization;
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
}
