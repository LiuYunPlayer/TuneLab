#pragma once
#include <juce_audio_processors/juce_audio_processors.h>
#include <CommonCrypto/CommonDigest.h>
#include <array>
#include <atomic>
#include <cmath>
#include <fcntl.h>
#include <mutex>
#include <sys/mman.h>
#include <sys/stat.h>
#include <unistd.h>

namespace tl
{
using namespace juce;
constexpr int lanes = 16;
constexpr int maxProjectBytes = 32 * 1024 * 1024;

inline bool readProject (const File& file, MemoryBlock& bytes)
{
    FileInputStream in (file);
    auto size = in.getTotalLength();
    if (! in.openedOk() || size < 1 || size > maxProjectBytes)
        return false;
    bytes.setSize ((size_t) size);
    return in.read (bytes.getData(), (int) size) == size;
}

using Digest = std::array<unsigned char, CC_SHA256_DIGEST_LENGTH>;
inline Digest digest (const MemoryBlock& bytes)
{
    Digest result {};
    CC_SHA256 (bytes.getData(), (CC_LONG) bytes.getSize(), result.data());
    return result;
}

// One page per live editor session. Several lanes may see the same host block.
// A contending writer skips the update. The UI can miss a frame, audio must not wait.
struct Clock
{
    ~Clock() { if (page != nullptr) ::munmap (page, 4096); }
    bool open (const File& file, bool create)
    {
        int flags = O_RDWR | O_NOFOLLOW | O_CLOEXEC | (create ? O_CREAT | O_EXCL : 0);
        int fd = ::open (file.getFullPathName().toRawUTF8(), flags, 0600);
        if (fd < 0)
            return false;
        struct stat info {};
        bool valid = ::fstat (fd, &info) == 0 && S_ISREG (info.st_mode) && info.st_nlink == 1 &&
                     info.st_uid == ::getuid() && (create ? ::ftruncate (fd, 4096) == 0 : info.st_size == 4096);
        auto ptr = valid
            ? ::mmap (nullptr, 4096, PROT_READ | PROT_WRITE, MAP_SHARED, fd, 0) : MAP_FAILED;
        ::close (fd);
        if (ptr == MAP_FAILED)
            return false;
        page = static_cast<uint64_t*> (ptr);
        sequence = __atomic_load_n (page, __ATOMIC_ACQUIRE) & ~uint64_t (1);
        return true;
    }

    void publish (double seconds, bool playing) noexcept
    {
        if (! active.load (std::memory_order_acquire) || writing.test_and_set (std::memory_order_acquire))
            return;
        // See HostClock.cs. An odd sequence denotes an incomplete update.
        __atomic_store_n (page, ++sequence, __ATOMIC_SEQ_CST);
        __atomic_thread_fence (__ATOMIC_SEQ_CST);
        page[1] = (uint64_t) Time::currentTimeMillis();
        std::memcpy (page + 2, &seconds, sizeof (seconds));
        page[3] = playing ? 1 : 0;
        __atomic_store_n (page, ++sequence, __ATOMIC_RELEASE);
        writing.clear (std::memory_order_release);
    }

    std::atomic<bool> active { false };
private:
    std::atomic_flag writing = ATOMIC_FLAG_INIT;
    uint64_t* page = nullptr;
    uint64_t sequence = 0;
};

// The host stores bytes, never a path. Restoring a preset has no filesystem
// side effects. Only an explicit user action materialises a private working copy.
struct Session
{
    const Uuid requested, id;
    const File folder;
    Clock clock;

    Session (Uuid group, Uuid local, const File& root, MemoryBlock initial)
        : requested (group), id (local), folder (root.getChildFile (local.toString())),
          project (std::move (initial)) {}

    // Do not resume stale edits from e.g. another version of the same song.
    // A missing, partial or different render starts with a separate working copy.
    bool resume()
    {
        struct stat info {};
        if (::lstat (folder.getFullPathName().toRawUTF8(), &info) != 0 ||
            ! S_ISDIR (info.st_mode) || info.st_uid != ::getuid() || (info.st_mode & 0077) != 0)
            return false;
        auto hash = digest (project);
        MemoryBlock marker, current;
        if (! readProject (folder.getChildFile ("cache.sha256"), marker) ||
            ! marker.matches (hash.data(), hash.size()) ||
            ! readProject (folder.getChildFile ("Snapshot.tlpx"), current) || current != project ||
            ! clock.open (folder.getChildFile ("clock"), false))
            return false;
        clock.active.store (true, std::memory_order_release);
        return true;
    }

    static File root()
    {
        return File::getSpecialLocation (File::userHomeDirectory)
            .getChildFile ("Library/Application Support/TuneLab/DawSessions");
    }

    static std::shared_ptr<Session> join (Uuid group, MemoryBlock bytes, const File& base = root())
    {
        static std::vector<std::weak_ptr<Session>> sessions;
        static std::mutex registry;
        std::lock_guard lock (registry);
        for (auto i = sessions.begin(); i != sessions.end();)
        {
            if (auto existing = i->lock())
            {
                if ((existing->id == group || existing->requested == group) && existing->snapshot() == bytes)
                    return existing;
                ++i;
            }
            else
                i = sessions.erase (i);
        }

        auto created = std::make_shared<Session> (group, group, base, std::move (bytes));
        if (created->folder.exists() && ! created->resume())
            created = std::make_shared<Session> (group, Uuid(), base, std::move (created->project));
        sessions.push_back (created);
        return created;
    }

    File workingCopy()
    {
        std::lock_guard lock (files);
        auto input = folder.getChildFile ("Session.tlpx");
        auto current = folder.getChildFile ("Snapshot.tlpx");
        if (! clock.active.load())
        {
            if (folder.getParentDirectory().createDirectory().failed() ||
                ::mkdir (folder.getFullPathName().toRawUTF8(), 0700) != 0 ||
                ! input.replaceWithData (project.getData(), project.getSize()) ||
                ! clock.open (folder.getChildFile ("clock"), true))
                return {};
            clock.active.store (true, std::memory_order_release);
        }
        return current.existsAsFile() ? current : input;
    }

    MemoryBlock snapshot()
    {
        std::lock_guard lock (files);
        MemoryBlock latest;
        if (clock.active.load() && readProject (folder.getChildFile ("Snapshot.tlpx"), latest))
            project = std::move (latest);
        return project;
    }

    void save (MemoryBlock& dest, int lane)
    {
        auto bytes = snapshot();
        auto hash = digest (bytes);
        dest.reset();
        MemoryOutputStream out (dest, false);
        out.write ("TLV1", 4);
        out.write (id.getRawData(), 16);
        out.writeInt (lane);
        out.writeInt ((int) bytes.getSize());
        out.write (hash.data(), hash.size());
        out.write (bytes.getData(), bytes.getSize());
    }

    static std::shared_ptr<Session> restore (const void* data, int size, int& lane)
    {
        constexpr int header = 28 + CC_SHA256_DIGEST_LENGTH;
        if (data == nullptr || size <= header || size > maxProjectBytes + header ||
            std::memcmp (data, "TLV1", 4) != 0)
            return {};
        auto p = static_cast<const uint8*> (data);
        Uuid group (p + 4);
        int selected = (int) ByteOrder::littleEndianInt (p + 20);
        if (group.isNull() || selected < 1 || selected > lanes ||
            (int) ByteOrder::littleEndianInt (p + 24) != size - header)
            return {};
        MemoryBlock bytes (p + header, (size_t) (size - header));
        if (std::memcmp (digest (bytes).data(), p + 28, CC_SHA256_DIGEST_LENGTH) != 0)
            return {};
        lane = selected;
        return join (group, std::move (bytes));
    }

private:
    std::mutex files;
    MemoryBlock project;
};
}
