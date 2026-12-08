using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using TuneLab.Commands;
using TuneLab.Commands.Handlers;
using TuneLab.Data;
using TuneLab.GUI.Components;
using TuneLab.Input;
using TuneLab.Scripting;
using TuneLab.UI;
using TuneLab.Utils;
using Xunit;
using static TuneLab.Tests.OperationStateHarness;

namespace TuneLab.Tests;

[Collection(OperationStateCollection.Name)]
public class OperationStateEditorTests(OperationStateHarness ui)
{
    sealed class AutoPolicy : IAuthorizationPolicy
    {
        public AuthorizationMode Mode => AuthorizationMode.Auto;
        public bool CanAsk => false;
        public Task<AuthorizationDecision> AskAsync(AuthorizationRequest request, CancellationToken cancellationToken)
            => throw new InvalidOperationException("Auto authorization must not prompt.");
    }

    [Fact]
    public Task CommandsRejectAnOperationWithoutCommandsAndResumeAfterward() => ui.Run(async () =>
    {
        using var host = new EditorWindow();
        var context = HostCommandContext.Provider!() with { Authorization = new AutoPolicy() };
        var preset = new PresetApplyCommand();
        var reveal = new EditorRevealCommand();
        var first = host.Part;
        var second = host.Track.Parts.Last;
        using (first.BeginOperation())
        {
            Assert.False(host.Document.HasUncommittedCommands());
            var applyResult = await preset.ExecuteAsync(CommandArgs.Parse("""{"track":1,"part":1}"""), context, default);
            Assert.Equal("busy", applyResult.Error?.Code);
            var revealResult = await reveal.ExecuteAsync(CommandArgs.Parse("""{"track":1,"part":2,"open":true}"""), context, default);
            Assert.Equal("busy", revealResult.Error?.Code);
            Assert.Same(first, host.Editor.EditingPart.Value);
        }

        var apply = await preset.ExecuteAsync(CommandArgs.Parse("""{"track":1,"part":1}"""), context, default);
        Assert.Equal("applied", apply.Data?["outcome"]?.GetValue<string>());
        var opened = await reveal.ExecuteAsync(CommandArgs.Parse("""{"track":1,"part":2,"open":true}"""), context, default);
        Assert.False(opened.IsError, opened.Error?.Message);
        Assert.Same(second, host.Editor.EditingPart.Value);
        return true;
    });

    [Fact]
    public Task ScriptExecutorRetriesAfterTheUserFinishes() => ui.Run(async () =>
    {
        using var host = new EditorWindow();
        var context = HostCommandContext.Provider!() with { Authorization = new AutoPolicy() };
        var part = host.Part;
        var script = """tl.currentProject().tracks()[0].parts()[0].name = "Edited by script";""";
        using var operation = part.BeginOperation();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var pending = ScriptWriteExecutor.RunAsync(context, host.Project, script, null, timeout.Token);
        Assert.False(pending.IsCompleted);
        Assert.Equal("First", part.Name.Value);
        Assert.False(host.Document.HasUncommittedCommands());

        operation.Dispose();
        var applied = await pending;
        Assert.False(applied.IsError, applied.Error?.Message);
        Assert.Equal("applied", applied.Data?["outcome"]?.GetValue<string>());
        Assert.Equal("Edited by script", part.Name.Value);
        Assert.True(host.Document.Undo());
        Assert.Equal("First", part.Name.Value);
        return true;
    });

    [Fact]
    public Task ActionCommandAndKeyboardBlockProjectEditsButAllowAppState() => ui.Run(async () =>
    {
        using var host = new EditorWindow();
        var context = HostCommandContext.Current with { Authorization = new AutoPolicy() };
        var command = new ActionRunCommand();
        var note = host.Part.Notes.First();
        note.Select();
        var piano = Find<PianoScrollView>(host.Window);
        Assert.True(Field<Component>(piano, typeof(Container), "mMainComponent").Focus());
        using (host.Part.BeginOperation())
        {
            SendKey(host.Window, Key.Up, RawInputModifiers.Shift);
            Assert.Equal(60, note.Pitch.Value);
            var blocked = await command.ExecuteAsync(CommandArgs.Parse("""{"id":"note.octaveUp"}"""), context, default);
            Assert.Equal("unavailable_meanwhile", blocked.Data?["outcome"]?.GetValue<string>());
            Assert.Equal(60, note.Pitch.Value);
            var allowed = await command.ExecuteAsync(CommandArgs.Parse("""{"id":"tool.pitch"}"""), context, default);
            Assert.Equal("ran", allowed.Data?["outcome"]?.GetValue<string>());
            Assert.Equal(PianoTool.Pitch, host.Editor.PianoTool.Value);
        }
        host.Editor.PianoTool.Value = PianoTool.Note;
        SendKey(host.Window, Key.Up, RawInputModifiers.Shift);
        Assert.Equal(72, note.Pitch.Value);
        return true;
    });

    [Theory]
    [InlineData("release")]
    [InlineData("capture lost")]
    [InlineData("return to origin")]
    public Task PianoNoteDragReleasesOperation(string exit) => ui.Run(() =>
    {
        using var host = new EditorWindow();
        var piano = Find<PianoScrollView>(host.Window);
        var start = NotePoint(piano, host.Part.Notes.First());
        var pointer = TrackPointer(host.Window);
        var ended = new List<bool>();
        host.Document.OperationEnded += () => ended.Add(host.Document.Pushable());
        host.Window.MouseMove(start);
        host.Window.MouseDown(start, MouseButton.Left);
        Assert.True(host.Document.IsOperating,
            $"Expected a piano operation at {start}, hit {host.Window.GetVisualAt(start)?.GetType().Name}, capture {pointer()?.Captured?.GetType().Name}.");
        Assert.False(host.Document.Pushable());

        if (exit == "return to origin")
        {
            host.Window.MouseMove(start + new Vector(50, 0), RawInputModifiers.LeftMouseButton);
            host.Window.MouseMove(start, RawInputModifiers.LeftMouseButton);
            Assert.True(host.Document.IsOperating);
            Assert.False(host.Document.Pushable());
        }
        if (exit == "capture lost")
        {
            Assert.NotNull(pointer());
            pointer()!.Capture(null);
            Dispatcher.UIThread.RunJobs();
            Assert.True(host.Document.Pushable());
        }

        host.Window.MouseUp(start, MouseButton.Left);
        Assert.False(host.Document.IsOperating);
        Assert.True(host.Document.Pushable());
        Assert.True(Assert.Single(ended));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ChangingThePartDuringANoteDragCommitsThePendingChanges(bool switchToAnother) => ui.Run(() =>
    {
        using var host = new EditorWindow();
        var piano = Find<PianoScrollView>(host.Window);
        var note = host.Part.Notes.First();
        var originalLocation = (note.Pos.Value, note.Pitch.Value);
        var start = NotePoint(piano, note);
        host.Window.MouseMove(start);
        host.Window.MouseDown(start, MouseButton.Left, RawInputModifiers.Alt);
        Assert.Equal("NoteMoving", Field<object>(piano, "mState").ToString());
        var moved = start + new Vector(73, 34);
        host.Window.MouseMove(moved, RawInputModifiers.LeftMouseButton | RawInputModifiers.Alt);
        Assert.True(host.Document.IsOperating);
        var movedLocation = (note.Pos.Value, note.Pitch.Value);
        Assert.NotEqual(originalLocation, movedLocation);

        var next = (IMidiPart)host.Track.Parts.Last!;
        host.Editor.SwitchEditingPart(switchToAnother ? next : null);
        var settledHead = host.Document.Head;
        Assert.True(host.Document.Pushable());
        Assert.True(host.Document.Undoable());
        Assert.Equal(movedLocation, (note.Pos.Value, note.Pitch.Value));
        host.Window.MouseUp(moved, MouseButton.Left, RawInputModifiers.Alt);
        Dispatcher.UIThread.RunJobs();
        Assert.True(host.Document.Pushable());
        Assert.Equal(movedLocation, (note.Pos.Value, note.Pitch.Value));
        Assert.Equal(settledHead, host.Document.Head);
        Assert.Equal(switchToAnother ? next : null, host.Editor.EditingPart.Value);
        Assert.True(host.Document.Undo());
        Assert.Equal(originalLocation, (note.Pos.Value, note.Pitch.Value));
        Assert.False(host.Document.Undoable());
    });

    [Fact]
    public Task LyricTabCommitsAndTransfersToTheNextNote() => ui.Run(() =>
    {
        using var host = new EditorWindow();
        var piano = Find<PianoScrollView>(host.Window);
        var notes = host.Part.Notes.ToArray();
        var input = Field<TextInput>(piano, "mLyricInput");
        piano.EnterInputLyric(notes[0]);
        Assert.True(input.IsFocused);
        Assert.False(host.Document.Pushable());
        host.Window.KeyTextInput("first");
        SendKey(host.Window, Key.Tab);
        Assert.Equal("first", notes[0].Lyric.Value);
        Assert.Equal("so", input.Text);
        Assert.True(input.IsFocused);
        Assert.False(host.Document.Pushable());
        host.Window.KeyTextInput("second");
        SendKey(host.Window, Key.Enter);
        Assert.Equal("second", notes[1].Lyric.Value);
        Assert.True(host.Document.Pushable());
    });

    [Fact]
    public Task LyricEscapeLeavesTheInputOpenUntilEnter() => ui.Run(() =>
    {
        using var host = new EditorWindow();
        var piano = Find<PianoScrollView>(host.Window);
        var note = host.Part.Notes.First();
        piano.EnterInputLyric(note);
        var input = Field<TextInput>(piano, "mLyricInput");
        Assert.True(input.IsFocused);
        host.Window.KeyTextInput("edited");
        SendKey(host.Window, Key.Escape);
        Assert.True(input.IsVisible);
        Assert.True(host.Document.IsOperating);
        Assert.False(host.Document.Pushable());
        Assert.Equal("la", note.Lyric.Value);
        SendKey(host.Window, Key.Enter);
        Assert.Equal("edited", note.Lyric.Value);
        Assert.False(input.IsVisible);
        Assert.True(host.Document.Pushable());
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task LyricCompletionReleasesTheOriginalDocumentAfterPartChanges(bool delete) => ui.Run(() =>
    {
        using var host = new EditorWindow();
        var piano = Find<PianoScrollView>(host.Window);
        var note = host.Part.Notes.First();
        piano.EnterInputLyric(note);
        Assert.True(host.Document.IsOperating);
        host.Window.KeyTextInput("completed");
        if (delete)
        {
            Assert.True(host.Track.RemovePart(host.Part));
            host.Document.Commit();
        }
        else
        {
            host.Editor.SwitchEditingPart(host.Track.Parts.Last);
        }
        Invoke(piano, "OnLyricInputComplete");
        Assert.False(host.Document.IsOperating);
        Assert.True(host.Document.Pushable());
    });

    [Fact]
    public Task MenuActionExecutesWhileTheContextMenuHoldsTheOperation() => ui.Run(() =>
    {
        using var host = new EditorWindow();
        var piano = Find<PianoScrollView>(host.Window);
        var note = host.Part.Notes.First();
        var position = NotePoint(piano, note);
        host.Window.MouseMove(position);
        host.Window.MouseDown(position, MouseButton.Right);
        host.Window.MouseUp(position, MouseButton.Right);
        var menu = OperationStateMenuTests.CurrentExplicitMenu();
        try
        {
            Assert.True(menu.IsOpen);
            Assert.True(host.Document.IsOperating);
            Assert.NotNull(ActionRegistry.ExecuteUnlessOperating("note.octaveUp"));
            Assert.Equal(60, note.Pitch.Value);
            Render(host.Window);
            var item = Assert.Single(menu.Items.OfType<MenuItem>(), item =>
                item.InputGesture is { Key: Key.Up, KeyModifiers: KeyModifiers.Shift });
            ClickMenuItem(item);
            Assert.Equal(72, note.Pitch.Value);
        }
        finally
        {
            menu.Close();
        }
        Assert.True(host.Document.Pushable());
    });

    [Fact]
    public Task EmptyAndReplacedContextMenusReleaseTheirOperations() => ui.Run(() =>
    {
        using var host = new EditorWindow();
        var piano = Find<PianoScrollView>(host.Window);
        var empty = new ContextMenu();
        piano.OpenContextMenu(empty, host.Part);
        Assert.False(empty.IsOpen);
        Assert.True(host.Document.Pushable());

        var first = new ContextMenu { Items = { new MenuItem { Header = "First" } } };
        var second = new ContextMenu { Items = { new MenuItem { Header = "Second" } } };
        int ended = 0;
        host.Document.OperationEnded += () => ended++;
        piano.OpenContextMenu(first, host.Part);
        try
        {
            Assert.True(first.IsOpen);
            Assert.False(host.Document.Pushable());
            piano.OpenContextMenu(second, host.Part);
            Assert.False(first.IsOpen);
            Assert.True(second.IsOpen);
            Assert.False(host.Document.Pushable());
            Assert.Equal(0, ended);
        }
        finally
        {
            second.Close();
            first.Close();
        }
        Assert.True(host.Document.Pushable());
        Assert.Equal(1, ended);
    });

    [Theory]
    [InlineData("mouse")]
    [InlineData("enter")]
    [InlineData("submenu")]
    public Task ActivatingAScriptToolInTheContextMenuRunsTheSelectedTool(string activation) =>
        ui.Run(() => VerifyScriptToolActivation(activation));

    // Space doesn't activate a menu item, so it must not release the menu's operation gate.
    [Fact]
    public Task PressingSpaceOnAScriptMenuItemKeepsTheDocumentLocked() =>
        ui.Run(() => VerifyScriptToolActivation("space"));

    static void VerifyScriptToolActivation(string activation)
    {
        const string scriptName = "operation-state-menu";
        const string scriptLabel = "Operation State Menu";
        using var host = new EditorWindow();
        ScriptLibrary.Save(scriptName, """
            function getScriptInfo() { return { name: "Operation State Menu", context: "note" }; }
            function main() { tl.currentProject().tracks()[0].parts()[0].name = "Clicked"; }
            """);
        var piano = Find<PianoScrollView>(host.Window);
        var menu = new ContextMenu();
        try
        {
            ScriptToolMenu.AppendContextTools(menu.Items, ScriptToolContext.Note, piano);
            var item = Assert.Single(menu.Items.OfType<MenuItem>(), item => Equals(item.Header, scriptLabel));
            MenuItem? parent = null;
            if (activation == "submenu")
            {
                menu.Items.Remove(item);
                parent = new MenuItem { Header = "Tools", Items = { item } };
                menu.Items.Add(parent);
            }
            piano.OpenContextMenu(menu, host.Part);
            Assert.True(host.Document.IsOperating);
            Render(host.Window);
            if (activation is "enter" or "space")
            {
                var popup = Assert.IsAssignableFrom<TopLevel>(TopLevel.GetTopLevel(item));
                var activationKey = activation == "enter" ? Key.Enter : Key.Space;
                object? source = null;
                menu.AddHandler(InputElement.KeyDownEvent, (_, e) =>
                {
                    if (e.Key == activationKey)
                        source = e.Source;
                }, RoutingStrategies.Tunnel, handledEventsToo: true);
                SendKey(popup, Key.Down);
                SendKey(popup, activationKey);
                Assert.Same(item, source);
                if (activation == "space")
                {
                    Assert.True(menu.IsOpen);
                    Assert.Equal("First", host.Part.Name.Value);
                    Assert.False(host.Document.Pushable(), "The menu must keep its operation until a command activates or it closes.");
                    SendKey(popup, Key.Enter);
                }
            }
            else
            {
                if (parent != null)
                {
                    parent.IsSubMenuOpen = true;
                    Render(host.Window);
                    Assert.True(host.Document.IsOperating);
                }
                ClickMenuItem(item);
            }
            Assert.False(menu.IsOpen);
            Assert.True(host.Document.Pushable());
            var errors = host.Window.OwnedWindows.Select(dialog =>
                dialog.FindControl<SelectableTextBlock>("MessageTextBlock")?.Text);
            Assert.True(host.Part.Name.Value == "Clicked",
                $"Expected the script to rename the part to 'Clicked', got '{host.Part.Name.Value}'. Dialog: {string.Join(" ", errors)}");
        }
        finally
        {
            menu.Close();
            foreach (var dialog in host.Window.OwnedWindows.ToArray())
                dialog.Close();
            ScriptLibrary.Delete(scriptName);
        }
    }

    internal static void ClickMenuItem(MenuItem item)
    {
        var popup = Assert.IsAssignableFrom<TopLevel>(TopLevel.GetTopLevel(item));
        var point = ToWindow(item, new Point(item.Bounds.Width / 2, item.Bounds.Height / 2));
        popup.MouseMove(point);
        popup.MouseDown(point, MouseButton.Left);
        popup.MouseUp(point, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }

    internal static T Find<T>(Visual parent) where T : Visual => parent.GetVisualDescendants().OfType<T>()
        .First(control => control.IsEffectivelyVisible);

    internal static Point NotePoint(PianoScrollView piano, INote note)
    {
        var local = new Point(piano.TickAxis.Tick2X(note.GlobalStartPos() + note.Dur.Value / 2),
            piano.PitchAxis.Pitch2Y(note.Pitch.Value + 0.5));
        Assert.True(new Rect(piano.Bounds.Size).Contains(local), $"Note center {local} is outside the piano roll.");
        return ToWindow(piano, local);
    }

    internal static Point ToWindow(Control control, Point local) =>
        control.TranslatePoint(local, TopLevel.GetTopLevel(control)!)!.Value;

    internal static Func<IPointer?> TrackPointer(Window window)
    {
        IPointer? pointer = null;
        window.AddHandler(InputElement.PointerPressedEvent, (_, e) => pointer = e.Pointer, RoutingStrategies.Tunnel);
        return () => pointer;
    }

    internal static void SendKey(TopLevel window, Key key, RawInputModifiers modifiers = RawInputModifiers.None)
    {
        window.KeyPress(key, modifiers, PhysicalKey.None, null);
        window.KeyRelease(key, modifiers, PhysicalKey.None, null);
        Dispatcher.UIThread.RunJobs();
    }
}
