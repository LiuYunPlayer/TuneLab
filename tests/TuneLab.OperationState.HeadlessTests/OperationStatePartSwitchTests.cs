using Avalonia;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Threading;
using TuneLab.Data;
using TuneLab.GUI.Components;
using TuneLab.SDK;
using TuneLab.UI;
using Xunit;
using static TuneLab.Tests.OperationStateEditorTests;
using static TuneLab.Tests.OperationStateHarness;

namespace TuneLab.Tests;

[Collection(OperationStateCollection.Name)]
public class OperationStatePartSwitchTests(OperationStateHarness ui)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ParameterBrushCommitsAndIgnoresTheOldMouseUp(bool closePart) => ui.Run(() =>
    {
        using var host = new EditorWindow();
        var previous = host.Part;
        var next = (IMidiPart)host.Track.Parts.Last!;
        var key = AutomationKey.Voice(ConstantDefine.VolumeID);
        var view = OpenVolumePanel(host, key);
        var ended = new List<bool>();
        host.Document.OperationEnded += () => ended.Add(host.Document.Pushable());
        var start = ParameterPoint(view, previous, 360, 0.25);
        var end = ParameterPoint(view, previous, 520, 0.3);
        Drag(host, view, "Drawing", start, end);
        var painted = AutomationData(previous, key);
        Assert.NotEmpty(painted);
        host.Editor.SwitchEditingPart(closePart ? null : next);
        Assert.True(host.Document.Pushable());
        Assert.True(Assert.Single(ended));
        Assert.Equal(painted, AutomationData(previous, key));
        Assert.Null(next.GetEffectiveAutomation(key));
        ReleaseWithoutWriting(host, end);
        Assert.Null(next.GetEffectiveAutomation(key));
        Assert.True(Assert.Single(ended));
        Assert.True(host.Document.Undo());
        Assert.Null(previous.GetEffectiveAutomation(key));
        Assert.False(host.Document.Undoable());
    });

    [Fact]
    public Task ParameterBrushEndsWithOneSettledNotification() => ui.Run(() =>
    {
        using var host = new EditorWindow();
        var view = OpenVolumePanel(host, AutomationKey.Voice(ConstantDefine.VolumeID));
        var point = ToWindow(view, new Point(view.TickAxis.Tick2X(480), view.Bounds.Height / 4));
        var ended = new List<bool>();
        host.Document.OperationEnded += () => ended.Add(host.Document.Pushable());
        host.Window.MouseMove(point);
        host.Window.MouseDown(point, MouseButton.Left);
        Assert.Equal("Drawing", Field<object>(view, "mState").ToString());
        Assert.True(host.Document.HasUncommittedCommands());
        host.Window.MouseUp(point, MouseButton.Left);
        Assert.True(Assert.Single(ended));
        Assert.True(host.Document.Undoable());
    });

    [Fact]
    public Task FirstNoteDragAfterChangingPartsMovesOnlyTheNewPart() => ui.Run(() =>
    {
        using var host = new EditorWindow();
        var previous = host.Part;
        var next = (IMidiPart)host.Track.Parts.Last!;
        var oldNote = previous.Notes.First();
        var newNote = next.CreateNote(new NoteInfo { Pos = 240, Dur = 480, Pitch = 60, Lyric = "new" });
        next.InsertNote(newNote);
        host.Document.Commit();
        var originalOldLocation = (oldNote.Pos.Value, oldNote.Pitch.Value);
        var originalNewLocation = (newNote.Pos.Value, newNote.Pitch.Value);
        var preparationHead = host.Document.Head;
        var piano = Find<PianoScrollView>(host.Window);
        var oldPoint = NotePoint(piano, oldNote);
        var oldEnd = oldPoint + new Vector(53, 34);
        Drag(host, piano, "NoteMoving", oldPoint, oldEnd);
        var movedOldLocation = (oldNote.Pos.Value, oldNote.Pitch.Value);
        Assert.NotEqual(originalOldLocation, movedOldLocation);
        host.Editor.SwitchEditingPart(next);
        Assert.Equal(movedOldLocation, (oldNote.Pos.Value, oldNote.Pitch.Value));
        Assert.True(host.Document.Pushable());
        Assert.Equal(originalNewLocation, (newNote.Pos.Value, newNote.Pitch.Value));
        ReleaseWithoutWriting(host, oldEnd);
        CenterPart(host, next);
        var newPoint = NotePoint(piano, newNote);
        var newEnd = newPoint + new Vector(91, 34);
        Drag(host, piano, "NoteMoving", newPoint, newEnd);
        Assert.Equal(movedOldLocation, (oldNote.Pos.Value, oldNote.Pitch.Value));
        Release(host, newEnd);
        Assert.True(host.Document.Pushable());
        Assert.NotEqual(originalNewLocation, (newNote.Pos.Value, newNote.Pitch.Value));
        Assert.Equal(new[] { newNote }, next.Notes.ToArray());
        Assert.True(host.Document.Undo());
        Assert.Equal(originalNewLocation, (newNote.Pos.Value, newNote.Pitch.Value));
        Assert.Equal(movedOldLocation, (oldNote.Pos.Value, oldNote.Pitch.Value));
        Assert.True(host.Document.Undo());
        Assert.Equal(originalOldLocation, (oldNote.Pos.Value, oldNote.Pitch.Value));
        Assert.Equal(preparationHead, host.Document.Head);
    });

    [Fact]
    public Task PhysicalMouseUpAfterPartSwitchPreservesTheNewPartRegion() => ui.Run(() =>
    {
        using var host = new EditorWindow();
        var piano = Find<PianoScrollView>(host.Window);
        var next = (IMidiPart)host.Track.Parts.Last!;
        var point = NotePoint(piano, host.Part.Notes.First());
        host.Window.MouseMove(point);
        host.Window.MouseDown(point, MouseButton.Left);
        Assert.Equal("NoteMoving", Field<object>(piano, "mState").ToString());
        host.Editor.SwitchEditingPart(next);
        Assert.True(host.Document.Pushable());
        piano.SetRegionSelection(next.Pos.Value + 100, next.Pos.Value + 220);
        Assert.True(piano.HasRegionSelection);
        Release(host, point);
        Assert.True(piano.HasRegionSelection, "The previous part's mouse-up must preserve the new part's selection.");
    });

    [Fact]
    public Task FirstParameterStrokeAfterChangingPartsUsesOnlyItsOwnStroke() => ui.Run(() =>
    {
        using var host = new EditorWindow();
        var previous = host.Part;
        var next = (IMidiPart)host.Track.Parts.Last!;
        var key = AutomationKey.Voice(ConstantDefine.VolumeID);
        var view = OpenVolumePanel(host, key);
        var first = ParameterPoint(view, previous, 360, 0.25);
        var firstEnd = ParameterPoint(view, previous, 480, 0.3);
        Drag(host, view, "Drawing", first, firstEnd);
        var painted = AutomationData(previous, key);
        Assert.NotEmpty(painted);
        host.Editor.SwitchEditingPart(next);
        Assert.True(host.Document.Pushable());
        Assert.Equal(painted, AutomationData(previous, key));
        Assert.Null(next.GetEffectiveAutomation(key));
        ReleaseWithoutWriting(host, firstEnd);
        CenterPart(host, next);
        var second = ParameterPoint(view, next, 1440, 0.33);
        var secondEnd = ParameterPoint(view, next, 1560, 0.4);
        Drag(host, view, "Drawing", second, secondEnd);
        Release(host, secondEnd);
        Assert.True(host.Document.Pushable());
        var automation = Assert.IsAssignableFrom<IAutomation>(next.GetEffectiveAutomation(key));
        Assert.NotEmpty(automation.Points);
        var positions = automation.Points.Select(point => point.Pos).ToArray();
        Assert.True(positions.All(tick => tick > 1000), $"Expected only the new stroke near tick 1440, got [{string.Join(", ", positions)}].");
        Assert.Equal(painted, AutomationData(previous, key));
        Assert.True(host.Document.Undo());
        Assert.Null(next.GetEffectiveAutomation(key));
        Assert.Equal(painted, AutomationData(previous, key));
        Assert.True(host.Document.Undo());
        Assert.Null(previous.GetEffectiveAutomation(key));
        Assert.False(host.Document.Undoable());
    });

    internal static void Drag(EditorWindow host, View view, string state, Point start, Point end, MouseButton button = MouseButton.Left)
    {
        host.Window.MouseMove(start);
        host.Window.MouseDown(start, button, RawInputModifiers.Alt);
        Assert.Equal(state, Field<object>(view, "mState").ToString());
        Assert.True(host.Document.IsOperating);
        var heldButton = button == MouseButton.Right ? RawInputModifiers.RightMouseButton : RawInputModifiers.LeftMouseButton;
        host.Window.MouseMove(end, heldButton | RawInputModifiers.Alt);
        Assert.False(host.Document.Pushable());
    }

    internal static void Release(EditorWindow host, Point point, MouseButton button = MouseButton.Left)
    {
        host.Window.MouseUp(point, button, RawInputModifiers.Alt);
        Dispatcher.UIThread.RunJobs();
    }

    internal static void ReleaseWithoutWriting(EditorWindow host, Point point, MouseButton button = MouseButton.Left)
    {
        var head = host.Document.Head;
        Release(host, point, button);
        Assert.Equal(head, host.Document.Head);
        Assert.True(host.Document.Pushable());
    }

    internal static void CenterPart(EditorWindow host, IMidiPart part)
    {
        host.Editor.PianoTickAxis.MoveTickToX(part.Pos.Value, 32);
        host.Editor.PianoPitchAxis.MovePitchToY(60.5, 75);
        Render(host.Window);
    }

    internal static Point ParameterPoint(AutomationRenderer renderer, IMidiPart part, double tick, double heightFraction) =>
        ToWindow(renderer, new Point(renderer.TickAxis.Tick2X(part.Pos.Value + tick), renderer.Bounds.Height * heightFraction));

    internal static (double Tick, double Value)[] AutomationData(IMidiPart part, AutomationKey key) =>
        part.GetEffectiveAutomation(key)?.Points.Select(point => (point.Pos, point.Value)).ToArray() ?? [];

    internal static AutomationRenderer OpenVolumePanel(EditorWindow host, AutomationKey key)
    {
        host.Editor.PianoTool.Value = PianoTool.Note;
        host.Editor.PianoWindow.EditInFocusedPanel(key);
        Render(host.Window);
        return Find<AutomationRenderer>(host.Window);
    }
}
