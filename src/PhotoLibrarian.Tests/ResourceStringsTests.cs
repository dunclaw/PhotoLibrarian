// Copyright (c) Duncan Lawler. All Rights Reserved.
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Windows.ApplicationModel.Resources;
using PhotoLibrarian.AccessibilityTests;
using PhotoLibrarian.Services;
using Xunit;

namespace PhotoLibrarian.Tests;

public sealed class ResourceStringsTests
{
    [Fact]
    public void GetReturnsResourceValueAndPreservesMissingKeyException()
    {
        Assert.Equal("Share photos", ResourceStrings.Get("ShareTitle"));
        Assert.Equal("Map provider", ResourceStrings.Get("MapProviderCombo/Header"));
        Assert.False(string.IsNullOrWhiteSpace(ResourceStrings.Get(
            "GridImportButton/[using:Microsoft.UI.Xaml.Automation]AutomationProperties/Name")));
        Assert.Throws<COMException>(() => ResourceStrings.Get("ResourceStringsMissingKeyForTest"));
    }

    [Fact]
    public void EnglishPriFallbackResolvesForAnUnsupportedLanguage()
    {
        var manager = new ResourceManager(Path.Combine(AppContext.BaseDirectory, "PhotoLibrarian.pri"));
        var context = manager.CreateResourceContext();
        context.QualifierValues["Language"] = "ar-SA";

        var candidate = manager.MainResourceMap.GetValue("Resources/MapProviderCombo/Header", context);

        Assert.Equal("Map provider", candidate.ValueAsString);
        Assert.Equal("en-US", candidate.QualifierValues["Language"], ignoreCase: true);
    }

    [Theory]
    [InlineData("SettingsPanel.xaml")]
    [InlineData("ImageGridView.xaml")]
    [InlineData("ManageFoldersDialog.xaml")]
    [InlineData("FolderNavigationPanel.xaml")]
    public void ScopedXamlUidsHaveNonBlankEnglishResourcesInSourceAndPri(string fileName)
    {
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
        string assets = Path.Combine(AppContext.BaseDirectory, "TestAssets");
        var resources = XDocument.Load(Path.Combine(assets, "Resources.resw")).Descendants("data")
            .Select(entry => (Key: (string)entry.Attribute("name")!, Value: entry.Element("value")?.Value))
            .Where(entry => entry.Key.Contains('.'))
            .ToLookup(entry => entry.Key[..entry.Key.IndexOf('.')], StringComparer.Ordinal);
        var uids = XDocument.Load(Path.Combine(assets, fileName)).Root!.DescendantsAndSelf()
            .Attributes(xaml + "Uid").Select(attribute => attribute.Value).Distinct().ToArray();

        Assert.NotEmpty(uids);
        var missing = new List<string>();
        foreach (string uid in uids)
        {
            if (!resources.Contains(uid))
                missing.Add($"{uid}.* (no property resource)");

            foreach (var entry in resources[uid])
            {
                if (string.IsNullOrWhiteSpace(entry.Value))
                {
                    missing.Add($"{entry.Key} (blank value)");
                    continue;
                }

                // MakePri converts property separators but preserves the attached property's namespace.
                string path = Regex.Replace(entry.Key, @"\[[^\]]+\]|\.", match => match.Value == "." ? "/" : match.Value);
                Assert.Equal(entry.Value, ResourceStrings.Get(path));
            }
        }

        Assert.True(missing.Count == 0,
            $"{fileName} is missing English resources: {string.Join(", ", missing)}");
    }

    [Fact]
    public void PseudoExpansionPreservesEscapedBracesAndFormattedArguments()
    {
        const string template = "Checked {{{0,8:N0}}} photos in {1}";
        string expanded = PseudoLocalization.Expand(template);
        string result = string.Format(CultureInfo.InvariantCulture, expanded, 1234, @"C:\Fixture\photos");

        Assert.Contains("{   1,234}", result);
        Assert.Contains(@"C:\Fixture\photos", result);
        Assert.DoesNotContain("Checked", expanded);
        Assert.StartsWith("[", expanded);
        Assert.EndsWith("]", expanded);
        Assert.True(expanded.Length >= template.Length + 5, "Expand visible copy by at least a third.");
    }

    [Fact]
    public void PseudoExpansionPreservesMarkupEntitiesAndAccessKeyMarkers()
    {
        const string markup = "{Binding Path=Name, FallbackValue={x:Null}}";
        const string tag = "<b title=\"a > b\">";
        string expanded = PseudoLocalization.Expand($"{tag}&Open &amp; _Save</b> && __ {markup}");

        Assert.Contains($"{tag}&O", expanded);
        Assert.Contains(" &amp; _S", expanded);
        Assert.Contains($"</b> && __ {markup}", expanded);
        Assert.DoesNotContain("Open", expanded);
        Assert.DoesNotContain("Save", expanded);
        Assert.Equal(markup, PseudoLocalization.Expand(markup));
    }

    [Fact]
    public void FormatUsesCurrentCultureForNumericArguments()
    {
        var previousCulture = CultureInfo.CurrentCulture;
        try
        {
            var culture = CultureInfo.GetCultureInfo("fr-FR");
            CultureInfo.CurrentCulture = culture;

            var importResult = PhotoImportStrings.Format("PhotoImportScanFound", 1234);
            var shareResult = ShareStrings.Format("ShareProgress", 1234, 5678, "photo.jpg");
            var autoTagResult = AutoTagReviewStrings.Format("AutoTagReviewIssuesSummary", 1234);

            Assert.Equal(
                $"Found {1234.ToString("N0", culture)} supported item(s). Select the items to import.",
                importResult);
            Assert.Equal(
                $"Preparing {1234.ToString("N0", culture)} of {5678.ToString("N0", culture)}: photo.jpg",
                shareResult);
            Assert.Equal(
                $"{1234.ToString("N0", culture)} photo(s) need attention. See the messages on each photo.",
                autoTagResult);
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
        }
    }
}
