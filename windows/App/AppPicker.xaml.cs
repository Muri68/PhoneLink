using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace PhoneLink;

public partial class AppPicker : Window
{
    sealed record Row(string Package, string Name, string Note, bool IsOpen)
    {
        public override string ToString() => Name; // what screen readers say
    }

    readonly Model m;
    List<Row> rows = [];

    public AppPicker(Model model)
    {
        m = model;
        InitializeComponent();
        m.PropertyChanged += OnChanged;
        Closed += (_, _) => m.PropertyChanged -= OnChanged;
        Loaded += (_, _) => { Search.Focus(); Model.Go(m.LoadAppNames()); }; // picks up newly installed apps
        Draw();
    }

    void OnChanged(object? s, PropertyChangedEventArgs e) => Draw();

    void Draw()
    {
        List<Row> now = [.. Apps.Match(m.AppNames, Search.Text, m.RecentApps).Select(p =>
            new Row(p, m.AppName(p), m.IsOpen(p) ? "Open" : m.RecentApps.Contains(p) ? "Recent" : "", m.IsOpen(p)))];
        if (!now.SequenceEqual(rows)) List.ItemsSource = rows = now;
        Empty.Text = rows.Count > 0 ? "" : m.LoadingApps ? "Getting your apps from the phone…" : "No apps found";
        Updating.Visibility = m.LoadingApps ? Visibility.Visible : Visibility.Collapsed;
        RefreshButton.IsEnabled = m.Ready && !m.LoadingApps;
    }

    void Open(Row row) { Close(); m.OpenApp(row.Package); }

    void OnSearch(object s, TextChangedEventArgs e) { if (IsInitialized) Draw(); }
    void OnSearchKey(object s, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && rows.Count > 0) { e.Handled = true; Open(rows[0]); }
        else if (e.Key == Key.Down && rows.Count > 0)
        {
            e.Handled = true;
            List.SelectedIndex = 0;
            (List.ItemContainerGenerator.ContainerFromIndex(0) as UIElement)?.Focus();
        }
    }

    void OnListKey(object s, KeyEventArgs e) { if (e.Key == Key.Enter && e.OriginalSource is not Button && List.SelectedItem is Row r) Open(r); }

    void OnClick(object s, MouseButtonEventArgs e)
    {
        for (var d = e.OriginalSource as DependencyObject; d is Visual; d = VisualTreeHelper.GetParent(d))
        {
            if (d is ButtonBase or ScrollBar) return;
            if (d is ListBoxItem { DataContext: Row r }) { Open(r); return; }
        }
    }

    void OnCloseApp(object s, RoutedEventArgs e) { if (s is FrameworkElement { DataContext: Row r }) m.CloseApp(r.Package); }
    void OnRefresh(object s, RoutedEventArgs e) => Model.Go(m.LoadAppNames(again: true));
    void OnCancel(object s, RoutedEventArgs e) => Close();
}
