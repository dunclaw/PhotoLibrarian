// Copyright (c) Duncan Lawler. All Rights Reserved.

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using PhotoLibrarian.Services;

namespace PhotoLibrarian.Views;

public sealed partial class HelpView : UserControl
{
    private static readonly HelpTopic[] AllTopics = Enum.GetValues<HelpTopic>();

    private HelpView(HelpTopic topic)
    {
        InitializeComponent();
        Topics.ItemsSource = AllTopics.Select(item => ResourceStrings.Get($"Help{item}Title")).ToArray();
        Topics.SelectedIndex = Array.IndexOf(AllTopics, Enum.IsDefined(topic) ? topic : HelpTopic.Home);
    }

    internal static void ShowAt(FrameworkElement anchor, HelpTopic topic)
    {
        var flyout = new Flyout
        {
            Content = new HelpView(topic) { RequestedTheme = anchor.ActualTheme },
            Placement = FlyoutPlacementMode.Auto
        };
        flyout.ShowAt(anchor);
    }

    private HelpTopic SelectedTopic => Topics.SelectedIndex >= 0
        ? AllTopics[Topics.SelectedIndex] : HelpTopic.Home;

    private void OnTopicChanged(object sender, SelectionChangedEventArgs e)
    {
        FeedbackService.Instance.Dismiss(LaunchError);
        Guidance.Text = ResourceStrings.Get($"Help{SelectedTopic}Text");
    }

    private async void OnOpenOnline(object sender, RoutedEventArgs e)
    {
        FeedbackService.Instance.Dismiss(LaunchError);
        if (!await HelpService.OpenOnlineAsync(SelectedTopic) && IsLoaded)
            FeedbackService.Instance.Show(LaunchError, FeedbackSeverity.Error, ResourceStrings.Get("HelpBrowserUnavailable"));
    }
}
