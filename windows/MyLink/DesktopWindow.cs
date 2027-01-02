using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace MyLink;

internal sealed class DesktopWindow : Window
{
    private static readonly Brush BarBg = new SolidColorBrush(Color.FromRgb(15, 26, 46));
    private static readonly Brush BarBorder = new SolidColorBrush(Color.FromRgb(30, 51, 84));
    private static readonly Brush TabActiveBg = new SolidColorBrush(Color.FromRgb(32, 59, 104));
    private static readonly Brush TabInactiveBg = new SolidColorBrush(Color.FromRgb(22, 38, 66));
    private static readonly Brush TabHoverBg = new SolidColorBrush(Color.FromRgb(27, 49, 86));
    private static readonly Brush AccentBlue = new SolidColorBrush(Color.FromRgb(56, 189, 248));
    private static readonly Brush BadgeBg = new SolidColorBrush(Color.FromRgb(15, 23, 42));
    private static readonly Brush ActionBg = new SolidColorBrush(Color.FromRgb(30, 41, 59));
    private static readonly Brush ActionHoverBg = new SolidColorBrush(Color.FromRgb(51, 65, 85));
    private static readonly Brush MergeBg = new SolidColorBrush(Color.FromRgb(22, 78, 99));
    private static readonly Brush TextPrimary = new SolidColorBrush(Color.FromRgb(248, 250, 252));
    private static readonly Brush TextMuted = new SolidColorBrush(Color.FromRgb(203, 213, 225));
    private static readonly Brush CloseHoverBg = new SolidColorBrush(Color.FromRgb(220, 38, 38));

    private readonly List<DesktopPane> panes = [];
    private readonly Border tabBar;
    private readonly StackPanel tabStrip = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Bottom };
    private readonly ScrollViewer tabScroll;
    private readonly Button mergeButton;
    private readonly Button dashboardButton;
    private readonly Border contentHost = new() { Background = new SolidColorBrush(Color.FromRgb(17, 32, 58)) };

    private DesktopPane? activePane;
    private bool canMerge;
    private bool fullscreen;
    private WindowState previousState = WindowState.Normal;
    private bool forceClosing;

    internal IReadOnlyList<DesktopPane> Panes => panes;
    internal DesktopPane? ActivePane => activePane;
    internal bool IsFullscreen => fullscreen;

    internal event Action? DashboardRequested;
    internal event Action<DesktopPane>? ActivePaneChanged;
    internal event Action<DesktopWindow>? WindowClosed;

    internal DesktopWindow(string name) : this(new DesktopPane(name)) { }

    internal DesktopWindow(DesktopPane initialPane)
    {
        Background = new SolidColorBrush(Color.FromRgb(17, 32, 58));
        FontFamily = new FontFamily("Microsoft JhengHei UI");
        Width = Math.Min(1180, SystemParameters.WorkArea.Width * .92);
        Height = Math.Min(800, SystemParameters.WorkArea.Height * .92);
        MinWidth = 420;
        MinHeight = 280;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        tabScroll = new ScrollViewer
        {
            Content = tabStrip,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Focusable = false,
            Padding = new Thickness(6, 0, 6, 0)
        };
        tabScroll.PreviewMouseWheel += (_, e) =>
        {
            tabScroll.ScrollToHorizontalOffset(tabScroll.HorizontalOffset - e.Delta * 0.6);
            e.Handled = true;
        };

        mergeButton = MakeBarButton("↙ 合併分頁", "將此獨立視窗合併回主遠端分頁視窗", MergeBg);
        mergeButton.Visibility = Visibility.Collapsed;
        mergeButton.Click += (_, _) => activePane?.RequestReattach();

        dashboardButton = MakeBarButton("＋ 主控台", "開啟 MyLink 主控台以連線其他電腦", ActionBg);
        dashboardButton.Click += (_, _) => DashboardRequested?.Invoke();

        var rightActions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 8, 0)
        };
        rightActions.Children.Add(mergeButton);
        rightActions.Children.Add(dashboardButton);

        var barDock = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(rightActions, Dock.Right);
        barDock.Children.Add(rightActions);
        barDock.Children.Add(tabScroll);

        tabBar = new Border
        {
            Height = 38,
            Background = BarBg,
            BorderBrush = BarBorder,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = barDock
        };

        var outer = new Grid();
        outer.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        outer.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        Grid.SetRow(tabBar, 0);
        Grid.SetRow(contentHost, 1);
        outer.Children.Add(tabBar);
        outer.Children.Add(contentHost);
        Content = outer;

        Activated += (_, _) => activePane?.OnActivatedTab();
        Deactivated += (_, _) => activePane?.OnDeactivatedTab();
        PreviewKeyDown += OnWindowPreviewKeyDown;
        Closing += (_, e) =>
        {
            if (!forceClosing && ShowInTaskbar && panes.Count > 1)
            {
                var result = MessageBox.Show(this,
                    $"目前仍有 {panes.Count} 個遠端連線分頁，確定要關閉此視窗並中斷全部連線嗎？",
                    "MyLink Personal", MessageBoxButton.YesNo, MessageBoxImage.Question);
                if (result != MessageBoxResult.Yes)
                {
                    e.Cancel = true;
                    return;
                }
            }
        };
        Closed += (_, _) =>
        {
            foreach (var pane in panes.ToArray())
            {
                pane.TabMetadataChanged -= OnPaneMetadataChanged;
                pane.DetachFromHost();
            }
            contentHost.Child = null;
            WindowClosed?.Invoke(this);
        };

        AddPane(initialPane, select: true);
    }

    internal void SetCanMerge(bool value)
    {
        if (canMerge == value) return;
        canMerge = value;
        RefreshTabBar();
    }

    internal void ForceClose()
    {
        forceClosing = true;
        Close();
    }

    internal void ToggleFullscreen()
    {
        if (!fullscreen) previousState = WindowState;
        fullscreen = !fullscreen;
        WindowState = WindowState.Normal;
        WindowStyle = fullscreen ? WindowStyle.None : WindowStyle.SingleBorderWindow;
        ResizeMode = fullscreen ? ResizeMode.NoResize : ResizeMode.CanResize;
        WindowState = fullscreen ? WindowState.Maximized : previousState;
        RefreshTabBarVisibility();
        activePane?.SyncFullscreenButton();
    }

    internal void AddPane(DesktopPane pane, bool select = true)
    {
        if (panes.Contains(pane))
        {
            if (select) SelectPane(pane);
            return;
        }
        panes.Add(pane);
        pane.AttachTo(this);
        pane.TabMetadataChanged += OnPaneMetadataChanged;
        if (select || activePane == null) SelectPane(pane);
        else RefreshTabBar();
    }

    internal void SelectPane(DesktopPane pane)
    {
        if (!panes.Contains(pane)) return;
        if (ReferenceEquals(activePane, pane))
        {
            if (!ReferenceEquals(contentHost.Child, pane.Root)) contentHost.Child = pane.Root;
            RefreshTabBar();
            return;
        }
        activePane?.OnDeactivatedTab();
        activePane = pane;
        contentHost.Child = pane.Root;
        RefreshTabBar();
        pane.OnActivatedTab();
        ActivePaneChanged?.Invoke(pane);
    }

    /// <summary>
    /// Removes a pane from this window without disposing its remote session (used for detach/reattach).
    /// Returns the remaining pane count.
    /// </summary>
    internal int ExtractPane(DesktopPane pane)
    {
        int idx = panes.IndexOf(pane);
        if (idx < 0) return panes.Count;
        bool wasActive = ReferenceEquals(activePane, pane);
        pane.TabMetadataChanged -= OnPaneMetadataChanged;
        pane.DetachFromHost();
        panes.RemoveAt(idx);
        if (wasActive)
        {
            contentHost.Child = null;
            activePane = null;
            if (panes.Count > 0)
            {
                var next = panes[Math.Min(idx, panes.Count - 1)];
                SelectPane(next);
            }
        }
        else RefreshTabBar();
        return panes.Count;
    }

    /// <summary>
    /// Removes a pane and disposes its UI timers/surfaces when a session ends.
    /// Automatically closes this window when no panes remain.
    /// </summary>
    internal int RemovePane(DesktopPane pane, bool closeIfEmpty = true)
    {
        int remaining = ExtractPane(pane);
        pane.DisposePane();
        if (remaining == 0 && closeIfEmpty) ForceClose();
        return remaining;
    }

    private void OnPaneMetadataChanged() => RefreshTabBar();

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (panes.Count <= 1 || activePane?.ForwardingModifiers == true) return;
        if (e.Key == Key.Tab && (Keyboard.Modifiers & ModifierKeys.Control) != 0 &&
            (Keyboard.Modifiers & (ModifierKeys.Alt | ModifierKeys.Windows)) == 0)
        {
            int idx = activePane == null ? 0 : panes.IndexOf(activePane);
            int step = (Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? -1 : 1;
            int next = (idx + step + panes.Count) % panes.Count;
            SelectPane(panes[next]);
            e.Handled = true;
        }
    }

    private void RefreshTabBarVisibility()
    {
        tabBar.Visibility = fullscreen && panes.Count <= 1 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void RefreshTabBar()
    {
        RefreshTabBarVisibility();
        mergeButton.Visibility = canMerge && panes.Count == 1 ? Visibility.Visible : Visibility.Collapsed;
        Title = activePane == null
            ? "MyLink 遠端桌面"
            : panes.Count > 1 ? $"{activePane.WindowTitle}（共 {panes.Count} 台）" : activePane.WindowTitle;

        tabStrip.Children.Clear();
        bool showDetach = panes.Count > 1;
        foreach (var pane in panes)
            tabStrip.Children.Add(BuildTabItem(pane, ReferenceEquals(pane, activePane), showDetach));
    }

    private Border BuildTabItem(DesktopPane pane, bool isActive, bool showDetach)
    {
        var item = new Border
        {
            Height = 32,
            Margin = new Thickness(0, 5, 4, 0),
            Padding = new Thickness(10, 0, 6, 0),
            CornerRadius = new CornerRadius(7, 7, 0, 0),
            Background = isActive ? TabActiveBg : TabInactiveBg,
            BorderBrush = isActive ? AccentBlue : Brushes.Transparent,
            BorderThickness = new Thickness(0, 0, 0, isActive ? 2 : 0),
            Cursor = Cursors.Hand,
            ToolTip = $"{pane.PeerName} · {pane.RouteBadge}"
        };

        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

        var dot = new Ellipse
        {
            Width = 7, Height = 7,
            Fill = pane.RouteDotBrush,
            Margin = new Thickness(0, 0, 7, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        row.Children.Add(dot);

        var name = new TextBlock
        {
            Text = pane.PeerName,
            Foreground = isActive ? TextPrimary : TextMuted,
            FontWeight = isActive ? FontWeights.SemiBold : FontWeights.Normal,
            FontSize = 12.5,
            MaxWidth = 155,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        row.Children.Add(name);

        var badge = new Border
        {
            Background = BadgeBg,
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(5, 1, 5, 1),
            Margin = new Thickness(7, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = pane.RouteBadge,
                Foreground = pane.RouteDotBrush,
                FontSize = 10.5,
                FontWeight = FontWeights.SemiBold
            }
        };
        row.Children.Add(badge);

        if (pane.Listening)
        {
            row.Children.Add(new TextBlock
            {
                Text = "🔊",
                FontSize = 11,
                Foreground = TextPrimary,
                Margin = new Thickness(5, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = "遠端聲音播放中"
            });
        }

        if (showDetach)
        {
            var detach = MakeTabIconButton("↗", "獨立成新視窗（適合多螢幕並排）", ActionHoverBg);
            detach.Margin = new Thickness(6, 0, 0, 0);
            detach.Click += (_, e) => { e.Handled = true; pane.RequestDetach(); };
            row.Children.Add(detach);
        }

        var close = MakeTabIconButton("×", "中斷並關閉此分頁", CloseHoverBg);
        close.FontSize = 14;
        close.Margin = new Thickness(showDetach ? 2 : 6, 0, 0, 0);
        close.Click += (_, e) => { e.Handled = true; pane.RequestClose(); };
        row.Children.Add(close);

        item.Child = row;
        item.MouseEnter += (_, _) => { if (!ReferenceEquals(pane, activePane)) item.Background = TabHoverBg; };
        item.MouseLeave += (_, _) => { if (!ReferenceEquals(pane, activePane)) item.Background = TabInactiveBg; };
        item.MouseLeftButtonDown += (_, e) =>
        {
            if (e.Handled) return;
            SelectPane(pane);
        };
        item.MouseDown += (_, e) =>
        {
            if (e.ChangedButton == MouseButton.Middle)
            {
                e.Handled = true;
                pane.RequestClose();
            }
        };
        return item;
    }

    private static Button MakeTabIconButton(string glyph, string tip, Brush hoverBg)
    {
        var btn = new Button
        {
            Content = glyph,
            ToolTip = tip,
            Width = 20, Height = 20,
            FontSize = 12,
            Foreground = TextMuted,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Focusable = false,
            Cursor = Cursors.Hand,
            VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetName(btn, tip);
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(4));
        border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(BackgroundProperty));
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
        presenter.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(presenter);
        btn.Template = new ControlTemplate(typeof(Button)) { VisualTree = border };
        btn.MouseEnter += (_, _) => { btn.Background = hoverBg; btn.Foreground = Brushes.White; };
        btn.MouseLeave += (_, _) => { btn.Background = Brushes.Transparent; btn.Foreground = TextMuted; };
        return btn;
    }

    private static Button MakeBarButton(string text, string tip, Brush normalBg)
    {
        var btn = new Button
        {
            Content = text,
            ToolTip = tip,
            Height = 26,
            Padding = new Thickness(10, 0, 10, 0),
            Margin = new Thickness(4, 0, 0, 0),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = TextPrimary,
            Background = normalBg,
            BorderThickness = new Thickness(0),
            Focusable = false,
            Cursor = Cursors.Hand
        };
        AutomationProperties.SetName(btn, text);
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
        border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(BackgroundProperty));
        border.SetValue(Border.PaddingProperty, new TemplateBindingExtension(PaddingProperty));
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
        presenter.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(presenter);
        btn.Template = new ControlTemplate(typeof(Button)) { VisualTree = border };
        btn.MouseEnter += (_, _) => btn.Opacity = 0.85;
        btn.MouseLeave += (_, _) => btn.Opacity = 1.0;
        return btn;
    }

    // -------------------------------------------------------------------------
    // Compatibility forwarding to ActivePane (for existing automated tests & tools)
    // -------------------------------------------------------------------------
    private DesktopPane Pane => activePane ?? throw new InvalidOperationException("DesktopWindow has no active pane.");

    internal static BitmapSource Decode(byte[] jpeg, bool direct = false) => DesktopPane.Decode(jpeg, direct);

    internal Button ResetInput => Pane.ResetInput;
    internal InputStatus? LastInput => activePane?.LastInput;
    internal RouteStatus? Route => activePane?.Route;
    internal bool ViewOnly { get => activePane?.ViewOnly == true; set { if (activePane != null) activePane.ViewOnly = value; } }
    internal bool ShortcutsReady => activePane?.ShortcutsReady == true;
    internal bool ForwardingModifiers => activePane?.ForwardingModifiers == true;
    internal Button SendSasButton => Pane.SendSasButton;
    internal ServiceStage CurrentServiceStage => activePane?.CurrentServiceStage ?? ServiceStage.NormalDesktop;
    internal Button OpenPlayer => Pane.OpenPlayer;
    internal VideoStatus Video => activePane?.Video ?? default;
    internal ComboBox SourcePicker => Pane.SourcePicker;
    internal CaptureMode? ActiveMode => activePane?.ActiveMode;
    internal bool Direct => activePane?.Direct == true;
    internal bool Modern => activePane?.Modern == true;
    internal bool HasFrame => activePane?.HasFrame == true;
    internal Button Disconnect => Pane.Disconnect;
    internal long FramesPresented => activePane?.FramesPresented ?? 0;
    internal string ActualCodec => activePane?.ActualCodec ?? "JPEG";
    internal bool ToolsVisible => activePane?.ToolsVisible == true;
    internal bool Pinned => activePane?.Pinned == true;
    internal Button Speaker => Pane.Speaker;
    internal string SoundStatus => activePane?.SoundStatus ?? "";
    internal bool Listening => activePane?.Listening == true;
    internal ComboBox ScalePicker => Pane.ScalePicker;
    internal ComboBox CodecPicker => Pane.CodecPicker;
    internal ComboBox QualityPicker => Pane.QualityPicker;
    internal ComboBox ResolutionPicker => Pane.ResolutionPicker;
    internal ComboBox FpsPicker => Pane.FpsPicker;
    internal VideoSettings Selection => Pane.Selection;
    internal CheckBox LocalPaste => Pane.LocalPaste;
    internal CheckBox RemoteCopy => Pane.RemoteCopy;
    internal Button CancelPaste => Pane.CancelPaste;
    internal string PasteMessage => activePane?.PasteMessage ?? "";
    internal bool TreeEnabled => activePane?.TreeEnabled == true;
    internal bool PlaceEnabled => activePane?.PlaceEnabled == true;
    internal Button ListButton => Pane.ListButton;
    internal Button ClearTransfers => Pane.ClearTransfers;
    internal Dictionary<int, Button> TransferButtons => Pane.TransferButtons;
    internal Button AllToLocal => Pane.AllToLocal;
    internal Button AllToRemote => Pane.AllToRemote;
    internal Button CustomOrder => Pane.CustomOrder;
    internal IReadOnlyList<int> TransferOrder => activePane?.TransferOrder ?? [];
    internal bool ListVisible => activePane?.ListVisible == true;
    internal Button ContinueQueue => Pane.ContinueQueue;
    internal bool CenterEnabled => activePane?.CenterEnabled == true;
    internal IReadOnlyList<int> Jobs => activePane?.Jobs ?? [];

    internal Action<int[]>? ChooseTransfer { get => Pane.ChooseTransfer; set => Pane.ChooseTransfer = value; }
    internal Action<int>? RemoveTransfer { get => Pane.RemoveTransfer; set => Pane.RemoveTransfer = value; }
    internal Action<int, string>? JobAction { get => Pane.JobAction; set => Pane.JobAction = value; }
    internal Action<int, int>? ReorderJobs { get => Pane.ReorderJobs; set => Pane.ReorderJobs = value; }

    internal event Action<DesktopInput>? Control
    {
        add => Pane.Control += value;
        remove => Pane.Control -= value;
    }
    internal event Action<byte[], DesktopVideo, double, double>? VideoPresented
    {
        add => Pane.VideoPresented += value;
        remove => Pane.VideoPresented -= value;
    }

    internal bool HevcDecodeFailed { get => activePane?.HevcDecodeFailed == true; set { if (activePane != null) activePane.HevcDecodeFailed = value; } }
    internal void EnableText() => Pane.EnableText();
    internal void Display(ImageSource? frame, long elapsed, int bytes) => Pane.Display(frame, elapsed, bytes);
    internal Button JobButton(int id) => Pane.JobButton(id);
    internal Button RemoveButton(int id) => Pane.RemoveButton(id);
    internal void HideTools() => activePane?.HideTools();
    internal void EnableTransferList(bool batches = true) => Pane.EnableTransferList(batches);
    internal void EnableCenter() => Pane.EnableCenter();
    internal void AddTransfer(int id, string first, int count) => Pane.AddTransfer(id, first, count);
    internal void MarkTransfer(int[] order) => Pane.MarkTransfer(order);
    internal void RemoveTransferRow(int id) => Pane.RemoveTransferRow(id);
    internal void ClearTransferRows() => Pane.ClearTransferRows();
    internal void ShowQueue(bool pending, int[] order, int completed = 0) => Pane.ShowQueue(pending, order, completed);
    internal void DisplayJob(int id, int index, string state, string command) => Pane.DisplayJob(id, index, state, command);
    internal void JobProgress(int id, int percent) => Pane.JobProgress(id, percent);
    internal void MoveRow(int id, int target) => Pane.MoveRow(id, target);
}
