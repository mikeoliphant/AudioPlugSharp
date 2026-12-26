#include "HostedPlugin.h"

#include "PluginHost.h"
#include "aps/EditorWindow.h" // the conversions between units and pixels

#include <algorithm>
#include <cstring>
#include <utility>

namespace pluginhost {

// ---------------------------------------------------------------------------
// The plugin ABI's function table.
// ---------------------------------------------------------------------------
struct HostedPlugin::Thunks {
    template <typename F>
    static aps_result guarded(void* self, F&& function) noexcept {
        try {
            return function(*static_cast<HostedPlugin*>(self));
        } catch (...) {
            return APS_EXCEPTION;
        }
    }

    // For the members with an output value
    template <typename T, typename F>
    static aps_result get(void* self, T* out, F&& function) noexcept {
        if (!out) return APS_INVALID_ARGUMENT;

        return guarded(self, [&](HostedPlugin& p) {
            function(p);

            return APS_OK;
        });
    }

    template <typename F>
    static aps_result withParam(void* self, uint32_t index, F&& function) noexcept {
        return guarded(self, [&](HostedPlugin& p) -> aps_result {
            if (index >= p.paramCount()) return APS_INVALID_ARGUMENT;

            return function(p);
        });
    }

    static aps_result portInfo(const std::vector<Port>& ports, uint32_t index, aps_port_info* out) {
        if (!out || index >= ports.size()) return APS_INVALID_ARGUMENT;

        copyText(ports[index].name.c_str(), out->name);
        out->num_channels = ports[index].channels;

        return APS_OK;
    }

    static void APS_CALL destroy(void* self) noexcept {
        auto* plugin = static_cast<HostedPlugin*>(self);

        plugin->owner_.remove(plugin); // first: closing an editor may run the message loop, and with it runMainThread
        delete plugin;
    }

    static aps_result APS_CALL getInfo(void* self, aps_plugin_info* out) noexcept {
        return get(self, out, [&](HostedPlugin& p) {
            *out = {};
            p.getInfo(*out);
            out->sample_formats = APS_SAMPLE_FORMAT_FLOAT32 | (p.supports64_ ? APS_SAMPLE_FORMAT_FLOAT64 : 0u);
            out->num_input_ports = static_cast<uint32_t>(p.inputs_.size());
            out->num_output_ports = static_cast<uint32_t>(p.outputs_.size());
        });
    }

    static aps_result APS_CALL getInputPort(void* self, uint32_t index, aps_port_info* out) noexcept {
        return guarded(self, [&](HostedPlugin& p) { return portInfo(p.inputs_, index, out); });
    }

    static aps_result APS_CALL getOutputPort(void* self, uint32_t index, aps_port_info* out) noexcept {
        return guarded(self, [&](HostedPlugin& p) { return portInfo(p.outputs_, index, out); });
    }

    static aps_result APS_CALL getParamCount(void* self, uint32_t* out) noexcept {
        return get(self, out, [&](HostedPlugin& p) { *out = p.paramCount(); });
    }

    static aps_result APS_CALL getParamInfo(void* self, uint32_t index, aps_param_info* out) noexcept {
        if (!out) return APS_INVALID_ARGUMENT;

        return withParam(self, index, [&](HostedPlugin& p) {
            *out = {};
            out->index = index;
            p.getParamInfo(index, *out);

            return APS_OK;
        });
    }

    static aps_result APS_CALL getParam(void* self, uint32_t index, double* out) noexcept {
        if (!out) return APS_INVALID_ARGUMENT;

        return withParam(self, index, [&](HostedPlugin& p) {
            *out = p.getParam(index);

            return APS_OK;
        });
    }

    static aps_result APS_CALL setParam(void* self, uint32_t index, double value) noexcept {
        return withParam(self, index, [&](HostedPlugin& p) {
            p.setParam(index, value);

            return APS_OK;
        });
    }

    static aps_result APS_CALL formatParam(void* self, uint32_t index, double value, aps_param_text* out) noexcept {
        if (!out) return APS_INVALID_ARGUMENT;

        return withParam(self, index, [&](HostedPlugin& p) { return p.formatParam(index, value, *out); });
    }

    static aps_result APS_CALL parseParam(void* self, uint32_t index, const char* text, double* value,
                                          uint8_t* out) noexcept {
        if (!text || !value || !out) return APS_INVALID_ARGUMENT;

        return withParam(self, index, [&](HostedPlugin& p) {
            *out = p.parseParam(index, text, *value) ? 1 : 0;

            return APS_OK;
        });
    }

    static aps_result APS_CALL setupProcessing(void* self, double sampleRate, uint32_t maxFrames,
                                               aps_sample_format format) noexcept {
        return guarded(self, [&](HostedPlugin& p) { return p.setupProcessing(sampleRate, maxFrames, format); });
    }

    static aps_result APS_CALL setActive(void* self, uint8_t active) noexcept {
        return guarded(self, [&](HostedPlugin& p) { return p.setActive(active != 0); });
    }

    static aps_result APS_CALL saveState(void* self, uint8_t* buffer, uint32_t capacity, uint32_t* count) noexcept {
        if (!count) return APS_INVALID_ARGUMENT;

        return guarded(self, [&](HostedPlugin& p) { return p.saveState(buffer, capacity, *count); });
    }

    static aps_result APS_CALL loadState(void* self, const uint8_t* data, uint32_t count) noexcept {
        if (!data && count > 0) return APS_INVALID_ARGUMENT;

        return guarded(self, [&](HostedPlugin& p) { return p.readState(data, count); });
    }

    static aps_result APS_CALL process(void* self, const aps_process_data* data) noexcept {
        if (!data) return APS_INVALID_ARGUMENT;

        // const in the ABI, although the plugin writes num_output_events
        return guarded(self, [&](HostedPlugin& p) { return p.process(const_cast<aps_process_data&>(*data)); });
    }

    static aps_result APS_CALL getLatency(void* self, uint32_t* out) noexcept {
        return get(self, out, [&](HostedPlugin& p) {
            *out = p.active_ ? p.latency() : 0;
        });
    }

    static aps_result APS_CALL getEditorInfo(void* self, aps_editor_info* out) noexcept {
        return get(self, out, [&](HostedPlugin& p) { p.getEditorInfo(*out); });
    }

    static aps_result APS_CALL openEditor(void* self, intptr_t window, aps_editor_window_type type,
                                          double scale) noexcept {
        return guarded(self, [&](HostedPlugin& p) { return p.openEditor(window, type, scale); });
    }

    static aps_result APS_CALL closeEditor(void* self) noexcept {
        return guarded(self, [&](HostedPlugin& p) {
            p.closeEditor();

            return APS_OK;
        });
    }

    static aps_result APS_CALL setEditorSize(void* self, uint32_t width, uint32_t height, uint8_t* out) noexcept {
        return get(self, out, [&](HostedPlugin& p) { *out = p.setEditorSize(width, height) ? 1 : 0; });
    }

    static aps_result APS_CALL setEditorScale(void* self, double scale) noexcept {
        return guarded(self, [&](HostedPlugin& p) {
            p.setEditorScale(scale);

            return APS_OK;
        });
    }

    // Asked before the editor opens: the plugin takes the scale then, so that its size is right for the window
    static aps_result APS_CALL getEditorScale(void* self, double scale, double* out) noexcept {
        return get(self, out, [&](HostedPlugin& p) {
            p.setEditorScale(scale);
            *out = scale;
        });
    }
};

aps_plugin_api HostedPlugin::table() {
    aps_plugin_api api{};
    api.struct_size = sizeof(aps_plugin_api);
    api.abi_version = APS_ABI_VERSION;
    api.self = this;
    api.destroy = &Thunks::destroy;
    api.get_info = &Thunks::getInfo;
    api.get_input_port = &Thunks::getInputPort;
    api.get_output_port = &Thunks::getOutputPort;
    api.get_param_count = &Thunks::getParamCount;
    api.get_param_info = &Thunks::getParamInfo;
    api.get_param_normalized = &Thunks::getParam;
    api.set_param_normalized = &Thunks::setParam;
    api.format_param = &Thunks::formatParam;
    api.setup_processing = &Thunks::setupProcessing;
    api.set_active = &Thunks::setActive;
    api.save_state = &Thunks::saveState;
    api.load_state = &Thunks::loadState;
    api.process = &Thunks::process;
    api.get_latency = &Thunks::getLatency;
    api.parse_param = &Thunks::parseParam;

    if (hasGui()) {
        // No editor_idle or editor_input: these editors have a window of their own in the given one, with its own input
        api.get_editor_info = &Thunks::getEditorInfo;
        api.open_editor = &Thunks::openEditor;
        api.close_editor = &Thunks::closeEditor;
        api.set_editor_size = &Thunks::setEditorSize;
        api.set_editor_scale = &Thunks::setEditorScale;
        api.get_editor_scale = &Thunks::getEditorScale;
    }

    return api;
}

HostedPlugin::HostedPlugin(PluginHost& owner, const aps_host_api& host)
    : owner_(owner), mainThread_(std::this_thread::get_id()) {
    std::memcpy(&host_, &host, std::min<size_t>(host.struct_size, sizeof(host_)));

    aps_host_info info{};

    if (host_.get_info && host_.get_info(host_.ctx, &info) == APS_OK) {
        hostName_ = aps::detail::readFixed(info.name, sizeof(info.name));
    }

    if (hostName_.empty()) hostName_ = "PluginHost";
}

// ---------------------------------------------------------------------------
// Activation.
// ---------------------------------------------------------------------------
aps_result HostedPlugin::setupProcessing(double sampleRate, uint32_t maxFrames, aps_sample_format format) {
    if (hostActive_ || sampleRate <= 0 || maxFrames == 0) return APS_INVALID_ARGUMENT;
    if (format != APS_SAMPLE_FORMAT_FLOAT32 && format != APS_SAMPLE_FORMAT_FLOAT64) return APS_INVALID_ARGUMENT;
    if (format == APS_SAMPLE_FORMAT_FLOAT64 && !supports64_) return APS_NOT_SUPPORTED;

    deactivate();

    sampleRate_ = sampleRate;
    maxFrames_ = maxFrames;
    format_ = format;
    inputBuffers_.prepare(inputs_, maxFrames);
    outputBuffers_.prepare(outputs_, maxFrames);

    return activate() ? APS_OK : APS_ERROR;
}

aps_result HostedPlugin::setActive(bool active) {
    if (active == hostActive_) return APS_OK;

    if (active) {
        if (maxFrames_ == 0) return APS_ERROR; // SetupProcessing comes first

        hostActive_ = activate();

        return hostActive_ ? APS_OK : APS_ERROR;
    }

    hostActive_ = false;
    flushParams(); // while it can still take them
    deactivate();

    return APS_OK;
}

bool HostedPlugin::activate() {
    if (active_) return true;

    latencyChanged_ = false;
    restartRequested_ = false;
    active_ = startPlugin();

    return active_;
}

void HostedPlugin::deactivate() {
    if (!active_) return;

    stopPlugin();
    active_ = false;
}

// ---------------------------------------------------------------------------
// State.
// ---------------------------------------------------------------------------
aps_result HostedPlugin::saveState(uint8_t* buffer, uint32_t capacity, uint32_t& count) {
    // Two calls, the first for the size. The state is saved once: a second one could have another size.
    if (!buffer || !hasSavedState_) {
        savedState_.clear();

        const aps_result result = writeState(savedState_);

        if (result != APS_OK) return result;
        if (savedState_.size() > UINT32_MAX) return APS_ERROR;

        hasSavedState_ = true;
    }

    count = static_cast<uint32_t>(savedState_.size());

    if (!buffer) return APS_OK;
    if (capacity < count) return APS_BUFFER_TOO_SMALL;

    std::copy(savedState_.begin(), savedState_.end(), buffer);
    savedState_ = {};
    hasSavedState_ = false;

    return APS_OK;
}

// ---------------------------------------------------------------------------
// Processing (audio thread).
// ---------------------------------------------------------------------------
void HostedPlugin::PortBuffers::prepare(const std::vector<Port>& ports, uint32_t maxFrames) {
    channels.assign(ports.size(), {});
    scratch.assign(ports.size(), {});

    for (size_t i = 0; i < ports.size(); ++i) {
        channels[i].resize(ports[i].channels);
        scratch[i].assign(ports[i].channels, std::vector<double>(maxFrames));
    }
}

bool HostedPlugin::isOutputOf(const void* input, const aps_process_data& data, uint32_t inputPort,
                            uint32_t channel) const {
    for (uint32_t p = 0; p < data.num_output_ports; ++p) {
        for (uint32_t c = 0; c < data.outputs[p].num_channels; ++c) {
            if (data.outputs[p].channels[c] != input) continue;

            const bool allowed =
                p < outputs_.size() && outputs_[p].inPlaceInput == static_cast<int32_t>(inputPort) && c == channel;

            if (!allowed) return true;
        }
    }

    return false;
}

// Points the plugin's buffers at the host's. Scratch buffers fill in for ports and channels the host doesn't give, and take a
// copy of an input that shares its buffer with an output: the ABI always allows that, the formats only for some.
void HostedPlugin::mapBuffers(const aps_process_data& data) {
    const size_t bytes = data.num_frames * sampleSize();

    const auto hostChannel = [](const aps_audio_port_buffers* ports, uint32_t numPorts, size_t port,
                                size_t channel) -> void* {
        return port < numPorts && channel < ports[port].num_channels ? ports[port].channels[channel] : nullptr;
    };

    for (uint32_t p = 0; p < inputs_.size(); ++p) {
        for (uint32_t c = 0; c < inputs_[p].channels; ++c) {
            void* channel = hostChannel(data.inputs, data.num_input_ports, p, c);
            void* scratch = inputBuffers_.scratch[p][c].data();

            if (!channel) {
                std::memset(scratch, 0, bytes);
                channel = scratch;
            } else if (isOutputOf(channel, data, p, c)) {
                std::memcpy(scratch, channel, bytes);
                channel = scratch;
            }

            inputBuffers_.channels[p][c] = channel;
        }
    }

    for (uint32_t p = 0; p < outputs_.size(); ++p) {
        for (uint32_t c = 0; c < outputs_[p].channels; ++c) {
            void* channel = hostChannel(data.outputs, data.num_output_ports, p, c);

            outputBuffers_.channels[p][c] = channel ? channel : outputBuffers_.scratch[p][c].data();
        }
    }
}

aps_result HostedPlugin::process(aps_process_data& data) {
    data.num_output_events = 0;

    if (!active_) return APS_ERROR;
    if (data.num_frames > maxFrames_ || data.sample_format != format_) return APS_INVALID_ARGUMENT;

    if (data.num_frames > 0) mapBuffers(data);

    const aps_result result = processBlock(data);

    // Silence for a failed block, and for outputs the plugin doesn't have
    for (uint32_t p = 0; p < data.num_output_ports; ++p) {
        for (uint32_t c = 0; c < data.outputs[p].num_channels; ++c) {
            const bool written = result == APS_OK && p < outputs_.size() && c < outputs_[p].channels;

            if (!written) std::memset(data.outputs[p].channels[c], 0, data.num_frames * sampleSize());
        }
    }

    return result;
}

bool HostedPlugin::pushOutput(aps_process_data& data, const aps_audio_event& event) {
    if (data.num_output_events >= data.output_event_capacity) return false;

    data.output_events[data.num_output_events++] = event;

    return true;
}

void HostedPlugin::pushEdit(const Edit& edit) {
    const uint32_t written = editsWritten_.load(std::memory_order_relaxed);

    if (written - editsRead_.load(std::memory_order_acquire) == edits_.size()) {
        ++eventsDropped_;

        return;
    }

    edits_[written % edits_.size()] = edit;
    editsWritten_.store(written + 1, std::memory_order_release);
}

// ---------------------------------------------------------------------------
// The editor. The formats' sizes are window pixels, and known only once the gui object is created: asking for the editor's
// size creates it, and it stays until the editor closes.
// ---------------------------------------------------------------------------
bool HostedPlugin::createGui() {
    if (guiCreated_) return true;

    if (!createGuiObject()) return false;

    guiCreated_ = true;
    setGuiScale(guiScale_);
    guiResizable_ = canResizeGui();

    // Again as large as it was
    if (guiWidth_ > 0 && guiResizable_) setEditorSize(guiWidth_, guiHeight_);

    readGuiSize();

    return true;
}

void HostedPlugin::destroyGui() {
    if (!guiCreated_) return;

    if (std::exchange(guiOpen_, false)) detachGui();

    destroyGuiObject();
    guiCreated_ = false;
}

void HostedPlugin::readGuiSize() {
    uint32_t width = 0, height = 0;

    if (!guiCreated_ || !getGuiSize(width, height)) return;

    guiWidth_ = aps::toLogicalUnits(width, guiScale_);
    guiHeight_ = aps::toLogicalUnits(height, guiScale_);
}

void HostedPlugin::getEditorInfo(aps_editor_info& info) {
    info = {};

    if (guiWidth_ == 0 && !createGui()) return; // no editor after all

    info.width = guiWidth_;
    info.height = guiHeight_;
    info.flags = APS_EDITOR_FLAGS_HAS_EDITOR | APS_EDITOR_FLAGS_EMBEDDED;
    info.window_types = 1u << APS_EDITOR_WINDOW_TYPE_WIN32;

    if (guiResizable_) info.flags |= APS_EDITOR_FLAGS_RESIZABLE;
}

aps_result HostedPlugin::openEditor(intptr_t window, aps_editor_window_type windowType, double scale) {
    if (windowType != APS_EDITOR_WINDOW_TYPE_WIN32) return APS_NOT_SUPPORTED;
    if (guiOpen_ || window == 0) return APS_INVALID_ARGUMENT;

    setEditorScale(scale);

    if (!createGui()) return APS_ERROR;

    if (!attachGui(window)) {
        destroyGui();

        return APS_ERROR;
    }

    guiOpen_ = true;
    readGuiSize();

    return APS_OK;
}

void HostedPlugin::closeEditor() {
    if (guiOpen_) destroyGui();
}

bool HostedPlugin::setEditorSize(uint32_t width, uint32_t height) {
    if (width == 0 || height == 0) return false;

    if (!guiCreated_) {
        guiWidth_ = width; // for when it's created
        guiHeight_ = height;

        return true;
    }

    if (guiResizable_) {
        setGuiSize(aps::toWindowPixels(width, guiScale_), aps::toWindowPixels(height, guiScale_));
        readGuiSize();
    }

    return guiWidth_ == width && guiHeight_ == height;
}

void HostedPlugin::setEditorScale(double scale) {
    if (scale <= 0 || scale == guiScale_) return;

    guiScale_ = scale;

    if (!guiCreated_) return;

    setGuiScale(scale);
    readGuiSize();
}

// The ABI can't ask its host for another editor size. Any thread.
bool HostedPlugin::requestResize(uint32_t width, uint32_t height) {
    if (isMainThread()) {
        const uint32_t units = aps::toLogicalUnits(width, guiScale_);
        const uint32_t unitsHigh = aps::toLogicalUnits(height, guiScale_);

        // Before the editor opens, the host still reads its size
        if (!guiOpen_) {
            guiWidth_ = units;
            guiHeight_ = unitsHigh;
        }

        if (units == guiWidth_ && unitsHigh == guiHeight_) return true;
    }

    logGap("the editor asked for the size " + std::to_string(width) + " x " + std::to_string(height));

    return false;
}

// ---------------------------------------------------------------------------
// Main-thread work.
// ---------------------------------------------------------------------------
void HostedPlugin::runMainThread() {
    doMainThreadWork();

    reportMessages();
    reportEdits();

    if (const uint32_t changes = paramChanges_.exchange(0); changes && host_.parameters_changed) {
        host_.parameters_changed(host_.ctx, static_cast<aps_param_changes>(changes));
    }

    if (stateChanged_.exchange(false) && host_.state_changed) host_.state_changed(host_.ctx);

    reportRestart();
}

// Last: the host may restart the plugin from inside the call
void HostedPlugin::reportRestart() {
    const bool restart = restartRequested_.exchange(false);
    const bool newLatency = latencyChanged_.exchange(false);

    if (!hostActive_ || (!restart && !newLatency)) return;

    // The host reads the latency again after a restart
    if (restart && host_.request_restart && host_.request_restart(host_.ctx) != APS_NOT_SUPPORTED) return;

    // Also for a host without restart requests: it restarts the plugin for this too
    if (host_.latency_changed) host_.latency_changed(host_.ctx);
}

void HostedPlugin::reportMessages() {
    std::array<LogMessage, 32> messages;
    uint32_t count = 0;

    if (!messagesLock_.test_and_set(std::memory_order_acquire)) {
        count = std::exchange(numMessages_, 0);
        std::copy_n(messages_.begin(), count, messages.begin());
        messagesLock_.clear(std::memory_order_release);
    }

    for (uint32_t i = 0; i < count; ++i) log(messages[i].level, messages[i].text);

    if (const uint32_t dropped = eventsDropped_.exchange(0)) {
        log(APS_LOG_LEVEL_WARNING, (std::to_string(dropped) + " events dropped").c_str());
    }
}

void HostedPlugin::reportEdits() {
    if (inGesture_.size() < paramCount()) inGesture_.resize(paramCount());

    uint32_t read = editsRead_.load(std::memory_order_relaxed);
    const uint32_t end = editsWritten_.load(std::memory_order_acquire);

    for (; read != end; ++read) {
        const Edit edit = edits_[read % edits_.size()];
        editsRead_.store(read + 1, std::memory_order_release);

        switch (edit.kind) {
        case Edit::Kind::Begin:
            inGesture_[edit.index] = true;
            host_.begin_edit(host_.ctx, edit.index);

            break;
        case Edit::Kind::Value:
            // The ABI's edits are always in a gesture
            if (!inGesture_[edit.index]) host_.begin_edit(host_.ctx, edit.index);

            host_.perform_edit(host_.ctx, edit.index, edit.normalized);

            if (!inGesture_[edit.index]) host_.end_edit(host_.ctx, edit.index);

            break;
        case Edit::Kind::End:
            inGesture_[edit.index] = false;
            host_.end_edit(host_.ctx, edit.index);

            break;
        }
    }
}

bool HostedPlugin::isMainThread() const { return std::this_thread::get_id() == mainThread_; }

// Plugins may log from any thread, the ABI's host only takes it on the main thread
void HostedPlugin::log(aps_log_level level, const char* message) {
    if (isMainThread()) {
        if (host_.log) host_.log(host_.ctx, level, message);

        return;
    }

    if (messagesLock_.test_and_set(std::memory_order_acquire)) return; // in use: drop it rather than wait

    if (numMessages_ < messages_.size()) {
        LogMessage& slot = messages_[numMessages_++];
        slot.level = level;
        copyText(message, slot.text);
    }

    messagesLock_.clear(std::memory_order_release);
}

void HostedPlugin::logGap(const std::string& message) { log(APS_LOG_LEVEL_INFO, ("Not in the ABI: " + message).c_str()); }

void HostedPlugin::logGapCount(uint32_t count, const char* what) {
    if (count > 0) logGap(std::to_string(count) + " " + what);
}

void HostedPlugin::logPortGaps() {
    const auto isExtra = [](const Port& port) { return !port.isMain; };

    logGapCount(static_cast<uint32_t>(std::count_if(inputs_.begin(), inputs_.end(), isExtra)),
                "inputs that aren't the main one");
    logGapCount(static_cast<uint32_t>(std::count_if(outputs_.begin(), outputs_.end(), isExtra)),
                "outputs that aren't the main one");
}

} // namespace pluginhost
