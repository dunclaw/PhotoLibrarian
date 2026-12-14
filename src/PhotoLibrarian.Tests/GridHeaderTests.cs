// Copyright (c) Duncan Lawler. All Rights Reserved.
using System.Xml.Linq;
using Xunit;

namespace PhotoLibrarian.Tests;

public sealed class GridHeaderTests
{
    [Fact]
    public void FirstUseActionsFollowLiveStatusAndExposeTheirLocalizedLabels()
    {
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
        var assets = Path.Combine(AppContext.BaseDirectory, "TestAssets");
        var grid = XDocument.Load(Path.Combine(assets, "ImageGridView.xaml"));
        var resources = XDocument.Load(Path.Combine(assets, "Resources.resw"));
        var empty = grid.Descendants().Single(element => (string?)element.Attribute(xaml + "Name") == "EmptyState");
        Assert.Equal("ScrollViewer", empty.Name.LocalName);
        var status = empty.Descendants().Single(element =>
            (string?)element.Attribute("AutomationProperties.AutomationId") == "LibraryGridStatus");
        Assert.Equal("Polite", (string?)status.Attribute("AutomationProperties.LiveSetting"));
        var actions = empty.Descendants().Where(element => element.Name.LocalName == "Button").ToArray();
        Assert.Equal(new[] { "AddExistingFolder", "FirstUseImport", "LibraryGridEmptyAction" },
            actions.Select(button => (string?)button.Attribute("AutomationProperties.AutomationId")));
        Assert.All(actions, button =>
        {
            var label = Assert.Single(button.Elements());
            Assert.Equal("Wrap", (string?)label.Attribute("TextWrapping"));
            Assert.Contains($"{(string?)label.Attribute(xaml + "Name")}.Text",
                (string)button.Attribute("AutomationProperties.Name")!);
            if ((string?)label.Attribute(xaml + "Uid") is { } uid)
            {
                Assert.Contains(resources.Descendants("data"), resource =>
                    (string?)resource.Attribute("name") == $"{uid}.Text" &&
                    !string.IsNullOrWhiteSpace(resource.Element("value")?.Value));
            }
        });
    }

    [Fact]
    public void ColorFilterUsesTheSameLabeledGridLayoutAsFlagFilter()
    {
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
        var grid = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "TestAssets", "ImageGridView.xaml"));
        var flag = grid.Descendants().Single(element => (string?)element.Attribute(xaml + "Name") == "FlagCombo");
        var color = grid.Descendants().Single(element => (string?)element.Attribute(xaml + "Name") == "ColorLabelCombo");
        Assert.Same(flag.Parent, color.Parent);
        Assert.Equal((string?)flag.Attribute("Grid.Column"), (string?)color.Attribute("Grid.Column"));
        Assert.Null(color.Attribute("Header"));
        var label = Assert.Single(color.Parent!.Elements(), element =>
            element.Name.LocalName == "TextBlock" &&
            (string?)element.Attribute("Grid.Row") == (string?)color.Attribute("Grid.Row"));
        var flagLabel = Assert.Single(flag.Parent!.Elements(), element =>
            element.Name.LocalName == "TextBlock" &&
            (string?)element.Attribute("Grid.Row") == (string?)flag.Attribute("Grid.Row"));
        Assert.Equal((string?)flagLabel.Attribute("Style"), (string?)label.Attribute("Style"));
        Assert.Equal((string?)flagLabel.Attribute("VerticalAlignment"), (string?)label.Attribute("VerticalAlignment"));
    }

    [Fact]
    public void ReviewActionsUseGridHeaderAndSearchFillsRightPaneHeader()
    {
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
        var main = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "TestAssets", "MainWindow.xaml"));
        var grid = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "TestAssets", "ImageGridView.xaml"));
        var resources = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "TestAssets", "Resources.resw"));
        var namedControls = grid.Descendants()
            .Where(element => element.Attribute(xaml + "Name") is not null)
            .ToDictionary(element => (string)element.Attribute(xaml + "Name")!);

        foreach (var name in new[] { "PeopleReviewButton", "DuplicateReviewButton" })
        {
            Assert.DoesNotContain(main.Descendants(), element =>
                (string?)element.Attribute(xaml + "Name") == name);
            Assert.True(namedControls.ContainsKey(name));
        }

        var toolbar = namedControls["GroupByCombo"].Ancestors()
            .First(element => element.Name.LocalName == "Grid");
        foreach (var name in new[] { "PeopleReviewButton", "DuplicateReviewButton" })
            Assert.Contains(toolbar, namedControls[name].Ancestors());

        foreach (var name in new[] { "PeopleReviewButton", "DuplicateReviewButton" })
        {
            var button = namedControls[name];
            Assert.Contains(button.Elements(), child => child.Name.LocalName is "FontIcon" or "SymbolIcon");
            Assert.Null(button.Attribute("Content"));
            var uid = (string)button.Attribute(xaml + "Uid")!;
            Assert.Contains(resources.Descendants("data"), resource =>
                ((string?)resource.Attribute("name"))?.StartsWith(uid + ".", StringComparison.Ordinal) == true &&
                ((string?)resource.Attribute("name"))?.EndsWith("ToolTipService.ToolTip", StringComparison.Ordinal) == true &&
                !string.IsNullOrWhiteSpace(resource.Element("value")?.Value));
        }
        var search = main.Descendants().Single(element =>
            (string?)element.Attribute(xaml + "Name") == "LibrarySearchBox");
        Assert.Null(search.Attribute("Width"));
        Assert.Contains(search.Ancestors(), element => (string?)element.Attribute("Grid.Column") == "4");
        Assert.DoesNotContain(grid.Descendants(), element =>
            (string?)element.Attribute(xaml + "Name") == "LibrarySearchBox");
        Assert.Equal("2", (string?)namedControls["PeopleReviewButton"].Attribute("Grid.Column"));
        Assert.Equal("3", (string?)namedControls["DuplicateReviewButton"].Attribute("Grid.Column"));
        var zoom = namedControls["SizeSlider"].Parent!;
        Assert.Equal("Right", (string?)zoom.Attribute("HorizontalAlignment"));
        Assert.Equal("4", (string?)zoom.Attribute("Grid.Column"));
        Assert.Equal("5", (string?)namedControls["FilterButton"].Attribute("Grid.Column"));
        Assert.Equal("Copy", (string?)namedControls["DuplicateReviewButton"]
            .Elements().Single().Attribute("Symbol"));
    }
}
