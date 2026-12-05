// Copyright (c) Duncan Lawler. All Rights Reserved.

using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using PhotoLibrarian.Core.Services;
using PhotoLibrarian.Services;

namespace PhotoLibrarian.Views;

internal sealed class MapGeotagDialog : ContentDialog
{
    private readonly StackPanel _content = new() { Spacing = 8 };

    public GeoCoordinate? Point { get; private set; }

    private MapGeotagDialog(string target, string title)
    {
        Title = title;
        PrimaryButtonText = ResourceStrings.Get("GeotagPasteMapApply");
        CloseButtonText = ResourceStrings.Get("GeotagPasteMapCancel");
        Resources["ContentDialogMinWidth"] = 0d;
        Resources["ContentDialogButtonMinWidth"] = 0d;
        Resources["ContentDialogPadding"] = new Thickness(12);
        _content.Children.Add(new TextBlock { Text = target, TextWrapping = TextWrapping.Wrap });
        Content = _content;
    }

    public MapGeotagDialog(string target, GeoCoordinate point)
        : this(target, ResourceStrings.Get("GeotagApplyCopiedLocationTitle"))
    {
        Point = point;
        DefaultButton = ContentDialogButton.Close;
        AutomationProperties.SetAutomationId(this, "GeotagApplyCopiedLocationDialog");
        _content.Children.Add(new TextBlock { Text = FormatPoint(point), TextWrapping = TextWrapping.Wrap });
    }

    public MapGeotagDialog(string target, Uri? browseUri, Func<Uri, Task<string?>> launchMapAsync)
        : this(target, ResourceStrings.Get("GeotagPasteMapTitle"))
    {
        DefaultButton = ContentDialogButton.None;
        IsPrimaryButtonEnabled = false;
        AutomationProperties.SetAutomationId(this, "GeotagPasteMapDialog");
        var input = new TextBox { Header = ResourceStrings.Get("GeotagPasteMapInput") };
        AutomationProperties.SetAutomationId(input, "GeotagPasteMapInput");
        var help = ResourceStrings.Get("GeotagPasteMapHelp");
        ToolTipService.SetToolTip(input, help);
        AutomationProperties.SetHelpText(input, help);
        var preview = CreateFeedbackText();
        AutomationProperties.SetAutomationId(preview, "GeotagPasteMapPreview");
        _content.Children.Add(input);
        _content.Children.Add(preview);

        if (browseUri is not null)
        {
            var browse = new HyperlinkButton { Content = ResourceStrings.Get("GeotagPasteMapBrowse") };
            AutomationProperties.SetAutomationId(browse, "GeotagPasteMapBrowse");
            var browseError = CreateFeedbackText();
            browse.Click += async (_, _) => SetFeedback(browseError, await launchMapAsync(browseUri) ?? "");
            _content.Children.Add(browse);
            _content.Children.Add(browseError);
        }

        Opened += (_, _) => input.Focus(FocusState.Programmatic);
        input.TextChanged += (_, _) => PreviewPoint(input.Text, preview);
    }

    protected override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        if (GetTemplateChild("ContentScrollViewer") is ScrollViewer scroll)
            scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
    }

    private void PreviewPoint(string text, TextBlock preview)
    {
        var valid = MapLinkService.TryParsePoint(text, out var coordinate);
        Point = valid ? coordinate : null;
        IsPrimaryButtonEnabled = valid;
        var message = valid
            ? FormatPoint(coordinate)
            : string.IsNullOrWhiteSpace(text) ? "" : ResourceStrings.Get("GeotagPasteMapInvalid");
        SetFeedback(preview, message);
    }

    private static string FormatPoint(GeoCoordinate point) =>
        ResourceStrings.Format("GeotagPasteMapCoordinates",
            point.Latitude.ToString("R", CultureInfo.InvariantCulture),
            point.Longitude.ToString("R", CultureInfo.InvariantCulture));

    private static TextBlock CreateFeedbackText()
    {
        var textBlock = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        AutomationProperties.SetLiveSetting(textBlock, AutomationLiveSetting.Polite);
        return textBlock;
    }

    private static void SetFeedback(TextBlock textBlock, string message)
    {
        textBlock.Text = message;
        textBlock.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (message.Length != 0)
        {
            var peer = FrameworkElementAutomationPeer.FromElement(textBlock) ??
                FrameworkElementAutomationPeer.CreatePeerForElement(textBlock);
            peer?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }
    }
}
