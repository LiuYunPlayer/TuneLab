using Avalonia;
using Avalonia.Media;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using TuneLab.Foundation;
using TuneLab.GUI.Components;
using TuneLab.Data;
using TuneLab.Data.Synthesis;
using TuneLab.GUI;
using TuneLab.SDK;
using TuneLab.Audio;
using Avalonia.Input;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using System.Diagnostics;
using System.IO;
using TuneLab.Utils;
using TuneLab.I18N;

using TuneLab.Extensions.Formats;
using Point = Avalonia.Point;
using Color = Avalonia.Media.Color;
using Rect = Avalonia.Rect;
using Size = Avalonia.Size;

namespace TuneLab.UI;

// 编排区范围选区（DAW 式 tick×轨道矩形）：纯编辑器态、不入工程。轨道为 0-based 连续 index，已规范化 start≤end。
// 概念面（脚本 API / 用户）称 selection / 选区；代码内用 RegionSelection 与既有 part 框选 SelectOperation 消歧。
internal readonly record struct RegionSelection(double StartTick, double EndTick, int StartTrackIndex, int EndTrackIndex);

internal partial class TrackScrollView : View
{
    public interface IDependency
    {
        TickAxis TickAxis { get; }
        TickAxis PianoTickAxis { get; }
        PitchAxis PianoPitchAxis { get; }
        TrackVerticalAxis TrackVerticalAxis { get; }
        IQuantization Quantization { get; }
        IHolder<IProject> ProjectHolder { get; }
        IHolder<IPart> EditingPart { get; }
        void SwitchEditingPart(IPart part);
    }

    public State OperationState => mState;

    public TrackScrollView(IDependency dependency)
    {
        mDependency = dependency;

        mMiddleDragOperation = new(this);
        mSelectOperation = new(this);
        mRegionSelectionOperation = new(this);
        mPartMoveOperation = new(this);
        mPartEndResizeOperation = new(this);
        mPartStartResizeOperation = new(this);
        mDragFileOperation = new(this);
        mNameInput = new TextInput()
        {
            Padding = new(8, 0),
            VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center,
            CornerRadius = new(4),
            Background = Brushes.White,
            Foreground = Brushes.Black,
            BorderThickness = new(0),
            FontSize = NameInputFontSize,
            CaretBrush = Brushes.Black,
            IsVisible = false
        };
        mNameInput.EndInput.Subscribe(OnNameInputComplete);
        Children.Add(mNameInput);

        ClipToBounds = true;

        TickAxis.AxisChanged += InvalidateArrange;
        TrackVerticalAxis.AxisChanged += InvalidateArrange;

        mDependency.ProjectHolder.Modified.Subscribe(Update, s);
        mDependency.ProjectHolder.Modified.Subscribe(ClearSelection, s);   // 切工程清掉范围选区（纯编辑器态、不跨工程）
        mDependency.ProjectHolder.When(project => project.Modified).Subscribe(Update, s);
        mDependency.EditingPart.Modified.Subscribe(InvalidateVisual, s);
        mDependency.ProjectHolder.When(project => project.Tracks.WhenAny(track => track.Parts.WhenAny(part => part.SelectionChanged))).Subscribe(InvalidateVisual, s);
        mDependency.ProjectHolder.When(project => project.Tracks.WhenAny(track => track.Parts.WhenAny(part => part is AudioPart audioPart ? audioPart.AudioChanged : new ActionEvent()))).Subscribe(InvalidateVisual, s); // TODO: 支持一下可空类型的event
        mDependency.ProjectHolder.When(project => project.Tracks.WhenAny(track => track.Parts.WhenAny(part => part is AudioPart audioPart ? audioPart.Status.Modified : new ActionEvent()))).Subscribe(InvalidateVisual, s);
        // midi part 合成状态/进度变化 → 刷新 part 底缝那条状态条（否则当前 part 跑进度时编排视图不动）。
        mDependency.ProjectHolder.When(project => project.Tracks.WhenAny(track => track.Parts.WhenAny(part => part is IMidiPart midiPart ? midiPart.SynthesisStatusChanged : new ActionEvent()))).Subscribe(InvalidateVisual, s);
        Quantization.QuantizationChanged += InvalidateVisual;
        TickAxis.AxisChanged += Update;
        TrackVerticalAxis.AxisChanged += Update;
        PianoTickAxis.AxisChanged += InvalidateVisual;   // 钢琴窗滚动/缩放 → 编辑 part 上的视野白框跟随
        PianoPitchAxis.AxisChanged += InvalidateVisual;

        AddHandler(DragDrop.DragEnterEvent, OnDragEnter);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DragLeaveEvent, OnDragLeave);
        AddHandler(DragDrop.DropEvent, OnDrop);

        this.RegisterOnTrackColorUpdated(InvalidateVisual);
    }

    ~TrackScrollView()
    {
        s.DisposeAll();
        Quantization.QuantizationChanged -= InvalidateVisual;
        TickAxis.AxisChanged -= Update;
        TrackVerticalAxis.AxisChanged -= Update;
        PianoTickAxis.AxisChanged -= InvalidateVisual;
        PianoPitchAxis.AxisChanged -= InvalidateVisual;
    }

    // —— 合成中流光：扫描是否有 part 正在合成，驱动一个轻量定时器并算相位；PartItem 画脏区间时取用 SynthesisShimmerPhase。 —— //
    public double SynthesisShimmerPhase => mSynthesisShimmerPhase;
    double mSynthesisShimmerPhase = -1;
    DispatcherTimer? mSynthesisShimmerTimer;
    readonly Stopwatch mSynthesisShimmerClock = new();
    const double SynthesisShimmerPeriod = 1.25;

    void UpdateSynthesisShimmer()
    {
        bool anySynthesizing = Project != null && Project.Tracks.Any(
            t => t.Parts.Any(p => p is MidiPart mp && mp.GetSynthesisStatus().Any(s => s.State == SynthesisDisplayState.Synthesizing)));

        if (anySynthesizing)
        {
            mSynthesisShimmerTimer ??= CreateSynthesisShimmerTimer();
            if (!mSynthesisShimmerTimer.IsEnabled)
            {
                mSynthesisShimmerClock.Restart();
                mSynthesisShimmerTimer.Start();
            }
            mSynthesisShimmerPhase = (mSynthesisShimmerClock.Elapsed.TotalSeconds / SynthesisShimmerPeriod) % 1.0;
        }
        else
        {
            if (mSynthesisShimmerTimer is { IsEnabled: true })
                mSynthesisShimmerTimer.Stop();
            mSynthesisShimmerClock.Reset();
            mSynthesisShimmerPhase = -1;
        }
    }

    DispatcherTimer CreateSynthesisShimmerTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        timer.Tick += (_, _) => InvalidateVisual();
        return timer;
    }

    protected override void OnRender(DrawingContext context)
    {
        context.FillRectangle(Brushes.Transparent, this.Rect());

        if (Project == null)
            return;

        UpdateSynthesisShimmer();

        var timeSignatureManager = Project.TimeSignatureManager;

        double startPos = TickAxis.MinVisibleTick;
        double endPos = TickAxis.MaxVisibleTick;

        var startMeter = timeSignatureManager.GetMeterStatus(startPos);
        var endMeter = timeSignatureManager.GetMeterStatus(endPos);

        int startIndex = startMeter.TimeSignatureIndex;
        int endIndex = endMeter.TimeSignatureIndex;

        var timeSignatures = timeSignatureManager.TimeSignatures;

        // draw bar（小节线抽稀：像素连续淡出 [12,24]，与相邻量化网格同套、无号；照钢琴窗内部网格那套。
        // 与时间线标尺各走一套——标尺是线+号一体的离散档淡出，此处是无号网格线，故用 ForEachGridLine）
        IBrush barLineBrush = BarLineColor.ToBrush();
        BarGridLayout.ForEachGridLine(timeSignatureManager, TickAxis, (in BarGridLayout.BarLine line) =>
        {
            double x = TickAxis.Tick2X(line.Tick);
            var brush = line.Opacity >= 1 ? barLineBrush : BarLineColor.Opacity(line.Opacity).ToBrush();
            context.FillRectangle(brush, new Rect(x, 0, 1, Bounds.Height));
        });

        for (int timeSignatureIndex = startIndex; timeSignatureIndex <= endIndex; timeSignatureIndex++)
        {
            int nextTimeSignatureBarIndex = timeSignatureIndex + 1 == timeSignatures.Count ? (int)Math.Ceiling(endMeter.BarIndex) : timeSignatures[timeSignatureIndex + 1].BarIndex;
            int thisTimeSignatureBarIndex = Math.Max(timeSignatures[timeSignatureIndex].BarIndex, (int)Math.Floor(startMeter.BarIndex));

            // draw beat
            double pixelsPerBeat = timeSignatures[timeSignatureIndex].TicksPerBeat() * TickAxis.PixelsPerTick;
            double beatOpacity = MathUtility.LineValue(MIN_GRID_GAP, 0, MIN_REALITY_GRID_GAP, 1, pixelsPerBeat).Limit(0, 1);
            if (beatOpacity == 0)
                continue;

            IPen beatLinePen = new Pen(BeatLineColor.Opacity(beatOpacity).ToUInt32(), LineWidth);
            for (int barIndex = thisTimeSignatureBarIndex; barIndex < nextTimeSignatureBarIndex; barIndex++)
            {
                for (int beatIndex = 1; beatIndex < timeSignatures[timeSignatureIndex].Numerator; beatIndex++)
                {
                    double xBeatIndex = TickAxis.Tick2X(timeSignatures[timeSignatureIndex].GetTickByBarAndBeat(barIndex, beatIndex));
                    double x = xBeatIndex + LineWidth / 2;
                    context.DrawLine(beatLinePen, new Point(x, 0), new Point(x, Bounds.Height));
                }
            }

            // draw quantization
            int quantizationBase = (int)Quantization.Base;
            int ticksPerBase = timeSignatures[timeSignatureIndex].TicksPerBeat() / quantizationBase;
            double pixelsPerBase = ticksPerBase * TickAxis.PixelsPerTick;
            double baseOpacity = MathUtility.LineValue(MIN_GRID_GAP, 0, MIN_REALITY_GRID_GAP, 1, pixelsPerBase).Limit(0, 1);
            if (baseOpacity == 0)
                continue;

            IPen baseLinePen = new Pen(CellLineColor.Opacity(baseOpacity).ToUInt32(), LineWidth);
            for (int barIndex = thisTimeSignatureBarIndex; barIndex < nextTimeSignatureBarIndex; barIndex++)
            {
                for (int beatIndex = 0; beatIndex < timeSignatures[timeSignatureIndex].Numerator; beatIndex++)
                {
                    double beatPos = timeSignatures[timeSignatureIndex].GetTickByBarAndBeat(barIndex, beatIndex);
                    for (int baseIndex = 1; baseIndex < quantizationBase; baseIndex++)
                    {
                        double xBase = TickAxis.Tick2X(beatPos + baseIndex * ticksPerBase);
                        double x = xBase + LineWidth / 2;
                        context.DrawLine(baseLinePen, new Point(x, 0), new Point(x, Bounds.Height));
                    }
                }
            }

            int quantizationDivision = (int)Quantization.Division;
            int noteDivision = Math.Max(quantizationDivision * 4, timeSignatures[timeSignatureIndex].Denominator);
            int beatDivision = noteDivision / timeSignatures[timeSignatureIndex].Denominator;
            double thisTimeSignaturePos = timeSignatures[timeSignatureIndex].GetTickByBarIndex(thisTimeSignatureBarIndex);
            for (int cellsPerBase = 2; cellsPerBase <= beatDivision; cellsPerBase *= 2)
            {
                int ticksPerCell = ticksPerBase / cellsPerBase;
                double pixelsPerCell = ticksPerCell * TickAxis.PixelsPerTick;
                double cellOpacity = MathUtility.LineValue(MIN_GRID_GAP, 0, MIN_REALITY_GRID_GAP, 1, pixelsPerCell).Limit(0, 1);
                if (cellOpacity == 0)
                    break;

                IPen cellLinePen = new Pen(CellLineColor.Opacity(cellOpacity).ToUInt32(), LineWidth);
                int cellCount = (nextTimeSignatureBarIndex - thisTimeSignatureBarIndex) * timeSignatures[timeSignatureIndex].Numerator * quantizationBase * cellsPerBase / 2;
                for (int cellIndex = 0; cellIndex < cellCount; cellIndex++)
                {
                    double cellPos = thisTimeSignaturePos + (cellIndex * 2 + 1) * ticksPerCell;
                    double xCell = TickAxis.Tick2X(cellPos);
                    double x = xCell + LineWidth / 2;
                    context.DrawLine(cellLinePen, new Point(x, 0), new Point(x, Bounds.Height));
                }
            }
        }

        // 轨道分隔线（背景层）；parts 本身由各 PartItem 在 base View.Render 阶段绘制于其上。
        IBrush lineBrush = Style.DARK.ToBrush();
        for (int trackIndex = 0; trackIndex < Project.Tracks.Count; trackIndex++)
        {
            double lineBottom = TrackVerticalAxis.GetTop(trackIndex + 1);
            if (lineBottom <= 0 || lineBottom - 1 >= Bounds.Height)
                continue;

            context.FillRectangle(lineBrush, new(0, lineBottom - 1, Bounds.Width, 1));
        }

        // draw import parts
        if (mDragFileOperation.IsOperating)
        {
            IBrush titleBrush = Brushes.Black;
            double partLineWidth = 1;
            double left = Math.Max(TickAxis.Tick2X(mDragFileOperation.Pos), -8);
            for (int i = 0; i < mDragFileOperation.PreImportAudioInfos.Count; i++)
            {
                int trackIndex = mDragFileOperation.TrackIndex + i;
                var info = mDragFileOperation.PreImportAudioInfos[i];
                double right = Math.Min(TickAxis.Tick2X(info.EndPos), Bounds.Width + 8);
                double top = TrackVerticalAxis.GetTop(trackIndex);
                double bottom = TrackVerticalAxis.GetBottom(trackIndex);
                var partRect = new Rect(left, top, right - left, bottom - top);

                var trackColor = (uint)trackIndex < Project.Tracks.Count ? Project.Tracks[trackIndex].GetColor() : Color.Parse(Style.GetNewColor(trackIndex));

                var frameColor = trackColor;
                context.DrawRectangle(trackColor.Opacity(0.25).ToBrush(), null, partRect, 4, 4);

                var titleRect = partRect.WithHeight(16).Adjusted(Math.Max(0, -partRect.Left) + 8, 0, -8, 0);
                context.DrawRectangle(frameColor.ToBrush(), null, partRect.WithHeight(16).ToRoundedRect(new(4, 4, 0, 0)));
                using (context.PushClip(titleRect))
                {
                    context.DrawString(string.Format("{0}[{1}]", info.name, info.path), titleRect, titleBrush, 12, Alignment.LeftCenter, Alignment.LeftCenter);
                }
                context.DrawRectangle(
                    null,
                    new Pen(frameColor.ToBrush(), partLineWidth),
                    partRect.Inflate(-partLineWidth / 2),
                    4, 4);
            }
        }

        // draw selection
        if (mSelectOperation.IsOperating)
        {
            var rect = mSelectOperation.SelectionRect();
            context.DrawRectangle(SelectionColor.Opacity(0.25).ToBrush(), new Pen(SelectionColor.ToUInt32()), rect);
        }

        // 范围选区(常驻)不在此画：它由 RegionSelectionLayer 覆盖层画在 parts 之上（避免被 part 遮挡）。
    }

    public double QuantizedCellTicks()
    {
        int quantizationBase = (int)Quantization.Base;
        double division = (int)Math.Pow(2, Math.Log2(TickAxis.PixelsPerTick * MusicTheory.RESOLUTION / quantizationBase / MIN_GRID_GAP).Floor()).Limit(1, 32);
        return MusicTheory.RESOLUTION / quantizationBase / division;
    }

    public double GetQuantizedTick(double tick)
    {
        double cell = QuantizedCellTicks();
        return (tick / cell).Round() * cell;
    }

    struct PartInfosWithTrackIndex(int trackIndex, IEnumerable<PartInfo> parts)
    {
        public int trackIndex = trackIndex;
        public IEnumerable<PartInfo> parts = parts;
    }

    struct PartClipboard()
    {
        public bool IsEmpty() => content.IsEmpty();

        public double pos = double.MaxValue;
        public List<PartInfosWithTrackIndex> content = new();
    }

    PartClipboard mPartClipboard = new();
    public void Copy()
    {
        if (Project == null)
            return;

        var clipboard = new PartClipboard();
        for (int trackIndex = 0; trackIndex < Project.Tracks.Count; trackIndex++)
        {
            var selectedParts = Project.Tracks[trackIndex].Parts.AllSelectedItems();
            if (selectedParts.IsEmpty())
                continue;

            clipboard.pos = Math.Min(clipboard.pos, selectedParts.First().Pos.Value);
            clipboard.content.Add(new(trackIndex, selectedParts.Select(part => part.GetInfo())));
        }

        if (clipboard.IsEmpty())
            return;

        mPartClipboard = clipboard;
    }

    // 不指定目标轨：各 part 回原轨（Ctrl+V 在播放头处的默认行为）。
    public void PasteAt(double pos) => PasteAt(pos, null);

    // 指定 targetTrackIndex：把剪贴板最上轨（首轨）映射到该轨、其余按相对轨距平移；落到现存轨道之外的整轨跳过。
    // tick 维统一按 pos−剪贴板锚点 平移（锚点 = 剪贴板中最早片段的 Pos）。
    public void PasteAt(double pos, int? targetTrackIndex)
    {
        if (Project == null)
            return;

        if (mPartClipboard.IsEmpty())
            return;

        int trackOffset = targetTrackIndex is { } target ? target - mPartClipboard.content.Min(c => c.trackIndex) : 0;
        double offset = pos - mPartClipboard.pos;
        Project.Tracks.SelectMany(track => track.Parts).DeselectAllItems();
        foreach (var partInfosWithTrackIndex in mPartClipboard.content)
        {
            int destTrackIndex = partInfosWithTrackIndex.trackIndex + trackOffset;
            if (destTrackIndex < 0 || destTrackIndex >= Project.Tracks.Count)
                continue;

            var track = Project.Tracks[destTrackIndex];
            foreach (var partInfo in partInfosWithTrackIndex.parts)
            {
                var part = track.CreatePart(partInfo);
                part.Select();
                part.Pos.Set(part.Pos.Value + offset);
                track.InsertPart(part);
            }
        }
        Project.Commit();
    }

    public bool CanPaste => !mPartClipboard.IsEmpty();

    public void Cut()
    {
        Copy();
        DeleteAllSelectedParts();
    }

    public void DeleteAllSelectedParts()
    {
        if (Project == null)
            return;

        foreach (var track in Project.Tracks)
        {
            var selectedParts = track.Parts.AllSelectedItems();
            foreach (var part in selectedParts)
            {
                track.RemovePart(part);
            }
        }
        Project.Commit();
    }

    public void DeleteTrackAt(int trackIndex)
    {
        if (Project == null)
            return;

        Project.RemoveTrackAt(trackIndex);
        Project.Commit();
    }

    public async void ImportAudioAt(double pos, int trackIndex)
    {
        var project = Project;
        if (project == null)
            return;

        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel == null)
            return;

        var files = await topLevel.OpenFilePickerTracked(new FilePickerOpenOptions
        {
            Title = "Open File",
            AllowMultiple = false,
            FileTypeFilter = [new("Audio Formats") { Patterns = AudioUtils.AllDecodableFormats.Select(format => "*." + format).ToList() }]
        });
        var path = files.IsEmpty() ? null : files[0].TryGetLocalPath();
        if (path == null)
            return;

        if (!File.Exists(path))
            return;

        if (!AudioUtils.TryGetAudioInfo(path, out var audioInfo))
            return;

        double startTime = project.TempoManager.GetTime(pos);
        double dur = project.TempoManager.GetTick(startTime + audioInfo.duration) - pos;
        var name = new FileInfo(path).Name;

        bool isNewTrack = project.Tracks.Count <= trackIndex;
        while (project.Tracks.Count <= trackIndex)
        {
            project.NewTrack();
        }
        var track = project.Tracks[trackIndex];
        var part = track.CreatePart(new AudioPartInfo() { Name = name, Pos = pos, EndOffset = dur, Path = path });
        track.InsertPart(part);
        if (isNewTrack)
        {
            track.Name.Set(name);
        }
        project.Commit();
    }


    public async void ImportTrack()
    {
        var dstProject = Project;
        if (dstProject == null)
            return;

        var formats = FormatsManager.GetAllImportFormats();
        var patterns = new List<string>();
        foreach (var format in formats)
        {
            patterns.Add("*." + format);
        }

        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel == null)
            return;

        var files = await topLevel.OpenFilePickerTracked(new FilePickerOpenOptions
        {
            Title = "Open File",
            AllowMultiple = false,
            FileTypeFilter = [new("Importable Formats") { Patterns = patterns }]
        });
        var path = files.IsEmpty() ? null : files[0].TryGetLocalPath();
        if (path == null)
            return;

        if (!File.Exists(path))
            return;

        if (!FormatsManager.Deserialize(path, out var srcProjectInfo, out var error))
        {
            Log.Error("Open file error: " + error);
            await this.ShowFileOpenError(path, error);
            return;
        }
        //SelectOne
       // 
        ImportTrackSelector trackSelector = new ImportTrackSelector(
            dstProject.TempoManager.Tempos[0].Bpm,
            dstProject.TimeSignatureManager.TimeSignatures[0].Numerator,
            dstProject.TimeSignatureManager.TimeSignatures[0].Denominator
        );
        for (int i = 0; i < srcProjectInfo.Tracks.Count; i++)
        {
            var trackItem = new ListBoxItem()
            {
                Content = String.Format("Track {0} : {1}", i, srcProjectInfo.Tracks[i].Name),
                FontSize = 12,
                Tag = srcProjectInfo.Tracks[i]
            };
            trackSelector.TrackList.Items.Add(trackItem);
        }
        // 默认全选：绝大多数导入是"把这个工程的轨道都拿过来"，让用户每次手点一遍才是例外情况。
        // 不要的那几条取消勾选即可（SelectionMode 已是 Multiple | Toggle）。
        trackSelector.TrackList.SelectAll();
        await trackSelector.ShowDialog(this.Window());
        if (!trackSelector.isOK) return;
        bool keepTempo = trackSelector.IsKeepTempo;
        bool importTempo = trackSelector.IsImportTempo;
        bool importTimeSignature = trackSelector.IsImportTimeSignature;
        if (importTempo)
        {
            ReplaceTempos(dstProject.TempoManager, srcProjectInfo.Tempos);
        }
        if (importTimeSignature)
        {
            ReplaceTimeSignatures(dstProject.TimeSignatureManager, srcProjectInfo.TimeSignatures);
        }
        ITempoManager? srcTempoManager = null;
        if (!importTempo)
        {
            srcTempoManager = new Project(new ProjectInfo() { Tempos = srcProjectInfo.Tempos }).TempoManager;
        }

        static void ReplaceTempos(ITempoManager manager, List<TempoInfo> tempos)
        {
            for (int i = manager.Tempos.Count - 1; i > 0; i--)
            {
                manager.RemoveTempoAt(i);
            }

            if (tempos.Count == 0)
            {
                manager.SetBpm(0, TempoManager.DefaultBpm);
                return;
            }

            manager.SetBpm(0, tempos[0].Bpm);
            for (int i = 1; i < tempos.Count; i++)
            {
                manager.AddTempo(tempos[i].Pos, tempos[i].Bpm);
            }
        }

        static void ReplaceTimeSignatures(ITimeSignatureManager manager, List<TimeSignatureInfo> timeSignatures)
        {
            for (int i = manager.TimeSignatures.Count - 1; i > 0; i--)
            {
                manager.RemoveTimeSignatureAt(i);
            }

            if (timeSignatures.Count == 0)
            {
                manager.SetMeter(0, TimeSignatureManager.DefaultNumerator, TimeSignatureManager.DefaultDenominator);
                return;
            }

            manager.SetMeter(0, timeSignatures[0].Numerator, timeSignatures[0].Denominator);
            for (int i = 1; i < timeSignatures.Count; i++)
            {
                manager.AddTimeSignature(timeSignatures[i].BarIndex, timeSignatures[i].Numerator, timeSignatures[i].Denominator);
            }
        }

        foreach (var selectedTrack in trackSelector.TrackList.SelectedItems)
        {
            TrackInfo srcTrackInfo = (TrackInfo)((ListBoxItem)selectedTrack).Tag;
            List<PartInfo> parts = new List<PartInfo>();
            foreach (var partInfo in srcTrackInfo.Parts)
            {
                bool isMidiPart =(partInfo.GetType() == typeof(MidiPartInfo));
                if (!importTempo && !keepTempo)
                {
                    double SyncTick(double src)
                    {
                        return dstProject.TempoManager.GetTick(srcTempoManager!.GetTime(src));
                    }
                    //SyncPartTick：锚点/起点/终点三点各自换算到目标时基，再重算相对偏移（StartOffset=0 时等价旧逻辑）。
                    double newPos = SyncTick(partInfo.Pos);
                    double newStart = SyncTick(partInfo.Pos + partInfo.StartOffset);
                    double newEnd = SyncTick(partInfo.Pos + partInfo.EndOffset);
                    partInfo.Pos = newPos;
                    partInfo.StartOffset = newStart - newPos;
                    partInfo.EndOffset = newEnd - newPos;
                    if (isMidiPart)
                    {
                        var midiPartInfo = (MidiPartInfo)partInfo;
                        //SyncPitchTick
                        for (var i = 0; i < midiPartInfo.Pitch.Segments.Count; i++)
                        {
                            for (var j = 0; j < midiPartInfo.Pitch.Segments[i].Count; j++)
                            {
                                midiPartInfo.Pitch.Segments[i][j] = new TuneLab.Foundation.Point() { X = SyncTick(midiPartInfo.Pitch.Segments[i][j].X), Y = midiPartInfo.Pitch.Segments[i][j].Y };
                            }
                        }
                        //SyncNoteTick
                        for (var i = 0; i < midiPartInfo.Notes.Count; i++)
                        {
                            midiPartInfo.Notes[i].Dur = SyncTick(midiPartInfo.Notes[i].Pos + midiPartInfo.Notes[i].Dur);
                            midiPartInfo.Notes[i].Pos = SyncTick(midiPartInfo.Notes[i].Pos);
                            midiPartInfo.Notes[i].Dur -= midiPartInfo.Notes[i].Pos;
                        }
                        //SyncVib
                        for (var i = 0; i < midiPartInfo.Vibratos.Count; i++)
                        {
                            midiPartInfo.Vibratos[i].Dur = SyncTick(midiPartInfo.Vibratos[i].Pos + midiPartInfo.Vibratos[i].Dur);
                            midiPartInfo.Vibratos[i].Pos = SyncTick(midiPartInfo.Vibratos[i].Pos);
                            midiPartInfo.Vibratos[i].Dur -= midiPartInfo.Vibratos[i].Pos;
                        }
                        //SyncAutomn
                        var automationKeys = midiPartInfo.Automations.Keys.ToList();
                        for (var i = 0; i < automationKeys.Count; i++)
                        {
                            for (var j = 0; j < midiPartInfo.Automations[automationKeys[i]].Points.Count; j++)
                            {
                                midiPartInfo.Automations[automationKeys[i]].Points[j] = new TuneLab.Foundation.Point() { X = SyncTick(midiPartInfo.Automations[automationKeys[i]].Points[j].X), Y = midiPartInfo.Automations[automationKeys[i]].Points[j].Y };
                            }
                        }
                    }
                }
                parts.Add(partInfo);
            }
            srcTrackInfo.Parts=parts;
            // 外部格式（mid 等）普遍不带轨道色，不补的话整批都落到 GetFixedColor 的兜底 = 调色板第一个颜色。
            // 按当前工程的轨道数往下取，与新建 / 打开工程的配色口径同源（Editor.CreateProject、ProjectExtensions.NewTrack）。
            if (string.IsNullOrEmpty(srcTrackInfo.Color))
                srcTrackInfo.Color = Style.GetNewColor(dstProject.Tracks.Count);
            dstProject.AddTrack(srcTrackInfo);
        }
        dstProject.Commit();
    }

    public void EnterInputPartName(IPart part, int trackIndex)
    {
        if (mInputNamePart != null)
            return;

        mInputNamePart = part;
        mNameInputOperation = part.BeginOperation();   // 输入框开着 = 正在改它（见 IDataObject.BeginOperation）
        mInputNameTrackIndex = trackIndex;
        mNameInput.Display(part.Name.Value);
        mNameInput.IsVisible = true;
        mNameInput.Focus();
        mNameInput.SelectAll();
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (mNameInput.IsVisible)
            mNameInput.Arrange(NameInputRect());

        return finalSize;
    }

    void OnNameInputComplete()
    {
        var operation = mNameInputOperation;   // 提交之后结束
        mNameInputOperation = null;
        using var endOperation = operation;
        if (mInputNamePart == null)
            return;

        var newLyric = mNameInput.Text;
        if (!string.IsNullOrEmpty(newLyric) && newLyric != mInputNamePart.Name.Value)
        {
            mInputNamePart.Name.Set(newLyric);
            mInputNamePart.Commit();
        }

        mNameInput.IsVisible = false;
        mInputNamePart = null;
    }

    Rect NameInputRect()
    {
        if (mInputNamePart == null)
            return new Rect();

        double x = Math.Max(0, TickAxis.Tick2X(mInputNamePart.StartPos()));
        double y = TrackVerticalAxis.GetTop(mInputNameTrackIndex);
        double w = TickAxis.Tick2X(mInputNamePart.EndPos()) - x;
        double h = NameInputHeight;
        return new Rect(x, y, w.Limit(NameInputMinWidth, NameInputMaxWidth), h);
    }

    IPart? mInputNamePart = null;
    IDisposable? mNameInputOperation;   // 就地输入框开着期间的操作登记
    int mInputNameTrackIndex;

    const int NameInputFontSize = 12;
    const double NameInputHeight = 16;
    const double NameInputMinWidth = 60;
    const double NameInputMaxWidth = 600;

    readonly TextInput mNameInput;

    TickAxis TickAxis => mDependency.TickAxis;
    TickAxis PianoTickAxis => mDependency.PianoTickAxis;
    PitchAxis PianoPitchAxis => mDependency.PianoPitchAxis;
    TrackVerticalAxis TrackVerticalAxis => mDependency.TrackVerticalAxis;
    IQuantization Quantization => mDependency.Quantization;
    IProject? Project => mDependency.ProjectHolder.Value;

    const double MIN_GRID_GAP = 12;
    const double MIN_REALITY_GRID_GAP = MIN_GRID_GAP * 2;
    const double LineWidth = 1;

    Color BarLineColor => Style.LINE.Opacity(1.5);
    Color BeatLineColor => Style.LINE.Opacity(1);
    Color CellLineColor => Style.LINE.Opacity(0.5);
    Color SelectionColor => Style.HIGH_LIGHT;

    // 范围选区变化通知：覆盖层 RegionSelectionLayer 据此重绘（选区状态归本类、渲染在覆盖层）。
    public event Action? SelectionChanged;

    // 当前范围选区（编辑器态，读时按现存轨道数钳制：行越界则收窄，整体出界则视为无选区）。
    public RegionSelection? CurrentSelection
    {
        get
        {
            if (mRegionSelection is not { } r || Project == null)
                return null;
            int max = Project.Tracks.Count - 1;
            if (max < 0 || r.StartTrackIndex > max)
                return null;
            return r.EndTrackIndex > max ? r with { EndTrackIndex = max } : r;
        }
    }

    internal void SetSelection(RegionSelection selection)
    {
        mRegionSelection = selection;
        SelectObjectsInRegion(selection);   // 同步高亮覆盖的 part + 跨到的轨道头
        SelectionChanged?.Invoke();
    }

    // 选区覆盖的 part（头在 [startTick,endTick) 左闭右开、且轨道在 [start,end]）设为选中 + 选区跨到的轨道头设为选中。
    // 让"选区覆盖了哪些 part / 哪些轨道"可见；编排区 Ctrl+C/Delete 作用于选中 part，故与选区一致（选区即选中这些 part）。
    // 轨道头选中纯视觉反馈：Delete 键只删选中 part（删轨只在轨道头右键菜单），故选中轨道头不会误删轨。
    void SelectObjectsInRegion(RegionSelection selection)
    {
        if (Project == null)
            return;

        int max = Project.Tracks.Count - 1;
        if (max < 0)
            return;

        int t0 = Math.Clamp(selection.StartTrackIndex, 0, max);
        int t1 = Math.Clamp(selection.EndTrackIndex, 0, max);

        Project.Tracks.SelectMany(track => track.Parts).DeselectAllItems();
        for (int i = t0; i <= t1; i++)
        {
            foreach (var part in Project.Tracks[i].Parts)
            {
                double start = part.StartPos();
                if (start < selection.StartTick)
                    continue;

                if (start >= selection.EndTick)
                    break;

                part.Select();
            }
        }

        Project.Tracks.DeselectAllItems();
        for (int i = t0; i <= t1; i++)
            Project.Tracks[i].Select();
    }

    // 右键判定：坐标点是否落在给定范围选区内（tick 左闭右开、轨道闭区间），供编排区右键菜单决定是否给"合并"。
    bool IsPointInRegionSelection(Point point, RegionSelection selection)
    {
        double tick = TickAxis.X2Tick(point.X);
        int trackIndex = TrackVerticalAxis.GetPosition(point.Y).TrackIndex;
        return tick >= selection.StartTick && tick < selection.EndTick
            && trackIndex >= selection.StartTrackIndex && trackIndex <= selection.EndTrackIndex;
    }

    // 合并待处理组：逐轨收集与选区 tick 区间相交的 MidiPart（横跨边界的也算，稍后裁到选区内），按起点升序
    // （裁剪按此序推进）；每轨 ≥1 个即纳入——单个 part 也算（合并=裁到选区、选区即结果边界）。音频 part 被 OfType 滤除。
    List<(ITrack Track, MidiPart[] Parts)> CollectRegionMergeGroups(RegionSelection selection)
    {
        var groups = new List<(ITrack, MidiPart[])>();
        if (Project == null)
            return groups;

        int max = Project.Tracks.Count - 1;
        if (max < 0)
            return groups;

        int t0 = Math.Clamp(selection.StartTrackIndex, 0, max);
        int t1 = Math.Clamp(selection.EndTrackIndex, 0, max);
        for (int i = t0; i <= t1; i++)
        {
            var track = Project.Tracks[i];
            var midiParts = track.Parts.OfType<MidiPart>()
                .Where(p => p.StartPos() < selection.EndTick && p.EndPos() > selection.StartTick)
                .OrderBy(p => p.StartPos())
                .ToArray();
            if (midiParts.Length >= 1)
                groups.Add((track, midiParts));
        }
        return groups;
    }

    // 合并（闸刀语义）：选区边界 [StartTick, EndTick] 像闸刀——先把横跨边界的 part 在边界处切开，选区内的片段每轨合并成一个 part，
    // 选区外切下的两截保留为独立 part（不删除）。跨轨不合并。切分/合并均复用破坏式 RangeInfo + MergePartInfos（part-local 坐标）。
    public void MergeRegionPerTrack(RegionSelection selection)
    {
        if (Project == null)
            return;

        var groups = CollectRegionMergeGroups(selection);
        if (groups.Count == 0)
            return;

        double s = selection.StartTick;
        double e = selection.EndTick;
        foreach (var (track, parts) in groups)
        {
            var insideInfos = new List<MidiPartInfo>();   // 落在选区内的片段：合并成一个
            var leftovers = new List<MidiPartInfo>();      // 被闸刀切下的选区外片段：保留为独立 part
            foreach (var p in parts)
            {
                double pos = p.Pos.Value;
                if (p.StartPos() < s)
                    leftovers.Add(p.RangeInfo(p.StartPos() - pos, s - pos));   // 左截 [StartPos, S]
                if (p.EndPos() > e)
                    leftovers.Add(p.RangeInfo(e - pos, p.EndPos() - pos));     // 右截 [E, EndPos]
                insideInfos.Add(p.RangeInfo(Math.Max(s, p.StartPos()) - pos, Math.Min(e, p.EndPos()) - pos));   // 选区内一截
            }

            foreach (var oldPart in parts)
                track.RemovePart(oldPart);
            // 各片已裁到选区内（锚点 = 片起点、StartOffset = 0），MergePartInfos 自按可见起点排序；片间若有重叠则后片覆盖前片。
            track.InsertPart(track.CreatePart(IMidiPartExtension.MergePartInfos(insideInfos.ToArray())));
            foreach (var leftover in leftovers)
                track.InsertPart(track.CreatePart(leftover));
        }
        Project.Commit();
    }

    // 把任意 part 裁到绝对 tick 区间 [start, end] 得到只含该段的 PartInfo（闸刀切分/复制的共用原语）：
    // MidiPart 走破坏式 RangeInfo（内容 rebase 到 start、StartOffset=0）；音频等其它 part 保持锚点 Pos（样本 0 对齐不变）、
    // 只调 StartOffset/EndOffset 划出子窗口——单 part 裁剪对 midi/音频均无损。
    static PartInfo ClipPartToRange(IPart part, double start, double end)
    {
        double pos = part.Pos.Value;
        if (part is IMidiPart midiPart)
            return midiPart.RangeInfo(start - pos, end - pos);

        var info = part.GetInfo();
        info.Pos = pos;
        info.StartOffset = start - pos;
        info.EndOffset = end - pos;
        return info;
    }

    // 选区内相交的 part（任意类型，按轨、按起点升序，每轨 ≥1 即纳入）：copy/cut/delete 用。
    // 与 merge 的 MidiPart-only 收集（CollectRegionMergeGroups）区分——单 part 裁剪对音频也无损，故这里不限类型。
    List<(int TrackIndex, IPart[] Parts)> CollectRegionParts(RegionSelection selection)
    {
        var groups = new List<(int, IPart[])>();
        if (Project == null)
            return groups;

        int max = Project.Tracks.Count - 1;
        if (max < 0)
            return groups;

        int t0 = Math.Clamp(selection.StartTrackIndex, 0, max);
        int t1 = Math.Clamp(selection.EndTrackIndex, 0, max);
        for (int i = t0; i <= t1; i++)
        {
            var parts = Project.Tracks[i].Parts
                .Where(p => p.StartPos() < selection.EndTick && p.EndPos() > selection.StartTick)
                .OrderBy(p => p.StartPos())
                .ToArray();
            if (parts.Length >= 1)
                groups.Add((i, parts));
        }
        return groups;
    }

    // 选区是否覆盖到任意 part（决定 copy/cut/delete 菜单项是否给出）。
    public bool RegionCoversAnyPart(RegionSelection selection) => CollectRegionParts(selection).Count > 0;

    // 复制选区（闸刀）：各轨相交 part 裁到选区内的片段存入 part 剪贴板（锚点 = 最早片段的 Pos，供 PasteAt 对齐）。不改工程。
    public void CopyRegion(RegionSelection selection)
    {
        if (Project == null)
            return;

        var groups = CollectRegionParts(selection);
        if (groups.Count == 0)
            return;

        double s = selection.StartTick;
        double e = selection.EndTick;
        var clipboard = new PartClipboard();
        foreach (var (trackIndex, parts) in groups)
        {
            var clipped = parts
                .Select(p => ClipPartToRange(p, Math.Max(s, p.StartPos()), Math.Min(e, p.EndPos())))
                .ToList();
            clipboard.pos = Math.Min(clipboard.pos, clipped.Min(info => info.Pos));
            clipboard.content.Add(new(trackIndex, clipped));
        }
        mPartClipboard = clipboard;
    }

    // 删除选区（闸刀）：各轨相交 part 在选区边界切开，删掉选区内片段、保留选区外切下的两截（不整块删）。
    public void DeleteRegion(RegionSelection selection)
    {
        if (Project == null)
            return;

        var groups = CollectRegionParts(selection);
        if (groups.Count == 0)
            return;

        double s = selection.StartTick;
        double e = selection.EndTick;
        foreach (var (trackIndex, parts) in groups)
        {
            var track = Project.Tracks[trackIndex];
            foreach (var p in parts)
            {
                var leftovers = new List<PartInfo>();
                if (p.StartPos() < s)
                    leftovers.Add(ClipPartToRange(p, p.StartPos(), s));   // 左截 [StartPos, S]
                if (p.EndPos() > e)
                    leftovers.Add(ClipPartToRange(p, e, p.EndPos()));     // 右截 [E, EndPos]
                track.RemovePart(p);
                foreach (var leftover in leftovers)
                    track.InsertPart(track.CreatePart(leftover));
            }
        }
        Project.Commit();
    }

    // 剪切选区（闸刀）= 复制裁到选区的片段 + 删除选区内片段（保留区外）。
    public void CutRegion(RegionSelection selection)
    {
        CopyRegion(selection);
        DeleteRegion(selection);
    }

    internal void ClearSelection()
    {
        if (mRegionSelection == null)
            return;

        mRegionSelection = null;
        SelectionChanged?.Invoke();
    }

    RegionSelection? mRegionSelection;

    readonly IDependency mDependency;
    readonly DisposableManager s = new();
}
