using TuneLab.Foundation;
using TuneLab.SDK;

namespace TuneLab.TestPlugins.V1Voice;

// 视频胶片条：参数区的时间轴 lane 画布（TimelineLaneCanvasConfig），沿时间轴从视频开始处（全局秒 Start）往后贴缩略图。
// 与侧栏播放器（VideoPlayerCanvas）共用同一个视频源（part 属性里的 Path / Start，在声明时读）与插件级帧缓存（VideoFrames）。
// 不存值（这条 lane 的值从不写），也不跟随播放（播放头由宿主画）。
// · 缩略图按横坐标排：时间轴未必线性（速度变化处），所以先在 x 上切格、每格取它左缘那一刻的帧，而不是按固定秒数切。
// · 只画露出来的那几格。
// · IsBackground：只画缩略图，不画文字与起点线。
sealed class VideoStripCanvas(ITimelineLaneCanvasHost host, VideoSource source) : ICanvasControl
{
    public const string Id = "video_strip";

    public static TimelineLaneCanvasConfig Config(VideoSource source)
        => TimelineLaneCanvasConfig.Create(host => new VideoStripCanvas(host, source)).WithColor("#E58FB0");

    static readonly CanvasPen StartPen = CanvasPen.Create(Color.FromRgb(229, 143, 176), 2);
    static readonly CanvasPen TilePen = CanvasPen.Create(Color.FromArgb(120, 0, 0, 0));
    static readonly CanvasBrush LabelBrush = CanvasBrush.Solid(Color.FromArgb(200, 255, 255, 255));
    static readonly CanvasTextStyle LabelStyle = CanvasTextStyle.Create().WithFontSize(11).WithAlignment(CanvasAlignment.LeftTop);

    public void Render(ICanvasDrawing d)
    {
        var visible = host.VisibleBounds;
        if (source.IsEmpty)
        {
            if (!host.IsBackground)
                d.DrawText("No video (set Video Path in the part properties)", new Rect(visible.Left + 8, 8, 0, 0), LabelBrush, LabelStyle);
            return;
        }

        double tileHeight = Math.Clamp(host.Height - 24, 16, VideoFrames.ThumbHeight);
        double tileWidth = tileHeight * VideoFrames.ThumbWidth / VideoFrames.ThumbHeight;
        double startX = host.TimeAxis.SecondToX(source.Start);
        double top = 8;
        int first = Math.Max(0, (int)Math.Floor((visible.Left - startX) / tileWidth));
        int last = (int)Math.Floor((visible.Right - startX) / tileWidth);
        for (int k = first; k <= last; k++)
        {
            double left = startX + k * tileWidth;
            // 格子都从起点往后切，不会早于视频开头；第一格左缘经 SecondToX → XToSecond 往返会差一点浮点误差（略小于 Start），
            // 按"开头之前"算就丢了首帧，所以钳到第 0 帧。
            long frame = Math.Max(0, source.FrameAt(host.TimeAxis.XToSecond(left)));
            var rect = new Rect(left, top, tileWidth, tileHeight);
            d.DrawImage(VideoFrames.Get(source.Path, frame, VideoFrames.ThumbWidth, VideoFrames.ThumbHeight), rect);
            d.DrawRectangle(rect, null, TilePen);
        }

        if (host.IsBackground)
            return;
        d.DrawLine(new Point(startX, 0), new Point(startX, host.Height), StartPen);
        d.DrawText(System.IO.Path.GetFileName(source.Path), new Rect(Math.Max(startX, visible.Left) + 6, top + tileHeight + 2, 0, 0), LabelBrush, LabelStyle);
    }
}
