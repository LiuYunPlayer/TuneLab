using Avalonia.Input;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using TuneLab.Animation;
using TuneLab.Data;
using TuneLab.GUI;
using TuneLab.SDK;
using Avalonia.Media;
using TuneLab.GUI.Input;
using TuneLab.GUI.Components;
using Avalonia;
using TuneLab.Foundation;
using TuneLab.Utils;
using Avalonia.Controls;
using TuneLab.I18N;
using Avalonia.Threading;

using Point = Avalonia.Point;
using Color = Avalonia.Media.Color;
using Rect = Avalonia.Rect;
using Size = Avalonia.Size;

namespace TuneLab.UI;

internal partial class AutomationRenderer : View
{
    public TickAxis TickAxis => mDependency.TickAxis;
    // 面板背后那块音符区的音高轴（时间轴画布的纵轴取它，见 CanvasPitchAxis）。
    public PitchAxis PianoPitchAxis => mDependency.PianoScrollView.PitchAxis;
    public IMidiPart? Part => mDependency.PartHolder.Value;
    public bool IsOperating => mState != State.None;
    // 当前活动（可编辑）轨：范围选区菜单在参数区弹出时据此定位固定目标（见 PianoScrollView.OpenRegionMenu）。
    public AutomationKey? ActiveAutomation => mDependency.ActiveAutomation;

    // 画任意分段曲线（锚点工具的连线预览用）：逐像素采样、NaN 处断开，与 OnRender 里的 DrawPiecewise 同口径，
    // 但不依赖那边的闭包变量，故 Item.Render 可直接调。
    public void DrawPiecewiseCurve(DrawingContext context, IPiecewiseAutomation automation, INormalizedScale scale, Color color, double width = 1)
    {
        if (Part == null)
            return;

        int n = (int)Math.Ceiling(Bounds.Width);
        if (n <= 0)
            return;

        double pos = Part.Pos.Value;
        var ticks = new double[n];
        for (int i = 0; i < n; i++)
            ticks[i] = TickAxis.X2Tick(i) - pos;

        double[] values = automation.GetValues(ticks);
        var run = new List<Point>();
        void Flush()
        {
            if (run.Count >= 2)
                context.DrawCurve(run.ToArray(), color, width);
            run.Clear();
        }
        for (int i = 0; i < n; i++)
        {
            if (double.IsNaN(values[i]))
                Flush();
            else
                run.Add(new Point(i, ValueToY(scale.Project(values[i]), scale)));
        }
        Flush();
    }

    public interface IDependency
    {
        event Action? ActiveAutomationChanged;
        event Action? VisibleAutomationChanged;
        // 合成参数回显轨显隐变化（只读轨集合，独立于可编辑轨的 Visible/Active 机制）。
        event Action? SynthesizedParameterVisibilityChanged;
        IHolder<IMidiPart> PartHolder { get; }
        PianoScrollView PianoScrollView { get; }
        TickAxis TickAxis { get; }
        AutomationKey? ActiveAutomation { get; }
        bool IsAutomationVisible(AutomationKey automation);
        IReadOnlyList<AutomationKey> VisibleAutomations { get; }
        // 回显轨声明（按 AutomationKey 分源：voice / 各 effect，只读）：曲线数据经 Part 按同一批 key 承载。
        IReadOnlyOrderedMap<AutomationKey, AutomationConfigEntry> SynthesizedParameterConfigs { get; }
        bool IsSynthesizedParameterVisible(AutomationKey key);
        INotifiableProperty<PianoTool> PianoTool { get; }
    }

    public AutomationRenderer(IDependency dependency)
    {
        mDependency = dependency;

        mMiddleDragOperation = new(this);
        mRegionSelectionOperation = new(this);
        mDrawOperation = new(this);
        mClearOperation = new(this);
        mAnchorSelectOperation = new(this);
        mAnchorDeleteOperation = new(this);
        mAnchorMoveOperation = new(this);
        mVibratoAmplitudeOperation = new(this);
        mSynthesizedParameterLockOperation = new(this);

        mPiecewiseDrawOperation = new(this);
        mPiecewiseClearOperation = new(this);
        mNoteLaneDrawOperation = new(this);
        mNoteLaneClearOperation = new(this);
        mPhonemeLaneDrawOperation = new(this);
        mPhonemeLaneClearOperation = new(this);
        mPiecewiseAnchorDeleteOperation = new(this);
        mPiecewiseAnchorMoveOperation = new(this);
        mPiecewiseAnchorSelectOperation = new(this);

        mAnchorValueInput = new()
        {
            IsVisible = false,
            Width = AnchorValueInputWidth,
            Height = AnchorValueInputHeight,
            Padding = new(0),
            FontFamily = Assets.SegoeUI,
            FontSize = 12,
            CornerRadius = new(4),
            HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center,
            Background = Style.BACK.ToBrush(),
            Foreground = Style.LIGHT_WHITE.ToBrush(),
        };
        mAnchorValueInput.EndInput.Subscribe(OnAnchorValueInputEndInput, s);
        // 数值框随锚点选中常驻、获得焦点不等于在改：用户真的键入了才登记一次进行中的操作（见 IDataObject.BeginOperation），
        // 提交 / 放弃后结束。
        mAnchorValueInput.TextChanged.Subscribe(() => mAnchorValueOperation ??= Part?.BeginOperation(), s);
        mAnchorValueInput.GotFocus += OnAnchorValueInputGotFocus;
        mAnchorValueInput.KeyDown += OnAnchorValueInputKeyDown;
        mAnchorValueInput.PointerPressed += OnAnchorValueInputPointerPressed;
        Children.Add(mAnchorValueInput);

        mDependency.PartHolder.WillModify.Subscribe(AbortOperation, s);   // 换 part 之前：放弃在途操作（见 AbortOperation）
        mDependency.PartHolder.Modified.Subscribe(ClearCanvases, s);   // 画布实例跟 part 走（各 note 的声明、数据都换了）
        mDependency.PartHolder.Modified.Subscribe(InvalidateVisual, s);
        mDependency.PartHolder.When(p => p.Automations.Modified).Subscribe(InvalidateVisual, s);
        // 分段轨数据（voice 级在 part.PiecewiseAutomations、effect 级在各 effect.PiecewiseAutomations）编辑后重绘。
        mDependency.PartHolder.When(p => p.PiecewiseAutomations.Modified).Subscribe(InvalidateVisual, s);
        mDependency.PartHolder.When(p => p.Effects.WhenAny(effect => effect.PiecewiseAutomations.Modified)).Subscribe(InvalidateVisual, s);
        // effect 自动化数据在各 effect.Automations 里，编辑它不会触发 part.Automations.Modified，需单独订阅（否则拖动不重绘）。
        mDependency.PartHolder.When(p => p.Effects.WhenAny(effect => effect.Automations.Modified)).Subscribe(InvalidateVisual, s);
        // 自动化默认值经侧栏滑条拖动：走 DefaultValue 的 merge notify，拖动期只发 canIgnore 中间态、结果态松手才发，
        // 故上面订结果态（默认脸）的重绘拖动中不触发。这里另订全量脸只做重绘，使曲线基线随默认值拖动实时移动（voice + effect 两源）。
        mDependency.PartHolder.When(p => p.Automations.Modified.AsEverytime()).Subscribe(_ => InvalidateVisual(), s);
        mDependency.PartHolder.When(p => p.Effects.WhenAny(effect => effect.Automations.Modified.AsEverytime())).Subscribe(_ => InvalidateVisual(), s);
        // 合成状态/产物更新（插件在合成过程中逐步填入回显曲线，经 StatusChanged 通知）→ 重绘，
        // 否则参数区的合成参数回显要等下次鼠标事件等其它失效源才刷新（滞后）。
        mDependency.PartHolder.When(p => p.SynthesisStatusChanged).Subscribe(InvalidateVisual, s);
        // 属性 lane（钉选 note/phoneme 属性）随 note/音素增删/时值/属性值变重绘；无 lane 时不扰动（note 拖拽是高频路径）。
        // 订全量脸（AsEverytime，中间态也触发）而非仅结果态：钉选属性值在侧栏面板拖动时走 merge notify（拖动期只发 canIgnore
        // 中间态、结果态松手才发），若只订结果态则 lane 值段拖动中不刷、松手才跳。中间态重绘只在有 lane 时才做，仍避让 note 高频拖拽。
        mDependency.PartHolder.When(p => p.Notes.Modified.AsEverytime()).Subscribe(_ =>
        {
            if (Part != null && (Part.NoteLaneConfigs.Count > 0 || Part.PhonemeLaneConfigs.Count > 0))
                InvalidateVisual();
        }, s);
        // phoneme lane 的段几何来自显示音素（合成回填驱动）：回填新音素后段的位置/数量会变，须重绘。
        mDependency.PartHolder.When(p => p.SynthesizedPhonemesChanged).Subscribe(() =>
        {
            if (Part != null && Part.PhonemeLaneConfigs.Count > 0)
                InvalidateVisual();
        }, s);
        mDependency.PartHolder.When(p => p.Vibratos.Modified).Subscribe(InvalidateVisual, s);
        mDependency.PartHolder.When(p => p.Pos.Modified).Subscribe(InvalidateVisual, s);
        mDependency.PartHolder.Modified.Subscribe(UpdateAnchorValueInput, s);
        mDependency.PartHolder.When(p => p.Automations.Modified).Subscribe(UpdateAnchorValueInput, s);
        mDependency.PartHolder.When(p => p.Effects.WhenAny(effect => effect.Automations.Modified)).Subscribe(UpdateAnchorValueInput, s);
        mDependency.PartHolder.When(p => p.Pos.Modified).Subscribe(UpdateAnchorValueInput, s);
        // 条件自动化轨集合随参数 commit 变（轨随值显隐）→ 重绘曲线 + 刷新锚点输入框；
        // 否则轨集合变了但本视图无失效源，要等下次鼠标事件才触发重绘（曲线滞留/慢一拍）。
        mDependency.PartHolder.When(p => p.AutomationConfigsModified).Subscribe(InvalidateVisual, s);
        // 编辑落定后宿主重新询问声明（note / 音素 lane 的形状、画布的声明都可能变）：重画一帧取新的。
        mDependency.PartHolder.When(p => p.DeclarationsInvalidated).Subscribe(_ => InvalidateVisual(), s);
        mDependency.PartHolder.When(p => p.AutomationConfigsModified).Subscribe(UpdateAnchorValueInput, s);
        mDependency.PianoTool.Modified.Subscribe(Update, s);
        mDependency.PianoTool.Modified.Subscribe(UpdateAnchorValueInput, s);
        mDependency.ActiveAutomationChanged += InvalidateVisual;
        mDependency.ActiveAutomationChanged += UpdateAnchorValueInput;
        mDependency.VisibleAutomationChanged += InvalidateVisual;
        mDependency.SynthesizedParameterVisibilityChanged += InvalidateVisual;
        mDependency.TickAxis.AxisChanged += Update;
        mDependency.TickAxis.AxisChanged += UpdateAnchorValueInput;
        mDependency.PianoScrollView.RegionSelectionChanged += InvalidateVisual;   // 范围选区变化（任一区拖/清）→ 参数区重绘同一条 tick 带
        mDependency.PianoScrollView.PitchAxis.AxisChanged += OnPitchAxisChanged;
    }

    // 时间轴画布的纵轴是面板背后那块音符区的音高（CanvasPitchAxis）：钢琴窗纵向滚动 / 缩放后要重画画布。没有画布就不必重画。
    void OnPitchAxisChanged()
    {
        if (mCanvases.Count > 0)
            InvalidateVisual();
    }

    ~AutomationRenderer() => Detach();

    // 退订全部共享事件源。刻度轴、钢琴窗视图、part 都比一块参数面板活得久，它们持有的订阅会让关掉的面板
    // 一直活着、继续收事件——故关掉面板时显式调这里，不能只等终结器（订阅在就轮不到它）。重复调用无害。
    public void Detach()
    {
        s.DisposeAll();
        ClearCanvases();
        mDependency.PianoScrollView.RegionSelectionChanged -= InvalidateVisual;
        mDependency.PianoScrollView.PitchAxis.AxisChanged -= OnPitchAxisChanged;
        mDependency.ActiveAutomationChanged -= InvalidateVisual;
        mDependency.ActiveAutomationChanged -= UpdateAnchorValueInput;
        mDependency.VisibleAutomationChanged -= InvalidateVisual;
        mDependency.SynthesizedParameterVisibilityChanged -= InvalidateVisual;
        mDependency.TickAxis.AxisChanged -= Update;
        mDependency.TickAxis.AxisChanged -= UpdateAnchorValueInput;
        mAnchorValueInput.GotFocus -= OnAnchorValueInputGotFocus;
        mAnchorValueInput.KeyDown -= OnAnchorValueInputKeyDown;
        mAnchorValueInput.PointerPressed -= OnAnchorValueInputPointerPressed;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        UpdateAnchorValueInput(false);
        if (mAnchorValueInput.IsVisible && TryGetAnchorValueInputRect(out var rect))
            mAnchorValueInput.Arrange(rect);
        else
            mAnchorValueInput.Arrange(new Rect());
        ArrangeCanvases();

        return finalSize;
    }

    protected override void OnRender(DrawingContext context)
    {
        BeginCanvasFrame();
        try
        {
            RenderContent(context);
        }
        finally
        {
            EndCanvasFrame();
        }
    }

    // 背景参数（开着小眼睛、不是激活的那条）的不透明度。
    const double BackgroundOpacity = 0.5;

    void RenderContent(DrawingContext context)
    {
        // 面板底色：把面板背后的钢琴窗压暗、透出来。只此一层——背景参数的"淡"另用不透明度做（见下），
        // 不再盖第二层黑，免得压暗背景参数时连带把透视也压黑。0.4375 = 原先两层 25% 叠起来的透视亮度。
        context.FillRectangle(Colors.Black.Opacity(0.4375).ToBrush(), this.Rect());
        if (Part == null)
            return;

        double step = 1;
        int n = (int)Math.Ceiling(Bounds.Width / step);
        if (n <= 0)
            return;

        double[] xs = new double[n];
        for (int i = 0; i < n; i++)
        {
            xs[i] = i * step;
        }

        double pos = Part.Pos.Value;
        var ticks = new double[n];
        for (int i = 0; i < n; i++)
        {
            ticks[i] = TickAxis.X2Tick(xs[i]) - pos;
        }

        double lineWidth = 1;

        // 激活 lane 的值轴口径：各段按各自 note 的声明画，量程未必一样。画激活 lane 时记下第一段的形状、看其余段是否同轴，
        // 上下界标签据此决定——同轴就标这一份，不同轴就不标（标哪一份都会让别的段读错）。
        LaneEntry? activeLaneAxis = null;
        bool activeLaneAxisMixed = false;
        void NoteActiveLaneAxis(LaneEntry shape)
        {
            if (activeLaneAxis is not { } first)
                activeLaneAxis = shape;
            else if (!SameAxis(first, shape))
                activeLaneAxisMixed = true;
        }

        // 按 kind 分派：连续轨画含 vibrato 的最终值（处处有值）；分段轨画分段曲线（段间 NaN，断开不连线）；
        // 属性 lane 画逐 note / 逐音素值段（顶线 + active 时半透明柱）。
        void Draw(AutomationKey automationID, bool isActive)
        {
            if (Part.IsEffectiveNoteLane(automationID))
            {
                if (Part.IsNumberLane(automationID))
                    DrawNoteLane(automationID, isActive);
                else
                    DrawTimelineCanvas(context, automationID, phoneme: false, isActive);
            }
            else if (Part.IsEffectivePhonemeLane(automationID))
            {
                if (Part.IsNumberLane(automationID))
                    DrawPhonemeLane(automationID, isActive);
                else
                    DrawTimelineCanvas(context, automationID, phoneme: true, isActive);
            }
            else if (Part.IsEffectiveTimelineLaneCanvas(automationID))
                DrawTimelineLaneCanvas(context, automationID, isActive);
            else if (Part.IsEffectiveAutomation(automationID))
                DrawContinuous(automationID);
            else if (Part.IsEffectivePiecewiseAutomation(automationID))
            {
                // 二值区间轨（分段 + 退化量程）渲染为满高色带，而非折线（值轴无意义、presence 即开关）。
                if (Part.GetEffectivePiecewiseAutomationConfig(automationID).IsBand())
                    DrawBand(automationID, isActive);
                else
                    DrawPiecewise(automationID);
            }
        }

        // note lane：每个 note 一段——顶部实色横线是值指示（与分段轨的段视觉同族），active 时其下再垫半透明柱，
        // 给块感与 note 对应关系。段区间经 NoteLaneRanges 去重叠；右端再内缩 1px 留缝，相邻 note 不连成墙；
        // 量程与默认值按该 note 自己的声明（没声明这个字段的 note 没有段）；未写过值的 note 画在它的默认值高度。
        void DrawNoteLane(AutomationKey automationID, bool isActive)
        {
            var entry = Part.GetNoteLaneEntry(automationID);
            var color = ColorUtils.ParseOrFallback(entry.Color);
            var lineBrush = color.ToBrush();
            var fillBrush = color.Opacity(0.25).ToBrush();
            double minVisibleTick = TickAxis.MinVisibleTick;
            double maxVisibleTick = TickAxis.MaxVisibleTick;
            double topLineWidth = isActive ? 2 : 1;
            // 重叠的段（乐器 part）先画没选中的、再画选中的：选中的在上，同画布块的叠放与横扫写值的选中优先。
            foreach (bool selectedPass in NoteLaneSelectionPasses)
            foreach (var (note, startTick, endTick) in NoteLaneRanges(Part))
            {
                if (note.IsSelected != selectedPass)
                    continue;

                if (endTick <= minVisibleTick)
                    continue;

                if (startTick >= maxVisibleTick)
                    break;

                if (!Part.TryGetNoteLaneShape(note, automationID.Id, out var shape))
                    continue;

                if (isActive)
                    NoteActiveLaneAxis(shape);

                double left = TickAxis.Tick2X(startTick);
                double right = TickAxis.Tick2X(endTick) - 1;   // 1px 缝
                if (right <= left)
                    right = left + 1;

                // 字段可以在声明树的任何位置（按路径读，见 LanePath）；路径上缺的节点 = 默认值。
                var steps = Part.ResolveNoteLane(note, automationID.Id)!.Steps;
                LanePath.Read(note.Properties, steps, PropertyValue.Create(shape.DefaultValue)).ToDouble(out double value);
                double y = ValueToY(value, shape.Scale);
                if (isActive)
                    context.FillRectangle(fillBrush, new Rect(left, y, right - left, Bounds.Height - y));
                context.FillRectangle(lineBrush, new Rect(left, Math.Max(0, y - topLineWidth / 2), right - left, topLineWidth));
            }
        }

        // phoneme lane：每个显示音素一段，几何走 note.DisplayPhonemes（绝对秒、跨 note 已去重叠——与波形带同口径）。
        // 形状按该 note 对这一 slot 的声明（没声明这个字段的音素没有段）。
        // 值只在钉死音素上存在（经 HasProperties 闸门读、不触发 lazy 物化）；合成音素画默认值高度。
        // 邻接未解析的 note 其 DisplayPhonemes 为空 → 暂无段，合成回填后经订阅重绘补上。
        void DrawPhonemeLane(AutomationKey automationID, bool isActive)
        {
            var entry = Part.GetPhonemeLaneEntry(automationID);
            if (!entry.Resolved)
                return;   // 未解析占位（合成音素未产出）：tab 在场但无段可画、量程未知

            var color = ColorUtils.ParseOrFallback(entry.Color);
            var lineBrush = color.ToBrush();
            var fillBrush = color.Opacity(0.25).ToBrush();
            var tempoManager = Part.TempoManager;
            double minVisibleSec = tempoManager.GetTime(Math.Max(0, TickAxis.MinVisibleTick));
            double maxVisibleSec = tempoManager.GetTime(Math.Max(0, TickAxis.MaxVisibleTick));
            double topLineWidth = isActive ? 2 : 1;
            foreach (var note in Part.Notes)
            {
                // 音素段可越出 note 几何（前置辅音前伸 / 元音向满末充填），note 级过滤只做右侧宽松截断、逐段精筛。
                if (note.StartTime > maxVisibleSec + LeadExtensionSlack)
                    break;

                var phonemes = note.DisplayPhonemes;
                if (phonemes.Count == 0 || phonemes[^1].EndTime <= minVisibleSec)
                    continue;

                bool pinned = note.Phonemes.Count > 0;
                for (int i = 0; i < phonemes.Count; i++)
                {
                    var phoneme = phonemes[i];
                    if (phoneme.EndTime <= minVisibleSec || phoneme.StartTime >= maxVisibleSec)
                        continue;

                    if (!Part.TryGetPhonemeLaneShape(note, i, automationID.Id, out var shape))
                        continue;

                    if (isActive)
                        NoteActiveLaneAxis(shape);

                    double left = TickAxis.Tick2X(tempoManager.GetTick(phoneme.StartTime));
                    double right = TickAxis.Tick2X(tempoManager.GetTick(phoneme.EndTime)) - 1;   // 1px 缝
                    if (right <= left)
                        right = left + 1;

                    double value = shape.DefaultValue;
                    if (pinned && i < note.Phonemes.Count && note.Phonemes[i].HasProperties)
                        LanePath.Read(note.Phonemes[i].Properties, Part.ResolvePhonemeLane(note, i, automationID.Id)!.Steps, PropertyValue.Create(shape.DefaultValue)).ToDouble(out value);
                    double y = ValueToY(value, shape.Scale);
                    if (isActive)
                        context.FillRectangle(fillBrush, new Rect(left, y, right - left, Bounds.Height - y));
                    context.FillRectangle(lineBrush, new Rect(left, Math.Max(0, y - topLineWidth / 2), right - left, topLineWidth));
                }
            }
        }

        void DrawContinuous(AutomationKey automationID)
        {
            var config = Part.GetEffectiveAutomationConfig(automationID);

            double[] values = Part.GetFinalAutomationValues(ticks, automationID);

            // 采样值过标度投影（离散轨落格 ⇒ 曲线呈阶梯，与插件读到的量化值一致；线性轨仅钳位、无视觉改变）。
            var points = new Point[n];
            for (int i = 0; i < n; i++)
            {
                points[i] = new(xs[i], ValueToY(config.Scale.Project(values[i]), config.Scale));
            }

            context.DrawCurve(points, ColorUtils.ParseOrFallback(config.Color), lineWidth);
        }

        void DrawPiecewise(AutomationKey automationID)
        {
            var config = Part.GetEffectivePiecewiseAutomationConfig(automationID);

            // 已画的可编辑曲线（数据对象按需创建——未编辑过则无数据、只画回显）。段间取值 NaN → 断开。
            // 画**最终值**（含该轨 vibrato 偏移，只在有值段内叠加）：与连续轨一致，所见即插件读到的值。
            var data = Part.GetEffectivePiecewiseAutomation(automationID);
            if (data != null)
            {
                double[] values = Part.GetFinalAutomationValues(ticks, automationID);
                var ys = new double[n];
                for (int i = 0; i < n; i++)
                    ys[i] = double.IsNaN(values[i]) ? double.NaN : ValueToY(config.Scale.Project(values[i]), config.Scale);
                DrawBrokenCurve(ys, ColorUtils.ParseOrFallback(config.Color), lineWidth);
            }
        }

        // 二值区间色带：对每段"开"区间（分段轨 presence，逐像素采样非 NaN 的连续段）填满高色块，不画曲线。
        // 值轴被旁路（min==max，无高度概念）——区间边界即段的锚点跨度，由用户精确拖出。active 加深不透明度。
        void DrawBand(AutomationKey automationID, bool isActive)
        {
            var config = Part.GetEffectivePiecewiseAutomationConfig(automationID);
            var data = Part.GetEffectivePiecewiseAutomation(automationID);
            if (data == null)
                return;

            var fillBrush = ColorUtils.ParseOrFallback(config.Color).Opacity(isActive ? 0.42 : 0.22).ToBrush();
            double[] values = data.GetValues(ticks);
            int runStart = -1;
            void Flush(int endExclusive)
            {
                if (runStart < 0)
                    return;
                double left = xs[runStart];
                double right = xs[endExclusive - 1] + step;   // 每个采样覆盖 step 宽
                context.FillRectangle(fillBrush, new Rect(left, 0, right - left, Bounds.Height));
                runStart = -1;
            }
            for (int i = 0; i < n; i++)
            {
                if (double.IsNaN(values[i]))
                    Flush(i);
                else if (runStart < 0)
                    runStart = i;
            }
            Flush(n);
        }

        // 在 NaN 处断开的折线：把连续非 NaN 段各自成段绘制（分段轨段间空、跨段不连线）。
        void DrawBrokenCurve(double[] ys, Color color, double width)
        {
            var run = new List<Point>();
            void Flush()
            {
                if (run.Count >= 2)
                    context.DrawCurve(run.ToArray(), color, width);
                run.Clear();
            }
            for (int i = 0; i < n; i++)
            {
                if (double.IsNaN(ys[i]))
                    Flush();
                else
                    run.Add(new Point(xs[i], ys[i]));
            }
            Flush();
        }

        var activeAutomation = mDependency.ActiveAutomation;
        // 开着小眼睛的（不是激活的那条）是背景，整组按半透明画（一个不透明度层，组内重叠处不会叠深）：曲线 / 数值 lane
        // 不接收事件；画布是一摞里的层，照常接收事件，只是和背景曲线一样由宿主统一调淡（插件借 IsBackground 决定画哪些，
        // 不用自己定"多淡"）。用不透明度而不是盖黑：背景参数淡下去，面板背后钢琴窗的透视不受影响。
        // 叠放（自下而上）：先曲线类、后画布类；每类里越局部越在上——part 级（自动化曲线 / 时间轴 lane 画布）→ note 级 → 音素级，
        // 铺满整块的垫底，只占自己那段的放上面，两者都看得见、点得到；同一级按开启的先后（后开的在上）。
        // 画布的命中顺序跟着这里画的顺序走。激活的那条最后画、在最上（见 canvas-stacking.md）。
        // Avalonia 的 PushOpacity 默认只把透明度乘到每一笔上（不开图层），元素之间原本盖住的地方会透出来；
        // RequiresFullOpacityHandling 让它开一个图层、整组画完再按透明度合成。
        using (context.PushRenderOptions(new RenderOptions { RequiresFullOpacityHandling = true }))
        using (context.PushOpacity(BackgroundOpacity))
        {
            var part = Part;   // 开头已判过非空
            int Rank(AutomationKey key) => (part.IsCanvasParameter(key) ? 3 : 0)
                + (part.IsEffectivePhonemeLane(key) ? 2 : part.IsEffectiveNoteLane(key) ? 1 : 0);
            var background = mDependency.VisibleAutomations
                .Where(automation => automation != activeAutomation && mDependency.IsAutomationVisible(automation))
                .OrderBy(Rank);   // 稳定排序：同一级保持开启的先后
            foreach (var automation in background)
                Draw(automation, false);
        }

        // 合成参数回显轨（只读）：在可编辑轨之上、活动轨之下绘制为半透明积分面积。可独立显隐（标题栏管控）。
        DrawSynthesizedParameters(context);

        DrawRegionSelection(context);

        if (activeAutomation == null)
            return;

        var active = activeAutomation.Value;
        // 时间轴 lane 画布：整块由插件画，没有值轴、颤音叠加与上下界标签。
        if (Part.IsEffectiveTimelineLaneCanvas(active))
        {
            Draw(active, true);
            return;
        }
        bool activeContinuous = Part.IsEffectiveAutomation(active);
        bool activePiecewise = !activeContinuous && Part.IsEffectivePiecewiseAutomation(active);
        bool activeNoteLane = Part.IsEffectiveNoteLane(active);
        bool activePhonemeLane = Part.IsEffectivePhonemeLane(active);
        if (!activeContinuous && !activePiecewise && !activeNoteLane && !activePhonemeLane)
            return;

        double minVisibleTick = TickAxis.MinVisibleTick;
        double maxVisibleTick = TickAxis.MaxVisibleTick;
        // 值轴与显示口径按来源取：automation 走 config、属性 lane 走 entry——两者同带标度与 Min/MaxLabel 描述文本
        //（lane 的 label 来自 SliderConfig 声明，与滑条两端显示同源）。
        SDK.INormalizedScale scale;
        SDK.INumberFormat? numberFormat;
        string? minLabel, maxLabel;
        string colorStr;
        bool boundsKnown = true;
        if (activeNoteLane || activePhonemeLane)
        {
            var entry = activeNoteLane ? Part.GetNoteLaneEntry(active) : Part.GetPhonemeLaneEntry(active);
            scale = entry.Scale;
            numberFormat = entry.Format;
            minLabel = entry.MinLabel;
            maxLabel = entry.MaxLabel;
            colorStr = entry.Color;
            boundsKnown = entry.Resolved && entry.IsNumber;   // 未解析占位：量程未知；时间轴画布没有值轴——都不显上下界
        }
        else
        {
            var config = activeContinuous
                ? Part.GetEffectiveAutomationConfig(active)
                : Part.GetEffectivePiecewiseAutomationConfig(active);
            scale = config.Scale;
            numberFormat = config.Format;
            minLabel = config.MinLabel;
            maxLabel = config.MaxLabel;
            colorStr = config.Color;
        }

        // 二值区间轨无值轴：跳过上下界标签（min==max 两端同值、显示无意义）。
        bool activeBand = activePiecewise && Part.GetEffectivePiecewiseAutomationConfig(active).IsBand();

        // 活动分段轨在给定全局 tick 区间内是否有任何值（= 有锚点组与之相交）。用于颤音"此处不生效"提示。
        bool HasAnyValueIn(double globalStart, double globalEnd)
        {
            var data = Part.GetEffectivePiecewiseAutomation(active);
            if (data == null)
                return false;

            double relStart = globalStart - pos;
            double relEnd = globalEnd - pos;
            foreach (var group in data.AnchorGroups)
            {
                if (group.End <= relStart)
                    continue;

                if (group.Start >= relEnd)
                    break;

                return true;
            }
            return false;
        }

        // vibrato 叠加层与"拖拽关联颤音"提示：连续轨与**分段轨**皆可关联颤音（振幅表按 key 存、与形态无关）。
        // 主曲线画含 vibrato 的终值，这里在颤音覆盖区叠画不含 vibrato 的基线（半透明 ghost）。
        // 分段轨的 ghost 在无值段断开——**这本身就是"此处颤音不生效"的可见化**：颤音只作用于有值段
        //（NaN 段无基线可叠，见 GetFinalAutomationValues），没有 ghost 就是没有东西可叠。
        // band 轨（退化量程）值轴无意义，ghost 与关联都无从表达，排除在外。
        if (activeContinuous || (activePiecewise && !activeBand))
        {
            foreach (var vibrato in Part.Vibratos)
            {
                if (vibrato.GlobalEndPos() <= minVisibleTick)
                    continue;

                if (vibrato.GlobalStartPos() >= maxVisibleTick)
                    break;

                double startX = TickAxis.Tick2X(vibrato.GlobalStartPos());
                double endX = TickAxis.Tick2X(vibrato.GlobalEndPos());
                double[] vxs = new double[(int)(endX - startX) + 1];
                for (int i = 0; i < vxs.Length; i++)
                {
                    vxs[i] = startX + i;
                }

                var vticks = new double[vxs.Length];
                for (int i = 0; i < vxs.Length; i++)
                {
                    vticks[i] = TickAxis.X2Tick(vxs[i]) - pos;
                }

                double[] values = Part.GetEffectiveAutomationValues(vticks, active);

                // 逐段画：分段轨在 NaN 处断开（连续轨处处有值、等价于一条整线）。
                var ghostColor = ColorUtils.ParseOrFallback(colorStr).Opacity(0.5);
                var run = new List<Point>();
                void FlushGhost()
                {
                    if (run.Count >= 2)
                        context.DrawCurve(run.ToArray(), ghostColor, lineWidth);
                    run.Clear();
                }
                for (int i = 0; i < vxs.Length; i++)
                {
                    if (double.IsNaN(values[i]))
                        FlushGhost();
                    else
                        run.Add(new(vxs[i], ValueToY(scale.Project(values[i]), scale)));
                }
                FlushGhost();
            }

            if (IsHover && ItemAt(MousePosition) is VibratoItem vibratoItem)
            {
                var vibrato = vibratoItem.Vibrato;
                double x = TickAxis.Tick2X(vibrato.GlobalStartPos() + vibrato.Dur / 2);
                if (!vibrato.IsAssociated(active))
                {
                    context.DrawString("Drag to associate the vibrato".Tr(this), new Point(x, 8), Brushes.White, 12, Alignment.CenterTop);
                }
                else if (activePiecewise && !HasAnyValueIn(vibrato.GlobalStartPos(), vibrato.GlobalEndPos()))
                {
                    // 已关联但该轨在颤音覆盖区内整段无值：颤音无处可叠，明说而不是静默无效
                    //（替代路径：用固定笔刷把模型输出刷成已画值，见 SynthesisLock）。
                    context.DrawString("No value here, vibrato has no effect".Tr(this), new Point(x, 8), Brushes.White, 12, Alignment.CenterTop);
                }
            }
        }

        lineWidth = 2;
        Draw(active, true);

        if (mAnchorSelectOperation.IsOperating || mPiecewiseAnchorSelectOperation.IsOperating)
        {
            var rect = mAnchorSelectOperation.IsOperating ? mAnchorSelectOperation.SelectionRect() : mPiecewiseAnchorSelectOperation.SelectionRect();
            var selectionColor = GUI.Style.HIGH_LIGHT;
            context.DrawRectangle(selectionColor.Opacity(0.25).ToBrush(), new Pen(selectionColor.ToUInt32()), rect);
        }

        // 属性 lane 的上下界跟着画出来的段走（各段按各自 note 的声明）：段同轴就标那一份，不同轴就不标；视口里没有段时退回 lane 条目。
        if ((activeNoteLane || activePhonemeLane) && boundsKnown)
        {
            if (activeLaneAxisMixed)
                boundsKnown = false;
            else if (activeLaneAxis is { } axis)
            {
                scale = axis.Scale;
                numberFormat = axis.Format;
                minLabel = axis.MinLabel;
                maxLabel = axis.MaxLabel;
            }
        }

        // 上下界处显示：优先用描述文本（MaxLabel/MinLabel，插件自译），否则按 Format 格式化数值（缺省两位小数带符号）。
        // band 轨无值轴、跳过。
        if (boundsKnown && !activeBand)
        {
            context.DrawString(maxLabel ?? BoundText(scale.ToValue(1), numberFormat), new Point(8, 12), Style.LIGHT_WHITE.ToBrush(), 12, Alignment.LeftCenter);
            context.DrawString(minLabel ?? BoundText(scale.ToValue(0), numberFormat), new Point(8, Bounds.Height - 12), Style.LIGHT_WHITE.ToBrush(), 12, Alignment.LeftCenter);
        }
    }

    // 上下界标签读出来一样 = 同轴（量程与标签逐字比；标度的中间形状比不了，以两端为准）。
    static bool SameAxis(LaneEntry a, LaneEntry b)
        => a.MinValue == b.MinValue && a.MaxValue == b.MaxValue
            && (a.MinLabel ?? BoundText(a.MinValue, a.Format)) == (b.MinLabel ?? BoundText(b.MinValue, b.Format))
            && (a.MaxLabel ?? BoundText(a.MaxValue, a.Format)) == (b.MaxLabel ?? BoundText(b.MaxValue, b.Format));

    static string BoundText(double value, SDK.INumberFormat? format) => format is { } f ? f.Format(value) : value.ToString("+0.00;-0.00");

    // 合成参数回显轨（只读，voice 级一等轨）：遍历声明的回显轨，对每条可见轨用 Part.SynthesizedParameters
    // 的同名曲线绘制为半透明积分面积（曲线与底部基线围成的填充区），用各自 config 色——区别于可编辑轨的细线。
    // 显隐由宿主标题栏管控（不入分源 tabbar）；回显恒只读、不可编辑。effect 无参数回显（输出仅音频）。
    void DrawSynthesizedParameters(DrawingContext context)
    {
        if (Part == null)
            return;

        foreach (var kvp in mDependency.SynthesizedParameterConfigs)
        {
            AutomationKey key = kvp.Key;
            if (!mDependency.IsSynthesizedParameterVisible(key))
                continue;

            // 按源取曲线数据：effect 走该 effect 的聚合回显，voice 走 part 自身回显。
            var data = key.IsEffect
                ? (key.EffectIndex < Part.Effects.Count ? Part.GetEffectSynthesizedParameters(Part.Effects[key.EffectIndex]) : null)
                : Part.SynthesizedParameters;
            if (data == null || !data.TryGetValue(key.Id, out var parameter))
                continue;

            var config = kvp.Value.Config;
            DrawSynthesizedParameterArea(context, parameter.Segments, config.Scale, ColorUtils.ParseOrFallback(config.Color));
        }
    }

    // 一条回显轨：各分段（按段交付，段间空、跨段不连线）各自绘制为独立填充面积（仅面积、无描边）。
    void DrawSynthesizedParameterArea(DrawingContext context, IReadOnlyList<IReadOnlyList<Foundation.Point>> segments, SDK.INormalizedScale scale, Color color)
    {
        var tempoManager = Part!.TempoManager;
        double minVisibleTick = TickAxis.MinVisibleTick;
        double maxVisibleTick = TickAxis.MaxVisibleTick;
        var fillBrush = color.Opacity(0.25).ToBrush();
        double baselineY = Bounds.Height;

        foreach (var segment in segments)
        {
            if (segment.Count == 0)
                continue;

            double startTime = segment[0].X;
            double endTime = segment[segment.Count - 1].X;
            double startTick = tempoManager.GetTick(startTime);
            double endTick = tempoManager.GetTick(endTime);
            if (endTick < minVisibleTick)
                continue;

            if (startTick > maxVisibleTick)
                break;

            int startX = (int)Math.Floor(TickAxis.Tick2X(Math.Max(startTick, minVisibleTick)));
            int endX = (int)Math.Ceiling(TickAxis.Tick2X(Math.Min(endTick, maxVisibleTick)));
            int count = endX - startX + 1;
            if (count <= 0)
                continue;

            var times = new double[count];
            for (int i = 0; i < count; i++)
                times[i] = tempoManager.GetTime(TickAxis.X2Tick(i + startX));

            var ys = segment.LinearInterpolation(times);
            var points = new Point[count];
            for (int i = 0; i < count; i++)
                points[i] = new(i + startX, ValueToY(scale.Project(ys[i]), scale));

            context.FillCurveArea(points, baselineY, fillBrush);
        }
    }

    // 范围选区（与音符区共用的同一条 tick 带）：白罩 + 纯白虚线，贯穿参数区全高。状态归 PianoScrollView，
    // 在此读 CurrentRegionSelection 绘制；参数区自身也可 Shift+拖建区（见 OnMouseDown 的 RegionSelectionOperation）。
    void DrawRegionSelection(DrawingContext context)
    {
        if (mDependency.PianoScrollView.CurrentRegionSelection is not { } region)
            return;

        double left = TickAxis.Tick2X(region.StartTick);
        double right = TickAxis.Tick2X(region.EndTick);
        // 白罩 + 左右两条纯白虚线竖边（不画上下横边）：与音符区那段拼成一条连续竖带、无横切、不叠画。
        context.FillRectangle(GUI.Style.WHITE.Opacity(0.12).ToBrush(), new Rect(left, 0, right - left, Bounds.Height));
        var pen = new Pen(GUI.Style.WHITE.ToUInt32(), 1) { DashStyle = DashStyle.Dash };
        context.DrawLine(pen, new Point(left, 0), new Point(left, Bounds.Height));
        context.DrawLine(pen, new Point(right, 0), new Point(right, Bounds.Height));
    }

    // 音素段可越出所属 note 几何（前置辅音向前伸、元音向满末/melisma 充填）：note 级可见性/命中过滤
    // 只能做宽松截断，本值是前伸量的保守上界（秒）。
    const double LeadExtensionSlack = 2;

    // note lane 的呈现/命中区间（全局 tick），按 note 起点升序（调用方据此提前跳出）。渲染与编辑命中共用本口径，所见即所改。
    // · 人声：起点 = note 起点，终点 = min(note 满末, 下一 note 起点)——展示宽度去重叠，镜像人声合成「后盖前」的钳位口径
    //  （单声部：尾巴钳到数据序下一 note 起点、起点从不动）；钳后无宽度者（被完全覆盖 / 同起点的兄弟）不出段。
    // · 乐器：复音，音符本来就可以重叠——不去重叠，每个音符完整的时间区间都出段，重叠的段叠在一起（和弦里每个音符都编辑得到）。
    static readonly bool[] NoteLaneSelectionPasses = [false, true];

    internal static IEnumerable<(INote Note, double StartTick, double EndTick)> NoteLaneRanges(IMidiPart part)
    {
        bool polyphonic = part.SoundSource.Kind == SourceKind.Instrument;
        for (var note = part.Notes.First; note != null; note = note.Next)
        {
            double startTick = note.GlobalStartPos();
            double endTick = note.GlobalEndPos();
            if (!polyphonic && note.Next != null)
                endTick = Math.Min(endTick, note.Next.GlobalStartPos());
            if (endTick <= startTick)
                continue;
            yield return (note, startTick, endTick);
        }
    }

    public Point TickAndValueToPoint(double tick, double value, SDK.INormalizedScale scale)
    {
        double partPos = Part?.Pos.Value ?? 0;
        return new(TickAxis.Tick2X(partPos + tick), ValueToY(value, scale));
    }

    // 值轴换算全部经 config 的标度（INormalizedScale）：y ↔ 归一化位置是纯线性（顶=1、底=0），
    // 归一化 ↔ 值归标度——非线性轴/吸附标度（如整数轨）由此对绘制与显示同时生效。
    // 吸附标度约定「ToValue 吸附、ToNormalized 连续逆」，故显示定位不因吸附跳变。
    public double ValueToY(double value, SDK.INormalizedScale scale)
    {
        return NormalizedToY(scale.ToNormalized(value));
    }

    public double YToValue(double y, SDK.INormalizedScale scale)
    {
        return scale.ToValue(YToNormalized(y));
    }

    // y ↔ 归一化位置（[0,1]，钳到量程内——鼠标可拖出视图边界）。选区等纯几何比较直接在归一化域进行，
    // 不过标度取值（避免吸附标度使选区边界跳格）。
    public double YToNormalized(double y)
    {
        double height = Bounds.Height;
        if (height == 0)
            return 0;

        return (1 - y / height).Limit(0, 1);
    }

    public double NormalizedToY(double normalized)
    {
        return (1 - normalized.Limit(0, 1)) * Bounds.Height;
    }

    public bool HasSelectedAnchors()
    {
        if (TryGetActiveAutomation(out var automation, out _, false))
            return automation.Points.HasSelectedItem();

        if (TryGetActivePiecewise(out var piecewise, out _, false))
            return piecewise.AnchorGroups.Any(group => group.HasSelectedItem());

        return false;
    }

    public void SelectAllAnchors()
    {
        if (Part == null)
            return;

        Part.Pitch.DeselectAllAnchors();
        mDependency.PianoScrollView.InvalidateVisual();
        if (TryGetActiveAutomation(out var automation, out _, false))
            automation.Points.SelectAllItems();
        else if (TryGetActivePiecewise(out var piecewise, out _, false))
            piecewise.SelectAllAnchors();

        InvalidateVisual();
        UpdateAnchorValueInput();
    }

    public void DeleteSelectedAnchors()
    {
        if (Part == null)
            return;

        if (TryGetActiveAutomation(out var automation, out _, false))
        {
            var selectedPoints = automation.Points.AllSelectedItems().ToList();
            if (selectedPoints.IsEmpty())
                return;

            automation.DeletePoints(selectedPoints);
        }
        else if (TryGetActivePiecewise(out var piecewise, out _, false))
        {
            if (!piecewise.AnchorGroups.Any(group => group.HasSelectedItem()))
                return;

            piecewise.DeleteAllSelectedAnchors();
        }
        else
        {
            return;
        }

        Part.Commit();
        InvalidateVisual();
        UpdateAnchorValueInput();
    }

    public void RefreshAnchorValueInput()
    {
        UpdateAnchorValueInput();
    }

    void UpdateAnchorValueInput()
    {
        UpdateAnchorValueInput(true);
    }

    void UpdateAnchorValueInput(bool invalidateArrange)
    {
        if (!TryGetAnchorValueInputTarget(out var automation, out var anchor, out _, out _))
        {
            if (mAnchorValueInput.IsFocused)
            {
                mIgnoreAnchorValueInputEndInput = true;
                mAnchorValueInput.Unfocus();
            }
            mAnchorValueInput.IsVisible = false;
            if (invalidateArrange)
                InvalidateArrange();
            return;
        }

        mAnchorValueInput.IsVisible = true;
        if (!mAnchorValueInput.IsFocused)
            mAnchorValueInput.Display(AnchorValueToString(anchor.Value + automation.DefaultValue.Value));
        if (invalidateArrange)
            InvalidateArrange();
    }

    void OnAnchorValueInputEndInput()
    {
        var operation = mAnchorValueOperation;   // 提交之后结束
        mAnchorValueOperation = null;
        using var endOperation = operation;

        if (mIgnoreAnchorValueInputEndInput)
        {
            mIgnoreAnchorValueInputEndInput = false;
            UpdateAnchorValueInput();
            return;
        }

        if (!TryGetAnchorValueInputTarget(out var automation, out var anchor, out var config, out _))
        {
            UpdateAnchorValueInput();
            return;
        }

        var text = mAnchorValueInput.Text.Trim();
        if (!double.TryParse(text, out var value))
        {
            UpdateAnchorValueInput();
            return;
        }

        value = value.Limit(config.MinValue, config.MaxValue);
        double currentValue = anchor.Value + automation.DefaultValue.Value;
        double valueOffset = value - currentValue;
        if (valueOffset == 0)
        {
            UpdateAnchorValueInput();
            return;
        }

        var part = Part;
        if (part == null)
        {
            UpdateAnchorValueInput();
            return;
        }

        part.BeginMergeDirty();
        automation.MoveSelectedPoints(0, valueOffset);
        part.EndMergeDirty();
        part.Commit();
        InvalidateVisual();
        UpdateAnchorValueInput();
    }

    void OnAnchorValueInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            mIgnoreAnchorValueInputEndInput = true;
            mAnchorValueInput.Unfocus();
        }
    }

    void OnAnchorValueInputGotFocus(object? sender, GotFocusEventArgs e)
    {
        SelectAllAnchorValueInputText();
    }

    void OnAnchorValueInputPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        mAnchorValueInput.Focus();
        SelectAllAnchorValueInputText();
        e.Handled = true;
    }

    void SelectAllAnchorValueInputText()
    {
        Dispatcher.UIThread.Post(mAnchorValueInput.SelectAll, DispatcherPriority.Background);
    }

    bool TryGetAnchorValueInputTarget(out IAutomation automation, out AnchorPoint anchor, out AutomationConfig config, out Point position)
    {
        automation = null!;
        anchor = null!;
        config = null!;
        position = default;

        if (mDependency.PianoTool.Value != PianoTool.Anchor)
            return false;

        if (!TryGetActiveAutomation(out var activeAutomation, out var activeConfig, false))
            return false;

        var selectedAnchor = activeAutomation.Points.AllSelectedItems().OrderBy(point => point.Pos).FirstOrDefault();
        if (selectedAnchor == null)
            return false;

        var selectedPosition = TickAndValueToPoint(selectedAnchor.Pos, selectedAnchor.Value + activeAutomation.DefaultValue.Value, activeConfig.Scale);
        if (selectedPosition.X < 0 || selectedPosition.X > Bounds.Width || selectedPosition.Y < 0 || selectedPosition.Y > Bounds.Height)
            return false;

        automation = activeAutomation;
        anchor = selectedAnchor;
        config = activeConfig;
        position = selectedPosition;
        return true;
    }

    bool TryGetAnchorValueInputRect(out Rect rect)
    {
        rect = default;
        if (!TryGetAnchorValueInputTarget(out _, out _, out _, out var position))
            return false;

        double maxLeft = Math.Max(0, Bounds.Width - AnchorValueInputWidth);
        double left = (position.X - AnchorValueInputWidth / 2).Limit(0, maxLeft);
        double top = Math.Max(0, position.Y - AnchorValueInputHeight - AnchorValueInputGap);
        rect = new(left, top, AnchorValueInputWidth, AnchorValueInputHeight);
        return true;
    }

    static string AnchorValueToString(double value)
    {
        return value.ToString("+0.00;-0.00");
    }

    readonly IDependency mDependency;
    readonly DisposableManager s = new();
    readonly TextInput mAnchorValueInput;
    IDisposable? mAnchorValueOperation;   // 数值框键入后到提交前的操作登记
    bool mIgnoreAnchorValueInputEndInput = false;

    const double AnchorValueInputWidth = 64;
    const double AnchorValueInputHeight = 24;
    const double AnchorValueInputGap = 8;
}
