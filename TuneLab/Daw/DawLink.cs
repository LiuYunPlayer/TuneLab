using System;
using System.IO;
using System.Security.Cryptography;
using Avalonia.Threading;
using TuneLab.Audio;
using TuneLab.Data;
using TuneLab.Extensions.Formats.TLP;
using TuneLab.Foundation;
using TuneLab.UI;

namespace TuneLab.Daw;

// 只在打开插件创建的工作副本时启用。主进程不接收外部打开指令，切换工程、
// 未保存更改确认和恢复仍然走编辑器自身的路径。
internal sealed class DawLink
{
    readonly Editor mEditor;
    readonly DispatcherTimer mTimer = new() { Interval = TimeSpan.FromMilliseconds(20) };
    readonly Avalonia.Controls.Button mMode;
    readonly Action<bool> mEnablePlay;
    readonly string mRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        "Library", "Application Support", "TuneLab", "DawSessions");
    ProjectDocument Document => mEditor.Document;
    HostClock? mClock;
    TrackPublisher? mPublisher;
    bool mDirty;
    bool mFailed;
    long mNextPublish;
    double mLastPosition = double.NaN;

    public DawLink(Editor editor, Avalonia.Controls.Button mode, Action<bool> enablePlay)
    {
        mEditor = editor;
        mMode = mode;
        mEnablePlay = enablePlay;
        mode.Click += (_, _) => Follow(!AudioEngine.HostMonitoring);
        Document.ProjectNameChanged.Subscribe(Connect);
        Document.StatusChanged += () =>
        {
            if (mPublisher != null && !Document.HasUncommittedChanges)
            {
                mPublisher.Invalidate();
                mDirty = true;
                UpdateMode();
            }
        };
        mTimer.Tick += (_, _) => Tick();
    }

    internal static string? SessionDirectory(string path, string root)
    {
        if (!Path.IsPathFullyQualified(path) || Path.GetFileName(path) is not ("Session.tlpx" or "Snapshot.tlpx"))
            return null;
        var directory = Path.GetDirectoryName(path);
        if (directory == null || Path.GetDirectoryName(directory) != root ||
            !Guid.TryParseExact(Path.GetFileName(directory), "N", out _))
            return null;
        return directory;
    }

    void Connect()
    {
        var directory = SessionDirectory(Document.Path, mRoot);
        if (mPublisher != null && mPublisher.Directory == directory && mPublisher.Project == Document.Project)
        {
            mDirty = true;
            UpdateMode();
            return;
        }

        if (directory == null && mPublisher == null)
            return;

        mTimer.Stop();
        mClock?.Dispose();
        mClock = null;
        mPublisher?.Stop();
        mPublisher = null;
        mMode.IsVisible = false;
        Follow(false);
        if (directory == null || Document.Project == null)
            return;

        try
        {
            var clock = Path.Combine(directory, "clock");
            if (new DirectoryInfo(directory).LinkTarget != null || !File.Exists(clock) ||
                new FileInfo(clock) is not { LinkTarget: null, Length: 4096 })
                return;
            mClock = new HostClock(clock);
            mPublisher = new TrackPublisher(directory, Document.Project);
            mNextPublish = 0;
            mDirty = true;
            mFailed = false;
            mMode.IsVisible = true;
            Follow(true);
            mTimer.Start();
        }
        catch (Exception ex) { Log.Error("DAW connection failed: " + ex.Message); }
    }

    void Follow(bool follow)
    {
        mLastPosition = double.NaN;
        AudioEngine.SetHostMonitoring(follow);
        mEnablePlay(!follow);
        UpdateMode();
    }

    void UpdateMode()
    {
        string mode = AudioEngine.HostMonitoring ? "DAW" : "Local";
        bool pending = mDirty || mPublisher is { CacheReady: false };
        string label = mFailed ? mode + " !" : pending ? mode + " …" : mode;
        if (!Equals(mMode.Content, label))
            mMode.Content = label;
    }

    void Tick()
    {
        if (mPublisher is not { } publisher || publisher.Project != Document.Project)
            return;

        try
        {
            if (AudioEngine.HostMonitoring && mClock != null &&
                mClock.TryRead(out double seconds, out bool playing) && seconds != mLastPosition)
            {
                double tick = publisher.Project.TempoManager.GetTick(seconds);
                if (double.IsFinite(tick))
                {
                    mLastPosition = seconds;
                    mEditor.Playhead.Pos = tick;
                    Scroll(mEditor.TrackWindow.TickAxis, tick, playing);
                    Scroll(mEditor.PianoTickAxis, tick, playing);
                }
            }

            long now = Environment.TickCount64;
            if (now < mNextPublish || Document.HasUncommittedChanges)
                return;
            mNextPublish = now + 150;
            if (mDirty)
            {
                var file = new NativeProjectFile
                {
                    Project = publisher.Project.GetInfo(),
                    Editor = mEditor.CaptureEditorInfo(),
                    Export = publisher.Project.GetExportConfig(),
                };
                using var stream = new MemoryStream();
                new TuneLabProjectCbor().SerializeNative(stream, file);
                if (stream.Length > 32 * 1024 * 1024)
                    throw new InvalidDataException("Project exceeds the 32 MiB VST state limit.");
                var bytes = stream.ToArray();
                publisher.Invalidate();
                File.Delete(Path.Combine(publisher.Directory, "cache.sha256"));
                TrackPublisher.Replace(Path.Combine(publisher.Directory, "Snapshot.tlpx"), bytes);
                publisher.SnapshotHash = SHA256.HashData(bytes);
                mDirty = false;
            }
            publisher.Refresh();
            mFailed = publisher.Failed;
            UpdateMode();
        }
        catch (Exception ex)
        {
            if (!mFailed)
                Log.Error("DAW synchronization failed: " + ex.Message);
            mFailed = true;
            UpdateMode();
        }
    }

    static void Scroll(TickAxis axis, double tick, bool playing)
    {
        double width = axis.ViewLength;
        if (width < 30 || axis.IsMoveAnimating)
            return;
        double x = axis.Tick2X(tick);
        if (x < 0 || x >= width)
            axis.MoveTickToX(tick, width * (playing ? 0.25 : 0.5));
    }
}
