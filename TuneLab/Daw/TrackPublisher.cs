using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using TuneLab.Audio;
using TuneLab.Data;
using TuneLab.Data.Synthesis;
using TuneLab.Foundation;

namespace TuneLab.Daw;

// 在编辑器线程分块取样，写完一整轨才原子替换。宿主按绝对采样位置读取，
// 因而跳转、循环及离线导出不依赖编辑器定时器的速度。
internal sealed class TrackPublisher(string directory, Project project)
{
    internal const int Lanes = 16;
    public string Directory => directory;
    public Project Project => project;
    public bool Failed { get; private set; }
    readonly Dictionary<int, int> mPublished = new();
    int mRevision;
    bool mBusy;
    bool mStopped;
    bool mCacheValid;
    public bool CacheReady => mCacheValid;
    public byte[]? SnapshotHash { get; set; }

    public void Stop()
    {
        mStopped = true;
        Invalidate();
    }

    public void Invalidate()
    {
        mRevision++;
        mCacheValid = false;
        mPublished.Clear();
    }

    internal static void Replace(string destination, byte[] bytes)
    {
        string temp = destination + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, destination, true);
        }
        finally { File.Delete(temp); }
    }

    // 合成完成可能不改变工程撤销栈，单独检查音频段的身份。
    static int Signature(MidiPart[] parts)
    {
        var hash = new HashCode();
        foreach (var part in parts)
        {
            hash.Add(part);
            foreach (var segment in part.SynthesizedSegments)
            {
                hash.Add(segment.Audio.StartTime);
                hash.Add(segment.Audio.Samples);
            }
        }
        return hash.ToHashCode();
    }

    static bool Ready(MidiPart part)
    {
        var status = part.GetSynthesisStatus();
        return part.SynthesizedSegments.Count != 0 &&
            status.Any(s => s.State == SynthesisDisplayState.Final) &&
            !status.Any(s => s.State is SynthesisDisplayState.Failed
                or SynthesisDisplayState.Synthesizing or SynthesisDisplayState.Pending);
    }

    public async void Refresh()
    {
        if (mBusy || mStopped)
            return;

        mBusy = true;
        int revision = mRevision;
        try
        {
            var tracks = project.Tracks.ToArray();
            bool complete = true;
            string marker = Path.Combine(directory, "cache.sha256");
            bool solo = tracks.Any(t => t.IsSolo.Value);
            int rate = AudioEngine.SampleRate.Value;
            for (int i = 0; i < Lanes; ++i)
            {
                if (mStopped || revision != mRevision)
                    return;
                var track = i < tracks.Length ? tracks[i] : null;
                var parts = track?.Parts.OfType<MidiPart>().Where(p => p.Notes.Any()).ToArray() ?? [];
                bool audible = track != null && !track.IsMute.Value && (!solo || track.IsSolo.Value);
                if (!audible)
                    parts = [];
                else if (!parts.All(Ready))
                {
                    parts = [];
                    complete = false;
                }

                // 静音、删轨和等待合成都要发布空轨，避免播放上一次的内容。
                int key = HashCode.Combine(rate, Signature(parts));
                if (mPublished.TryGetValue(i, out int old) && key == old)
                    continue;

                if (mCacheValid)
                {
                    File.Delete(marker);
                    mCacheValid = false;
                }
                string file = Path.Combine(directory, $"lane-{i + 1}.pcm");
                if (parts.Length == 0)
                {
                    File.Delete(file);
                }
                else
                {
                    var source = (IAudioTrack)track!;
                    if (!await WriteTrackAsync(file, rate, parts, source.Volume, source.Pan,
                        () => !mStopped && revision == mRevision && AudioEngine.SampleRate.Value == rate &&
                            key == HashCode.Combine(rate, Signature(parts)) && parts.All(Ready)))
                        return;
                }
                mPublished[i] = key;
            }
            if (complete && !mCacheValid && SnapshotHash != null && revision == mRevision)
            {
                Replace(marker, SnapshotHash);
                mCacheValid = true;
            }
            Failed = false;
        }
        catch (Exception ex)
        {
            if (!Failed)
                Log.Error("DAW track publication failed: " + ex.Message);
            Failed = true;
        }
        finally { mBusy = false; }
    }

    internal static async Task<bool> WriteTrackAsync(string path, int rate, IAudioSource[] parts,
        double volume, double pan, Func<bool> current)
    {
        string temp = path + "." + Guid.NewGuid().ToString("N");
        const int blockSize = 16384;
        float left = (float)(volume * (1 - pan));
        float right = (float)(volume * (1 + pan));
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 65536, FileOptions.Asynchronous))
            {
                using var writer = new BinaryWriter(output);
                writer.Write(0x31414c54); // TLA1, little-endian
                writer.Write(rate);
                writer.Write(parts.Length);
                var data = new byte[blockSize * 8];
                foreach (var part in parts)
                {
                    int length = part.SampleCount;
                    if (length < 0 || output.Position + 8 + 8L * length > 512L * 1024 * 1024)
                        throw new InvalidDataException("DAW track exceeds 512 MiB.");
                    writer.Write(checked((int)(part.StartTime * rate)));
                    writer.Write(length);
                    for (int offset = 0; offset < length; offset += blockSize)
                    {
                        int count = Math.Min(blockSize, length - offset);
                        Render(part.GetAudioData(offset, count), count, left, right, data);
                        await output.WriteAsync(data.AsMemory(0, count * 8));
                        await Task.Yield();
                        if (!current())
                            return false;
                    }
                }
            }
            if (!current())
                return false;
            File.Move(temp, path, true);
            return true;
        }
        finally { File.Delete(temp); }
    }

    static void Render(IAudioData source, int count, float left, float right, byte[] buffer)
    {
        var samples = MemoryMarshal.Cast<byte, float>(buffer);
        for (int i = 0; i < count; i++)
        {
            samples[i * 2] = left * source.GetLeft(i);
            samples[i * 2 + 1] = right * source.GetRight(i);
        }
    }
}
