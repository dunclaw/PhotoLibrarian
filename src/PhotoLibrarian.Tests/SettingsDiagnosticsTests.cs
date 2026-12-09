// Copyright (c) Duncan Lawler. All Rights Reserved.

using System.Xml.Linq;
using Xunit;

namespace PhotoLibrarian.Tests;

public sealed class SettingsDiagnosticsTests
{
    [Fact]
    public void CommonTasksHaveLocalizedHeadingsAndTechnicalToolsHaveDisclosures()
    {
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
        var assets = Path.Combine(AppContext.BaseDirectory, "TestAssets");
        var settings = XDocument.Load(Path.Combine(assets, "SettingsPanel.xaml"));
        var resources = XDocument.Load(Path.Combine(assets, "Resources.resw"));
        var library = FindNamedElement(settings, xaml, "LibrarySection");
        var recognition = FindNamedElement(settings, xaml, "RecognitionSection");
        var maps = FindNamedElement(settings, xaml, "MapsPrivacySection");
        var about = FindNamedElement(settings, xaml, "AboutHelpSection");

        var sections = new[] { library, recognition, maps, about };
        Assert.Equal(sections, library.Parent!.Elements());
        foreach (var section in sections)
        {
            var headingKey = (string?)section.Elements().First().Attribute(xaml + "Uid");
            Assert.Contains(resources.Descendants("data"), element =>
                (string?)element.Attribute("name") == $"{headingKey}.Text" &&
                !string.IsNullOrWhiteSpace(element.Element("value")?.Value));
        }

        Assert.Same(recognition, FindNamedElement(settings, xaml, "AutoTaggingToggle").Parent);
        Assert.Same(maps, FindNamedElement(settings, xaml, "MapProviderCombo").Parent);
        Assert.Same(about, FindNamedElement(settings, xaml, "AppVersionText").Parent);
        Assert.Same(about, FindNamedElement(settings, xaml, "DiagnosticsSection").Parent);
        var migration = Assert.Single(library.Descendants(), element =>
            (string?)element.Attribute("Click") == "OnPreviewSidecarMigration");
        Assert.Contains(migration.Ancestors(), element => element.Name.LocalName == "Expander");
    }

    [Theory]
    [InlineData("CheckIndexBackupButton", "OnCheckIndexBackup")]
    [InlineData("CheckLibraryIndexButton", "OnCheckLibraryIndex")]
    public void IndexChecksUseTheAccessibleMaintenanceStatusAndLocalizedLabels(
        string automationId, string handler)
    {
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
        var assets = Path.Combine(AppContext.BaseDirectory, "TestAssets");
        var settings = XDocument.Load(Path.Combine(assets, "SettingsPanel.xaml"));
        var resources = XDocument.Load(Path.Combine(assets, "Resources.resw"));
        var button = Assert.Single(settings.Descendants(), element =>
            element.Name.LocalName == "Button" &&
            (string?)element.Attribute("AutomationProperties.AutomationId") == automationId);
        Assert.Equal(handler, (string?)button.Attribute("Click"));
        var disclosure = FindNamedElement(settings, xaml, "IndexMaintenanceSection");
        Assert.Equal("Expander", disclosure.Name.LocalName);
        Assert.Contains(disclosure, button.Ancestors());
        AssertFeedbackOutsideDisclosure(settings, xaml, disclosure,
            "IndexMaintenanceStatusText", "CancelIndexMaintenanceButton");
        Assert.Contains(resources.Descendants("data"), element =>
            (string?)element.Attribute("name") == $"{(string?)button.Attribute(xaml + "Uid")}.Content" &&
            !string.IsNullOrWhiteSpace(element.Element("value")?.Value));
    }

    [Fact]
    public void ClosingRecognitionDisclosuresLeavesProgressAndCancellationReachable()
    {
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
        var assets = Path.Combine(AppContext.BaseDirectory, "TestAssets");
        var settings = XDocument.Load(Path.Combine(assets, "SettingsPanel.xaml"));
        var modelSetup = FindNamedElement(settings, xaml, "ModelSetupSection");
        AssertFeedbackOutsideDisclosure(settings, xaml, modelSetup,
            "ModelDownloadMessageText", "CancelModelDownloadButton");
        Assert.Same(modelSetup.Parent, FindNamedElement(settings, xaml, "ModelDownloadProgressBar").Parent);
        AssertFeedbackOutsideDisclosure(settings, xaml, modelSetup, "AutoTaggingStatusText");
        var benchmark = FindNamedElement(settings, xaml, "BenchmarkSection");
        AssertFeedbackOutsideDisclosure(settings, xaml, benchmark, "BenchmarkSummaryText");
    }

    [Fact]
    public void RecognitionSetupSeparatesVerificationTrustAndLibraryOptIn()
    {
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
        var assets = Path.Combine(AppContext.BaseDirectory, "TestAssets");
        var settings = XDocument.Load(Path.Combine(assets, "SettingsPanel.xaml"));
        var modelSetup = FindNamedElement(settings, xaml, "ModelSetupSection");
        var verify = FindNamedElement(settings, xaml, "VerifyModelAssetsButton");
        var trust = FindNamedElement(settings, xaml, "ApproveProfileButton");
        var optIn = FindNamedElement(settings, xaml, "AutoTaggingToggle");

        Assert.Contains(modelSetup, verify.Ancestors());
        Assert.Contains(modelSetup, trust.Ancestors());
        Assert.Equal("OnVerifyModelAssets", (string?)verify.Attribute("Click"));
        Assert.Equal("VerifyTagFilesButton", (string?)verify.Attribute(xaml + "Uid"));
        Assert.Equal("OnApproveProfile", (string?)trust.Attribute("Click"));
        Assert.Equal("TagTrustProfileButton", (string?)trust.Attribute(xaml + "Uid"));
        Assert.Same(modelSetup.Parent, optIn.Parent);
        Assert.Equal("OnAutoTaggingToggled", (string?)optIn.Attribute("Toggled"));
        Assert.Equal("TagBackgroundToggle", (string?)optIn.Attribute(xaml + "Uid"));
    }

    [Fact]
    public void ModelDownloadIsAvailableWithoutOpeningAdvancedSettings()
    {
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
        var assets = Path.Combine(AppContext.BaseDirectory, "TestAssets");
        var settings = XDocument.Load(Path.Combine(assets, "SettingsPanel.xaml"));
        var metadata = XDocument.Load(Path.Combine(assets, "MetadataPanel.xaml"));
        var download = Assert.Single(settings.Descendants(), element =>
            (string?)element.Attribute("AutomationProperties.AutomationId") == "DownloadModelAssetsButton");
        var advanced = Assert.Single(settings.Descendants(), element =>
            element.Name.LocalName == "Expander" &&
            (string?)element.Attribute("AutomationProperties.AutomationId") == "AdvancedModelSettings");

        Assert.DoesNotContain(download.Ancestors(), element => element.Name.LocalName == "Expander");
        Assert.False((bool?)advanced.Attribute("IsExpanded") ?? false);
        Assert.Equal("OnDownloadModelAssets", (string?)download.Attribute("Click"));
        var disclosure = download.ElementsBeforeSelf().Last();
        Assert.Equal("TagDownloadDisclosureText", (string?)disclosure.Attribute(xaml + "Name"));
        var selectedPhotoDownload = Assert.Single(metadata.Descendants(), element =>
            (string?)element.Attribute("AutomationProperties.AutomationId") == "DownloadTagFilesButton");
        Assert.Equal("OnDownloadTagFiles", (string?)selectedPhotoDownload.Attribute("Click"));
        var label = (string?)download.Attribute(xaml + "Uid");
        Assert.Equal("GetLatestTagModelButton", label);
        Assert.Equal(label, (string?)selectedPhotoDownload.Attribute(xaml + "Uid"));
        Assert.DoesNotContain(download.Parent!.Elements(),
            element => element.Name.LocalName == "HyperlinkButton");
        Assert.Contains(advanced.Descendants(), element =>
            (string?)element.Attribute("Click") == "OnChooseModelDirectory");
        Assert.Contains(advanced.Descendants(), element =>
            (string?)element.Attribute("Click") == "OnResetModelDirectory");
        Assert.Contains(advanced.Descendants(), element =>
            (string?)element.Attribute("Click") == "OnImportModelAssets");

        var source = File.ReadAllText(Path.Combine(assets, "SettingsPanel.xaml.cs"));
        var downloadStart = source.IndexOf("private async void OnDownloadModelAssets(", StringComparison.Ordinal);
        Assert.True(downloadStart >= 0);
        var downloadEnd = source.IndexOf("\n    }", downloadStart, StringComparison.Ordinal);
        Assert.True(downloadEnd > downloadStart);
        var handler = source[downloadStart..downloadEnd];
        Assert.Contains("await ViewModel.GetLatestModelAsync();", handler);
        Assert.DoesNotContain("Picker", handler);
    }

    [Fact]
    public void ManageFoldersRoutesToExistingIndexMaintenanceAfterDialogCloses()
    {
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
        var assets = Path.Combine(AppContext.BaseDirectory, "TestAssets");
        var dialog = XDocument.Load(Path.Combine(assets, "ManageFoldersDialog.xaml"));
        var button = Assert.Single(dialog.Descendants(), element =>
            (string?)element.Attribute(xaml + "Name") == "IndexMaintenanceButton");
        Assert.Equal("OnIndexMaintenanceClick", (string?)button.Attribute("Click"));
        Assert.Equal("ManageFoldersIndexMaintenanceButton", (string?)button.Attribute(xaml + "Uid"));
        var resources = XDocument.Load(Path.Combine(assets, "Resources.resw"));
        Assert.Contains(resources.Descendants("data"), element =>
            (string?)element.Attribute("name") == "ManageFoldersIndexMaintenanceButton.Content");

        var dialogCode = File.ReadAllText(Path.Combine(assets, "ManageFoldersDialog.xaml.cs"));
        Assert.DoesNotContain("File.Delete", dialogCode);
        Assert.DoesNotContain("AppInstance.Restart", dialogCode);
        Assert.DoesNotContain("new ContentDialog", dialogCode);
        Assert.Contains("IndexMaintenanceRequested = true;", dialogCode);
        Assert.Contains("Hide();", dialogCode);

        var folderCode = File.ReadAllText(Path.Combine(assets, "FolderNavigationPanel.xaml.cs"));
        var show = folderCode.IndexOf("await dialog.ShowAsync();", StringComparison.Ordinal);
        var route = folderCode.IndexOf("IndexMaintenanceRequested?.Invoke", StringComparison.Ordinal);
        Assert.True(show >= 0 && route > show);
        Assert.Contains("if (dialog.IndexMaintenanceRequested)", folderCode[show..route]);

        var window = XDocument.Load(Path.Combine(assets, "MainWindow.xaml"));
        Assert.Contains(window.Descendants(), element =>
            (string?)element.Attribute("IndexMaintenanceRequested") == "OnIndexMaintenanceRequested");
        Assert.Contains(window.Descendants(), element =>
            (string?)element.Attribute("ManageFoldersRequested") == "OnSettingsManageFoldersRequested");
        var windowCode = File.ReadAllText(Path.Combine(assets, "MainWindow.xaml.cs"));
        Assert.Contains("await FolderNavPanel.ShowManageFoldersAsync(SettingsPanel.XamlRoot)", windowCode);
        var handler = windowCode[windowCode.IndexOf("private void OnIndexMaintenanceRequested", StringComparison.Ordinal)..];
        Assert.Contains("ViewModel.Settings.OpenCommand.Execute(null);", handler);
        Assert.Contains("SettingsPanel.FocusIndexMaintenance();", handler);
        var settingsCode = File.ReadAllText(Path.Combine(assets, "SettingsPanel.xaml.cs"));
        var expand = settingsCode.IndexOf("IndexMaintenanceSection.IsExpanded = true;", StringComparison.Ordinal);
        var focus = settingsCode.IndexOf("CheckLibraryIndexButton.Focus(FocusState.Keyboard)", StringComparison.Ordinal);
        Assert.True(expand >= 0 && focus > expand);
        Assert.Contains("await viewModel.RepairLibraryIndexCommand.ExecuteAsync(null);", settingsCode);
    }

    [Fact]
    public void SettingsConfirmationsUseDestructiveDialogAndRequirePrimary()
    {
        var source = File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory, "TestAssets", "SettingsPanel.xaml.cs"));
        var start = source.IndexOf("private async Task<bool> ConfirmAsync(", StringComparison.Ordinal);
        Assert.True(start >= 0);
        var helper = source[start..];
        Assert.Contains("DialogService.Instance.ConfirmDestructiveAsync(", helper);
        Assert.Contains("this, title, message, primaryButtonText, ResourceStrings.Get(\"SettingsCancelConfirmation\")", helper);
        Assert.Contains("return result == ContentDialogResult.Primary;", helper);
        Assert.DoesNotContain("new ContentDialog", helper);
    }

    [Fact]
    public void SidecarMigrationErrorsUseSharedDialogAndLocalizedLabels()
    {
        var source = File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory, "TestAssets", "SettingsPanel.SidecarMigration.cs"));
        var start = source.IndexOf("catch (Exception ex)", StringComparison.Ordinal);
        Assert.True(start >= 0);
        var end = source.IndexOf("finally", start, StringComparison.Ordinal);
        Assert.True(end > start);
        var errorHandler = source[start..end];
        Assert.Contains("DialogService.Instance.ErrorAsync(", errorHandler);
        Assert.Contains("SidecarMigrationViewModel.Text(\"MigrationTitle\")", errorHandler);
        Assert.Contains("SidecarMigrationViewModel.Text(\"MigrationClose\")", errorHandler);
        Assert.Contains("ex,", errorHandler);
        Assert.DoesNotContain("new ContentDialog", errorHandler);
    }

    [Fact]
    public void ImageBenchmarkIsInLocalizedSettingsDiagnosticsAndReusesExistingCommand()
    {
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
        var assets = Path.Combine(AppContext.BaseDirectory, "TestAssets");
        var mainWindow = XDocument.Load(Path.Combine(assets, "MainWindow.xaml"));
        var settings = XDocument.Load(Path.Combine(assets, "SettingsPanel.xaml"));
        var resources = XDocument.Load(Path.Combine(assets, "Resources.resw"));

        var statusBar = Assert.Single(mainWindow.Descendants(),
            element => (string?)element.Attribute(xaml + "Name") == "StatusBar");
        Assert.DoesNotContain(statusBar.Descendants(), element =>
            element.Name.LocalName == "Button" &&
            (string?)element.Attribute("AutomationProperties.AutomationId") ==
                "BenchmarkButton");

        var diagnostics = Assert.Single(settings.Descendants(),
            element => (string?)element.Attribute(xaml + "Name") ==
                "DiagnosticsSection");
        var benchmarkButton = Assert.Single(settings.Descendants(),
            element => element.Name.LocalName == "Button" &&
            (string?)element.Attribute("AutomationProperties.AutomationId") ==
                "DiagnosticsBenchmarkButton");
        Assert.Contains(diagnostics.Descendants(), element =>
            ReferenceEquals(element, benchmarkButton));
        Assert.Equal("OnRunImageBenchmark",
            (string?)benchmarkButton.Attribute("Click"));
        Assert.Equal("DiagnosticsBenchmarkButton",
            (string?)benchmarkButton.Attribute(xaml + "Uid"));

        var localizedResources = resources.Descendants("data")
            .Select(element => (string?)element.Attribute("name"))
            .ToHashSet(StringComparer.Ordinal);
        Assert.Contains($"{(string?)diagnostics.Attribute(xaml + "Uid")}.Header", localizedResources);
        Assert.Contains("DiagnosticsBenchmarkDescription.Text",
            localizedResources);
        Assert.Contains("DiagnosticsBenchmarkButton.Content",
            localizedResources);
        Assert.Contains(
            "DiagnosticsBenchmarkButton.[using:Microsoft.UI.Xaml.Automation]AutomationProperties.Name",
            localizedResources);
        Assert.Contains(
            "DiagnosticsBenchmarkButton.[using:Microsoft.UI.Xaml.Controls]ToolTipService.ToolTip",
            localizedResources);

        var settingsCode = File.ReadAllText(
            Path.Combine(assets, "SettingsPanel.xaml.cs"));
        var handlerStart = settingsCode.IndexOf(
            "private async void OnRunImageBenchmark",
            StringComparison.Ordinal);
        Assert.True(handlerStart >= 0);
        var handlerEnd = settingsCode.IndexOf(
            "\n    }",
            handlerStart,
            StringComparison.Ordinal);
        Assert.True(handlerEnd > handlerStart);
        var handler = settingsCode[handlerStart..handlerEnd];
        Assert.Contains(
            "App.ViewModel.RunBenchmarkCommand.ExecuteAsync(null)",
            handler);
    }

    private static XElement FindNamedElement(XDocument document, XNamespace xaml, string name) =>
        Assert.Single(document.Descendants(), element => (string?)element.Attribute(xaml + "Name") == name);

    private static void AssertFeedbackOutsideDisclosure(
        XDocument document, XNamespace xaml, XElement disclosure, string statusName, string? cancelName = null)
    {
        var status = FindNamedElement(document, xaml, statusName);
        Assert.Same(disclosure.Parent, status.Parent);
        Assert.Equal("Polite", (string?)status.Attribute("AutomationProperties.LiveSetting"));
        if (cancelName is not null)
            Assert.Same(status.Parent, FindNamedElement(document, xaml, cancelName).Parent);
    }
}
