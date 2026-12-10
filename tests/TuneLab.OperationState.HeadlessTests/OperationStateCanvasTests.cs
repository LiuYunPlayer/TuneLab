using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Threading;
using TuneLab.Data;
using TuneLab.Foundation;
using TuneLab.GUI.Components;
using TuneLab.SDK;
using TuneLab.TestPlugins.V1Voice;
using TuneLab.UI;
using Xunit;
using CanvasRange = TuneLab.Foundation.Range;
using static TuneLab.Tests.OperationStateHarness;
using static TuneLab.Tests.OperationStateEditorTests;

namespace TuneLab.Tests;

[Collection(OperationStateCollection.Name)]
public class OperationStateCanvasTests(OperationStateHarness ui)
{
    sealed class CanvasProbe(PropertyValue value) : ICanvasControl
    {
        public PropertyValue Value { get; set; } = value;
        public PropertyValue LastDrawn { get; private set; }
        public void Render(ICanvasDrawing drawing) => LastDrawn = Value;
    }

    sealed class CanvasWindow : IDisposable
    {
        public DataDocument Document { get; } = new();
        public DataStruct<PropertyValue> Field { get; }
        public PluginCanvas View { get; } = new();
        public Window Window { get; }
        public ICanvasHost Host { get; }
        public CanvasProbe Probe { get; }
        public int FactoryCalls { get; private set; }

        public CanvasWindow()
        {
            Field = new DataStruct<PropertyValue>(Document);
            View.Bind(Field);
            ICanvasHost? host = null;
            CanvasProbe? probe = null;
            View.SetFactory(valueHost =>
            {
                FactoryCalls++;
                host = valueHost;
                return probe = new CanvasProbe(Field.Value);
            });
            Window = new Window { Width = 320, Height = 160, Content = View };
            Window.Show();
            Render(Window);
            Host = Assert.IsAssignableFrom<ICanvasHost>(host);
            Probe = Assert.IsType<CanvasProbe>(probe);
        }

        public void Dispose()
        {
            View.Unbind();
            Window.Close();
        }
    }

    [Fact]
    public Task OwnCommitKeepsTheInstanceAndItsDrawnValue() => ui.Run(() =>
    {
        using var canvas = new CanvasWindow();
        int ended = 0;
        canvas.Document.OperationEnded += () =>
        {
            Assert.False(canvas.Document.HasUncommittedCommands());
            ended++;
        };
        canvas.Host.BeginEdit();
        canvas.Host.BeginEdit();
        Assert.True(canvas.Document.IsOperating);
        Assert.False(canvas.Document.Pushable());
        canvas.Probe.Value = "new";
        Assert.True(canvas.Host.CommitValue(canvas.Probe.Value));
        canvas.Host.EndEdit();
        Assert.True(canvas.Document.IsOperating);
        canvas.Host.EndEdit();
        Assert.True(canvas.Document.Pushable());
        Assert.Equal(1, ended);
        Render(canvas.Window);
        Assert.Equal(1, canvas.FactoryCalls);
        Assert.Equal(PropertyValue.Create("new"), canvas.Probe.LastDrawn);
        Assert.Equal(canvas.Probe.Value, canvas.Field.Value);
        Assert.True(canvas.Document.Undo());
        Assert.False(canvas.Document.Undoable());
    });

    [Fact]
    public Task RejectsMultipleAndInvalidatedInstances() => ui.Run(() =>
    {
        using var canvas = new CanvasWindow();
        Assert.False(canvas.Host.CommitValue(PropertyValue.Multiple));
        Assert.False(canvas.Host.CommitValue(new PropertyArray([PropertyValue.Multiple])));
        Assert.False(canvas.Document.Undoable());
        canvas.Host.BeginEdit();
        canvas.View.SetFactory(_ => new CanvasProbe("replacement"));
        Assert.True(canvas.Document.Pushable());
        Assert.False(canvas.Host.CommitValue("stale"));
        Assert.True(canvas.Field.Value.IsNull());
    });

    [Fact]
    public Task CursorFollowsThePluginAndIsClearedWithTheInstance() => ui.Run(() =>
    {
        using var canvas = new CanvasWindow();
        Assert.Same(CanvasCursor.Default, canvas.Host.Cursor);
        Assert.Null(canvas.View.Cursor);

        canvas.Host.Cursor = CanvasCursor.SizeVertical;
        Assert.Same(CanvasCursor.SizeVertical, canvas.Host.Cursor);
        Assert.NotNull(canvas.View.Cursor);
        canvas.Host.Cursor = CanvasCursor.Default;
        Assert.Null(canvas.View.Cursor);
        Assert.Throws<ArgumentNullException>(() => canvas.Host.Cursor = null!);

        // 实例作废：宿主换回 Default，旧实例再设不生效；新实例从 Default 开始。
        canvas.Host.Cursor = CanvasCursor.Move;
        Assert.NotNull(canvas.View.Cursor);
        ICanvasHost? replacement = null;
        canvas.View.SetFactory(host => { replacement = host; return new CanvasProbe("replacement"); });
        Assert.Null(canvas.View.Cursor);
        canvas.Host.Cursor = CanvasCursor.Cross;
        Assert.Null(canvas.View.Cursor);
        Render(canvas.Window);
        Assert.NotNull(replacement);
        Assert.Same(CanvasCursor.Default, replacement!.Cursor);
        replacement.Cursor = CanvasCursor.IBeam;
        Assert.NotNull(canvas.View.Cursor);
    });

    [Fact]
    public Task CustomCursorIsRasterizedFromTheImageAndFallsBackWhenDisposed() => ui.Run(() =>
    {
        using var canvas = new CanvasWindow();
        Assert.Throws<ArgumentOutOfRangeException>(() => CanvasCursor.FromImage(CanvasImage.FromPixelData(1, 1, new byte[4]), 0, 16, new Point(0, 0)));
        Assert.Throws<ArgumentOutOfRangeException>(() => CanvasCursor.FromImage(CanvasImage.FromPixelData(1, 1, new byte[4]), 16, 16, new Point(double.NaN, 0)));

        var svg = """<svg xmlns="http://www.w3.org/2000/svg" width="16" height="16"><circle cx="8" cy="8" r="6" fill="red"/></svg>"""u8;
        using var vector = CanvasImage.FromEncodedData(svg);
        var round = CanvasCursor.FromImage(vector, 24, 24, new Point(12, 12));
        canvas.Host.Cursor = round;
        var shown = canvas.View.Cursor;
        Assert.NotNull(shown);
        canvas.Host.Cursor = CanvasCursor.Default;
        canvas.Host.Cursor = round;
        Assert.Same(shown, canvas.View.Cursor);   // 同一对象按缓存复用，不重复栅格化

        // 位图、热点超出区域（钳进来）、尺寸超上限（等比缩小）都照样出指针。
        using var raster = CanvasImage.FromPixelData(2, 2, new byte[16]);
        canvas.Host.Cursor = CanvasCursor.FromImage(raster, 500, 40, new Point(900, -5));
        Assert.NotNull(canvas.View.Cursor);

        // 图片已 Dispose：按 Default（记错误、不抛）。
        var gone = CanvasImage.FromPixelData(2, 2, new byte[16]);
        var stale = CanvasCursor.FromImage(gone, 16, 16, new Point(0, 0));
        gone.Dispose();
        canvas.Host.Cursor = stale;
        Assert.Null(canvas.View.Cursor);
    });

    [Fact]
    public Task AwaitedCommitDoesNotTakeAnotherEditorsUncommittedCommands() => ui.Run(async () =>
    {
        using var canvas = new CanvasWindow();
        var otherField = new DataStruct<int>(canvas.Document);
        var reply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<bool> CommitAfterReply()
        {
            canvas.Host.BeginEdit();
            try
            {
                await reply.Task;
                return canvas.Host.CommitValue("from canvas");
            }
            finally
            {
                canvas.Host.EndEdit();
            }
        }

        var pending = CommitAfterReply();
        Assert.True(canvas.Document.IsOperating);
        using var otherOperation = otherField.BeginOperation();
        otherField.Set(17);
        var otherHead = canvas.Document.Head;
        reply.SetResult();
        Assert.False(await pending);
        Assert.Equal(otherHead, canvas.Document.Head);
        Assert.Equal(17, otherField.Value);
        Assert.True(canvas.Field.Value.IsNull());
        Assert.True(canvas.Document.HasUncommittedCommands());
        Assert.False(canvas.Document.Pushable());
        Assert.True(canvas.Document.Discard());
        otherOperation.Dispose();
        Assert.True(canvas.Document.Pushable());
        Assert.Equal(0, otherField.Value);
        Assert.True(canvas.Host.CommitValue("retry"));
        return true;
    });

    [Fact]
    public Task ImageSampleDoesNotCarryARejectedRotationIntoTheNextCommit() => ui.Run(() =>
    {
        var document = new DataDocument();
        var field = new DataStruct<PropertyValue>(document);
        field.Set(0.0);
        document.Clear();
        var otherField = new DataStruct<int>(document);
        var view = new PluginCanvas();
        view.Bind(field);
        view.SetFactory(host => new ImageDemoCanvas(host, [field.Value]));
        var window = new Window { Width = 320, Height = 160, Content = view };
        window.Show();
        try
        {
            Render(window);
            Assert.True(view.Focus());
            SendKey(window, Key.Right);
            Assert.Equal(PropertyValue.Create(5.0), field.Value);
            window.KeyPress(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, null);
            Assert.True(document.IsOperating);
            otherField.Set(1);
            window.KeyRelease(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, null);
            Assert.Equal(PropertyValue.Create(5.0), field.Value);
            Assert.True(document.HasUncommittedCommands());
            Assert.True(document.Discard());

            SendKey(window, Key.Right);
            Assert.Equal(PropertyValue.Create(10.0), field.Value);
        }
        finally
        {
            view.Unbind();
            window.Close();
        }
    });

    [Fact]
    public Task TextPopupLocksUntilCancelledAndDialogLocksUntilClosed() => ui.Run(async () =>
    {
        using var canvas = new CanvasWindow();
        var popup = canvas.Host.PopupTextBox("label", new TuneLab.Foundation.Rect(10, 10, 100, 32));
        Dispatcher.UIThread.RunJobs();
        Assert.True(canvas.Document.IsOperating);
        Assert.False(popup.IsCompleted);
        SendKey(canvas.Window, Key.Escape);
        Assert.Null(await popup.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.True(canvas.Document.Pushable());

        var dialog = canvas.Host.DialogService.Confirm("Confirm", "Continue?");
        Dispatcher.UIThread.RunJobs();
        Assert.True(canvas.Document.IsOperating);
        Assert.False(dialog.IsCompleted);
        Assert.Single(canvas.Window.OwnedWindows).Close();
        Assert.False(await dialog.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.True(canvas.Document.Pushable());
        return true;
    });

    [Fact]
    public Task CanvasMenuAndEditBothHoldTheDocumentUntilUnbound() => ui.Run(async () =>
    {
        using var canvas = new CanvasWindow();
        canvas.Host.BeginEdit();
        var pending = canvas.Host.PopupMenu(new TuneLab.Foundation.Rect(10, 10, 100, 32), [new("item")]);
        Dispatcher.UIThread.RunJobs();
        Assert.False(pending.IsCompleted);
        canvas.Host.EndEdit();
        Assert.True(canvas.Document.IsOperating);
        Assert.False(canvas.Document.Pushable());
        canvas.View.Unbind();
        Assert.Null(await pending.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.True(canvas.Document.Pushable());
        return true;
    });

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task ReplacingAPopupKeepsOneContinuousOperation(bool oldMenu, bool newMenu) => ui.Run(async () =>
    {
        using var canvas = new CanvasWindow();
        var anchor = new TuneLab.Foundation.Rect(10, 10, 100, 32);
        int ended = 0;
        canvas.Document.OperationEnded += () => ended++;
        async Task<object?> Open(bool isMenu)
        {
            if (isMenu)
                return await canvas.Host.PopupMenu(anchor, [new("item")]);
            return await canvas.Host.PopupTextBox("text", anchor);
        }
        var first = Open(oldMenu);
        var replacement = Open(newMenu);
        Assert.Null(await first.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.True(canvas.Document.IsOperating);
        Assert.Equal(0, ended);
        canvas.View.Unbind();
        Assert.Null(await replacement.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.True(canvas.Document.Pushable());
        Assert.Equal(1, ended);
        return true;
    });

    [Fact]
    public Task LaneCommitStoresOnlyItsRangesAndReplaysThemOnUndoRedo() => ui.Run(() =>
    {
        var document = new DataDocument();
        var store = new TimelineLaneCanvases(document);
        var field = new AutomationRenderer.TimelineLaneCanvasField(store, "lane");
        var events = new List<IReadOnlyList<TickRange>?>();
        store.CanvasModified.Subscribe((_, ranges) => events.Add(ranges));
        var view = new PluginCanvas();
        view.Bind(field);
        ITimelineLaneCanvasHost? createdHost = null;
        var axis = new IdentityCanvasAxis();
        view.SetTimelineFactory(host =>
        {
            createdHost = host;
            return new CanvasProbe(field.Value);
        }, axis, axis);
        var window = new Window { Width = 320, Height = 160, Content = view };
        window.Show();
        try
        {
            Render(window);
            var host = Assert.IsAssignableFrom<ITimelineLaneCanvasHost>(createdHost);
            Assert.True(host.CommitValue("local", [new CanvasRange(20, 40), new CanvasRange(0, 5)]));
            Assert.True(host.CommitValue("whole", []));
            Assert.True(document.Undo());
            Assert.True(document.Undo());
            Assert.True(document.Redo());
            var expected = new TickRange[] { new(20, 40), new(0, 5) };
            Assert.Equal(5, events.Count);
            Assert.Equal(expected, events[0]);
            Assert.Null(events[1]);
            Assert.Null(events[2]);
            Assert.Equal(expected, events[3]);
            Assert.Equal(expected, events[4]);
        }
        finally
        {
            view.Unbind();
            window.Close();
        }
    });

    sealed class IdentityCanvasAxis : ICanvasTimeAxis, ICanvasPitchAxis
    {
        public double SecondToX(double second) => second;
        public double XToSecond(double x) => x;
        public double TickToX(double tick) => tick;
        public double XToTick(double x) => x;
        public double PitchToY(double pitch) => pitch;
        public double YToPitch(double y) => y;
        public ITimeConverter TimeConverter => throw new NotSupportedException();
    }
}
