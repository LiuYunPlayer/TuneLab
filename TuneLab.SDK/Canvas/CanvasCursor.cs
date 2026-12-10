using System;
using TuneLab.Foundation;

namespace TuneLab.SDK;

// 指针形状（ICanvasHost.Cursor）：标准形状由宿主映射到所在平台的标准指针；也可以用图片自定义（FromImage）。
// 不可改写。标准形状是共享实例；自定义的建一次、反复设同一个对象即可（宿主按对象缓存转换结果，每次新建会反复转换）。
public sealed class CanvasCursor
{
    public static CanvasCursor Default { get; } = new(CanvasCursorKind.Default);           // 不指定：用宿主在这里本来的指针（普通箭头；参数面板按着 Shift 时是拉选区的 I 形……）
    public static CanvasCursor SizeVertical { get; } = new(CanvasCursorKind.SizeVertical);     // 上下箭头：上下拖（抬升 / 降低、拖横向的分界线）
    public static CanvasCursor SizeHorizontal { get; } = new(CanvasCursorKind.SizeHorizontal); // 左右箭头：左右拖（拖时间、拖竖向的分界线）
    public static CanvasCursor Move { get; } = new(CanvasCursorKind.Move);                   // 四向箭头：自由拖动（拖锚点）
    public static CanvasCursor Cross { get; } = new(CanvasCursorKind.Cross);                 // 十字：画（画笔、落点）
    public static CanvasCursor NotAllowed { get; } = new(CanvasCursorKind.NotAllowed);       // 禁止：这里不能操作
    public static CanvasCursor IBeam { get; } = new(CanvasCursorKind.IBeam);                 // I 形：拉选区（同宿主参数面板按着 Shift 拉选区）、文字

    // 自定义：把 image 按 width × height（逻辑像素，同画布坐标）显示成指针，hotspot 是指针尖在这块区域里的位置（左上角为原点，与 width / height 同为逻辑像素）。
    // · 宿主按屏幕缩放栅格化（SVG 在任何缩放下都清晰，位图按需缩放）；各平台对指针尺寸有上限，超出时宿主等比缩小。
    //   常见的指针在 32 × 32 逻辑像素以内。
    // · 宿主在设置时（与屏幕缩放变化时）取用图片：之后 Dispose 图片不影响正在显示的指针；图片已 Dispose 时设这个指针按 Default
    //  （宿主记一条错误）。要一直可用就别 Dispose 它。
    // · hotspot 超出区域时宿主钳到区域内。
    // width / height 不是正的有限数、hotspot 不是有限数抛 ArgumentException（ArgumentOutOfRangeException）。
    public static CanvasCursor FromImage(CanvasImage image, double width, double height, Point hotspot)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (!double.IsFinite(width) || width <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), width, "Width must be a positive finite number.");
        if (!double.IsFinite(height) || height <= 0)
            throw new ArgumentOutOfRangeException(nameof(height), height, "Height must be a positive finite number.");
        if (!double.IsFinite(hotspot.X) || !double.IsFinite(hotspot.Y))
            throw new ArgumentOutOfRangeException(nameof(hotspot), "Hotspot must be finite.");
        return new(CanvasCursorKind.Image) { Image = image, Width = width, Height = height, Hotspot = hotspot };
    }

    // —— 宿主侧 ——
    internal CanvasCursorKind Kind { get; }
    internal CanvasImage? Image { get; private init; }
    internal double Width { get; private init; }
    internal double Height { get; private init; }
    internal Point Hotspot { get; private init; }

    CanvasCursor(CanvasCursorKind kind) => Kind = kind;
}

internal enum CanvasCursorKind
{
    Default,
    SizeVertical,
    SizeHorizontal,
    Move,
    Cross,
    NotAllowed,
    IBeam,
    Image,
}
