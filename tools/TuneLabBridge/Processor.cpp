#include "Session.h"
#include "Track.h"

namespace tl
{
struct Stamp
{
    ino_t inode {};
    timespec modified {};
    explicit Stamp (const File& file)
    {
        struct stat info {};
        if (::lstat (file.getFullPathName().toRawUTF8(), &info) == 0 && S_ISREG (info.st_mode))
        {
            inode = info.st_ino;
            modified = info.st_mtimespec;
        }
    }
    Stamp() = default;
    bool operator== (const Stamp& other) const
    {
        return inode == other.inode && modified.tv_sec == other.modified.tv_sec &&
               modified.tv_nsec == other.modified.tv_nsec;
    }
};

class Processor final : public AudioProcessor, private Thread, private AsyncUpdater
{
public:
    Processor() : AudioProcessor (BusesProperties().withOutput ("Output", AudioChannelSet::stereo(), true)),
                  Thread ("TuneLab track reader")
    {
        startThread();
    }

    ~Processor() override
    {
        stopThread (-1);
        cancelPendingUpdate();
    }

    std::pair<std::shared_ptr<Session>, int> selection() const
    {
        const SpinLock::ScopedLockType guard (gate);
        return { session, lane };
    }

    void select (std::shared_ptr<Session> group, int channel)
    {
        std::unique_ptr<Track> previous;
        {
            const SpinLock::ScopedLockType guard (gate);
            session.swap (group);
            lane = channel;
            track.swap (previous);
            ++version;
        }
        ready.store (false);
        notify();
    }

    void processBlock (AudioBuffer<float>& buffer, MidiBuffer&) override
    {
        buffer.clear();
        auto* head = getPlayHead();
        double rate = getSampleRate();
        if (head == nullptr || ! (rate > 0))
            return;
        auto info = head->getPosition();
        if (! info)
            return;

        double seconds;
        if (auto samples = info->getTimeInSamples())
            seconds = (double) *samples / rate;
        else if (auto time = info->getTimeInSeconds())
            seconds = *time;
        else
            return;

        if (! std::isfinite (seconds) || std::abs (seconds) > 86400)
            return;
        const SpinLock::ScopedTryLockType guard (gate);
        if (! guard.isLocked() || session == nullptr)
            return;
        if (! isNonRealtime())
            session->clock.publish (seconds, info->getIsPlaying());
        if (track != nullptr && (info->getIsPlaying() || isNonRealtime()))
            track->render (buffer, seconds, rate);
    }

    void getStateInformation (MemoryBlock& dest) override
    {
        auto [group, channel] = selection();
        if (group != nullptr)
            group->save (dest, channel);
        else
            dest.reset();
    }

    void setStateInformation (const void* data, int size) override
    {
        int channel = 1;
        auto group = Session::restore (data, size, channel);
        select (std::move (group), channel);
    }

    const String getName() const override { return "TuneLab DAW Bridge"; }
    void prepareToPlay (double, int) override {}
    void releaseResources() override {}
    bool acceptsMidi() const override { return true; }
    bool producesMidi() const override { return false; }
    double getTailLengthSeconds() const override { return 0; }
    int getNumPrograms() override { return 1; }
    int getCurrentProgram() override { return 0; }
    void setCurrentProgram (int) override {}
    const String getProgramName (int) override { return {}; }
    void changeProgramName (int, const String&) override {}
    bool hasEditor() const override { return true; }
    AudioProcessorEditor* createEditor() override;
    std::atomic<bool> ready { false };

    void changed()
    {
        updateHostDisplay (ChangeDetails().withNonParameterStateChanged (true));
    }

private:
    void handleAsyncUpdate() override { changed(); }

    void run() override
    {
        Stamp audio, saved;
        int64 seen = -1;
        while (! threadShouldExit())
        {
            wait (100);
            std::shared_ptr<Session> group;
            int channel;
            int64 revision;
            {
                const SpinLock::ScopedLockType guard (gate);
                group = session;
                channel = lane;
                revision = version;
            }
            if (group == nullptr || ! group->clock.active.load())
                continue;
            if (seen != revision)
            {
                seen = revision;
                audio = saved = Stamp();
            }

            Stamp latest (group->folder.getChildFile ("Snapshot.tlpx"));
            if (! (latest == saved))
            {
                saved = latest;
                triggerAsyncUpdate();
            }
            auto file = group->folder.getChildFile ("lane-" + String (channel) + ".pcm");
            Stamp next (file);
            if (audio == next)
                continue;
            auto replacement = next.inode ? Track::read (file) : nullptr;
            {
                const SpinLock::ScopedLockType guard (gate);
                if (version != revision)
                    continue;
                track.swap (replacement);
                ready.store (track != nullptr);
                audio = next;
            }
        }
    }

    mutable SpinLock gate;
    std::shared_ptr<Session> session;
    std::unique_ptr<Track> track;
    int lane = 1;
    int64 version = 0;
};

class Panel final : public AudioProcessorEditor, private Timer
{
public:
    explicit Panel (Processor& owner) : AudioProcessorEditor (owner), engine (owner)
    {
        setSize (450, 150);
        addAndMakeVisible (load);
        addAndMakeVisible (reveal);
        addAndMakeVisible (channel);
        addAndMakeVisible (status);
        load.setBounds (16, 44, 136, 30);
        reveal.setBounds (160, 44, 148, 30);
        channel.setBounds (316, 44, 118, 30);
        status.setBounds (12, 80, 424, 60);
        for (int i = 1; i <= lanes; ++i)
            channel.addItem ("Track " + String (i), i);
        channel.onChange = [this]
        {
            engine.select (engine.selection().first, channel.getSelectedId());
            engine.changed();
        };
        reveal.onClick = [this] { showSession(); };
        load.onClick = [this]
        {
            chooser = std::make_unique<FileChooser> ("Import a TuneLab project", File(), "*.tlpx");
            chooser->launchAsync (FileBrowserComponent::openMode | FileBrowserComponent::canSelectFiles,
                [self = Component::SafePointer<Panel> (this)] (const FileChooser& picker)
                {
                    auto file = picker.getResult();
                    if (self == nullptr || file == File())
                        return;
                    MemoryBlock bytes;
                    if (! file.hasFileExtension ("tlpx") || ! readProject (file, bytes))
                    {
                        self->error = "Cannot read .tlpx (maximum 32 MiB).";
                        return;
                    }
                    self->engine.select (Session::join (Uuid(), std::move (bytes)), 1);
                    self->engine.changed();
                    self->showSession();
                });
        };
        timerCallback();
        startTimerHz (4);
    }

    void paint (Graphics& g) override
    {
        g.fillAll (Colour (0xff18212c));
        g.setColour (Colour (0xffa4e2e1));
        g.setFont (18.0f);
        g.drawText ("TuneLab  /  DAW Bridge", 16, 7, 400, 30, Justification::centredLeft);
    }

private:
    void showSession()
    {
        if (auto group = engine.selection().first)
        {
            auto file = group->workingCopy();
            error = file.existsAsFile() ? "" : "Cannot create the working copy.";
            if (error.isEmpty())
                file.revealToUser();
        }
    }

    void timerCallback() override
    {
        auto [group, lane] = engine.selection();
        channel.setSelectedId (lane, dontSendNotification);
        channel.setEnabled (group != nullptr);
        reveal.setEnabled (group != nullptr);
        String message = "Import a .tlpx, then open the revealed copy in TuneLab.";
        if (group != nullptr)
        {
            message = "Session " + group->id.toString().substring (0, 8) + "   /   ";
            if (! group->clock.active.load())
                message += "Show and open the embedded copy in TuneLab.";
            else if (engine.ready.load())
                message += "Audio cached. Duplicate this instrument for another track.";
            else
                message += "Waiting for audio. Check the track and synthesis in TuneLab.";
        }
        status.setText (error.isEmpty() ? message : error, dontSendNotification);
    }

    Processor& engine;
    TextButton load { "Import .tlpx" }, reveal { "Show in Finder" };
    ComboBox channel;
    Label status;
    String error;
    std::unique_ptr<FileChooser> chooser;
};

AudioProcessorEditor* Processor::createEditor() { return new Panel (*this); }
}

juce::AudioProcessor* JUCE_CALLTYPE createPluginFilter() { return new tl::Processor(); }
