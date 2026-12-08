using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using TuneLab.Data;
using TuneLab.Extensions;
using TuneLab.GUI.Components;
using TuneLab.SDK;
using TuneLab.UI;
using Xunit;

namespace TuneLab.Tests;

[CollectionDefinition(Name)]
public sealed class OperationStateCollection : ICollectionFixture<OperationStateHarness>
{
    public const string Name = "Operation state UI";
}

public sealed class OperationStateHarness : IDisposable
{
    readonly string? previousDataDirectory = Environment.GetEnvironmentVariable("TUNELAB_DATA_DIR");
    readonly HeadlessUnitTestSession session;

    public OperationStateHarness()
    {
        var sandbox = Directory.CreateTempSubdirectory("TuneLab.OperationState.");
        Environment.SetEnvironmentVariable("TUNELAB_DATA_DIR", sandbox.FullName);
        session = HeadlessUnitTestSession.StartNew(typeof(OperationStateHarness), AvaloniaTestIsolationLevel.PerAssembly);
    }

    public static AppBuilder BuildAvaloniaApp()
    {
        Program.InitCoreServices();
        return Program.ConfigureAppCommon(AppBuilder.Configure<App>()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }))
            .AfterSetup(_ =>
            {
                ExtensionManager.LoadExtensions();
                PluginCanvas.CreateDialogService = (source, owner) => new HostDialogService(source, owner);
            });
    }

    public Task Run(Action action) => session.Dispatch(action, CancellationToken.None);
    public Task Run(Func<Task<bool>> action) => session.Dispatch<bool>(action, CancellationToken.None);

    public void Dispose()
    {
        session.Dispose();
        Environment.SetEnvironmentVariable("TUNELAB_DATA_DIR", previousDataDirectory);
    }

    internal static void Render(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick(3);
        Dispatcher.UIThread.RunJobs();
        using var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
    }

    internal static T Field<T>(object owner, string name) => (T)owner.GetType()
        .GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(owner)!;

    internal static T Field<T>(object owner, Type declaringType, string name) => (T)declaringType
        .GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(owner)!;

    internal static void Invoke(object owner, string name, params object[] arguments) => owner.GetType()
        .GetMethod(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.Invoke(owner, arguments);

    internal sealed class EditorWindow : IDisposable
    {
        public MainWindow Window { get; }
        public Editor Editor => Window.Editor;
        public ProjectDocument Document => Editor.Document;
        public Project Project => Editor.Project!;
        public ITrack Track => Project.Tracks[0];
        public IMidiPart Part => (IMidiPart)Track.Parts.First!;

        public EditorWindow()
        {
            // Component tracks the last click across windows. A fresh fixture must not
            // interpret clicks at the same note coordinates as a double-click.
            typeof(Component).GetField("mLastClickGlobalPosition", BindingFlags.Static | BindingFlags.NonPublic)!
                .SetValue(null, new Avalonia.Point(double.NaN, double.NaN));
            var track = new TrackInfo { Name = "Voice" };
            var part = new MidiPartInfo { Name = "First", Pos = 0, EndOffset = 1920 };
            part.Notes.Add(new NoteInfo { Pos = 240, Dur = 480, Pitch = 60, Lyric = "la" });
            part.Notes.Add(new NoteInfo { Pos = 840, Dur = 480, Pitch = 62, Lyric = "so" });
            track.Parts.Add(part);
            track.Parts.Add(new MidiPartInfo { Name = "Second", Pos = 1920, EndOffset = 1920 });
            Window = new MainWindow { Width = 1240, Height = 850, WindowState = WindowState.Normal };
            Document.SetProject(new Project(new ProjectInfo
            {
                Tempos = { new TempoInfo { Pos = 0, Bpm = 120 }, new TempoInfo { Pos = 960, Bpm = 100 } },
                TimeSignatures =
                {
                    new TimeSignatureInfo { BarIndex = 0, Numerator = 4, Denominator = 4 },
                    new TimeSignatureInfo { BarIndex = 1, Numerator = 3, Denominator = 4 },
                },
                Tracks = { track, new TrackInfo { Name = "Second track" } },
            }));
            Window.Show();
            Render(Window);
            Editor.PianoPitchAxis.MovePitchToY(60.5, 75);
            Render(Window);
        }

        public void Dispose()
        {
            Invoke(Editor, "OnProjectWillChange");
            Document.SetSavePath(string.Empty);
            Window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

}
