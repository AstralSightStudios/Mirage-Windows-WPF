using System.IO;
using System.IO.MemoryMappedFiles;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Mirage.Desktop;

sealed unsafe class SharedPanel : IDisposable
{
    const int Header = 64, Capacity = Header + 1024 * 1024 * 4;
    readonly MemoryMappedFile mapping;
    readonly MemoryMappedViewAccessor view;
    byte* address;
    byte[] scratch = [];
    int displayed;
    public WriteableBitmap? Image { get; private set; }
    public uint Sequence => unchecked((uint)displayed);
    public bool HasPicture { get; private set; }

    public SharedPanel(string name)
    {
        if (!name.StartsWith(@"Local\MiragePanel-", StringComparison.Ordinal) ||
            !Guid.TryParseExact(name[@"Local\MiragePanel-".Length..], "D", out _)) throw new IOException("无效的画面标识");
        mapping = MemoryMappedFile.OpenExisting(name, MemoryMappedFileRights.Read);
        try
        {
            view = mapping.CreateViewAccessor(0, Capacity, MemoryMappedFileAccess.Read);
            byte* start = null;
            view.SafeMemoryMappedViewHandle.AcquirePointer(ref start);
            address = start + view.PointerOffset;
        }
        catch { mapping.Dispose(); throw; }
    }

    public bool ReadFrame()
    {
        int* header = (int*)address;
        int version = Volatile.Read(ref header[0]);
        if ((version & 1) != 0 || version == displayed) return false;
        int width = header[1], height = header[2], stride = header[3];
        if (width is < 1 or > 1024 || height is < 1 or > 1024 || stride != width * 4) return false;

        // 写入序号变化说明 QEMU 已覆盖了部分行，丢弃本次快照并保留屏幕上的完整帧。
        int count = height * stride;
        if (scratch.Length != count) scratch = GC.AllocateUninitializedArray<byte>(count);
        new ReadOnlySpan<byte>(address + Header, count).CopyTo(scratch);
        Thread.MemoryBarrier();
        if (version != Volatile.Read(ref header[0])) return false;
        // 屏幕初始化会先提交全黑帧。首次出图只统计含可见像素的完整帧。
        if (!HasPicture)
        {
            var pixels = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(scratch);
            foreach (uint pixel in pixels)
                if ((pixel & 0xFFFFFF) != 0) { HasPicture = true; break; }
        }
        if (Image == null || Image.PixelWidth != width || Image.PixelHeight != height)
            Image = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgr32, null);
        if (!Image.TryLock(new Duration(TimeSpan.Zero))) return false;
        try
        {
            scratch.AsSpan().CopyTo(new Span<byte>(Image.BackBuffer.ToPointer(), count));
            Image.AddDirtyRect(new Int32Rect(0, 0, width, height));
            displayed = version;
            return true;
        }
        finally { Image.Unlock(); }
    }

    public void Dispose()
    {
        if (address == null) return;
        view.SafeMemoryMappedViewHandle.ReleasePointer();
        address = null;
        view.Dispose();
        mapping.Dispose();
    }
}
