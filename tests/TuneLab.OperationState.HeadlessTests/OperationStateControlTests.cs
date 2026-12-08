using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Threading;
using Avalonia.VisualTree;
using TuneLab.Foundation;
using TuneLab.GUI.Components;
using TuneLab.GUI.Controllers;
using TuneLab.SDK;
using TuneLab.UI;
using Xunit;
using Point = Avalonia.Point;
using Slider = TuneLab.GUI.Components.Slider;
using static TuneLab.Tests.OperationStateHarness;
using static TuneLab.Tests.OperationStateEditorTests;

namespace TuneLab.Tests;

[Collection(OperationStateCollection.Name)]
public class OperationStateControlTests(OperationStateHarness ui)
{
    [Fact]
    public Task MultiselectTextFansOutInOneUndoStep() => ui.Run(() =>
    {
        var document = new DataDocument();
        var first = new DataPropertyObject(document);
        var second = new DataPropertyObject(document);
        first.SetValue("text", "one");
        second.SetValue("text", "two");
        document.Clear();
        var merged = new MultipleDataPropertyObject([first, second]);
        var input = new TextInput { Height = 32 };
        var bindings = new DisposableManager();
        input.BindDataProperty(merged.StringField("text", ""), bindings);
        using var surface = new ControlWindow(input);
        input.Focus();
        Assert.True(document.Pushable());
        surface.FocusOther();
        Assert.True(document.Pushable());
        Assert.False(document.Undoable());

        input.Focus();
        surface.Window.KeyTextInput("both");
        Assert.True(document.IsOperating);
        Assert.Equal("both", first.StringField("text", "").Value);
        Assert.Equal("both", second.StringField("text", "").Value);
        surface.FocusOther();
        Assert.True(document.Pushable());
        Assert.True(document.Undo());
        Assert.Equal("one", first.StringField("text", "").Value);
        Assert.Equal("two", second.StringField("text", "").Value);
        Assert.False(document.Undoable());
        bindings.DisposeAll();
    });

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public Task UnbindingAValueControlFinishesItsPendingEdit(bool multiple, bool restoreOriginal) =>
        ui.Run(() => VerifyUnbinding(multiple, restoreOriginal));

    [Fact]
    public Task UnbindingAnUnchangedMultiselectDoesNotAddAnUndoStep() =>
        ui.Run(() => VerifyUnbinding(multiple: true, restoreOriginal: true));

    static void VerifyUnbinding(bool multiple, bool restoreOriginal)
    {
        var document = new DataDocument();
        var property = new DataString(document, "before");
        var other = new DataString(document, "before");
        var input = new TextInput { Height = 32 };
        var bindings = new DisposableManager();
        var field = multiple ? (IDataProperty<string>)new MultipleDataProperty<string>([property, other], "", value => value) : property;
        input.BindDataProperty(field, bindings);
        using var surface = new ControlWindow(input);
        input.Focus();
        input.SelectAll();
        surface.Window.KeyTextInput("after");
        Assert.Equal("after", property.Value);
        Assert.Equal(multiple ? "after" : "before", other.Value);
        Assert.True(document.IsOperating);
        if (restoreOriginal)
        {
            input.SelectAll();
            surface.Window.KeyTextInput("before");
            Assert.Equal("before", property.Value);
            Assert.Equal("before", other.Value);
            Assert.True(document.IsOperating);
        }

        bindings.DisposeAll();
        Assert.False(document.IsOperating);
        Assert.True(document.Pushable(),
            $"The binding was disposed but pendingCommands={document.HasUncommittedCommands()}.");
        if (!restoreOriginal)
            Assert.True(document.Undo());
        Assert.Equal("before", property.Value);
        Assert.Equal("before", other.Value);
        Assert.False(document.Undoable());
    }

    [Fact]
    public Task ChangingTheBindingHolderDuringAnEditFinishesTheOriginalProperty() => ui.Run(() =>
    {
        var oldDocument = new DataDocument();
        var newDocument = new DataDocument();
        var oldField = new DataString(oldDocument, "old");
        var newField = new DataString(newDocument, "new");
        var holder = new Holder<IDataProperty<string>>();
        holder.Set(oldField);
        var input = new TextInput { Height = 32 };
        var bindings = new DisposableManager();
        input.Bind(holder, bindings);
        using var surface = new ControlWindow(input);
        Assert.True(input.Focus());
        input.SelectAll();
        surface.Window.KeyTextInput("edited");
        Assert.Equal("edited", oldField.Value);
        Assert.True(oldDocument.IsOperating);
        holder.Set(newField);
        bindings.DisposeAll();
        Assert.True(oldDocument.Pushable(),
            $"Original document has pendingCommands={oldDocument.HasUncommittedCommands()}.");
        Assert.True(newDocument.Pushable());
        Assert.Equal("new", newField.Value);
        Assert.False(newDocument.Undoable());
        Assert.True(oldDocument.Undo());
        Assert.Equal("old", oldField.Value);
        Assert.False(oldDocument.Undoable());
    });

    [Fact]
    public Task TextBindingDisplaysTheNewFieldAfterFinishingTheOldEdit() => ui.Run(() =>
    {
        var oldDocument = new DataDocument();
        var newDocument = new DataDocument();
        var oldField = new DataString(oldDocument, "old");
        var newField = new DataString(newDocument, "new");
        var holder = new Holder<IDataProperty<string>>();
        holder.Set(oldField);
        var input = new TextInput { Height = 32 };
        var bindings = new DisposableManager();
        input.Bind(holder, bindings);
        using var surface = new ControlWindow(input);
        try
        {
            Assert.True(input.Focus());
            input.SelectAll();
            surface.Window.KeyTextInput("edited");
            holder.Set(newField);
            surface.Window.KeyTextInput(" again");
            surface.FocusOther();
            Assert.Equal("edited again", oldField.Value);
            Assert.True(oldDocument.Pushable());
            Assert.True(oldDocument.Undoable());
            Assert.Equal("new", newField.Value);
            Assert.True(newDocument.Pushable());
            Assert.False(newDocument.Undoable());
            Assert.Equal("new", input.Text);
        }
        finally
        {
            bindings.DisposeAll();
        }
    });

    [Fact]
    public Task DisposedBindingDoesNotRefreshOnHolderChanges() => ui.Run(() =>
    {
        var holder = new Holder<IDataProperty<string>>();
        holder.Set(new DataString(value: "first"));
        var input = new TextInput { Height = 32 };
        var bindings = new DisposableManager();
        input.Bind(holder, bindings);
        Assert.Equal("first", input.Text);
        bindings.DisposeAll();
        holder.Set(new DataString(value: "second"));
        Assert.Equal("first", input.Text);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task NumericDragRegistersOnChangeAndCommitsOneStep(bool slider) => ui.Run(() =>
    {
        var document = new DataDocument();
        var property = new DataStruct<double>(document);
        property.Set(50);
        document.Clear();
        var bindings = new DisposableManager();
        Control control;
        if (slider)
        {
            var controller = new SliderController();
            controller.SetRange(0, 100);
            ((IDataValueController<double>)controller).BindDataProperty(property, bindings);
            control = controller;
        }
        else
        {
            var controller = new DraggableNumberBox { MinValue = 0, MaxValue = 100 };
            controller.BindDataProperty(property, bindings);
            control = controller;
        }
        using var surface = new ControlWindow(control);
        var target = slider ? Find<Slider>(control) : control;
        var start = ToWindow(target, new Point(target.Bounds.Width / 2, target.Bounds.Height / 2));
        surface.Window.MouseMove(start);
        surface.Window.MouseDown(start, MouseButton.Left);
        Assert.Equal(property.Value != 50, document.IsOperating);
        var end = start + new Vector(25, -2);
        surface.Window.MouseMove(end, RawInputModifiers.LeftMouseButton);
        Assert.NotEqual(50, property.Value);
        Assert.True(document.IsOperating);
        surface.Window.MouseUp(end, MouseButton.Left);
        Assert.True(document.Pushable());
        Assert.True(document.Undo());
        Assert.Equal(50, property.Value);
        Assert.False(document.Undoable());
        bindings.DisposeAll();

    });

    [Fact]
    public Task NumberTypingLeavesTheDocumentIdleUntilParsingOnBlur() => ui.Run(() =>
    {
        var document = new DataDocument();
        var property = new DataStruct<double>(document);
        var number = new DraggableNumberBox();
        var bindings = new DisposableManager();
        number.BindDataProperty(property, bindings);
        using var surface = new ControlWindow(number);
        Invoke(number, "EnterEdit");
        var input = Field<TextInput>(number, "mTextInput");
        Assert.True(input.IsFocused);
        Assert.True(document.Pushable());
        surface.Window.KeyTextInput("42");
        Assert.Equal("42", input.Text);
        Assert.False(document.IsOperating);
        Assert.True(document.Pushable());
        Assert.Equal(0, property.Value);
        surface.FocusOther();
        Assert.Equal(42, property.Value);
        Assert.True(document.Pushable());
        Assert.True(document.Undo());
        Assert.Equal(0, property.Value);
        Assert.False(document.Undoable());
        bindings.DisposeAll();
    });

    [Fact]
    public Task DropdownSelectionUsesOneUndoStep() => ui.Run(() =>
    {
        var document = new DataDocument();
        var field = new DataStruct<PropertyValue>(document);
        field.Set("first");
        document.Clear();
        var dropdown = new ComboBoxController();
        dropdown.SetConfig(ComboBoxConfig.Create([new("first"), new("second")]));
        var bindings = new DisposableManager();
        dropdown.BindDataProperty(field, bindings);
        using var surface = new ControlWindow(dropdown);
        int ended = 0;
        document.OperationEnded += () => ended++;
        dropdown.SelectedIndex = 1;
        Assert.Equal(PropertyValue.Create("second"), field.Value);
        Assert.Equal(1, ended);
        Assert.True(document.Pushable());
        Assert.True(document.Undo());
        Assert.Equal(PropertyValue.Create("first"), field.Value);
        Assert.False(document.Undoable());
        bindings.DisposeAll();
    });

    [Theory]
    [InlineData("release")]
    [InlineData("cancel")]
    [InlineData("unbind")]
    [InlineData("capture lost")]
    public Task ArrayRowDragReleasesTheSharedDocument(string exit) => ui.Run(() =>
    {
        var document = new DataDocument();
        var first = new DataPropertyArray(document);
        var second = new DataPropertyArray(document);
        foreach (var array in new[] { first, second })
        {
            array.Add("a");
            array.Add("b");
        }
        document.Clear();
        var merged = new MultipleDataPropertyArray([first, second]);
        var list = new ListController();
        list.Bind(merged);
        list.Apply(ListConfig.Create([TextBoxConfig.Create(), TextBoxConfig.Create()], []));
        using var surface = new ControlWindow(list);
        var rows = Field<Dictionary<string, ElementRow>>(list, typeof(ArrayControllerBase), "mRowsByKey");
        var row = rows[merged.Tokens[0]];
        IElementRowHost drag = list;
        if (exit == "capture lost")
        {
            var strip = row.Root.GetVisualDescendants().OfType<Border>()
                .Single(border => border.Child is TextBlock { Text: "1" });
            var start = ToWindow(strip, new Point(strip.Bounds.Width / 2, strip.Bounds.Height / 2));
            var pointer = TrackPointer(surface.Window);
            surface.Window.MouseMove(start);
            surface.Window.MouseDown(start, MouseButton.Left);
            var moved = start + new Vector(0, 8);
            surface.Window.MouseMove(moved, RawInputModifiers.LeftMouseButton);
            Assert.Same(strip, pointer()?.Captured);
            Assert.True(document.IsOperating);
            pointer()!.Capture(null);
            Dispatcher.UIThread.RunJobs();
            Assert.True(document.Pushable());
            surface.Window.MouseUp(moved, MouseButton.Left);
        }
        else
        {
            drag.PressRow(row, KeyModifiers.None);
            Assert.True(drag.BeginRowDrag(row));
            Assert.True(document.IsOperating);
            Assert.False(document.HasUncommittedCommands());
            drag.UpdateRowDrag(100);
            if (exit == "release")
                drag.EndRowDrag();
            else if (exit == "cancel")
                drag.CancelRowDrag();
            else
                list.Unbind();
        }
        Assert.True(document.Pushable());
        var expected = PropertyValue.Create(exit == "release" ? "b" : "a");
        Assert.Equal(expected, first.GetValue(0));
        Assert.Equal(expected, second.GetValue(0));
        Assert.Equal(exit == "release", document.Undoable());
    });

    [Fact]
    public Task TrackHeaderLosingCaptureCancelsTheReorder() => ui.Run(() =>
    {
        using var host = new EditorWindow();
        var header = Find<TrackHead>(host.Window);
        var track = host.Track;
        var start = ToWindow(header, new Point(60, 20));
        var end = start + new Vector(0, 12);
        var pointer = TrackPointer(host.Window);
        host.Window.MouseMove(start);
        host.Window.MouseDown(start, MouseButton.Left);
        host.Window.MouseMove(end, RawInputModifiers.LeftMouseButton);
        Assert.Same(header, pointer()?.Captured);
        Assert.True(host.Document.IsOperating);
        pointer()!.Capture(null);
        Dispatcher.UIThread.RunJobs();
        Assert.True(host.Document.Pushable());
        Assert.Same(track, host.Track);
        host.Window.MouseUp(end, MouseButton.Left);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task TrackHeaderDragReleasesOnCancelOrNoMove(bool cancel) => ui.Run(() =>
    {
        using var host = new EditorWindow();
        var header = Find<TrackHead>(host.Window);
        var drag = Assert.IsAssignableFrom<ITrackHeadDragHost>(header.GetVisualParent());
        drag.BeginTrackHeadDrag(header, 10);
        Assert.True(host.Document.IsOperating);
        Assert.False(host.Document.HasUncommittedCommands());
        if (cancel)
            drag.CancelTrackHeadDrag();
        else
            drag.EndTrackHeadDrag();
        Assert.True(host.Document.Pushable());
        Assert.False(host.Document.Undoable());
    });

    [Fact]
    public Task TrackHeaderContextMenuRegistersItsProject() => ui.Run(() =>
    {
        using var host = new EditorWindow();
        var header = Find<TrackHead>(host.Window);
        var menu = Assert.IsType<ContextMenu>(header.ContextMenu);
        int ended = 0;
        host.Document.OperationEnded += () => ended++;
        for (int cycle = 1; cycle <= 3; cycle++)
        {
            menu.Open(header);
            try
            {
                Assert.True(menu.IsOpen);
                Assert.False(host.Document.HasUncommittedCommands());
                Assert.False(host.Document.Pushable());
            }
            finally
            {
                menu.Close();
            }
            Assert.True(host.Document.Pushable());
            Assert.Equal(cycle, ended);
        }
    });

    sealed class ControlWindow : IDisposable
    {
        readonly Avalonia.Controls.Button focusTarget = new() { Content = "Other" };
        public Window Window { get; }

        public ControlWindow(Control control)
        {
            var panel = new StackPanel { Children = { control, focusTarget } };
            Window = new Window { Width = 400, Height = 220, Content = panel };
            Window.Show();
            Render(Window);
        }

        public void FocusOther()
        {
            Assert.True(focusTarget.Focus());
            Dispatcher.UIThread.RunJobs();
        }

        public void Dispose() => Window.Close();
    }
}
