using System;
using System.Collections.Generic;
using Avalonia.Media;
using Avalonia.Input;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.VisualTree;
using AvaloniaEdit;
using ReactiveUI;
using TuneLab.Foundation;
using TuneLab.GUI.Input;
using Rect = Avalonia.Rect;
using RoundedRect = Avalonia.RoundedRect;
using TuneLab.GUI;
using System.Threading.Tasks;
using TuneLab.I18N;
using Avalonia.Platform.Storage;
using System.Linq;
using System.IO;
using System.Text;
using Color = Avalonia.Media.Color;

namespace TuneLab.Utils;

internal static class Extensions
{
    public static string ToValidFileName(this string name, char replacement = '_')
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (var c in name)
            sb.Append(invalid.Contains(c) ? replacement : c);
        return sb.ToString();
    }

    public static Rect Adjusted(this Rect rect, double left, double top, double right, double bottom)
    {
        return new Rect(rect.Left + left, rect.Top + top, rect.Width + right - left, rect.Height + bottom - top);
    }

    public static Color Opacity(this Color color, double opacity)
    {
        return new Color((byte)(color.A * opacity), color.R, color.G, color.B);
    }

    public static Rect Rect(this Layoutable layoutable)
    {
        return new Rect(0, 0, layoutable.Bounds.Width, layoutable.Bounds.Height);
    }

    public static RoundedRect ToRoundedRect(this Rect rect, Avalonia.CornerRadius radius)
    {
        return new RoundedRect(rect, radius);
    }

    public static Point ToPoint(this Avalonia.Point point)
    {
        return new Point(point.X, point.Y);
    }

    public static Point ToPoint(this Avalonia.Vector vector)
    {
        return new Point(vector.X, vector.Y);
    }

    public static Avalonia.Point ToAvaloniaPoint(this Avalonia.Vector vector)
    {
        return new Avalonia.Point(vector.X, vector.Y);
    }

    public static Avalonia.Point ToAvalonia(this Point point)
    {
        return new Avalonia.Point(point.X, point.Y);
    }

    public static Avalonia.Vector ToVector(this Point point)
    {
        return new Avalonia.Vector(point.X, point.Y);
    }

    public static Avalonia.Vector ToVector(this Avalonia.Point point)
    {
        return new Avalonia.Vector(point.X, point.Y);
    }

    public static bool FuzzyEquals(this Avalonia.Point point, Avalonia.Point other, double tolerance = 1)
    {
        return Math.Abs(point.X - other.X) < tolerance && Math.Abs(point.Y - other.Y) < tolerance;
    }

    public static MenuItem SetName(this MenuItem menuItem, string name)
    {
        menuItem.Header = name;
        return menuItem;
    }

    public static MenuItem SetTrName(this MenuItem menuItem, string name)
    {
        menuItem.Header = name.Tr(TC.Menu);
        // 由于其他组件未实现翻译热更新，菜单先禁掉热更新
        // TranslationManager.CurrentLanguage.Modified.Subscribe(() => menuItem.Header = name.Tr(TC.Menu));
        return menuItem;
    }

    public static MenuItem SetAction(this MenuItem menuItem, Action action)
    {
        menuItem.Command = ReactiveCommand.Create(action);
        return menuItem;
    }

    public static MenuItem SetShortcut(this MenuItem menuItem, Key key, ModifierKeys modifierKeys = GUI.Input.ModifierKeys.None)
    {
        var shortcut = new KeyGesture(key, modifierKeys.ToAvalonia());
        menuItem.InputGesture = shortcut;
        menuItem.HotKey = shortcut;
        return menuItem;
    }

    public static MenuItem SetInputGesture(this MenuItem menuItem, Key key, ModifierKeys modifierKeys = GUI.Input.ModifierKeys.None)
    {
        var keyGesture = new KeyGesture(key, modifierKeys.ToAvalonia());
        menuItem.InputGesture = keyGesture;
        return menuItem;
    }

    public static void Unfocus(this InputElement inputElement)
    {
        Avalonia.StyledElement? s = inputElement;
        while (true)
        {
            if (s == null)
                break;

            if (s.Parent is not InputElement i)
            {
                s = s.Parent;
                continue;
            }

            if (!i.Focusable)
            {
                s = s.Parent;
                continue;
            }

            i.Focus();
            return;
        }

        inputElement.IsEnabled = false;
        inputElement.IsEnabled = true;
    }

    public static bool IsHandledByTextBox(this KeyEventArgs e)
    {
        if (e.Source is TextBox textBox && textBox.IsEnabled && textBox.IsEffectivelyVisible && textBox.IsFocused)
            return true;
        // AvaloniaEdit 代码编辑器（Script 栏）：键事件源是其内部 TextArea/TextView，类型不是 TextBox——按视觉树归属判定，
        // 让全局快捷键（空格=播放等）在编辑器聚焦时统一让路。
        return e.Source is Avalonia.Visual v && v.FindAncestorOfType<TextEditor>(includeSelf: true) != null;
    }

    public static ModifierKeys ModifierKeys(this KeyEventArgs e)
    {
        return e.KeyModifiers.ToModifierKeys();
    }

    public static bool Match(this KeyEventArgs e, Key key, ModifierKeys modifiers = GUI.Input.ModifierKeys.None)
    {
        return e.Key == key && e.ModifierKeys() == modifiers;
    }

    public static bool HasModifiers(this KeyEventArgs e, ModifierKeys modifiers)
    {
        return (e.ModifierKeys() & modifiers) != 0;
    }

    public static SolidColorBrush ToBrush(this Color color)
    {
        return new SolidColorBrush(color);
    }

    public static void DrawString(this DrawingContext context, string text, Rect rect, IBrush brush, double fontSize, int alignment, int pivotAlignment, Avalonia.Point offset = new Avalonia.Point(), Typeface? typeface = null, bool alignLines = false)
    {
        var anchor = alignment.Offset(rect.Width, rect.Height);
        context.DrawString(text, new Avalonia.Point(rect.X - anchor.Item1 + offset.X, rect.Y - anchor.Item2 + offset.Y), brush, fontSize, pivotAlignment, typeface, alignLines);
    }

    // 裸 DrawString（未显式传 typeface）的默认字体。由宿主按用户所选界面字体实时注入（见主工程 AppFont）；
    // 未注入时 = 平台默认。裸 DrawString 遍布编排/钢琴/参数区，集中在此一处切换即全部随界面字体实时跟随，
    // 免去逐个调用点传 typeface。显式传了 typeface 的调用（数值/等宽/加粗）不受影响。
    public static Typeface DrawStringTypeface = Typeface.Default;

    // alignLines：多行文字的每一行也按 alignment 的横向分量对齐（如居中 = 每行各自居中）；否则块内每行靠左、只有整块按
    // alignment 锚定。单行文字两者无差别。
    public static void DrawString(this DrawingContext context, string text, Avalonia.Point point, IBrush brush, double fontSize, int alignment, Typeface? typeface = null, bool alignLines = false)
    {
        typeface ??= DrawStringTypeface;
        if (string.IsNullOrWhiteSpace(text))
            return;

        var formattedText = new FormattedText(text, System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight, typeface.Value, fontSize, brush);
        if (alignLines)
        {
            // FormattedText 的 TextAlignment 只在设了 MaxTextWidth 时生效（以它为每行对齐的参照宽度）。取块宽（最宽一行，
            // 不含行尾空白）作参照：最宽一行恰好放下、不会折行，整块的宽度与锚定也不变。
            formattedText.TextAlignment = (alignment % 4) switch { 1 => TextAlignment.Center, 2 => TextAlignment.Right, _ => TextAlignment.Left };
            formattedText.MaxTextWidth = formattedText.Width;
        }
        var (x, y) = alignment.Offset(formattedText.Width, formattedText.Height);
        context.DrawText(formattedText, point + new Avalonia.Point(x, y));
    }

    public static PathGeometry ToPath(this IEnumerable<Avalonia.Point> points, bool isClosed = false)
    {
        var path = new PathGeometry();

        using var it = points.GetEnumerator();
        if (!it.MoveNext())
            return path;

        using (var pathContext = path.Open())
        {
            pathContext.BeginFigure(it.Current, false);
            while (it.MoveNext())
            {
                pathContext.LineTo(it.Current);
            }
            pathContext.EndFigure(isClosed);
        }

        return path;
    }

    public static void DrawCurve(this DrawingContext context, IEnumerable<Avalonia.Point> points, Color color, double thickness = 1, bool isClosed = false, DashStyle? dashStyle = null)
    {
        context.DrawGeometry(null, new Pen(color.ToBrush(), thickness, dashStyle, PenLineCap.Round, PenLineJoin.Round), points.ToPath(isClosed));
    }

    // 填充曲线与基线（baselineY）围成的面积（顶边沿 topPoints 折线、底边为 baselineY 的封闭多边形）。
    // 用于合成参数回显轨的"积分面积"绘制（半透明填充，区别于可编辑轨的细线）。
    public static void FillCurveArea(this DrawingContext context, IReadOnlyList<Avalonia.Point> topPoints, double baselineY, IBrush brush)
    {
        if (topPoints.Count < 2)
            return;

        var geometry = new PathGeometry();
        using (var pathContext = geometry.Open())
        {
            pathContext.BeginFigure(topPoints[0], true);
            for (int i = 1; i < topPoints.Count; i++)
                pathContext.LineTo(topPoints[i]);
            pathContext.LineTo(new Avalonia.Point(topPoints[topPoints.Count - 1].X, baselineY));
            pathContext.LineTo(new Avalonia.Point(topPoints[0].X, baselineY));
            pathContext.EndFigure(true);
        }
        context.DrawGeometry(brush, null, geometry);
    }

    public static void DrawCurveLines(this DrawingContext context, IEnumerable<Avalonia.Point> points, Color color, double thickness = 1, bool isClosed = false)
    {
        using var it = points.GetEnumerator();
        if (!it.MoveNext())
            return;

        var pen = new Pen(color.ToBrush(), thickness, null, PenLineCap.Round, PenLineJoin.Round);
        List<List<Avalonia.Point>> pointLines = new();
        List<Avalonia.Point> pointLine = new();
        do
        {
            var point = it.Current;
            if (double.IsNaN(point.Y))
            {
                if (pointLine.IsEmpty())
                    continue;

                pointLines.Add(pointLine);
                pointLine = new();
                continue;
            }

            pointLine.Add(point);
        }
        while (it.MoveNext());

        if (!pointLine.IsEmpty())
            pointLines.Add(pointLine);

        foreach (var ps in pointLines)
        {
            context.DrawCurve(ps, color, thickness, isClosed);
        }
    }

    public static Window Window(this Avalonia.Visual visual)
    {
        return (Window)TopLevel.GetTopLevel(visual)!;
    }

    public static async Task ShowMessage(this Avalonia.Visual visual, string title, string message)
    {
        var dialog = new Dialog();
        dialog.SetTitle(title);
        dialog.SetMessage(message);
        dialog.AddButton("OK", Dialog.ButtonType.Primary);
        await dialog.ShowDialog(visual.Window());
    }

    // 打开/导入文件失败的统一提示（工程、崩溃恢复的自动备份、导入轨道的源文件共用）。
    // 底层错误原文可能来自第三方格式插件，是数据不是文案，故原样附上不翻译；
    // 路径单独占一行——用户来回开好几个文件时，只有它能说清失败的是哪一个。
    public static async Task ShowFileOpenError(this Avalonia.Visual visual, string path, string? error)
    {
        var message = "Failed to open the file:".Tr(TC.Dialog) + "\n\n" + path;
        if (!string.IsNullOrEmpty(error))
            message += "\n\n" + error;

        var title = "Error".Tr(TC.Dialog);

        // 文件关联双击 / 命令行参数打开走的是主窗口 Show **之前**那一段：此刻没有可依附的窗口，
        // ShowDialog 会抛（在 fire-and-forget 的 Task 里还会被静静吞掉，提示就又没了）。
        // 退化为无主非模态窗——Dialog 自身 Topmost，随后主窗口显示出来也压不住它。
        if (TopLevel.GetTopLevel(visual) is not Window owner || !owner.IsVisible)
        {
            var dialog = new Dialog();
            dialog.SetTitle(title);
            dialog.SetMessage(message);
            dialog.AddButton("OK", Dialog.ButtonType.Primary);
            dialog.Show();
            return;
        }

        await owner.ShowMessage(title, message);
    }

    // 确认对话框：主按钮（confirmText）返回 true，取消按钮返回 false。主按钮末加、Opened 时聚焦（回车即确认）。
    public static async Task<bool> ShowConfirm(this Avalonia.Visual visual, string title, string message, string confirmText, string cancelText)
    {
        var dialog = new Dialog();
        dialog.SetTitle(title);
        dialog.SetMessage(message);
        bool confirmed = false;
        dialog.AddButton(cancelText, Dialog.ButtonType.Normal);
        var confirm = dialog.AddButton(confirmText, Dialog.ButtonType.Primary);
        confirm.Clicked += () => confirmed = true;
        await dialog.ShowDialog(visual.Window());
        return confirmed;
    }

    public static async Task<IReadOnlyList<string>> OpenFiles(this Avalonia.Visual visual, FilePickerOpenOptions options)
    {
        options.AllowMultiple = true;
        return await visual.OpenFilesInternal(options);
    }

    public static async Task<IReadOnlyList<string>> OpenFolders(this Avalonia.Visual visual, FolderPickerOpenOptions options)
    {
        options.AllowMultiple = true;
        return await visual.OpenFoldersInternal(options);
    }

    public static async Task<string?> OpenFile(this Avalonia.Visual visual, FilePickerOpenOptions options)
    {
        options.AllowMultiple = false;
        var files = await OpenFilesInternal(visual, options);
        if (files.IsEmpty())
            return null;

        return files[0];
    }

    public static async Task<string?> OpenFolder(this Avalonia.Visual visual, FolderPickerOpenOptions options)
    {
        options.AllowMultiple = false;
        var files = await OpenFoldersInternal(visual, options);
        if (files.IsEmpty())
            return null;

        return files[0];
    }

    // 系统文件选择器的带登记版本：**调用处一律用这两个，别直接调 StorageProvider**——
    // 选择器挡着界面的那段时间要能被 `editor status` 看见（理由见 BlockingUi）。
    // 作用域正好是这一次 await：包在调用方法里的话，选择器早关了标记还挂着，那是过报。
    public static async Task<IReadOnlyList<IStorageFile>> OpenFilePickerTracked(this TopLevel top, FilePickerOpenOptions options)
    {
        using var blocking = BlockingUi.Track(PickerLabel(options.Title, "a file picker (open)"));
        return await top.StorageProvider.OpenFilePickerAsync(options);
    }

    public static async Task<IStorageFile?> SaveFilePickerTracked(this TopLevel top, FilePickerSaveOptions options)
    {
        using var blocking = BlockingUi.Track(PickerLabel(options.Title, "a file picker (save)"));
        return await top.StorageProvider.SaveFilePickerAsync(options);
    }
    // 挡着界面的那句说明：优先用选择器自己的标题（那是用户此刻屏幕上看到的字，且已本地化），
    // 没有标题时退回一句通用的——报"有个框"总好过报"什么都没有"。
    public static string PickerLabel(string? title, string fallback)
        => string.IsNullOrEmpty(title) ? fallback : title;

    static async Task<IReadOnlyList<string>> OpenFilesInternal(this Avalonia.Visual visual, FilePickerOpenOptions options)
    {
        var toplevel = TopLevel.GetTopLevel(visual);
        if (toplevel == null)
            return [];

        var files = await toplevel.OpenFilePickerTracked(options);
        List<string> result = [];
        foreach (var file in files)
        {
            var path = file.TryGetLocalPath();
            if (path == null)
                continue;

            result.Add(path);
        }
        return result;
    }

    static async Task<IReadOnlyList<string>> OpenFoldersInternal(this Avalonia.Visual visual, FolderPickerOpenOptions options)
    {
        var toplevel = TopLevel.GetTopLevel(visual);
        if (toplevel == null)
            return [];

        using var blocking = BlockingUi.Track(PickerLabel(options.Title, "a folder picker"));
        var files = await toplevel.StorageProvider.OpenFolderPickerAsync(options);
        List<string> result = [];
        foreach (var file in files)
        {
            var path = file.TryGetLocalPath();
            if (path == null)
                continue;

            result.Add(path);
        }
        return result;
    }

    public static void SetupToolTip(this Control control, string text, PlacementMode placementMode = PlacementMode.Top, double verticalOffset = 0, double horizontalOffset = 0, int showDelay = 0)
    {
        ToolTip.SetPlacement(control, placementMode);
        ToolTip.SetVerticalOffset(control, verticalOffset);
        ToolTip.SetHorizontalOffset(control, horizontalOffset);
        ToolTip.SetShowDelay(control, showDelay);
        ToolTip.SetTip(control, text);
    }

    static ContextMenu? mCurrentContextMenu = null;
    public static void OpenContextMenu(this Control control, ContextMenu menu)
    {
        if (mCurrentContextMenu != null)
            mCurrentContextMenu.Close();

        if (menu.ItemCount == 0)
            return;

        mCurrentContextMenu = menu;
        menu.Closed += (_, _) => mCurrentContextMenu = null;
        menu.Open(control);
    }

    // 菜单项捕获了工程里的对象（要操作的音符、位置、序号……）时用这个重载：菜单开着期间登记一次进行中的操作（见 HoldOperationWhileOpen）。
    public static void OpenContextMenu(this Control control, ContextMenu menu, TuneLab.Foundation.IDataObject? operating)
    {
        if (menu.ItemCount == 0)
            return;   // 不会打开
        if (menu.IsOpen)
            menu.Close();   // 重开同一个实例：先关掉、结束上一次的登记，免得它的 Closed 连同这次的登记一起结束
        // 先登记再打开：打开时会先关掉开着的那个菜单，先登记才不会在两者之间短暂解锁。
        if (operating?.BeginOperation() is { } operation)
            EndOperationOnActivateOrClose(menu, operation);
        control.OpenContextMenu(menu);
    }

    // 菜单开着期间在 operating() 所在的撤销根上登记一次进行中的操作（见 IDataObject.BeginOperation）：菜单项捕获了工程里的对象，
    // 别处的写入方（agent、脚本、命令面）据此让路，不在菜单开着时把这些对象改掉。属性挂载的菜单（Control.ContextMenu）也用它。
    // 菜单项被激活（左键抬起、回车）时就结束登记，不等菜单关闭：菜单项执行时菜单还开着，登记还在就会挡住用户自己从菜单里
    // 发起的写入（如脚本工具）。隧道阶段先于菜单自己的点击处理；子菜单弹层里的事件也沿父链经过本菜单。
    // 在子菜单的标题上抬起也会提前结束——只是让路的时间短了一点，不影响正确性。
    public static void HoldOperationWhileOpen(this ContextMenu menu, Func<TuneLab.Foundation.IDataObject?> operating)
    {
        menu.Opened += (_, _) =>
        {
            if (operating()?.BeginOperation() is { } operation)
                EndOperationOnActivateOrClose(menu, operation);
        };
    }

    // 这一次打开的登记在菜单项被激活或菜单关闭时结束（先到者为准；句柄幂等）。只对这一次有效：结束后即解除订阅。
    static void EndOperationOnActivateOrClose(ContextMenu menu, IDisposable operation)
    {
        EventHandler<Avalonia.Interactivity.RoutedEventArgs>? closed = null;
        EventHandler<PointerReleasedEventArgs>? released = null;
        EventHandler<KeyEventArgs>? keyDown = null;
        void End()
        {
            operation.Dispose();
            menu.Closed -= closed;
            menu.RemoveHandler(InputElement.PointerReleasedEvent, released!);
            menu.RemoveHandler(InputElement.KeyDownEvent, keyDown!);
        }
        closed = (_, _) => End();
        // 只有落在一个没有子菜单的菜单项上才算激活了命令：带子菜单的项只是展开子菜单，分隔线、菜单边框上的点击什么都不执行。
        static bool ActivatesCommand(object? source)
            => (source as Avalonia.Visual)?.FindAncestorOfType<MenuItem>(includeSelf: true) is { ItemCount: 0 };
        released = (_, e) =>
        {
            if (e.InitialPressMouseButton == MouseButton.Left && ActivatesCommand(e.Source))
                End();
        };
        keyDown = (_, e) =>
        {
            if (e.Key == Key.Enter && ActivatesCommand(e.Source))   // 菜单里只有 Enter 执行菜单项，Space 不执行
                End();
        };
        menu.Closed += closed;
        menu.AddHandler(InputElement.PointerReleasedEvent, released, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        menu.AddHandler(InputElement.KeyDownEvent, keyDown, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    public static Color Lerp(this Color c1, Color c2, double ratio)
    {
        return new Color(
            (byte)MathUtility.Lerp(c1.A, c2.A, ratio),
            (byte)MathUtility.Lerp(c1.R, c2.R, ratio),
            (byte)MathUtility.Lerp(c1.G, c2.G, ratio),
            (byte)MathUtility.Lerp(c1.B, c2.B, ratio)
        );
    }

    public static Color Brighter(this Color color, double ratio = 0.25)
    {
        var hsv = color.ToHsv();
        hsv = new HsvColor(hsv.A, hsv.H, hsv.S, hsv.V * (1 + ratio)); 
        return hsv.ToRgb();
    }

    public static Color Lighter(this Color color, double ratio = 0.25)
    {
        var d = (int)(255 * ratio);
        return new Color(color.A,
            (byte)(color.R + d).Limit(0, 255),
            (byte)(color.G + d).Limit(0, 255),
            (byte)(color.B + d).Limit(0, 255));
    }

    public static Color Whiter(this Color color, double ratio = 0.25)
    {
        return color.Lerp(new Color(color.A, 255, 255, 255), ratio);
    }

    public static Color Blacker(this Color color, double ratio = 0.2)
    {
        return color.Lerp(new Color(color.A, 0, 0, 0), ratio);
    }

    public static void AddDock(this DockPanel panel, Control control, Dock dock)
    {
        panel.Children.Add(control);
        DockPanel.SetDock(control, dock);
    }

    public static void AddDock(this DockPanel panel, Control control)
    {
        panel.Children.Add(control);
    }
}
