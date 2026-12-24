#include "Session.h"
#include "Track.h"
#include <iostream>
#include <stdexcept>

namespace
{
using namespace juce;
void check (bool ok, const char* description)
{
    if (! ok)
        throw std::runtime_error (description);
}

struct ClockFixture : AudioPlayHead
{
    int64 samples = 0;
    bool playing = true;
    Optional<PositionInfo> getPosition() const override
    {
        PositionInfo pos;
        pos.setIsPlaying (playing);
        pos.setTimeInSamples (samples);
        return pos;
    }
};

struct TempRoot
{
    File path = File::getSpecialLocation (File::tempDirectory).getNonexistentChildFile ("TLTest", "", false);
    ~TempRoot() { path.deleteRecursively(); }
};

void writeMarker (const File& file, float scale)
{
    MemoryOutputStream out;
    out.writeInt (0x31414c54);
    out.writeInt (48000);
    out.writeInt (1);
    out.writeInt (12000);
    out.writeInt (4);
    for (int i = 0; i < 4; ++i)
    {
        out.writeFloat (i * scale / 16);
        out.writeFloat (-3 * i * scale / 16);
    }
    check (file.replaceWithData (out.getData(), out.getDataSize()), "fixture write");
}

void run()
{
    TempRoot temp;
    auto group = tl::Session::join (Uuid(), MemoryBlock ("seed", 4), temp.path);
    check (! group->folder.exists(), "no restore-time writes");
    check (group->workingCopy().existsAsFile(), "create working copy");
    auto file = group->folder.getChildFile ("Snapshot.tlpx");
    check (file.replaceWithData ("edited", 6), "update snapshot");
    check (group->snapshot() == MemoryBlock ("edited", 6), "capture edits");

    MemoryBlock a, b;
    group->save (a, 1);
    group->save (b, 2);
    int lane = 0;
    check (tl::Session::restore (b.getData(), (int) b.getSize(), lane) == group && lane == 2, "same session, second lane");
    check (! tl::Session::restore (a.getData(), (int) a.getSize() - 1, lane), "reject truncation");
    MemoryBlock bad = b;
    bad[bad.getSize() - 1] ^= 1;
    check (! tl::Session::restore (bad.getData(), (int) bad.getSize(), lane), "reject corrupt snapshot");

    auto first = group->folder.getChildFile ("lane-1.pcm");
    auto second = group->folder.getChildFile ("lane-2.pcm");
    writeMarker (first, 1);
    writeMarker (second, 0.5f);
    ClockFixture clock;
    MidiBuffer midi;
    AudioBuffer<float> out (2, 8);
    std::unique_ptr<AudioProcessor> processor (createPluginFilter());
    processor->setPlayHead (&clock);
    auto render = [&]
    {
        out.clear();
        processor->processBlock (out, midi);
    };

    for (auto* state : { &a, &b })
    {
        float scale = state == &a ? 1.0f : 0.5f;
        processor->setStateInformation (state->getData(), (int) state->getSize());
        processor->setRateAndBufferSizeDetails (48000, 8);
        processor->prepareToPlay (48000, 8);
        clock.samples = 12000;
        clock.playing = true;
        for (int i = 0; i < 200; ++i)
        {
            Thread::sleep (10);
            render();
            if (out.getMagnitude (0, 8) > 0)
                break;
        }
        check (out.getSample (0, 1) == scale / 16 && out.getSample (1, 1) == -3 * scale / 16, "lane routing");
        clock.samples += 96000;
        render();
        check (out.getMagnitude (0, 8) == 0, "seek past end");
        clock.samples = 12000;
        render();
        check (out.getSample (0, 2) == scale / 8, "loop back");
        clock.playing = false;
        render();
        check (out.getMagnitude (0, 8) == 0, "stopped");
        processor->setNonRealtime (true);
        render();
        check (out.getSample (0, 2) == scale / 8, "offline");
        processor->setNonRealtime (false);
        processor->releaseResources();

        processor->setRateAndBufferSizeDetails (44100, 8);
        processor->prepareToPlay (44100, 8);
        clock.playing = true;
        clock.samples = 11025;
        render();
        check (std::abs (out.getSample (0, 1) - scale * 48000 / 44100 / 16) < 1.0e-5f, "sample-rate conversion");
        processor->releaseResources();
        MemoryBlock roundTrip;
        processor->getStateInformation (roundTrip);
        check (roundTrip == *state, "state round trip");
    }

    processor->setPlayHead (nullptr);
    processor.reset();
    FileInputStream page (group->folder.getChildFile ("clock"));
    check (page.readInt64() > 0 && page.readInt64() > 0 &&
           page.readDouble() == 0.25 && page.readInt64() == 1, "clock frame");
    check (first.replaceWithData ("bad", 3) && ! tl::Track::read (first), "reject truncated PCM");
    auto id = group->id;
    auto hash = tl::digest (group->snapshot());
    check (group->folder.getChildFile ("cache.sha256").replaceWithData (hash.data(), hash.size()), "mark ready");
    auto folder = group->folder;
    group.reset();
    auto cached = tl::Session::join (id, MemoryBlock ("edited", 6), temp.path);
    check (cached->clock.active.load() && cached->folder == folder, "resume matching render");
    auto conflict = tl::Session::join (id, MemoryBlock ("old", 3), temp.path);
    check (! conflict->clock.active.load() && conflict->folder != folder, "isolate conflicting edits");
    cached.reset();
    conflict.reset();
    auto restored = tl::Session::restore (a.getData(), (int) a.getSize(), lane);
    check (restored && restored->snapshot() == MemoryBlock ("edited", 6), "restore after processor teardown");
}
}

int main()
{
    juce::ScopedJuceInitialiser_GUI init;
    try { run(); }
    catch (const std::exception& error)
    {
        std::cerr << error.what() << '\n';
        return 1;
    }
    return 0;
}
