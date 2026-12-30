using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;

namespace Mirage.Desktop;

public partial class MainWindow
{
    bool settingVolumes;
    string Child(string leaf) => Folder.Text.TrimEnd('/') + "/" + leaf;

    async void FilesTab(object sender, RoutedEventArgs e)
    {
        if (Device is not { } d) return;
        ShowTab(Files, FilesButton);
        await Work("正在读取分区…", async () =>
        {
            Items.ItemsSource = null;
            settingVolumes = true;
            try
            {
                Volumes.ItemsSource = null;
                var volumes = await host.Call<Choice[]>("volumes", d.Id);
                Volumes.ItemsSource = volumes;
                if (volumes.Length == 0) throw new IOException("没有可以浏览的分区");
                Volumes.SelectedIndex = 0;
            }
            finally { settingVolumes = false; }
            await ListDirectory("/");
        });
    }

    async Task<Entry[]> FileCommand(string op, string path, string? local = null)
    {
        if (Device is not { } d || Volumes.SelectedItem is not Choice volume)
            throw new IOException("请先选择文件分区");
        return await host.Call<Entry[]>(op, d.Id, local, volume: volume.Key, path: path);
    }

    async Task ListDirectory(string path)
    {
        var entries = await FileCommand("ls", path);
        Folder.Text = path;
        Items.ItemsSource = entries.Where(f => f.Name is not ("." or "..")).OrderByDescending(f => f.Directory)
            .ThenBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    async void VolumeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (settingVolumes || Volumes.SelectedItem == null) return;
        Items.ItemsSource = null;
        Folder.Text = "/";
        await Work("正在读取目录…", () => ListDirectory("/"));
    }

    async void UpClick(object sender, RoutedEventArgs e)
    {
        int slash = Folder.Text.TrimEnd('/').LastIndexOf('/');
        await Work("正在读取目录…", () => ListDirectory(slash <= 0 ? "/" : Folder.Text[..slash]));
    }

    async void OpenEntry(object sender, MouseButtonEventArgs e)
    {
        if (ItemsControl.ContainerFromElement(Items, e.OriginalSource as DependencyObject) is not ListBoxItem { Content: Entry file }) return;
        if (file.Directory) await Work("正在读取目录…", () => ListDirectory(file.Path));
        else Download(sender, e);
    }

    async void Upload(object sender, RoutedEventArgs e)
    {
        var open = new OpenFileDialog();
        if (open.ShowDialog(this) != true) return;
        var target = Child(Path.GetFileName(open.FileName));
        if (Items.Items.OfType<Entry>().Any(f => f.Path == target) && !Confirm($"覆盖设备中的 {target}？")) return;
        await Work("正在上传…", async () =>
        {
            await FileCommand("put", target, open.FileName);
            await ListDirectory(Folder.Text);
        }, "文件已上传");
    }

    async void Download(object sender, RoutedEventArgs e)
    {
        if (Items.SelectedItem is not Entry { Directory: false } file) { Message.Text = "请选择一个文件"; return; }
        var save = new SaveFileDialog { FileName = Path.GetFileName(file.Name) };
        if (save.ShowDialog(this) != true) return;
        await Work("正在导出…", async () => { await FileCommand("get", file.Path, save.FileName); }, "文件已导出");
    }

    async void MakeDir(object sender, RoutedEventArgs e)
    {
        var sheet = new Sheet(this, "新建目录");
        var name = sheet.Add(new TextBox { MaxLength = 128 }, "目录名称");
        sheet.Submit("创建");
        if (sheet.ShowDialog() != true) return;
        var leaf = name.Text.Trim();
        if (leaf is "" or "." or ".." || leaf.Contains('/') || leaf.Contains('\\'))
        {
            ShowError("请输入单个目录名");
            return;
        }
        await Work("正在创建目录…", async () =>
        {
            await FileCommand("mkdir", Child(leaf));
            await ListDirectory(Folder.Text);
        });
    }

    async void RemoveEntry(object sender, RoutedEventArgs e)
    {
        if (Items.SelectedItem is not Entry file) return;
        if (!Confirm(file.Directory ? $"永久删除目录 {file.Path} 和其中所有文件？" : $"永久删除文件 {file.Path}？")) return;
        await Work("正在删除…", async () =>
        {
            await FileCommand("rm", file.Path);
            await ListDirectory(Folder.Text);
        });
    }
}
