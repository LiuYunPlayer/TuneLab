using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using TuneLab.Commands;
using TuneLab.Commands.Handlers;
using TuneLab.Data;
using TuneLab.Input;
using TuneLab.SDK;
using TuneLab.UI;
using TuneLab.Utils;
using Xunit;
using static TuneLab.Tests.OperationStateEditorTests;
using static TuneLab.Tests.OperationStateHarness;

namespace TuneLab.Tests;

[Collection(OperationStateCollection.Name)]
public class OperationStateMenuTests(OperationStateHarness ui)
{
    internal static ContextMenu CurrentExplicitMenu() =>
        Assert.IsType<ContextMenu>(typeof(TuneLab.Utils.Extensions)
            .GetField("mCurrentContextMenu", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(null));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task RightReleaseKeepsTheMenuLockedUntilEscapeOrOutsideClick(bool outsideClick) => ui.Run(() =>
    {
        using var host = new EditorWindow();
        var piano = Find<PianoScrollView>(host.Window);
        var start = NotePoint(piano, host.Part.Notes.First());
        int ended = 0;
        host.Document.OperationEnded += () => ended++;
        host.Window.MouseMove(start);
        host.Window.MouseDown(start, MouseButton.Right);
        var menu = CurrentExplicitMenu();
        try
        {
            Assert.True(menu.IsOpen);
            host.Window.MouseUp(start, MouseButton.Right);
            Assert.False(host.Document.Pushable());
            Assert.Equal(0, ended);
            Render(host.Window);
            if (outsideClick)
            {
                var outside = new Point(10, 10);
                host.Window.MouseMove(outside);
                host.Window.MouseDown(outside, MouseButton.Left);
                host.Window.MouseUp(outside, MouseButton.Left);
            }
            else
            {
                var item = menu.Items.OfType<MenuItem>().First();
                SendKey(Assert.IsAssignableFrom<TopLevel>(TopLevel.GetTopLevel(item)), Key.Escape);
            }
            Dispatcher.UIThread.RunJobs();
            Assert.False(menu.IsOpen);
            Assert.True(host.Document.Pushable());
            Assert.Equal(1, ended);
        }
        finally
        {
            menu.Close();
        }
    });

    // Clicking a separator must not release the menu's operation gate: the menu stays open and nothing ran.
    [Fact]
    public Task ClickingASeparatorInThePianoContextMenuKeepsTheDocumentLocked() => ui.Run(async () =>
    {
        using var host = new EditorWindow();
        var piano = Find<PianoScrollView>(host.Window);
        var part = host.Part;
        var note = part.Notes.First();
        var start = NotePoint(piano, note);
        host.Window.MouseMove(start);
        host.Window.MouseDown(start, MouseButton.Right);
        var menu = CurrentExplicitMenu();
        try
        {
            host.Window.MouseUp(start, MouseButton.Right);
            Render(host.Window);
            Assert.True(menu.IsOpen);
            Assert.False(host.Document.Pushable());
            var separator = menu.GetVisualDescendants().OfType<Separator>()
                .First(item => item.IsEffectivelyVisible && item.Bounds.Height > 0);
            var popup = Assert.IsAssignableFrom<TopLevel>(TopLevel.GetTopLevel(separator));
            var point = ToWindow(separator, new Point(separator.Bounds.Width / 2, separator.Bounds.Height / 2));
            popup.MouseMove(point);
            popup.MouseDown(point, MouseButton.Left);
            popup.MouseUp(point, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.True(menu.IsOpen);
            Assert.Equal(60, note.Pitch.Value);
            var pushable = host.Document.Pushable();
            var result = await new EditorRevealCommand().ExecuteAsync(
                CommandArgs.Parse("""{"track":1,"part":2,"open":true}"""), HostCommandContext.Current, default);
            Assert.Equal((false, "busy", true), (pushable, result.Error?.Code, ReferenceEquals(part, host.Editor.EditingPart.Value)));
        }
        finally
        {
            menu.Close();
        }
        Assert.True(host.Document.Pushable());
        return true;
    });

    [Fact]
    public Task OpeningASubmenuWithTheMouseKeepsTheDocumentLocked() => ui.Run(() =>
    {
        using var host = new EditorWindow();
        var piano = Find<PianoScrollView>(host.Window);
        var child = new MenuItem { Header = "Leaf" };
        var parent = new MenuItem { Header = "Tools", Items = { child } };
        var menu = new ContextMenu { Items = { parent } };
        int ended = 0;
        host.Document.OperationEnded += () => ended++;
        piano.OpenContextMenu(menu, host.Part);
        try
        {
            Render(host.Window);
            ClickMenuItem(parent);
            Assert.True(menu.IsOpen);
            Assert.True(parent.IsSubMenuOpen);
            Assert.False(host.Document.Pushable());
            Assert.Equal(0, ended);
        }
        finally
        {
            menu.Close();
        }
        Assert.True(host.Document.Pushable());
        Assert.Equal(1, ended);
    });

    [Fact]
    public Task ReopeningTheSameExplicitMenuKeepsTheReplacementLocked() => ui.Run(() =>
    {
        using var host = new EditorWindow();
        var piano = Find<PianoScrollView>(host.Window);
        var menu = new ContextMenu { Items = { new MenuItem { Header = "Item" } } };
        try
        {
            piano.OpenContextMenu(menu, host.Part);
            Assert.True(menu.IsOpen);
            Assert.False(host.Document.Pushable());
            piano.OpenContextMenu(menu, host.Part);
            Assert.True(menu.IsOpen);
            Assert.False(host.Document.Pushable());
        }
        finally
        {
            menu.Close();
        }
        Assert.True(host.Document.Pushable());
    });

    [Fact]
    public Task PhonemeSlotMenuHoldsTheDocumentAcrossRepeatedOpenAndClose() => ui.Run(() =>
    {
        using var host = new EditorWindow();
        var note = Assert.IsType<Note>(host.Part.Notes.First());
        note.SynthesizedSyllable = new SynthesizedSyllable(
            [], [new() { Symbol = "a", Duration = 0.5, StretchWeight = 1 }], 0);
        note.Select();
        Assert.Null(ActionRegistry.Execute("sidebar.showNote"));
        Render(host.Window);
        var sidebar = Field<NotePropertySideBarContentProvider>(host.Editor, "mNotePropertySideBarContentProvider");
        var rows = Field<StackPanel>(sidebar, "mPhonemeRowsPanel");
        var slot = Assert.Single(rows.Children.OfType<StackPanel>());
        var menu = Assert.IsType<ContextMenu>(slot.ContextMenu);
        Assert.Same(host.Window, TopLevel.GetTopLevel(slot));
        var states = new List<bool>();
        host.Document.OperationEnded += () => states.Add(host.Document.Pushable());
        for (int cycle = 1; cycle <= 3; cycle++)
        {
            menu.Open(slot);
            try
            {
                Assert.True(menu.IsOpen);
                Assert.False(host.Document.Pushable());
            }
            finally
            {
                menu.Close();
            }
            Assert.True(host.Document.Pushable());
            Assert.Equal(cycle, states.Count);
        }
        Assert.All(states, pushable => Assert.True(pushable));
    });
}
