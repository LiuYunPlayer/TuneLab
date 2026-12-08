using Avalonia;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Threading;
using System.Reflection;
using TuneLab.Data;
using TuneLab.Foundation;
using TuneLab.GUI.Components;
using TuneLab.SDK;
using TuneLab.UI;
using Xunit;
using Point = Avalonia.Point;
using static TuneLab.Tests.OperationStateHarness;
using static TuneLab.Tests.OperationStateEditorTests;

namespace TuneLab.Tests;

[Collection(OperationStateCollection.Name)]
public class OperationStateViewTests(OperationStateHarness ui)
{
    [Theory]
    [InlineData("arrangement", false)]
    [InlineData("arrangement", true)]
    [InlineData("parameters", false)]
    [InlineData("parameters", true)]
    public Task SelectionDragWithoutCommandsRegistersAndReleases(string area, bool loseCapture) => ui.Run(() =>
    {
        using var host = new EditorWindow();
        if (!host.Editor.PianoWindow.IsParameterPanelVisible)
            host.Editor.PianoWindow.ToggleParameterPanel();
        Render(host.Window);
        View view = area == "arrangement" ? Find<TrackScrollView>(host.Window) : Find<AutomationRenderer>(host.Window);
        var start = ToWindow(view, new Point(65, view.Bounds.Height / 2));
        var pointer = TrackPointer(host.Window);
        var ended = new List<bool>();
        host.Document.OperationEnded += () => ended.Add(host.Document.Pushable());
        host.Window.MouseMove(start);
        host.Window.MouseDown(start, MouseButton.Left, RawInputModifiers.Shift);
        Assert.True(host.Document.IsOperating);
        Assert.False(host.Document.HasUncommittedCommands());
        Assert.False(host.Document.Pushable());
        if (loseCapture)
        {
            Assert.Same(Field<Component>(view, typeof(Container), "mMainComponent"), pointer()?.Captured);
            pointer()!.Capture(null);
            Dispatcher.UIThread.RunJobs();
            Assert.True(host.Document.Pushable());
        }
        host.Window.MouseUp(start, MouseButton.Left, RawInputModifiers.Shift);
        Assert.True(host.Document.Pushable());
        Assert.True(Assert.Single(ended));
    });

    [Theory]
    [InlineData("tempo", false)]
    [InlineData("meter", true)]
    [InlineData("seek", false)]
    public Task TimelineGesturesWithoutAMidiPartHaveExpectedOperationState(string gesture, bool loseCapture) => ui.Run(() =>
    {
        using var host = new EditorWindow();
        host.Document.SetProject(new Project(new ProjectInfo
        {
            Tempos = { new TempoInfo { Pos = 0, Bpm = 120 }, new TempoInfo { Pos = 960, Bpm = 100 } },
            TimeSignatures =
            {
                new TimeSignatureInfo { BarIndex = 0, Numerator = 4, Denominator = 4 },
                new TimeSignatureInfo { BarIndex = 1, Numerator = 3, Denominator = 4 },
            },
        }));
        Render(host.Window);
        Assert.Null(host.Editor.EditingPart.Value);
        var timeline = Find<TimelineView>(host.Editor.TrackWindow);
        var axis = host.Editor.TrackWindow.TickAxis;
        var start = gesture switch
        {
            "tempo" => ToWindow(timeline, new Point(axis.Tick2X(960) + 5, 32)),
            "meter" => ToWindow(timeline, new Point(axis.Tick2X(1920) + 5, 10)),
            _ => ToWindow(timeline, new Point(timeline.Bounds.Width * 0.7, 32)),
        };
        var pointer = TrackPointer(host.Window);
        host.Window.MouseMove(start);
        host.Window.MouseDown(start, MouseButton.Left);
        if (gesture == "seek")
            Assert.Equal("Seeking", Field<object>(timeline, "mState").ToString());
        Assert.Equal(gesture != "seek", host.Document.IsOperating);
        Assert.Equal(gesture == "seek", host.Document.Pushable());
        if (loseCapture)
        {
            Assert.Same(Field<Component>(timeline, typeof(Container), "mMainComponent"), pointer()?.Captured);
            pointer()!.Capture(null);
            Dispatcher.UIThread.RunJobs();
            Assert.True(host.Document.Pushable());
        }
        host.Window.MouseUp(start, MouseButton.Left);
        Assert.True(host.Document.Pushable());
    });

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task TimelineOperationEndedObservesTheSettledDocument(bool meter, bool move) => ui.Run(() =>
    {
        using var host = new EditorWindow();
        var timeline = Find<TimelineView>(host.Editor.TrackWindow);
        var start = ToWindow(timeline, new Point(
            host.Editor.TrackWindow.TickAxis.Tick2X(meter ? 1920 : 960) + 5, meter ? 10 : 32));
        var pushableWhenEnded = new List<bool>();
        host.Document.OperationEnded += () => pushableWhenEnded.Add(host.Document.Pushable());
        host.Window.MouseMove(start);
        host.Window.MouseDown(start, MouseButton.Left);
        Assert.True(host.Document.IsOperating);
        var end = start;
        if (move)
        {
            end += new Vector(180, 0);
            host.Window.MouseMove(end, RawInputModifiers.LeftMouseButton);
        }
        host.Window.MouseUp(end, MouseButton.Left);
        Assert.True(host.Document.Pushable());
        Assert.True(Assert.Single(pushableWhenEnded));
        if (move)
            Assert.True(host.Document.Undoable());
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ArrangementPartResizeRegistersBeforeAnyMove(bool returnToOrigin) => ui.Run(() =>
    {
        using var host = new EditorWindow();
        var view = Find<TrackScrollView>(host.Window);
        var trackWindow = host.Editor.TrackWindow;
        var part = host.Part;
        var endBefore = part.EndPos();
        var start = ToWindow(view, new Point(trackWindow.TickAxis.Tick2X(endBefore) - 2, 35));
        var ended = new List<bool>();
        host.Document.OperationEnded += () => ended.Add(host.Document.Pushable());
        host.Window.MouseMove(start);
        host.Window.MouseDown(start, MouseButton.Left);
        Assert.Equal("PartEndResizing", Field<object>(view, "mState").ToString());
        Assert.True(host.Document.IsOperating);
        Assert.False(host.Document.HasUncommittedCommands());
        if (returnToOrigin)
        {
            host.Window.MouseMove(start - new Vector(30, 0), RawInputModifiers.LeftMouseButton);
            Assert.NotEqual(endBefore, part.EndPos());
            host.Window.MouseMove(start, RawInputModifiers.LeftMouseButton);
            Assert.Equal(endBefore, part.EndPos());
            Assert.False(host.Document.Pushable());
        }
        host.Window.MouseUp(start, MouseButton.Left);
        Assert.True(host.Document.Pushable());
        Assert.True(Assert.Single(ended));
    });

    [Theory]
    [InlineData("part name")]
    [InlineData("phoneme")]
    [InlineData("bpm")]
    [InlineData("meter")]
    public Task InlineEditorsHoldTheOperationUntilEnter(string editor) => ui.Run(() =>
    {
        using var host = new EditorWindow();
        var (input, text, verify) = OpenInlineEditor(host, editor);
        Assert.True(input.IsFocused);
        Assert.True(host.Document.IsOperating);
        Assert.False(host.Document.HasUncommittedCommands());
        host.Window.KeyTextInput(text);
        SendKey(host.Window, Key.Enter);
        verify();
        Assert.True(host.Document.Pushable());
        Assert.True(host.Document.Undoable());
    });

    [Theory]
    [InlineData("part name")]
    [InlineData("phoneme")]
    [InlineData("bpm")]
    [InlineData("meter")]
    public Task InlineEditorsStayOpenOnEscapeAndReleaseOnEnter(string editor) => ui.Run(() =>
    {
        using var host = new EditorWindow();
        var (input, text, verify) = OpenInlineEditor(host, editor);
        Assert.True(input.IsFocused);
        Assert.True(host.Document.IsOperating);
        host.Window.KeyTextInput(text);
        Assert.Equal(text, input.Text);
        SendKey(host.Window, Key.Escape);
        Assert.True(input.IsVisible);
        Assert.True(host.Document.IsOperating);
        Assert.False(host.Document.Pushable());
        Assert.False(host.Document.HasUncommittedCommands());
        SendKey(host.Window, Key.Enter);
        verify();
        Assert.True(host.Document.Pushable());
        Assert.False(input.IsVisible);
        Assert.True(host.Document.Undoable());
    });

    static (TextInput Input, string Text, Action Verify) OpenInlineEditor(EditorWindow host, string editor)
    {
        TextInput input;
        Action verify;
        string text;
        var timeline = Find<TimelineView>(host.Editor.TrackWindow);
        switch (editor)
        {
            case "part name":
                var arrangement = Find<TrackScrollView>(host.Window);
                arrangement.EnterInputPartName(host.Part, 0);
                input = Field<TextInput>(arrangement, "mNameInput");
                text = "Renamed part";
                verify = () => Assert.Equal(text, host.Part.Name.Value);
                break;
            case "phoneme":
                var note = Assert.IsType<Note>(host.Part.Notes.First());
                note.SynthesizedSyllable = new SynthesizedSyllable([], [new() { Symbol = "a", Duration = 0.5, StretchWeight = 1 }], 0);
                var piano = Find<PianoScrollView>(host.Window);
                piano.EnterInputPhoneme(note, 0);
                input = Field<TextInput>(piano, "mPhonemeInput");
                text = "o";
                verify = () => Assert.Equal(text, ((INote)note).DisplayPhonemes[0].Symbol);
                break;
            case "bpm":
                timeline.EnterInputBpm(host.Project.TempoManager.Tempos[0]);
                input = Field<TextInput>(timeline, "mBpmInput");
                text = "132";
                verify = () => Assert.Equal(132, host.Project.TempoManager.Tempos[0].Bpm);
                break;
            default:
                timeline.EnterInputMeter(host.Project.TimeSignatureManager.TimeSignatures[0]);
                input = Field<TextInput>(timeline, "mMeterInput");
                text = "5/8";
                verify = () => Assert.Equal(5, host.Project.TimeSignatureManager.TimeSignatures[0].Numerator);
                break;
        }

        return (input, text, verify);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task AnchorValueRegistersOnTypingThenCommitsOrCancels(bool cancel) => ui.Run(() =>
    {
        using var host = new EditorWindow();
        var key = AutomationKey.Voice(ConstantDefine.VolumeID);
        var automation = Assert.IsAssignableFrom<IAutomation>(host.Part.AddEffectiveAutomation(key));
        automation.InsertPoint(new AnchorPoint(480, 2));
        host.Document.Commit();
        host.Editor.PianoTool.Value = PianoTool.Anchor;
        host.Editor.PianoWindow.EditInFocusedPanel(key);
        Assert.Single(automation.Points).Select();
        Render(host.Window);
        var renderer = Find<AutomationRenderer>(host.Window);
        renderer.RefreshAnchorValueInput();
        Render(host.Window);
        var input = Field<TextInput>(renderer, "mAnchorValueInput");
        Assert.True(input.IsVisible);
        Assert.True(input.Focus());
        input.SelectAll();
        Assert.True(host.Document.Pushable());
        host.Window.KeyTextInput("7");
        Assert.True(host.Document.IsOperating);
        Assert.False(host.Document.HasUncommittedCommands());
        SendKey(host.Window, cancel ? Key.Escape : Key.Enter);
        Assert.True(host.Document.Pushable());
        var point = Assert.Single(automation.Points);
        Assert.Equal(cancel ? 2 : 7, point.Value + automation.DefaultValue.Value);
    });

    [Fact]
    public Task PhonemeBufferRegistersOnProjectAndProtectsAnotherPendingEdit() => ui.Run(() =>
    {
        using var host = new EditorWindow();
        var sidebar = Field<NotePropertySideBarContentProvider>(host.Editor, "mNotePropertySideBarContentProvider");
        var bufferType = typeof(NotePropertySideBarContentProvider)
            .GetNestedType("PhonemeBufferDocument", BindingFlags.NonPublic)!;
        var bufferDocument = Assert.IsAssignableFrom<DataDocument>(Activator.CreateInstance(bufferType, host.Part));
        var buffer = new DataPropertyObject(bufferDocument);
        var note = host.Part.Notes.First();
        Assert.IsType<Note>(note).SynthesizedSyllable = new SynthesizedSyllable(
            [], [new() { Symbol = "a", Duration = 0.5, StretchWeight = 1 }], 0);
        using var operation = buffer.BeginOperation();
        buffer.SetValue("level", 8);
        Assert.True(host.Document.IsOperating);
        Assert.False(host.Document.Pushable());
        Assert.False(host.Document.HasUncommittedCommands());
        Assert.True(bufferDocument.HasUncommittedCommands());
        var members = new (INote, int, DataPropertyObject)[] { (note, 0, buffer) };

        host.Part.Name.Set("Other editor is typing");
        var head = host.Document.Head;
        Invoke(sidebar, "PinAndApply", (object)members);
        Assert.False(note.HasPinnedPhonemes);
        Assert.Equal(head, host.Document.Head);
        Assert.True(host.Document.HasUncommittedCommands());
        Assert.True(host.Document.Discard());
        Assert.Equal("First", host.Part.Name.Value);

        Invoke(sidebar, "PinAndApply", (object)members);
        Assert.True(note.HasPinnedPhonemes);
        Assert.Equal(8, note.Phonemes[0].Properties.DoubleField("level", 0).Value);
        operation.Dispose();
        Assert.True(host.Document.Pushable());
        Assert.True(host.Document.Undo());
        Assert.False(note.HasPinnedPhonemes);
    });
}
