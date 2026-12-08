using Avalonia;
using Avalonia.Input;
using TuneLab.Data;
using TuneLab.GUI.Components;
using TuneLab.SDK;
using TuneLab.UI;
using Xunit;
using static TuneLab.Tests.OperationStateEditorTests;
using static TuneLab.Tests.OperationStateHarness;
using static TuneLab.Tests.OperationStatePartSwitchTests;

namespace TuneLab.Tests;

[Collection(OperationStateCollection.Name)]
public class OperationStatePartSwitchGestureTests(OperationStateHarness ui)
{
    [Theory]
    [InlineData("pitch brush", "PitchDrawing")]
    [InlineData("vibrato move", "VibratoMoving")]
    [InlineData("note resize", "NoteEndResizing")]
    [InlineData("anchor move", "AnchorMoving")]
    [InlineData("parameter eraser", "Clearing")]
    public Task PartSwitchFinishesTheGestureAndTheNextGestureStartsClean(string gesture, string state) => ui.Run(() =>
    {
        using var host = new EditorWindow();
        var oldPart = host.Part;
        var newPart = (IMidiPart)host.Track.Parts.Last!;
        var piano = Find<PianoScrollView>(host.Window);
        var (view, button, start, end, snapshot) = Prepare(host, piano, oldPart, newPart, gesture);
        host.Document.Commit();
        var prepared = host.Document.Head;
        var beforeOld = snapshot(oldPart);
        var beforeNew = snapshot(newPart);
        var ended = new List<bool>();
        host.Document.OperationEnded += () => ended.Add(host.Document.Pushable());

        CenterPart(host, oldPart);
        var oldEnd = end(oldPart);
        Drag(host, view, state, start(oldPart), oldEnd, button);
        Assert.True(host.Document.HasUncommittedCommands());
        var preview = snapshot(oldPart);
        Assert.False(beforeOld.SequenceEqual(preview), "The old gesture did not change its target.");
        host.Editor.SwitchEditingPart(newPart);
        Assert.True(host.Document.Pushable());
        Assert.True(Assert.Single(ended));
        var oldCommitted = snapshot(oldPart);
        Assert.False(beforeOld.SequenceEqual(oldCommitted), "The gesture was not committed at the switch.");
        Assert.Equal(beforeNew, snapshot(newPart));
        ReleaseWithoutWriting(host, oldEnd, button);
        Assert.Equal(oldCommitted, snapshot(oldPart));
        Assert.Equal(beforeNew, snapshot(newPart));
        Assert.True(Assert.Single(ended));

        CenterPart(host, newPart);
        var newEnd = end(newPart);
        Drag(host, view, state, start(newPart), newEnd, button);
        Release(host, newEnd, button);
        Assert.True(host.Document.Pushable());
        Assert.Equal(new[] { true, true }, ended);
        Assert.Equal(oldCommitted, snapshot(oldPart));
        Assert.False(beforeNew.SequenceEqual(snapshot(newPart)), "The new gesture did not change its target.");
        if (gesture == "pitch brush")
            Assert.All(newPart.Pitch.GetInfo().SelectMany(segment => segment), point => Assert.True(point.X > 1000));
        if (gesture == "parameter eraser")
            Assert.Equal(8, newPart.GetEffectiveAutomation(Volume)!.GetValue(500), 6);

        Assert.True(host.Document.Undo());
        Assert.Equal(beforeNew, snapshot(newPart));
        Assert.Equal(oldCommitted, snapshot(oldPart));
        Assert.True(host.Document.Undo());
        Assert.Equal(beforeOld, snapshot(oldPart));
        Assert.Equal(prepared, host.Document.Head);
    });

    static readonly AutomationKey Volume = AutomationKey.Voice(ConstantDefine.VolumeID);

    static (View View, MouseButton Button, Func<IMidiPart, Point> Start, Func<IMidiPart, Point> End,
        Func<IMidiPart, double[]> Snapshot) Prepare(
        EditorWindow host, PianoScrollView piano, IMidiPart first, IMidiPart second, string gesture)
    {
        Point PianoPoint(IMidiPart part, double tick, double pitch) => ToWindow(piano,
            new Point(piano.TickAxis.Tick2X(part.Pos.Value + tick), piano.PitchAxis.Pitch2Y(pitch + 0.5)));

        switch (gesture)
        {
            case "pitch brush":
                host.Editor.PianoTool.Value = PianoTool.Pitch;
                return (piano, MouseButton.Left,
                    part => PianoPoint(part, ReferenceEquals(first, part) ? 360 : 1400, 60),
                    part => PianoPoint(part, ReferenceEquals(first, part) ? 540 : 1560, 61), PitchData);
            case "vibrato move":
                host.Editor.PianoTool.Value = PianoTool.Vibrato;
                AddVibrato(first, 360);
                AddVibrato(second, 1140);
                return (piano, MouseButton.Left,
                    part => PianoPoint(part, part.Vibratos.First().Pos.Value + 120, 60),
                    part => PianoPoint(part, part.Vibratos.First().Pos.Value + 290, 60),
                    part => part.Vibratos.Select(vibrato => vibrato.Pos.Value).ToArray());
            case "note resize":
                host.Editor.PianoTool.Value = PianoTool.Note;
                second.InsertNote(second.CreateNote(new NoteInfo { Pos = 1140, Dur = 360, Pitch = 60, Lyric = "new" }));
                return (piano, MouseButton.Left,
                    part => PianoPoint(part, part.Notes.First().EndPos(), 60),
                    part => PianoPoint(part, part.Notes.First().EndPos() + 126, 60),
                    part => part.Notes.Select(note => note.Dur.Value).ToArray());
            case "anchor move":
                host.Editor.PianoTool.Value = PianoTool.Anchor;
                first.Pitch.InsertPoint(new AnchorPoint(360, 60));
                second.Pitch.InsertPoint(new AnchorPoint(1400, 60));
                return (piano, MouseButton.Left,
                    part => PianoPoint(part, ReferenceEquals(first, part) ? 360 : 1400, 60),
                    part => PianoPoint(part, ReferenceEquals(first, part) ? 530 : 1530, 61), PitchData);
            default:
                var renderer = OpenVolumePanel(host, Volume);
                foreach (var part in new[] { first, second })
                {
                    var automation = Assert.IsAssignableFrom<IAutomation>(part.AddEffectiveAutomation(Volume));
                    foreach (var tick in new[] { 240, 480, 720, 960, 1200, 1440, 1680 })
                        automation.InsertPoint(new AnchorPoint(tick, 8));
                }
                return (renderer, MouseButton.Right,
                    part => ParameterPoint(renderer, part, ReferenceEquals(first, part) ? 350 : 1300, 0.4),
                    part => ParameterPoint(renderer, part, ReferenceEquals(first, part) ? 650 : 1590, 0.4),
                    part => AutomationData(part, Volume).SelectMany(point => new[] { point.Tick, point.Value }).ToArray());
        }
    }

    static double[] PitchData(IMidiPart part) =>
        part.Pitch.GetInfo().SelectMany(segment => segment.SelectMany(point => new[] { point.X, point.Y })).ToArray();

    static void AddVibrato(IMidiPart part, double position) => part.InsertVibrato(part.CreateVibrato(new VibratoInfo
    {
        Pos = position, Dur = 420, Frequency = 5, Amplitude = 0.3,
    }));
}
