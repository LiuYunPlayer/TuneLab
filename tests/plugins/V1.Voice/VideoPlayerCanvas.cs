using System.Globalization;
using TuneLab.Foundation;
using TuneLab.SDK;

namespace TuneLab.TestPlugins.V1Voice;

// 视频播放器：part 属性侧栏里的普通画布（CanvasConfig），画播放头所在时刻的那一帧（视频源与帧缓存见 VideoSource.cs）。
// 与时间轴缩放、滚动无关，按 16:9 画进画布、留黑边。不存值（字段的值从不写）。
// 覆盖：
// · Playback.Time：播放中每个缓冲通知一次、停止时跳转也通知——帧号变了才重画，同一帧里的多次通知什么都不做。
// · Playback.IsPlaying：角标显示播放 / 暂停。
// · 订阅经插件级的 PlaybackFollowers（弱引用），不挂在实例上。
// · 多选 part：显示第一个 part 的视频（演示从简）。
sealed class VideoPlayerCanvas : ICanvasControl, IPlaybackFollower
{
    public const string Key = "video_player";

    public static CanvasConfig Config(VideoSource source)
        => CanvasConfig.Create(VideoFrames.PlayerWidth, VideoFrames.PlayerHeight, host => new VideoPlayerCanvas(host, source))
            .WithSummary(source.IsEmpty ? "No video" : System.IO.Path.GetFileName(source.Path));

    static readonly CanvasBrush Black = CanvasBrush.Solid(Color.FromRgb(0, 0, 0));
    static readonly CanvasBrush LabelBrush = CanvasBrush.Solid(Color.FromRgb(255, 255, 255));
    static readonly CanvasBrush HintBrush = CanvasBrush.Solid(Color.FromArgb(150, 255, 255, 255));
    static readonly CanvasBrush LabelBack = CanvasBrush.Solid(Color.FromArgb(150, 0, 0, 0));
    static readonly CanvasTextStyle LabelStyle = CanvasTextStyle.Create().WithFontSize(11).WithAlignment(CanvasAlignment.LeftTop);
    static readonly CanvasTextStyle HintStyle = CanvasTextStyle.Create().WithFontSize(12);

    VideoPlayerCanvas(ICanvasHost host, VideoSource source)
    {
        mHost = host;
        mSource = source;
        (mFrame, mPlaying) = Current();
        PlaybackFollowers.Add(this);
    }

    (long Frame, bool Playing) Current()
    {
        var playback = TuneLabContext.Global.Playback;
        return (mSource.FrameAt(playback.Time.Value), playback.IsPlaying.Value);
    }

    public void OnPlaybackChanged()
    {
        var current = Current();
        if (current == (mFrame, mPlaying))
            return;
        (mFrame, mPlaying) = current;
        mHost.Invalidate();
    }

    public void Render(ICanvasDrawing d)
    {
        var all = new Rect(0, 0, mHost.Width, mHost.Height);
        d.FillRectangle(all, Black, 4);
        if (mSource.IsEmpty)
        {
            d.DrawText("No video — pick a file above", all, HintBrush, HintStyle);
            return;
        }

        // 16:9 放进画布、居中留黑边。
        double scale = Math.Min(mHost.Width / VideoFrames.PlayerWidth, mHost.Height / VideoFrames.PlayerHeight);
        double width = VideoFrames.PlayerWidth * scale, height = VideoFrames.PlayerHeight * scale;
        var box = new Rect((mHost.Width - width) / 2, (mHost.Height - height) / 2, width, height);
        if (mFrame >= 0)
            d.DrawImage(VideoFrames.Get(mSource.Path, mFrame, VideoFrames.PlayerWidth, VideoFrames.PlayerHeight), box);
        else
            d.DrawText("Starts at " + mSource.Start.ToString("0.###", CultureInfo.InvariantCulture) + "s", box, HintBrush, HintStyle);

        string label = (mPlaying ? "▶ " : "❚❚ ")
            + (mFrame < 0 ? "before start" : (mFrame / VideoSource.FrameRate).ToString("0.000", CultureInfo.InvariantCulture) + "s  frame " + mFrame);
        var size = d.MeasureText(label, LabelStyle);
        d.FillRectangle(new Rect(box.Left + 4, box.Top + 4, size.Width + 8, size.Height + 4), LabelBack, 3);
        d.DrawText(label, new Rect(box.Left + 8, box.Top + 6, 0, 0), LabelBrush, LabelStyle);
    }

    readonly ICanvasHost mHost;
    readonly VideoSource mSource;
    long mFrame;
    bool mPlaying;
}
