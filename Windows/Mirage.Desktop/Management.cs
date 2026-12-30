using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace Mirage.Desktop;

public partial class MainWindow
{
    sealed class Sheet : Window
    {
        readonly StackPanel body = new();
        public Sheet(MainWindow owner, string title)
        {
            Owner = owner;
            Title = title + "  ·  Mirage";
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            Style = (Style)owner.FindResource("WindowStyle");
            ResizeMode = ResizeMode.NoResize;
            Width = 466;
            SizeToContent = SizeToContent.Height;
            MaxHeight = SystemParameters.WorkArea.Height - 36;
            ShowInTaskbar = false;
            Content = new ScrollViewer { Content = body, Padding = new Thickness(24, 18, 24, 24), VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            body.Children.Add(new TextBlock { Text = title, FontSize = 21, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 12) });
        }

        public T Add<T>(T element, string? label = null) where T : FrameworkElement
        {
            if (label != null) body.Children.Add(new TextBlock { Text = label, Style = (Style)FindResource("Small"), Margin = new Thickness(0, 8, 0, 4) });
            element.Margin = new Thickness(0, 3, 0, 6);
            body.Children.Add(element);
            return element;
        }

        public Button Submit(string label)
        {
            var buttons = Add(new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right });
            var ok = new Button { Content = label, IsDefault = true, Style = (Style)FindResource("Primary"), MinWidth = 88 };
            ok.Click += (_, _) => DialogResult = true;
            buttons.Children.Add(new Button { Content = "取消", IsCancel = true, MinWidth = 76 });
            buttons.Children.Add(ok);
            return ok;
        }
    }

    void OpenFolder(string path)
    {
        try
        {
            if (!Directory.Exists(path)) throw new IOException("目录不存在");
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    void ShowLibrary(object sender, RoutedEventArgs e) => OpenFolder(libraryRoot);
    void ShowFolder(object sender, RoutedEventArgs e) { if (Device != null) OpenFolder(Device.Root); }

    async void AstroClick(object sender, RoutedEventArgs e)
    {
        if (Device is not { } d) return;
        await Work("正在打开 AstroBox…", async () =>
        {
            var link = new Uri(await host.Call<string>("astrobox", d.Id));
            if (link.Scheme != "astrobox" || link.Host != "mirage") throw new IOException("连接地址无效");
            try { Process.Start(new ProcessStartInfo(link.AbsoluteUri) { UseShellExecute = true }); }
            catch { throw new IOException("无法打开 AstroBox，请确认已在本机安装并注册协议。"); }
        });
    }

    async void DeleteClick(object sender, RoutedEventArgs e)
    {
        if (Device is not { } d || !Confirm($"永久删除“{d.Name}”和该设备的全部镜像、日志及数据？\n固件库会保留。")) return;
        await Work("正在删除设备…", async () =>
        {
            await host.Call<bool>("delete", d.Id);
            history.Remove(d.Id);
            decoders.Remove(d.Id);
            await Reload();
        }, "已删除设备");
    }

    void CreateDevice(object sender, RoutedEventArgs e)
    {
        if (firmware.Length == 0) { FirmwareClick(sender, e); return; }
        DeviceSheet(null, null);
    }

    void EditClick(object sender, RoutedEventArgs e)
    {
        if (Device is { } d) DeviceSheet(d, null);
    }

    async void DeviceSheet(Device? editing, Firmware? initial)
    {
        var sheet = new Sheet(this, editing == null ? "新建设备" : "设备设置");
        var name = sheet.Add(new TextBox { MaxLength = 80, Text = editing?.Name ?? "", Padding = new Thickness(8, 6, 8, 6) }, "设备名称");
        var fw = new ComboBox { ItemsSource = firmware, DisplayMemberPath = "Title", HorizontalAlignment = HorizontalAlignment.Stretch };
        var profile = new ComboBox { DisplayMemberPath = "Title", HorizontalAlignment = HorizontalAlignment.Stretch };
        if (editing == null)
        {
            sheet.Add(fw, "已安装固件");
            var browse = sheet.Add(new Button { Content = "浏览在线固件  ↗", HorizontalAlignment = HorizontalAlignment.Left });
            browse.Click += (_, e) => { sheet.Close(); FirmwareClick(this, e); };
            sheet.Add(profile, "硬件配置");
        }
        var shell = sheet.Add(new CheckBox { Content = "开机启动 NSH 终端", IsChecked = editing?.Shell ?? true });
        var bt = sheet.Add(new CheckBox { Content = "启用蓝牙桥接", IsChecked = editing?.Bluetooth ?? true });
        var ok = sheet.Submit(editing == null ? "创建" : "保存");
        void Validate() => ok.IsEnabled = name.Text.Trim().Length > 0 && (editing != null || profile.SelectedItem != null);
        profile.SelectionChanged += (_, _) => Validate();
        name.TextChanged += (_, _) => Validate();
        fw.SelectionChanged += (_, _) =>
        {
            if (fw.SelectedItem is not Firmware f) return;
            profile.ItemsSource = f.Profiles;
            profile.SelectedIndex = 0;
            name.Text = f.Profiles.FirstOrDefault()?.Title ?? "";
            Validate();
        };
        if (editing == null) fw.SelectedItem = initial ?? firmware.FirstOrDefault(f => f.Profiles.Length > 0);
        Validate();
        if (sheet.ShowDialog() != true) return;
        await Work(editing == null ? "正在创建镜像…" : "正在保存设备…", async () =>
        {
            string id;
            if (editing == null)
            {
                if (fw.SelectedItem is not Firmware package || profile.SelectedItem is not Choice hardware)
                    throw new IOException("请选择固件与硬件配置");
                id = await host.Call<string>("create", text: name.Text.Trim(), key: package.Id,
                    volume: hardware.Key, shell: shell.IsChecked, bluetooth: bt.IsChecked);
            }
            else
            {
                id = editing.Id;
                await host.Call<bool>("save", id, name.Text.Trim(), shell: shell.IsChecked, bluetooth: bt.IsChecked);
            }
            await Reload(id);
        });
    }


    FirmwareWindow? archives;

    void FirmwareClick(object sender, RoutedEventArgs e)
    {
        if (!online || busy) return;
        if (archives != null)
        {
            if (archives.WindowState == WindowState.Minimized) archives.WindowState = WindowState.Normal;
            archives.Activate();
            return;
        }
        archives = new FirmwareWindow(this, host, libraryRoot, firmware);
        archives.Closed += (_, _) => archives = null;
        archives.Show();
    }

    internal async Task<(Firmware[] Catalog, string? Imported)> ChangeFirmware(string operation, string value)
    {
        if (busy || !online) throw new IOException("设备服务正忙或已断开，请稍后重试");
        SetBusy(true, operation == "import" ? "正在导入固件…" : "正在删除固件…");
        try
        {
            string? imported = null;
            if (operation == "import") imported = await host.Call<string>(operation, text: value);
            else await host.Call<bool>(operation, text: value);
            firmware = (await host.Call<Catalog>("catalog")).Firmware;
            Message.Text = "固件库已更新";
            return (firmware, imported);
        }
        catch { Message.Text = "固件库操作失败"; throw; }
        finally { SetBusy(false); }
    }

    internal bool CanCreate => online && !busy;
    internal void CreateFrom(Firmware fw) => DeviceSheet(null, fw);
}
