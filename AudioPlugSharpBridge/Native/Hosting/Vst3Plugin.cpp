#include "Vst3Plugin.h"

#include "pluginterfaces/gui/iplugviewcontentscalesupport.h"
#include "pluginterfaces/vst/ivstunits.h"

#include <algorithm>
#include <cmath>
#include <cstring>
#include <string_view>
#include <utility>

using namespace Steinberg;
using namespace Steinberg::Vst;

namespace pluginhost {
namespace {

constexpr size_t kMaxEvents = 4096;

// ---------------------------------------------------------------------------
// The state: both parts', in the format of a .vstpreset file. All numbers little-endian, as the plugin platforms are.
//   "VST3", int32 version, 32 characters class id, int64 offset of the list
//   the chunks
//   "List", int32 count, and for each chunk: 4 characters id, int64 offset, int64 size
// ---------------------------------------------------------------------------
constexpr size_t kPresetHeader = 4 + 4 + 32 + 8;
constexpr size_t kPresetEntry = 4 + 8 + 8;

template <typename T>
void append(std::vector<uint8_t>& out, const T& value) {
    const auto* bytes = reinterpret_cast<const uint8_t*>(&value);

    out.insert(out.end(), bytes, bytes + sizeof(T));
}

void append(std::vector<uint8_t>& out, std::string_view text) { out.insert(out.end(), text.begin(), text.end()); }

template <typename T>
T readAt(const uint8_t* data, size_t offset) {
    T value;
    std::memcpy(&value, data + offset, sizeof(T));

    return value;
}

std::vector<uint8_t> makePreset(const FUID& id, const std::vector<uint8_t>& component, const std::vector<uint8_t>& controller) {
    char8 idText[33] = {};
    id.toString(idText);

    std::vector<uint8_t> out;
    append(out, std::string_view("VST3"));
    append(out, int32_t(1));
    append(out, std::string_view(idText, 32));
    append(out, static_cast<int64_t>(kPresetHeader + component.size() + controller.size()));
    out.insert(out.end(), component.begin(), component.end());
    out.insert(out.end(), controller.begin(), controller.end());

    append(out, std::string_view("List"));
    append(out, int32_t(2));
    append(out, std::string_view("Comp"));
    append(out, static_cast<int64_t>(kPresetHeader));
    append(out, static_cast<int64_t>(component.size()));
    append(out, std::string_view("Cont"));
    append(out, static_cast<int64_t>(kPresetHeader + component.size()));
    append(out, static_cast<int64_t>(controller.size()));

    return out;
}

// A chunk of a preset, or null if there is none
IPtr<Vst3Stream> presetChunk(const uint8_t* data, size_t size, std::string_view id) {
    if (size < kPresetHeader || std::memcmp(data, "VST3", 4) != 0) return nullptr;

    const auto list = readAt<uint64_t>(data, kPresetHeader - 8);

    if (list > size || size - list < 8 || std::memcmp(data + list, "List", 4) != 0) return nullptr;

    const auto count = readAt<uint32_t>(data, list + 4);

    for (size_t i = 0, entry = list + 8; i < count && size - entry >= kPresetEntry; ++i, entry += kPresetEntry) {
        if (std::memcmp(data + entry, id.data(), 4) != 0) continue;

        const auto offset = readAt<uint64_t>(data, entry + 4);
        const auto length = readAt<uint64_t>(data, entry + 12);

        if (offset > size || length > size - offset) return nullptr;

        return owned(new Vst3Stream(data + offset, static_cast<size_t>(length)));
    }

    return nullptr;
}

} // namespace

void Vst3Plugin::PendingValues::set(uint32_t param, double normalized) {
    values[param].normalized = normalized;
    values[param].isSet = true;
    any = true;
}

// ---------------------------------------------------------------------------
// Creation.
// ---------------------------------------------------------------------------
Vst3Plugin::Vst3Plugin(PluginHost& owner, std::shared_ptr<Vst3Module> module, const Vst3Class& info, const aps_host_api& host)
    : HostedPlugin(owner, host), module_(std::move(module)), info_(info), context_(owned(new Vst3HostContext(hostName_))) {
    for (auto& param : controllerMap_) param = -1;
}

Vst3Plugin::~Vst3Plugin() {
    if (!component_) return;

    destroyGui();
    deactivate();

    if (controller_) controller_->setComponentHandler(nullptr);

    if (componentPoint_ && controllerPoint_) {
        componentPoint_->disconnect(controllerPoint_);
        controllerPoint_->disconnect(componentPoint_);
    }

    componentPoint_ = nullptr;
    controllerPoint_ = nullptr;

    if (controller_ && controllerIsSeparate_) controller_->terminate();

    component_->terminate();
}

bool Vst3Plugin::initialize(std::string& error) {
    IComponent* component = nullptr;

    if (module_->factory()->createInstance(info_.id, IComponent::iid, reinterpret_cast<void**>(&component)) != kResultOk ||
        !component) {
        error = "the plugin could not be created";

        return false;
    }

    // component_ is only set once it's initialized: the destructor terminates it
    const auto created = owned(component);

    if (created->initialize(context_->unknown()) != kResultOk) {
        error = "the plugin's initialize failed";

        return false;
    }

    component_ = created;
    processor_ = FUnknownPtr<IAudioProcessor>(component);

    if (!processor_) {
        error = "the plugin has no audio processor";

        return false;
    }

    if (!createController(error)) return false;

    readBuses();
    readParams();
    readControllerMap();
    reportGaps();

    std::vector<ParamID> ids;
    for (const Param& param : params_) ids.push_back(param.id);

    changesIn_.prepare(ids, kMaxEvents);
    changesOut_.prepare(ids, kMaxEvents);
    eventsIn_.prepare(kMaxEvents);
    eventsOut_.prepare(kMaxEvents);

    return true;
}

// The component itself, or an object of the class it names
bool Vst3Plugin::createController(std::string& error) {
    controller_ = FUnknownPtr<IEditController>(component_.get());

    if (!controller_) {
        TUID id{};
        IEditController* controller = nullptr;

        if (component_->getControllerClassId(id) != kResultOk ||
            module_->factory()->createInstance(id, IEditController::iid, reinterpret_cast<void**>(&controller)) != kResultOk ||
            !controller) {
            error = "the plugin has no controller";

            return false;
        }

        const auto created = owned(controller);

        if (created->initialize(context_->unknown()) != kResultOk) {
            error = "the controller's initialize failed";

            return false;
        }

        controller_ = created;
        controllerIsSeparate_ = true;
    }

    controller_->setComponentHandler(&handler_);

    if (controllerIsSeparate_) connectParts();

    // The controller starts with the component's values
    const auto state = owned(new Vst3Stream());

    if (component_->getState(state) == kResultOk) {
        state->seek(0, IBStream::kIBSeekSet, nullptr);
        controller_->setComponentState(state);
    }

    return true;
}

void Vst3Plugin::connectParts() {
    componentPoint_ = FUnknownPtr<IConnectionPoint>(component_.get());
    controllerPoint_ = FUnknownPtr<IConnectionPoint>(controller_.get());

    if (!componentPoint_ || !controllerPoint_) return;

    componentPoint_->connect(controllerPoint_);
    controllerPoint_->connect(componentPoint_);
}

// Every bus is used, as the ABI's ports are: its host gives buffers for all of them
void Vst3Plugin::readBuses() {
    std::vector<SpeakerArrangement> arrangements[2];

    for (const BusDirection direction : {kInput, kOutput}) {
        const int32 count = component_->getBusCount(kAudio, direction);

        for (int32 i = 0; i < count; ++i) {
            SpeakerArrangement arrangement = 0;
            processor_->getBusArrangement(direction, i, arrangement);
            arrangements[direction].push_back(arrangement);
        }
    }

    // The ones it has: some plugins count on a host to set them
    processor_->setBusArrangements(arrangements[kInput].data(), static_cast<int32>(arrangements[kInput].size()),
                                   arrangements[kOutput].data(), static_cast<int32>(arrangements[kOutput].size()));

    for (const BusDirection direction : {kInput, kOutput}) {
        const int32 count = static_cast<int32>(arrangements[direction].size());

        for (int32 i = 0; i < count; ++i) component_->activateBus(kAudio, direction, i, true);

        for (int32 i = 0; i < count; ++i) {
            BusInfo info{};
            Port port;

            // A bus that can't be read still has its place in the process call
            if (component_->getBusInfo(kAudio, direction, i, info) == kResultOk) {
                port.name = utf8From(info.name);
                port.channels = static_cast<uint32_t>(std::max(info.channelCount, 0));
                port.isMain = info.busType == kMain;
            }

            // VST3 allows a bus' output in the buffers of the input with the same index
            if (direction == kOutput && static_cast<size_t>(i) < inputs_.size()) port.inPlaceInput = i;

            (direction == kInput ? inputs_ : outputs_).push_back(std::move(port));
        }

        for (int32 i = 0; i < component_->getBusCount(kEvent, direction); ++i) {
            component_->activateBus(kEvent, direction, i, true);
        }
    }

    hasEventInput_ = component_->getBusCount(kEvent, kInput) > 0;
    supports64_ = processor_->canProcessSampleSize(kSample64) == kResultTrue;
}

void Vst3Plugin::readParams() {
    const int32 count = controller_->getParameterCount();

    for (int32 i = 0; i < count; ++i) {
        ParameterInfo info{};

        if (controller_->getParameterInfo(i, info) != kResultOk || paramIndices_.count(info.id)) continue;

        Param param;
        param.id = info.id;
        param.name = utf8From(info.title);
        param.units = utf8From(info.units);
        param.steps = static_cast<uint32_t>(std::max(info.stepCount, 0));
        param.flags = info.flags;
        param.defaultValue = std::clamp(info.defaultNormalizedValue, 0.0, 1.0);
        param.inGroup = info.unitId != kRootUnitId;

        paramIndices_[param.id] = static_cast<uint32_t>(params_.size());
        params_.push_back(std::move(param));
    }

    toComponent_.values = std::make_unique<PendingValue[]>(params_.size());
    toController_.values = std::make_unique<PendingValue[]>(params_.size());
    toHost_.values = std::make_unique<PendingValue[]>(params_.size());
}

void Vst3Plugin::readParamNames() {
    const int32 count = controller_->getParameterCount();

    for (int32 i = 0; i < count; ++i) {
        ParameterInfo info{};

        if (controller_->getParameterInfo(i, info) != kResultOk) continue;

        const auto found = paramIndices_.find(info.id);

        if (found == paramIndices_.end()) continue;

        params_[found->second].name = utf8From(info.title);
        params_[found->second].units = utf8From(info.units);
    }
}

// VST3 has no events for MIDI controllers and pitch bend: the plugin says which parameters they change. Many plugins have
// parameters for just that, one for each channel's controllers; those aren't listed.
void Vst3Plugin::readControllerMap() {
    FUnknownPtr<IMidiMapping> mapping(controller_.get());

    for (int16 channel = 0; channel < kNumChannels; ++channel) {
        for (CtrlNumber number = 0; number < kCountCtrlNumber; ++number) {
            ParamID id = kNoParamId;
            int32_t param = -1;

            if (mapping && mapping->getMidiControllerAssignment(0, channel, number, id) == kResultTrue) {
                const auto found = paramIndices_.find(id);

                if (found != paramIndices_.end()) param = static_cast<int32_t>(found->second);
            }

            controllerMap_[static_cast<size_t>(channel * kCountCtrlNumber + number)] = param;

            // The list stays as it is once it's made
            if (param >= 0 && listed_.empty() && !(params_[param].flags & ParameterInfo::kCanAutomate)) {
                params_[param].isController = true;
            }
        }
    }

    if (!listed_.empty()) return;

    abiIndices_.assign(params_.size(), -1);

    for (uint32_t i = 0; i < params_.size(); ++i) {
        if (params_[i].isController) continue;

        abiIndices_[i] = static_cast<int32_t>(listed_.size());
        listed_.push_back(i);
    }
}

// What the plugin has that the ABI can't describe
void Vst3Plugin::reportGaps() {
    uint32_t hidden = 0, readOnly = 0, notAutomatable = 0, inGroups = 0, longNames = 0;

    for (const uint32_t index : listed_) {
        const Param& param = params_[index];

        if (param.flags & ParameterInfo::kIsHidden) ++hidden;
        if (param.flags & ParameterInfo::kIsReadOnly) ++readOnly;
        if (!(param.flags & ParameterInfo::kCanAutomate)) ++notAutomatable;
        if (param.inGroup) ++inGroups;
        if (param.name.size() >= sizeof(aps_param_info::name)) ++longNames;
    }

    logGapCount(hidden, "hidden parameters");
    logGapCount(readOnly, "read-only parameters");
    logGapCount(notAutomatable, "parameters that aren't automatable");
    logGapCount(inGroups, "parameters in groups (VST3 units)");
    logGapCount(longNames, "parameter names cut short");
    logPortGaps();

    if (const size_t controllers = params_.size() - listed_.size()) {
        log(APS_LOG_LEVEL_INFO, (std::to_string(controllers) + " parameters for MIDI controllers left out").c_str());
    }
}

// ---------------------------------------------------------------------------
// Description and parameters.
// ---------------------------------------------------------------------------
void Vst3Plugin::getInfo(aps_plugin_info& info) const {
    PFactoryInfo factory{};
    module_->factory()->getFactoryInfo(&factory);

    char8 id[33] = {};
    info_.id.toString(id);

    copyText(info_.vendor.c_str(), info.company);
    copyText(factory.url, info.website);
    copyText(factory.email, info.contact);
    copyText(info_.name.c_str(), info.name);
    copyText(info_.category.c_str(), info.category);
    copyText(info_.version.c_str(), info.version);
    copyText(id, info.clap_id); // the ABI's only text id; its vst3_id is half of one
}

void Vst3Plugin::getParamInfo(uint32_t index, aps_param_info& info) const {
    const Param& param = params_[listed_[index]];

    copyText(std::to_string(param.id).c_str(), info.key);
    copyText(param.name.c_str(), info.name);
    info.default_normalized = param.defaultValue;
    info.step_count = param.steps;

    if (param.flags & ParameterInfo::kIsList) info.flags |= APS_PARAM_FLAGS_IS_LIST;
    if (param.flags & ParameterInfo::kIsBypass) info.flags |= APS_PARAM_FLAGS_IS_BYPASS;
}

double Vst3Plugin::getParam(uint32_t index) const {
    return std::clamp(controller_->getParamNormalized(params_[listed_[index]].id), 0.0, 1.0);
}

void Vst3Plugin::setParam(uint32_t index, double normalized) {
    const uint32_t param = listed_[index];

    // Older values from the audio thread must not land on top of it
    toController_.values[param].isSet = false;

    controller_->setParamNormalized(params_[param].id, normalized);
    toComponent_.set(param, normalized);

    if (!hostActive_) flushParams(); // else the next block takes it
}

// VST3's texts come without the unit
aps_result Vst3Plugin::formatParam(uint32_t index, double normalized, aps_param_text& text) const {
    const Param& param = params_[listed_[index]];
    String128 formatted{};

    if (controller_->getParamStringByValue(param.id, std::clamp(normalized, 0.0, 1.0), formatted) != kResultOk) return APS_ERROR;

    std::string result = utf8From(formatted);

    if (!param.units.empty() && !result.ends_with(param.units)) result += " " + param.units;

    copyText(result.c_str(), text.text);

    return APS_OK;
}

bool Vst3Plugin::parseParam(uint32_t index, const char* text, double& normalized) const {
    const Param& param = params_[listed_[index]];
    std::string_view value = text;

    const auto trimEnd = [&] {
        while (!value.empty() && value.back() == ' ') value.remove_suffix(1);
    };

    trimEnd();

    if (!param.units.empty() && value.ends_with(param.units)) {
        value.remove_suffix(param.units.size());
        trimEnd();
    }

    String128 string{};
    const std::u16string wide = utf16From(value);
    std::memcpy(string, wide.data(), std::min<size_t>(wide.size(), 127) * sizeof(char16));

    ParamValue parsed = 0;

    if (controller_->getParamValueByString(param.id, string, parsed) != kResultOk) return false;

    normalized = std::clamp(parsed, 0.0, 1.0);

    return true;
}

// Only an active component takes parameters. For one that isn't, writeState does it.
void Vst3Plugin::flushParams() {
    if (!active_ || !toComponent_.any) return;

    aps_process_data data{};
    data.sample_format = format_;

    processBlock(data);
}

// Values the component got or sent on the audio thread
void Vst3Plugin::updateController() {
    if (!toController_.any.exchange(false)) return;

    for (uint32_t i = 0; i < params_.size(); ++i) {
        PendingValue& value = toController_.values[i];

        if (value.isSet.exchange(false)) controller_->setParamNormalized(params_[i].id, value.normalized);
    }
}

// ---------------------------------------------------------------------------
// Activation.
// ---------------------------------------------------------------------------
bool Vst3Plugin::startPlugin() {
    ProcessSetup setup{};
    setup.processMode = kRealtime;
    setup.symbolicSampleSize = format_ == APS_SAMPLE_FORMAT_FLOAT64 ? kSample64 : kSample32;
    setup.maxSamplesPerBlock = static_cast<int32>(maxFrames_);
    setup.sampleRate = sampleRate_;

    if (processor_->setupProcessing(setup) != kResultOk) return false;

    busInputs_ = busBuffers(inputBuffers_);
    busOutputs_ = busBuffers(outputBuffers_);
    steadyTime_ = 0;

    if (component_->setActive(true) != kResultOk) return false;

    processor_->setProcessing(true); // plugins may not implement it
    startedLatency_ = processor_->getLatencySamples();

    return true;
}

void Vst3Plugin::stopPlugin() {
    processor_->setProcessing(false);
    component_->setActive(false);
}

std::vector<AudioBusBuffers> Vst3Plugin::busBuffers(PortBuffers& ports) const {
    std::vector<AudioBusBuffers> buffers;

    for (auto& channels : ports.channels) {
        AudioBusBuffers buffer;
        buffer.numChannels = static_cast<int32>(channels.size());

        if (format_ == APS_SAMPLE_FORMAT_FLOAT64) buffer.channelBuffers64 = reinterpret_cast<Sample64**>(channels.data());
        else buffer.channelBuffers32 = reinterpret_cast<Sample32**>(channels.data());

        buffers.push_back(buffer);
    }

    return buffers;
}

uint32_t Vst3Plugin::latency() const { return processor_->getLatencySamples(); }

// ---------------------------------------------------------------------------
// State.
// ---------------------------------------------------------------------------
aps_result Vst3Plugin::writeState(std::vector<uint8_t>& state) {
    updateController();

    // The component must have the values set while it wasn't active
    if (toComponent_.any && !active_) {
        if (maxFrames_ == 0) {
            sampleRate_ = 48000; // not set up yet: any will do
            maxFrames_ = 512;
            inputBuffers_.prepare(inputs_, maxFrames_);
            outputBuffers_.prepare(outputs_, maxFrames_);
        }

        if (activate()) {
            flushParams();
            deactivate();
        }
    }

    const auto component = owned(new Vst3Stream());
    const auto controller = owned(new Vst3Stream());

    if (component_->getState(component) != kResultOk) return APS_ERROR;

    controller_->getState(controller); // optional

    state = makePreset(info_.id, component->bytes, controller->bytes);

    return APS_OK;
}

aps_result Vst3Plugin::readState(const uint8_t* data, uint32_t count) {
    const auto component = presetChunk(data, count, "Comp");

    if (!component) return APS_INVALID_ARGUMENT;

    // Values set before must not land on top of the state
    for (size_t i = 0; i < params_.size(); ++i) {
        toComponent_.values[i].isSet = false;
        toController_.values[i].isSet = false;
        toHost_.values[i].isSet = false;
    }

    if (component_->setState(component) != kResultOk) return APS_ERROR;

    component->seek(0, IBStream::kIBSeekSet, nullptr);
    controller_->setComponentState(component);

    const auto controller = presetChunk(data, count, "Cont");

    if (controller && !controller->bytes.empty()) controller_->setState(controller);

    return APS_OK;
}

// ---------------------------------------------------------------------------
// Processing (audio thread, except where flushParams uses it).
// ---------------------------------------------------------------------------
void Vst3Plugin::addValue(uint32_t param, double normalized, uint32_t offset) {
    if (!changesIn_.add(params_[param].id, static_cast<int32>(offset), std::clamp(normalized, 0.0, 1.0))) ++eventsDropped_;
}

void Vst3Plugin::addEvent(const aps_audio_event& in) {
    const auto channel = static_cast<int16>(in.channel & 15);

    if (in.type == APS_AUDIO_EVENT_TYPE_PARAM_CHANGE) {
        if (in.index >= listed_.size()) return;

        addValue(listed_[in.index], in.value, in.sample_offset);
        toController_.set(listed_[in.index], in.value);

        return;
    }

    if (in.type == APS_AUDIO_EVENT_TYPE_CONTROL_CHANGE) {
        const int32_t param = controllerMap_[static_cast<size_t>(channel * kCountCtrlNumber) + (in.index & 127)];

        if (param < 0) return;

        addValue(static_cast<uint32_t>(param), in.value / 127, in.sample_offset);
        toController_.set(static_cast<uint32_t>(param), in.value / 127);

        return;
    }

    if (!hasEventInput_) return;

    Event event{};
    event.sampleOffset = static_cast<int32>(in.sample_offset);
    event.flags = Event::kIsLive;

    const auto pitch = static_cast<int16>(in.index & 127);
    const auto value = static_cast<float>(in.value);

    switch (in.type) {
    case APS_AUDIO_EVENT_TYPE_NOTE_ON:
        event.type = Event::kNoteOnEvent;
        event.noteOn = {channel, pitch, 0, value, 0, -1};

        break;
    case APS_AUDIO_EVENT_TYPE_NOTE_OFF:
        event.type = Event::kNoteOffEvent;
        event.noteOff = {channel, pitch, value, -1, 0};

        break;
    case APS_AUDIO_EVENT_TYPE_POLY_PRESSURE:
        event.type = Event::kPolyPressureEvent;
        event.polyPressure = {channel, pitch, value, -1};

        break;
    default:
        return;
    }

    if (eventsIn_.addEvent(event) != kResultOk) ++eventsDropped_;
}

aps_result Vst3Plugin::processBlock(aps_process_data& data) {
    changesIn_.clear();
    changesOut_.clear();
    eventsIn_.clear();
    eventsOut_.clear();

    if (toComponent_.any.exchange(false)) {
        for (uint32_t i = 0; i < params_.size(); ++i) {
            PendingValue& value = toComponent_.values[i];

            if (value.isSet.exchange(false)) addValue(i, value.normalized, 0);
        }
    }

    for (uint32_t i = 0; i < data.num_events; ++i) addEvent(data.events[i]);

    ProcessContext context{};
    context.state = ProcessContext::kContTimeValid;
    context.sampleRate = sampleRate_;
    context.projectTimeSamples = data.project_sample;
    context.continousTimeSamples = steadyTime_;

    if (data.transport_flags & APS_TRANSPORT_FLAGS_PLAYING) context.state |= ProcessContext::kPlaying;

    if (data.tempo > 0) {
        context.state |= ProcessContext::kTempoValid;
        context.tempo = data.tempo;
    }

    ProcessData block;
    block.processMode = kRealtime;
    block.symbolicSampleSize = format_ == APS_SAMPLE_FORMAT_FLOAT64 ? kSample64 : kSample32;
    block.numSamples = static_cast<int32>(data.num_frames);
    block.inputParameterChanges = &changesIn_;
    block.outputParameterChanges = &changesOut_;
    block.inputEvents = &eventsIn_;
    block.outputEvents = &eventsOut_;
    block.processContext = &context;

    if (data.num_frames > 0) { // else only the events, which VST3 has without buses
        for (auto* buses : {&busInputs_, &busOutputs_}) {
            for (AudioBusBuffers& bus : *buses) bus.silenceFlags = 0;
        }

        block.numInputs = static_cast<int32>(busInputs_.size());
        block.numOutputs = static_cast<int32>(busOutputs_.size());
        block.inputs = busInputs_.data();
        block.outputs = busOutputs_.data();
    }

    const tresult result = processor_->process(block);

    steadyTime_ += data.num_frames;
    takeOutput(data);

    return result == kResultOk ? APS_OK : APS_ERROR;
}

// Notes and controllers go in the block's output events. Parameter values are the component telling its controller, meters
// for example, and not edits.
void Vst3Plugin::takeOutput(aps_process_data& data) {
    changesOut_.forEachLast([&](uint32_t param, double value) {
        toController_.set(param, value);
        hasOutputValues_ = true;
    });

    for (uint32_t i = 0; i < eventsOut_.count(); ++i) {
        const Event& event = eventsOut_[i];
        const auto offset = static_cast<uint32_t>(std::max(event.sampleOffset, 0));

        switch (event.type) {
        case Event::kNoteOnEvent:
            pushOutput(data, {APS_AUDIO_EVENT_TYPE_NOTE_ON, offset, static_cast<uint32_t>(event.noteOn.pitch),
                              event.noteOn.channel, event.noteOn.velocity});

            break;
        case Event::kNoteOffEvent:
            pushOutput(data, {APS_AUDIO_EVENT_TYPE_NOTE_OFF, offset, static_cast<uint32_t>(event.noteOff.pitch),
                              event.noteOff.channel, event.noteOff.velocity});

            break;
        case Event::kPolyPressureEvent:
            pushOutput(data, {APS_AUDIO_EVENT_TYPE_POLY_PRESSURE, offset, static_cast<uint32_t>(event.polyPressure.pitch),
                              event.polyPressure.channel, event.polyPressure.pressure});

            break;
        case Event::kLegacyMIDICCOutEvent:
            if (event.midiCCOut.controlNumber < 128) { // above it, pitch bend and others that aren't in the ABI
                pushOutput(data, {APS_AUDIO_EVENT_TYPE_CONTROL_CHANGE, offset, event.midiCCOut.controlNumber,
                                  event.midiCCOut.channel, static_cast<double>(event.midiCCOut.value)});
            }

            break;
        default:
            break;
        }
    }
}

// ---------------------------------------------------------------------------
// The controller's calls to the host.
// ---------------------------------------------------------------------------
void Vst3Plugin::edit(Edit::Kind kind, ParamID id, double normalized) {
    const auto found = paramIndices_.find(id);

    if (found == paramIndices_.end()) return;

    // The controller has the value, the component gets it from the host
    if (kind == Edit::Kind::Value) toComponent_.set(found->second, normalized);

    if (!isMainThread()) {
        // VST3 only allows edits on the main thread, but plugins do it (ValhallaSupermassive, while processing)
        if (kind == Edit::Kind::Value) toHost_.set(found->second, normalized);

        return;
    }

    if (const int32_t index = abiIndices_[found->second]; index >= 0) {
        pushEdit({kind, static_cast<uint32_t>(index), normalized});
    }
}

tresult PLUGIN_API Vst3Plugin::Handler::beginEdit(ParamID id) {
    plugin_.edit(Edit::Kind::Begin, id, 0);

    return kResultOk;
}

tresult PLUGIN_API Vst3Plugin::Handler::performEdit(ParamID id, ParamValue value) {
    plugin_.edit(Edit::Kind::Value, id, std::clamp(value, 0.0, 1.0));

    return kResultOk;
}

tresult PLUGIN_API Vst3Plugin::Handler::endEdit(ParamID id) {
    plugin_.edit(Edit::Kind::End, id, 0);

    return kResultOk;
}

// Done later on the main thread: plugins call this from anywhere, also from inside setActive
tresult PLUGIN_API Vst3Plugin::Handler::restartComponent(int32 flags) {
    plugin_.restartFlags_ |= flags;

    return kResultOk;
}

tresult PLUGIN_API Vst3Plugin::Handler::setDirty(TBool state) {
    if (state) plugin_.stateChanged_ = true;

    return kResultOk;
}

tresult PLUGIN_API Vst3Plugin::Handler::requestOpenEditor(FIDString) { return kResultFalse; }

void Vst3Plugin::reportThreadEdits() {
    if (!toHost_.any.exchange(false)) return;

    for (uint32_t i = 0; i < params_.size(); ++i) {
        PendingValue& value = toHost_.values[i];

        if (value.isSet.exchange(false) && abiIndices_[i] >= 0) {
            pushEdit({Edit::Kind::Value, static_cast<uint32_t>(abiIndices_[i]), value.normalized});
        }
    }
}

void Vst3Plugin::handleRestart(int32 flags) {
    if (flags & kMidiCCAssignmentChanged) readControllerMap();

    // Plugins may report the latency of the start they're in: that isn't another one
    const bool newLatency = (flags & kLatencyChanged) && active_ && processor_->getLatencySamples() != startedLatency_;

    if (newLatency || (flags & (kReloadComponent | kIoChanged))) restartRequested_ = true;

    if (flags & kParamValuesChanged) paramChanges_ |= APS_PARAM_CHANGES_VALUES;

    if (flags & kParamTitlesChanged) {
        readParamNames();
        paramChanges_ |= APS_PARAM_CHANGES_TEXT;
    }
    if (flags & (kIoChanged | kIoTitlesChanged)) logGap("buses changed");
    if (flags & kReloadComponent) logGap("the plugin wants to be reloaded");
}

// ---------------------------------------------------------------------------
// The editor.
// ---------------------------------------------------------------------------
bool Vst3Plugin::hasGui() const {
#ifdef _WIN32 // On X11 the host has to provide timers and file descriptors as well
    return true;  // whether there really is one shows when it's created
#else
    return false;
#endif
}

bool Vst3Plugin::createGuiObject() {
    view_ = owned(controller_->createView(ViewType::kEditor));

    if (view_ && view_->isPlatformTypeSupported(kPlatformTypeHWND) != kResultTrue) view_ = nullptr;

    if (!view_) return false;

    view_->setFrame(&frame_);

    return true;
}

void Vst3Plugin::destroyGuiObject() {
    view_->setFrame(nullptr);
    view_ = nullptr;
}

bool Vst3Plugin::attachGui(intptr_t window) {
    return view_->attached(reinterpret_cast<void*>(window), kPlatformTypeHWND) == kResultOk;
}

void Vst3Plugin::detachGui() { view_->removed(); }

void Vst3Plugin::setGuiScale(double scale) {
    FUnknownPtr<IPlugViewContentScaleSupport> support(view_.get());

    if (support) support->setContentScaleFactor(static_cast<IPlugViewContentScaleSupport::ScaleFactor>(scale));
}

bool Vst3Plugin::canResizeGui() const { return view_->canResize() == kResultTrue; }

bool Vst3Plugin::getGuiSize(uint32_t& width, uint32_t& height) const {
    ViewRect size;

    if (view_->getSize(&size) != kResultOk || size.getWidth() <= 0 || size.getHeight() <= 0) return false;

    width = static_cast<uint32_t>(size.getWidth());
    height = static_cast<uint32_t>(size.getHeight());

    return true;
}

void Vst3Plugin::setGuiSize(uint32_t width, uint32_t height) {
    ViewRect size(0, 0, static_cast<int32>(width), static_cast<int32>(height));

    view_->checkSizeConstraint(&size);
    view_->onSize(&size);
}

tresult PLUGIN_API Vst3Plugin::Frame::resizeView(IPlugView* view, ViewRect* size) {
    if (!view || !size || size->getWidth() <= 0 || size->getHeight() <= 0) return kInvalidArgument;

    if (!plugin_.requestResize(static_cast<uint32_t>(size->getWidth()), static_cast<uint32_t>(size->getHeight()))) {
        return kResultFalse;
    }

    view->onSize(size);

    return kResultTrue;
}

// ---------------------------------------------------------------------------
// Main-thread work.
// ---------------------------------------------------------------------------
void Vst3Plugin::doMainThreadWork() {
    updateController();
    reportThreadEdits();

    if (const int32 flags = restartFlags_.exchange(0)) handleRestart(flags);

    if (stateChanged_.exchange(false)) logGap("state changed (setDirty)");

    if (hasOutputValues_ && !std::exchange(reportedOutputValues_, true)) {
        logGap("values the plugin's audio side reports (meters, for example)");
    }
}

} // namespace pluginhost
