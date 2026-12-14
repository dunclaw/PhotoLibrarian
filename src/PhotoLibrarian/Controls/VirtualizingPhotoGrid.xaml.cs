// Copyright (c) Duncan Lawler. All Rights Reserved.
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using PhotoLibrarian.Core.Models;
using PhotoLibrarian.Diagnostics;
using PhotoLibrarian.ViewModels;
using System;
using System.Collections.Generic;
using System.Collections;
using System.Collections.Specialized;
using System.Linq;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;

namespace PhotoLibrarian.Controls;

/// <summary>
/// Args raised when a grid item is right-clicked. The high-level view builds the menu.
/// </summary>
public sealed class ContextMenuRequestedEventArgs : EventArgs
{
    public required ImageThumbnailViewModel PrimaryItem { get; init; }
    public required FrameworkElement Source { get; init; }
    public Point Position { get; init; }
}

public sealed class VirtualizingPhotoGridDragStartingEventArgs : EventArgs
{
    public required IReadOnlyList<object> Items { get; init; }
    public required DragStartingEventArgs DragArguments { get; init; }
    public required FrameworkElement Source { get; init; }
    public bool Cancel { get; set; }
}

public sealed partial class VirtualizingPhotoGrid : UserControl
{
    // Configuration
    private const double ItemSpacing = 4;
    private const double HeaderHeight = 50;
    private const double BufferZone = 500; // Extra pixels to render above/below viewport
    
    // Dynamic item size (default 180, controlled by slider)
    public static readonly DependencyProperty ItemSizeProperty =
        DependencyProperty.Register(nameof(ItemSize), typeof(double), typeof(VirtualizingPhotoGrid),
            new PropertyMetadata(180.0, OnItemSizeChanged));

    public double ItemSize
    {
        get => (double)GetValue(ItemSizeProperty);
        set => SetValue(ItemSizeProperty, value);
    }

    /// <summary>Optional flat, template-driven mode used by other thumbnail surfaces.</summary>
    public static readonly DependencyProperty ItemsSourceProperty =
        DependencyProperty.Register(nameof(ItemsSource), typeof(IEnumerable), typeof(VirtualizingPhotoGrid),
            new PropertyMetadata(null, OnItemsSourceChanged));
    public IEnumerable? ItemsSource
    {
        get => (IEnumerable?)GetValue(ItemsSourceProperty);
        set => SetValue(ItemsSourceProperty, value);
    }

    public static readonly DependencyProperty ItemTemplateProperty =
        DependencyProperty.Register(nameof(ItemTemplate), typeof(DataTemplate), typeof(VirtualizingPhotoGrid),
            new PropertyMetadata(null, OnFlatLayoutChanged));
    public DataTemplate? ItemTemplate
    {
        get => (DataTemplate?)GetValue(ItemTemplateProperty);
        set => SetValue(ItemTemplateProperty, value);
    }

    public static readonly DependencyProperty ItemHeightProperty =
        DependencyProperty.Register(nameof(ItemHeight), typeof(double), typeof(VirtualizingPhotoGrid),
            new PropertyMetadata(180d, OnFlatLayoutChanged));
    public double ItemHeight
    {
        get => (double)GetValue(ItemHeightProperty);
        set => SetValue(ItemHeightProperty, value);
    }

    private static void OnItemSizeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is VirtualizingPhotoGrid grid)
        {
            grid.OnItemSizeUpdated();
        }
    }

    private static void OnFlatLayoutChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is VirtualizingPhotoGrid grid && grid.ItemsSource is not null)
            grid.RecalculateFlatLayout();
    }

    private static void OnItemsSourceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is VirtualizingPhotoGrid grid)
        {
            if (e.NewValue is not null)
                grid.ClearGroupedVisualPool();
            if (grid._flatCollection is not null)
                grid._flatCollection.CollectionChanged -= grid.OnFlatCollectionChanged;
            grid._flatCollection = e.NewValue as INotifyCollectionChanged;
            if (grid._flatCollection is not null)
                grid._flatCollection.CollectionChanged += grid.OnFlatCollectionChanged;
            grid._flatItems = (e.NewValue as IEnumerable)?.Cast<object>().ToList() ?? [];
            grid._flatSelectedItems.RemoveWhere(item => !grid._flatItems.Contains(item));
            grid.RecalculateFlatLayout();
        }
    }

    private void ClearGroupedVisualPool()
    {
        foreach (var kvp in _activeElements.ToList())
            ReleaseElement(kvp.Key, kvp.Value);

        while (_availablePhotoElements.Count > 0)
            ItemsCanvas.Children.Remove(_availablePhotoElements.Dequeue());

        while (_availableHeaderElements.Count > 0)
            ItemsCanvas.Children.Remove(_availableHeaderElements.Dequeue());
    }

    private void OnFlatCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
        RecalculateFlatLayout();
    
    // Element pools (separate pools for different element types)
    private readonly Queue<FrameworkElement> _availablePhotoElements = new();
    private readonly Queue<FrameworkElement> _availableHeaderElements = new();
    private readonly Dictionary<object, FrameworkElement> _activeElements = new(); // dataContext -> element
    private readonly Dictionary<object, FrameworkElement> _flatActiveElements = new();
    private readonly HashSet<object> _flatSelectedItems = new();
    private List<object> _flatItems = [];
    private object? _flatAnchorItem;
    private INotifyCollectionChanged? _flatCollection;
    
    // Layout state
    private double _totalContentHeight = 0;
    private int _columnCount = 1;
    private bool _isUpdating = false;
    
    // Selection state (multi-select)
    private readonly HashSet<ImageThumbnailViewModel> _selectedItems = new();
    private ImageThumbnailViewModel? _anchorItem; // Anchor for shift-range selection
    private ImageThumbnailViewModel? _primaryItem; // Last clicked item (drives metadata panel + viewer)
    private static readonly Windows.UI.Color SelectionColor = Windows.UI.Color.FromArgb(255, 100, 149, 237); // CornflowerBlue
    
    // Data source
    private System.Collections.ObjectModel.ObservableCollection<PhotoGroup>? _groups;
    
    // Events
    public event EventHandler<List<ImageThumbnailViewModel>>? VisibleItemsChanged;
    public event EventHandler<ImageThumbnailViewModel>? ItemClicked;
    public event EventHandler<ImageThumbnailViewModel>? ItemDoubleClicked;
    public event EventHandler<IReadOnlyList<ImageThumbnailViewModel>>? SelectionChanged;
    public event EventHandler<ContextMenuRequestedEventArgs>? ContextMenuRequested;

    /// <summary>Raised when the user presses F to toggle the flag on the current selection.</summary>
    public event EventHandler? FlagToggleRequested;
    public event EventHandler<IReadOnlyList<object>>? FlatSelectionChanged;
    public event EventHandler<object>? FlatItemPointerEntered;
    public event EventHandler<VirtualizingPhotoGridDragStartingEventArgs>? FlatDragStarting;
    public event EventHandler? FlatDragCompleted;
    public event EventHandler<object>? FlatItemRightTapped;
    public IReadOnlyList<object> FlatSelectedItems => _flatSelectedItems.ToList();

    internal void SelectFlatItemAt(int preferredIndex)
    {
        _flatSelectedItems.Clear();
        _flatAnchorItem = null;
        if (_flatItems.Count > 0)
        {
            var index = Math.Clamp(preferredIndex, 0, _flatItems.Count - 1);
            var item = _flatItems[index];
            _flatSelectedItems.Add(item);
            _flatAnchorItem = item;
            var top = index / Math.Max(1, _columnCount) * (ItemHeight + ItemSpacing);
            if (top < ScrollContainer.VerticalOffset)
                ScrollContainer.ChangeView(null, top, null, disableAnimation: true);
            else if (top + ItemHeight > ScrollContainer.VerticalOffset + ScrollContainer.ViewportHeight)
                ScrollContainer.ChangeView(null, top + ItemHeight - ScrollContainer.ViewportHeight,
                    null, disableAnimation: true);
            UpdateFlatViewport();
        }
        foreach (var element in _flatActiveElements)
            ApplyFlatSelectionVisual(element.Value, _flatSelectedItems.Contains(element.Key));
        FlatSelectionChanged?.Invoke(this, FlatSelectedItems);
        Focus(FocusState.Programmatic);
    }

    public void SelectAllFlatItems()
    {
        _flatSelectedItems.Clear();
        foreach (var item in _flatItems) _flatSelectedItems.Add(item);
        foreach (var element in _flatActiveElements)
            ApplyFlatSelectionVisual(element.Value, true);
        FlatSelectionChanged?.Invoke(this, FlatSelectedItems);
    }

    /// <summary>
    /// Read-only view of currently selected items.
    /// </summary>
    public IReadOnlyCollection<ImageThumbnailViewModel> SelectedItems => _selectedItems;

    /// <summary>
    /// The primary (most recently clicked) item, used as anchor for viewer/metadata focus.
    /// </summary>
    public ImageThumbnailViewModel? PrimaryItem => _primaryItem;
    
    public VirtualizingPhotoGrid()
    {
        this.InitializeComponent();
        UpdateThemeBrushes();
        this.Loaded += OnLoaded;
        this.SizeChanged += OnSizeChanged;
        ScrollContainer.SizeChanged += OnSizeChanged;
        this.KeyDown += OnGridKeyDown;
        this.GotFocus += OnPhotoGridGotFocus;
        this.LostFocus += (_, _) =>
        {
            _pendingPhotoContextMenu = null;
            RefreshAllSelectionVisuals(notifyAutomation: false);
        };
        this.Loaded += OnAccessibilityLoaded;
        this.Unloaded += OnAccessibilityUnloaded;
    }
    
    /// <summary>
    /// Sets the data source (grouped photos)
    /// </summary>
    public void SetGroups(System.Collections.ObjectModel.ObservableCollection<PhotoGroup> groups)
    {
        DebugLog.WriteDebugLine($"[VIRTUAL] SetGroups called with {groups?.Count ?? 0} groups");
        
        // Unsubscribe from old collection
        if (_groups != null)
        {
            _groups.CollectionChanged -= OnGroupsCollectionChanged;
        }
        
        _groups = groups;
        ResetPhotoAutomation();
        ObservePhotoGroups();
        _focusedItem = null;

        // Drop any selection that may reference items in the previous data set
        // (prevents leaking references and avoids "ghost selection" UX)
        if (_selectedItems.Count > 0 || _primaryItem != null)
        {
            _selectedItems.Clear();
            _anchorItem = null;
            _primaryItem = null;
            SelectionChanged?.Invoke(this, Array.Empty<ImageThumbnailViewModel>());
        }
        
        // Subscribe to new collection
        if (_groups != null)
        {
            _groups.CollectionChanged += OnGroupsCollectionChanged;
            
            int totalItems = 0;
            foreach (var g in _groups)
            {
                totalItems += g.Items?.Count ?? 0;
            }
            DebugLog.WriteDebugLine($"[VIRTUAL] Total items across all groups: {totalItems}");
        }
        
        // Initial render
        RecalculateLayout();
    }
    
    private void OnGroupsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        ObservePhotoGroups();
        OnPhotoDataChanged();
        DebugLog.WriteDebugLine($"[VIRTUAL] OnGroupsCollectionChanged: {e.Action}");
        // Data changed - recalculate layout
        RecalculateLayout();
    }
    
    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (ItemsSource is not null)
        {
            RecalculateFlatLayout();
            return;
        }
        // Elements are created lazily on first viewport layout and kept collapsed on ItemsCanvas.
        UpdateThemeBrushes();
        DebugLog.WriteDebugLine("[VIRTUAL] Loaded with lazy element pooling");
    }
    
    /// <summary>
    /// Called when ItemSize dependency property changes - resize all elements and recalculate layout.
    /// </summary>
    private void OnItemSizeUpdated()
    {
        double size = ItemSize;
        
        // Resize all active photo elements
        foreach (var kvp in _activeElements)
        {
            if (kvp.Value is Grid grid && kvp.Key is ImageThumbnailViewModel)
            {
                grid.Width = size;
                grid.Height = size;
            }
        }
        
        // Resize pooled photo elements
        foreach (var element in _availablePhotoElements)
        {
            if (element is Grid grid)
            {
                grid.Width = size;
                grid.Height = size;
            }
        }
        
        // Recalculate layout
        RecalculateLayout();
    }
    
    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        // Width changed - recalculate columns
        if (ItemsSource is not null) RecalculateFlatLayout();
        else RecalculateLayout();
    }
    
    private void OnScrollViewChanged(object sender, ScrollViewerViewChangedEventArgs e)
    {
        // Update viewport on every scroll change (both during and after scrolling)
        if (ItemsSource is not null) UpdateFlatViewport();
        else UpdateViewport();
    }

    private void RecalculateFlatLayout()
    {
        if (_isUpdating || ItemsSource is null) return;
        _isUpdating = true;
        try
        {
            _flatItems = ItemsSource.Cast<object>().ToList();
            var width = ScrollContainer.ActualWidth;
            if (width <= 0) return;
            var cellWidth = Math.Max(1, ItemSize + ItemSpacing);
            _columnCount = Math.Max(1, (int)((width - ItemSpacing) / cellWidth));
            var rows = Math.Ceiling((double)_flatItems.Count / _columnCount);
            _totalContentHeight = rows * (ItemHeight + ItemSpacing);
            ContentPlaceholder.Height = _totalContentHeight;
            UpdateFlatViewport();
        }
        finally { _isUpdating = false; }
    }

    private void UpdateFlatViewport()
    {
        if (ItemsSource is null) return;
        if (_flatItems.Count == 0)
        {
            foreach (var element in _flatActiveElements.Values)
                ItemsCanvas.Children.Remove(element);
            _flatActiveElements.Clear();
            ContentPlaceholder.Height = 0;
            FlatVisibleItemsChanged?.Invoke(this, Array.Empty<object>());
            return;
        }
        var start = Math.Max(0, ScrollContainer.VerticalOffset - BufferZone);
        var end = ScrollContainer.VerticalOffset + ScrollContainer.ViewportHeight + BufferZone;
        var rowHeight = ItemHeight + ItemSpacing;
        var firstRow = Math.Max(0, (int)(start / rowHeight));
        var lastRow = Math.Min((int)Math.Ceiling(_flatItems.Count / (double)_columnCount) - 1,
            (int)(end / rowHeight) + 1);
        var visible = new Dictionary<object, int>();
        for (var row = firstRow; row <= lastRow; row++)
        {
            for (var column = 0; column < _columnCount; column++)
            {
                var index = row * _columnCount + column;
                if (index >= _flatItems.Count) break;
                var item = _flatItems[index];
                visible[item] = row;
                if (!_flatActiveElements.TryGetValue(item, out var element))
                {
                    element = CreateFlatElement();
                    element.DataContext = item;
                    if (element.Tag is ContentPresenter presenter)
                        presenter.Content = item;
                    _flatActiveElements[item] = element;
                    ItemsCanvas.Children.Add(element);
                }
                ApplyFlatSelectionVisual(element, _flatSelectedItems.Contains(item));
                Canvas.SetLeft(element, column * (ItemSize + ItemSpacing));
                Canvas.SetTop(element, row * rowHeight);
            }
        }
        foreach (var pair in _flatActiveElements.Where(pair => !visible.ContainsKey(pair.Key)).ToList())
        {
            ItemsCanvas.Children.Remove(pair.Value);
            _flatActiveElements.Remove(pair.Key);
        }
        var viewportCenter = ScrollContainer.VerticalOffset + ScrollContainer.ViewportHeight / 2;
        var prioritizedItems = visible
            .OrderBy(pair =>
                Math.Abs((pair.Value + 0.5) * rowHeight - viewportCenter))
            .Select(pair => pair.Key)
            .ToList();
        FlatVisibleItemsChanged?.Invoke(this, prioritizedItems);
    }

    public event EventHandler<IReadOnlyList<object>>? FlatVisibleItemsChanged;

    private FrameworkElement CreateFlatElement()
    {
        var host = new Grid
        {
            Width = ItemSize,
            Height = ItemHeight,
            IsTabStop = true
        };
        var presenter = new ContentPresenter
        {
            ContentTemplate = ItemTemplate,
            Width = ItemSize,
            Height = ItemHeight
        };
        host.Children.Add(presenter);
        host.Children.Add(new Border
        {
            Tag = "FlatSelection",
            BorderThickness = new Thickness(3),
            BorderBrush = new SolidColorBrush(Microsoft.UI.Colors.CornflowerBlue),
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed
        });
        host.Tapped += OnFlatItemTapped;
        host.PointerEntered += OnFlatItemPointerEntered;
        host.RightTapped += OnFlatItemRightTapped;
        host.CanDrag = true;
        host.DragStarting += OnFlatDragStarting;
        host.DropCompleted += OnFlatDragCompleted;
        host.Tag = presenter;
        return host;
    }

    private static void ApplyFlatSelectionVisual(FrameworkElement element, bool selected)
    {
        if (element is Grid grid &&
            grid.Children.OfType<Border>().FirstOrDefault(border => Equals(border.Tag, "FlatSelection"))
                is Border border)
            border.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnFlatItemTapped(object sender, TappedRoutedEventArgs e)
    {
        if (sender is not FrameworkElement element || element.DataContext is not object item) return;
        var ctrl = GetModifierState();
        if (ctrl.HasFlag(ModifierState.Shift) && _flatAnchorItem is not null)
        {
            var a = _flatItems.IndexOf(_flatAnchorItem);
            var b = _flatItems.IndexOf(item);
            _flatSelectedItems.Clear();
            foreach (var value in _flatItems.Skip(Math.Min(a, b)).Take(Math.Abs(a - b) + 1))
                _flatSelectedItems.Add(value);
        }
        else if (ctrl.HasFlag(ModifierState.Ctrl))
        {
            if (!_flatSelectedItems.Add(item)) _flatSelectedItems.Remove(item);
            _flatAnchorItem = item;
        }
        else
        {
            _flatSelectedItems.Clear();
            _flatSelectedItems.Add(item);
            _flatAnchorItem = item;
        }
        FlatSelectionChanged?.Invoke(this, FlatSelectedItems);
        foreach (var active in _flatActiveElements)
            ApplyFlatSelectionVisual(active.Value, _flatSelectedItems.Contains(active.Key));
        e.Handled = true;
    }

    private void OnFlatItemPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: object item })
            FlatItemPointerEntered?.Invoke(this, item);
    }

    private void OnFlatItemRightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: object item })
            FlatItemRightTapped?.Invoke(this, item);
    }

    private void OnFlatDragStarting(UIElement sender, DragStartingEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: object item })
        {
            if (!_flatSelectedItems.Contains(item))
            {
                _flatSelectedItems.Clear();
                _flatSelectedItems.Add(item);
                FlatSelectionChanged?.Invoke(this, FlatSelectedItems);
                foreach (var element in _flatActiveElements)
                    ApplyFlatSelectionVisual(element.Value, _flatSelectedItems.Contains(element.Key));
            }
            var args = new VirtualizingPhotoGridDragStartingEventArgs
            {
                Items = FlatSelectedItems,
                DragArguments = e,
                Source = (FrameworkElement)sender
            };
            FlatDragStarting?.Invoke(this, args);
            e.Cancel = args.Cancel;
        }
    }

    private void OnFlatDragCompleted(UIElement sender, DropCompletedEventArgs args) =>
        FlatDragCompleted?.Invoke(this, EventArgs.Empty);
    
    /// <summary>
    /// Recalculates layout and updates viewport
    /// </summary>
    private void RecalculateLayout()
    {
        if (_isUpdating) return;
        
        _isUpdating = true;
        
        try
        {
            // Handle empty collection - clear everything
            if (_groups == null || _groups.Count == 0)
            {
                DebugLog.WriteDebugLine($"[VIRTUAL] Groups empty, clearing all elements");
                
                // Release all active elements
                var allActive = _activeElements.ToList();
                foreach (var kvp in allActive)
                {
                    ReleaseElement(kvp.Key, kvp.Value);
                }
                
                ContentPlaceholder.Height = 0;
                _totalContentHeight = 0;
                return;
            }
            
            // Calculate columns based on canvas width and current item size
            double canvasWidth = ScrollContainer.ActualWidth;
            if (canvasWidth <= 0) return;
            
            double cellSize = ItemSize + ItemSpacing;
            _columnCount = Math.Max(1, (int)((canvasWidth - ItemSpacing) / cellSize));
            
            // Calculate total height by iterating groups
            _totalContentHeight = CalculateTotalHeight();
            
            // Update placeholder height
            ContentPlaceholder.Height = _totalContentHeight;
            
            // Update visible elements
            UpdateViewport();
            
            DebugLog.WriteDebugLine($"[VIRTUAL] Layout updated: {_columnCount} columns, {_totalContentHeight:F0}px tall, ItemSize={ItemSize}");
        }
        finally
        {
            _isUpdating = false;
        }
    }
    
    /// <summary>
    /// Calculates total content height by summing all groups
    /// </summary>
    private double CalculateTotalHeight()
    {
        if (_groups == null) return 0;
        
        double totalHeight = 0;
        double cellSize = ItemSize + ItemSpacing;
        
        foreach (var group in _groups)
        {
            // Header
            totalHeight += HeaderHeight;
            
            // Items in rows
            int itemCount = group.Items?.Count ?? 0;
            int rows = (int)Math.Ceiling((double)itemCount / _columnCount);
            totalHeight += rows * cellSize;
        }
        
        return totalHeight;
    }
    
    /// <summary>
    /// Updates viewport - releases non-visible elements, acquires and positions visible ones
    /// </summary>
    private void UpdateViewport()
    {
        if (_groups == null || _groups.Count == 0) return;
        
        double viewportHeight = ScrollContainer.ViewportHeight > 0
            ? ScrollContainer.ViewportHeight
            : ScrollContainer.ActualHeight;
        double maxScrollOffset = Math.Max(0, _totalContentHeight - viewportHeight);
        double scrollOffset = Math.Clamp(ScrollContainer.VerticalOffset, 0, maxScrollOffset);
        double visibleTop = scrollOffset;
        double visibleBottom = scrollOffset + viewportHeight;
        double viewportStart = visibleTop - BufferZone;
        double viewportEnd = visibleBottom + BufferZone;
        double viewportCenter = visibleTop + (viewportHeight / 2.0);
        
        DebugLog.WriteDebugLine($"[VIRTUAL] Viewport: {viewportStart:F0} - {viewportEnd:F0}");
        
        // Calculate which items are visible
        var visibleItems = CalculateVisibleItems(viewportStart, viewportEnd);
        var visibleDataContexts = new HashSet<object>(visibleItems.Count);
        foreach (var item in visibleItems)
            visibleDataContexts.Add(item.dataContext);
        
        // Release elements no longer visible
        var toRelease = new List<KeyValuePair<object, FrameworkElement>>();
        foreach (var kvp in _activeElements)
        {
            if (!visibleDataContexts.Contains(kvp.Key))
                toRelease.Add(kvp);
        }
        foreach (var kvp in toRelease)
        {
            ReleaseElement(kvp.Key, kvp.Value);
        }
        
        // Acquire and position visible elements
        foreach (var item in visibleItems)
        {
            PositionItem(item);
        }
        
        DebugLog.WriteDebugLine($"[VIRTUAL] Rendered {_activeElements.Count} elements ({toRelease.Count} released, {visibleItems.Count} visible)");
        
        // Prioritize strictly visible tiles (center-out) ahead of off-screen buffer tiles.
        double itemHalf = ItemSize / 2.0;
        var prioritizedPhotos = new List<(ImageThumbnailViewModel Item, bool IsBuffer, double Distance, double X)>(visibleItems.Count);
        foreach (var vi in visibleItems)
        {
            if (vi.isHeader || vi.dataContext is not ImageThumbnailViewModel photo)
                continue;
            bool isStrictlyVisible = vi.y + ItemSize > visibleTop && vi.y < visibleBottom;
            double distance = Math.Abs((vi.y + itemHalf) - viewportCenter);
            prioritizedPhotos.Add((photo, !isStrictlyVisible, distance, vi.x));
        }
        prioritizedPhotos.Sort(static (a, b) =>
        {
            int tier = a.IsBuffer.CompareTo(b.IsBuffer);
            if (tier != 0) return tier;
            int dist = a.Distance.CompareTo(b.Distance);
            return dist != 0 ? dist : a.X.CompareTo(b.X);
        });
        var photoItems = new List<ImageThumbnailViewModel>(prioritizedPhotos.Count);
        foreach (var entry in prioritizedPhotos)
            photoItems.Add(entry.Item);
        
        DebugLog.WriteDebugLine($"[VIRTUAL] Notifying {photoItems.Count} visible photos for thumbnail loading");
        VisibleItemsChanged?.Invoke(this, photoItems);
        UpdatePhotoAutomation();
    }
    
    /// <summary>
    /// Calculates which items are visible in the viewport
    /// Returns list of (dataContext, x, y, isHeader)
    /// </summary>
    private List<(object dataContext, double x, double y, bool isHeader)> CalculateVisibleItems(double viewportStart, double viewportEnd)
    {
        var visible = new List<(object, double, double, bool)>();
        if (_groups == null) return visible;
        
        double currentY = 0;
        double cellSize = ItemSize + ItemSpacing;
        
        foreach (var group in _groups)
        {
            // Check if group header is visible
            double headerY = currentY;
            if (headerY >= viewportStart && headerY <= viewportEnd)
            {
                visible.Add((group, 0, headerY, true)); // Header
            }
            currentY += HeaderHeight;
            
            // Check if group is in viewport
            int itemCount = group.Items?.Count ?? 0;
            int rows = (int)Math.Ceiling((double)itemCount / _columnCount);
            double groupEndY = currentY + (rows * cellSize);
            
            if (groupEndY < viewportStart || currentY > viewportEnd)
            {
                // Group not visible
                currentY = groupEndY;
                continue;
            }
            
            // Group is visible - calculate visible items
            int firstVisibleRow = Math.Max(0, (int)((viewportStart - currentY) / cellSize));
            int lastVisibleRow = Math.Min(rows - 1, (int)((viewportEnd - currentY) / cellSize) + 1);
            
            for (int row = firstVisibleRow; row <= lastVisibleRow; row++)
            {
                for (int col = 0; col < _columnCount; col++)
                {
                    int itemIndex = row * _columnCount + col;
                    if (itemIndex >= itemCount) break;
                    
                    var item = group.Items[itemIndex];
                    double x = col * cellSize;
                    double y = currentY + (row * cellSize);
                    
                    visible.Add((item, x, y, false)); // Photo item
                }
            }
            
            currentY = groupEndY;
        }
        
        return visible;
    }
    
    /// <summary>
    /// Positions an item at the specified coordinates
    /// </summary>
    private void PositionItem((object dataContext, double x, double y, bool isHeader) item)
    {
        double size = ItemSize;
        
        // Get or create element (pooled elements stay attached on ItemsCanvas with Visibility.Collapsed)
        if (!_activeElements.TryGetValue(item.dataContext, out var element))
        {
            if (item.isHeader)
            {
                if (_availableHeaderElements.Count > 0)
                {
                    element = _availableHeaderElements.Dequeue();
                }
                else
                {
                    element = CreateHeaderElement();
                    ItemsCanvas.Children.Add(element);
                    DebugLog.WriteDebugLine("[VIRTUAL] Created new pooled header element");
                }

                if (element.Tag is HeaderTileVisual headerVisual && item.dataContext is PhotoGroup group)
                    headerVisual.Bind(group);
                else
                    element.DataContext = item.dataContext;
            }
            else
            {
                if (_availablePhotoElements.Count > 0)
                {
                    element = _availablePhotoElements.Dequeue();
                }
                else
                {
                    element = CreatePhotoElement();
                    ItemsCanvas.Children.Add(element);
                    DebugLog.WriteDebugLine("[VIRTUAL] Created new pooled photo element");
                }
                
                // Size the photo element to current ItemSize
                element.Width = size;
                element.Height = size;

                if (element.Tag is PhotoTileVisual photoVisual && item.dataContext is ImageThumbnailViewModel vm)
                {
                    photoVisual.Bind(vm);
                    ApplySelectionVisual(element, _selectedItems.Contains(vm));
                    ApplyPhotoFocusVisual(element, vm);
                }
                else
                {
                    element.DataContext = item.dataContext;
                    ApplySelectionVisual(element, item.dataContext is ImageThumbnailViewModel selVm && _selectedItems.Contains(selVm));
                }
            }

            element.Visibility = Visibility.Visible;
            element.IsHitTestVisible = true;
            _activeElements[item.dataContext] = element;
        }
        
        // Set width for headers to span full canvas width
        if (item.isHeader)
        {
            element.Width = ScrollContainer.ActualWidth;
        }
        
        // Position element
        Canvas.SetLeft(element, item.x);
        Canvas.SetTop(element, item.y);
    }
    
    /// <summary>
    /// Releases an element back to the pool without removing it from ItemsCanvas.
    /// </summary>
    private void ReleaseElement(object dataContext, FrameworkElement element)
    {
        _activeElements.Remove(dataContext);
        RemovePhotoAutomation(dataContext);

        element.Visibility = Visibility.Collapsed;
        element.IsHitTestVisible = false;

        if (element.Tag is PhotoTileVisual photoVisual)
        {
            photoVisual.Unbind();
            photoVisual.Root.BorderBrush = _transparentBrush;
            photoVisual.FaceHighlight.Visibility = Visibility.Collapsed;
            photoVisual.FocusBorder.Visibility = Visibility.Collapsed;
            if (ReferenceEquals(_faceHighlightElement, element)) _faceHighlightElement = null;
            _availablePhotoElements.Enqueue(element);
        }
        else if (element.Tag is HeaderTileVisual headerVisual)
        {
            headerVisual.Unbind();
            _availableHeaderElements.Enqueue(element);
        }
        else
        {
            element.DataContext = null;
            if (element is Border)
                _availableHeaderElements.Enqueue(element);
            else
                _availablePhotoElements.Enqueue(element);
        }
    }
    
    /// <summary>
    /// Creates a photo item element with cached visual handles, shared brushes, and direct
    /// property updates (no per-recycle reflection bindings or animated ProgressRing churn).
    /// </summary>
    private FrameworkElement CreatePhotoElement()
    {
        double size = ItemSize;
        
        var grid = new Grid
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(4),
            Background = _photoBackgroundBrush,
            BorderThickness = new Thickness(3),
            BorderBrush = _transparentBrush
        };
        
        var image = new Image
        {
            Stretch = Stretch.Uniform
        };
        grid.Children.Add(image);
        
        // Lightweight static placeholder icon avoids running 100+ animated ProgressRings during fast scroll.
        var loadingPlaceholder = new FontIcon
        {
            Glyph = "\uEB9F", // Segoe Fluent Icons: Photo2
            FontSize = 24,
            Opacity = 0.35,
            Foreground = _photoForegroundBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed
        };
        grid.Children.Add(loadingPlaceholder);
        
        // File name overlay
        var overlay = new Border
        {
            VerticalAlignment = VerticalAlignment.Bottom,
            CornerRadius = new CornerRadius(0, 0, 4, 4),
            Background = _photoOverlayBrush,
            Padding = new Thickness(6, 3, 6, 3)
        };
        
        var fileName = new TextBlock
        {
            FontSize = 11,
            Foreground = _photoForegroundBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1
        };
        
        overlay.Child = fileName;
        grid.Children.Add(overlay);

        // Flag badge (top-left) — visible only for flagged items
        var flagBadge = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(4),
            CornerRadius = new CornerRadius(3),
            Background = _flagBadgeBackgroundBrush,
            Padding = new Thickness(4, 2, 4, 2),
            Visibility = Visibility.Collapsed
        };
        flagBadge.Child = new FontIcon
        {
            Glyph = "\uE129", // Segoe Fluent Icons: Flag
            FontSize = 12,
            Foreground = _flagIconBrush
        };
        grid.Children.Add(flagBadge);

        // Face highlight overlay — hidden by default, positioned/shown by SetFaceHighlight
        // when the user hovers a people-tags row in the Browse panel.
        var faceHighlight = new Border
        {
            Tag = FaceHighlightTag,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            BorderThickness = new Thickness(3),
            BorderBrush = _faceHighlightBrush,
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed
        };
        grid.Children.Add(faceHighlight);

        var focusBorder = new Border
        {
            Tag = "PhotoKeyboardFocus",
            BorderThickness = new Thickness(2),
            BorderBrush = _photoForegroundBrush,
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed
        };
        grid.Children.Add(focusBorder);

        grid.Tag = new PhotoTileVisual(
            grid,
            image,
            loadingPlaceholder,
            overlay,
            fileName,
            flagBadge,
            faceHighlight,
            focusBorder);

        // Click and double-click handling
        grid.Tapped += OnPhotoTapped;
        grid.DoubleTapped += OnPhotoDoubleTapped;
        grid.RightTapped += OnPhotoRightTapped;
        grid.PointerEntered += OnPhotoPointerEntered;
        grid.PointerExited += OnPhotoPointerExited;

        // Drag-out to Explorer / external apps
        grid.CanDrag = true;
        grid.DragStarting += OnPhotoDragStarting;
        
        return grid;
    }

    private sealed class PhotoTileVisual
    {
        public Grid Root { get; }
        public Image ThumbnailImage { get; }
        public FontIcon LoadingPlaceholder { get; }
        public Border OverlayBorder { get; }
        public TextBlock FileNameText { get; }
        public Border FlagBadge { get; }
        public Border FaceHighlight { get; }
        public Border FocusBorder { get; }
        private ImageThumbnailViewModel? _boundItem;

        public PhotoTileVisual(
            Grid root,
            Image thumbnailImage,
            FontIcon loadingPlaceholder,
            Border overlayBorder,
            TextBlock fileNameText,
            Border flagBadge,
            Border faceHighlight,
            Border focusBorder)
        {
            Root = root;
            ThumbnailImage = thumbnailImage;
            LoadingPlaceholder = loadingPlaceholder;
            OverlayBorder = overlayBorder;
            FileNameText = fileNameText;
            FlagBadge = flagBadge;
            FaceHighlight = faceHighlight;
            FocusBorder = focusBorder;
        }

        public void Bind(ImageThumbnailViewModel item)
        {
            if (ReferenceEquals(_boundItem, item))
                return;
            Unbind();
            _boundItem = item;
            Root.DataContext = item;
            SyncAll(item);
            item.PropertyChanged += OnItemPropertyChanged;
        }

        public void Unbind()
        {
            if (_boundItem is not null)
            {
                _boundItem.PropertyChanged -= OnItemPropertyChanged;
                _boundItem = null;
            }
            Root.DataContext = null;
            ThumbnailImage.Source = null;
            LoadingPlaceholder.Visibility = Visibility.Collapsed;
            FlagBadge.Visibility = Visibility.Collapsed;
            FileNameText.Text = string.Empty;
        }

        private void SyncAll(ImageThumbnailViewModel item)
        {
            ThumbnailImage.Source = item.Thumbnail;
            LoadingPlaceholder.Visibility = item.Thumbnail is null && item.IsLoading
                ? Visibility.Visible
                : Visibility.Collapsed;
            FileNameText.Text = item.FileName;
            FlagBadge.Visibility = item.FlagVisibility;
        }

        private void OnItemPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (_boundItem is null) return;
            switch (e.PropertyName)
            {
                case nameof(ImageThumbnailViewModel.Thumbnail):
                case nameof(ImageThumbnailViewModel.IsLoading):
                    ThumbnailImage.Source = _boundItem.Thumbnail;
                    LoadingPlaceholder.Visibility = _boundItem.Thumbnail is null && _boundItem.IsLoading
                        ? Visibility.Visible
                        : Visibility.Collapsed;
                    break;
                case nameof(ImageThumbnailViewModel.FileName):
                    FileNameText.Text = _boundItem.FileName;
                    break;
                case nameof(ImageThumbnailViewModel.FlagVisibility):
                case nameof(ImageThumbnailViewModel.IsFlagged):
                    FlagBadge.Visibility = _boundItem.FlagVisibility;
                    break;
                case null or "":
                    SyncAll(_boundItem);
                    break;
            }
        }
    }

    private sealed class HeaderTileVisual
    {
        public Border Root { get; }
        public TextBlock HeaderText { get; }
        private PhotoGroup? _boundGroup;

        public HeaderTileVisual(Border root, TextBlock headerText)
        {
            Root = root;
            HeaderText = headerText;
        }

        public void Bind(PhotoGroup group)
        {
            if (ReferenceEquals(_boundGroup, group))
                return;
            Unbind();
            _boundGroup = group;
            Root.DataContext = group;
            HeaderText.Text = group.Header;
            group.PropertyChanged += OnGroupPropertyChanged;
        }

        public void Unbind()
        {
            if (_boundGroup is not null)
            {
                _boundGroup.PropertyChanged -= OnGroupPropertyChanged;
                _boundGroup = null;
            }
            Root.DataContext = null;
            HeaderText.Text = string.Empty;
        }

        private void OnGroupPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (_boundGroup is null) return;
            if (e.PropertyName is nameof(PhotoGroup.Header) or null or "")
                HeaderText.Text = _boundGroup.Header;
        }
    }

    private const string FaceHighlightTag = "FaceHighlightBorder";
    private FrameworkElement? _faceHighlightElement;

    /// <summary>
    /// Highlights the rectangle for <paramref name="region"/> over <paramref name="item"/>'s
    /// thumbnail, if that item currently has a rendered (pooled) element. Pass null for either
    /// argument to clear any active highlight. Best-effort: does nothing if the item is
    /// scrolled out of the virtualized viewport.
    /// </summary>
    public void SetFaceHighlight(ImageThumbnailViewModel? item, FaceRegion? region)
    {
        if (_faceHighlightElement is Grid previousGrid)
        {
            GetFaceHighlightBorder(previousGrid).Visibility = Visibility.Collapsed;
        }
        _faceHighlightElement = null;

        if (item is null || region is null) return;
        if (!_activeElements.TryGetValue(item, out var element))
        {
            element = _activeElements
                .FirstOrDefault(pair =>
                    pair.Key is ImageThumbnailViewModel candidate &&
                    candidate.Entry.Id == item.Entry.Id)
                .Value;
        }
        if (element is not Grid grid) return;

        var entry = item.Entry;
        if (entry.Width <= 0 || entry.Height <= 0) return;

        var border = GetFaceHighlightBorder(grid);
        var cellSize = ItemSize;
        var imageAspect = (double)entry.Width / entry.Height;
        double displayedWidth, displayedHeight;
        if (imageAspect >= 1)
        {
            displayedWidth = cellSize;
            displayedHeight = cellSize / imageAspect;
        }
        else
        {
            displayedHeight = cellSize;
            displayedWidth = cellSize * imageAspect;
        }
        var offsetX = (cellSize - displayedWidth) / 2;
        var offsetY = (cellSize - displayedHeight) / 2;

        border.Margin = new Thickness(
            offsetX + (region.X * displayedWidth),
            offsetY + (region.Y * displayedHeight),
            0, 0);
        border.Width = Math.Max(0, region.Width * displayedWidth);
        border.Height = Math.Max(0, region.Height * displayedHeight);
        border.Visibility = Visibility.Visible;
        _faceHighlightElement = grid;
    }

    private static Border GetFaceHighlightBorder(Grid grid) =>
        grid.Tag is PhotoTileVisual tile
            ? tile.FaceHighlight
            : (Border)grid.Children.First(child => child is Border border && Equals(border.Tag, FaceHighlightTag));
    private void OnPhotoTapped(object sender, TappedRoutedEventArgs e)
    {
        if (sender is FrameworkElement element && element.DataContext is ImageThumbnailViewModel vm)
        {
            // Take keyboard focus so arrow keys work after a click
            FocusPhoto(vm, FocusState.Pointer);
            HandleSelection(vm, GetModifierState());
            ItemClicked?.Invoke(this, vm);
        }
    }
    
    private void OnPhotoDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (sender is FrameworkElement element && element.DataContext is ImageThumbnailViewModel vm)
        {
            FocusPhoto(vm, FocusState.Pointer);
            // Double-tap collapses to single selection
            HandleSelection(vm, ModifierState.None);
            ItemDoubleClicked?.Invoke(this, vm);
        }
    }

    private void OnPhotoRightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (sender is not FrameworkElement element || element.DataContext is not ImageThumbnailViewModel vm) return;

        FocusPhoto(vm, FocusState.Pointer);

        // Standard Explorer behavior: right-clicking an unselected item replaces the selection
        // with just that item; right-clicking a selected item leaves multi-selection intact.
        if (!_selectedItems.Contains(vm))
        {
            HandleSelection(vm, ModifierState.None);
        }

        var args = new ContextMenuRequestedEventArgs
        {
            PrimaryItem = vm,
            Source = element,
            Position = e.GetPosition(element)
        };
        ContextMenuRequested?.Invoke(this, args);
        e.Handled = true;
    }

    private async void OnPhotoDragStarting(UIElement sender, DragStartingEventArgs args)
    {
        if (sender is not FrameworkElement element || element.DataContext is not ImageThumbnailViewModel vm) return;

        // If user starts dragging an unselected item, select it first (Explorer behavior)
        if (!_selectedItems.Contains(vm))
        {
            HandleSelection(vm, ModifierState.None);
        }

        var paths = _selectedItems.Select(i => i.Entry.FilePath).ToList();
        if (paths.Count == 0) paths.Add(vm.Entry.FilePath);

        var deferral = args.GetDeferral();
        try
        {
            await PhotoLibrarian.Services.PhotoOperationsService.PopulateDragDataAsync(args.Data, paths);
            args.AllowedOperations = DataPackageOperation.Copy;
            // Marker so in-app drop targets (e.g. tags tree) can distinguish drags that
            // originated from our own grid from arbitrary file drops from Explorer.
            args.Data.Properties[PhotoLibrarian.Services.PhotoOperationsService.TagDropFormatId] = "1";
        }
        finally
        {
            deferral.Complete();
        }
    }
    
    private void OnPhotoPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is Grid grid && grid.DataContext is ImageThumbnailViewModel vm && !_selectedItems.Contains(vm))
        {
            grid.BorderBrush = _photoHoverBrush;
        }
    }
    
    private void OnPhotoPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (sender is Grid grid && grid.DataContext is ImageThumbnailViewModel vm && !_selectedItems.Contains(vm))
        {
            grid.BorderBrush = _transparentBrush;
        }
    }

    [Flags]
    internal enum ModifierState { None = 0, Ctrl = 1, Shift = 2 }

    private static ModifierState GetModifierState()
    {
        var mods = ModifierState.None;
        var ctrl = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control);
        var shift = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Shift);
        if ((ctrl & Windows.UI.Core.CoreVirtualKeyStates.Down) == Windows.UI.Core.CoreVirtualKeyStates.Down)
            mods |= ModifierState.Ctrl;
        if ((shift & Windows.UI.Core.CoreVirtualKeyStates.Down) == Windows.UI.Core.CoreVirtualKeyStates.Down)
            mods |= ModifierState.Shift;
        return mods;
    }

    /// <summary>
    /// Updates selection based on modifier keys, then refreshes visuals and fires SelectionChanged.
    /// </summary>
    private void HandleSelection(ImageThumbnailViewModel vm, ModifierState mods)
    {
        if (mods.HasFlag(ModifierState.Shift) && _anchorItem != null)
        {
            // Range selection from anchor to vm (in flat group-order)
            var range = GetItemRange(_anchorItem, vm);
            if (!mods.HasFlag(ModifierState.Ctrl))
                _selectedItems.Clear();
            foreach (var item in range)
                _selectedItems.Add(item);
            _primaryItem = vm;
        }
        else if (mods.HasFlag(ModifierState.Ctrl))
        {
            // Toggle this item
            if (!_selectedItems.Remove(vm))
                _selectedItems.Add(vm);
            _anchorItem = vm;
            _primaryItem = _selectedItems.Contains(vm) ? vm : _selectedItems.FirstOrDefault();
        }
        else
        {
            // Plain click: clear and select only this
            _selectedItems.Clear();
            _selectedItems.Add(vm);
            _anchorItem = vm;
            _primaryItem = vm;
        }

        RefreshAllSelectionVisuals();
        SelectionChanged?.Invoke(this, _selectedItems.ToList());
    }

    /// <summary>
    /// Returns all items between (inclusive) two endpoints in the current flat group order.
    /// </summary>
    private List<ImageThumbnailViewModel> GetItemRange(ImageThumbnailViewModel a, ImageThumbnailViewModel b)
    {
        var flat = new List<ImageThumbnailViewModel>();
        if (_groups == null) return flat;
        foreach (var group in _groups)
        {
            if (group.Items == null) continue;
            foreach (var item in group.Items)
                flat.Add(item);
        }
        int ia = flat.IndexOf(a);
        int ib = flat.IndexOf(b);
        if (ia < 0 || ib < 0) return new List<ImageThumbnailViewModel> { b };
        if (ia > ib) (ia, ib) = (ib, ia);
        return flat.GetRange(ia, ib - ia + 1);
    }

    /// <summary>
    /// Walks all currently-realized elements and updates their selection border.
    /// </summary>
    private void RefreshAllSelectionVisuals(bool notifyAutomation = true)
    {
        foreach (var kvp in _activeElements)
        {
            if (kvp.Key is ImageThumbnailViewModel vm)
            {
                ApplySelectionVisual(kvp.Value, _selectedItems.Contains(vm));
                ApplyPhotoFocusVisual(kvp.Value, vm);
            }
        }
        if (notifyAutomation) NotifyPhotoSelectionChanged();
    }

    /// <summary>
    /// Clears the current selection (e.g. when filter changes). Fires SelectionChanged.
    /// </summary>
    public void ClearSelection()
    {
        if (_selectedItems.Count == 0 && _primaryItem == null) return;
        _selectedItems.Clear();
        _anchorItem = null;
        _primaryItem = null;
        RefreshAllSelectionVisuals();
        SelectionChanged?.Invoke(this, Array.Empty<ImageThumbnailViewModel>());
    }

    /// <summary>
    /// Restores a path-preserved selection after the grid result set has been rebuilt.
    /// </summary>
    public void RestoreSelection(
        IReadOnlyCollection<ImageThumbnailViewModel> selected,
        ImageThumbnailViewModel? primary,
        bool scrollIntoView = false)
    {
        _selectedItems.Clear();
        foreach (var item in selected)
            _selectedItems.Add(item);

        _primaryItem = primary;
        _anchorItem = primary;
        _focusedItem = primary;
        RefreshAllSelectionVisuals();
        if (scrollIntoView && primary is not null)
            ScrollItemIntoView(primary);
    }
    
    private void ApplySelectionVisual(FrameworkElement element, bool selected)
    {
        if (element is Grid grid)
        {
            var desired = selected ? _photoSelectionBrush : _transparentBrush;
            if (!ReferenceEquals(grid.BorderBrush, desired))
                grid.BorderBrush = desired;
        }
    }

    // =================================================================
    //  Keyboard navigation
    // =================================================================

    /// <summary>
    /// Returns the flattened, ordered list of all photo items across groups (in display order).
    /// </summary>
    private List<ImageThumbnailViewModel> GetFlatItems()
    {
        var flat = new List<ImageThumbnailViewModel>();
        if (_groups == null) return flat;
        foreach (var group in _groups)
        {
            if (group.Items == null) continue;
            foreach (var item in group.Items) flat.Add(item);
        }
        return flat;
    }

    /// <summary>
    /// Returns the (top Y, height) of an item's row in the virtual canvas, or null if not found.
    /// Used for scroll-into-view.
    /// </summary>
    private (double Top, double Height)? GetItemRowBounds(ImageThumbnailViewModel vm)
    {
        if (_groups == null || _columnCount < 1) return null;
        double cellSize = ItemSize + ItemSpacing;
        double currentY = 0;
        foreach (var group in _groups)
        {
            currentY += HeaderHeight;
            int count = group.Items?.Count ?? 0;
            if (group.Items != null)
            {
                int idx = group.Items.IndexOf(vm);
                if (idx >= 0)
                {
                    int row = idx / _columnCount;
                    return (currentY + row * cellSize, ItemSize);
                }
            }
            int rows = (int)Math.Ceiling((double)count / _columnCount);
            currentY += rows * cellSize;
        }
        return null;
    }

    private void ScrollItemIntoView(ImageThumbnailViewModel vm)
    {
        var bounds = GetItemRowBounds(vm);
        if (bounds == null) return;
        double top = bounds.Value.Top;
        double bottom = top + bounds.Value.Height;
        double viewTop = ScrollContainer.VerticalOffset;
        double viewBottom = viewTop + ScrollContainer.ViewportHeight;

        if (top < viewTop)
        {
            ScrollContainer.ChangeView(null, top, null, disableAnimation: true);
        }
        else if (bottom > viewBottom)
        {
            ScrollContainer.ChangeView(null, bottom - ScrollContainer.ViewportHeight, null, disableAnimation: true);
        }
    }

    /// <summary>
    /// Handles arrow keys, Home/End, PageUp/PageDown, Ctrl+A, Enter, Escape for grid-style navigation.
    /// </summary>
    private void OnGridKeyDown(object sender, KeyRoutedEventArgs e) =>
        e.Handled = HandlePhotoKey(e.Key, GetModifierState());

    internal bool HandlePhotoKey(Windows.System.VirtualKey key, ModifierState mods)
    {
        if (ItemsSource is not null || _groups is null) return false;

        var flat = GetFlatItems();
        if (flat.Count == 0) return false;

        bool shift = mods.HasFlag(ModifierState.Shift);
        bool ctrl  = mods.HasFlag(ModifierState.Ctrl);

        // Ctrl+A — select all
        if (ctrl && key == Windows.System.VirtualKey.A)
        {
            _selectedItems.Clear();
            foreach (var v in flat) _selectedItems.Add(v);
            _primaryItem ??= flat[0];
            _anchorItem ??= flat[0];
            RefreshAllSelectionVisuals();
            SelectionChanged?.Invoke(this, _selectedItems.ToList());
            return true;
        }

        var focused = _focusedItem ?? _primaryItem;
        if ((key == Windows.System.VirtualKey.Application ||
             (shift && key == Windows.System.VirtualKey.F10)) && focused is not null)
        {
            RequestPhotoContextMenu(focused);
            return true;
        }

        if (key == Windows.System.VirtualKey.Space && focused is not null)
        {
            HandleSelection(focused, mods);
            return true;
        }

        // Enter — open the focused photo, even when Ctrl+arrow left it unselected.
        if (key == Windows.System.VirtualKey.Enter && focused is not null)
        {
            HandleSelection(focused, ModifierState.None);
            ItemDoubleClicked?.Invoke(this, focused);
            return true;
        }

        // Escape — clear selection
        if (key == Windows.System.VirtualKey.Escape)
        {
            ClearSelection();
            return true;
        }

        // F — toggle flag on the current selection
        if (!ctrl && !shift && key == Windows.System.VirtualKey.F)
        {
            FlagToggleRequested?.Invoke(this, EventArgs.Empty);
            return true;
        }

        // Arrow keys / Home / End / PageUp / PageDown — figure out target index
        int currentIndex = focused != null ? flat.IndexOf(focused) : -1;
        if (currentIndex < 0) currentIndex = 0;

        int targetIndex = currentIndex;
        int cols = Math.Max(1, _columnCount);
        // Approximate "page" rows from current viewport height
        int rowsPerPage = Math.Max(1, (int)(ScrollContainer.ViewportHeight / (ItemSize + ItemSpacing)));

        switch (key)
        {
            case Windows.System.VirtualKey.Left:
                targetIndex = Math.Max(0, currentIndex - 1);
                break;
            case Windows.System.VirtualKey.Right:
                targetIndex = Math.Min(flat.Count - 1, currentIndex + 1);
                break;
            case Windows.System.VirtualKey.Up:
                targetIndex = Math.Max(0, currentIndex - cols);
                break;
            case Windows.System.VirtualKey.Down:
                targetIndex = Math.Min(flat.Count - 1, currentIndex + cols);
                break;
            case Windows.System.VirtualKey.Home:
                targetIndex = 0;
                break;
            case Windows.System.VirtualKey.End:
                targetIndex = flat.Count - 1;
                break;
            case Windows.System.VirtualKey.PageUp:
                targetIndex = Math.Max(0, currentIndex - cols * rowsPerPage);
                break;
            case Windows.System.VirtualKey.PageDown:
                targetIndex = Math.Min(flat.Count - 1, currentIndex + cols * rowsPerPage);
                break;
            default:
                return false;
        }

        if (targetIndex == currentIndex && focused != null && !shift)
        {
            // Already at edge; still mark handled so arrow keys don't move focus elsewhere
            return true;
        }

        var target = flat[targetIndex];

        if (ctrl && !shift)
        {
            FocusPhoto(target, FocusState.Keyboard, scrollIntoView: true);
            return true;
        }

        if (shift)
        {
            // Extend selection from anchor (which stays fixed) to the new cursor position
            _anchorItem ??= _primaryItem ?? target;
            _selectedItems.Clear();
            foreach (var v in GetItemRange(_anchorItem, target)) _selectedItems.Add(v);
            _primaryItem = target;
        }
        else
        {
            // Plain navigation — single-select, move anchor too
            _selectedItems.Clear();
            _selectedItems.Add(target);
            _anchorItem = target;
            _primaryItem = target;
        }

        RefreshAllSelectionVisuals();
        SelectionChanged?.Invoke(this, _selectedItems.ToList());
        FocusPhoto(target, FocusState.Keyboard, scrollIntoView: true);

        return true;
    }
    
    /// <summary>
    /// Creates a group header element with cached visual handle and shared theme brushes.
    /// </summary>
    private FrameworkElement CreateHeaderElement()
    {
        var border = new Border
        {
            Height = HeaderHeight,
            Padding = new Thickness(12, 8, 12, 8),
            Background = _headerBackgroundBrush,
            CornerRadius = new CornerRadius(4)
        };
        
        var text = new TextBlock
        {
            FontSize = 16,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = _headerForegroundBrush
        };
        
        border.Child = text;
        border.Tag = new HeaderTileVisual(border, text);
        return border;
    }
}
