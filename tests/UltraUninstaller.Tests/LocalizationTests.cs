using System.Globalization;
using UltraUninstaller.Core.Localization;

namespace UltraUninstaller.Tests;

public class LocalizationTests
{
    [Theory]
    [InlineData(1, "1 stavka")]
    [InlineData(21, "21 stavka")]
    [InlineData(2, "2 stavke")]
    [InlineData(4, "4 stavke")]
    [InlineData(23, "23 stavke")]
    [InlineData(0, "0 stavki")]
    [InlineData(5, "5 stavki")]
    [InlineData(11, "11 stavki")]
    [InlineData(12, "12 stavki")]
    [InlineData(14, "14 stavki")]
    [InlineData(25, "25 stavki")]
    public void SerbianPluralRules_FormatCorrectForm(long count, string expected)
    {
        var previous = L.Current;
        try
        {
            L.SetLanguage(AppLanguage.Serbian);
            var actual = L.N(count, "{0} item", "{0} items");
            Assert.Equal(expected, actual);
        }
        finally
        {
            L.SetLanguage(previous);
        }
    }

    [Theory]
    [InlineData("sr-Latn-RS", AppLanguage.Serbian)]
    [InlineData("hr-HR", AppLanguage.Serbian)]
    [InlineData("bs-Latn-BA", AppLanguage.Serbian)]
    [InlineData("en-US", AppLanguage.English)]
    [InlineData("de-DE", AppLanguage.English)]
    public void LanguageSettings_Detect_MapsCultureCorrectly(string cultureName, AppLanguage expected)
    {
        var actual = LanguageSettings.Detect(CultureInfo.GetCultureInfo(cultureName));
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void SerbianStrings_AllPluralEntriesHaveThreePipeSeparatedForms()
    {
        foreach (var (key, value) in SerbianStrings.Map)
        {
            if (value.Contains('|'))
            {
                var parts = value.Split('|');
                Assert.True(parts.Length == 3, $"Plural entry '{key}' should have 3 pipe-separated forms, got {parts.Length}: '{value}'");
            }
        }
    }
}
