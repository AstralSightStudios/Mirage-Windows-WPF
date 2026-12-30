using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace Mirage.Desktop;

partial class DeviceRow(Device model) : INotifyPropertyChanged
{
    public Device Model { get; } = model;
    public bool Band => Model.Band;
    public string Name => Model.Name;
    public string Description => Model.Description;
    public Brush Dot => State?.Active == true || (State == null && Model.Live) ? Brushes.MediumSeaGreen : Brushes.LightSlateGray;
    public State? State { get; private set; }
    public event PropertyChangedEventHandler? PropertyChanged;
    public bool Update(State state)
    {
        if (State == state) return false;
        State = state;
        PropertyChanged?.Invoke(this, new(nameof(Dot)));
        return true;
    }
}

public partial class MainWindow : Window
{
    readonly HostClient host = new();
    readonly DispatcherTimer poll = new() { Interval = TimeSpan.FromMilliseconds(850) };
    DeviceRow[] rows = [];
    Firmware[] firmware = [];
    DeviceRow? selected;
    Device? Device => selected?.Model;
    State? Current => selected?.State;
    string libraryRoot = "";
    bool busy, online, binding, polling, closing;
    readonly Dictionary<string, StringBuilder> history = new();
    readonly HashSet<(string Device, string Key)> pressedKeys = new();
    readonly Dictionary<string, Decoder> decoders = new();

    public MainWindow()
    {
        InitializeComponent();
        ThemeButton();
        host.ConsoleBytes += (id, bytes) => Dispatcher.InvokeAsync(() => Append(id, bytes), DispatcherPriority.Background);
        host.Lost += reason => Dispatcher.InvokeAsync(() => Disconnect(reason));
        poll.Tick += Poll;
        SetSelection(null);
    }

    void ThemeButton()
    {
        var dark = ((App)Application.Current).Dark;
        ThemeIcon.Text = dark ? "\uE706" : "\uE708";
        ThemeLabel.Text = dark ? "浅色" : "深色";
    }

    void ToggleTheme(object sender, RoutedEventArgs e)
    {
        if (!((App)Application.Current).SwitchTheme()) Message.Text = "外观已切换，无法保存偏好";
        ThemeButton();
    }

    async void LoadedWindow(object sender, RoutedEventArgs e)
    {
        SetBusy(true, "正在连接本地服务…");
        try
        {
            await host.Start();
            online = true;
            poll.Start();
            try
            {
                await Reload();
                Message.Text = "设备库已连接";
            }
            catch (Exception ex) { ShowError(ex.Message); }
        }
        catch (Exception ex) { Disconnect(ex.Message); ShowError(ex.Message); }
        finally { SetBusy(false); }
    }

    void Disconnect(string reason)
    {
        if (closing) return;
        online = false;
        poll.Stop();
        StopPanel();
        SetBusy(false);
        Message.Text = reason + "。请重新打开 Mirage。";
    }

    void ClosingWindow(object? sender, CancelEventArgs e)
    {
        if (busy && online) { Message.Text = "当前操作完成后即可关闭窗口"; e.Cancel = true; }
    }

    void ClosedWindow(object? sender, EventArgs e)
    {
        closing = true;
        StopPanel();
        poll.Stop();
        host.Dispose();
    }

    async Task Work(string message, Func<Task> body, string done = "操作完成")
    {
        if (!online || busy) return;
        SetBusy(true, message);
        try { await body(); Message.Text = done; }
        catch (Exception ex) { ShowError(ex.Message); }
        finally { SetBusy(false); }
    }

    void SetBusy(bool value, string? message = null)
    {
        busy = value;
        if (message != null) Message.Text = message;
        Progress.Visibility = Show(busy);
        Devices.IsEnabled = Search.IsEnabled = NewDevice.IsEnabled = FirmwareButton.IsEnabled =
            Tabs.IsEnabled = Files.IsEnabled = Terminal.IsEnabled = online && !busy;
        UpdateControls();
    }

    void UpdateControls()
    {
        bool enabled = online && !busy && Device != null;
        bool active = Current?.Active ?? Device?.Live ?? false;
        bool ready = Current?.StateName is "Booted" or "Paused";
        Power.Content = active ? "关机" : "启动";
        Pause.Content = Current?.StateName == "Paused" ? "继续" : "暂停";
        Power.IsEnabled = enabled && (!active || ready);
        Pause.IsEnabled = Restart.IsEnabled = Hardware.IsEnabled = enabled && ready;
        Edit.IsEnabled = Delete.IsEnabled = StartOnPanel.IsEnabled = enabled && !active;
        Astro.IsEnabled = enabled && Current is { Port: > 0, StateName: "Booted" };
        Shot.IsEnabled = Screen.Source != null;
        LinkStatus.Text = online ? $"{rows.Count(row => row.State?.Active ?? row.Model.Live)} 台运行中   ·   本地服务已连接" : "本地服务未连接";
    }

    async Task Reload(string? focus = null)
    {
        focus ??= Device?.Id;
        var snapshot = await host.Call<Catalog>("catalog");
        firmware = snapshot.Firmware;
        libraryRoot = snapshot.Root;
        rows = snapshot.Devices.OrderBy(d => d.Name).Select(d => new DeviceRow(d)).ToArray();
        binding = true;
        Search.Text = "";
        binding = false;
        Bind(focus);
        await OpenSelected();
    }

    void Bind(string? focus)
    {
        binding = true;
        var query = Search.Text.Trim();
        var matches = rows.Where(r => $"{r.Name} {r.Description} {r.Model.Profile}".Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
        Devices.ItemsSource = matches;
        Devices.SelectedItem = matches.FirstOrDefault(d => d.Model.Id == focus) ?? matches.FirstOrDefault();
        NoResults.Visibility = Show(matches.Length == 0);
        DeviceCount.Text = "我的设备   " + matches.Length;
        binding = false;
        SetSelection(Devices.SelectedItem as DeviceRow);
    }

    async void Filter(object sender, TextChangedEventArgs e)
    {
        if (!IsLoaded || binding || !online || busy) return;
        Bind(Device?.Id);
        if (Device != null && Current == null && Device.Live) await Work("正在连接…", OpenSelected);
    }

    async void DeviceSelected(object sender, SelectionChangedEventArgs e)
    {
        if (binding || !IsLoaded) return;
        SetSelection(Devices.SelectedItem as DeviceRow);
        if (Device != null && (Current == null || !Current.Active))
            await Work("正在读取设备…", OpenSelected, "设备已选择");
    }

    async Task OpenSelected()
    {
        if (Device is { } d) Apply(await host.Call<State>("open", d.Id));
    }

    void SetSelection(DeviceRow? row)
    {
        ReleaseFinger();
        StopPanel();
        if (bootDevice != row?.Model.Id) bootDevice = null;
        selected = row;
        autoFit = true;
        var d = Device;
        TitleText.Text = d?.Name ?? "设备工作台";
        BoardCode.Text = d?.Profile.ToUpperInvariant() ?? "";
        Subtitle.Text = d == null ? "Mirage" : $"{d.Chip}    /    HyperOS {d.Version}";
        SetRotation(d == null ? 0 : angles.GetValueOrDefault(d.Id));
        Resolution.Text = d == null ? "" : $"{d.Width} × {d.Height}";
        Chassis.Visibility = ZoomBar.Visibility = Show(d != null);
        Empty.Visibility = Show(d == null);
        Tabs.Visibility = Show(d != null);
        ShowTab(Info, InfoButton);
        Info.Visibility = Show(d != null);
        Items.ItemsSource = Volumes.ItemsSource = null;
        Folder.Text = "/";
        Input.Clear();
        Output.Text = d != null && history.TryGetValue(d.Id, out var buf) ? buf.ToString() : "";
        Output.ScrollToEnd();
        Hardware.Children.Clear();
        Details.Children.Clear();
        if (d != null)
        {
            Fields(Details, ("机型", d.Profile), ("系统", "HyperOS " + d.Version), ("处理器", d.Chip),
                ("存储", d.Storage), ("序列号", d.Serial), ("蓝牙地址", d.Address));
            ConfigureHardware(d);
            ResizePanel();
        }
        UpdateState();
    }

    void ConfigureHardware(Device d)
    {
        foreach (var key in d.Buttons)
        {
            var label = key.Title.ToLowerInvariant() switch
            {
                "upper button" => "上键", "power key" or "power button" => "电源键",
                "side button" => "侧键", "crown" => "表冠", _ => key.Title
            };
            var button = new Button
            {
                Content = label, Style = (Style)FindResource("Glass"), ToolTip = label,
                Margin = new Thickness(0, 8, 12, 8), Padding = new Thickness(2, 10, 2, 10),
                Width = 52, MinHeight = 42, FontSize = 13
            };
            button.Click += async (_, _) => await PressHardware(d.Id, key.Key);
            Hardware.Children.Add(button);
        }
    }

    async Task PressHardware(string device, string key)
    {
        // 按下到抬起期间只拦截同一台设备的同一按键，设备列表保持可用。
        if (!online || busy || Device?.Id != device || !Hardware.IsEnabled || !pressedKeys.Add((device, key))) return;
        try { await host.Call<State>("button", device, key); }
        catch (Exception ex)
        {
            if (online && Device?.Id == device) Message.Text = "按键发送失败  ·  " + ex.Message;
        }
        finally { pressedKeys.Remove((device, key)); }
    }

    void Apply(State s)
    {
        var row = rows.FirstOrDefault(r => r.Model.Id == s.Id);
        if (row == null || !row.Update(s)) return;
        if (selected == row) UpdateState();
        else UpdateControls();
    }

    async void Poll(object? sender, EventArgs e)
    {
        if (!online || polling || busy) return;
        polling = true;
        try
        {
            var states = await host.Call<State[]>("states");
            if (!busy) foreach (var s in states) Apply(s);
        }
        catch (Exception ex) { Disconnect(ex.Message); }
        finally { polling = false; }
    }

    void UpdateState()
    {
        var s = Current;
        if (s is { Active: false } && s.Id == bootDevice) bootDevice = null;
        Status.Text = s?.Label ?? (Device == null ? "未选择设备" : Device.Live ? "等待连接" : "已关机");
        StatusDot.Fill = selected?.Dot ?? Brushes.LightSlateGray;
        ShellLabel.Text = s?.Console == true ? $"NSH · {s.Shell}" : "控制台未连接";
        string first = s != null && firstPicture.TryGetValue(s.Id, out var stamp) && stamp.Panel == s.Panel
            ? $"{stamp.Elapsed} ms" : "—";
        Fields(Runtime, ("状态", Status.Text), ("QEMU 进程", s is { Pid: > 0 } ? s.Pid.ToString() : "—"),
            ("连接耗时", s is { Ready: > 0 } ? $"{s.Ready} ms" : "—"),
            ("首次出图", first),
            ("蓝牙端口", s is { Port: > 0 } ? s.Port.ToString() : "—"), ("终端", s?.Shell ?? "—"));
        if (s?.Error.Length > 0) Message.Text = s.Error;
        if (s?.Active == true && s.Panel != "") StartPanel(s);
        else StopPanel();
        Standby.Visibility = Show(Screen.Source == null);
        StartOnPanel.Visibility = Show(s?.Active != true);
        PanelHint.Text = s?.Active == true ? "正在等待画面…" : "启动设备";
        UpdateControls();
    }

    void Fields(StackPanel panel, params (string Label, string Value)[] fields)
    {
        panel.Children.Clear();
        foreach (var f in fields)
        {
            var line = new DockPanel { Margin = new Thickness(0, 5, 0, 5) };
            var label = new TextBlock { Text = f.Label, Width = 82, FontSize = 13 };
            label.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            line.Children.Add(label);
            line.Children.Add(new TextBlock { Text = f.Value, TextAlignment = TextAlignment.Right, FontSize = 13,
                TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = f.Value });
            panel.Children.Add(line);
        }
    }

    async Task Action(string op, string? text = null)
    {
        if (Device is not { } d) return;
        await Work(op switch { "boot" => "正在启动设备…", "stop" => "正在安全关机…", "restart" => "正在重启设备…", _ => "正在处理…" },
            async () =>
            {
                if (op is "stop" or "restart" or "pause") ReleaseFinger();
                if (op == "boot")
                {
                    Status.Text = "启动中";
                    StartOnPanel.Visibility = Visibility.Collapsed;
                    PanelHint.Text = "正在启动…";
                    bootDevice = d.Id;
                    bootTime = Environment.TickCount64;
                }
                if (op is "stop" or "restart") bootDevice = null;
                try
                {
                    var result = await host.Call<State>(op, d.Id, text);
                    Apply(result);
                }
                catch
                {
                    if (op is "boot" or "restart") bootDevice = null;
                    UpdateState();
                    throw;
                }
                if (op is "stop" or "restart" or "boot") ShowTab(Info, InfoButton);
            });
    }

    void Append(string id, byte[] bytes)
    {
        if (!history.TryGetValue(id, out var buf))
        {
            history[id] = buf = new StringBuilder();
            decoders[id] = Encoding.UTF8.GetDecoder();
        }
        char[] chars = new char[bytes.Length + 2];
        int length = decoders[id].GetChars(bytes, 0, bytes.Length, chars, 0);
        string text = new(chars, 0, length);
        buf.Append(text);
        if (buf.Length > 131072) buf.Remove(0, buf.Length - 98304);
        if (Device?.Id != id || Terminal.Visibility != Visibility.Visible) return;
        if (Output.Text.Length > 131072) Output.Text = buf.ToString();
        else Output.AppendText(text);
        Output.ScrollToEnd();
    }

    static Visibility Show(bool yes) => yes ? Visibility.Visible : Visibility.Collapsed;

    void ShowError(string message)
    {
        if (closing) return;
        Message.Text = message;
        MessageBox.Show(this, message, "Mirage", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    bool Confirm(string message) => MessageBox.Show(this, message, "Mirage", MessageBoxButton.YesNo,
        MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;

    async void PowerClick(object sender, RoutedEventArgs e)
    {
        if (Power.IsEnabled) await Action(Current?.Active == true ? "stop" : "boot");
    }

    async void PauseClick(object sender, RoutedEventArgs e) => await Action(Current?.StateName == "Paused" ? "resume" : "pause");
    async void RestartClick(object sender, RoutedEventArgs e) => await Action("restart");
    async void ReloadClick(object sender, RoutedEventArgs e) => await Work("正在刷新设备库…", () => Reload());
    async void DoubleDevice(object sender, MouseButtonEventArgs e)
    {
        if (ItemsControl.ContainerFromElement(Devices, e.OriginalSource as DependencyObject) != null && Current?.Active != true && Power.IsEnabled)
            await Action("boot");
    }

    void ShowTab(FrameworkElement view, Button tab)
    {
        foreach (var page in new FrameworkElement[] { Info, Terminal, Files }) page.Visibility = Show(page == view);
        foreach (var b in new[] { InfoButton, ConsoleButton, FilesButton }) b.Style = (Style)FindResource(b == tab ? "Dark" : "Flat");
    }

    void InfoTab(object sender, RoutedEventArgs e) => ShowTab(Info, InfoButton);
    void ConsoleTab(object sender, RoutedEventArgs e)
    {
        ShowTab(Terminal, ConsoleButton);
        Output.Text = Device != null && history.TryGetValue(Device.Id, out var buf) ? buf.ToString() : "";
        Output.ScrollToEnd();
        Input.Focus();
    }

    void ToggleRail(object sender, RoutedEventArgs e) => Rail.Width = new GridLength(Rail.ActualWidth > 0 ? 0 : 312);

    void ClearOutput(object sender, RoutedEventArgs e)
    {
        if (Device != null) history.GetValueOrDefault(Device.Id)?.Clear();
        Output.Clear();
    }

    async void Send(object sender, RoutedEventArgs e)
    {
        if (Input.Text.Length == 0 || busy) return;
        string cmd = Input.Text;
        Input.Clear();
        await Action("console", cmd);
        Input.Focus();
    }

    void CommandKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { e.Handled = true; Send(sender, e); }
    }

    void Shortcut(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F5) PowerClick(sender, e);
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.F) { Search.Focus(); Search.SelectAll(); }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.S) Screenshot(sender, e);
        else return;
        e.Handled = true;
    }
}
