using System.Numerics;
using System.Text;
using TuneLab.Foundation;
using TuneLab.SDK;

namespace TuneLab.TestPlugins.V1Voice;

// 画布图片与绘制状态演示（CanvasImage / DrawImage / PushClip / PushOpacity / PushTransform / DevicePixelRatio / 键盘）。
// 从左到右三块：
// · 立绘（编码位图 WebP，插件级缓存）：圆角裁剪；指针不在画布上时半透明；
// · 星形（SVG，插件级缓存）：按值旋转（PushTransform）——横拖旋转、双击复位、画布有焦点时 ← / → 每次 5°（按住连发，松开才提交）；
// · 色带（FromPixelData 自生成）：按 宽 × 设备像素比 生成才清晰，尺寸或像素比变了就先 Dispose 旧的再新建。
// 值 = 星形的旋转角度（度）。声明时取各选中对象的值交给工厂；多选不一致时按第一个对象的角度画、标签写 Mixed。
sealed class ImageDemoCanvas(ICanvasHost host, IReadOnlyList<PropertyValue> values) : ICanvasControl
{
    const double Pad = 8;

    public static readonly PropertyValue Default = PropertyValue.Create(0.0);

    // 声明时调用：values = 每个选中对象的这个字段的值（未设过的给 Default）。
    public static CanvasConfig Config(IReadOnlyList<PropertyValue> values)
        => CanvasConfig.Create(280, 96, host => new ImageDemoCanvas(host, values))
            .WithSummary(IsMixed(values) ? "Mixed" : $"{Angle(values[0]):0}°");

    static bool IsMixed(IReadOnlyList<PropertyValue> values) => values.Any(v => !v.Equals(values[0]));

    // 重资源在插件级缓存：控件实例每次声明都会重建，图片不跟着它重复解码。
    static readonly Lazy<CanvasImage?> Portrait = new(() =>
    {
        var dir = Path.GetDirectoryName(typeof(ImageDemoCanvas).Assembly.Location) ?? "";
        var path = Path.Combine(dir, "portrait.webp");
        return File.Exists(path) ? CanvasImage.FromEncodedData(File.ReadAllBytes(path)) : null;
    });

    static readonly Lazy<CanvasImage> Star = new(() => CanvasImage.FromEncodedData(Encoding.UTF8.GetBytes(
        """
        <svg xmlns="http://www.w3.org/2000/svg" width="64" height="64" viewBox="0 0 64 64">
          <polygon points="32,4 39,24 60,24 43,37 49,58 32,45 15,58 21,37 4,24 25,24" fill="#FFC440" stroke="#FFFFFF" stroke-width="2" stroke-linejoin="round"/>
          <circle cx="32" cy="32" r="5" fill="#73C2E5"/>
        </svg>
        """)));

    static readonly CanvasBrush LabelBrush = CanvasBrush.Solid(Color.FromArgb(160, 255, 255, 255));
    static readonly CanvasTextStyle LabelStyle = CanvasTextStyle.Create().WithFontSize(11).WithAlignment(CanvasAlignment.LeftBottom);
    static readonly CanvasPen Frame = CanvasPen.Create(Color.FromArgb(80, 255, 255, 255)).WithLineJoin(CanvasLineJoin.Miter);

    static double Angle(PropertyValue value) => value.ToDouble(out var angle) && double.IsFinite(angle) ? angle : 0;

    // 现在画的角度：改过就画自己手里的（宿主不代为保管、也不读回），否则画工程里的值（多选不一致时取第一个对象的）。
    double CurrentAngle => mHeld ?? Angle(values[0]);
    bool Mixed => mHeld == null && IsMixed(values);

    // 改值只改自己手里的；第一次改就宣告编辑——提交前面板不刷新、实例不被换掉（不然手里的值会随实例一起丢掉）。
    void Change(double angle)
    {
        mHeld = angle;
        mUncommittedEdit ??= host.EditScope();
        host.Invalidate();
    }

    // 把手里的值交给宿主（一个撤销步骤），再结束宣告。没改过就什么都不做。提交后手里的值留着：宿主不因画布自己的提交
    // 作废实例，这一帧仍由本实例画，直到按新声明换实例——清掉就会闪回旧值。
    void Commit()
    {
        if (mUncommittedEdit == null)
            return;
        // 被拒（实例已作废、别处另一次编辑在途……）就退回最近一次写进去的值（没有就是声明给的值）——别把没写进去的值
        // 当成下一次编辑的起点。
        if (mHeld is { } angle)
        {
            if (host.CommitValue(PropertyValue.Create(angle)))
                mCommitted = angle;
            else
            {
                mHeld = mCommitted;
                host.Invalidate();
            }
        }
        mUncommittedEdit.Dispose();
        mUncommittedEdit = null;
    }

    double? mHeld;                    // 自己手里的值（改过才有）
    double? mCommitted;               // 本实例最近一次写进工程的值
    IDisposable? mUncommittedEdit;    // 改了还没提交期间的编辑宣告；非 null = 有未提交的改动

    public void Render(ICanvasDrawing d)
    {
        double w = host.Width, h = host.Height, size = h - 2 * Pad;

        // 立绘：保持宽高比，圆角裁剪；不在画布上时半透明。
        if (Portrait.Value is { } portrait)
        {
            double pw = size * portrait.Width / portrait.Height;
            var bounds = new Rect(Pad, Pad, pw, size);
            using (d.PushClip(bounds, 8))
            using (d.PushOpacity(mInside ? 1 : 0.5))
                d.DrawImage(portrait, bounds);
        }

        // 星形：绕自身中心旋转。
        double cx = w / 2, cy = h / 2;
        using (d.PushTransform(Matrix3x2.CreateRotation((float)(CurrentAngle * Math.PI / 180), new Vector2((float)cx, (float)cy))))
            d.DrawImage(Star.Value, new Rect(cx - size / 2, cy - size / 2, size, size));
        d.DrawText(Mixed ? "Mixed" : $"{CurrentAngle:0}°", new Rect(cx + size / 2 + 4, h - Pad, 0, 0), LabelBrush, LabelStyle);

        // 色带：按物理像素生成。
        double gw = Math.Min(120, w / 4), gx = w - Pad - gw;
        var band = new Rect(gx, Pad, gw, size);
        d.DrawImage(Gradient(gw, size), band);
        d.StrokeRectangle(band, Frame);

        // 露出的部分（VisibleBounds）：侧栏滚到画布只露出一截时，左上角标出露出的纵向范围。
        var visible = host.VisibleBounds;
        d.DrawText($"visible y {visible.Top:0}–{visible.Bottom:0} / {h:0}", new Rect(Pad, Math.Max(visible.Top, 0) + 2, 0, 0), LabelBrush, VisibleStyle);
    }

    static readonly CanvasTextStyle VisibleStyle = CanvasTextStyle.Create().WithFontSize(11).WithAlignment(CanvasAlignment.LeftTop);

    // 色带图片：逻辑尺寸 × 设备像素比 = 像素尺寸。变了就先 Dispose 旧的再新建（不可改写，换内容就换一张）。
    CanvasImage Gradient(double width, double height)
    {
        int pw = Math.Max(1, (int)Math.Ceiling(width * host.DevicePixelRatio));
        int ph = Math.Max(1, (int)Math.Ceiling(height * host.DevicePixelRatio));
        if (mGradient != null && mGradient.Width == pw && mGradient.Height == ph)
            return mGradient;
        mGradient?.Dispose();
        var rgba = new byte[pw * ph * 4];
        for (int y = 0; y < ph; y++)
        {
            for (int x = 0; x < pw; x++)
            {
                int i = (y * pw + x) * 4;
                rgba[i] = (byte)(255 * x / Math.Max(1, pw - 1));
                rgba[i + 1] = (byte)(255 * y / Math.Max(1, ph - 1));
                rgba[i + 2] = 200;
                rgba[i + 3] = (byte)(64 + 191 * x / Math.Max(1, pw - 1));   // 非预乘：左边更透明
            }
        }
        mGradient = CanvasImage.FromPixelData(pw, ph, rgba);
        return mGradient;
    }

    public void OnMouseEnter(CanvasMouseEvent e) { mInside = true; host.Invalidate(); }
    public void OnMouseLeave(CanvasMouseEvent e) { mInside = false; host.Invalidate(); }

    public void OnMouseDown(CanvasMouseButtonEvent e)
    {
        if (e.Button != CanvasMouseButton.Primary)
            return;   // 别的键不接：照常冒泡给外层（参数面板里中键平移时间轴……）
        e.Handled = true;   // 接住这次按下：拖动的移动与抬起才归本画布
        if (e.IsDoubleClick)
        {
            Change(0);
            Commit();
            return;
        }
        mDragFrom = e.Position.X;
        mDragAngle = CurrentAngle;
        mDragEdit = host.EditScope();   // 宣告编辑：拖动期间面板不刷新、实例不被换掉（还没改值也要宣告）
    }

    public void OnMouseMove(CanvasMouseEvent e)
    {
        if (mDragFrom is { } from)
            Change(Math.Round(mDragAngle + (e.Position.X - from) * 2));
    }

    public void OnMouseUp(CanvasMouseButtonEvent e)
    {
        if (mDragFrom == null)
            return;
        mDragFrom = null;
        Commit();   // 拖动过才有要提交的值；只点了一下则什么都不做
        mDragEdit?.Dispose();
        mDragEdit = null;
    }

    IDisposable? mDragEdit;

    // ← / → 旋转：每次按下（含按住时系统的重复）改手里的值，松开才提交——按住转一圈只成一个撤销步骤。
    // 只吞用到的两个键（置 Handled），其余键照常冒泡给快捷键（空格播放等）。按着键时拖动 / 拖动时按键都按同一份值接着改。
    public void OnKeyDown(CanvasKeyEvent e)
    {
        int direction = e.Key switch { CanvasKey.ArrowLeft => -1, CanvasKey.ArrowRight => 1, _ => 0 };
        if (direction == 0 || e.Modifiers != CanvasModifierKeys.None)
            return;
        e.Handled = true;
        Change(CurrentAngle + 5 * direction);
    }

    public void OnKeyUp(CanvasKeyEvent e)
    {
        if (e.Key is not (CanvasKey.ArrowLeft or CanvasKey.ArrowRight) || mDragFrom != null)
            return;
        e.Handled = true;
        Commit();
    }

    bool mInside;
    double? mDragFrom;
    double mDragAngle;
    CanvasImage? mGradient;
}
