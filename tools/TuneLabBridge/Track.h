#pragma once
#include <juce_audio_processors/juce_audio_processors.h>
#include <cmath>

namespace tl
{
using namespace juce;

// TrackPublisher.cs publishes complete little-endian stereo regions by rename.
// The reader owns all samples, so a new revision cannot invalidate a playing buffer.
struct Track
{
    struct Region
    {
        int start;
        std::vector<float> samples;
    };
    int rate = 0;
    std::vector<Region> regions;

    static std::unique_ptr<Track> read (const File& file)
    {
        FileInputStream in (file);
        if (! in.openedOk() || in.getTotalLength() < 12 ||
            in.getTotalLength() > 512 * 1024 * 1024 || in.readInt() != 0x31414c54)
            return {};

        auto track = std::make_unique<Track>();
        track->rate = in.readInt();
        int count = in.readInt();
        if (track->rate < 8000 || track->rate > 384000 || count < 0 || count > 65536)
            return {};

        for (int i = 0; i < count; ++i)
        {
            if (in.getNumBytesRemaining() < 8)
                return {};
            int start = in.readInt(), length = in.readInt();
            if (length < 0 || int64 (length) * 8 > in.getNumBytesRemaining())
                return {};
            if (length == 0)
                continue;
            Region region { start, std::vector<float> ((size_t) length * 2) };
            if (in.read (region.samples.data(), length * 8) != length * 8)
                return {};
            for (auto sample : region.samples)
                if (! std::isfinite (sample))
                    return {};
            track->regions.push_back (std::move (region));
        }
        if (in.getNumBytesRemaining() != 0)
            return {};
        return track;
    }

    void render (AudioBuffer<float>& out, double seconds, double hostRate) const noexcept
    {
        if (out.getNumChannels() == 0 || ! (hostRate > 0))
            return;
        auto* left = out.getWritePointer (0);
        auto* right = out.getNumChannels() > 1 ? out.getWritePointer (1) : nullptr;
        double step = rate / hostRate;
        for (auto& region : regions)
        {
            double first = seconds * rate - region.start;
            int frames = (int) region.samples.size() / 2;
            if (first >= frames || first + step * out.getNumSamples() <= 0)
                continue;
            for (int i = 0; i < out.getNumSamples(); ++i)
            {
                double pos = first + step * i;
                if (pos < 0 || pos >= frames)
                    continue;
                int index = (int) pos;
                float frac = (float) (pos - index);
                auto interpolate = [&] (int channel)
                {
                    int k = index * 2 + channel;
                    float a = region.samples[(size_t) k];
                    float b = index + 1 < frames ? region.samples[(size_t) k + 2] : 0.0f;
                    return a + frac * (b - a);
                };
                float l = interpolate (0), r = interpolate (1);
                left[i] += right != nullptr ? l : (l + r) * 0.5f;
                if (right != nullptr)
                    right[i] += r;
            }
        }
    }
};
}
