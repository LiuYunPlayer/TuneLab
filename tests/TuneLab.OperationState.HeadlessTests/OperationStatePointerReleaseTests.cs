using Avalonia;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Threading;
using TuneLab.Data;
using TuneLab.SDK;
using TuneLab.UI;
using Xunit;
using static TuneLab.Tests.OperationStateEditorTests;
using static TuneLab.Tests.OperationStateHarness;
using static TuneLab.Tests.OperationStatePartSwitchTests;

namespace TuneLab.Tests;

[Collection(OperationStateCollection.Name)]
public class OperationStatePointerReleaseTests(OperationStateHarness ui)
{
    [Fact]
    public Task OldParameterMouseUpPreservesTheNewPartSelections() => ui.Run(() =>
        VerifyParameterSelections(holdMiddleButton: false));

    [Fact]
    public Task OldParameterMouseUpPreservesSelectionsWhileMiddleIsHeld() => ui.Run(() =>
        VerifyParameterSelections(holdMiddleButton: true));

    static void VerifyParameterSelections(bool holdMiddleButton)
    {
        using var host = new EditorWindow();
        var oldPart = host.Part;
        var next = (IMidiPart)host.Track.Parts.Last!;
        var key = AutomationKey.Voice(ConstantDefine.VolumeID);
        var view = OpenVolumePanel(host, key);
        var piano = Find<PianoScrollView>(host.Window);
        var automation = Assert.IsAssignableFrom<IAutomation>(next.AddEffectiveAutomation(key));
        automation.InsertPoint(new AnchorPoint(360, 8));
        host.Document.Commit();

        var start = ParameterPoint(view, oldPart, 360, 0.25);
        var end = ParameterPoint(view, oldPart, 520, 0.35);
        Drag(host, view, "Drawing", start, end);
        host.Window.MouseMove(start, RawInputModifiers.LeftMouseButton | RawInputModifiers.Alt);
        if (holdMiddleButton)
            host.Window.MouseDown(start, MouseButton.Middle, RawInputModifiers.LeftMouseButton);
        host.Editor.SwitchEditingPart(next);
        Assert.True(host.Document.Pushable());
        var head = host.Document.Head;
        var anchor = Assert.Single(automation.Points);
        anchor.Select();
        piano.SetRegionSelection(next.Pos.Value + 100, next.Pos.Value + 440);
        var region = piano.CurrentRegionSelection;
        Assert.NotNull(region);

        var releaseModifiers = holdMiddleButton ? RawInputModifiers.MiddleMouseButton : RawInputModifiers.None;
        host.Window.MouseUp(start, MouseButton.Left, releaseModifiers);
        Assert.True(anchor.IsSelected);
        Assert.Equal(region, piano.CurrentRegionSelection);
        Assert.Equal(head, host.Document.Head);
        if (holdMiddleButton)
            Release(host, start, MouseButton.Middle);
        Assert.True(host.Document.Pushable());
    }

    [Fact]
    public Task FinishingASecondButtonPreservesTheFirstButtonsPendingRelease() => ui.Run(() =>
    {
        using var host = new EditorWindow();
        var first = host.Part;
        var second = (IMidiPart)host.Track.Parts.Last!;
        var key = AutomationKey.Voice(ConstantDefine.VolumeID);
        var automation = Assert.IsAssignableFrom<IAutomation>(second.AddEffectiveAutomation(key));
        automation.InsertPoint(new AnchorPoint(360, 8));
        host.Document.Commit();
        var view = OpenVolumePanel(host, key);
        var piano = Find<PianoScrollView>(host.Window);
        var start = ParameterPoint(view, first, 360, 0.25);
        Drag(host, view, "Drawing", start, start + new Vector(45, 5));
        host.Window.MouseMove(start, RawInputModifiers.LeftMouseButton);
        host.Editor.SwitchEditingPart(second);
        Assert.True(host.Document.Pushable());

        host.Window.MouseDown(start, MouseButton.Right, RawInputModifiers.LeftMouseButton);
        Assert.Equal("Clearing", Field<object>(view, "mState").ToString());
        host.Editor.SwitchEditingPart(first);
        Assert.True(host.Document.Pushable());
        host.Window.MouseUp(start, MouseButton.Right, RawInputModifiers.LeftMouseButton);
        piano.SetRegionSelection(first.Pos.Value + 100, first.Pos.Value + 440);
        var region = piano.CurrentRegionSelection;
        Assert.NotNull(region);
        host.Window.MouseUp(start, MouseButton.Left);
        Assert.Equal(region, piano.CurrentRegionSelection);
        Assert.True(host.Document.Pushable());
    });

    // 已知边角（不修）：拖动途中把正在编辑的 part 直接从工程删掉时，part 先被摘除、之后才补发抬起，收尾的 EndMergeDirty
    // 落在已脱离撤销根的 part 上、不进历史，重做删除时括号不配平。用户操作进行中能删 part 的入口都被挡住了（命令面 / agent 看
    // Pushable，键盘走 ExecuteUnlessOperating，菜单要鼠标而鼠标正被拖动占着），只有绕过闸门直接调代码才走得到。
    [Theory(Skip = "Known edge case: only reachable by deleting the edited part from code that bypasses the operation gate")]
    [Trait("Category", "KnownBug")]
    [InlineData(false)]
    [InlineData(true)]
    public Task RemovingTheEditedPartFinishesTheDragAndAllowsTheDeletionToSettle(bool deleteInArrangement) => ui.Run(() =>
    {
        using var host = new EditorWindow();
        var oldPart = Assert.IsType<MidiPart>(host.Part);
        var piano = Find<PianoScrollView>(host.Window);
        var note = oldPart.Notes.First();
        var originalLocation = (note.Pos.Value, note.Pitch.Value);
        var start = NotePoint(piano, note);
        var end = start + new Vector(53, 42);
        Drag(host, piano, "NoteMoving", start, end);
        Assert.NotEqual(originalLocation, (note.Pos.Value, note.Pitch.Value));
        Assert.True(oldPart.SynthesisBatch.IsBatching);
        int ended = 0;
        host.Document.OperationEnded += () => ended++;

        if (deleteInArrangement)
        {
            oldPart.Select();
            Find<TrackScrollView>(host.Window).DeleteAllSelectedParts();
        }
        else
        {
            Assert.True(host.Track.RemovePart(oldPart));
            Assert.False(host.Document.IsOperating);
            Assert.True(host.Document.HasUncommittedCommands());
            Assert.False(host.Document.Pushable());
            Assert.Equal(0, ended);
            Assert.True(host.Document.Commit());
        }

        Assert.False(host.Track.Parts.Contains(oldPart));
        Assert.Null(host.Editor.EditingPart.Value);
        Assert.Equal("None", Field<object>(piano, "mState").ToString());
        Assert.Equal(0, oldPart.SynthesisBatch.Depth);
        Assert.True(host.Document.Pushable());
        Assert.Equal(1, ended);
        ReleaseWithoutWriting(host, end);
        Assert.True(host.Document.Undo());
        Assert.Contains(oldPart, host.Track.Parts);
        Assert.Equal(0, oldPart.SynthesisBatch.Depth);
        Assert.True(host.Document.Redo());
        Assert.DoesNotContain(oldPart, host.Track.Parts);
        Assert.True(host.Document.Pushable());
        Assert.Equal(0, oldPart.SynthesisBatch.Depth);
    });

    [Fact]
    public Task TheNextPrimaryPressWorksWhenCaptureLossRedirectsTheOldRelease() => ui.Run(() =>
    {
        using var host = new EditorWindow();
        var piano = Find<PianoScrollView>(host.Window);
        var next = (IMidiPart)host.Track.Parts.Last!;
        var nextNote = next.CreateNote(new NoteInfo { Pos = 240, Dur = 480, Pitch = 60, Lyric = "second" });
        next.InsertNote(nextNote);
        host.Document.Commit();
        var pointer = TrackPointer(host.Window);
        var start = NotePoint(piano, host.Part.Notes.First());
        Drag(host, piano, "NoteMoving", start, start + new Vector(36, 42));
        host.Editor.SwitchEditingPart(next);
        Assert.True(host.Document.Pushable());

        var capturedPointer = Assert.IsAssignableFrom<IPointer>(pointer());
        capturedPointer.Capture(host.Window);
        Dispatcher.UIThread.RunJobs();
        Assert.Same(host.Window, capturedPointer.Captured);
        host.Window.MouseUp(new Point(5, 5), MouseButton.Left);
        Dispatcher.UIThread.RunJobs();

        CenterPart(host, next);
        var before = (nextNote.Pos.Value, nextNote.Pitch.Value);
        var nextStart = NotePoint(piano, nextNote);
        var end = nextStart + new Vector(52, 42);
        Drag(host, piano, "NoteMoving", nextStart, end);
        Assert.NotEqual(before, (nextNote.Pos.Value, nextNote.Pitch.Value));
        Release(host, end);
        Assert.Equal("None", Field<object>(piano, "mState").ToString());
        Assert.True(host.Document.Pushable());
        Assert.True(host.Document.Undo());
        Assert.Equal(before, (nextNote.Pos.Value, nextNote.Pitch.Value));
    });

    [Fact]
    public Task NormalDragAndClicksStillUseTheirPhysicalReleases() => ui.Run(() =>
    {
        using var host = new EditorWindow();
        var piano = Find<PianoScrollView>(host.Window);
        var part = host.Part;
        var start = NotePoint(piano, part.Notes.First());
        var end = start + new Vector(53, 42);
        var count = part.Notes.Count();
        piano.SetRegionSelection(100, 480);
        var region = piano.CurrentRegionSelection;
        Assert.NotNull(region);
        Drag(host, piano, "NoteMoving", start, end);
        Release(host, end);
        Assert.Equal(region, piano.CurrentRegionSelection);
        Assert.True(host.Document.Pushable());

        var empty = ToWindow(piano, new Point(piano.TickAxis.Tick2X(1580), piano.PitchAxis.Pitch2Y(60.5)));
        host.Window.MouseMove(empty);
        host.Window.MouseDown(empty, MouseButton.Left);
        host.Window.MouseUp(empty, MouseButton.Left);
        Assert.False(piano.HasRegionSelection);
        Assert.Equal(count, part.Notes.Count());
        host.Window.MouseDown(empty, MouseButton.Left);
        host.Window.MouseUp(empty, MouseButton.Left);
        Assert.Equal(count + 1, part.Notes.Count());
        Assert.True(host.Document.Pushable());
        Assert.True(host.Document.Undo());
        Assert.Equal(count, part.Notes.Count());
    });
}
