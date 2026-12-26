#include "ClapPlugin.h"

#include "ClapModule.h"

#include <algorithm>
#include <cmath>
#include <cstring>
#include <utility>

namespace pluginhost {
namespace {

// CLAP's audio thread is a role, not an OS thread: set around the calls that need it, also those made from the main
// thread while the host isn't processing.
thread_local bool inAudioRole = false;

struct AudioRole {
    AudioRole() { inAudioRole = true; }
    ~AudioRole() { inAudioRole = previous; }

    const bool previous = inAudioRole;
};

template <typename T>
const T* extension(const clap_plugin_t* plugin, const char* id) {
    return static_cast<const T*>(plugin->get_extension(plugin, id));
}

// The ABI's categories are VST3 style ("Fx", "Instrument|Synth")
std::string categoryFor(const char* const* features) {
    std::string main = "Fx";
    std::string others;

    for (; features && *features; ++features) {
        const std::string feature = *features;

        if (feature == CLAP_PLUGIN_FEATURE_INSTRUMENT) main = "Instrument";
        else if (feature != CLAP_PLUGIN_FEATURE_AUDIO_EFFECT) others += "|" + feature;
    }

    return main + others;
}

} // namespace

// ---------------------------------------------------------------------------
// The CLAP host's function tables.
// ---------------------------------------------------------------------------
struct ClapPlugin::HostThunks {
    static ClapPlugin& self(const clap_host_t* host) { return *static_cast<ClapPlugin*>(host->host_data); }

    static const void* CLAP_ABI getExtension(const clap_host_t*, const char* id) {
        static const clap_host_log_t log{[](const clap_host_t* host, clap_log_severity severity, const char* text) {
            const aps_log_level level = severity == CLAP_LOG_DEBUG     ? APS_LOG_LEVEL_DEBUG
                                        : severity == CLAP_LOG_INFO    ? APS_LOG_LEVEL_INFO
                                        : severity == CLAP_LOG_WARNING ? APS_LOG_LEVEL_WARNING
                                                                       : APS_LOG_LEVEL_ERROR;

            self(host).log(level, text ? text : "");
        }};

        static const clap_host_thread_check_t threadCheck{
            [](const clap_host_t* host) { return self(host).isMainThread() && !inAudioRole; },
            [](const clap_host_t*) { return inAudioRole; },
        };

        static const clap_host_params_t params{
            [](const clap_host_t* host, clap_param_rescan_flags flags) {
                self(host).paramsChanged(flags);
            },
            [](const clap_host_t*, clap_id, clap_param_clear_flags) {},
            [](const clap_host_t* host) { self(host).flushRequested_ = true; },
        };

        static const clap_host_state_t state{
            [](const clap_host_t* host) { self(host).logGap("state changed (mark_dirty)"); },
        };

        // CLAP allows a change only while the plugin is being activated, and the ABI's host reads the latency after that
        static const clap_host_latency_t latency{[](const clap_host_t*) {}};

        static const clap_host_audio_ports_t audioPorts{
            [](const clap_host_t*, uint32_t) { return false; },
            [](const clap_host_t* host, uint32_t) { self(host).logGap("audio ports changed"); },
        };

        static const clap_host_note_ports_t notePorts{
            [](const clap_host_t*) -> uint32_t { return CLAP_NOTE_DIALECT_CLAP | CLAP_NOTE_DIALECT_MIDI; },
            [](const clap_host_t*, uint32_t) {},
        };

        static const clap_host_gui_t gui{
            [](const clap_host_t*) {},
            [](const clap_host_t* host, uint32_t width, uint32_t height) { return self(host).requestResize(width, height); },
            [](const clap_host_t*) { return false; },
            [](const clap_host_t*) { return false; },
            [](const clap_host_t*, bool) {}, // for floating windows, which aren't used
        };

        if (!id) return nullptr;
        if (!std::strcmp(id, CLAP_EXT_GUI)) return &gui;
        if (!std::strcmp(id, CLAP_EXT_LOG)) return &log;
        if (!std::strcmp(id, CLAP_EXT_THREAD_CHECK)) return &threadCheck;
        if (!std::strcmp(id, CLAP_EXT_PARAMS)) return &params;
        if (!std::strcmp(id, CLAP_EXT_STATE)) return &state;
        if (!std::strcmp(id, CLAP_EXT_LATENCY)) return &latency;
        if (!std::strcmp(id, CLAP_EXT_AUDIO_PORTS)) return &audioPorts;
        if (!std::strcmp(id, CLAP_EXT_NOTE_PORTS)) return &notePorts;

        return nullptr;
    }

    static void CLAP_ABI requestRestart(const clap_host_t* host) { self(host).restartRequested_ = true; }
    static void CLAP_ABI requestProcess(const clap_host_t*) {} // an active plugin is always processed
    static void CLAP_ABI requestCallback(const clap_host_t* host) { self(host).callbackRequested_ = true; }
};

// ---------------------------------------------------------------------------
// Creation.
// ---------------------------------------------------------------------------
ClapPlugin::ClapPlugin(PluginHost& owner, std::shared_ptr<ClapModule> module, const aps_host_api& host)
    : HostedPlugin(owner, host), module_(std::move(module)) {
    clapHost_.clap_version = CLAP_VERSION;
    clapHost_.host_data = this;
    clapHost_.name = hostName_.c_str();
    clapHost_.vendor = "";
    clapHost_.url = "";
    clapHost_.version = "0.1";
    clapHost_.get_extension = &HostThunks::getExtension;
    clapHost_.request_restart = &HostThunks::requestRestart;
    clapHost_.request_process = &HostThunks::requestProcess;
    clapHost_.request_callback = &HostThunks::requestCallback;

    eventsIn_.ctx = this;
    eventsIn_.size = [](const clap_input_events_t* list) { return static_cast<ClapPlugin*>(list->ctx)->numEvents_; };
    eventsIn_.get = [](const clap_input_events_t* list, uint32_t index) -> const clap_event_header_t* {
        const auto& plugin = *static_cast<ClapPlugin*>(list->ctx);

        return index < plugin.numEvents_ ? &plugin.events_[index].header : nullptr;
    };

    eventsOut_.ctx = this;
    eventsOut_.try_push = [](const clap_output_events_t* list, const clap_event_header_t* event) {
        return event && static_cast<ClapPlugin*>(list->ctx)->handleOutput(*event);
    };
}

ClapPlugin::~ClapPlugin() {
    if (!plugin_) return;

    destroyGui();
    deactivate();
    plugin_->destroy(plugin_);
}

bool ClapPlugin::initialize(const std::string& id, std::string& error) {
    const auto* factory = module_->factory();

    plugin_ = factory->create_plugin(factory, &clapHost_, id.c_str());

    if (!plugin_) {
        error = "no plugin with the id " + id;

        return false;
    }

    if (!plugin_->init(plugin_)) {
        error = "the plugin's init failed"; // the destructor calls destroy, as CLAP asks for

        return false;
    }

    paramsExt_ = extension<clap_plugin_params_t>(plugin_, CLAP_EXT_PARAMS);
    stateExt_ = extension<clap_plugin_state_t>(plugin_, CLAP_EXT_STATE);
    latencyExt_ = extension<clap_plugin_latency_t>(plugin_, CLAP_EXT_LATENCY);

#ifdef _WIN32 // On X11 the host has to provide timers and file descriptors as well
    guiExt_ = extension<clap_plugin_gui_t>(plugin_, CLAP_EXT_GUI);

    if (guiExt_ && !guiExt_->is_api_supported(plugin_, CLAP_WINDOW_API_WIN32, false)) guiExt_ = nullptr;
#endif

    readParams();
    readPorts();
    reportGaps();

    // Every parameter's pending value, and what a host may send in a block
    events_.resize(params_.size() + 4096);

    return true;
}

void ClapPlugin::readParams() {
    const uint32_t count = paramsExt_ ? paramsExt_->count(plugin_) : 0;

    for (uint32_t i = 0; i < count; ++i) {
        clap_param_info_t info{};

        if (!paramsExt_->get_info(plugin_, i, &info)) continue;

        Param param;
        param.id = info.id;
        param.cookie = info.cookie;
        param.flags = info.flags;
        param.name = info.name;
        param.min = info.min_value;
        param.max = info.max_value;
        param.defaultValue = info.default_value;

        if (info.flags & CLAP_PARAM_IS_STEPPED) {
            param.steps = static_cast<uint32_t>(std::clamp(std::round(info.max_value - info.min_value), 0.0, 1e9));
        }

        paramIndices_[param.id] = static_cast<uint32_t>(params_.size());
        params_.push_back(std::move(param));
    }

    pending_ = std::make_unique<PendingValue[]>(params_.size());
}

void ClapPlugin::readPorts() {
    if (const auto* ports = extension<clap_plugin_audio_ports_t>(plugin_, CLAP_EXT_AUDIO_PORTS)) {
        std::vector<clap_id> inputIds;
        supports64_ = true;

        for (const bool isInput : {true, false}) {
            const uint32_t count = ports->count(plugin_, isInput);

            for (uint32_t i = 0; i < count; ++i) {
                clap_audio_port_info_t info{};
                Port port;

                // A port that can't be read still has its place in the process call
                if (ports->get(plugin_, i, isInput, &info)) {
                    port.name = info.name;
                    port.channels = info.channel_count;
                    port.isMain = info.flags & CLAP_AUDIO_PORT_IS_MAIN;
                }

                if (!(info.flags & CLAP_AUDIO_PORT_SUPPORTS_64BITS)) supports64_ = false;

                if (isInput) {
                    inputIds.push_back(info.id);
                    inputs_.push_back(std::move(port));

                    continue;
                }

                const auto pair = std::find(inputIds.begin(), inputIds.end(), info.in_place_pair);

                if (info.in_place_pair != CLAP_INVALID_ID && pair != inputIds.end()) {
                    port.inPlaceInput = static_cast<int32_t>(pair - inputIds.begin());
                }

                outputs_.push_back(std::move(port));
            }
        }
    }

    const auto* notePorts = extension<clap_plugin_note_ports_t>(plugin_, CLAP_EXT_NOTE_PORTS);
    clap_note_port_info_t info{};

    if (notePorts && notePorts->count(plugin_, true) > 0 && notePorts->get(plugin_, 0, true, &info)) {
        noteDialects_ = info.supported_dialects;
    }
}

// What the plugin has that the ABI can't describe
void ClapPlugin::reportGaps() {
    uint32_t hidden = 0, readOnly = 0, notAutomatable = 0, longNames = 0;

    for (const Param& param : params_) {
        if (param.flags & CLAP_PARAM_IS_HIDDEN) ++hidden;
        if (param.flags & CLAP_PARAM_IS_READONLY) ++readOnly;
        if (!(param.flags & CLAP_PARAM_IS_AUTOMATABLE)) ++notAutomatable;
        if (param.name.size() >= sizeof(aps_param_info::name)) ++longNames;
    }

    uint32_t modules = 0;

    for (uint32_t i = 0; paramsExt_ && i < paramsExt_->count(plugin_); ++i) {
        clap_param_info_t info{};

        if (paramsExt_->get_info(plugin_, i, &info) && info.module[0]) ++modules;
    }

    logGapCount(hidden, "hidden parameters");
    logGapCount(readOnly, "read-only parameters");
    logGapCount(notAutomatable, "parameters that aren't automatable");
    logGapCount(modules, "parameters in groups (CLAP module)");
    logGapCount(longNames, "parameter names cut short");

    logPortGaps();
}

// ---------------------------------------------------------------------------
// Description and parameters.
// ---------------------------------------------------------------------------
double ClapPlugin::Param::toPlain(double normalized) const {
    normalized = std::clamp(normalized, 0.0, 1.0);

    if (steps > 0) return min + std::min<double>(steps, std::floor(normalized * (steps + 1.0)));

    return min + normalized * (max - min);
}

double ClapPlugin::Param::toNormalized(double plain) const {
    const double range = steps > 0 ? steps : max - min;

    return range > 0 ? std::clamp((plain - min) / range, 0.0, 1.0) : 0.0;
}

void ClapPlugin::getInfo(aps_plugin_info& info) const {
    const auto& descriptor = *plugin_->desc;

    copyText(descriptor.vendor, info.company);
    copyText(descriptor.url, info.website);
    copyText(descriptor.support_url, info.contact);
    copyText(descriptor.name, info.name);
    copyText(categoryFor(descriptor.features).c_str(), info.category);
    copyText(descriptor.version, info.version);
    copyText(descriptor.id, info.clap_id);
}

void ClapPlugin::getParamInfo(uint32_t index, aps_param_info& info) const {
    const Param& param = params_[index];

    copyText(std::to_string(param.id).c_str(), info.key);
    copyText(param.name.c_str(), info.name);
    info.default_normalized = param.toNormalized(param.defaultValue);
    info.step_count = param.steps;

    if (param.flags & CLAP_PARAM_IS_ENUM) info.flags |= APS_PARAM_FLAGS_IS_LIST;
    if (param.flags & CLAP_PARAM_IS_BYPASS) info.flags |= APS_PARAM_FLAGS_IS_BYPASS;
}

double ClapPlugin::getParam(uint32_t index) const {
    if (pending_[index].isSet) return pending_[index].normalized;

    const Param& param = params_[index];
    double plain = param.defaultValue;
    paramsExt_->get_value(plugin_, param.id, &plain);

    return param.toNormalized(plain);
}

void ClapPlugin::setParam(uint32_t index, double normalized) {
    pending_[index].normalized = normalized;
    pending_[index].isSet = true;
    anyPending_ = true;

    if (!hostActive_) flushParams(); // else the next block takes it
}

aps_result ClapPlugin::formatParam(uint32_t index, double normalized, aps_param_text& text) const {
    const Param& param = params_[index];

    text = {};

    const bool formatted =
        paramsExt_->value_to_text(plugin_, param.id, param.toPlain(normalized), text.text, sizeof(text.text));

    return formatted ? APS_OK : APS_ERROR;
}

bool ClapPlugin::parseParam(uint32_t index, const char* text, double& normalized) const {
    const Param& param = params_[index];
    double plain = 0;

    if (!paramsExt_->text_to_value(plugin_, param.id, text, &plain)) return false;

    normalized = param.toNormalized(plain);

    return true;
}

// Gives the plugin its pending values without audio. Main thread, only while the host isn't processing.
void ClapPlugin::flushParams() {
    if (!paramsExt_ || (!anyPending_ && !flushRequested_)) return;

    flushRequested_ = false;

    numEvents_ = 0;
    addPendingValues();

    if (active_) {
        AudioRole role; // CLAP: an audio-thread call while the plugin is active

        paramsExt_->flush(plugin_, &eventsIn_, &eventsOut_);
    } else {
        paramsExt_->flush(plugin_, &eventsIn_, &eventsOut_);
    }

    numEvents_ = 0;
}

// ---------------------------------------------------------------------------
// Activation.
// ---------------------------------------------------------------------------
bool ClapPlugin::startPlugin() {
    clapInputs_ = clapBuffers(inputBuffers_);
    clapOutputs_ = clapBuffers(outputBuffers_);
    steadyTime_ = 0;

    return plugin_->activate(plugin_, sampleRate_, 1, maxFrames_);
}

void ClapPlugin::stopPlugin() {
    if (clapProcessing_) {
        AudioRole role; // the ABI has no call on the audio thread for this; the host has stopped processing by now

        plugin_->stop_processing(plugin_);
        clapProcessing_ = false;
    }

    plugin_->deactivate(plugin_);
}

std::vector<clap_audio_buffer_t> ClapPlugin::clapBuffers(PortBuffers& ports) const {
    std::vector<clap_audio_buffer_t> buffers;

    for (auto& channels : ports.channels) {
        clap_audio_buffer_t buffer{};
        buffer.channel_count = static_cast<uint32_t>(channels.size());

        if (format_ == APS_SAMPLE_FORMAT_FLOAT64) buffer.data64 = reinterpret_cast<double**>(channels.data());
        else buffer.data32 = reinterpret_cast<float**>(channels.data());

        buffers.push_back(buffer);
    }

    return buffers;
}

uint32_t ClapPlugin::latency() const { return latencyExt_ ? latencyExt_->get(plugin_) : 0; }

// ---------------------------------------------------------------------------
// State.
// ---------------------------------------------------------------------------
aps_result ClapPlugin::writeState(std::vector<uint8_t>& state) {
    if (!stateExt_) return APS_NOT_SUPPORTED;

    const clap_ostream_t stream{&state, [](const clap_ostream_t* s, const void* data, uint64_t size) {
        auto& out = *static_cast<std::vector<uint8_t>*>(s->ctx);

        try {
            const auto* bytes = static_cast<const uint8_t*>(data);
            out.insert(out.end(), bytes, bytes + size);
        } catch (...) {
            return int64_t(-1);
        }

        return static_cast<int64_t>(size);
    }};

    return stateExt_->save(plugin_, &stream) ? APS_OK : APS_ERROR;
}

aps_result ClapPlugin::readState(const uint8_t* data, uint32_t count) {
    if (!stateExt_) return APS_NOT_SUPPORTED;

    // Values set before must not land on top of the state
    for (size_t i = 0; i < params_.size(); ++i) pending_[i].isSet = false;

    struct Reader {
        const uint8_t* data;
        uint64_t left;
    } reader{data, count};

    const clap_istream_t stream{&reader, [](const clap_istream_t* s, void* out, uint64_t size) {
        auto& from = *static_cast<Reader*>(s->ctx);
        const uint64_t n = std::min(size, from.left);

        if (n > 0) std::memcpy(out, from.data, static_cast<size_t>(n));

        from.data += n;
        from.left -= n;

        return static_cast<int64_t>(n);
    }};

    return stateExt_->load(plugin_, &stream) ? APS_OK : APS_ERROR;
}

// ---------------------------------------------------------------------------
// Processing (audio thread, except where flushParams uses it).
// ---------------------------------------------------------------------------
ClapPlugin::Event* ClapPlugin::newEvent(uint32_t size, uint16_t type, uint32_t time) {
    if (numEvents_ == events_.size()) {
        ++eventsDropped_;

        return nullptr;
    }

    Event& event = events_[numEvents_++];
    event.header = {size, time, CLAP_CORE_EVENT_SPACE_ID, type, 0};

    return &event;
}

void ClapPlugin::addParamEvent(uint32_t index, double normalized, uint32_t time) {
    Event* event = newEvent(sizeof(clap_event_param_value_t), CLAP_EVENT_PARAM_VALUE, time);

    if (!event) return;

    event->param.param_id = params_[index].id;
    event->param.cookie = params_[index].cookie;
    event->param.note_id = -1;
    event->param.port_index = -1;
    event->param.channel = -1;
    event->param.key = -1;
    event->param.value = params_[index].toPlain(normalized);
}

void ClapPlugin::addPendingValues() {
    if (!anyPending_.exchange(false)) return;

    for (uint32_t i = 0; i < params_.size(); ++i) {
        if (pending_[i].isSet.exchange(false)) addParamEvent(i, pending_[i].normalized, 0);
    }
}

void ClapPlugin::addEvent(const aps_audio_event& in) {
    if (in.type == APS_AUDIO_EVENT_TYPE_PARAM_CHANGE) {
        if (in.index < params_.size()) addParamEvent(in.index, in.value, in.sample_offset);

        return;
    }

    const bool useNotes = noteDialects_ & CLAP_NOTE_DIALECT_CLAP;
    const bool useMidi = noteDialects_ & CLAP_NOTE_DIALECT_MIDI;
    const int16_t channel = static_cast<int16_t>(in.channel & 15);
    const int16_t number = static_cast<int16_t>(in.index & 127);

    const auto addMidi = [&](uint8_t status, double value) {
        if (!useMidi) return;

        if (Event* event = newEvent(sizeof(clap_event_midi_t), CLAP_EVENT_MIDI, in.sample_offset)) {
            event->midi.port_index = 0;
            event->midi.data[0] = static_cast<uint8_t>(status | channel);
            event->midi.data[1] = static_cast<uint8_t>(number);
            event->midi.data[2] = static_cast<uint8_t>(std::clamp(std::lround(value), 0l, 127l));
        }
    };

    const auto addNote = [&](uint16_t type) {
        if (Event* event = newEvent(sizeof(clap_event_note_t), type, in.sample_offset)) {
            event->note.note_id = -1;
            event->note.port_index = 0;
            event->note.channel = channel;
            event->note.key = number;
            event->note.velocity = in.value;
        }
    };

    switch (in.type) {
    case APS_AUDIO_EVENT_TYPE_NOTE_ON:
        if (useNotes) addNote(CLAP_EVENT_NOTE_ON);
        else addMidi(0x90, std::max(1.0, in.value * 127)); // velocity 0 would be a note off

        break;
    case APS_AUDIO_EVENT_TYPE_NOTE_OFF:
        if (useNotes) addNote(CLAP_EVENT_NOTE_OFF);
        else addMidi(0x80, in.value * 127);

        break;
    case APS_AUDIO_EVENT_TYPE_POLY_PRESSURE:
        if (!useNotes) {
            addMidi(0xA0, in.value * 127);
        } else if (Event* event = newEvent(sizeof(clap_event_note_expression_t), CLAP_EVENT_NOTE_EXPRESSION,
                                           in.sample_offset)) {
            event->expression.expression_id = CLAP_NOTE_EXPRESSION_PRESSURE;
            event->expression.note_id = -1;
            event->expression.port_index = 0;
            event->expression.channel = channel;
            event->expression.key = number;
            event->expression.value = in.value;
        }

        break;
    case APS_AUDIO_EVENT_TYPE_CONTROL_CHANGE:
        addMidi(0xB0, in.value);

        break;
    default:
        break;
    }
}

aps_result ClapPlugin::processBlock(aps_process_data& data) {
    AudioRole role;

    if (!clapProcessing_) {
        if (!plugin_->start_processing(plugin_)) return APS_ERROR;

        clapProcessing_ = true;
    }

    current_ = &data;
    numEvents_ = 0;
    addPendingValues();

    for (uint32_t i = 0; i < data.num_events; ++i) addEvent(data.events[i]);

    if (data.num_frames == 0) {
        // Events only. CLAP's flush is for parameters: a plugin may ignore notes in it.
        if (paramsExt_) paramsExt_->flush(plugin_, &eventsIn_, &eventsOut_);

        current_ = nullptr;

        return APS_OK;
    }

    for (auto* buffers : {&clapInputs_, &clapOutputs_}) {
        for (clap_audio_buffer_t& buffer : *buffers) buffer.constant_mask = 0;
    }

    clap_event_transport_t transport{};
    transport.header = {sizeof(transport), 0, CLAP_CORE_EVENT_SPACE_ID, CLAP_EVENT_TRANSPORT, 0};
    transport.flags = CLAP_TRANSPORT_HAS_SECONDS_TIMELINE;
    transport.song_pos_seconds = std::llround(static_cast<double>(data.project_sample) / sampleRate_ * CLAP_SECTIME_FACTOR);

    if (data.transport_flags & APS_TRANSPORT_FLAGS_PLAYING) transport.flags |= CLAP_TRANSPORT_IS_PLAYING;

    if (data.tempo > 0) {
        transport.flags |= CLAP_TRANSPORT_HAS_TEMPO;
        transport.tempo = data.tempo;
    }

    clap_process_t process{};
    process.steady_time = steadyTime_;
    process.frames_count = data.num_frames;
    process.transport = &transport;
    process.audio_inputs = clapInputs_.data();
    process.audio_outputs = clapOutputs_.data();
    process.audio_inputs_count = static_cast<uint32_t>(clapInputs_.size());
    process.audio_outputs_count = static_cast<uint32_t>(clapOutputs_.size());
    process.in_events = &eventsIn_;
    process.out_events = &eventsOut_;

    const clap_process_status status = plugin_->process(plugin_, &process);

    steadyTime_ += data.num_frames;
    current_ = nullptr;

    return status == CLAP_PROCESS_ERROR ? APS_ERROR : APS_OK;
}

// An event from the plugin. Parameter changes go to the main thread, which reports them to the host as edits; notes and
// controllers go in the block's output events. Returns whether it was taken.
bool ClapPlugin::handleOutput(const clap_event_header_t& header) {
    if (header.space_id != CLAP_CORE_EVENT_SPACE_ID) return false;

    const auto pushFor = [&](clap_id id, Edit::Kind kind, double plain) {
        const auto found = paramIndices_.find(id);

        if (found == paramIndices_.end()) return false;

        pushEdit({kind, found->second, params_[found->second].toNormalized(plain)});

        return true;
    };

    const auto pushOutput = [&](aps_audio_event_type type, uint32_t index, int32_t channel, double value) {
        return current_ && HostedPlugin::pushOutput(*current_, {type, header.time, index, channel, value});
    };

    switch (header.type) {
    case CLAP_EVENT_PARAM_GESTURE_BEGIN:
        return pushFor(reinterpret_cast<const clap_event_param_gesture_t&>(header).param_id, Edit::Kind::Begin, 0);
    case CLAP_EVENT_PARAM_GESTURE_END:
        return pushFor(reinterpret_cast<const clap_event_param_gesture_t&>(header).param_id, Edit::Kind::End, 0);
    case CLAP_EVENT_PARAM_VALUE: {
        const auto& event = reinterpret_cast<const clap_event_param_value_t&>(header);

        return pushFor(event.param_id, Edit::Kind::Value, event.value);
    }
    case CLAP_EVENT_NOTE_ON:
    case CLAP_EVENT_NOTE_OFF: {
        const auto& event = reinterpret_cast<const clap_event_note_t&>(header);

        if (event.key < 0) return false; // a wildcard, which the ABI doesn't have

        return pushOutput(header.type == CLAP_EVENT_NOTE_ON ? APS_AUDIO_EVENT_TYPE_NOTE_ON : APS_AUDIO_EVENT_TYPE_NOTE_OFF,
                          static_cast<uint32_t>(event.key), std::max<int32_t>(event.channel, 0), event.velocity);
    }
    case CLAP_EVENT_MIDI: {
        const auto& data = reinterpret_cast<const clap_event_midi_t&>(header).data;
        const int32_t channel = data[0] & 15;

        switch (data[0] & 0xF0) {
        case 0x90:
            return pushOutput(data[2] > 0 ? APS_AUDIO_EVENT_TYPE_NOTE_ON : APS_AUDIO_EVENT_TYPE_NOTE_OFF, data[1], channel,
                              data[2] / 127.0);
        case 0x80:
            return pushOutput(APS_AUDIO_EVENT_TYPE_NOTE_OFF, data[1], channel, data[2] / 127.0);
        case 0xA0:
            return pushOutput(APS_AUDIO_EVENT_TYPE_POLY_PRESSURE, data[1], channel, data[2] / 127.0);
        case 0xB0:
            return pushOutput(APS_AUDIO_EVENT_TYPE_CONTROL_CHANGE, data[1], channel, data[2]);
        default:
            return false; // pitch bend, channel pressure and program change aren't in the ABI
        }
    }
    default:
        return false;
    }
}

// ---------------------------------------------------------------------------
// The editor.
// ---------------------------------------------------------------------------
bool ClapPlugin::createGuiObject() { return guiExt_->create(plugin_, CLAP_WINDOW_API_WIN32, false); }

void ClapPlugin::destroyGuiObject() { guiExt_->destroy(plugin_); }

bool ClapPlugin::attachGui(intptr_t window) {
    clap_window_t parent{};
    parent.api = CLAP_WINDOW_API_WIN32;
    parent.win32 = reinterpret_cast<clap_hwnd>(window);

    if (!guiExt_->set_parent(plugin_, &parent)) return false;

    if (!guiExt_->show(plugin_)) log(APS_LOG_LEVEL_WARNING, "The editor's show failed");

    return true;
}

void ClapPlugin::detachGui() { guiExt_->hide(plugin_); }

void ClapPlugin::setGuiScale(double scale) { guiExt_->set_scale(plugin_, scale); } // false: it finds the scale itself

bool ClapPlugin::canResizeGui() const { return guiExt_->can_resize(plugin_); }

bool ClapPlugin::getGuiSize(uint32_t& width, uint32_t& height) const { return guiExt_->get_size(plugin_, &width, &height); }

void ClapPlugin::setGuiSize(uint32_t width, uint32_t height) {
    guiExt_->adjust_size(plugin_, &width, &height);
    guiExt_->set_size(plugin_, width, height);
}

// ---------------------------------------------------------------------------
// Main-thread work.
// ---------------------------------------------------------------------------
// From the plugin's rescan(): the host hears of it with the main-thread work
void ClapPlugin::paramsChanged(clap_param_rescan_flags flags) {
    if (flags & CLAP_PARAM_RESCAN_VALUES) paramChanges_ |= APS_PARAM_CHANGES_VALUES;
    if (flags & (CLAP_PARAM_RESCAN_TEXT | CLAP_PARAM_RESCAN_INFO)) paramChanges_ |= APS_PARAM_CHANGES_TEXT;

    if (flags & CLAP_PARAM_RESCAN_INFO) {
        for (uint32_t i = 0; i < paramsExt_->count(plugin_); ++i) {
            clap_param_info_t info{};

            if (!paramsExt_->get_info(plugin_, i, &info)) continue;

            const auto found = paramIndices_.find(info.id);

            // Only what may change without a restart, and the ABI has
            if (found != paramIndices_.end()) params_[found->second].name = info.name;
        }
    }

    if (flags & CLAP_PARAM_RESCAN_ALL) logGap("parameters added, removed or changed in range");
}

void ClapPlugin::doMainThreadWork() {
    if (callbackRequested_.exchange(false)) plugin_->on_main_thread(plugin_);

    if (flushRequested_ && !hostActive_) flushParams();
}

} // namespace pluginhost
