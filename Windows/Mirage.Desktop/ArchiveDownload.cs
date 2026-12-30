using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace Mirage.Desktop;

sealed record ArchiveIndex(long Updated, Release[] Entries);
sealed record Release(string Tag, string Product, string Model, string Version, string Notes,
    long Published, string Hardware, string Name, long Size, string Sha256, string Url)
{
    public string Id => Path.GetFileNameWithoutExtension(Name);
    public bool Supported => Hardware.Length > 0;
    public string Date => Published > 0 ? DateTimeOffset.FromUnixTimeSeconds(Published).LocalDateTime.ToString("yyyy.MM.dd") : "—";
    public string Detail => Name == "" ? "仅增量包" : $"{Size / 1048576d:N1} MB";
    public string Source => "https://github.com/AstralSightStudios/MiWearFirmwareArchives/releases/tag/" + Uri.EscapeDataString(Tag);
}

static class ArchiveDownload
{
    static readonly HttpClient client = new(new SocketsHttpHandler
    {
        ConnectTimeout = TimeSpan.FromSeconds(20), PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    }) { Timeout = Timeout.InfiniteTimeSpan };

    public static async Task<string> Fetch(Release release, string root, IProgress<long> progress, CancellationToken cancel)
    {
        // 目录缓存和网络响应均需验证，临时文件只使用已检查的文件名。
        if (release.Name.Length is 0 or > 180 || !release.Name.StartsWith(release.Product + "_v", StringComparison.Ordinal)
            || !char.IsAsciiLetterOrDigit(release.Name[0]) || Path.GetExtension(release.Name) is not (".bin" or ".zip")
            || release.Name.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-'))
            || !release.Name.Contains("_full_") || release.Size <= 0)
            throw new IOException("不是有效的完整 OTA 包");
        if (release.Sha256.Length != 64 || !release.Sha256.All(Uri.IsHexDigit))
            throw new IOException("发布页没有有效的 SHA-256，请检查固件来源后手动导入");
        if (!Uri.TryCreate(release.Url, UriKind.Absolute, out var uri) || uri.Scheme != "https"
            || uri.Host != "github.com" || !uri.IsDefaultPort || uri.UserInfo.Length != 0
            || !uri.AbsolutePath.StartsWith("/AstralSightStudios/MiWearFirmwareArchives/releases/download/", StringComparison.OrdinalIgnoreCase)
            || uri.Segments.Last() != release.Name)
            throw new IOException("下载地址与固件归档不匹配，请刷新目录");

        var folder = Directory.CreateDirectory(Path.Combine(root, "Downloads", "WPF")).FullName;
        string file = Path.Combine(folder, release.Name);
        // 保留中断的下载。只有哈希匹配后才交给固件导入器。
        await using var target = new FileStream(file, FileMode.OpenOrCreate, FileAccess.ReadWrite,
            FileShare.None, 131072, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (target.Length > release.Size) target.SetLength(0);
        if (target.Length < release.Size)
            await Transfer(uri, target, release.Size, progress, cancel).ConfigureAwait(false);
        if (target.Length != release.Size) throw new IOException("下载未完成，重试将继续下载");
        target.Position = 0;
        var digest = await SHA256.HashDataAsync(target, cancel).ConfigureAwait(false);
        if (!Convert.ToHexString(digest).Equals(release.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            target.SetLength(0);
            throw new IOException("SHA-256 校验失败，已清空损坏的下载，请重试");
        }
        return file;
    }

    static async Task Transfer(Uri uri, FileStream target, long size, IProgress<long> progress, CancellationToken cancel)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.UserAgent.ParseAdd("Mirage-Windows-WPF/1.0");
        if (target.Length > 0) request.Headers.Range = new RangeHeaderValue(target.Length, null);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        // 有些镜像忽略 Range，此时必须从文件头重写。
        if (response.StatusCode == HttpStatusCode.OK) target.SetLength(0);
        else if (response.StatusCode != HttpStatusCode.PartialContent ||
            response.Content.Headers.ContentRange is not { } range || range.From != target.Length || range.Length != size)
            throw new IOException("下载服务器返回了错误的续传范围");
        target.Position = target.Length;
        progress.Report(target.Position);
        await using var input = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        var buffer = new byte[131072];
        long next = 0;
        while (true)
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(45));
            int n = await input.ReadAsync(buffer, timeout.Token).ConfigureAwait(false);
            if (n == 0) break;
            if (target.Position + n > size) throw new IOException("下载内容超过固件标注大小");
            await target.WriteAsync(buffer.AsMemory(0, n), cancel).ConfigureAwait(false);
            if (Environment.TickCount64 < next && target.Position != size) continue;
            progress.Report(target.Position);
            next = Environment.TickCount64 + 100;
        }
    }
}
