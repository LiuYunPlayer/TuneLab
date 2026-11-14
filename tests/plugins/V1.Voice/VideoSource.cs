using TuneLab.Foundation;
using TuneLab.SDK;

namespace TuneLab.TestPlugins.V1Voice;

// 视频演示（播放状态 + 两块画布共享一个视频源）的数据与插件级资源，分三层：
// · 选哪个视频 = part 属性里的普通字段（Path：文件路径，Start：视频 0 秒落在工程的第几秒）。两块画布（侧栏的播放器
//   VideoPlayerCanvas、参数区的胶片条 VideoStripCanvas）都在声明时从 part 的声明视图读它、交给工厂捕获——改了路径，
//   part 数据一提交宿主就重新声明，两边同时拿到新值，插件不用自己同步。
// · 解码与帧 = 插件级缓存（VideoFrames），按路径共享：两块画布只问它"第几帧"，不各开解码器；同一个文件多个 part 用也只算一份。
// · 播到哪 = 全局的 TuneLabContext.Global.Playback。
// 对齐口径统一用全局秒：侧栏画布没有时间轴、不知道 part 在哪，所以视频时间 = 全局秒 − Start，胶片条也按这个口径画。
// 演示不带解码库：路径只决定程序生成的画面风格（底色、球速），文件不必真的存在。
readonly record struct VideoSource(string Path, double Start)
{
    public const string PathKey = "video_path";
    public const string StartKey = "video_start";
    public const double FrameRate = 30;

    public bool IsEmpty => string.IsNullOrWhiteSpace(Path);

    public static VideoSource Read(PropertyObject partProperties)
    {
        var path = partProperties.GetString(PathKey, string.Empty);
        var start = partProperties.GetDouble(StartKey, 0);
        return new(path, double.IsFinite(start) ? start : 0);
    }

    // 全局秒 → 帧号；视频开始之前为 -1。
    public long FrameAt(double globalSecond)
    {
        double t = globalSecond - Start;
        return t < 0 ? -1 : (long)Math.Floor(t * FrameRate);
    }
}

// 插件级帧缓存：按（路径、帧号、尺寸）存生成好的图，最近最少使用的先淘汰（淘汰即 Dispose）。
// 画布不持有图：每次 Render 现取现画——已经画出去的那一帧不受之后 Dispose 影响（CanvasImage 的约定），所以淘汰随时安全。
// 只在 UI 线程上用（画布回调都在 UI 线程）。
static class VideoFrames
{
    public const int PlayerWidth = 320, PlayerHeight = 180;
    public const int ThumbWidth = 128, ThumbHeight = 72;
    const int Capacity = 400;

    public static CanvasImage Get(string path, long frame, int width, int height)
    {
        var key = (path, frame, width, height);
        if (mEntries.TryGetValue(key, out var node))
        {
            mOrder.Remove(node);
            mOrder.AddFirst(node);
            return node.Value.Image;
        }
        var image = CanvasImage.FromPixelData(width, height, Generate(Seed(path), frame / VideoSource.FrameRate, width, height));
        node = mOrder.AddFirst((key, image));
        mEntries[key] = node;
        while (mOrder.Count > Capacity)
        {
            var last = mOrder.Last!;
            mOrder.RemoveLast();
            mEntries.Remove(last.Value.Key);
            last.Value.Image.Dispose();
        }
        return image;
    }

    // 路径的稳定散列（FNV-1a）：同一路径每次启动都是同一种画面。
    static uint Seed(string path)
    {
        uint hash = 2166136261;
        foreach (char c in path)
            hash = (hash ^ c) * 16777619;
        return hash;
    }

    // 程序生成一帧：底色色相随时间转（起点由路径定）、一个弹跳的球（速度由路径定）、底部进度条（每 4 秒一圈）。
    static byte[] Generate(uint seed, double t, int width, int height)
    {
        var pixels = new byte[width * height * 4];
        var (br, bg, bb) = Hue(seed % 360 + t * 36);
        double speed = 1.2 + seed % 7 * 0.2;
        double radius = height * 0.08;
        double ballX = radius * 2 + (width - radius * 4) * (0.5 + 0.5 * Math.Sin(t * speed));
        double ballY = height - radius * 3 - (height - radius * 6) * Math.Abs(Math.Sin(t * Math.PI));
        double progress = t / 4 % 1;
        int barHeight = Math.Max(2, height / 22);
        for (int y = 0; y < height; y++)
        {
            double shade = 0.35 + 0.4 * y / height;
            for (int x = 0; x < width; x++)
            {
                int i = (y * width + x) * 4;
                byte r = (byte)(br * shade), g = (byte)(bg * shade), b = (byte)(bb * shade);
                double dx = x - ballX, dy = y - ballY;
                if (dx * dx + dy * dy < radius * radius)
                    (r, g, b) = ((byte)255, (byte)255, (byte)255);
                else if (y >= height - barHeight && x < width * progress)
                    (r, g, b) = ((byte)255, (byte)220, (byte)90);
                pixels[i] = r;
                pixels[i + 1] = g;
                pixels[i + 2] = b;
                pixels[i + 3] = 255;
            }
        }
        return pixels;
    }

    static (double R, double G, double B) Hue(double degrees)
    {
        double h = (degrees % 360 + 360) % 360 / 60;
        double x = 255 * (1 - Math.Abs(h % 2 - 1));
        return (int)h switch
        {
            0 => (255, x, 0),
            1 => (x, 255, 0),
            2 => (0, 255, x),
            3 => (0, x, 255),
            4 => (x, 0, 255),
            _ => (255, 0, x),
        };
    }

    static readonly Dictionary<(string, long, int, int), LinkedListNode<((string, long, int, int) Key, CanvasImage Image)>> mEntries = [];
    static readonly LinkedList<((string, long, int, int) Key, CanvasImage Image)> mOrder = new();
}

// 跟随播放的画布实例：播放状态变了要做什么。
interface IPlaybackFollower
{
    void OnPlaybackChanged();
}

// 插件级的播放状态订阅：只订一次，弱引用各个实例，通知来了转给还活着的那些。
// 画布控件没有"实例作废"的回调，在实例里订阅就再也退不掉（实例连同它的资源被订阅一直拽着）；弱引用让宿主丢掉的实例照常回收，
// 已作废但还没回收的实例收到也无害（宿主对作废实例的 Invalidate 不生效）。
static class PlaybackFollowers
{
    public static void Add(IPlaybackFollower follower)
    {
        EnsureSubscribed();
        mFollowers.Add(new(follower));
    }

    static void EnsureSubscribed()
    {
        if (mSubscribed)
            return;
        mSubscribed = true;
        var playback = TuneLabContext.Global.Playback;
        playback.Time.Modified.Subscribe(Notify);
        playback.IsPlaying.Modified.Subscribe(Notify);
    }

    static void Notify()
    {
        mFollowers.RemoveAll(follower => !follower.TryGetTarget(out _));
        foreach (var follower in mFollowers.ToArray())
        {
            if (follower.TryGetTarget(out var target))
                target.OnPlaybackChanged();
        }
    }

    static bool mSubscribed;
    static readonly List<WeakReference<IPlaybackFollower>> mFollowers = [];
}
