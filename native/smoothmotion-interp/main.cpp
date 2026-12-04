// Raises the frame rate of a raw video stream with motion-compensated interpolation
// (MVTools FlowFPS, run through the VapourSynth C API, so no Python is needed).
//
// Usage: smoothmotion-interp WIDTH HEIGHT FPS_NUM FPS_DEN OUT_NUM OUT_DEN MVTOOLS_LIBRARY
//
// Reads 8-bit YUV 4:2:0 frames of WIDTH x HEIGHT at FPS_NUM/FPS_DEN from standard input and
// writes frames of the same size at OUT_NUM/OUT_DEN to standard output until the input ends.
// Set SMOOTHMOTION_STATS=1 to print the frame counts and peak memory use when it finishes.

#include <VapourSynth4.h>

#include <sched.h>
#include <sys/resource.h>
#include <unistd.h>

#include <algorithm>
#include <atomic>
#include <cerrno>
#include <condition_variable>
#include <csignal>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <deque>
#include <map>
#include <mutex>
#include <string>
#include <vector>

namespace {

// Motion search looks one frame either way and requests arrive slightly out of order, so the
// source keeps the newest frames; nothing older than this is asked for again.
constexpr size_t kKeptFrames = 8;
// Below about 320 MiB VapourSynth evicts MVTools' intermediate frames and recomputes them,
// which halves the speed; above it the peak memory use hardly changes.
constexpr int64_t kCacheBytes = 384LL * 1024 * 1024;
// Outstanding output frames per worker thread: one keeps the threads idle part of the time.
constexpr int kRequestsPerThread = 2;
// A clip's length is fixed when it is created, while the stream ends whenever its input does,
// so the clip is declared as long as a day of 60 fps video.
constexpr int kDeclaredFrames = 24 * 60 * 60 * 60;
constexpr int kPlanes = 3;

const VSAPI *vsapi = nullptr;

[[noreturn]] void Fail(const std::string &message) {
    std::fprintf(stderr, "smoothmotion-interp: %s\n", message.c_str());
    std::exit(1);
}

int64_t ParsePositive(const char *text, const char *name) {
    char *end = nullptr;
    errno = 0;
    const long long value = std::strtoll(text, &end, 10);
    if (errno != 0 || end == text || *end != '\0' || value <= 0) {
        Fail(std::string("invalid ") + name + ": " + text);
    }
    return value;
}

bool ReadFully(int fd, uint8_t *buffer, size_t size) {
    size_t done = 0;
    while (done < size) {
        const ssize_t count = read(fd, buffer + done, size - done);
        if (count > 0) {
            done += static_cast<size_t>(count);
        } else if (count < 0 && errno == EINTR) {
            continue;
        } else {
            return false;
        }
    }
    return true;
}

bool WriteFully(int fd, const uint8_t *buffer, size_t size) {
    size_t done = 0;
    while (done < size) {
        const ssize_t count = write(fd, buffer + done, size - done);
        if (count > 0) {
            done += static_cast<size_t>(count);
        } else if (count < 0 && errno == EINTR) {
            continue;
        } else {
            return false;
        }
    }
    return true;
}

int AvailableCpus() {
    cpu_set_t cpus;
    return sched_getaffinity(0, sizeof cpus, &cpus) == 0 ? CPU_COUNT(&cpus) : 0;
}

// Frames from standard input, in order. VapourSynth calls GetFrame from one thread at a time
// (fmUnordered), but the writer reads Count and Ended from its own thread.
struct Source {
    VSVideoInfo info{};
    std::vector<uint8_t> packed;
    std::deque<const VSFrame *> kept;
    int first = 0;
    std::atomic<int> count{0};
    std::atomic<bool> ended{false};

    static const VSFrame *VS_CC GetFrame(int n, int reason, void *instance, void **, VSFrameContext *context,
                                         VSCore *core, const VSAPI *api) {
        if (reason != arInitial) {
            return nullptr;
        }
        auto *source = static_cast<Source *>(instance);
        while (!source->ended && source->count <= n) {
            if (!ReadFully(STDIN_FILENO, source->packed.data(), source->packed.size())) {
                source->ended = true;
                break;
            }
            source->Keep(source->Unpack(core, api), api);
        }
        if (source->kept.empty()) {
            api->setFilterError("smoothmotion-interp: the input ended before its first frame", context);
            return nullptr;
        }
        // Past the end of the input the last frame stands in, so the final interpolations hold still.
        const int index = std::clamp(n, source->first, source->count - 1);
        return api->addFrameRef(source->kept[static_cast<size_t>(index - source->first)]);
    }

    static void VS_CC Free(void *instance, VSCore *, const VSAPI *api) {
        auto *source = static_cast<Source *>(instance);
        for (const VSFrame *frame : source->kept) {
            api->freeFrame(frame);
        }
        delete source;
    }

    VSFrame *Unpack(VSCore *core, const VSAPI *api) const {
        VSFrame *frame = api->newVideoFrame(&info.format, info.width, info.height, nullptr, core);
        const uint8_t *from = packed.data();
        for (int plane = 0; plane < kPlanes; plane++) {
            const int width = api->getFrameWidth(frame, plane);
            const int height = api->getFrameHeight(frame, plane);
            const ptrdiff_t stride = api->getStride(frame, plane);
            uint8_t *to = api->getWritePtr(frame, plane);
            for (int row = 0; row < height; row++, from += width, to += stride) {
                std::memcpy(to, from, static_cast<size_t>(width));
            }
        }
        VSMap *props = api->getFramePropertiesRW(frame);
        api->mapSetInt(props, "_DurationNum", info.fpsDen, maReplace);
        api->mapSetInt(props, "_DurationDen", info.fpsNum, maReplace);
        api->mapSetInt(props, "_FieldBased", 0, maReplace);
        return frame;
    }

    void Keep(const VSFrame *frame, const VSAPI *api) {
        kept.push_back(frame);
        count++;
        if (kept.size() > kKeptFrames) {
            api->freeFrame(kept.front());
            kept.pop_front();
            first++;
        }
    }
};

// Finished output frames, collected from VapourSynth's worker threads and kept by frame number.
struct Results {
    std::mutex mutex;
    std::condition_variable changed;
    std::map<int, const VSFrame *> frames;
    std::string error;
    int pending = 0;

    void Ask(VSNode *node, int frame) {
        {
            std::lock_guard<std::mutex> lock(mutex);
            pending++;
        }
        vsapi->getFrameAsync(frame, node, Done, this);
    }

    static void VS_CC Done(void *user, const VSFrame *frame, int n, VSNode *, const char *error) {
        auto *results = static_cast<Results *>(user);
        std::lock_guard<std::mutex> lock(results->mutex);
        results->pending--;
        if (frame != nullptr) {
            results->frames[n] = frame;
        } else if (results->error.empty()) {
            results->error = error != nullptr ? error : "unknown error";
        }
        results->changed.notify_all();
    }
};

VSNode *Invoke(VSPlugin *plugin, const char *function, VSMap *args) {
    VSMap *result = vsapi->invoke(plugin, function, args);
    vsapi->freeMap(args);
    if (const char *error = vsapi->mapGetError(result)) {
        Fail(std::string(function) + ": " + error);
    }
    VSNode *node = vsapi->mapGetNode(result, "clip", 0, nullptr);
    vsapi->freeMap(result);
    return node;
}

VSPlugin *LoadMvTools(const char *path, VSCore *core) {
    VSMap *args = vsapi->createMap();
    vsapi->mapSetData(args, "path", path, -1, dtUtf8, maReplace);
    VSMap *result = vsapi->invoke(vsapi->getPluginByNamespace("std", core), "LoadPlugin", args);
    vsapi->freeMap(args);
    if (const char *error = vsapi->mapGetError(result)) {
        Fail(std::string("cannot load MVTools: ") + error);
    }
    vsapi->freeMap(result);
    VSPlugin *plugin = vsapi->getPluginByNamespace("mv", core);
    if (plugin == nullptr) {
        Fail(std::string(path) + " is not MVTools");
    }
    return plugin;
}

VSNode *Analyse(VSPlugin *mv, VSNode *super, bool backward) {
    VSMap *args = vsapi->createMap();
    vsapi->mapSetNode(args, "super", super, maReplace);
    vsapi->mapSetInt(args, "isb", backward ? 1 : 0, maReplace);
    vsapi->mapSetInt(args, "blksize", 16, maReplace);
    vsapi->mapSetInt(args, "overlap", 8, maReplace);
    vsapi->mapSetInt(args, "search", 4, maReplace);
    vsapi->mapSetInt(args, "searchparam", 2, maReplace);
    vsapi->mapSetInt(args, "truemotion", 1, maReplace);
    return Invoke(mv, "Analyse", args);
}

// Builds Super -> Analyse (both directions) -> FlowFPS, the settings measured as fast enough
// for 1080p at twice the input rate on four cores.
VSNode *Interpolate(VSPlugin *mv, VSNode *clip, int64_t outNum, int64_t outDen, std::vector<VSNode *> &owned) {
    VSMap *args = vsapi->createMap();
    vsapi->mapSetNode(args, "clip", clip, maReplace);
    vsapi->mapSetInt(args, "pel", 1, maReplace);
    vsapi->mapSetInt(args, "sharp", 2, maReplace);
    vsapi->mapSetInt(args, "rfilter", 4, maReplace);
    VSNode *super = owned.emplace_back(Invoke(mv, "Super", args));
    VSNode *backward = owned.emplace_back(Analyse(mv, super, true));
    VSNode *forward = owned.emplace_back(Analyse(mv, super, false));

    args = vsapi->createMap();
    vsapi->mapSetNode(args, "clip", clip, maReplace);
    vsapi->mapSetNode(args, "super", super, maReplace);
    vsapi->mapSetNode(args, "mvbw", backward, maReplace);
    vsapi->mapSetNode(args, "mvfw", forward, maReplace);
    vsapi->mapSetInt(args, "num", outNum, maReplace);
    vsapi->mapSetInt(args, "den", outDen, maReplace);
    vsapi->mapSetInt(args, "mask", 2, maReplace);
    return owned.emplace_back(Invoke(mv, "FlowFPS", args));
}

void Pack(const VSFrame *frame, std::vector<uint8_t> &packed) {
    uint8_t *to = packed.data();
    for (int plane = 0; plane < kPlanes; plane++) {
        const int width = vsapi->getFrameWidth(frame, plane);
        const int height = vsapi->getFrameHeight(frame, plane);
        const ptrdiff_t stride = vsapi->getStride(frame, plane);
        const uint8_t *from = vsapi->getReadPtr(frame, plane);
        for (int row = 0; row < height; row++, from += stride, to += width) {
            std::memcpy(to, from, static_cast<size_t>(width));
        }
    }
}

}  // namespace

int main(int argc, char **argv) {
    if (argc != 8) {
        std::fprintf(stderr, "usage: %s WIDTH HEIGHT FPS_NUM FPS_DEN OUT_NUM OUT_DEN MVTOOLS_LIBRARY\n", argv[0]);
        return 2;
    }
    const int64_t width = ParsePositive(argv[1], "width");
    const int64_t height = ParsePositive(argv[2], "height");
    const int64_t fpsNum = ParsePositive(argv[3], "input rate numerator");
    const int64_t fpsDen = ParsePositive(argv[4], "input rate denominator");
    const int64_t outNum = ParsePositive(argv[5], "output rate numerator");
    const int64_t outDen = ParsePositive(argv[6], "output rate denominator");
    if (width % 2 != 0 || height % 2 != 0) {
        Fail("4:2:0 frames need an even width and height");
    }

    // A reader that goes away is the normal way the stream ends; see it as a failed write.
    std::signal(SIGPIPE, SIG_IGN);

    vsapi = getVapourSynthAPI(VAPOURSYNTH_API_VERSION);
    if (vsapi == nullptr) {
        Fail("the VapourSynth library does not provide API version 4");
    }
    VSCore *core = vsapi->createCore(0);
    const int threads = vsapi->setThreadCount(AvailableCpus(), core);
    vsapi->setMaxCacheSize(kCacheBytes, core);
    VSPlugin *mv = LoadMvTools(argv[7], core);

    auto *source = new Source;
    if (!vsapi->queryVideoFormat(&source->info.format, cfYUV, stInteger, 8, 1, 1, core)) {
        Fail("cannot describe YUV 4:2:0");
    }
    source->info.fpsNum = fpsNum;
    source->info.fpsDen = fpsDen;
    source->info.width = static_cast<int>(width);
    source->info.height = static_cast<int>(height);
    source->info.numFrames = kDeclaredFrames;
    source->packed.resize(static_cast<size_t>(width * height * 3 / 2));

    std::vector<VSNode *> owned;
    VSNode *clip = owned.emplace_back(vsapi->createVideoFilter2(
        "SmoothMotionSource", &source->info, Source::GetFrame, Source::Free, fmUnordered, nullptr, 0, source, core));
    VSNode *smooth = Interpolate(mv, clip, outNum, outDen, owned);

    const int total = vsapi->getVideoInfo(smooth)->numFrames;
    const int ahead = std::max(threads, 1) * kRequestsPerThread;
    const bool stats = std::getenv("SMOOTHMOTION_STATS") != nullptr;
    // The input frame an output frame starts from.
    const auto sourceFrame = [&](int64_t output) { return output * outDen * fpsNum / (outNum * fpsDen); };
    std::vector<uint8_t> packed(source->packed.size());
    Results results;
    int requested = 0;
    int written = 0;
    bool failed = false;
    int64_t peakFramebuffers = 0;
    while (written < total) {
        while (requested < total && requested < written + ahead) {
            results.Ask(smooth, requested++);
        }

        const VSFrame *frame = nullptr;
        {
            std::unique_lock<std::mutex> lock(results.mutex);
            results.changed.wait(lock, [&] { return !results.error.empty() || results.frames.count(written) != 0; });
            if (!results.error.empty()) {
                std::fprintf(stderr, "smoothmotion-interp: %s\n", results.error.c_str());
                failed = true;
                break;
            }
            frame = results.frames[written];
            results.frames.erase(written);
        }

        // Once the input has ended, stop at its last frame.
        if (source->ended && sourceFrame(written) >= source->count - 1) {
            vsapi->freeFrame(frame);
            break;
        }
        Pack(frame, packed);
        vsapi->freeFrame(frame);
        if (stats) {
            VSCoreInfo info{};
            vsapi->getCoreInfo(core, &info);
            peakFramebuffers = std::max(peakFramebuffers, info.usedFramebufferSize);
        }
        if (!WriteFully(STDOUT_FILENO, packed.data(), packed.size())) {
            break;
        }
        written++;
    }

    // Requests still running hold references into the graph, so let them finish before freeing it.
    {
        std::unique_lock<std::mutex> lock(results.mutex);
        results.changed.wait(lock, [&] { return results.pending == 0; });
        for (const auto &entry : results.frames) {
            vsapi->freeFrame(entry.second);
        }
    }
    if (stats) {
        rusage usage{};
        getrusage(RUSAGE_SELF, &usage);
        std::fprintf(stderr, "smoothmotion-interp: %d frames in, %d out, %d threads, peak %ld MiB, framebuffers %lld MiB\n",
                     source->count.load(), written, threads, usage.ru_maxrss / 1024,
                     static_cast<long long>(peakFramebuffers / (1024 * 1024)));
    }
    for (VSNode *node : owned) {
        vsapi->freeNode(node);
    }
    vsapi->freeCore(core);
    return failed ? 1 : 0;
}
