using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Win32.SafeHandles;

namespace Mirage.Desktop;

record Choice(string Key, string Title);
record Firmware(string Id, string Title, long Size, Choice[] Profiles);
record Device(string Id, string Name, string Profile, string Model, string Chip, int Width, int Height,
    double Radius, bool Circle, string Version, string Storage, string Root, string Serial, string Address,
    bool Shell, bool Bluetooth, bool Live, Choice[] Buttons)
{
    public string Description => Model == Name ? "HyperOS  " + Version : Model + "  ·  " + Version;
    public bool Band => Height > Width * 1.32;
}
record Catalog(Device[] Devices, Firmware[] Firmware, string Root);
record State(string Id, [property: System.Text.Json.Serialization.JsonPropertyName("state")] string StateName, int Pid, int Port, bool Console, string Panel, string Error, int Ready, string Shell)
{
    public bool Active => StateName != "Shut Down";
    public string Label => StateName switch
    {
        "Booted" => "运行中", "Paused" => "已暂停", "Booting" => "引导中", "Starting" => "启动中",
        "Shutting Down" => "关机中", _ => "已关机"
    };
}
record Entry(string Name, string Path, bool Directory, long Size)
{
    public string Icon => Directory ? "\uE8B7" : "\uE7C3";
    public string Detail => Directory ? "" : Size < 1024 ? Size + " B" : Size < 1048576 ? $"{Size / 1024d:N1} KB" : $"{Size / 1048576d:N1} MB";
}

sealed class HostClient : IDisposable
{
    [DllImport("kernel32", SetLastError = true)]
    static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);

    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    readonly string key = Guid.NewGuid().ToString();
    readonly NamedPipeServerStream commands, events;
    readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> pending = new();
    readonly SemaphoreSlim operation = new(1, 1);
    readonly Channel<string> outgoing = Channel.CreateUnbounded<string>(new() { SingleReader = true });
    readonly CancellationTokenSource cancel = new();
    Process? child;
    int number;
    int ended;
    public event Action<string, byte[]>? ConsoleBytes;
    public event Action<string>? Lost;

    public HostClient()
    {
        commands = Server("cmd", PipeDirection.Out);
        events = Server("event", PipeDirection.In);
    }

    NamedPipeServerStream Server(string suffix, PipeDirection direction) =>
        new($"Mirage-{key}-{suffix}", direction, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, 65536, 65536);

    public async Task Start()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "backend");
        var start = new ProcessStartInfo(Path.Combine(dir, "MirageHost.exe"), key)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = dir
        };
        start.Environment["MIRAGE_SHARED_PANEL"] = "1";
        start.Environment["MIRAGE_QEMU"] = Path.Combine(AppContext.BaseDirectory, "qemu", "qemu-system-arm.exe");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var connect = Task.WhenAll(commands.WaitForConnectionAsync(timeout.Token), events.WaitForConnectionAsync(timeout.Token));
        child = Process.Start(start) ?? throw new IOException("无法启动本地服务");
        if (await Task.WhenAny(connect, child.WaitForExitAsync(timeout.Token)) != connect)
            throw new IOException(child.HasExited ? $"本地服务退出（{child.ExitCode:X8}）" : "连接本地服务超时");
        await connect;
        foreach (var pipe in new[] { commands, events })
            if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint pid) || pid != child.Id)
                throw new IOException("本地服务身份不匹配");
        _ = Task.Run(WriteLoop);
        _ = Task.Run(ReadLoop);
    }

    async Task WriteLoop()
    {
        try
        {
            await foreach (var line in outgoing.Reader.ReadAllAsync(cancel.Token))
                await commands.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"), cancel.Token);
        }
        catch (Exception ex) { End(ex.Message); }
    }

    async Task ReadLoop()
    {
        try
        {
            using var input = new StreamReader(events, Encoding.UTF8, false, 65536, true);
            while (await input.ReadLineAsync(cancel.Token) is { } line)
            {
                using var doc = JsonDocument.Parse(line);
                var data = doc.RootElement;
                if (data.TryGetProperty("console", out var bytes))
                {
                    ConsoleBytes?.Invoke(data.GetProperty("device").GetString()!, bytes.GetBytesFromBase64());
                    continue;
                }
                var id = data.GetProperty("id").GetInt32();
                if (id == 0 && data.TryGetProperty("error", out var invalid))
                    throw new IOException(invalid.GetString());
                if (!pending.TryGetValue(id, out var reply)) continue;
                if (data.TryGetProperty("error", out var error)) reply.TrySetException(new IOException(error.GetString()));
                else reply.TrySetResult(data.GetProperty("value").Clone());
            }
            End("本地服务已断开");
        }
        catch (Exception ex) { End(ex.Message); }
    }

    public async Task<T> Call<T>(string op, string? device = null, string? text = null, string? key = null,
        string? volume = null, string? path = null, bool? shell = null, bool? bluetooth = null)
    {
        // 与 MirageHost 的操作锁保持一致。按键抬起前可继续轮询状态与传输画面。
        bool exclusive = op is not ("states" or "panel" or "archive" or "refreshArchive");
        if (exclusive) await operation.WaitAsync(cancel.Token);
        int id = Interlocked.Increment(ref number);
        var reply = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending[id] = reply;
        try
        {
            if (!outgoing.Writer.TryWrite(JsonSerializer.Serialize(new { id, op, device, text, key, volume, path, shell, bluetooth })))
                throw new IOException("服务已断开");
            return (await reply.Task).Deserialize<T>(Json)!;
        }
        finally
        {
            pending.TryRemove(id, out _);
            if (exclusive) operation.Release();
        }
    }

    public void Touch(string device, int x, int y, bool down) =>
        outgoing.Writer.TryWrite(JsonSerializer.Serialize(new { id = 0, op = "touch", device, x, y, down }));

    void End(string message)
    {
        if (Interlocked.Exchange(ref ended, 1) != 0) return;
        outgoing.Writer.TryComplete();
        foreach (var item in pending.Values) item.TrySetException(new IOException(message));
        if (!cancel.IsCancellationRequested) Lost?.Invoke(message);
    }

    public void Dispose()
    {
        cancel.Cancel();
        End("窗口已关闭");
        commands.Dispose();
        events.Dispose();
        child?.Dispose();
    }
}
