using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Threading;
using SkiaSharp;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using TuneLab.Foundation;
using TuneLab.GUI.Input;
using TuneLab.Utils;

namespace TuneLab.GUI.Components;

internal class Component : Control
{
    public ModifierKeys Modifiers => mLastKeyModifiers;
    public Avalonia.Point MousePosition => mLastMousePosition;
    public bool IsHover => mHoverComponent == this;
    public bool IsPrimaryButtonPressed => mIsPrimaryButtonPressed;
    public bool IsMiddleButtonPressed => mIsMiddleButtonPressed;
    public bool IsSecondaryButtonPressed => mIsSecondaryButtonPressed;
    public bool IsPressed => mIsPrimaryButtonPressed || mIsMiddleButtonPressed || mIsSecondaryButtonPressed;
    public long DoubleClickInterval { get; set; } = 300;

    public Component()
    {
        Focusable = true;
        IsTabStop = false;
        ClipToBounds = true;
    }

    static Component()
    {
        mStopwatch.Start();
    }

    protected virtual void OnScroll(WheelEventArgs e) { }
    protected virtual void OnMouseDown(MouseDownEventArgs e) { }
    protected virtual void OnMouseMove(MouseMoveEventArgs e) { }
    protected virtual void OnMouseUp(MouseUpEventArgs e) { }
    protected virtual void OnMouseEnter(MouseEnterEventArgs e) { }
    protected virtual void OnMouseLeave(MouseLeaveEventArgs e) { }
    protected virtual void OnKeyDownEvent(KeyEventArgs e) { }
    protected virtual void OnKeyPressedEvent(KeyEventArgs e) { }
    protected virtual void OnKeyUpEvent(KeyEventArgs e) { }

    protected sealed override void OnKeyDown(KeyEventArgs e)
    {
        mLastKeyModifiers = e.ModifierKeys();
        if (e.IsHandledByTextBox())
            return;

        if (mFirstKeyDown)
            OnKeyDownEvent(e);
        else
            OnKeyPressedEvent(e);

        mFirstKeyDown = false;
    }

    protected sealed override void OnKeyUp(KeyEventArgs e)
    {
        mLastKeyModifiers = e.ModifierKeys();
        OnKeyUpEvent(e);
        mFirstKeyDown = true;
    }

    protected sealed override void OnPointerPressed(PointerPressedEventArgs e)
    {
        var p = e.GetCurrentPoint(this);
        var args = new MouseDownEventArgs()
        {
            KeyModifiers = e.KeyModifiers.ToModifierKeys(),
            Position = p.Position,
            MouseButtonType = p.Properties.PointerUpdateKind.ToMouseButtonType(),
        };
        CallMouseDown(args, e.GetPosition(null));
        ApplyDown(e, args);
    }

    // 按下的去向：认领了 = 不再冒泡；没认领 = 按下照常冒泡，鼠标捕获先留在本组件——外层认领时由它把捕获拿走（见 Container），
    // 本组件随即因捕获丢失收到补发的抬起；谁都没认领，后续的移动与抬起仍到本组件。
    void ApplyDown(PointerEventArgs e, MouseDownEventArgs args)
    {
        if (args.Handled)
            e.Handled = true;
    }

    // 没处理的指针事件（按下 / 移动 / 滚轮）交给所在的 Container 去处理（它的输入由内部的主组件收，与子元素是兄弟，
    // 不在冒泡路径上，得由 Container 转过去）。只给"下面还有一层宿主手势"的控件开（如插件画布），普通子控件不受影响。
    public bool ForwardsUnhandledPointerToContainer { get; protected set; }

    // 收过这次按下、没认领，而这次拖动被别的层认领走了（见 Container）：之后的移动与抬起不会来，撤掉按着的状态。
    // 插件画布还要给插件补发抬起（见 PluginCanvas）。
    internal virtual void AbandonPress(MouseButtonType button) => ForgetPress(button);

    // Container 转来的按下本组件没认领：之后的移动与抬起不会来（捕获留在子元素），撤掉按着的状态，免得一直挂着
    //（之后捕获丢失时会补发一个莫名的抬起）。
    internal void ForgetPress(MouseButtonType button)
    {
        switch (button)
        {
            case MouseButtonType.PrimaryButton:
                mIsPrimaryButtonPressed = false;
                break;
            case MouseButtonType.MiddleButton:
                mIsMiddleButtonPressed = false;
                break;
            case MouseButtonType.SecondaryButton:
                mIsSecondaryButtonPressed = false;
                break;
        }
    }

    // 正在处理 Container 转来的事件（事件的 Source 不是本组件）。
    protected bool IsForwarded { get; private set; }

    // Container 转来的、子元素没处理的指针事件：与自己收到一样处理（位置按本组件坐标算）。
    internal void ReceiveForwarded(PointerEventArgs e)
    {
        IsForwarded = true;
        try
        {
            Dispatch(e);
        }
        finally
        {
            IsForwarded = false;
        }
    }

    void Dispatch(PointerEventArgs e)
    {
        switch (e)
        {
            case PointerPressedEventArgs pressed:
                OnPointerPressed(pressed);
                break;
            case PointerReleasedEventArgs released:
                OnPointerReleased(released);
                break;
            case PointerWheelEventArgs wheel:
                OnPointerWheelChanged(wheel);
                break;
            default:
                if (e.RoutedEvent == PointerMovedEvent)
                    OnPointerMoved(e);
                break;
        }
    }

    protected sealed override void OnPointerMoved(PointerEventArgs e)
    {
        var p = e.GetCurrentPoint(this);
        switch (p.Properties.PointerUpdateKind)
        {
            case PointerUpdateKind.LeftButtonPressed:
            case PointerUpdateKind.MiddleButtonPressed:
            case PointerUpdateKind.RightButtonPressed:
                var down = new MouseDownEventArgs()
                {
                    KeyModifiers = e.KeyModifiers.ToModifierKeys(),
                    Position = p.Position,
                    MouseButtonType = p.Properties.PointerUpdateKind.ToMouseButtonType(),
                };
                CallMouseDown(down, e.GetPosition(null));
                ApplyDown(e, down);
                break;
            case PointerUpdateKind.LeftButtonReleased:
            case PointerUpdateKind.MiddleButtonReleased:
            case PointerUpdateKind.RightButtonReleased:
                var up = new MouseUpEventArgs()
                {
                    KeyModifiers = e.KeyModifiers.ToModifierKeys(),
                    Position = p.Position,
                    MouseButtonType = p.Properties.PointerUpdateKind.ToMouseButtonType(),
                };
                // 多键按着时先松开的键走这里（不经 OnPointerReleased）：同样吞掉已补发过的那次抬起（见 FinishPressedButtons）。
                if (mFinishedButtons.Remove(up.MouseButtonType))
                    break;
                CallMouseUp(up, e.GetPosition(null));
                if (up.Handled)
                    e.Handled = true;
                break;
            default:
                var args = new MouseMoveEventArgs()
                {
                    KeyModifiers = e.KeyModifiers.ToModifierKeys(),
                    Position = p.Position,
                };
                // 一些情况比如设置tooltip时会异常触发此事件，这里用与上次触发此事件时鼠标的绝对位置的比较来避免这种异常事件
                var globalPosition = e.GetPosition(null);
                if (globalPosition.FuzzyEquals(mLastMoveGlobalPosition))
                    break;

                CallMouseMove(args);
                mLastMoveGlobalPosition = globalPosition;
                if (args.Handled)
                    e.Handled = true;
                break;
        }
    }

    protected sealed override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        var p = e.GetCurrentPoint(this);
        var args = new MouseUpEventArgs()
        {
            KeyModifiers = e.KeyModifiers.ToModifierKeys(),
            Position = p.Position,
            MouseButtonType = p.Properties.PointerUpdateKind.ToMouseButtonType(),
        };
        if (mFinishedButtons.Remove(args.MouseButtonType))
            return;   // 这次按下已由 FinishPressedButtons 补发过抬起：真抬起不再送一次
        CallMouseUp(args, e.GetPosition(null));
        if (args.Handled)
            e.Handled = true;
    }

    protected sealed override void OnPointerEntered(PointerEventArgs e)
    {
        var p = e.GetCurrentPoint(this);
        CallMouseEnter(new()
        {
            KeyModifiers = e.KeyModifiers.ToModifierKeys(),
            Position = p.Position,
        });
    }

    protected sealed override void OnPointerExited(PointerEventArgs e)
    {
        var p = e.GetCurrentPoint(this);
        CallMouseLeave(new()
        {
            KeyModifiers = e.KeyModifiers.ToModifierKeys(),
            Position = p.Position,
        });
    }

    protected sealed override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        var p = e.GetCurrentPoint(this);
        var args = new WheelEventArgs()
        {
            KeyModifiers = e.KeyModifiers.ToModifierKeys(),
            Position = p.Position,
            Delta = e.Delta.ToAvaloniaPoint(),
        };
        OnScroll(args);
        if (args.Handled)
            e.Handled = true;
    }

    // 捕获丢失（按着鼠标时切走窗口、系统弹窗抢走鼠标……）：松开再也不会送到这里，补发抬起，让拖动照常收尾、提交——
    // 否则拖动状态一直挂着：值控件的撤销步骤合不上、所在窗口一直算"编辑中"（属性面板停止刷新，见 EditGate），
    // 要等用户回来在同一个控件上再点一下才解开。
    // 推迟一拍再判：正常松开时 Avalonia 也会在 PointerReleased 之后释放捕获——让真正的抬起先到、清掉按键状态，这里就什么都不做。
    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        Dispatcher.UIThread.Post(ReleasePressedButtons);
    }

    // 立刻为按着的键补发抬起（同捕获丢失），让进行中的拖动照常收尾。供拖动途中数据被换掉的场合（如编辑的 part 被换掉）
    // 在换掉之前把这次操作收在旧数据上。
    // 捕获还在：随后真正的抬起照样会来——记下替哪些键补发过，那次抬起直接吞掉（见 OnPointerReleased），否则它会被当成
    // 另一次抬起送进 OnMouseUp（如按旧的按下位置判成点击、清掉新的选区）。
    // 只增不清：之前补发过、真抬起还没到的键照样记着（连续两次补发时，第一次的那个键可能仍按着）。
    protected internal void FinishPressedButtons()
    {
        if (mIsPrimaryButtonPressed) mFinishedButtons.Add(MouseButtonType.PrimaryButton);
        if (mIsMiddleButtonPressed) mFinishedButtons.Add(MouseButtonType.MiddleButton);
        if (mIsSecondaryButtonPressed) mFinishedButtons.Add(MouseButtonType.SecondaryButton);
        ReleasePressedButtons();
    }

    readonly HashSet<MouseButtonType> mFinishedButtons = new();   // 已补发过抬起、等着吞掉真抬起的键

    void ReleasePressedButtons()
    {
        if (mIsPrimaryButtonPressed) CallMouseUp(SynthesizedUp(MouseButtonType.PrimaryButton), default, synthesized: true);
        if (mIsMiddleButtonPressed) CallMouseUp(SynthesizedUp(MouseButtonType.MiddleButton), default, synthesized: true);
        if (mIsSecondaryButtonPressed) CallMouseUp(SynthesizedUp(MouseButtonType.SecondaryButton), default, synthesized: true);
    }

    MouseUpEventArgs SynthesizedUp(MouseButtonType button) => new()
    {
        KeyModifiers = mLastKeyModifiers,
        Position = mLastMousePosition,
        MouseButtonType = button,
    };

    // 点击、双击的判定都按窗口坐标（globalPosition）比，不按本组件坐标：同一次按下可能先后交给几个组件（插件画布不要的按下转给外层，
    // 见 Container），按下、抬起、上一下点击各自落在哪个组件的坐标系里不一定，原点不同（时间轴画布摆在音符处）时局部坐标永远对不上。
    void CallMouseDown(MouseDownEventArgs e, Avalonia.Point globalPosition)
    {
        mLastMousePosition = e.Position;
        mDownGlobalPosition = globalPosition;
        e.IsDoubleClick = globalPosition.FuzzyEquals(mLastClickGlobalPosition) && mStopwatch.ElapsedMilliseconds - mLastClickTime <= DoubleClickInterval;

        switch (e.MouseButtonType)
        {
            case MouseButtonType.PrimaryButton:
                mFinishedButtons.Remove(MouseButtonType.PrimaryButton);   // 新的一次按下：上一次没等到的真抬起不再吞
                mIsPrimaryButtonPressed = true;
                break;
            case MouseButtonType.MiddleButton:
                mFinishedButtons.Remove(MouseButtonType.MiddleButton);
                mIsMiddleButtonPressed = true;
                break;
            case MouseButtonType.SecondaryButton:
                mFinishedButtons.Remove(MouseButtonType.SecondaryButton);
                mIsSecondaryButtonPressed = true;
                break;
        }

        OnMouseDown(e);
    }

    void CallMouseMove(MouseMoveEventArgs e)
    {
        mLastMousePosition = e.Position;
        OnMouseMove(e);
    }

    // synthesized：补发的抬起（见 OnPointerCaptureLost）——恒不算点击，也不参与双击计时，免得误触发点击动作。
    void CallMouseUp(MouseUpEventArgs e, Avalonia.Point globalPosition, bool synthesized = false)
    {
        if (synthesized)
        {
            e.IsClick = false;
        }
        else
        {
            mLastClickTime = mStopwatch.ElapsedMilliseconds;
            e.IsClick = globalPosition.FuzzyEquals(mDownGlobalPosition);
            if (e.IsClick) mLastClickGlobalPosition = globalPosition;
        }

        switch (e.MouseButtonType)
        {
            case MouseButtonType.PrimaryButton:
                mIsPrimaryButtonPressed = false;
                break;
            case MouseButtonType.MiddleButton:
                mIsMiddleButtonPressed = false;
                break;
            case MouseButtonType.SecondaryButton:
                mIsSecondaryButtonPressed = false;
                break;
        }

        OnMouseUp(e);
    }

    void CallMouseEnter(MouseEnterEventArgs e)
    {
        mHoverComponent = this;
        mLastMousePosition = e.Position;
        OnMouseEnter(e);
    }

    void CallMouseLeave(MouseLeaveEventArgs e)
    {
        mHoverComponent = null;
        mLastMousePosition = e.Position;
        OnMouseLeave(e);
    }

    static Component? mHoverComponent = null;
    bool mIsPrimaryButtonPressed = false;
    bool mIsMiddleButtonPressed = false;
    bool mIsSecondaryButtonPressed = false;
    static Stopwatch mStopwatch = new();
    static long mLastClickTime = 0;
    static Avalonia.Point mLastClickGlobalPosition = new(double.NaN, double.NaN);
    static bool mFirstKeyDown = true;
    static ModifierKeys mLastKeyModifiers = ModifierKeys.None;
    Avalonia.Point mLastMousePosition = new(-1, -1);
    static Avalonia.Point mDownGlobalPosition;
    static Avalonia.Point mLastMoveGlobalPosition = new(-1, -1);
}
