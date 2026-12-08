using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using TuneLab.Animation;
using TuneLab.Foundation;
using TuneLab.GUI.Input;
using TuneLab.Data;
using TuneLab.I18N;
using TuneLab.Utils;
using TuneLab.SDK;
using TuneLab.Configs;
using Rect = Avalonia.Rect;

namespace TuneLab.UI;

internal partial class AutomationRenderer
{
    protected override void OnScroll(WheelEventArgs e)
    {
        // 触控板双指横滑 / 倾斜滚轮：横向分量占优即判为横滑手势，直接平移时间轴并吃掉整个事件——
        // 不把残余纵向分量喂给下面的逻辑，否则斜着滑会顺带缩放。倍率与 shift+滚轮的横移一致。
        if (Math.Abs(e.Delta.X) > Math.Abs(e.Delta.Y))
        {
            TickAxis.AnimateMove(240 * e.Delta.X);
            return;
        }

        switch (e.KeyModifiers)
        {
            case ModifierKeys.Shift:
                TickAxis.AnimateMove(240 * e.Delta.Y);
                break;
            case ModifierKeys.Ctrl:
                TickAxis.AnimateScale(TickAxis.Coor2Pos(e.Position.X), e.Delta.Y);
                break;
            default:
                break;
        }
    }

    protected override void OnMouseDown(MouseDownEventArgs e)
    {
        switch (mState)
        {
            case State.None:
                bool ctrl = (e.KeyModifiers & ModifierKeys.Ctrl) != 0;
                bool alt = (e.KeyModifiers & ModifierKeys.Alt) != 0;
                bool shift = (e.KeyModifiers & ModifierKeys.Shift) != 0;
                var item = ItemAt(e.Position);

                // 认领（e.Handled）：插件画布没接住、转过来的按下，这里认领了就归这里（之后的移动与抬起），没认领则先不定、
                // 后续移动仍先问画布（见 Container）。下面三种手势认领；激活的是画布时只有这三种。

                // Shift+主键拖 = 画范围选区（与音符区共用同一条 tick 带，零工具切换）。先于工具/锚点/绘制逻辑拦截。
                // 未拖(点击)的清空交给 OnMouseUp 的点击阈值统一判定（mPrimaryDownPos 记于此）。
                if (e.MouseButtonType == MouseButtonType.PrimaryButton)
                {
                    mPrimaryDownPos = e.Position;
                    if (shift)
                    {
                        if (Part != null)
                        {
                            mRegionSelectionOperation.Down(e.Position.X, alt);
                            e.Handled = true;
                        }
                        break;
                    }
                }

                // 右键 → 弹范围选区菜单：有激活选区 或 按住 Shift（同音符区；Shift 让"复制后清了区仍可粘贴"）。优先于工具右键。
                if (e.MouseButtonType == MouseButtonType.SecondaryButton && (mDependency.PianoScrollView.HasRegionSelection || shift))
                {
                    mDependency.PianoScrollView.OpenRegionMenu(e.Position.X);
                    e.Handled = true;
                    break;
                }

                // 激活的是画布：编辑归插件，宿主的工具在这里没有对象（锚点、颤音幅度、画线都针对曲线）。不跳过的话，
                // 锚点工具会清掉音高锚点的选中、颤音工具会选中颤音块，时间轴 lane 画布与自动化轨同 id 时画线还会画到那条轨上。
                if (Part != null && mDependency.ActiveAutomation is { } activeKey && Part.IsCanvasParameter(activeKey))
                    break;

                if (mDependency.PianoTool.Value == PianoTool.Anchor)
                {
                    Part?.Pitch.DeselectAllAnchors();
                    mDependency.PianoScrollView.InvalidateVisual();
                    if (ActiveIsPiecewise())
                    {
                        OnPiecewiseAnchorMouseDown(e, ctrl, item);
                        break;
                    }
                    switch (e.MouseButtonType)
                    {
                        case MouseButtonType.PrimaryButton:
                            if (item is AutomationAnchorItem anchorItem)
                            {
                                mAnchorMoveOperation.Down(e.Position, ctrl, anchorItem.Automation, anchorItem.AnchorPoint, anchorItem.Scale);
                            }
                            else if (e.IsDoubleClick)
                            {
                                if (!TryGetActiveAutomation(out var automation, out var config, true))
                                    break;

                                var anchor = new AnchorPoint(TickAxis.X2Tick(e.Position.X) - automation.Part.Pos.Value, YToValue(e.Position.Y, config.Scale)) { IsSelected = true };
                                automation.InsertPoint(anchor);
                                var insertedAnchor = automation.Points.FirstOrDefault(point => point.Pos == anchor.Pos);
                                if (insertedAnchor == null)
                                    break;

                                automation.Points.DeselectAllItems();
                                insertedAnchor.Select();
                                mAnchorMoveOperation.Down(e.Position, ctrl, automation, insertedAnchor, config.Scale, true);
                            }
                            else
                            {
                                mAnchorSelectOperation.Down(e.Position, ctrl);
                            }
                            break;
                        case MouseButtonType.SecondaryButton:
                            // 右键先取消该轨全部选中（空白处右键即"取消选中"，对齐 pitch 锚点工具），再按命中删点。
                            // 两者都要重绘 + 刷锚点值输入框——输入框显示的是"选中锚点的值"，选中态变了必须跟着刷。
                            if (TryGetActiveAutomation(out var deselectTarget, out _, false))
                                deselectTarget.Points.DeselectAllItems();
                            if (item is AutomationAnchorItem deleteAnchorItem)
                                deleteAnchorItem.Automation.DeletePoints([deleteAnchorItem.AnchorPoint]);
                            InvalidateVisual();
                            RefreshAnchorValueInput();
                            mAnchorDeleteOperation.Down(e.Position.X);
                            break;
                        default:
                            break;
                    }
                    break;
                }

                // 固定笔刷（Locking Brush）在参数区 = 把模型回显刷进活动轨，与它在音符区把合成音高刷进 Pitch
                // 完全对称（同一份实现 SynthesisLock，见 PianoScrollView 的 PitchLockOperation）。
                // 仅对有配对回显的轨有意义；无配对回显时不落任何动作（不退化成普通绘制笔——那会让"固定"名不副实）。
                if (mDependency.PianoTool.Value == PianoTool.Lock)
                {
                    switch (e.MouseButtonType)
                    {
                        case MouseButtonType.PrimaryButton:
                            mSynthesizedParameterLockOperation.Down(e.Position.X);
                            break;
                        case MouseButtonType.SecondaryButton:
                            // 右键擦除：与音符区固定笔的右键（PitchClear）对称。
                            if (ActiveIsPiecewise())
                                mPiecewiseClearOperation.Down(e.Position.X);
                            else if (!ActiveIsNoteLane() && !ActiveIsPhonemeLane())
                                mClearOperation.Down(e.Position.X);
                            break;
                        default:
                            break;
                    }
                    break;
                }

                if (item is VibratoItem vibratoItem)
                {
                    switch (e.MouseButtonType)
                    {
                        case MouseButtonType.PrimaryButton:
                            if (e.IsDoubleClick)
                            {
                                if (Part == null)
                                    break;

                                var automationKey = mDependency.ActiveAutomation;
                                // 双击解除关联：voice / effect、连续 / 分段皆可（与关联手势同口径；lane 无关联概念）。
                                if (automationKey == null || !Part.TryGetAutomationConfig(automationKey.Value, out _))
                                    break;

                                foreach (var vibrato in Part.Vibratos.AllSelectedItems())
                                {
                                    vibrato.RemoveAssociation(automationKey.Value);
                                }
                                Part.Commit();
                            }
                            else
                            {
                                mVibratoAmplitudeOperation.Down(e.Position.Y, vibratoItem.Vibrato);
                            }
                            break;
                        default:
                            break;
                    }
                }
                else
                {
                    switch (e.MouseButtonType)
                    {
                        case MouseButtonType.PrimaryButton:
                            // Ctrl = 定值绘制：锁住按下时的 y 画水平线（保持参数值不变的重要画法）。
                            if (ActiveIsNoteLane())
                                mNoteLaneDrawOperation.Down(e.Position, ctrl);
                            else if (ActiveIsPhonemeLane())
                                mPhonemeLaneDrawOperation.Down(e.Position, ctrl);
                            else if (ActiveIsPiecewise())
                                mPiecewiseDrawOperation.Down(e.Position, ctrl);
                            else
                                mDrawOperation.Down(e.Position, ctrl);
                            break;
                        case MouseButtonType.SecondaryButton:
                            if (ActiveIsNoteLane())
                                mNoteLaneClearOperation.Down(e.Position.X);
                            else if (ActiveIsPhonemeLane())
                                mPhonemeLaneClearOperation.Down(e.Position.X);
                            else if (ActiveIsPiecewise())
                                mPiecewiseClearOperation.Down(e.Position.X);
                            else
                                mClearOperation.Down(e.Position.X);
                            break;
                        default:
                            break;
                    }
                }
                break;
            default:
                break;
        }

        if (e.MouseButtonType == MouseButtonType.MiddleButton)
        {
            mMiddleDragOperation.Down(e.Position.X);
            e.Handled = true;
        }

        // 激活的是曲线 / 数值 lane 时，开着的画布照样叠在上面收事件：工具在按下时开始了操作（画线、拖锚点……）就认领，
        // 否则收不到抬起（Container 只把没人认领的抬起给上面的层）。
        if (mState != State.None)
            e.Handled = true;
    }

    protected override void OnMouseAbsoluteMove(MouseMoveEventArgs e)
    {
        if (mMiddleDragOperation.IsOperating)
            mMiddleDragOperation.Move(e.Position.X);
    }

    protected override void OnMouseRelativeMoveToView(MouseMoveEventArgs e)
    {
        bool ctrl = (e.KeyModifiers & ModifierKeys.Ctrl) != 0;
        bool alt = (e.KeyModifiers & ModifierKeys.Alt) != 0;
        bool shift = (e.KeyModifiers & ModifierKeys.Shift) != 0;
        switch (mState)
        {
            case State.RegionSelecting:
                mRegionSelectionOperation.Move(e.Position.X, alt);
                Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Ibeam);
                break;
            case State.Drawing:
                if (mDrawOperation.IsOperating) mDrawOperation.Move(e.Position, ctrl);
                else mPiecewiseDrawOperation.Move(e.Position, ctrl);
                break;
            case State.Clearing:
                if (mClearOperation.IsOperating) mClearOperation.Move(e.Position.X);
                else mPiecewiseClearOperation.Move(e.Position.X);
                break;
            case State.AnchorSelecting:
                if (mAnchorSelectOperation.IsOperating) mAnchorSelectOperation.Move(e.Position);
                else mPiecewiseAnchorSelectOperation.Move(e.Position);
                break;
            case State.AnchorDeleting:
                if (mAnchorDeleteOperation.IsOperating) mAnchorDeleteOperation.Move(e.Position.X);
                else mPiecewiseAnchorDeleteOperation.Move(e.Position.X);
                break;
            case State.AnchorMoving:
                if (mPiecewiseAnchorMoveOperation.IsOperating) mPiecewiseAnchorMoveOperation.Move(e.Position);
                else mAnchorMoveOperation.Move(e.Position);
                break;
            case State.VibratoAmplitudeAdjusting:
                mVibratoAmplitudeOperation.Move(e.Position.Y);
                break;
            case State.NoteLaneDrawing:
                if (mNoteLaneDrawOperation.IsOperating) mNoteLaneDrawOperation.Move(e.Position, ctrl);
                else mPhonemeLaneDrawOperation.Move(e.Position, ctrl);
                break;
            case State.NoteLaneClearing:
                if (mNoteLaneClearOperation.IsOperating) mNoteLaneClearOperation.Move(e.Position.X);
                else mPhonemeLaneClearOperation.Move(e.Position.X);
                break;
            case State.SynthesizedParameterLocking:
                mSynthesizedParameterLockOperation.Move(e.Position.X);
                break;
            default:
                if (shift)
                {
                    Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Ibeam);   // Shift = 画范围选区模式
                    break;
                }
                var item = ItemAt(e.Position);
                if (item is VibratoItem)
                {
                    Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.SizeNorthSouth);
                }
                else if (item is AutomationAnchorItem or PiecewiseAnchorItem)
                {
                    Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.SizeAll);
                }
                else
                {
                    Cursor = null;
                }
                break;
        }

        InvalidateVisual();
    }

    // 指针形状跟着 Shift 走：按下即 I 形（画范围选区模式），松开即复位——不等鼠标移动、也不管焦点在哪（在窗口上监听按键，
    // 见 OnAttachedToVisualTree）。拉选区途中保持 I 形，结束时按 Shift 当时的状态定。
    static readonly Avalonia.Input.Cursor IbeamCursor = new(Avalonia.Input.StandardCursorType.Ibeam);

    void OnWindowKey(object? sender, Avalonia.Input.KeyEventArgs e)
    {
        if (e.Key is not (Avalonia.Input.Key.LeftShift or Avalonia.Input.Key.RightShift))
            return;
        mShiftHeld = e.RoutedEvent == Avalonia.Input.InputElement.KeyDownEvent;
        if (mState == State.None)
            Cursor = mShiftHeld ? IbeamCursor : null;
    }

    protected override void OnChildHandledPointerMove()
    {
        if (mState == State.None)
            Cursor = mShiftHeld ? IbeamCursor : null;
    }

    protected override void OnAttachedToVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        mKeyWindow = Avalonia.Controls.TopLevel.GetTopLevel(this);
        mKeyWindow?.AddHandler(Avalonia.Input.InputElement.KeyDownEvent, OnWindowKey, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        mKeyWindow?.AddHandler(Avalonia.Input.InputElement.KeyUpEvent, OnWindowKey, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    protected override void OnDetachedFromVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        mKeyWindow?.RemoveHandler(Avalonia.Input.InputElement.KeyDownEvent, OnWindowKey);
        mKeyWindow?.RemoveHandler(Avalonia.Input.InputElement.KeyUpEvent, OnWindowKey);
        mKeyWindow = null;
    }

    Avalonia.Controls.TopLevel? mKeyWindow;
    bool mShiftHeld;

    protected override void OnMouseUp(MouseUpEventArgs e)
    {
        switch (mState)
        {
            case State.RegionSelecting:
                if (e.MouseButtonType == MouseButtonType.PrimaryButton)
                {
                    mRegionSelectionOperation.Up();
                    Cursor = mShiftHeld ? IbeamCursor : null;
                }
                break;
            case State.Drawing:
                if (e.MouseButtonType == MouseButtonType.PrimaryButton)
                {
                    if (mDrawOperation.IsOperating) mDrawOperation.Up();
                    else mPiecewiseDrawOperation.Up();
                }
                break;
            case State.Clearing:
                if (e.MouseButtonType == MouseButtonType.SecondaryButton)
                {
                    if (mClearOperation.IsOperating) mClearOperation.Up();
                    else mPiecewiseClearOperation.Up();
                }
                break;
            case State.AnchorSelecting:
                if (e.MouseButtonType == MouseButtonType.PrimaryButton)
                {
                    if (mAnchorSelectOperation.IsOperating) mAnchorSelectOperation.Up();
                    else mPiecewiseAnchorSelectOperation.Up();
                }
                break;
            case State.AnchorDeleting:
                if (e.MouseButtonType == MouseButtonType.SecondaryButton)
                {
                    if (mAnchorDeleteOperation.IsOperating) mAnchorDeleteOperation.Up();
                    else mPiecewiseAnchorDeleteOperation.Up();
                }
                break;
            case State.AnchorMoving:
                if (e.MouseButtonType == MouseButtonType.PrimaryButton)
                {
                    if (mPiecewiseAnchorMoveOperation.IsOperating) mPiecewiseAnchorMoveOperation.Up();
                    else mAnchorMoveOperation.Up();
                }
                break;
            case State.VibratoAmplitudeAdjusting:
                if (e.MouseButtonType == MouseButtonType.PrimaryButton)
                    mVibratoAmplitudeOperation.Up();
                break;
            case State.NoteLaneDrawing:
                if (e.MouseButtonType == MouseButtonType.PrimaryButton)
                {
                    if (mNoteLaneDrawOperation.IsOperating) mNoteLaneDrawOperation.Up();
                    else mPhonemeLaneDrawOperation.Up();
                }
                break;
            case State.NoteLaneClearing:
                if (e.MouseButtonType == MouseButtonType.SecondaryButton)
                {
                    if (mNoteLaneClearOperation.IsOperating) mNoteLaneClearOperation.Up();
                    else mPhonemeLaneClearOperation.Up();
                }
                break;
            case State.SynthesizedParameterLocking:
                if (e.MouseButtonType == MouseButtonType.PrimaryButton)
                    mSynthesizedParameterLockOperation.Up();
                break;
            default:
                break;
        }

        // 主键点击(未拖，位移 ≤ 阈值)即清空范围选区。真拖(画区/绘制/选锚)不触发；右键不参与。镜像音符区。
        if (e.MouseButtonType == MouseButtonType.PrimaryButton)
        {
            var d = e.Position - mPrimaryDownPos;
            if (d.X * d.X + d.Y * d.Y <= ClickThreshold * ClickThreshold)
                mDependency.PianoScrollView.ClearRegionSelection();
        }

        if (mMiddleDragOperation.IsOperating)
            mMiddleDragOperation.Up();
    }

    protected override void OnMouseEnter(MouseEnterEventArgs e)
    {
        InvalidateVisual();
    }

    protected override void OnMouseLeave(MouseLeaveEventArgs e)
    {
        InvalidateVisual();
    }

    protected override void UpdateItems(IItemCollection items)
    {
        // 预览项每轮重建：切工具 / 切轨 / 离开分段轨后必须失效，否则 OnMouseDown 会用到上一轮的陈旧预览。
        mPiecewisePreviewItem = null;
        if (Part == null)
            return;

        double startPos = TickAxis.MinVisibleTick;
        double endPos = TickAxis.MaxVisibleTick;

        switch (mDependency.PianoTool.Value)
        {
            case PianoTool.Vibrato:
                var vibratoActive = mDependency.ActiveAutomation;
                if (vibratoActive == AutomationKey.Voice(ConstantDefine.VibratoEnvelopeID))
                    break;

                foreach (var vibrato in Part.Vibratos)
                {
                    if (vibrato.GlobalEndPos() < startPos)
                        continue;

                    if (vibrato.GlobalStartPos() > endPos)
                        break;

                    items.Add(new VibratoItem(this) { Vibrato = vibrato });
                }
                break;
            case PianoTool.Anchor:
                var activeAutomation = mDependency.ActiveAutomation;
                if (activeAutomation == null)
                    break;

                if (ActiveIsPiecewise())
                {
                    var piecewise = Part.GetEffectivePiecewiseAutomation(activeAutomation.Value);
                    if (piecewise == null)
                        break;

                    var pconfig = Part.GetEffectivePiecewiseAutomationConfig(activeAutomation.Value);
                    var pcolor = ColorUtils.ParseOrFallback(pconfig.Color);
                    foreach (var group in piecewise.AnchorGroups)
                    {
                        foreach (var point in group)
                        {
                            double t = Part.Pos.Value + point.Pos;
                            if (t < startPos || t > endPos)
                                continue;

                            items.Add(new PiecewiseAnchorItem(this)
                            {
                                Automation = piecewise,
                                AnchorPoint = point,
                                Scale = pconfig.Scale,
                                Color = pcolor,
                            });
                        }
                    }
                    // 连线预览（选中锚点 + 悬浮位置 ⇒ 单击接上）：与 pitch 锚点同手感，见 UpdatePiecewisePreview。
                    UpdatePiecewisePreview(items, piecewise, pconfig);
                    break;
                }

                var automation = Part.GetEffectiveAutomation(activeAutomation.Value);
                if (automation == null)
                    break;

                var config = Part.GetEffectiveAutomationConfig(activeAutomation.Value);
                var color = ColorUtils.ParseOrFallback(config.Color);
                foreach (var point in automation.Points)
                {
                    double tick = Part.Pos.Value + point.Pos;
                    if (tick < startPos)
                        continue;

                    if (tick > endPos)
                        break;

                    items.Add(new AutomationAnchorItem(this)
                    {
                        Automation = automation,
                        AnchorPoint = point,
                        Scale = config.Scale,
                        Color = color,
                    });
                }
                break;
            default:
                break;
        }
    }

    bool TryGetActiveAutomation([NotNullWhen(true)] out IAutomation? automation, [NotNullWhen(true)] out AutomationConfig? config, bool createIfMissing)
    {
        automation = null;
        config = null;
        if (Part == null)
            return false;

        var automationKey = mDependency.ActiveAutomation;
        if (automationKey == null || !Part.IsEffectiveAutomation(automationKey.Value))
            return false;

        config = Part.GetEffectiveAutomationConfig(automationKey.Value);
        automation = Part.GetEffectiveAutomation(automationKey.Value);
        if (automation == null && createIfMissing)
        {
            automation = Part.AddEffectiveAutomation(automationKey.Value);
        }

        return automation != null;
    }

    class Operation(AutomationRenderer automationRenderer)
    {
        public AutomationRenderer AutomationRenderer => automationRenderer;
        public State State { get => AutomationRenderer.mState; set => AutomationRenderer.SetState(value); }
    }

    // 固定笔刷在参数区：按 x 累积作用范围，把活动轨的配对回显按真实数值刷进该轨（笔刷式固定，见 SynthesisLock）。
    // 与音符区的 PitchLockOperation 同构：拖动期逐帧 DiscardTo(head) 后按新范围整体重写，抬手一次 Commit
    // ——故一笔 = 一次可撤销操作，而非一串增量。无配对回显的轨上不进入操作态（刷了不产生任何变更）。
    class SynthesizedParameterLockOperation(AutomationRenderer automationRenderer) : Operation(automationRenderer)
    {
        public bool IsOperating => State == State.SynthesizedParameterLocking;

        public void Down(double x)
        {
            if (IsOperating)
                return;

            var part = AutomationRenderer.Part;
            if (part == null || AutomationRenderer.ActiveAutomation is not { } key || !part.HasPairedSynthesizedParameter(key))
                return;

            mKey = key;
            // 落笔即冻结回显产物：第一帧写入就会触发合成失效、引擎随即清掉该区回显，若后续帧再读实时产物
            // 就会拿到空数据、整笔白刷（见 SynthesisLock.CaptureSynthesizedParameter）。
            mSegments = part.CaptureSynthesizedParameter(mKey);
            if (mSegments == null)
                return;

            State = State.SynthesizedParameterLocking;
            part.BeginMergeDirty();
            mHead = part.Head;
            double tick = AutomationRenderer.TickAxis.X2Tick(x);
            mStart = tick;
            mEnd = tick;
            part.WriteSynthesizedParameterLock(mKey, mSegments, mStart, mEnd);
        }

        public void Move(double x)
        {
            if (!IsOperating)
                return;

            var part = AutomationRenderer.Part;
            if (part == null)
                return;

            part.DiscardTo(mHead);
            double tick = AutomationRenderer.TickAxis.X2Tick(x);
            mStart = Math.Min(mStart, tick);
            mEnd = Math.Max(mEnd, tick);
            part.WriteSynthesizedParameterLock(mKey, mSegments, mStart, mEnd);
        }

        public void Up()
        {
            if (!IsOperating)
                return;

            State = State.None;

            var part = AutomationRenderer.Part;
            if (part == null)
                return;

            part.DiscardTo(mHead);
            part.WriteSynthesizedParameterLock(mKey, mSegments, mStart, mEnd);
            part.EndMergeDirty();
            part.Commit();
            mSegments = null;
        }

        AutomationKey mKey;
        IReadOnlyList<IReadOnlyList<TuneLab.Foundation.Point>>? mSegments;
        double mStart;
        double mEnd;
        Head mHead;
    }

    bool ActiveIsNoteLane()
    {
        var key = mDependency.ActiveAutomation;
        return Part != null && key != null && Part.IsEffectiveNoteLane(key.Value) && Part.IsNumberLane(key.Value);
    }

    bool ActiveIsPhonemeLane()
    {
        var key = mDependency.ActiveAutomation;
        return Part != null && key != null && Part.IsEffectivePhonemeLane(key.Value) && Part.IsNumberLane(key.Value);
    }

    // note lane 绘制：主键拖动把扫过的 note 的属性值写为鼠标处值（Ctrl = 锁定按下的高度，横扫即批量定值）。
    // 与连续轨 DrawOperation 同用「DiscardTo 重放」模式：每帧丢弃未提交命令、按各 note 最新目标值整批重写
    //（同一 note 只留最后一次赋值，命令数有界），抬起统一 Commit——整段拖动一个撤销步。
    // 值写 note.Properties（数据在 note 上、非时间曲线）；命中区间与渲染共用 NoteLaneRanges（去重叠口径）。
    // 有选中的音符时只改选中的：见 SweptNotes。
    class NoteLaneDrawOperation(AutomationRenderer automationRenderer) : Operation(automationRenderer)
    {
        // 与 phoneme lane 操作共用 State.NoteLaneDrawing，靠 mPart 区分是否本操作在跑（镜像连续/分段轨的判别方式）。
        public bool IsOperating => State == State.NoteLaneDrawing && mPart != null;

        public void Down(Avalonia.Point position, bool constantValue)
        {
            if (State != State.None)
                return;

            var part = AutomationRenderer.Part;
            var key = AutomationRenderer.mDependency.ActiveAutomation;
            if (part == null || key == null || !part.IsEffectiveNoteLane(key.Value) || !part.IsNumberLane(key.Value))
                return;

            State = State.NoteLaneDrawing;
            mPart = part;
            mId = key.Value.Id;
            part.BeginMergeDirty();
            mHead = part.Head;
            mDownY = position.Y;
            mLastX = position.X;
            Apply(position, constantValue);
        }

        public void Move(Avalonia.Point position, bool constantValue)
        {
            if (!IsOperating)
                return;

            Apply(position, constantValue);
        }

        public void Up()
        {
            if (!IsOperating)
                return;

            mPart!.EndMergeDirty();
            mPart.Commit();
            mPart = null;
            mValues.Clear();
            mShapes.Clear();
            State = State.None;
        }

        // 值按各 note 自己声明的量程从高度换算（与绘制同一口径：各段各按各的形状画）。定值绘制锁的是按下的高度——
        // 量程不同的 note 上同一高度是各自量程里的同一位置。没声明这个字段的 note 不写。
        void Apply(Avalonia.Point position, bool constantValue)
        {
            double y = constantValue ? mDownY : position.Y;
            double tick0 = AutomationRenderer.TickAxis.X2Tick(Math.Min(mLastX, position.X));
            double tick1 = AutomationRenderer.TickAxis.X2Tick(Math.Max(mLastX, position.X));
            mLastX = position.X;

            foreach (var note in SweptNotes(mPart!, tick0, tick1))
            {
                if (ShapeOf(note) is { } shape)
                    mValues[note] = AutomationRenderer.YToValue(y, shape.Scale);
            }

            mPart!.DiscardTo(mHead);
            foreach (var kvp in mValues)
            {
                // 按路径写（字段可以在声明树的任何位置；没存过的数组元素先按默认值补齐，见 LanePath）。
                if (mPart.ResolveNoteLane(kvp.Key, mId) is { } resolved)
                    LanePath.Write(kvp.Key.Properties, resolved.Steps, PropertyValue.Create(kvp.Value));
            }
        }

        // 一次拖动内每个 note 的形状只取一次：写进去的值可能让插件改声明（条件字段），拖到一半量程跟着变会让值乱跳。
        LaneEntry? ShapeOf(INote note)
        {
            if (!mShapes.TryGetValue(note, out var shape))
            {
                shape = mPart!.TryGetNoteLaneShape(note, mId, out var s) ? s : null;
                mShapes.Add(note, shape);
            }
            return shape;
        }

        IMidiPart? mPart;
        string mId = string.Empty;
        double mDownY;   // 定值绘制锁定的高度（按下时捕获）
        double mLastX;
        Head mHead;
        readonly Dictionary<INote, double> mValues = new();
        readonly Dictionary<INote, LaneEntry?> mShapes = new();
    }

    readonly NoteLaneDrawOperation mNoteLaneDrawOperation;

    // note lane 清除：右键横扫把扫过区间内的 note 属性值移除（回到插件默认值）——对偶连续轨的右键清除。
    // 同 DiscardTo 重放：区间只扩不缩，每帧对区间内 note 整批 RemoveValue，抬起 Commit 一个撤销步。
    class NoteLaneClearOperation(AutomationRenderer automationRenderer) : Operation(automationRenderer)
    {
        // 与 phoneme lane 操作共用 State.NoteLaneClearing，靠 mPart 区分是否本操作在跑。
        public bool IsOperating => State == State.NoteLaneClearing && mPart != null;

        public void Down(double x)
        {
            if (State != State.None)
                return;

            var part = AutomationRenderer.Part;
            var key = AutomationRenderer.mDependency.ActiveAutomation;
            if (part == null || key == null || !part.IsEffectiveNoteLane(key.Value) || !part.IsNumberLane(key.Value))
                return;

            State = State.NoteLaneClearing;
            mPart = part;
            mId = key.Value.Id;
            part.BeginMergeDirty();
            mHead = part.Head;
            double tick = AutomationRenderer.TickAxis.X2Tick(x);
            mStart = tick;
            mEnd = tick;
            Apply();
        }

        public void Move(double x)
        {
            if (!IsOperating)
                return;

            double tick = AutomationRenderer.TickAxis.X2Tick(x);
            mStart = Math.Min(mStart, tick);
            mEnd = Math.Max(mEnd, tick);
            Apply();
        }

        public void Up()
        {
            if (!IsOperating)
                return;

            mPart!.EndMergeDirty();
            mPart.Commit();
            mPart = null;
            State = State.None;
        }

        void Apply()
        {
            mPart!.DiscardTo(mHead);
            foreach (var note in SweptNotes(mPart, mStart, mEnd))
            {
                // 没声明这个字段的 note 在 lane 上没有段，它存着的值（字段被条件藏起来时）不归这次清除管。
                if (mPart.TryGetNoteLaneShape(note, mId, out _) && mPart.ResolveNoteLane(note, mId) is { } resolved)
                    LanePath.Remove(note.Properties, resolved.Steps);
            }
        }

        IMidiPart? mPart;
        string mId = string.Empty;
        double mStart;
        double mEnd;
        Head mHead;
    }

    readonly NoteLaneClearOperation mNoteLaneClearOperation;

    // note lane 横扫命中的音符（[tick0, tick1] 与段相交）。**有选中的音符时只改选中的**（扫过没选中的也不动）；没有选中时扫到哪改到哪。
    // 和弦里想只改一个音，先在钢琴窗选中它（重叠的段也是选中的画在上面）。
    static List<INote> SweptNotes(IMidiPart part, double tick0, double tick1)
    {
        bool selectedOnly = HasSelectedNote(part);
        var result = new List<INote>();
        foreach (var (note, startTick, endTick) in NoteLaneRanges(part))
        {
            if (endTick <= tick0)
                continue;
            if (startTick > tick1)
                break;
            if (!selectedOnly || note.IsSelected)
                result.Add(note);
        }
        return result;
    }

    // lane 横扫"只改选中的"的判据：part 里有没有选中的音符（音素 lane 按音素所属的音符算）。
    static bool HasSelectedNote(IMidiPart part)
    {
        foreach (var note in part.Notes)
        {
            if (note.IsSelected)
                return true;
        }
        return false;
    }

    // phoneme lane 绘制：主键拖动把扫过的显示音素属性值写为鼠标处值（Ctrl = 锁定按下的高度）。写回走音素编辑统一范式：
    // 受影响 note 先 LockPhonemes（幂等，合成→钉死保几何）再写该位音素 Properties；DiscardTo 重放、抬起单 Commit。
    // 命中几何与渲染共用 note.DisplayPhonemes（绝对秒、去重叠），目标按 (note, index) 记账——重放把钉死撤回后
    // 再 lock 重建，索引仍对齐（钉死列表逐位拷贝自合成音素、几何不变）。
    class PhonemeLaneDrawOperation(AutomationRenderer automationRenderer) : Operation(automationRenderer)
    {
        public bool IsOperating => State == State.NoteLaneDrawing && mPart != null;

        public void Down(Avalonia.Point position, bool constantValue)
        {
            if (State != State.None)
                return;

            var part = AutomationRenderer.Part;
            var key = AutomationRenderer.mDependency.ActiveAutomation;
            if (part == null || key == null || !part.IsEffectivePhonemeLane(key.Value) || !part.IsNumberLane(key.Value))
                return;

            if (!part.GetPhonemeLaneEntry(key.Value).Resolved)
                return;   // 未解析占位（合成音素未产出）：量程未知，不可编辑

            State = State.NoteLaneDrawing;
            mPart = part;
            mId = key.Value.Id;
            part.BeginMergeDirty();
            mHead = part.Head;
            mDownY = position.Y;
            mLastX = position.X;
            Apply(position, constantValue);
        }

        public void Move(Avalonia.Point position, bool constantValue)
        {
            if (!IsOperating)
                return;

            Apply(position, constantValue);
        }

        public void Up()
        {
            if (!IsOperating)
                return;

            mPart!.EndMergeDirty();
            mPart.Commit();
            mPart = null;
            mTargets.Clear();
            mShapes.Clear();
            State = State.None;
        }

        // 值按该音素所在 note 对这一 slot 的声明换算（同 note lane）；没声明这个字段的音素不写。
        void Apply(Avalonia.Point position, bool constantValue)
        {
            double y = constantValue ? mDownY : position.Y;
            var tempoManager = mPart!.TempoManager;
            double sec0 = tempoManager.GetTime(Math.Max(0, AutomationRenderer.TickAxis.X2Tick(Math.Min(mLastX, position.X))));
            double sec1 = tempoManager.GetTime(Math.Max(0, AutomationRenderer.TickAxis.X2Tick(Math.Max(mLastX, position.X))));
            mLastX = position.X;

            bool selectedOnly = HasSelectedNote(mPart);   // 有选中的音符时只改选中音符的音素（同 note lane，见 SweptNotes）
            foreach (var note in mPart.Notes)
            {
                if (note.StartTime > sec1 + LeadExtensionSlack)
                    break;
                if (selectedOnly && !note.IsSelected)
                    continue;

                var phonemes = note.DisplayPhonemes;
                for (int i = 0; i < phonemes.Count; i++)
                {
                    if (phonemes[i].EndTime <= sec0 || phonemes[i].StartTime > sec1)
                        continue;

                    if (ShapeOf(note, i) is { } shape)
                        mTargets[(note, i)] = AutomationRenderer.YToValue(y, shape.Scale);
                }
            }

            mPart.DiscardTo(mHead);
            foreach (var target in mTargets)
            {
                var note = target.Key.Note;
                note.LockPhonemes();   // 幂等：同 note 多目标重复调用无害
                if (target.Key.Index < note.Phonemes.Count && mPart.ResolvePhonemeLane(note, target.Key.Index, mId) is { } resolved)
                    LanePath.Write(note.Phonemes[target.Key.Index].Properties, resolved.Steps, PropertyValue.Create(target.Value));
            }
        }

        // 同 note lane：一次拖动内每个音素的形状只取一次。
        LaneEntry? ShapeOf(INote note, int index)
        {
            if (!mShapes.TryGetValue((note, index), out var shape))
            {
                shape = mPart!.TryGetPhonemeLaneShape(note, index, mId, out var s) ? s : null;
                mShapes.Add((note, index), shape);
            }
            return shape;
        }

        IMidiPart? mPart;
        string mId = string.Empty;
        double mDownY;   // 定值绘制锁定的高度（按下时捕获）
        double mLastX;
        Head mHead;
        readonly Dictionary<(INote Note, int Index), double> mTargets = new();
        readonly Dictionary<(INote Note, int Index), LaneEntry?> mShapes = new();
    }

    readonly PhonemeLaneDrawOperation mPhonemeLaneDrawOperation;

    // phoneme lane 清除：右键横扫把扫过区间内【钉死音素】的该属性值移除（回到插件默认值）。
    // 未钉死音素本就显示默认值，清除不为其钉死（不为 no-op 制造数据）；HasProperties 闸门避免 lazy 物化。
    class PhonemeLaneClearOperation(AutomationRenderer automationRenderer) : Operation(automationRenderer)
    {
        public bool IsOperating => State == State.NoteLaneClearing && mPart != null;

        public void Down(double x)
        {
            if (State != State.None)
                return;

            var part = AutomationRenderer.Part;
            var key = AutomationRenderer.mDependency.ActiveAutomation;
            if (part == null || key == null || !part.IsEffectivePhonemeLane(key.Value) || !part.IsNumberLane(key.Value))
                return;

            State = State.NoteLaneClearing;
            mPart = part;
            mId = key.Value.Id;
            part.BeginMergeDirty();
            mHead = part.Head;
            double sec = part.TempoManager.GetTime(Math.Max(0, AutomationRenderer.TickAxis.X2Tick(x)));
            mStart = sec;
            mEnd = sec;
            Apply();
        }

        public void Move(double x)
        {
            if (!IsOperating)
                return;

            double sec = mPart!.TempoManager.GetTime(Math.Max(0, AutomationRenderer.TickAxis.X2Tick(x)));
            mStart = Math.Min(mStart, sec);
            mEnd = Math.Max(mEnd, sec);
            Apply();
        }

        public void Up()
        {
            if (!IsOperating)
                return;

            mPart!.EndMergeDirty();
            mPart.Commit();
            mPart = null;
            State = State.None;
        }

        void Apply()
        {
            mPart!.DiscardTo(mHead);
            bool selectedOnly = HasSelectedNote(mPart);   // 同 note lane，见 SweptNotes
            foreach (var note in mPart.Notes)
            {
                if (note.StartTime > mEnd + LeadExtensionSlack)
                    break;

                if (note.Phonemes.Count == 0 || selectedOnly && !note.IsSelected)
                    continue;

                var phonemes = note.DisplayPhonemes;
                for (int i = 0; i < phonemes.Count && i < note.Phonemes.Count; i++)
                {
                    if (phonemes[i].EndTime <= mStart || phonemes[i].StartTime > mEnd)
                        continue;

                    if (note.Phonemes[i].HasProperties && mPart.TryGetPhonemeLaneShape(note, i, mId, out _) && mPart.ResolvePhonemeLane(note, i, mId) is { } resolved)
                        LanePath.Remove(note.Phonemes[i].Properties, resolved.Steps);
                }
            }
        }

        IMidiPart? mPart;
        string mId = string.Empty;
        double mStart;
        double mEnd;
        Head mHead;
    }

    readonly PhonemeLaneClearOperation mPhonemeLaneClearOperation;

    class MiddleDragOperation(AutomationRenderer automationRenderer) : Operation(automationRenderer)
    {
        public bool IsOperating => mIsDragging;

        public void Down(double x)
        {
            if (mIsDragging)
                return;

            mIsDragging = true;
            mDownTick = AutomationRenderer.TickAxis.X2Tick(x);
            AutomationRenderer.TickAxis.StopMoveAnimation();
        }

        public void Move(double x)
        {
            if (!mIsDragging)
                return;

            AutomationRenderer.TickAxis.MoveTickToX(mDownTick, x);
        }

        public void Up()
        {
            if (!mIsDragging)
                return;

            mIsDragging = false;
        }

        double mDownTick;
        bool mIsDragging = false;
    }

    readonly MiddleDragOperation mMiddleDragOperation;

    // 参数区的范围选区操作：与音符区共用同一条 tick 带（状态归 PianoScrollView）。本操作只算 x→tick（吸附复用 PianoScrollView）、
    // 写进 PianoScrollView.SetRegionSelection；纵向(值轴)与范围无关、贯穿全高。未拖(点击)不建区——清/留交给 OnMouseUp 点击阈值。
    class RegionSelectionOperation(AutomationRenderer automationRenderer) : Operation(automationRenderer)
    {
        public bool IsOperating => State == State.RegionSelecting;

        public void Down(double x, bool noSnap)
        {
            if (State != State.None || AutomationRenderer.Part == null)
                return;

            State = State.RegionSelecting;
            mDownTick = TickAt(x, noSnap);
            AutomationRenderer.mDependency.PianoScrollView.SetRegionSelection(mDownTick, mDownTick);
        }

        public void Move(double x, bool noSnap)
        {
            if (!IsOperating)
                return;

            AutomationRenderer.mDependency.PianoScrollView.SetRegionSelection(mDownTick, TickAt(x, noSnap));
        }

        public void Up()
        {
            if (!IsOperating)
                return;

            State = State.None;
            var pianoScrollView = AutomationRenderer.mDependency.PianoScrollView;
            if (pianoScrollView.CurrentRegionSelection is { } sel && sel.EndTick <= sel.StartTick)
                pianoScrollView.ClearRegionSelection();
        }

        double TickAt(double x, bool noSnap)
        {
            double tick = AutomationRenderer.TickAxis.X2Tick(x);
            if (!noSnap)
                tick = AutomationRenderer.mDependency.PianoScrollView.GetQuantizedTick(tick);
            return Math.Max(0, tick);
        }

        double mDownTick;
    }

    readonly RegionSelectionOperation mRegionSelectionOperation;

    class DrawOperation(AutomationRenderer automationRenderer) : Operation(automationRenderer)
    {
        [MemberNotNullWhen(true, nameof(mAutomation))]
        public bool IsOperating => mAutomation != null && State == State.Drawing;

        public void Down(Avalonia.Point mousePosition, bool constantValue)
        {
            if (IsOperating)
                return;

            if (AutomationRenderer.Part == null)
                return;

            var automationKey = AutomationRenderer.mDependency.ActiveAutomation;
            if (automationKey == null)
                return;

            mAutomation = AutomationRenderer.Part.GetEffectiveAutomation(automationKey.Value)
                ?? AutomationRenderer.Part.AddEffectiveAutomation(automationKey.Value);

            if (mAutomation == null)
                return;

            State = State.Drawing;
            AutomationRenderer.Part.BeginMergeDirty();
            mHead = mAutomation.Head;
            var config = AutomationRenderer.Part.GetEffectiveAutomationConfig(automationKey.Value);
            mScale = config.Scale;
            mDownValue = AutomationRenderer.YToValue(mousePosition.Y, mScale);   // 锁定按下时的 y，供定值绘制

            mPointLines.Add([ToTickAndValue(mousePosition, constantValue)]);
            mAutomation.AddLine(mPointLines[0], Settings.ParameterBoundaryExtension);
        }

        public void Move(Avalonia.Point mousePosition, bool constantValue)
        {
            if (!IsOperating)
                return;

            var point = ToTickAndValue(mousePosition, constantValue);
            var lastLine = mPointLines.Last();
            var lastPoint = mDirection ? lastLine.Last() : lastLine.First();
            if (lastPoint.X == point.X)
            {
                if (lastPoint.Y == point.Y)
                    return;

                lastLine[mDirection ? lastLine.Count - 1 : 0] = point;
            }
            else
            {
                bool direction = point.X > lastPoint.X;
                if (lastLine.Count == 1)
                {
                    lastLine.Insert(direction ? 1 : 0, point);
                }
                else
                {
                    if (direction == mDirection)
                        lastLine.Insert(direction ? lastLine.Count : 0, point);
                    else
                        mPointLines.Add(direction ? [lastPoint, point] : [point, lastPoint]);
                }

                mDirection = direction;
            }

            mAutomation.DiscardTo(mHead);
            foreach (var line in mPointLines)
            {
                mAutomation.AddLine(line.Simplify(5, 2), Settings.ParameterBoundaryExtension);
            }
        }

        public void Up()
        {
            if (!IsOperating)
                return;

            if (AutomationRenderer.Part == null)
                return;

            mAutomation.DiscardTo(mHead);
            foreach (var line in mPointLines)
            {
                mAutomation.AddLine(line.Simplify(5, 2), Settings.ParameterBoundaryExtension);
            }
            AutomationRenderer.Part.EndMergeDirty();
            mAutomation.Commit();
            mAutomation = null;
            mPointLines.Clear();
            State = State.None;
        }

        TuneLab.Foundation.Point ToTickAndValue(Avalonia.Point mousePosition, bool constantValue)
        {
            double value = constantValue ? mDownValue : AutomationRenderer.YToValue(mousePosition.Y, mScale);
            return new(AutomationRenderer.TickAxis.X2Tick(mousePosition.X) - mAutomation!.Part.Pos.Value, value);
        }

        IAutomation? mAutomation = null;
        SDK.INormalizedScale mScale = null!;
        double mDownValue;   // 定值绘制锁定的值（按下时捕获）
        bool mDirection;
        Head mHead;
        readonly List<List<TuneLab.Foundation.Point>> mPointLines = new();
    }

    readonly DrawOperation mDrawOperation;

    class ClearOperation(AutomationRenderer automationRenderer) : Operation(automationRenderer)
    {
        [MemberNotNullWhen(true, nameof(mAutomation))]
        public bool IsOperating => mAutomation != null && State == State.Clearing;

        public void Down(double x)
        {
            if (IsOperating)
                return;

            if (AutomationRenderer.Part == null)
                return;

            var automationKey = AutomationRenderer.mDependency.ActiveAutomation;
            if (automationKey == null)
                return;

            mAutomation = AutomationRenderer.Part.GetEffectiveAutomation(automationKey.Value);
            if (mAutomation == null)
                return;

            State = State.Clearing;
            AutomationRenderer.Part.BeginMergeDirty();
            mHead = AutomationRenderer.Part.Head;
            double tick = AutomationRenderer.TickAxis.X2Tick(x) - mAutomation.Part.Pos.Value;
            mStart = tick;
            mEnd = tick;
            mAutomation.Clear(mStart, mEnd, Settings.ParameterBoundaryExtension);
        }

        public void Move(double x)
        {
            if (!IsOperating)
                return;

            mAutomation.DiscardTo(mHead);
            double tick = AutomationRenderer.TickAxis.X2Tick(x) - mAutomation.Part.Pos.Value;
            mStart = Math.Min(mStart, tick);
            mEnd = Math.Max(mEnd, tick);
            mAutomation.Clear(mStart, mEnd, Settings.ParameterBoundaryExtension);
        }

        public void Up()
        {
            if (!IsOperating)
                return;

            if (AutomationRenderer.Part == null)
                return;

            mAutomation.DiscardTo(mHead);
            mAutomation.Clear(mStart, mEnd, Settings.ParameterBoundaryExtension);
            AutomationRenderer.Part.EndMergeDirty();
            mAutomation.Commit();
            mAutomation = null;
            State = State.None;
        }

        IAutomation? mAutomation = null;
        double mStart;
        double mEnd;
        Head mHead;
    }

    readonly ClearOperation mClearOperation;

    // 选区（框选锚点）的值轴比较在归一化域进行：纯几何操作不过标度取值，吸附标度下选框边界才不跳格；
    // 锚点值经 ToNormalized（连续逆）落到同一域比较，视觉包含即选中——所见即所选。
    class AnchorSelectOperation(AutomationRenderer automationRenderer) : Operation(automationRenderer)
    {
        // 须同时判 mAutomation：分段轨选区操作也用 State.AnchorSelecting，靠 mAutomation 区分是否本（连续）操作在跑。
        public bool IsOperating => State == State.AnchorSelecting && mAutomation != null;

        public void Down(Avalonia.Point point, bool ctrl)
        {
            if (State != State.None)
                return;

            if (!AutomationRenderer.TryGetActiveAutomation(out mAutomation, out var config, false))
                return;

            State = State.AnchorSelecting;
            mScale = config.Scale;
            mDefaultValue = mAutomation.DefaultValue.Value;
            mDownTick = AutomationRenderer.TickAxis.X2Tick(point.X) - mAutomation.Part.Pos.Value;
            mDownNormalized = AutomationRenderer.YToNormalized(point.Y);
            if (ctrl)
            {
                mSelectedItems = mAutomation.Points.AllSelectedItems();
            }
            Move(point);
        }

        public void Move(Avalonia.Point point)
        {
            if (!IsOperating || mAutomation == null)
                return;

            mTick = AutomationRenderer.TickAxis.X2Tick(point.X) - mAutomation.Part.Pos.Value;
            mNormalized = AutomationRenderer.YToNormalized(point.Y);
            mAutomation.Points.DeselectAllItems();
            if (mSelectedItems != null)
            {
                foreach (var item in mSelectedItems)
                    item.Select();
            }

            double minTick = Math.Min(mTick, mDownTick);
            double maxTick = Math.Max(mTick, mDownTick);
            double minNormalized = Math.Min(mNormalized, mDownNormalized);
            double maxNormalized = Math.Max(mNormalized, mDownNormalized);
            foreach (var pointItem in mAutomation.Points)
            {
                double normalized = mScale.ToNormalized(pointItem.Value + mDefaultValue);
                if (pointItem.Pos >= minTick && pointItem.Pos <= maxTick && normalized >= minNormalized && normalized <= maxNormalized)
                    pointItem.Select();
            }

            AutomationRenderer.UpdateAnchorValueInput();
            AutomationRenderer.InvalidateVisual();
        }

        public void Up()
        {
            if (!IsOperating)
                return;

            State = State.None;
            mSelectedItems = null;
            mAutomation = null;
            AutomationRenderer.UpdateAnchorValueInput();
            AutomationRenderer.InvalidateVisual();
        }

        public Rect SelectionRect()
        {
            if (mAutomation == null)
                return new Rect();

            double minTick = Math.Min(mTick, mDownTick);
            double maxTick = Math.Max(mTick, mDownTick);
            double left = AutomationRenderer.TickAxis.Tick2X(mAutomation.Part.Pos.Value + minTick);
            double right = AutomationRenderer.TickAxis.Tick2X(mAutomation.Part.Pos.Value + maxTick);
            double top = AutomationRenderer.NormalizedToY(Math.Max(mNormalized, mDownNormalized));
            double bottom = AutomationRenderer.NormalizedToY(Math.Min(mNormalized, mDownNormalized));
            return new Rect(left, top, right - left, bottom - top);
        }

        IAutomation? mAutomation;
        IReadOnlyCollection<AnchorPoint>? mSelectedItems;
        SDK.INormalizedScale mScale = null!;
        double mDefaultValue;
        double mDownTick;
        double mDownNormalized;
        double mTick;
        double mNormalized;
    }

    readonly AnchorSelectOperation mAnchorSelectOperation;

    class AnchorDeleteOperation(AutomationRenderer automationRenderer) : Operation(automationRenderer)
    {
        [MemberNotNullWhen(true, nameof(mAutomation))]
        public bool IsOperating => mAutomation != null && State == State.AnchorDeleting;

        public void Down(double x)
        {
            if (IsOperating)
                return;

            if (!AutomationRenderer.TryGetActiveAutomation(out mAutomation, out _, false))
                return;

            State = State.AnchorDeleting;
            AutomationRenderer.Part!.BeginMergeDirty();
            mHead = AutomationRenderer.Part.Head;
            double tick = AutomationRenderer.TickAxis.X2Tick(x) - mAutomation.Part.Pos.Value;
            mStart = tick;
            mEnd = tick;
            mAutomation.DeletePoints(mStart, mEnd);
            AutomationRenderer.UpdateAnchorValueInput();
        }

        public void Move(double x)
        {
            if (!IsOperating)
                return;

            mAutomation.DiscardTo(mHead);
            double tick = AutomationRenderer.TickAxis.X2Tick(x) - mAutomation.Part.Pos.Value;
            mStart = Math.Min(mStart, tick);
            mEnd = Math.Max(mEnd, tick);
            mAutomation.DeletePoints(mStart, mEnd);
            AutomationRenderer.UpdateAnchorValueInput();
        }

        public void Up()
        {
            if (!IsOperating)
                return;

            if (AutomationRenderer.Part == null)
                return;

            mAutomation.DiscardTo(mHead);
            mAutomation.DeletePoints(mStart, mEnd);
            AutomationRenderer.Part.EndMergeDirty();
            mAutomation.Commit();
            mAutomation = null;
            State = State.None;
            AutomationRenderer.UpdateAnchorValueInput();
            AutomationRenderer.InvalidateVisual();
        }

        IAutomation? mAutomation = null;
        double mStart;
        double mEnd;
        Head mHead;
    }

    readonly AnchorDeleteOperation mAnchorDeleteOperation;

    class AnchorMoveOperation(AutomationRenderer automationRenderer) : Operation(automationRenderer)
    {
        public void Down(Avalonia.Point point, bool ctrl, IAutomation automation, AnchorPoint anchor, SDK.INormalizedScale scale, bool keepChangeWithoutMove = false)
        {
            if (AutomationRenderer.Part == null)
                return;

            mAutomation = automation;
            mAnchor = anchor;
            mCtrl = ctrl;
            mIsSelected = anchor.IsSelected;
            mKeepChangeWithoutMove = keepChangeWithoutMove;
            mScale = scale;
            if (!mCtrl && !mIsSelected)
            {
                mAutomation.Points.DeselectAllItems();
            }
            anchor.Select();

            State = State.AnchorMoving;
            AutomationRenderer.Part.BeginMergeDirty();
            mHead = AutomationRenderer.Part.Head;
            mXOffset = point.X - AutomationRenderer.TickAxis.Tick2X(AutomationRenderer.Part.Pos.Value + anchor.Pos);
            mYOffset = point.Y - AutomationRenderer.ValueToY(anchor.Value + automation.DefaultValue.Value, mScale);
            AutomationRenderer.UpdateAnchorValueInput();
            AutomationRenderer.InvalidateVisual();
        }

        public void Move(Avalonia.Point point)
        {
            var part = AutomationRenderer.Part;
            if (part == null || mAutomation == null || mAnchor == null)
                return;

            double pos = AutomationRenderer.TickAxis.X2Tick(point.X - mXOffset) - part.Pos.Value;
            double posOffset = pos - mAnchor.Pos;
            double value = AutomationRenderer.YToValue(point.Y - mYOffset, mScale);
            double valueOffset = value - (mAnchor.Value + mAutomation.DefaultValue.Value);

            mMoved = true;
            part.DiscardTo(mHead);
            mAutomation.MoveSelectedPoints(posOffset, valueOffset);
            AutomationRenderer.UpdateAnchorValueInput();
        }

        public void Up()
        {
            State = State.None;

            if (mAnchor == null || mAutomation == null)
                return;

            if (AutomationRenderer.Part == null)
                return;

            AutomationRenderer.Part.EndMergeDirty();
            if (mMoved || mKeepChangeWithoutMove)
            {
                AutomationRenderer.Part.Commit();
            }
            else
            {
                AutomationRenderer.Part.Discard();
                if (mCtrl)
                {
                    if (mIsSelected)
                    {
                        mAnchor.Inselect();
                    }
                }
                else
                {
                    mAutomation.Points.DeselectAllItems();
                    mAnchor.Select();
                }
            }

            mMoved = false;
            mKeepChangeWithoutMove = false;
            mAutomation = null;
            mAnchor = null;
            AutomationRenderer.UpdateAnchorValueInput();
            AutomationRenderer.InvalidateVisual();
        }

        IAutomation? mAutomation;
        AnchorPoint? mAnchor;
        bool mCtrl;
        bool mIsSelected;
        bool mMoved = false;
        bool mKeepChangeWithoutMove = false;
        double mXOffset;
        double mYOffset;
        SDK.INormalizedScale mScale = null!;
        Head mHead;
    }

    readonly AnchorMoveOperation mAnchorMoveOperation;

    class VibratoAmplitudeOperation(AutomationRenderer automationRenderer) : Operation(automationRenderer)
    {
        public void Down(double y, Vibrato downVibrato)
        {
            if (AutomationRenderer.Part == null)
                return;

            if (!downVibrato.IsSelected)
            {
                AutomationRenderer.Part.Vibratos.DeselectAllItems();
                downVibrato.Select();
            }

            var vibratos = AutomationRenderer.Part.Vibratos.AllSelectedItems();
            if (vibratos.IsEmpty())
                return;

            var automationKey = AutomationRenderer.mDependency.ActiveAutomation;
            // vibrato 振幅调节：voice / effect、连续 / **分段**皆可（振幅表按 key 存、与形态无关，见 Vibrato.GetAmplitude）。
            // 分段轨上偏移只作用于有值段（NaN 段无基线可叠，见 GetFinalAutomationValues），关联本身不受限。
            if (automationKey == null)
                return;

            if (!AutomationRenderer.Part.TryGetAutomationConfig(automationKey.Value, out var config))
                return;

            State = State.VibratoAmplitudeAdjusting;
            AutomationRenderer.Part.BeginMergeDirty();
            mVibratos = vibratos;
            mKey = automationKey.Value;
            foreach (var vibrato in mVibratos)
            {
                if (!vibrato.IsAssociated(mKey))
                    vibrato.SetAmplitude(mKey, 0);

                // 落笔即把覆盖区的**空隙**固定成模型输出：颤音只作用于有值段，不先填基线就是拖了没反应。
                // 只填空隙、绝不覆盖用户已画的值；无配对回显 / 连续轨 / 无空隙时是 no-op（见 SynthesisLock.LockSynthesizedParameterGaps）。
                AutomationRenderer.Part.LockSynthesizedParameterGaps(mKey, vibrato.GlobalStartPos(), vibrato.GlobalEndPos());
            }
            // mHead 在关联 + 固定之后取：拖动期的 DiscardTo(mHead) 只回退幅度调整，不会撤掉这两步。
            mHead = AutomationRenderer.Part.Head;
            mMin = config.MinValue;
            mMax = config.MaxValue;
            mValue = ValueAt(y);
        }

        public void Move(double y)
        {
            if (AutomationRenderer.Part == null)
                return;

            if (mVibratos == null)
                return;

            AutomationRenderer.Part.DiscardTo(mHead);
            double value = ValueAt(y);
            double offset = value - mValue;
            foreach (var vibrato in mVibratos)
            {
                vibrato.SetAmplitude(mKey, vibrato.GetAmplitude(mKey) + offset);
            }
        }

        public void Up()
        {
            if (AutomationRenderer.Part == null)
                return;

            State = State.None;
            var head = AutomationRenderer.Part.Head;
            AutomationRenderer.Part.EndMergeDirty();
            if (head == mHead)
            {
                AutomationRenderer.Part.Discard();
            }
            else
            {
                AutomationRenderer.Part.Commit();
            }
            mVibratos = null;
        }

        double ValueAt(double y)
        {
            return mMax - (y / AutomationRenderer.Bounds.Height) * (mMax - mMin);
        }

        IReadOnlyCollection<Vibrato>? mVibratos;
        AutomationKey mKey;
        double mValue;
        double mMax;
        double mMin;
        Head mHead;
    }

    readonly VibratoAmplitudeOperation mVibratoAmplitudeOperation;
    readonly SynthesizedParameterLockOperation mSynthesizedParameterLockOperation;

    enum State
    {
        None,
        Drawing,
        Clearing,
        AnchorSelecting,
        AnchorDeleting,
        AnchorMoving,
        VibratoAmplitudeAdjusting,
        RegionSelecting,
        NoteLaneDrawing,
        NoteLaneClearing,
        SynthesizedParameterLocking,
    }

    State mState = State.None;
    IDisposable? mOperationToken;

    // 同钢琴窗音符区：操作途中 part 被换掉 / 关掉，在换掉之前把这次操作收在旧 part 上。
    void AbortOperation()
    {
        if (mState == State.None)
            return;
        // 按捕获丢失处理：立刻补发抬起，各操作照常收尾（提交、清掉自己的状态）——此刻 Part 还是旧的，收尾落在旧 part 上。
        // 只撤命令不走抬起的话，各操作自己记的状态（画到一半的笔画……）会带进下一次手势。
        FinishPressedButtons();
        if (mState == State.None)
            return;
        // 兜底：没有按着的键却还在操作（不该发生）——撤掉未提交改动、回到空闲。
        Part?.Discard();
        SetState(State.None);
    }

    // 同钢琴窗音符区：状态机离开 None 即登记一次进行中的操作，回到 None 时结束（见 IDataObject.BeginOperation）。
    void SetState(State value)
    {
        mState = value;
        if (value == State.None)
        {
            mOperationToken?.Dispose();
            mOperationToken = null;
        }
        else
        {
            mOperationToken ??= Part?.BeginOperation();
        }
    }

    // 主键按下点 + 点击判定阈值：抬起时位移 ≤ 阈值即视为"点击(未拖)"，用于清空范围选区。镜像音符区 PianoScrollViewOperation。
    Avalonia.Point mPrimaryDownPos;
    const double ClickThreshold = 4;
}
