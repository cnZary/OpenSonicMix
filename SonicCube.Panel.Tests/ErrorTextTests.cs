using System.Globalization;
using System.Resources;
using System.Text.RegularExpressions;
using SonicCube.Panel.Localization;

namespace SonicCube.Panel.Tests;

[TestClass]
public sealed class ErrorTextTests
{
    /// <summary>Without a text of its own, a code would only be shown as "An error occurred".</summary>
    [TestMethod]
    [DataRow("not_found")]
    [DataRow("open_failed")]
    [DataRow("timeout")]
    [DataRow("verify")]
    [DataRow("error")]
    [DataRow("settings_save")]
    [DataRow("autostart")]
    public void EveryErrorFromTheTray_HasATextInBothLanguages(string code)
    {
        var texts = new ResourceManager("SonicCube.Panel.Localization.Strings", typeof(Loc).Assembly);
        string? english = texts.GetString("Err_" + code, new CultureInfo("en-US"));
        string? chinese = texts.GetString("Err_" + code, new CultureInfo("zh-CN"));
        Assert.IsNotNull(english);
        Assert.IsNotNull(chinese);
        Assert.IsFalse(Regex.IsMatch(english, @"\p{IsCJKUnifiedIdeographs}"), english);
        Assert.IsTrue(Regex.IsMatch(chinese, @"\p{IsCJKUnifiedIdeographs}"), chinese);
    }
}
