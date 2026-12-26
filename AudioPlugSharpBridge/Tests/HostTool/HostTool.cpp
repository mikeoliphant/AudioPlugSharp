// HostTool.cpp - command-line host for trying plugins, through the plugin ABI only. Without arguments it tests the example
// bundles next to it (bin/clap, bin/vst3): AudioPlugSharp's adapters and hosting against each other.
#include "PluginHost.h"

#include <algorithm>
#include <atomic>
#include <chrono>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <string>
#include <thread>
#include <vector>

namespace {

constexpr double kSampleRate = 48000;
constexpr uint32_t kFrames = 256;

int failures = 0;

void check(bool ok, const std::string& what) {
    std::printf("  [%s] %s\n", ok ? " ok " : "FAIL", what.c_str());

    if (!ok) ++failures;
}

class ToolHost : public aps::HostApi {
public:
    aps::HostInfo getInfo() override {
        aps::HostInfo info;
        info.name = "HostTool";

        return info;
    }

    void log(aps::LogLevel, std::string_view message) override {
        std::printf("  plugin: %.*s\n", static_cast<int>(message.size()), message.data());
    }

    void beginEdit(uint32_t) override { ++open; }
    void performEdit(uint32_t, double) override { ++edits; }
    void endEdit(uint32_t) override { --open; }
    void latencyChanged() override { restartWanted = true; }
    void parametersChanged(aps::ParamChanges changes) override {
        if (aps::hasFlag(changes, aps::ParamChanges::Values)) ++valueChanges;
        if (aps::hasFlag(changes, aps::ParamChanges::Text)) ++textChanges;
    }
    void stateChanged() override { ++stateChanges; }
    void requestRestart() override { restartWanted = true; ++restartRequests; }

    int open = 0;
    int edits = 0;
    int valueChanges = 0;
    int textChanges = 0;
    int stateChanges = 0;
    int restartRequests = 0;
    bool restartWanted = false;
};

// Buffers with the plugin's own ports and channels
class Audio {
public:
    explicit Audio(const aps::PluginApi& plugin) {
        const auto info = plugin.getInfo();

        for (uint32_t i = 0; i < info->numInputPorts; ++i) add(inputs_, plugin.getInputPort(i)->numChannels);
        for (uint32_t i = 0; i < info->numOutputPorts; ++i) add(outputs_, plugin.getOutputPort(i)->numChannels);
    }

    // One block: a 220 Hz sine in, the peak and any NaN of all outputs kept.
    aps_result process(const aps::PluginApi& plugin, const std::vector<aps_audio_event>& events = {},
                       bool inPlace = false) {
        for (uint32_t i = 0; i < kFrames; ++i) {
            const float sample = 0.25f * static_cast<float>(std::sin(2 * 3.14159265358979 * 220 * (position_ + i) / kSampleRate));

            for (auto& port : inputs_.samples) {
                for (auto& channel : port) channel[i] = sample;
            }
        }

        const auto in = inputs_.table();
        auto out = outputs_.table();

        if (inPlace) {
            // The first output's channels are the first input's
            for (uint32_t c = 0; c < std::min(in[0].num_channels, out[0].num_channels); ++c) out[0].channels[c] = in[0].channels[c];
        }

        aps_audio_event outputEvents[256];
        aps::ProcessData data{};
        data.inputs = in.data();
        data.outputs = out.data();
        data.num_input_ports = static_cast<uint32_t>(in.size());
        data.num_output_ports = static_cast<uint32_t>(out.size());
        data.events = events.data();
        data.num_events = static_cast<uint32_t>(events.size());
        data.output_events = outputEvents;
        data.output_event_capacity = 256;
        data.num_frames = kFrames;
        data.sample_format = APS_SAMPLE_FORMAT_FLOAT32;
        data.transport_flags = APS_TRANSPORT_FLAGS_PLAYING;
        data.project_sample = position_;
        data.tempo = 120;

        const aps_result result = plugin.process(data).code;

        position_ += kFrames;

        for (const auto& port : out) {
            for (uint32_t c = 0; c < port.num_channels; ++c) {
                const float* samples = static_cast<const float*>(port.channels[c]);

                for (uint32_t i = 0; i < kFrames; ++i) {
                    if (!std::isfinite(samples[i])) finite = false;
                    else peak = std::max(peak, std::abs(samples[i]));
                }
            }
        }

        return result;
    }

    bool hasInput() const { return !inputs_.samples.empty(); }
    bool hasOutput() const { return !outputs_.samples.empty(); }

    float peak = 0;
    bool finite = true;

private:
    struct Ports {
        std::vector<std::vector<std::vector<float>>> samples;
        std::vector<std::vector<void*>> pointers;

        std::vector<aps_audio_port_buffers> table() {
            std::vector<aps_audio_port_buffers> result;

            for (size_t p = 0; p < samples.size(); ++p) {
                for (size_t c = 0; c < samples[p].size(); ++c) pointers[p][c] = samples[p][c].data();

                result.push_back({pointers[p].data(), static_cast<uint32_t>(samples[p].size()), 0});
            }

            return result;
        }
    };

    static void add(Ports& ports, uint32_t channels) {
        ports.samples.emplace_back(channels, std::vector<float>(kFrames));
        ports.pointers.emplace_back(channels);
    }

    Ports inputs_;
    Ports outputs_;
    int64_t position_ = 0;
};

std::vector<double> paramValues(const aps::PluginApi& plugin) {
    std::vector<double> values(plugin.getParamCount().valueOr(0));

    for (uint32_t i = 0; i < values.size(); ++i) values[i] = plugin.getParamNormalized(i).valueOr(-1);

    return values;
}

// Prints up to 5 of the parameters `differs` picks, and returns how many there are
template <typename F>
int reportParams(const aps::PluginApi& plugin, uint32_t count, F&& differs) {
    int found = 0;

    for (uint32_t i = 0; i < count; ++i) {
        std::string detail;

        if (!differs(i, detail)) continue;

        if (++found <= 5) std::printf("    %u %s: %s\n", i, plugin.getParamInfo(i)->name.c_str(), detail.c_str());
    }

    return found;
}

std::string change(double from, double to) { return std::to_string(from) + " -> " + std::to_string(to); }

void describe(const aps::PluginApi& plugin) {
    const auto info = plugin.getInfo();

    std::printf("%s %s, %s (%s)\n", info->name.c_str(), info->version.c_str(), info->company.c_str(), info->category.c_str());

    for (uint32_t i = 0; i < info->numInputPorts; ++i) {
        const auto port = plugin.getInputPort(i);
        std::printf("  in  %u: %s, %u channels\n", i, port->name.c_str(), port->numChannels);
    }

    for (uint32_t i = 0; i < info->numOutputPorts; ++i) {
        const auto port = plugin.getOutputPort(i);
        std::printf("  out %u: %s, %u channels\n", i, port->name.c_str(), port->numChannels);
    }

    const uint32_t count = plugin.getParamCount().valueOr(0);

    std::printf("  %u parameters\n", count);

    for (uint32_t i = 0; i < std::min(count, 12u); ++i) {
        const auto param = plugin.getParamInfo(i);
        const double value = plugin.getParamNormalized(i).valueOr(0);
        const auto text = plugin.formatParam(i, value);

        std::printf("    %u [%s] %s = %s (%.4f, %u steps)\n", i, param->key.c_str(), param->name.c_str(),
                    text.ok() ? text->text.c_str() : "?", value, param->stepCount);
    }
}

void testText(const aps::PluginApi& plugin, uint32_t count) {
    const int noText = reportParams(plugin, count, [&](uint32_t i, std::string& detail) {
        detail = "no text";

        return !plugin.formatParam(i, plugin.getParamNormalized(i).valueOr(0)).ok();
    });

    check(noText == 0, "every parameter's value has a text");

    const int notParsed = reportParams(plugin, count, [&](uint32_t i, std::string& detail) {
        const double value = plugin.getParamNormalized(i).valueOr(0);
        const auto text = plugin.formatParam(i, value);
        double parsed = -1;

        if (!text.ok()) return false;

        const bool ok = plugin.parseParam(i, text->text, parsed).valueOr(false);
        detail = "\"" + text->text + "\" " + (ok ? change(value, parsed) : "isn't parsed");

        return !ok || std::abs(parsed - value) > 0.02;
    });

    std::printf("  %d of %u parameters don't read their own text back\n", notParsed, count);
}

// Audio on a thread of its own, main-thread work on this one, as in a real host
void testThreads(pluginhost::PluginHost& host, const aps::PluginApi& plugin, Audio& audio) {
    constexpr int kBlocks = 2000;
    std::atomic<bool> done{false};
    std::atomic<int> errors{0};
    std::vector<double> times;
    times.reserve(kBlocks);

    std::vector<aps_audio_event> chord;
    for (uint32_t key : {48u, 55u, 64u}) chord.push_back({APS_AUDIO_EVENT_TYPE_NOTE_ON, key - 48, key, 0, 0.8});

    std::thread thread([&] {
        for (int block = 0; block < kBlocks; ++block) {
            const auto start = std::chrono::steady_clock::now();

            if (audio.process(plugin, block == 0 ? chord : std::vector<aps_audio_event>{}) != APS_OK) ++errors;

            times.push_back(std::chrono::duration<double, std::micro>(std::chrono::steady_clock::now() - start).count());
        }

        done = true;
    });

    const uint32_t count = plugin.getParamCount().valueOr(0);
    uint32_t next = 0;

    // Sets parameters to the values they have, meanwhile
    while (!done) {
        if (count > 0) {
            const uint32_t index = next++ % count;
            plugin.setParamNormalized(index, plugin.getParamNormalized(index).valueOr(0));
        }

        host.runMainThread();
        std::this_thread::sleep_for(std::chrono::milliseconds(1));
    }

    thread.join();
    host.runMainThread();

    std::sort(times.begin(), times.end());

    check(errors == 0, std::to_string(kBlocks) + " blocks on an audio thread, without errors");
    check(audio.finite, "the output is finite");
    if (audio.hasOutput()) check(audio.peak > 0.0001f, "there is output (peak " + std::to_string(audio.peak) + ")");
    std::printf("  a block of %u: %.0f us median, %.0f us worst (budget %.0f)\n", kFrames, times[times.size() / 2],
                times.back(), kFrames / kSampleRate * 1e6);
}

void testSetParams(pluginhost::PluginHost& host, const aps::PluginApi& plugin, Audio& audio, uint32_t count) {
    int notRead = 0;

    const int notSet = reportParams(plugin, count, [&](uint32_t i, std::string& detail) {
        const uint32_t steps = plugin.getParamInfo(i)->stepCount;
        const double old = plugin.getParamNormalized(i).valueOr(0);
        double value = old < 0.5 ? 0.75 : 0.25;

        if (steps > 0) value = std::min<double>(steps, std::floor(value * (steps + 1))) / steps; // the step it lands on

        plugin.setParamNormalized(i, value);

        if (std::abs(plugin.getParamNormalized(i).valueOr(-1) - value) > 1e-6) ++notRead;

        audio.process(plugin);
        host.runMainThread();

        const double now = plugin.getParamNormalized(i).valueOr(-1);
        detail = "set to " + change(value, now) + " (was " + std::to_string(old) + ")";

        return std::abs(now - value) > 0.001;
    });

    check(notRead == 0, "a value that was just set reads back at once");
    std::printf("  %d of %u parameters don't keep the value they're given\n", notSet, count);
}

// AudioPlugSharp's UILayoutTestPlugin: its Preset sets the gain to -12 dB by itself (Quiet), changes only the state (Mark),
// or asks for a restart (Restart)
void testPreset(pluginhost::PluginHost& host, const aps::PluginApi& plugin, Audio& audio, const ToolHost& toolHost) {
    const int changes = toolHost.valueChanges;
    const int edits = toolHost.edits;

    const auto run = [&](int blocks) {
        for (int i = 0; i < blocks; ++i) {
            audio.process(plugin);
            host.runMainThread();
        }
    };

    plugin.setParamNormalized(2, 0.25);
    run(10);

    check(toolHost.valueChanges == changes + 1 && toolHost.edits == edits, "values the plugin sets are reported once, not as edits");
    check(plugin.formatParam(0, plugin.getParamNormalized(0).valueOr(0))->text == "-12.0dB", "the new value reads back");

    audio.peak = 0;
    run(10);
    check(std::abs(audio.peak - 0.25f * 0.2512f) < 0.001f, "the sound has it (peak " + std::to_string(audio.peak) + ")");

    const int stateChanges = toolHost.stateChanges;

    plugin.setParamNormalized(2, 0.75);
    run(10);
    check(toolHost.stateChanges == stateChanges + 1 && toolHost.valueChanges == changes + 1, "a change in the state is reported once");

    const int restarts = toolHost.restartRequests;

    plugin.setParamNormalized(2, 1);
    run(10);
    check(toolHost.restartRequests == restarts + 1, "a restart request is reported once");
}

void testState(pluginhost::PluginHost& host, const aps::PluginApi& plugin, const std::filesystem::path& file,
               const std::string& id, uint32_t count) {
    const auto state = plugin.saveState();

    check(state.ok() && !state->empty(), "state saved (" + std::to_string(state.ok() ? state->size() : 0) + " bytes)");

    if (!state.ok()) return;

    ToolHost secondHost;
    std::string error;
    const auto second = host.createPlugin(file, id, aps::makeHostApi(secondHost), error);

    check(second != nullptr, "a second instance" + (error.empty() ? "" : ": " + error));

    if (!second) return;

    check(second->loadState(*state).ok(), "it loads the state");

    // Some plugins finish loading on the audio or main thread
    Audio audio(*second);
    second->setupProcessing(kSampleRate, kFrames, aps::SampleFormat::Float32);
    second->setActive(true);

    for (int i = 0; i < 20; ++i) {
        audio.process(*second);
        host.runMainThread();
    }

    const auto expected = paramValues(plugin);
    const auto loaded = paramValues(*second);

    const int different = reportParams(plugin, count, [&](uint32_t i, std::string& detail) {
        detail = change(expected[i], loaded[i]);

        return std::abs(expected[i] - loaded[i]) > 0.001;
    });

    if (plugin.getInfo()->name == "UILayout Test") {
        check(secondHost.stateChanges == 0 && secondHost.valueChanges == 0, "loading a state isn't reported as a change");
    }

    // Not a check: Surge XT Effects loads its state without updating the values it reports, with plain CLAP calls too
    std::printf("  %d of %u values differ from the first instance's\n", different, count);
    check(second->setActive(false).ok(), "it stops");
}

int test(const std::filesystem::path& file, std::string id) {
    pluginhost::PluginHost host;
    std::string error;
    const auto plugins = host.listPlugins(file, error);

    if (plugins.empty()) {
        std::fprintf(stderr, "%s\n", error.c_str());

        return 1;
    }

    if (id.empty()) id = plugins[0].id;

    ToolHost toolHost;
    const auto plugin = host.createPlugin(file, id, aps::makeHostApi(toolHost), error);

    if (!plugin) {
        std::fprintf(stderr, "%s\n", error.c_str());

        return 1;
    }

    describe(*plugin);

    const uint32_t count = plugin->getParamCount().valueOr(0);

    std::printf("Parameter text\n");
    testText(*plugin, count);

    std::printf("Processing\n");
    check(plugin->setupProcessing(kSampleRate, kFrames, aps::SampleFormat::Float32).ok(), "set up");
    std::printf("  latency: %u samples\n", plugin->getLatency().valueOr(0));
    check(plugin->setActive(true).ok(), "started");

    Audio audio(*plugin);
    testThreads(host, *plugin, audio);

    if (audio.hasInput() && audio.hasOutput()) {
        audio.peak = 0;

        bool ok = true;

        for (int i = 0; i < 20; ++i) ok = ok && audio.process(*plugin, {}, true) == APS_OK;

        check(ok && audio.finite && audio.peak > 0.0001f, "input and output in the same buffers");
    }

    if (plugin->getInfo()->name == "UILayout Test") {
        std::printf("Values set by the plugin\n");
        testPreset(host, *plugin, audio, toolHost);
    }

    std::printf("Setting parameters\n");
    testSetParams(host, *plugin, audio, count);
    std::printf("  %d edits reported by the plugin%s\n", toolHost.edits, toolHost.restartWanted ? ", which wants a restart" : "");
    std::printf("  values changed by the plugin %d times, names or texts %d times; its state %d times\n", toolHost.valueChanges, toolHost.textChanges,
                toolHost.stateChanges);
    check(toolHost.open == 0, "no edit left open");

    std::printf("State\n");
    testState(host, *plugin, file, id, count);

    std::printf("Stopping\n");
    check(plugin->setActive(false).ok(), "stopped");
    check(plugin->setupProcessing(44100, 64, aps::SampleFormat::Float32).ok() && plugin->setActive(true).ok() &&
              plugin->setActive(false).ok(),
          "set up again at another rate");

    return 0;
}

int list(const std::filesystem::path& file) {
    pluginhost::PluginHost host;
    std::string error;

    for (const auto& plugin : host.listPlugins(file, error)) {
        std::printf("%s: %s %s (%s)\n", plugin.id.c_str(), plugin.name.c_str(), plugin.version.c_str(), plugin.vendor.c_str());
    }

    if (!error.empty()) std::fprintf(stderr, "%s\n", error.c_str());

    return error.empty() ? 0 : 1;
}

// The bundles the native build makes
int testExamples(const std::filesystem::path& folder) {
    namespace fs = std::filesystem;

    std::vector<fs::path> files;
    std::error_code ignored;

    for (const auto& entry : fs::directory_iterator(folder / "clap", ignored)) {
        files.push_back(entry.path() / (entry.path().filename().string() + ".clap"));
    }

    for (const auto& entry : fs::directory_iterator(folder / "vst3", ignored)) files.push_back(entry.path());

    check(!files.empty(), "example bundles in " + folder.string());

    for (const auto& file : files) {
        std::printf("\n== %s ==\n", file.filename().string().c_str());

        check(test(file, "") == 0, "it loads");
    }

    return 0;
}

} // namespace

int main(int argc, char** argv) {
    std::setvbuf(stdout, nullptr, _IONBF, 0); // a crash must not lose what came before it

    const std::string command = argc > 1 ? argv[1] : "";

    if (command == "list" && argc == 3) return list(argv[2]);

    if (argc == 1 || (command == "test" && (argc == 3 || argc == 4))) {
        const int result = argc == 1 ? testExamples(std::filesystem::absolute(argv[0]).parent_path())
                                     : test(argv[2], argc == 4 ? argv[3] : "");

        std::printf("%s\n", failures ? (std::to_string(failures) + " FAILED").c_str() : result ? "FAILED" : "All checks passed");

        return failures ? 1 : result;
    }

    std::fprintf(stderr, "Usage: HostTool                          tests the example plugins\n       HostTool list <file>\n       HostTool test <file> [plugin id]\n");

    return 2;
}
