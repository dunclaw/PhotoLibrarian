// Copyright (c) Duncan Lawler. All Rights Reserved.
using System.Xml.Linq;
using PhotoLibrarian.Services;
using Xunit;

namespace PhotoLibrarian.Tests;

public sealed class OverlayNavigationStateTests
{
    [Theory]
    [InlineData(false, false, false, false, false, false, (int)OverlaySurface.Library)]
    [InlineData(false, false, false, false, false, true, (int)OverlaySurface.Viewer)]
    [InlineData(false, false, false, false, true, true, (int)OverlaySurface.Editor)]
    [InlineData(false, false, false, true, true, true, (int)OverlaySurface.Settings)]
    [InlineData(false, false, true, true, true, true, (int)OverlaySurface.PeopleReview)]
    [InlineData(false, true, true, true, true, true, (int)OverlaySurface.DuplicateReview)]
    [InlineData(true, true, true, true, true, true, (int)OverlaySurface.Comparison)]
    public void Resolve_PreservesOverlayZOrder(
        bool comparison,
        bool duplicates,
        bool people,
        bool settings,
        bool editor,
        bool viewer,
        int expected)
    {
        var actual = OverlayNavigationState.Resolve(
            comparison,
            duplicates,
            people,
            settings,
            editor,
            viewer);

        Assert.Equal((OverlaySurface)expected, actual);
    }

    [Fact]
    public void ContextHelpUsesTheActiveTaskAndFallsBackToHome()
    {
        Assert.Equal(HelpTopic.AddFolder, HelpService.Resolve(OverlaySurface.Library, null, firstUse: true));
        Assert.Equal(HelpTopic.Import, HelpService.Resolve(OverlaySurface.Library, HelpTopic.Import, firstUse: true));
        Assert.Equal(HelpTopic.Find, HelpService.Resolve(OverlaySurface.Library, null, firstUse: false));
        Assert.Equal(HelpTopic.Edit, HelpService.Resolve(OverlaySurface.Editor, HelpTopic.Find, false));
        Assert.Equal(HelpTopic.People, HelpService.Resolve(OverlaySurface.PeopleReview, HelpTopic.Tags, false));
        Assert.Equal(HelpTopic.Recovery, HelpService.Resolve(OverlaySurface.Settings, HelpTopic.Recovery, false));
        Assert.Equal(HelpTopic.Home, HelpService.Resolve(OverlaySurface.Comparison, HelpTopic.Edit, false));
        Assert.Equal(HelpService.GetUri(HelpTopic.Home), HelpService.GetUri((HelpTopic)(-1)));
    }

    [Fact]
    public void EveryHelpTopicHasLocalGuidanceAndAPublicGuideWithoutQueryData()
    {
        var assets = Path.Combine(AppContext.BaseDirectory, "TestAssets");
        var resources = XDocument.Load(Path.Combine(assets, "Resources.resw")).Descendants("data")
            .Where(entry => !string.IsNullOrWhiteSpace(entry.Element("value")?.Value))
            .Select(entry => (string)entry.Attribute("name")!)
            .ToHashSet(StringComparer.Ordinal);
        var destinations = new HashSet<string>(StringComparer.Ordinal);
        foreach (var topic in Enum.GetValues<HelpTopic>())
        {
            Assert.Contains($"Help{topic}Title", resources);
            Assert.Contains($"Help{topic}Text", resources);
            var uri = HelpService.GetUri(topic);
            Assert.Matches(
                @"^https://white-river-0e3c4521e\.4\.azurestaticapps\.net/help/[a-z-]+\.html(#[a-z-]+)?$",
                uri.AbsoluteUri);
            Assert.True(destinations.Add(uri.AbsoluteUri));
            var page = File.ReadAllText(Path.Combine(assets, "help", uri.Segments[^1]));
            if (topic == HelpTopic.Home)
                Assert.Equal("/help/index.html", uri.AbsolutePath);
            else
            {
                Assert.NotEmpty(uri.Fragment);
                Assert.Contains($"<h2 id=\"{uri.Fragment[1..]}\">", page);
            }
        }
    }

    [Fact]
    public void MainWindow_OverlaysRetainTheirSurfaceSpecificLayouts()
    {
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var controls = XDocument.Load(Path.Combine(
                AppContext.BaseDirectory,
                "TestAssets",
                "MainWindow.xaml"))
            .Descendants()
            .ToList();

        var viewer = controls.Single(element =>
            (string?)element.Attribute(x + "Name") == "ViewerOverlay");
        Assert.Equal("2", (string?)viewer.Parent?.Attribute("Grid.Column"));

        var editor = controls.Single(element =>
            (string?)element.Attribute(x + "Name") == "EditorOverlay");
        Assert.Equal("1", (string?)editor.Attribute("Grid.Row"));

        var settings = controls.Single(element =>
            (string?)element.Attribute(x + "Name") == "SettingsOverlay");
        Assert.Equal("0", (string?)settings.Attribute("Grid.Row"));
        Assert.Equal("2", (string?)settings.Attribute("Grid.RowSpan"));
        var settingsPanel = Assert.Single(settings.Elements());
        Assert.Equal("SettingsPanel", settingsPanel.Name.LocalName);

        foreach (var name in new[] { "PeopleReviewOverlay", "DuplicateReviewOverlay" })
        {
            var overlay = controls.Single(element =>
                (string?)element.Attribute(x + "Name") == name);
            Assert.Equal("0", (string?)overlay.Attribute("Grid.Row"));
            Assert.Equal("2", (string?)overlay.Attribute("Grid.RowSpan"));
        }

        var comparison = controls.Single(element =>
            (string?)element.Attribute(x + "Name") == "ComparisonOverlay");
        Assert.Equal("4", (string?)comparison.Attribute("Grid.RowSpan"));
    }

    [Fact]
    public void OverlayFocusTargets_ArePresentAndUsedByTheHost()
    {
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var assets = Path.Combine(AppContext.BaseDirectory, "TestAssets");
        var mainWindow = XDocument.Load(Path.Combine(assets, "MainWindow.xaml"));
        var settings = XDocument.Load(Path.Combine(assets, "SettingsPanel.xaml"));
        var people = XDocument.Load(Path.Combine(assets, "PeopleReviewView.xaml"));
        var duplicates = XDocument.Load(Path.Combine(assets, "DuplicateReviewView.xaml"));
        var hostCode = File.ReadAllText(Path.Combine(assets, "MainWindow.xaml.cs"));

        Assert.Equal("Cycle", (string?)settings.Root?.Attribute("TabFocusNavigation"));
        AssertNamedElement(settings, x, "CloseSettingsButton");
        AssertNamedElement(people, x, "ModeSelector");
        AssertNamedElement(duplicates, x, "ScanButton");
        AssertNamedElement(mainWindow, x, "PeopleReviewPanel");
        AssertNamedElement(mainWindow, x, "DuplicateReviewPanel");
        Assert.Contains("SettingsPanel.FocusInitialControl()", hostCode);
        Assert.Contains("case OverlaySurface.Settings when IsWithin(GetFocusedElement(), SettingsPanel):", hostCode);
        Assert.Contains("PeopleReviewPanel.FocusInitialControl()", hostCode);
        Assert.Contains("DuplicateReviewPanel.FocusInitialControl()", hostCode);
    }

    private static void AssertNamedElement(XDocument document, XNamespace x, string name) =>
        Assert.Contains(document.Descendants(), element =>
            (string?)element.Attribute(x + "Name") == name);
}
