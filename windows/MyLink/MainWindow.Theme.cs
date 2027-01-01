using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace MyLink;

public partial class MainWindow
{
    internal string? ThemePathOverride { get; init; }
    internal ThemePalette CurrentTheme { get; private set; } = AppTheme.All[0];

    internal void ApplyTheme(string id, bool persist = false)
    {
        var palette = AppTheme.Find(id);
        CurrentTheme = palette;
        AppTheme.Apply(Resources, palette);
        if (persist) AppTheme.SaveId(palette.Id, ThemePathOverride);
        RefreshThemeCards();
        RefreshAssist();
        if (featuresReady) RefreshListeners();
        if (MenuOpen)
        {
            var activeTab = SecurityTabPage.IsVisible ? TrustTab
                : HistoryPage.IsVisible ? HistoryTab
                : ChangelogPage.IsVisible ? ChangelogTab
                : FeaturesTab;
            activeTab.Background = (Brush)Resources["Blue"];
            activeTab.Foreground = Brushes.White;
        }
    }

    internal void InitializeTheme()
    {
        ApplyTheme(AppTheme.LoadSavedId(ThemePathOverride), persist: false);
    }

    private void RefreshThemeCards()
    {
        if (ThemeNavyButton == null) return;
        foreach (var (button, check, id) in new (Button, FrameworkElement, string)[]
        {
            (ThemeNavyButton, ThemeNavyCheck, "navy"),
            (ThemeMistButton, ThemeMistCheck, "mist"),
            (ThemeMidnightButton, ThemeMidnightCheck, "midnight"),
            (ThemeForestButton, ThemeForestCheck, "forest"),
        })
        {
            bool selected = string.Equals(CurrentTheme.Id, id, StringComparison.OrdinalIgnoreCase);
            check.Visibility = VisibleIf(selected);
            button.BorderBrush = selected ? (Brush)Resources["Blue"] : (Brush)Resources["SurfaceBorder"];
            button.BorderThickness = selected ? new Thickness(2) : new Thickness(1);
        }
    }

    private void SelectThemeClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id })
        {
            ApplyTheme(id, persist: true);
            InfoSafety($"已切換至「{CurrentTheme.Name}」佈景主題，設定已自動保存。");
        }
    }
}
