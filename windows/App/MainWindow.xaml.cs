using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace PhoneLink;

public partial class MainWindow : Window
{
    readonly Model m;
    bool drawing;

    public MainWindow(Model model)
    {
        m = model;
        InitializeComponent();
        Height = Math.Min(Height, SystemParameters.WorkArea.Height); // small laptops
        DataContext = m;
        m.PropertyChanged += (_, _) => Draw();
        Draw();
    }

    static Visibility If(bool show) => show ? Visibility.Visible : Visibility.Collapsed;

    void Draw()
    {
        drawing = true;
        bool ready = m.Ready, several = m.Devices.Count > 1;
        Dot.Fill = ready ? Brushes.LimeGreen : Brushes.Gray;
        PhoneName.Text = m.Device?.Model ?? "No phone";
        PhoneName.Visibility = If(!several);
        Phones.Visibility = If(several);
        if (!ReferenceEquals(Phones.ItemsSource, m.Devices)) Phones.ItemsSource = m.Devices;
        Phones.SelectedItem = m.Device;
        Kind.Text = m.Device is { } d && !several ? d.IsWireless ? "Wi-Fi" : "USB" : "";
        BatteryText.Text = m.Battery is { } b ? $"{b.Level}%{(b.Charging ? " ⚡" : "")}" : "";
        BatteryText.Foreground = m.Battery is { Level: <= 20, Charging: false } ? Brushes.OrangeRed : Foreground;
        BusyBar.Visibility = If(m.Busy);
        WifiButton.Content = ready ? m.Device!.IsWireless ? "Turn off Wi-Fi access" : "Go wireless" : "Reconnect over Wi-Fi";
        WifiButton.Visibility = If(ready || m.CanReconnect);
        WifiButton.IsEnabled = !m.Busy;
        StatusText.Text = m.Status;
        StatusText.ToolTip = m.Status;
        Setup.Visibility = If(m.NeedsScrcpy);
        MirrorButton.Content = m.Mirroring ? "Stop mirroring" : "Mirror phone";
        MirrorButton.IsEnabled = ready || m.Mirroring;
        ScreenshotButton.IsEnabled = ready && !m.Busy;
        RecordButton.Content = m.Recording ? "■ Stop recording" : "Record";
        RecordButton.IsEnabled = ready || m.Recording;
        RotateButton.IsEnabled = ready && !m.Rotating;
        AutoRotateButton.IsEnabled = ready && !m.Rotating && m.RotationChanged;
        AppButton.IsEnabled = ready;
        DropButton.IsEnabled = ready && !m.Busy;
        UpButton.IsEnabled = ready && m.Folder != "/sdcard";
        Places.IsEnabled = RefreshButton.IsEnabled = ready;
        FolderText.Text = m.Folder == "/sdcard" ? "Phone storage" : m.Folder[(m.Folder.LastIndexOf('/') + 1)..];
        if (!ReferenceEquals(FileList.ItemsSource, m.Files)) FileList.ItemsSource = m.Files;
        NoFiles.Text = m.Files.Count > 0 ? "" : ready ? "Nothing here" : "Connect your phone to see its files";
        drawing = false;
    }

    void OnPhone(object s, SelectionChangedEventArgs e) { if (!drawing && Phones.SelectedItem is Device d) m.Select(d.Serial); }
    void OnMirror(object s, RoutedEventArgs e) => m.ToggleMirror();
    void OnScreenshot(object s, RoutedEventArgs e) => Model.Go(m.Screenshot());
    void OnRecord(object s, RoutedEventArgs e) => m.ToggleRecording();
    void OnRotate(object s, RoutedEventArgs e) => Model.Go(m.Rotate());
    void OnAutoRotate(object s, RoutedEventArgs e) => Model.Go(m.RestoreRotation());
    void OnApp(object s, RoutedEventArgs e) => ChooseApp();
    void OnSend(object s, RoutedEventArgs e) => ChooseFiles();
    void OnUp(object s, RoutedEventArgs e) => m.Up();
    void OnRefresh(object s, RoutedEventArgs e) => Model.Go(m.List());

    void OnWifi(object s, RoutedEventArgs e)
    {
        if (!m.Ready) Model.Go(m.Reconnect());
        else if (!m.Device!.IsWireless) Model.Go(m.GoWireless());
        else if (MessageBox.Show(this, "You will need the cable to go wireless again.", "Turn off Wi-Fi access?",
                     MessageBoxButton.OKCancel, MessageBoxImage.Question) == MessageBoxResult.OK) Model.Go(m.TurnOffWireless());
    }

    void OnPlace(object s, SelectionChangedEventArgs e)
    {
        if (Places.SelectedItem is not ComboBoxItem { Tag: string path }) return;
        m.Open(path);
        Places.SelectedIndex = 0;
    }

    // ---- Files ----

    void OnGet(object s, RoutedEventArgs e) { if (s is FrameworkElement { DataContext: PhoneFile f }) Model.Go(m.Fetch(f)); }
    void OpenSelected() { if (FileList.SelectedItem is PhoneFile { IsFolder: true } f) m.Open(m.Folder + "/" + f.Name); }
    void OnFileOpen(object s, MouseButtonEventArgs e) { if (e.OriginalSource is FrameworkElement { DataContext: PhoneFile } and not Button) OpenSelected(); }
    void OnFileKey(object s, KeyEventArgs e) { if (e.Key == Key.Enter) OpenSelected(); }

    public void ChooseFiles()
    {
        var d = new Microsoft.Win32.OpenFileDialog { Multiselect = true, Title = "Send files to the phone" };
        if (d.ShowDialog() == true) Model.Go(m.Send(d.FileNames));
    }

    bool CanDrop(DragEventArgs e) => m.Ready && !m.Busy && e.Data.GetDataPresent(DataFormats.FileDrop);
    void OnDrag(object s, DragEventArgs e)
    {
        e.Effects = CanDrop(e) ? DragDropEffects.Copy : DragDropEffects.None;
        DropButton.Content = CanDrop(e) ? "Let go to send" : DropText;
        e.Handled = true;
    }
    const string DropText = "Drop files here to send them, or click to choose";
    void OnDragLeave(object s, DragEventArgs e) => DropButton.Content = DropText;
    void OnDrop(object s, DragEventArgs e)
    {
        DropButton.Content = DropText;
        if (CanDrop(e) && e.Data.GetData(DataFormats.FileDrop) is string[] files) Model.Go(m.Send(files));
    }

    // ---- Apps ----

    AppPicker? picker;

    public void ChooseApp()
    {
        if (picker != null) { picker.Activate(); return; }
        picker = new AppPicker(m) { Owner = this };
        picker.Closed += (_, _) => picker = null;
        picker.Show();
    }

    // ---- Getting scrcpy ----

    async void OnInstall(object s, RoutedEventArgs e)
    {
        InstallButton.IsEnabled = false;
        try
        {
            // In its own window, so that people see what is being installed and can answer winget's questions.
            using var p = Process.Start(new ProcessStartInfo("winget", "install --exact --id Genymobile.scrcpy") { UseShellExecute = true });
            if (p != null) await p.WaitForExitAsync();
        }
        catch (System.ComponentModel.Win32Exception)
        {
            MessageBox.Show(this, "winget is not available on this PC. Download scrcpy from its website, unzip it, then use \"Choose its folder…\".", "PhoneLink");
        }
        InstallButton.IsEnabled = true;
        await m.FindScrcpy();
    }

    void OnChooseFolder(object s, RoutedEventArgs e)
    {
        var d = new Microsoft.Win32.OpenFolderDialog { Title = "Choose the folder that has scrcpy.exe in it" };
        if (d.ShowDialog(this) == true) Model.Go(m.FindScrcpy(d.FolderName));
    }

    void OnWebsite(object s, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo("https://github.com/Genymobile/scrcpy/blob/master/doc/windows.md") { UseShellExecute = true })?.Dispose();
}
