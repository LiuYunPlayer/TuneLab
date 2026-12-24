using System.IO.MemoryMappedFiles;
using TuneLab.Audio;
using TuneLab.Daw;
using Xunit;

namespace TuneLab.Tests;

public sealed class DawLinkTests : IDisposable
{
    readonly string mRoot = Directory.CreateTempSubdirectory("tl-bridge-").FullName;
    public void Dispose() => Directory.Delete(mRoot, true);

    [Fact]
    public void DoesNotLinkOrdinaryDocuments()
    {
        string folder = Path.Combine(mRoot, Guid.NewGuid().ToString("N"));
        Assert.Equal(folder, DawLink.SessionDirectory(Path.Combine(folder, "Session.tlpx"), mRoot));
        Assert.Null(DawLink.SessionDirectory(Path.Combine(folder, "Other.tlpx"), mRoot));
        Assert.Null(DawLink.SessionDirectory(Path.Combine(mRoot, "Session.tlpx"), mRoot));
        Assert.Null(DawLink.SessionDirectory(Path.Combine(folder, "Session.tlpx"), mRoot + "-other"));
        Assert.Null(DawLink.SessionDirectory("", mRoot));
    }

    [Fact]
    public void ReadsOnlyNewCompleteRecentClockFramesAndAcceptsLoopBack()
    {
        string path = Path.Combine(mRoot, "clock");
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite);
        using var mapping = MemoryMappedFile.CreateFromFile(stream, null, 4096, MemoryMappedFileAccess.ReadWrite,
            HandleInheritability.None, leaveOpen: true);
        using var writer = mapping.CreateViewAccessor();
        using var clock = new HostClock(path);
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        void Frame(long seq, long stamp, double seconds, bool play)
        {
            writer.Write(8, stamp);
            writer.Write(16, seconds);
            writer.Write(24, play ? 1L : 0L);
            writer.Write(0, seq);
        }
        Frame(1, now, 10, true);
        Assert.False(clock.TryRead(out _, out _));
        Frame(2, now, 10, true);
        Assert.True(clock.TryRead(out double first, out bool playing));
        Assert.True(playing);
        Assert.Equal(10, first);
        Assert.False(clock.TryRead(out _, out _));
        Frame(4, now - 2000, 11, true);
        Assert.False(clock.TryRead(out _, out _));
        Frame(6, now, double.NaN, false);
        Assert.False(clock.TryRead(out _, out _));
        Frame(8, now, 2.5, false);
        Assert.True(clock.TryRead(out double next, out bool stopped));
        Assert.False(stopped);
        Assert.Equal(2.5, next);
    }

    sealed class StereoMarker : IAudioSource, IAudioData
    {
        public double StartTime => 0.25;
        public int SampleRate => 48000;
        public int SampleCount => 4;
        public int Count => SampleCount;
        public IAudioData GetAudioData(int offset, int count) => this;
        public float GetLeft(int index) => index / 4f;
        public float GetRight(int index) => -index / 4f;
        public void OnSampleRateChanged() { }
    }

    [Fact]
    public async Task PublishIsAtomicAndPreservesStartGainPanAndStereo()
    {
        string path = Path.Combine(mRoot, "lane-1.pcm");
        IAudioSource[] sources = [new StereoMarker()];
        Assert.True(await TrackPublisher.WriteTrackAsync(path, 48000, sources, 0.5, 0.5, () => true));
        var initial = File.ReadAllBytes(path);
        using var input = new BinaryReader(new MemoryStream(initial));
        Assert.Equal(0x31414c54, input.ReadInt32());
        Assert.Equal(48000, input.ReadInt32());
        Assert.Equal(1, input.ReadInt32());
        Assert.Equal(12000, input.ReadInt32());
        Assert.Equal(4, input.ReadInt32());
        for (int i = 0; i < 4; i++)
        {
            Assert.Equal(i / 16f, input.ReadSingle());
            Assert.Equal(-3 * i / 16f, input.ReadSingle());
        }
        Assert.False(await TrackPublisher.WriteTrackAsync(path, 48000, sources, 1, 0, () => false));
        Assert.Equal(initial, File.ReadAllBytes(path));
        Assert.Single(Directory.GetFiles(mRoot));
    }
}

[CollectionDefinition("DAW monitoring", DisableParallelization = true)]
public class MonitoringCollection { }

[Collection("DAW monitoring")]
public sealed class MonitoringTests
{
    [Fact]
    public void HostMonitoringPausesAndPreventsLocalRestartUntilReleased()
    {
        bool playing = AudioEngine.IsPlaying;
        try
        {
            AudioEngine.Play();
            Assert.True(AudioEngine.IsPlaying);
            AudioEngine.SetHostMonitoring(true);
            Assert.False(AudioEngine.IsPlaying);
            AudioEngine.Play();
            Assert.False(AudioEngine.IsPlaying);
            AudioEngine.SetHostMonitoring(false);
            AudioEngine.Play();
            Assert.True(AudioEngine.IsPlaying);
        }
        finally
        {
            AudioEngine.SetHostMonitoring(false);
            if (!playing)
                AudioEngine.Pause();
        }
    }
}
