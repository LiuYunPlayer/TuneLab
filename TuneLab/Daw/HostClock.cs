using System;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Threading;

namespace TuneLab.Daw;

// 仅映射插件创建的一页，不需要 Unix 不支持的 .NET 命名映射。
// 固定布局和发布顺序见 tools/TuneLabBridge/Session.h。
internal sealed class HostClock : IDisposable
{
    readonly MemoryMappedViewAccessor mView;
    long mPrevious;

    public HostClock(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var file = MemoryMappedFile.CreateFromFile(stream, null, 0, MemoryMappedFileAccess.Read,
            HandleInheritability.None, leaveOpen: true);
        mView = file.CreateViewAccessor(0, 4096, MemoryMappedFileAccess.Read);
    }

    public bool TryRead(out double seconds, out bool playing)
    {
        seconds = 0;
        playing = false;
        long seq = mView.ReadInt64(0);
        if (seq <= 0 || seq == mPrevious || (seq & 1) != 0)
            return false;

        Thread.MemoryBarrier();
        long timestamp = mView.ReadInt64(8);
        double position = mView.ReadDouble(16);
        bool running = mView.ReadInt64(24) == 1;
        Thread.MemoryBarrier();

        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (mView.ReadInt64(0) != seq || timestamp < now - 500 || timestamp > now + 100 ||
            !double.IsFinite(position) || position < -60 || position > 86400)
            return false;

        mPrevious = seq;
        seconds = Math.Max(0, position);
        playing = running;
        return true;
    }

    public void Dispose() => mView.Dispose();
}
