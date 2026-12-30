using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace Mirage.Desktop;

public partial class FirmwareWindow : Window
{
    sealed record Entry(string Model, string Identifier, string Version, string Flag, Release? Remote, Firmware? Installed);
    readonly MainWindow main;
    readonly HostClient host;
    readonly string root;
    Firmware[] local;
    ArchiveIndex index = new(0, []);
    CancellationTokenSource? download;
    bool remote = true, working, refreshing, closed;
    string archiveStatus = "正在读取固件目录…";
    Entry? Selected => List.SelectedItem as Entry;

    internal FirmwareWindow(MainWindow owner, HostClient client, string library, Firmware[] installed)
    {
        main = owner;
        host = client;
        root = library;
        local = installed;
        InitializeComponent();
        Owner = owner;
        Closed += (_, _) => { closed = true; download?.Cancel(); };
    }

    async void OnOpen(object sender, RoutedEventArgs e)
    {
        UpdateTab();
        await LoadArchive(false);
        if (!closed && (index.Entries.Length == 0 || DateTimeOffset.UtcNow.ToUnixTimeSeconds() - index.Updated > 3600))
            await LoadArchive(true);
    }

    async Task LoadArchive(bool refresh)
    {
        if (refreshing || closed) return;
        refreshing = true;
        RefreshButton.IsEnabled = false;
        archiveStatus = refresh ? "正在刷新在线固件目录…" : "正在读取缓存…";
        if (remote && !working) Feedback.Text = archiveStatus;
        try
        {
            var result = await host.Call<ArchiveIndex>(refresh ? "refreshArchive" : "archive");
            if (closed) return;
            if (refresh && result.Entries.Length == 0) throw new IOException("归档中未找到固件");
            index = result;
            string stamp = DateTimeOffset.FromUnixTimeSeconds(index.Updated).LocalDateTime.ToString("yyyy.MM.dd HH:mm");
            archiveStatus = $"在线固件    ·    {index.Entries.Length} 个版本    ·    更新于 {stamp}";
            if (remote) Populate();
        }
        catch (Exception ex)
        {
            archiveStatus = (index.Entries.Length > 0 ? "正在显示缓存。 " : "") + "目录加载失败  ·  " + ex.Message;
        }
        finally
        {
            refreshing = false;
            RefreshButton.IsEnabled = true;
            if (remote && !working) Feedback.Text = archiveStatus;
            if (remote && List.Items.Count == 0) EmptyList.Text = index.Entries.Length == 0 ? "暂无目录数据，请刷新或切换到本地固件" : "无匹配的固件";
        }
    }

    async void RefreshClick(object sender, RoutedEventArgs e) => await LoadArchive(true);
    void SwitchTab(object sender, RoutedEventArgs e)
    {
        remote = sender == RemoteTab;
        Query.Clear();
        UpdateTab();
    }

    void UpdateTab()
    {
        RemoteTab.Style = (Style)FindResource(remote ? "Primary" : "Glass");
        LocalTab.Style = (Style)FindResource(remote ? "Glass" : "Primary");
        RemoteTools.Visibility = Show(remote);
        LocalTools.Visibility = Show(!remote);
        if (!working) Feedback.Text = remote ? archiveStatus : $"{local.Length} 个已安装固件    /    支持完整 OTA 包及解压目录";
        Populate();
    }

    static Visibility Show(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;
    void FilterChanged(object sender, RoutedEventArgs e) { if (IsLoaded) Populate(); }

    IEnumerable<Entry> Entries()
    {
        if (!remote)
        {
            foreach (var f in local)
                yield return new(f.Title, f.Id, $"{f.Size / 1048576d:N1} MB", f.Profiles.Length > 0 ? "可模拟" : "无硬件配置", null, f);
            yield break;
        }
        var installed = local.ToDictionary(f => f.Id, StringComparer.OrdinalIgnoreCase);
        foreach (var r in index.Entries)
        {
            if (Compatible.IsChecked == true && !r.Supported) continue;
            installed.TryGetValue(r.Id, out var f);
            yield return new(r.Model, r.Product, r.Version, f != null ? "已安装" : r.Detail, r, f);
        }
    }

    void Populate(string? selectedId = null)
    {
        string? tag = Selected?.Remote?.Tag;
        selectedId ??= Selected?.Installed?.Id;
        var terms = Query.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var items = Entries().Where(i => terms.All(q =>
            $"{i.Model} {i.Identifier} {i.Version} {i.Remote?.Hardware}".Contains(q, StringComparison.OrdinalIgnoreCase))).ToArray();
        List.ItemsSource = items;
        List.SelectedItem = items.FirstOrDefault(i => tag != null && i.Remote?.Tag == tag)
            ?? items.FirstOrDefault(i => selectedId != null && i.Installed?.Id == selectedId) ?? items.FirstOrDefault();
        if (Selected != null) List.ScrollIntoView(Selected);
        Total.Text = $"{items.Length:D3}";
        EmptyList.Text = items.Length != 0 ? "" : remote && index.Entries.Length == 0 ? "正在读取固件目录…"
            : !remote && local.Length == 0 ? "本地固件库为空" : "无匹配的固件";
        UpdateDetail();
    }

    void SelectEntry(object sender, SelectionChangedEventArgs e) => UpdateDetail();

    void UpdateDetail()
    {
        var row = Selected;
        var r = row?.Remote;
        var f = row?.Installed;
        Heading.Text = row?.Model ?? "未选择固件";
        Meta.Text = r != null ? $"HyperOS {r.Version}    /    {r.Date}    /    {r.Detail}" : row?.Version ?? "";
        Hardware.Text = f != null ? (f.Profiles.Length == 0 ? "暂无匹配的硬件配置" : string.Join("、", f.Profiles.Select(p => p.Title)))
            : r == null ? "" : r.Supported ? r.Hardware : "暂无匹配的硬件配置";
        Package.Text = r == null ? f?.Id ?? "" : r.Name.Length > 0 ? r.Name : "此版本仅提供增量更新，不能独立创建设备。";
        Digest.Text = r?.Sha256.Length > 0 ? "SHA-256   " + r.Sha256 : "";
        Notes.Text = r?.Notes.Trim() ?? "";
        Source.Visibility = Show(r != null);
        Remove.Visibility = Show(!remote && f != null);
        bool available = r is { Name.Length: > 0 } && f == null;
        Get.Visibility = Show(available);
        Create.Visibility = Show(f?.Profiles.Length > 0 || (available && r!.Supported));
        Create.Content = f == null ? "下载并新建" : "新建设备";
    }

    void CopyDigest(object sender, RoutedEventArgs e)
    {
        if (Selected?.Remote is not { Sha256.Length: > 0 } r) return;
        try { Clipboard.SetText(r.Sha256); if (!working) Feedback.Text = "已复制 SHA-256"; }
        catch (Exception ex) { Feedback.Text = ex.Message; }
    }

    void OpenSource(object sender, RoutedEventArgs e)
    {
        if (Selected?.Remote is not { } r) return;
        try { Process.Start(new ProcessStartInfo(r.Source) { UseShellExecute = true }); }
        catch (Exception ex) { Feedback.Text = ex.Message; }
    }

    void SetWorking(bool value)
    {
        working = value;
        LocalTools.IsEnabled = Actions.IsEnabled = !value;
        Transfer.Visibility = Show(value);
        Transfer.IsIndeterminate = true;
        Abort.Visibility = Visibility.Collapsed;
    }

    async Task Install(string file, bool create, bool downloaded)
    {
        Abort.Visibility = Visibility.Collapsed;
        Transfer.IsIndeterminate = true;
        Feedback.Text = downloaded ? "SHA-256 校验通过，正在导入固件…" : "正在导入固件…";
        var result = await main.ChangeFirmware("import", file);
        local = result.Catalog;
        var installed = local.FirstOrDefault(f => f.Id == result.Imported);
        if (downloaded)
        {
            try { File.Delete(file); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        Populate(installed?.Id);
        Feedback.Text = "已导入  ·  " + (installed?.Title ?? Path.GetFileName(file));
        if (create && installed != null) CreateDevice(installed);
    }

    void CreateDevice(Firmware f)
    {
        if (!main.CanCreate) { Feedback.Text = "设备服务正忙，请稍后重试"; return; }
        if (f.Profiles.Length == 0) { Feedback.Text = "已导入，但没有匹配的硬件配置"; return; }
        SetWorking(false);
        Close();
        main.CreateFrom(f);
    }

    async void DownloadClick(object sender, RoutedEventArgs e)
    {
        if (working) return;
        if (Selected?.Installed is { } f) { CreateDevice(f); return; }
        if (Selected?.Remote is not { } r) return;
        using var cts = new CancellationTokenSource();
        SetWorking(true);
        download = cts;
        Feedback.Text = $"正在连接  ·  {r.Model}  {r.Version}";
        Abort.Visibility = Visibility.Visible;
        var progress = new Progress<long>(bytes =>
        {
            if (download != cts || closed) return;
            Transfer.IsIndeterminate = false;
            Transfer.Value = 100d * bytes / r.Size;
            Feedback.Text = bytes == r.Size ? "正在校验 SHA-256…" :
                $"{r.Model}  {r.Version}    /    {bytes / 1048576d:N1} / {r.Detail}    /    {Transfer.Value:F0}%";
        });
        try
        {
            var file = await ArchiveDownload.Fetch(r, root, progress, cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            download = null;
            await Install(file, sender == Create, true);
        }
        catch (OperationCanceledException) { Feedback.Text = cts.IsCancellationRequested ? "下载已取消，再次下载将继续" : "连接超时，重试即可续传"; }
        catch (Exception ex) { Feedback.Text = ex.Message; }
        finally { download = null; SetWorking(false); }
    }

    void CancelClick(object sender, RoutedEventArgs e) => download?.Cancel();

    async void ImportClick(object sender, RoutedEventArgs e)
    {
        var file = new OpenFileDialog { Filter = "完整 OTA 固件|*.bin;*.zip|所有文件|*.*" };
        var dir = new OpenFolderDialog();
        var path = sender == DirectoryButton ? (dir.ShowDialog(this) == true ? dir.FolderName : null)
            : (file.ShowDialog(this) == true ? file.FileName : null);
        if (path == null) return;
        SetWorking(true);
        try { Query.Clear(); await Install(path, false, false); }
        catch (Exception ex) { Feedback.Text = ex.Message; }
        finally { SetWorking(false); }
    }

    async void RemoveClick(object sender, RoutedEventArgs e)
    {
        if (Selected?.Installed is not { } f || MessageBox.Show(this, $"从本地固件库删除 {f.Title}？", "Mirage",
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        SetWorking(true);
        try { local = (await main.ChangeFirmware("removeFirmware", f.Id)).Catalog; Populate(); Feedback.Text = "已删除固件"; }
        catch (Exception ex) { Feedback.Text = ex.Message; }
        finally { SetWorking(false); }
    }

    void OnClosing(object? sender, CancelEventArgs e)
    {
        if (download != null) download.Cancel();
        else if (working) { e.Cancel = true; Feedback.Text = "固件操作完成后即可关闭窗口"; }
    }
}
