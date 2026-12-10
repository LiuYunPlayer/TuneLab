using System;
using System.Collections.Generic;
using System.Runtime.Loader;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Threading;
using Avalonia.VisualTree;
using TuneLab.Foundation;
using TuneLab.GUI.Controllers;
using TuneLab.GUI.Input;
using TuneLab.SDK;
using TuneLab.Utils;
using Point = TuneLab.Foundation.Point;
using Rect = Avalonia.Rect;

namespace TuneLab.GUI.Components;

// 插件画布（CanvasConfig）的宿主侧：一块区域 + 插件控件实例的生命周期 + 提交 + 绘图 / 事件翻译。
//
// 生命周期：实例寿命 = 一次声明。值由插件在声明时取、让工厂捕获（宿主不读回给控件），所以工厂只对它那次声明时的值有效：
// · SetFactory（每次声明更新都会调）：换上新工厂、作废当前实例并重画，真正调工厂推迟到下一次需要它时（渲染 / 鼠标事件）——
//   收起的字段不建实例，同一轮里的多次作废也只建一次。这是建实例的唯一来源。
// · 本字段的值被外部改了：实例与工厂一并作废，但不重画——屏幕上留着最后画出的一帧，撑到面板按新声明送来新工厂（面板刷新
//   推迟到下一拍，所在窗口编辑中则推迟到编辑结束）。旧工厂捕获的是旧值，绝不拿它重建。
// 值：操作途中的值由插件自己持有，宿主不代为保管；CommitValue 一次写入工程并提交成一个撤销步。编辑状态由插件宣告
//（BeginEdit / EndEdit，宿主不猜）。插件宣告了编辑、或有弹出 / 弹窗开着 = 面板仍在使用：登记为所在窗口的"编辑中"（见 EditGate），
// 期间面板不按新声明刷新、本实例不会被换掉；同时登记为字段撤销根上的一次进行中的操作。
// 宿主从不替插件提交、也不替它结束编辑：实例作废时（外部改了本字段的值、面板被拆、画布离开界面）编辑状态一律作废。
// 外部改值的判定：本字段的值变了、且不是本画布自己提交的（提交时记下写后的值，通知来时与它比对）。
// 插件回调一律包在 try 里：抛出即记录（经 ErrorAttributed 标明来源插件）并让该实例失效，直到下次重建。
// 事件的 Handled：只在宿主有默认动作的事件上读（滚轮 = 滚动面板），其余事件忽略。事件按实例成对转发，见下方事件转发。
internal sealed class PluginCanvas : Component
{
    // 换绑数据字段：当前实例作废（工厂保留——与 SetFactory 的先后不限）。
    public void Bind(IDataProperty<PropertyValue> field)
    {
        Drop();
        s.DisposeAll();
        mField = field;
        mSeen = CurrentValue;   // 与 SetFactory 先后不限：两处都记下声明时的值
        field.Modified.AsEverytime().Subscribe(_ => OnFieldModified(), s);
    }

    public void Unbind()
    {
        Drop();
        s.DisposeAll();
        mField = null;
        mFactory = null;
    }

    // 换上新声明的工厂：当前实例作废并重画。记下声明时的值：此后值再变，这个工厂就过时了（见 OnFieldModified）。
    public void SetFactory(Func<ICanvasHost, ICanvasControl> factory)
        => SetFactory(factory, (view, field) => new Session(view, field), session => factory(session));

    // 时间轴画布（TimelineCanvasConfig）的工厂：实例拿到的宿主多一条时间轴与一条音高轴（ITimelineCanvasHost）。
    public void SetLaneFactory(Func<ITimelineCanvasHost, ICanvasControl> factory, ICanvasTimeAxis timeAxis, ICanvasPitchAxis pitchAxis)
        => SetFactory(factory, (view, field) => new LaneSession(view, field, timeAxis, pitchAxis), session => factory((LaneSession)session));

    // 时间轴 lane 画布（TimelineLaneCanvasConfig）的工厂：宿主同时间轴画布，另有带改动范围的提交（随值交给字段，字段须实现 IRangedValueProperty）。
    public void SetTimelineFactory(Func<ITimelineLaneCanvasHost, ICanvasControl> factory, ICanvasTimeAxis timeAxis, ICanvasPitchAxis pitchAxis)
        => SetFactory(factory, (view, field) => new TimelineSession(view, field, timeAxis, pitchAxis), session => factory((TimelineSession)session));

    // 作背景显示（参数面板里激活的是别的参数、本画布可见）：由所在视图设，变了就重画（契约见 ICanvasHost.IsBackground）。
    public bool IsBackground
    {
        get => mIsBackground;
        set
        {
            if (mIsBackground == value)
                return;
            mIsBackground = value;
            RequestRender();
        }
    }

    bool mIsBackground;

    void SetFactory(Delegate source, Func<PluginCanvas, IDataProperty<PropertyValue>, Session> createSession, Func<Session, ICanvasControl> factory)
    {
        mFactorySource = source;
        mCreateSession = createSession;
        mFactory = factory;
        mSeen = CurrentValue;
        Drop();
        RequestRender();
    }

    // 面板是否在用这个实例（插件宣告了编辑、有弹出或弹窗开着）：在用时别换工厂，否则编辑到一半实例被换掉。
    public bool IsInUse => mSession?.InUse ?? false;

    // —— 交给所在视图去画（参数面板）：画布要按层次夹在别的参数之间（背景参数在半透明黑底下、激活参数在上），
    // 所以不自己画，由所在视图在它自己的绘制里调 RenderInto；本控件只负责输入、焦点、弹出与编辑状态，自己只画一块透明底
    // （让整块可命中）。尺寸与露出部分也由所在视图给（SetHostedGeometry）——它按时间轴算出位置后就画，等不到下一次布局。
    // 请求重画（插件 Invalidate、提交……）经 RenderRequested 交给所在视图。
    public bool ExternallyRendered { get; init; }

    public event Action? RenderRequested;

    public void SetHostedGeometry(Avalonia.Size size, Rect visible)
    {
        mHostedSize = size;
        mHostedVisible = visible;
    }

    // 在所在视图的绘制里画一帧插件内容（调用方已把坐标原点移到画布左上角、裁好露出的部分）。
    public void RenderInto(DrawingContext context)
    {
        mRendering = true;
        mRenderedVisibleBounds = CurrentVisibleBounds();
        try
        {
            if (Ensure() is not { } session)
                return;
            var drawing = new Drawing(context, Scaling);
            session.Call(control => control.Render(drawing));
            drawing.Expire();
        }
        finally
        {
            mRendering = false;
        }
    }

    void RequestRender()
    {
        if (ExternallyRendered)
            RenderRequested?.Invoke();
        else
            InvalidateVisual();
    }

    Avalonia.Size mHostedSize;
    Rect mHostedVisible;

    PropertyValue CurrentValue => mField is IRawValueProperty raw ? raw.RawValue : mField?.Value ?? PropertyValue.Null;

    // 没有异常堆栈可归因时（如插件误用 API），按工厂所在程序集的加载上下文名标明来源插件——与 Log.ErrorAttributed
    // 按堆栈找到的是同一个名字（插件包目录名）。宿主自己的程序集返回空串。
    string PluginPrefix() => SourceName() is { } name ? "[" + name + "] " : "";

    // 来源插件名（插件包目录名，插件改不了）；宿主自己的程序集为 null。
    string? SourceName()
    {
        var context = mFactorySource == null ? null : AssemblyLoadContext.GetLoadContext(mFactorySource.Method.Module.Assembly);
        return context == null || context == AssemblyLoadContext.Default || string.IsNullOrEmpty(context.Name) ? null : context.Name;
    }

    // 宿主启动时注入（同 ButtonActions.Invoke）：按来源插件名（宿主为 "host"）与父窗口造一个弹窗服务。
    // 默认（测试 / 无宿主环境）给无窗口口径。
    public static Func<string, Window?, IDialogService> CreateDialogService { get; set; } = (_, _) => ButtonActions.NoWindowDialogs;

    // 弹出菜单的弹层：挂在画布自己的子树上（Popup 要在视觉树里才弹得出来），锚定画布、按画布坐标定位。用到时才建。
    DropDownMenu Menu()
    {
        if (mMenu == null)
        {
            mMenu = new DropDownMenu(this) { OutlineBrush = Style.LIGHT_WHITE.ToBrush() };   // 深底亮边：画布上画什么颜色都分得清
            AttachPopup(mMenu);
        }
        return mMenu;
    }

    // 弹层挂进 / 摘出画布的子树（Popup 要在视觉树里才弹得出来）。
    public void AttachPopup(Control popup)
    {
        VisualChildren.Add(popup);
        LogicalChildren.Add(popup);
    }

    public void DetachPopup(Control popup)
    {
        VisualChildren.Remove(popup);
        LogicalChildren.Remove(popup);
    }

    // 挂在画布子树里、按画布坐标摆放的控件（弹出的文本框）：每次布局都摆回给定的位置，画布挪了（面板滚动、钢琴窗滚动缩放）
    // 它跟着走；不是弹层，被外层面板裁剪，不会浮到窗口别处。同时至多一个。
    public void AttachInline(Control control, Rect rect)
    {
        AttachPopup(control);
        mInline = control;
        mInlineRect = rect;
        // 框可能伸出画布、盖到相邻的画布上（参数面板里相邻音符的块是同级控件、排在后面）：开着时把自己提到同级最上，
        // 伸出去那部分的点击才落在框上。
        ZIndex = 1;
        InvalidateMeasure();
    }

    public void DetachInline(Control control)
    {
        DetachPopup(control);
        if (mInline == control)
        {
            mInline = null;
            ZIndex = 0;
        }
    }

    protected override Avalonia.Size MeasureOverride(Avalonia.Size availableSize)
    {
        var size = base.MeasureOverride(availableSize);
        mInline?.Measure(mInlineRect.Size);
        return size;
    }

    protected override Avalonia.Size ArrangeOverride(Avalonia.Size finalSize)
    {
        var size = base.ArrangeOverride(finalSize);
        mInline?.Arrange(mInlineRect);
        return size;
    }

    Control? mInline;
    Rect mInlineRect;

    // —— 弹出菜单期间按准模态：所在窗口的滚轮不滚底下的内容（菜单自己在弹层里，滚轮照常）；画布被别的原因挪了位置
    //（播放跟随滚动、缩放、重新排版）就按取消收起——菜单不跟着走，也不会悬在别处。
    void BeginModalMenu(Action cancel)
    {
        EndModalMenu();
        mMenuCancel = cancel;
        mMenuOrigin = OriginInWindow();
        mMenuWindow = TopLevel.GetTopLevel(this);
        mMenuWindow?.AddHandler(PointerWheelChangedEvent, OnWheelWhileMenuOpen, RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    void EndModalMenu()
    {
        mMenuWindow?.RemoveHandler(PointerWheelChangedEvent, OnWheelWhileMenuOpen);
        mMenuWindow = null;
        mMenuCancel = null;
    }

    static void OnWheelWhileMenuOpen(object? sender, PointerWheelEventArgs e) => e.Handled = true;

    Avalonia.Point? OriginInWindow() => TopLevel.GetTopLevel(this) is { } top ? this.TranslatePoint(default, top) : null;

    void CancelMenuIfMoved()
    {
        if (mMenuCancel is { } cancel && OriginInWindow() != mMenuOrigin)
            cancel();
    }

    Action? mMenuCancel;
    Avalonia.Point? mMenuOrigin;
    TopLevel? mMenuWindow;

    DropDownMenu? mMenu;

    void OnFieldModified()
    {
        if (mOwnWrite > 0)
            return;
        // 通知面是整个数据对象（任一字段变都会来），只有本字段的值真的变了才算外部改值。
        if (CurrentValue.Equals(mSeen))
            return;
        Kill();
    }

    // 值变了：实例（连同编辑状态、弹出）与工厂一并作废，不再收事件、写回不生效。不请求重画——留着最后一帧，
    // 等新工厂（SetFactory）到了再建；这期间万一被迫重画（如尺寸变了），只画底色。
    void Kill()
    {
        mFactory = null;
        if (mSession == null)
            return;
        var session = mSession;
        mSession = null;
        session.Close();
    }

    // 作废当前实例（下次需要时重建）并请求重画。
    void Drop()
    {
        if (mSession == null)
            return;
        var session = mSession;
        mSession = null;
        session.Close();
        RequestRender();
    }

    Session? Ensure()
    {
        if (mSession != null)
            return mSession.IsFaulted ? null : mSession;
        if (mField == null || mFactory == null || mCreateSession == null)
            return null;

        var session = mCreateSession(this, mField);
        mSession = session;
        try
        {
            session.Control = mFactory(session) ?? throw new InvalidOperationException("CanvasConfig factory returned null.");
        }
        catch (Exception ex)
        {
            Log.ErrorAttributed("Canvas control factory threw", ex);
            session.Fault();
        }
        if (session.IsFaulted)
            return null;

        // 新实例建好时指针可能已停在画布上（换了实例 / 面板重建后画布出现在静止的指针下）：主动给它补 Enter，
        // 不等用户动鼠标（悬停高亮等）。不靠 Avalonia：控件没变时它不再发指针事件，新控件的命中检测要等后续画面更新、
        // 时有时无——按窗口最后的指针位置自己判（PointerTracker）。
        // 先当场补：在 Render 里建的实例，第一帧就带着悬停状态画出来（推迟的话第一帧是"指针不在"的样子，下一拍才亮——
        // 每次提交后换实例都会闪一下）。Render 时布局已定，判得出；判不出（如刚挂上、尺寸还是 0）再推迟一拍补。
        if (!TryEnter(session))
            Dispatcher.UIThread.Post(() => TryEnter(session));
        return session;
    }

    // 不收指针的画布（参数面板里作背景的画布：IsHitTestVisible = false）不补：PointerTracker 只按位置判，不看命中，
    // 否则在激活参数上拖动时背景画布每换一次实例（每步提交都会换）就被补一次进入 + 移动，悬停跟着鼠标走。
    // 返回 false 让调用方推迟一拍再试一次：刚建的画布在建好的那一帧可能还没被设成收指针（所在视图随后那一拍才按激活与否设）；
    // 一拍后仍不收就不再补，等它重新收指针时由真实的指针事件（或 Prepare）补上进入。
    bool TryEnter(Session session)
    {
        if (mSession != session || session.Inside)
            return true;
        if (!IsHitTestVisible)
            return false;
        if (!PointerTracker.TryGetOver(this, out var position, out var modifiers))
            return false;
        Enter(session, ToPoint(position), ToModifiers(modifiers.ToModifierKeys()));
        return true;
    }

    public override void Render(DrawingContext context)
    {
        if (ExternallyRendered)
        {
            context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));   // 只为整块可命中；内容由所在视图画
            return;
        }
        // 底 = 宿主输入框同款（Style.BACK、圆角 4，同数值框 / 路径框）：一眼看出这是一块可编辑的区域；
        // 也让画布整块可命中（插件没画东西的地方同样收得到鼠标）。插件画在它上面。
        using var clip = context.PushClip(new Rect(Bounds.Size));   // 画布不裁自己的边界（见构造函数），画面在这里裁
        context.FillRectangle(Style.BACK.ToBrush(), new Rect(Bounds.Size), 4);
        RenderInto(context);
    }

    bool mRendering;   // 正在画：这期间插件请求重画（如建实例时补发的 Enter 里）不必再排一帧
    Rect mRenderedVisibleBounds;   // 上一帧画的时候露出的部分：布局变了与它比，变了才重画

    // —— 事件转发：宿主保证每个实例收到的事件成对（契约见 ICanvasControl）——
    // · Enter / Leave 严格交替：换了实例时指针可能已在画布内，转发下一个事件前先给新实例补一次 Enter；
    // · Up 只转发给收到过对应 Down 的实例（换实例后不会收到孤立的抬起）；鼠标捕获意外丢失时补发 Up（IsClick = false）。

    // 弹出（菜单、文本框）挂在画布自己的子树上，里面的指针事件会沿树冒泡到这里——那不是落在画布上的操作，不转给插件
    //（否则在菜单里点一项，同一下又成了在画布上按下）。画布自己没有别的子控件，事件源不是自己就是来自弹出。
    // 隧道阶段先记下这一下的来源，随后（冒泡阶段）的转发据此放行或丢弃。
    public PluginCanvas()
    {
        // 不裁自己的边界：文本框挂在画布子树里、可以比画布大（窄的音符块上），裁剪交给外层面板（侧栏滚动区、参数面板都裁），
        // 同钢琴窗的歌词输入框。插件的画面由 Render 自己按画布范围裁。
        ClipToBounds = false;
        // 插件没接的按下 / 移动 / 滚轮归画布所在那一层的宿主手势（参数面板：中键平移、Ctrl 滚轮缩放……），见 Container。
        ForwardsUnhandledPointerToContainer = true;
        AddHandler(PointerPressedEvent, OnPointerFromAnywhere, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerMovedEvent, OnPointerFromAnywhere, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerReleasedEvent, OnPointerFromAnywhere, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerWheelChangedEvent, OnPointerFromAnywhere, RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    void OnPointerFromAnywhere(object? sender, PointerEventArgs e) => mPointerFromPopup = !ReferenceEquals(e.Source, this);

    bool mPointerFromPopup;

    // 这一下来自弹出（不是落在画布上的操作）。Container 按叠放顺序转来的事件（上面那层没认领，见 Container）Source 是上面那层，
    // 不经本画布的隧道阶段，不算弹出。
    bool FromPopup => mPointerFromPopup && !IsForwarded;

    // 鼠标事件先问插件，插件没置 Handled 就冒泡给外层（参数面板 / 侧栏），与滚轮、按键同一约定（契约见 ICanvasControl）：
    // · 按下：插件接了 = 这次拖动归插件（捕获留在画布，移动与抬起只给它）；没接 = 冒泡给外层，外层认领（中键平移、Shift 拉选区……）
    //   就拿走捕获，插件因捕获丢失收到补发的抬起（IsClick = false）；外层也没认领 = 归属先不定（见 Container）。
    // · 移动：没按着键时，插件接了就不冒泡，否则外层照常收到（悬停等）。按着键时：这次拖动已归插件 = 不冒泡；归属还没定 = 先问插件，
    //   它置 Handled 就认领了这次拖动，否则冒泡给外层（外层可以认领，插件随即收到补发的抬起）。
    // · 抬起：配对的那次按下还在插件这边（它认领了，或谁都没认领）→ 给插件、不冒泡。
    // 宿主先截的按下（插件先问的唯一例外）：返回 true 则这一下不给插件、直接交给外层。参数面板用它让"选区带内的右键"
    // 总弹出选区菜单——选区是宿主的状态、插件看不到，画布叠在带上时不能让插件把菜单吃掉。
    public Func<MouseDownEventArgs, bool>? HostTakesPress { get; set; }

    protected override void OnMouseDown(MouseDownEventArgs e)
    {
        if (FromPopup)
            return;
        if (HostTakesPress?.Invoke(e) == true)
            return;   // 不问插件、照常冒泡给外层
        var button = ToButton(e.MouseButtonType);
        var args = new CanvasMouseButtonEvent(ToPoint(e.Position), ToModifiers(e.KeyModifiers), button, e.IsDoubleClick, false);
        if (Prepare() is { } session)
        {
            mPressed |= Bit(button);
            session.Pressed |= Bit(button);
            mDownPoint = args.Position;
            session.Call(control => control.OnMouseDown(args));
            mClaimed = args.Handled;
            if (args.Handled)
                e.Handled = true;
            // 没接：按下冒泡给外层；外层认领则捕获丢失、补发抬起（ReleaseAll），没认领则按着的状态留着，等后续移动再定。
        }
    }

    protected override void OnMouseUp(MouseUpEventArgs e)
    {
        if (FromPopup)
            return;
        var button = ToButton(e.MouseButtonType);
        if ((mPressed & Bit(button)) == 0)   // 在别处按下、到画布上才松开的抬起不算（也不是插件的）
            return;
        // 这次拖动归插件：抬起不冒泡。归属一直没定：插件在抬起上置 Handled 才算拿走这次点击，否则冒泡给下面的层（见 Container）。
        bool claimed = mClaimed;
        bool handled = Release(button, ToPoint(e.Position), ToModifiers(e.KeyModifiers), e.IsClick);
        e.Handled = claimed || handled;
    }

    // 收过按下、没认领，这次拖动被下面的层认领走了（Container 转来的那一下）：补发抬起（在按下的位置，IsClick = false）。
    internal override void AbandonPress(MouseButtonType button)
    {
        base.AbandonPress(button);
        var canvasButton = ToButton(button);
        if ((mPressed & Bit(canvasButton)) != 0)
            Release(canvasButton, mDownPoint, ToModifiers(Modifiers), false);
    }

    protected override void OnMouseMove(MouseMoveEventArgs e)
    {
        if (!FromPopup)
            MoveTo(e);
    }

    void MoveTo(MouseMoveEventArgs e)
    {
        var args = new CanvasMouseEvent(ToPoint(e.Position), ToModifiers(e.KeyModifiers));
        Prepare()?.Call(control => control.OnMouseMove(args));
        // 按着键、归属还没定：插件这一下置了 Handled 就认领了这次拖动。
        if (mPressed != 0 && args.Handled)
            mClaimed = true;
        if (args.Handled || (mPressed != 0 && mClaimed))
            e.Handled = true;
    }

    protected override void OnMouseEnter(MouseEnterEventArgs e)
    {
        if (Ensure() is { Inside: false } session)
            Enter(session, ToPoint(e.Position), ToModifiers(e.KeyModifiers));
    }

    protected override void OnMouseLeave(MouseLeaveEventArgs e)
    {
        if (mSession is { Inside: true } session)   // 不为发一个 Leave 新建实例
            Leave(session, ToPoint(e.Position), ToModifiers(e.KeyModifiers));
    }

    // 插件置了 Handled 才消费这次滚轮；没置（含没实现 OnScroll、实例失效）则照常冒泡去滚面板。
    protected override void OnScroll(WheelEventArgs e)
    {
        if (FromPopup)
            return;
        var args = new CanvasWheelEvent(ToPoint(e.Position), ToModifiers(e.KeyModifiers), ToPoint(e.Delta));
        Prepare()?.Call(control => control.OnScroll(args));
        e.Handled = args.Handled;
    }

    // —— 键盘：画布有焦点时才来（Component 可聚焦，点一下即获得焦点）。同样按实例成对转发：
    // · 重复与否按实例算：本实例收到过这个键的按下 = 重复；换了实例后新实例收到的第一个按下记作刚按下（不是重复），
    //   于是按住方向键微调、每格都提交（每次提交都换实例）也能一直连下去；
    // · 抬起只转发给收到过对应按下的实例；失去焦点 / 离开界面时补发抬起（之后的抬起到不了这里）。
    // 多个物理键映到同一个 CanvasKey（左右 Shift、macOS 的 Cmd 与 Control）：第一个按下才算按下、最后一个抬起才算抬起。
    // 没收录的键不经画布、照常冒泡。
    // 归属同鼠标：一次按键（按下 → 系统重复 → 抬起）只归一个接收者。按下时插件置 Handled = 这个键归插件，之后的重复与抬起都不冒泡；
    // 没置 = 归外层（快捷键、面板），之后的重复与抬起照常冒泡——插件照样收到它们（成对），但它在上面置的 Handled 不算数，
    // 否则外层收到了按下却收不到抬起。归属按物理按键算、与实例无关：中途换了实例，新实例的第一个按下（IsRepeat = false）也不改归属。

    protected override void OnKeyDownEvent(KeyEventArgs e) => KeyDown(e);
    protected override void OnKeyPressedEvent(KeyEventArgs e) => KeyDown(e);   // Component 把同一键的后续按下（系统重复）分到这里

    void KeyDown(KeyEventArgs e)
    {
        if (ToKey(e.Key) is not { } key)
            return;
        bool fresh = !mKeys.ContainsValue(key);   // 这个键刚被按下（不是重复、也不是同一 CanvasKey 的另一个物理键）
        mKeys[e.Key] = key;
        if (Ensure() is not { } session)
            return;
        var args = new CanvasKeyEvent(key, ToModifiers(e.ModifierKeys()), isRepeat: !session.Keys.Add(key));
        session.Call(control => control.OnKeyDown(args));
        if (fresh && args.Handled)
            mOwnedKeys.Add(key);
        e.Handled = mOwnedKeys.Contains(key);
    }

    protected override void OnKeyUpEvent(KeyEventArgs e)
    {
        if (!mKeys.Remove(e.Key, out var key) || mKeys.ContainsValue(key))
            return;   // 在别处按下的键 / 同一 CanvasKey 还有别的物理键按着
        ReleaseKey(key, ToModifiers(e.ModifierKeys()));
        e.Handled = mOwnedKeys.Remove(key);   // 按下归谁，抬起就归谁
    }

    protected override void OnLostFocus(RoutedEventArgs e)
    {
        base.OnLostFocus(e);
        ReleaseKeys();
    }

    CanvasKeyEvent? ReleaseKey(CanvasKey key, CanvasModifierKeys modifiers)
    {
        if (mSession is not { } session || !session.Keys.Remove(key))
            return null;
        var args = new CanvasKeyEvent(key, modifiers, isRepeat: false);
        session.Call(control => control.OnKeyUp(args));
        return args;
    }

    void ReleaseKeys()
    {
        var keys = new HashSet<CanvasKey>(mKeys.Values);
        mKeys.Clear();
        mOwnedKeys.Clear();
        foreach (var key in keys)
            ReleaseKey(key, ToModifiers(Modifiers));
    }

    // 捕获丢失（按着鼠标时切走窗口等）：抬起再也不会来，补发。推迟一拍再判：正常松开时 Avalonia 也会释放捕获，
    // 让真正的抬起（带 IsClick）先到、清掉按键位，这里就什么都不做。
    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        Dispatcher.UIThread.Post(ReleaseAll);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        PointerTracker.Watch(this);   // 补发 Enter 要知道指针停在哪（见 Ensure）
        mTopLevel = Avalonia.Controls.TopLevel.GetTopLevel(this);
        if (mTopLevel != null)
            mTopLevel.ScalingChanged += OnScalingChanged;
        // 露出的部分随所在滚动面板变（VisibleBounds）：滚动只是祖先重新排布内容，画布自己的尺寸不变、不会重画，得自己听。
        // 听布局完成而不是某种滚动容器的事件：宿主的滚动容器不止一种（侧栏是自绘的 ScrollView，滚动即重新排布），
        // 排布一定先于露出范围变化完成，此时算出的才是新范围。
        LayoutUpdated += OnLayoutUpdated;
    }

    // 露出的部分变了才重画（契约：VisibleBounds 变化后宿主重新调用 Render）；没变（如滚动的是画布之外的内容）不打扰插件。
    void OnLayoutUpdated(object? sender, System.EventArgs e)
    {
        CancelMenuIfMoved();
        if (!ExternallyRendered && mSession != null && ComputeVisibleBounds() != mRenderedVisibleBounds)
            InvalidateVisual();
    }

    // 尺寸与露出部分：交给所在视图去画时用它给的（它按时间轴算出的位置立即就画，布局要到下一拍），否则按自己的布局与祖先裁剪。
    Avalonia.Size CurrentSize => ExternallyRendered ? mHostedSize : Bounds.Size;
    Rect CurrentVisibleBounds() => ExternallyRendered ? mHostedVisible : ComputeVisibleBounds();

    // 画布区域里此刻露在外面的部分（画布坐标）：自身区域与各祖先裁剪区的交集。完全看不见时宽高为 0。
    Rect ComputeVisibleBounds()
    {
        var whole = new Rect(Bounds.Size);
        if (this.GetTransformedBounds() is not { } transformed || !transformed.Transform.TryInvert(out var inverse))
            return default;
        var visible = transformed.Clip.TransformToAABB(inverse).Intersect(whole);
        return visible.Width > 0 && visible.Height > 0 ? visible : default;
    }

    // 设备像素比变了（窗口拖到另一块屏幕）：插件按它生成的位图、宿主栅格化的 SVG 都要按新比例重画。
    void OnScalingChanged(object? sender, System.EventArgs e)
    {
        mSession?.ApplyCursor();   // 自定义指针按新缩放重新栅格化
        RequestRender();
    }

    double Scaling => mTopLevel?.RenderScaling ?? 1;

    // 离开界面（面板被拆、页签切走、窗口关闭）：补齐成对事件，再连同编辑状态作废实例——看不见的画布不能一直宣告编辑、
    // 让所在窗口的面板停止刷新。
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (mTopLevel != null)
            mTopLevel.ScalingChanged -= OnScalingChanged;
        mTopLevel = null;
        LayoutUpdated -= OnLayoutUpdated;
        ReleaseAll();
        ReleaseKeys();
        if (mSession is { Inside: true } session)
            Leave(session, ToPoint(MousePosition), ToModifiers(Modifiers));
        Drop();
    }

    // 取当前实例并补齐 Enter（换了实例而指针仍在画布内时）。
    Session? Prepare()
    {
        var session = Ensure();
        if (session is { Inside: false } && IsPointerOver)
            Enter(session, ToPoint(MousePosition), ToModifiers(Modifiers));
        return session is { IsFaulted: false } ? session : null;
    }

    // Enter 之后紧跟一个同位置的 Move（真实进入与宿主补发的一样）：按位置算的状态（悬停等）插件只在 OnMouseMove 里算即可。
    // 真实进入时 Avalonia 随后还会再发一个同位置的移动，插件可能连收两个，位移为零、无害。
    static void Enter(Session session, Point position, CanvasModifierKeys modifiers)
    {
        session.Inside = true;
        session.Call(control => control.OnMouseEnter(new CanvasMouseEvent(position, modifiers)));
        session.Call(control => control.OnMouseMove(new CanvasMouseEvent(position, modifiers)));
    }

    static void Leave(Session session, Point position, CanvasModifierKeys modifiers)
    {
        session.Inside = false;
        session.Call(control => control.OnMouseLeave(new CanvasMouseEvent(position, modifiers)));
    }

    // 返回插件是否在这次抬起上置了 Handled。
    bool Release(CanvasMouseButton button, Point position, CanvasModifierKeys modifiers, bool isClick)
    {
        mPressed &= ~Bit(button);
        if (mPressed == 0)
            mClaimed = false;
        if (mSession is { } session && (session.Pressed & Bit(button)) != 0)
        {
            session.Pressed &= ~Bit(button);
            var args = new CanvasMouseButtonEvent(position, modifiers, button, false, isClick);
            session.Call(control => control.OnMouseUp(args));
            return args.Handled;
        }
        return false;
    }

    // 捕获丢失时补发抬起：插件没认领这次拖动（外层认领走了）就补在按下的位置——对它来说这次按下没有拖动过；
    // 认领了的（拖到一半捕获意外丢失）补在指针当前位置。
    void ReleaseAll()
    {
        var position = mClaimed ? ToPoint(MousePosition) : mDownPoint;
        foreach (var button in Enum.GetValues<CanvasMouseButton>())
        {
            if ((mPressed & Bit(button)) != 0)
                Release(button, position, ToModifiers(Modifiers), false);
        }
    }

    static int Bit(CanvasMouseButton button) => 1 << (int)button;

    static Point ToPoint(Avalonia.Point point) => new(point.X, point.Y);

    static CanvasModifierKeys ToModifiers(ModifierKeys keys)
    {
        var result = CanvasModifierKeys.None;
        if ((keys & ModifierKeys.Ctrl) != 0) result |= CanvasModifierKeys.Ctrl;
        if ((keys & ModifierKeys.Alt) != 0) result |= CanvasModifierKeys.Alt;
        if ((keys & ModifierKeys.Shift) != 0) result |= CanvasModifierKeys.Shift;
        return result;
    }

    static CanvasKey? ToKey(Key key) => key switch
    {
        >= Key.A and <= Key.Z => CanvasKey.A + (key - Key.A),
        >= Key.D0 and <= Key.D9 => CanvasKey.Digit0 + (key - Key.D0),
        >= Key.NumPad0 and <= Key.NumPad9 => CanvasKey.Digit0 + (key - Key.NumPad0),
        >= Key.F1 and <= Key.F12 => CanvasKey.F1 + (key - Key.F1),
        Key.Back => CanvasKey.Backspace,
        Key.Tab => CanvasKey.Tab,
        Key.Enter => CanvasKey.Enter,
        Key.Escape => CanvasKey.Escape,
        Key.Space => CanvasKey.Space,
        Key.PageUp => CanvasKey.PageUp,
        Key.PageDown => CanvasKey.PageDown,
        Key.End => CanvasKey.End,
        Key.Home => CanvasKey.Home,
        Key.Left => CanvasKey.ArrowLeft,
        Key.Up => CanvasKey.ArrowUp,
        Key.Right => CanvasKey.ArrowRight,
        Key.Down => CanvasKey.ArrowDown,
        Key.Delete => CanvasKey.Delete,
        Key.LeftShift or Key.RightShift => CanvasKey.Shift,
        Key.LeftCtrl or Key.RightCtrl => CanvasKey.Ctrl,
        Key.LeftAlt or Key.RightAlt => CanvasKey.Alt,
        Key.LWin or Key.RWin when OperatingSystem.IsMacOS() => CanvasKey.Ctrl,   // Cmd，同修饰键的归一
        _ => null,
    };

    static CanvasMouseButton ToButton(MouseButtonType type) => type switch
    {
        MouseButtonType.PrimaryButton => CanvasMouseButton.Primary,
        MouseButtonType.MiddleButton => CanvasMouseButton.Middle,
        MouseButtonType.SecondaryButton => CanvasMouseButton.Secondary,
        _ => CanvasMouseButton.Other,
    };

    // 标准形状：指针对象建一次复用。Default 为 null（继承外层）。
    static Avalonia.Input.Cursor? ToAvaloniaCursor(CanvasCursorKind kind) => kind switch
    {
        CanvasCursorKind.SizeVertical => SizeVerticalCursor,
        CanvasCursorKind.SizeHorizontal => SizeHorizontalCursor,
        CanvasCursorKind.Move => MoveCursor,
        CanvasCursorKind.Cross => CrossCursor,
        CanvasCursorKind.NotAllowed => NotAllowedCursor,
        CanvasCursorKind.IBeam => IBeamCursor,
        _ => null,
    };

    // 自定义：按逻辑尺寸 × 屏幕缩放栅格化，边长超过 MaxCursorPixels 时等比缩小（各平台指针尺寸有上限）；热点同比换算并钳进位图。
    // 图片已 Dispose 返回 null。
    static Avalonia.Input.Cursor? CreateCustomCursor(CanvasCursor cursor, double scaling)
    {
        if (cursor.Image is null)
            return null;
        CanvasImageFactory.Content content;
        try
        {
            if (cursor.Image.Content is not CanvasImageFactory.Content c)
                return null;
            content = c;
        }
        catch (ObjectDisposedException)
        {
            return null;
        }
        double scale = scaling * Math.Min(1, MaxCursorPixels / (Math.Max(cursor.Width, cursor.Height) * scaling));
        int width = Math.Clamp((int)Math.Round(cursor.Width * scale), 1, MaxCursorPixels);
        int height = Math.Clamp((int)Math.Round(cursor.Height * scale), 1, MaxCursorPixels);
        using var bitmap = content.CreateBitmap(new PixelSize(width, height));
        if (bitmap == null)
            return null;
        var hotspot = new PixelPoint(
            Math.Clamp((int)Math.Round(cursor.Hotspot.X * scale), 0, width - 1),
            Math.Clamp((int)Math.Round(cursor.Hotspot.Y * scale), 0, height - 1));
        return new Avalonia.Input.Cursor(bitmap, hotspot);
    }

    const int MaxCursorPixels = 128;

    static readonly Avalonia.Input.Cursor SizeVerticalCursor = new(StandardCursorType.SizeNorthSouth);
    static readonly Avalonia.Input.Cursor SizeHorizontalCursor = new(StandardCursorType.SizeWestEast);
    static readonly Avalonia.Input.Cursor MoveCursor = new(StandardCursorType.SizeAll);
    static readonly Avalonia.Input.Cursor CrossCursor = new(StandardCursorType.Cross);
    static readonly Avalonia.Input.Cursor NotAllowedCursor = new(StandardCursorType.No);
    static readonly Avalonia.Input.Cursor IBeamCursor = new(StandardCursorType.Ibeam);

    // 一个插件控件实例的宿主面（即交给它的 ICanvasHost）。Close 之后一切写回不生效。
    class Session(PluginCanvas view, IDataProperty<PropertyValue> field) : ICanvasHost
    {
        public ICanvasControl Control { get; set; } = null!;
        public bool IsFaulted { get; private set; }
        // 本实例收到的事件状态（成对转发用，见事件转发）：是否收到过 Enter 而未 Leave、哪些键收到过 Down 而未 Up。
        public bool Inside { get; set; }
        public int Pressed { get; set; }
        public HashSet<CanvasKey> Keys { get; } = [];   // 收到过按下而未抬起的键
        bool IsAlive => !mClosed && !IsFaulted;

        public double Width => view.CurrentSize.Width;
        public double Height => view.CurrentSize.Height;
        public double DevicePixelRatio => view.Scaling;
        public bool IsBackground => view.IsBackground;
        public TuneLab.Foundation.Rect VisibleBounds
        {
            get
            {
                var visible = view.CurrentVisibleBounds();
                return new(visible.X, visible.Y, visible.Width, visible.Height);
            }
        }
        public void Invalidate()
        {
            VerifyThread();
            if (IsAlive && !view.mRendering)
                view.RequestRender();
        }

        // 指针形状：设在画布控件自己身上——指针在画布上（或拖动中捕获在画布上）时 Avalonia 显示它，离开时自然换回外层的；
        // Default 即不设（null），继承外层（参数面板按着 Shift 的 I 形等）。实例作废时清回（见 Close / Fault）。
        // 自定义图片指针按（对象, 屏幕缩放）缓存在本实例上，实例作废时一并释放——实例随每次提交更换，缓存不会无限长。
        public CanvasCursor Cursor
        {
            get => mCursor;
            set
            {
                VerifyThread();
                ArgumentNullException.ThrowIfNull(value);
                if (!IsAlive || ReferenceEquals(value, mCursor))
                    return;
                mCursor = value;
                ApplyCursor();
            }
        }
        CanvasCursor mCursor = CanvasCursor.Default;

        // 屏幕缩放变了：自定义指针要按新缩放重新栅格化。
        public void ApplyCursor()
        {
            if (IsAlive)
                view.Cursor = mCursor.Kind == CanvasCursorKind.Image ? CustomCursor(mCursor) : ToAvaloniaCursor(mCursor.Kind);
        }

        Avalonia.Input.Cursor? CustomCursor(CanvasCursor cursor)
        {
            double scaling = view.Scaling;
            if (mCustomCursors.TryGetValue((cursor, scaling), out var cached))
                return cached;
            var created = CreateCustomCursor(cursor, scaling);
            if (created == null)
            {
                Log.Error(PluginPrefix + "Canvas cursor image was disposed (or could not be rasterized); showing the default cursor.");
                return null;
            }
            mCustomCursors[(cursor, scaling)] = created;
            return created;
        }

        void ResetCursor()
        {
            mCursor = CanvasCursor.Default;
            view.Cursor = null;
            foreach (var cursor in mCustomCursors.Values)
                cursor.Dispose();
            mCustomCursors.Clear();
        }

        readonly Dictionary<(CanvasCursor, double), Avalonia.Input.Cursor> mCustomCursors = [];

        // 见 PluginCanvas.IsInUse；与 UpdateLock 登记 EditGate 同一个判据。
        public bool InUse => IsAlive && (mEditCount > 0 || mPopup != null || mDialogCount > 0);

        // 编辑状态：插件声明（是否正在编辑只有插件知道，宿主不猜）。计数、可嵌套；与弹出、弹窗同时起作用，见 UpdateLock。
        public void BeginEdit()
        {
            VerifyThread();
            if (!IsAlive)
                return;
            mEditCount++;
            UpdateLock();
        }

        public void EndEdit()
        {
            VerifyThread();
            if (!IsAlive)
                return;   // 实例已作废：编辑状态随之清零，配对的 EndEdit 不算错
            if (mEditCount == 0)
            {
                Log.Error(view.PluginPrefix() + "Canvas EndEdit was called without a matching BeginEdit; ignored.");
                return;
            }
            mEditCount--;
            UpdateLock();
        }

        public bool CommitValue(PropertyValue value)
        {
            VerifyThread();
            if (!IsAlive)
                return false;
            // Multiple 不是值（多选读出时"各对象不一致"的标记）：存储层会拒它。CommitValue 常在 await 之后调（滚轮推迟提交），
            // 抛出去没有人接——不写，记一条归因到插件的错误。
            try
            {
                PropertySlot.EnsureStorable(value);
            }
            catch (ArgumentException)
            {
                Log.Error(view.PluginPrefix() + "Canvas CommitValue was given Multiple (the multi-selection's differing values) and nothing was written. Commit a real value; when nothing changed, just don't commit.");
                return false;
            }
            // 撤销根里已有别人的未提交命令：CommitValue 常在 await 之后调（滚轮推迟提交、弹出框返回之后），期间用户可能
            // 已在别处开始了另一次操作（拖音符、键入……）。此时提交会把那次操作的在途改动一起打进本画布的撤销步骤，
            // 那次操作随后的 DiscardTo 还会把本次写入撤掉——不写，记一条归因到插件的错误。
            if (field.HasUncommittedCommands())
            {
                Log.Error(view.PluginPrefix() + "Canvas CommitValue was called while another edit was in progress elsewhere; nothing was written.");
                return false;
            }
            view.mOwnWrite++;
            try
            {
                Write(field, value);   // 与工程里的现值相同则不产生改动，Commit 也就什么都不做
                field.Commit();
                view.mSeen = view.CurrentValue;
            }
            finally
            {
                view.mOwnWrite--;
            }
            view.RequestRender();
            return true;
        }

        // 提交时怎么写进字段：时间轴 lane 画布要把这次提交带的改动范围一起交出去（见 TimelineSession）。
        protected virtual void Write(IDataProperty<PropertyValue> field, PropertyValue value) => field.Set(value);
        protected string PluginPrefix => view.PluginPrefix();

        public void Call(Action<ICanvasControl> action)
        {
            if (!IsAlive)
                return;
            try
            {
                action(Control);
            }
            catch (Exception ex)
            {
                Log.ErrorAttributed("Canvas control threw", ex);
                Fault();
            }
        }

        public void Fault()
        {
            IsFaulted = true;
            ResetCursor();
            ClosePopup();
            UpdateLock();
            view.RequestRender();
        }

        public void Close()
        {
            ResetCursor();
            mClosed = true;
            ClosePopup();
            UpdateLock();
        }

        // —— 弹出：同一时刻至多一个（mPopup），关闭 = 结果为 null。结果经 RunContinuationsAsynchronously 交回插件：
        // 插件的续体总在弹出状态清掉之后才跑，那时再 CommitValue 不会撞上"弹出仍开着"。

        public Task<string?> PopupTextBox(string text, TuneLab.Foundation.Rect bounds, CanvasTextStyle? style = null, CanvasTextBoxOptions? options = null)
        {
            VerifyThread();
            ArgumentNullException.ThrowIfNull(text);
            style ??= DefaultTextStyle;
            if (!IsAlive)
                return Task.FromResult<string?>(null);
            // 换掉开着的弹出：关旧、登记新之间临时多持一个操作登记，免得文档在两者之间短暂解锁（多发一次 OperationEnded）。
            using var replacing = field.BeginOperation();
            ClosePopup();

            var result = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var token = new PopupToken();
            var popup = new CanvasTextPopup(view, text, bounds.X, bounds.Y, bounds.Width, bounds.Height, FontSizeOf(style), style.Alignment, options?.IsMultiline ?? false, value =>
            {
                if (mPopup == token)
                {
                    mPopup = null;
                    UpdateLock();
                }
                result.TrySetResult(value);
            });
            token.Close = popup.Cancel;
            mPopup = token;
            UpdateLock();
            popup.Open();
            return result.Task;
        }

        public Task<PropertyValue?> PopupMenu(TuneLab.Foundation.Rect anchor, IReadOnlyList<TuneLab.SDK.ComboBoxItem> items)
        {
            VerifyThread();
            ArgumentNullException.ThrowIfNull(items);
            if (!IsAlive)
                return Task.FromResult<PropertyValue?>(null);
            using var replacing = field.BeginOperation();   // 同 PopupTextBox：换掉开着的弹出时不短暂解锁
            ClosePopup();

            var result = new TaskCompletionSource<PropertyValue?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var menu = view.Menu();
            var token = new PopupToken();
            void Finish(PropertyValue? value)
            {
                if (result.Task.IsCompleted)
                    return;
                view.EndModalMenu();
                menu.ItemPicked -= OnPicked;
                menu.Closed -= OnClosed;
                if (mPopup == token)
                {
                    mPopup = null;
                    UpdateLock();
                }
                result.TrySetResult(value);
            }
            void OnPicked(DropDownItem item) => Finish(item.Tag is PropertyValue value ? value : (PropertyValue?)null);
            // 选中时菜单先关（Closed）再报选中（ItemPicked）：关闭的结果推迟一拍，让选中先到。
            void OnClosed() => Dispatcher.UIThread.Post(() => Finish(null));
            menu.ItemPicked += OnPicked;
            menu.Closed += OnClosed;
            token.Close = () =>
            {
                Finish(null);
                menu.Close();
            };
            mPopup = token;
            UpdateLock();
            menu.Open(ComboBoxController.BuildItems(items), 0, AnchorRect(anchor.X, anchor.Y, anchor.Width, anchor.Height));
            view.BeginModalMenu(token.Close);
            return result.Task;
        }

        // 菜单的锚点矩形：收进画布范围、宽高至少 1。Avalonia 定位时把锚点矩形与画布范围求交，零尺寸（"在这一点弹出"）
        // 或落在画布外的矩形交出来是空的，菜单就跑到画布左上角。
        Rect AnchorRect(double x, double y, double width, double height)
        {
            double maxX = Math.Max(0, view.Bounds.Width - 1), maxY = Math.Max(0, view.Bounds.Height - 1);
            double left = double.IsFinite(x) ? Math.Clamp(x, 0, maxX) : 0;
            double top = double.IsFinite(y) ? Math.Clamp(y, 0, maxY) : 0;
            double right = double.IsFinite(x) && double.IsFinite(width) ? Math.Clamp(x + width, left + 1, maxX + 1) : left + 1;
            double bottom = double.IsFinite(y) && double.IsFinite(height) ? Math.Clamp(y + height, top + 1, maxY + 1) : top + 1;
            return new Rect(left, top, right - left, bottom - top);
        }

        void ClosePopup() => mPopup?.Close();

        sealed class PopupToken
        {
            public Action Close = () => { };
        }

        // —— 弹窗服务：画布有效期内都能用；每次弹窗打开期间算"在用"（mDialogCount）。真正的弹窗由宿主注入的实现画。

        public IDialogService DialogService => mDialogService ??= new CanvasDialogService(this);

        async Task<T> RunDialog<T>(Func<IDialogService, Task<T>> call)
        {
            if (!IsAlive)
                throw new InvalidOperationException("ICanvasHost.DialogService is no longer valid: the canvas control instance was replaced or closed.");
            var dialogs = mDialogs ??= CreateDialogService(view.SourceName() ?? "host", TopLevel.GetTopLevel(view) as Window);
            mDialogCount++;
            UpdateLock();
            try
            {
                return await call(dialogs);
            }
            finally
            {
                mDialogCount--;
                UpdateLock();
            }
        }

        // IDialogService 任意线程可调：切到 UI 线程再进 RunDialog（计数与 EditGate 只在 UI 线程上动）。
        sealed class CanvasDialogService(Session session) : IDialogService
        {
            public Task ShowMessage(string title, string message) => Run(async d => { await d.ShowMessage(title, message); return true; });
            public Task<bool> Confirm(string title, string message) => Run(d => d.Confirm(title, message));
            public Task RunWithProgress(string title, Func<IProgressReporter, CancellationToken, Task> work)
                => Run(async d => { await d.RunWithProgress(title, work); return true; });
            public Task<PropertyObject?> PromptInputs(string title, ObjectConfig config) => Run(d => d.PromptInputs(title, config));
            public Task<PropertyObject?> PromptInputs(string title, Func<PropertyObject, ObjectConfig> config) => Run(d => d.PromptInputs(title, config));

            Task<T> Run<T>(Func<IDialogService, Task<T>> call)
                => Dispatcher.UIThread.CheckAccess() ? session.RunDialog(call) : Dispatcher.UIThread.InvokeAsync(() => session.RunDialog(call));
        }

        // 面板是否在用 = 插件声明了编辑（BeginEdit 未配平）、有弹出或弹窗开着，几者同时起作用、互不替代；
        // 实例作废后一律不算。在用即在所在窗口的 EditGate 上登记一次（所在窗口的属性面板推迟刷新、本实例不被换掉），
        // 不在用即撤销登记。同时在字段所在的撤销根上登记一次进行中的操作（见 IDataObject.BeginOperation）：画布的编辑
        // 全程（含弹出、弹窗）数据都在插件手里、不在文档里，别处的写入方只能靠这一登记知道用户正在改东西。
        void UpdateLock()
        {
            if (!IsAlive)
                mEditCount = 0;
            if (InUse)
            {
                mEditing ??= EditGate.Of(view)?.BeginEdit();
                mOperation ??= field.BeginOperation();
            }
            else
            {
                mEditing?.Dispose();
                mEditing = null;
                mOperation?.Dispose();
                mOperation = null;
            }
        }

        static void VerifyThread()
        {
            if (!Dispatcher.UIThread.CheckAccess())
                throw new InvalidOperationException("ICanvasHost can only be used on the UI thread.");
        }

        bool mClosed;
        int mEditCount;          // 插件 BeginEdit 未配平的次数
        PopupToken? mPopup;      // 开着的弹出（文本框 / 菜单），至多一个
        int mDialogCount;        // 开着的弹窗数（弹窗可嵌套：进度窗里再弹确认）
        IDialogService? mDialogService;   // 交给插件的那一个（包一层：有效期检查 + 在用计数）
        IDialogService? mDialogs;         // 宿主注入的真正实现，用到时才建
        IDisposable? mEditing;   // 面板在用期间在所在窗口 EditGate 上的登记（见 UpdateLock）
        IDisposable? mOperation; // 面板在用期间在字段撤销根上的操作登记（见 UpdateLock）
    }

    // 时间轴画布的宿主：多一条时间轴与一条音高轴（由所在视图给、跟着它的坐标轴走）。
    sealed class LaneSession(PluginCanvas view, IDataProperty<PropertyValue> field, ICanvasTimeAxis timeAxis, ICanvasPitchAxis pitchAxis)
        : Session(view, field), ITimelineCanvasHost
    {
        public ICanvasTimeAxis TimeAxis => timeAxis;
        public ICanvasPitchAxis PitchAxis => pitchAxis;
    }

    // 时间轴 lane 画布的宿主：同时间轴画布，另有带改动范围（局部 tick）的提交——范围只活在这一次提交里，随值交给字段（字段须实现
    // IRangedValueProperty）。不带范围的提交、空列表 = 整条（交 null）。范围原样交出，不合并（去重归插件）。
    sealed class TimelineSession(PluginCanvas view, IDataProperty<PropertyValue> field, ICanvasTimeAxis timeAxis, ICanvasPitchAxis pitchAxis)
        : Session(view, field), ITimelineLaneCanvasHost
    {
        public ICanvasTimeAxis TimeAxis => timeAxis;
        public ICanvasPitchAxis PitchAxis => pitchAxis;

        public bool CommitValue(PropertyValue value, IReadOnlyList<TuneLab.Foundation.Range> modifiedTickRanges)
        {
            ArgumentNullException.ThrowIfNull(modifiedTickRanges);
            var ranges = new List<(double Start, double End)>(modifiedTickRanges.Count);
            foreach (var range in modifiedTickRanges)
            {
                if (!double.IsFinite(range.Start) || !double.IsFinite(range.End))
                {
                    Log.Error(PluginPrefix + "Canvas CommitValue was given a modified range with a non-finite tick; that range was ignored.");
                    continue;
                }
                ranges.Add(range.Start <= range.End ? (range.Start, range.End) : (range.End, range.Start));
            }
            mCommitRanges = ranges.Count > 0 ? ranges : null;
            try
            {
                return CommitValue(value);
            }
            finally
            {
                mCommitRanges = null;
            }
        }

        protected override void Write(IDataProperty<PropertyValue> field, PropertyValue value)
        {
            if (field is IRangedValueProperty ranged)
                ranged.Set(value, mCommitRanges);
            else
                field.Set(value);
        }

        List<(double Start, double End)>? mCommitRanges;   // 只在一次带范围的提交期间有值
    }

    // 画布文字不传样式 / 不给字号时：字号与宿主界面上的字段文字同档（PropertyObjectController 的字段标签），宿主调整时一起改。
    const double DefaultFontSize = 12;
    static readonly CanvasTextStyle DefaultTextStyle = CanvasTextStyle.Create();
    static double FontSizeOf(CanvasTextStyle style) => style.FontSize ?? DefaultFontSize;

    // ICanvasDrawing 的 Avalonia 实现：只在一次 Render 期间有效（之后调用抛 InvalidOperationException）。
    // 绘制状态（Push*）记在本次 Render 自己的栈上：撤销某一层连同其内层一起撤销，Render 结束时（Expire）撤销剩下的——
    // 插件漏了 Dispose 也不会把状态带进宿主后续的绘制。
    sealed class Drawing(DrawingContext context, double scaling) : ICanvasDrawing
    {
        public void Expire()
        {
            PopTo(0);
            mExpired = true;
        }

        public void DrawImage(CanvasImage image, TuneLab.Foundation.Rect bounds)
        {
            Verify();
            ArgumentNullException.ThrowIfNull(image);
            if (bounds.Width > 0 && bounds.Height > 0 && image.Content is CanvasImageFactory.Content content)
                content.Draw(context, ToRect(bounds), scaling);
        }

        public IDisposable PushOpacity(double opacity)
        {
            Verify();
            // 一次 PushOpacity = 一个图层：括号内整组画完再按不透明度合成，组内重叠处不互相透出（SDK 的约定）。
            // Avalonia 的 PushOpacity 默认只把透明度乘到每一笔上，要 RequiresFullOpacityHandling 才开图层。
            // 两项一起入栈、共用一个撤销句柄（撤销到渲染选项之下，两项一起撤）。
            mStack.Add(context.PushRenderOptions(new RenderOptions { RequiresFullOpacityHandling = true }));
            int depth = mStack.Count;
            mStack.Add(context.PushOpacity(double.IsNaN(opacity) ? 1 : Math.Clamp(opacity, 0, 1)));
            return new Pushed(this, depth);
        }

        // 矩形（含圆角）走圆角矩形裁剪的快路径，其余按形状围出的区域裁剪。退化的形状裁成空：什么都不留（仍要入栈，Dispose 才配得上）。
        public IDisposable PushClip(CanvasGeometry geometry)
        {
            Verify();
            ArgumentNullException.ThrowIfNull(geometry);
            if (geometry.Kind == CanvasGeometry.ShapeKind.Rectangle)
                return Push(context.PushClip(new RoundedRect(ToRect(geometry.Rect), geometry.CornerRadius)));
            return Push(GeometryOf(geometry) is { } native ? context.PushGeometryClip(native) : context.PushClip(new Rect()));
        }

        public IDisposable PushTransform(System.Numerics.Matrix3x2 transform)
        {
            Verify();
            var m = transform;
            return Push(context.PushTransform(new Matrix(m.M11, m.M12, m.M21, m.M22, m.M31, m.M32)));
        }

        IDisposable Push(DrawingContext.PushedState state)
        {
            mStack.Add(state);
            return new Pushed(this, mStack.Count);
        }

        // 撤销到只剩 depth 层（后进先出）。
        void PopTo(int depth)
        {
            while (mStack.Count > depth)
            {
                mStack[^1].Dispose();
                mStack.RemoveAt(mStack.Count - 1);
            }
        }

        // 第 depth 层的撤销句柄：撤销它 = 撤销到它之下。早已撤销（被外层带走、Render 已结束）则什么都不做。
        sealed class Pushed(Drawing owner, int depth) : IDisposable
        {
            public void Dispose()
            {
                if (mDisposed)
                    return;
                mDisposed = true;
                if (!owner.mExpired && owner.mStack.Count >= depth)
                    owner.PopTo(depth - 1);
            }

            bool mDisposed;
        }

        readonly List<DrawingContext.PushedState> mStack = [];

        public void DrawLine(Point from, Point to, CanvasPen pen)
        {
            Verify();
            ArgumentNullException.ThrowIfNull(pen);
            context.DrawLine(PenOf(pen), from.ToAvalonia(), to.ToAvalonia());
        }

        public void DrawGeometry(CanvasGeometry geometry, CanvasBrush? fill, CanvasPen? stroke)
        {
            Verify();
            ArgumentNullException.ThrowIfNull(geometry);
            if (fill == null && stroke == null)
                return;
            var brush = fill != null ? BrushOf(fill) : null;
            var pen = stroke != null ? PenOf(stroke) : null;
            switch (geometry.Kind)
            {
                // 矩形与椭圆走 DrawingContext 的专用方法（快、且不必建几何）。
                case CanvasGeometry.ShapeKind.Rectangle:
                    var rect = geometry.Rect;
                    if (rect.Width >= 0 && rect.Height >= 0)
                        context.DrawRectangle(brush, pen, ToRect(rect), geometry.CornerRadius, geometry.CornerRadius);
                    break;
                case CanvasGeometry.ShapeKind.Ellipse:
                    if (geometry.RadiusX >= 0 && geometry.RadiusY >= 0)
                        context.DrawEllipse(brush, pen, geometry.Center.ToAvalonia(), geometry.RadiusX, geometry.RadiusY);
                    break;
                default:
                    if (GeometryOf(geometry) is { } native)
                        context.DrawGeometry(brush, pen, native);
                    break;
            }
        }

        public void DrawText(string text, TuneLab.Foundation.Rect bounds, CanvasBrush brush, CanvasTextStyle? style = null)
        {
            Verify();
            ArgumentNullException.ThrowIfNull(text);
            ArgumentNullException.ThrowIfNull(brush);
            style ??= DefaultTextStyle;
            // CanvasAlignment 的取值与宿主的九宫格编码一致（见其注释）；未知值按居中。同一个对齐既定矩形内的锚点、又定文字自身的
            // 对齐点，于是零尺寸矩形 = 以该点为锚。
            int align = Enum.IsDefined(style.Alignment) ? (int)style.Alignment : (int)CanvasAlignment.Center;
            context.DrawString(text, ToRect(bounds), BrushOf(brush), FontSizeOf(style), align, align, alignLines: true);
        }

        public TuneLab.Foundation.Size MeasureText(string text, CanvasTextStyle? style = null)
        {
            Verify();
            ArgumentNullException.ThrowIfNull(text);
            if (text.Length == 0)
                return new(0, 0);
            var formatted = new FormattedText(text, System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                TuneLab.Utils.Extensions.DrawStringTypeface, FontSizeOf(style ?? DefaultTextStyle), null);
            return new(formatted.Width, formatted.Height);
        }

        void Verify()
        {
            if (mExpired)
                throw new InvalidOperationException("ICanvasDrawing is only valid during ICanvasControl.Render.");
        }

        static Rect ToRect(TuneLab.Foundation.Rect rect) => new(rect.X, rect.Y, Math.Max(0, rect.Width), Math.Max(0, rect.Height));

        // 样式与形状对象不可变：转成的原生对象缓存在它们身上，插件存进静态字段反复用时每帧不必重建。
        static IBrush BrushOf(CanvasBrush brush)
            => (IBrush)(brush.Native ??= new ImmutableSolidColorBrush(ToAvalonia(brush.SolidColor)));

        static IPen PenOf(CanvasPen pen)
            => (IPen)(pen.Native ??= new ImmutablePen(new ImmutableSolidColorBrush(ToAvalonia(pen.Color)), pen.Width, null,
                pen.LineCap switch { CanvasLineCap.Flat => PenLineCap.Flat, CanvasLineCap.Square => PenLineCap.Square, _ => PenLineCap.Round },
                pen.LineJoin switch { CanvasLineJoin.Miter => PenLineJoin.Miter, CanvasLineJoin.Bevel => PenLineJoin.Bevel, _ => PenLineJoin.Round }));

        static Avalonia.Media.Color ToAvalonia(TuneLab.Foundation.Color color) => Avalonia.Media.Color.FromArgb(color.A, color.R, color.G, color.B);

        // 折线 / 多边形（与按形状裁剪的椭圆）转成的 Avalonia 几何；退化的（点不够、半径为负）为 null。
        static Geometry? GeometryOf(CanvasGeometry geometry)
        {
            if (geometry.Native is Geometry cached)
                return cached;
            Geometry? native = geometry.Kind switch
            {
                CanvasGeometry.ShapeKind.Polyline => geometry.Points.Count >= 2 ? Polygon(geometry.Points, closed: false) : null,
                CanvasGeometry.ShapeKind.Polygon => geometry.Points.Count >= 2 ? Polygon(geometry.Points, closed: true) : null,
                CanvasGeometry.ShapeKind.Ellipse => geometry.RadiusX >= 0 && geometry.RadiusY >= 0
                    ? new EllipseGeometry(new Rect(geometry.Center.X - geometry.RadiusX, geometry.Center.Y - geometry.RadiusY,
                        2 * geometry.RadiusX, 2 * geometry.RadiusY)) : null,
                _ => null,
            };
            geometry.Native = native;
            return native;
        }

        static StreamGeometry Polygon(IReadOnlyList<Point> points, bool closed)
        {
            var geometry = new StreamGeometry();
            using (var g = geometry.Open())
            {
                g.BeginFigure(points[0].ToAvalonia(), true);   // 可填充：不闭合的折线按首尾相连围出的区域填充 / 裁剪
                for (int i = 1; i < points.Count; i++)
                    g.LineTo(points[i].ToAvalonia());
                g.EndFigure(closed);
            }
            return geometry;
        }

        bool mExpired;
    }

    readonly DisposableManager s = new();
    IDataProperty<PropertyValue>? mField;
    Func<Session, ICanvasControl>? mFactory;
    Func<PluginCanvas, IDataProperty<PropertyValue>, Session>? mCreateSession;
    Delegate? mFactorySource;   // 插件给的那个工厂本身：按它所在的程序集标明来源插件（mFactory 是宿主包的一层）
    Session? mSession;
    PropertyValue mSeen;
    int mOwnWrite;
    int mPressed;              // 当前按着的键（按 CanvasMouseButton 取位），与实例无关
    bool mClaimed;             // 按着的这次拖动已归插件（按下时接住，或归属未定时某次移动接住）
    Point mDownPoint;          // 这次按下的位置（外层认领走时，补发的抬起落在这里）
    readonly Dictionary<Key, CanvasKey> mKeys = [];
    readonly HashSet<CanvasKey> mOwnedKeys = [];   // 按下时插件接住了的键（之后的重复与抬起不冒泡），与实例无关
    Avalonia.Controls.TopLevel? mTopLevel;   // 画布有焦点时按下、还没抬起的物理键，与实例无关
}
