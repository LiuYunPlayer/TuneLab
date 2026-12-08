using Avalonia.Controls;
using System.Reflection;
using TuneLab.Foundation;
using TuneLab.GUI.Components;
using TuneLab.SDK;
using TuneLab.TestPlugins.V1Voice;
using Xunit;
using static TuneLab.Tests.OperationStateHarness;

namespace TuneLab.Tests;

[Collection(OperationStateCollection.Name)]
public class OperationStateCanvasSampleTests(OperationStateHarness ui)
{
    [Theory]
    [InlineData("lane", false)]
    [InlineData("lane", true)]
    [InlineData("timeline", false)]
    [InlineData("timeline", true)]
    [InlineData("stretch", false)]
    [InlineData("stretch", true)]
    public Task NextSampleEditStartsAtTheLastAcceptedValue(string sample, bool previousCommit) => ui.Run(() =>
    {
        using var canvas = new SampleWindow(sample);
        var otherField = new DataStruct<int>(canvas.Document);
        if (previousCommit)
            canvas.Edit(0);
        var accepted = canvas.Field.Value;
        Assert.Equal(!previousCommit, canvas.InitialValue.Equals(accepted));
        Assert.True(canvas.Document.Pushable());

        otherField.Set(1);
        var pendingHead = canvas.Document.Head;
        canvas.Edit(1);
        Assert.Equal(accepted, canvas.Field.Value);
        Assert.Equal(pendingHead, canvas.Document.Head);
        Assert.True(canvas.Document.Discard());

        canvas.Edit(2);
        Assert.True(canvas.Document.Pushable());
        if (sample == "stretch")
            Assert.Equal(previousCommit ? 0.60 : 0.55, ReadMiddleValue(canvas.Field.Value), 6);
        else
        {
            double initial = sample == "lane" ? 40 : 240;
            double last = sample == "lane" ? 240 : 1920;
            Assert.Equal(previousCommit ? new[] { initial, last } : new[] { last }, ReadPositions(sample, canvas.Field.Value));
        }
    });

    [Theory]
    [InlineData("stretch")]
    [InlineData("timeline")]
    public Task CancellingASampleEditPreservesTheLastAcceptedValue(string sample) => ui.Run(() =>
    {
        using var canvas = new SampleWindow(sample);
        canvas.Edit(0);
        var accepted = canvas.Field.Value;
        Assert.NotEqual(canvas.InitialValue, accepted);
        canvas.CancelWithoutChangingTheDocument();
        Assert.Equal(accepted, canvas.Field.Value);
        Assert.True(canvas.Document.Pushable());

        canvas.Edit(2);
        if (sample == "stretch")
            Assert.Equal(0.60, ReadMiddleValue(canvas.Field.Value), 6);
        else
            Assert.Equal(new[] { 240d, 1920d }, ReadPositions(sample, canvas.Field.Value));
    });

    static double ReadMiddleValue(PropertyValue value)
    {
        Assert.True(value.ToObject(out var obj));
        Assert.True(obj!.Map["points"].ToArray(out var array));
        Assert.True(array![2].ToDouble(out var point));
        return point;
    }

    static double[] ReadPositions(string sample, PropertyValue value)
    {
        if (sample == "timeline")
            return TimelineDemoCanvas.ReadMarks(value).Select(mark => mark.Tick).ToArray();
        Assert.True(value.ToObject(out var obj));
        Assert.True(obj!.Map["curve"].ToArray(out var array));
        return array!.Select(value =>
        {
            Assert.True(value.ToArray(out var pair));
            Assert.True(pair![0].ToDouble(out var position));
            return position;
        }).ToArray();
    }

    sealed class SampleWindow : IDisposable
    {
        readonly string sample;
        readonly Window window;
        readonly PluginCanvas view = new();
        readonly ICanvasControl control;
        public DataDocument Document { get; } = new();
        public DataStruct<PropertyValue> Field { get; }
        public PropertyValue InitialValue { get; } = PropertyObject.Empty;

        public SampleWindow(string sample)
        {
            this.sample = sample;
            Field = new DataStruct<PropertyValue>(Document);
            Field.Set(InitialValue);
            Document.Clear();
            view.Bind(Field);
            ICanvasControl? instance = null;
            var axis = new SampleAxis();
            switch (sample)
            {
                case "lane":
                    view.SetLaneFactory(host => instance = new LaneDemoCanvas(host, InitialValue, "test"), axis, axis);
                    break;
                case "timeline":
                    view.SetTimelineFactory(host => instance = new TimelineDemoCanvas(host, InitialValue), axis, axis);
                    break;
                default:
                    view.SetFactory(host => instance = new StretchCurveCanvas(host, [InitialValue]));
                    break;
            }
            window = new Window { Width = 320, Height = 160, Content = view };
            window.Show();
            Render(window);
            control = Assert.IsAssignableFrom<ICanvasControl>(instance);
        }

        public void Edit(int index)
        {
            if (sample == "stretch")
            {
                control.OnMouseMove(Move(new Point(160, 80)));
                var down = KeyEvent(CanvasKey.ArrowUp);
                control.OnKeyDown(down);
                Assert.True(down.Handled);
                control.OnKeyUp(KeyEvent(CanvasKey.ArrowUp));
                return;
            }
            var point = new Point(40 + index * 100, 95);
            control.OnMouseDown(Button(point));
            control.OnMouseUp(Button(point));
        }

        public void CancelWithoutChangingTheDocument()
        {
            if (sample == "stretch")
            {
                var down = Button(new Point(160, 10 + 140 * (1 - 0.55)));
                control.OnMouseDown(down);
                Assert.True(down.Handled);
                control.OnMouseMove(Move(new Point(160, 40)));
                var escape = KeyEvent(CanvasKey.Escape);
                control.OnKeyDown(escape);
                Assert.True(escape.Handled);
            }
            else
            {
                var samePosition = new Point(40, 94.5);
                var down = Button(samePosition);
                control.OnMouseDown(down);
                Assert.True(down.Handled);
                control.OnMouseUp(Button(samePosition));
            }
        }

        static CanvasMouseButtonEvent Button(Point point) =>
            CreateEvent<CanvasMouseButtonEvent>(point, CanvasModifierKeys.None, CanvasMouseButton.Primary, false, true);
        static CanvasMouseEvent Move(Point point) => CreateEvent<CanvasMouseEvent>(point, CanvasModifierKeys.None);
        static CanvasKeyEvent KeyEvent(CanvasKey key) => CreateEvent<CanvasKeyEvent>(key, CanvasModifierKeys.None, false);

        static T CreateEvent<T>(params object[] arguments) where T : CanvasEvent =>
            (T)Activator.CreateInstance(typeof(T), BindingFlags.Instance | BindingFlags.NonPublic, null, arguments, null)!;

        public void Dispose()
        {
            view.Unbind();
            window.Close();
        }
    }

    sealed class SampleAxis : ICanvasTimeAxis, ICanvasPitchAxis
    {
        public double SecondToX(double second) => second;
        public double XToSecond(double x) => x;
        public double TickToX(double tick) => tick / 8;
        public double XToTick(double x) => x * 8;
        public double PitchToY(double pitch) => 160 - pitch;
        public double YToPitch(double y) => 160 - y;
        public ITimeConverter TimeConverter => throw new NotSupportedException();
    }
}
