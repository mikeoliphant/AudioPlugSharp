#include "Vst3HostObjects.h"

#include "pluginterfaces/gui/iplugviewcontentscalesupport.h"
#include "pluginterfaces/vst/ivstattributes.h"
#include "pluginterfaces/vst/ivstaudioprocessor.h"
#include "pluginterfaces/vst/ivstcomponent.h"
#include "pluginterfaces/vst/ivsteditcontroller.h"
#include "pluginterfaces/vst/ivstmessage.h"
#include "pluginterfaces/vst/ivstunits.h"

#include <algorithm>
#include <cstring>
#include <variant>

using namespace Steinberg;
using namespace Steinberg::Vst;

namespace pluginhost {

std::string utf8From(const char16* text, size_t capacity) {
    std::string result;

    for (size_t i = 0; i < capacity && text[i]; ++i) {
        uint32_t code = static_cast<uint16_t>(text[i]);
        const uint32_t next = i + 1 < capacity ? static_cast<uint16_t>(text[i + 1]) : 0;

        if (code >= 0xD800 && code < 0xDC00 && next >= 0xDC00 && next < 0xE000) {
            code = 0x10000 + ((code - 0xD800) << 10) + (next - 0xDC00);
            ++i;
        } else if (code >= 0xD800 && code < 0xE000) {
            code = 0xFFFD; // half a pair
        }

        const auto add = [&](uint32_t byte) { result.push_back(static_cast<char>(byte)); };

        if (code < 0x80) {
            add(code);
        } else if (code < 0x800) {
            add(0xC0 | (code >> 6));
            add(0x80 | (code & 63));
        } else if (code < 0x10000) {
            add(0xE0 | (code >> 12));
            add(0x80 | ((code >> 6) & 63));
            add(0x80 | (code & 63));
        } else {
            add(0xF0 | (code >> 18));
            add(0x80 | ((code >> 12) & 63));
            add(0x80 | ((code >> 6) & 63));
            add(0x80 | (code & 63));
        }
    }

    return result;
}

std::u16string utf16From(std::string_view text) {
    std::u16string result;

    for (size_t i = 0; i < text.size();) {
        const auto lead = static_cast<uint8_t>(text[i++]);
        const int extra = lead >= 0xF0 ? 3 : lead >= 0xE0 ? 2 : lead >= 0xC0 ? 1 : 0;
        uint32_t code = extra == 3 ? lead & 7 : extra == 2 ? lead & 15 : extra == 1 ? lead & 31 : lead;

        for (int n = 0; n < extra && i < text.size(); ++n) code = (code << 6) | (static_cast<uint8_t>(text[i++]) & 63);

        if (code >= 0x10000) {
            result.push_back(static_cast<char16_t>(0xD800 + ((code - 0x10000) >> 10)));
            result.push_back(static_cast<char16_t>(0xDC00 + ((code - 0x10000) & 0x3FF)));
        } else {
            result.push_back(static_cast<char16_t>(code));
        }
    }

    return result;
}

// ---------------------------------------------------------------------------
// The context, and its messages.
// ---------------------------------------------------------------------------
namespace {

class AttributeList : public Vst3Object<IAttributeList> {
public:
    tresult PLUGIN_API setInt(AttrID id, int64 value) override { return set(id, value); }
    tresult PLUGIN_API setFloat(AttrID id, double value) override { return set(id, value); }

    tresult PLUGIN_API setString(AttrID id, const TChar* text) override {
        return text ? set(id, std::u16string(reinterpret_cast<const char16_t*>(text))) : kInvalidArgument;
    }

    tresult PLUGIN_API setBinary(AttrID id, const void* data, uint32 size) override {
        if (!data && size > 0) return kInvalidArgument;

        const auto* bytes = static_cast<const uint8_t*>(data);

        return set(id, std::vector<uint8_t>(bytes, bytes + size));
    }

    tresult PLUGIN_API getInt(AttrID id, int64& value) override { return get(id, value); }
    tresult PLUGIN_API getFloat(AttrID id, double& value) override { return get(id, value); }

    tresult PLUGIN_API getString(AttrID id, TChar* text, uint32 size) override {
        const auto* found = find<std::u16string>(id);

        if (!found || !text || size < sizeof(TChar)) return found ? kInvalidArgument : kResultFalse;

        const size_t length = std::min<size_t>(found->size(), size / sizeof(TChar) - 1);
        std::memcpy(text, found->data(), length * sizeof(TChar));
        text[length] = 0;

        return kResultOk;
    }

    tresult PLUGIN_API getBinary(AttrID id, const void*& data, uint32& size) override {
        const auto* found = find<std::vector<uint8_t>>(id);

        if (!found) return kResultFalse;

        data = found->data();
        size = static_cast<uint32>(found->size());

        return kResultOk;
    }

private:
    using Value = std::variant<int64, double, std::u16string, std::vector<uint8_t>>;

    tresult set(AttrID id, Value value) {
        if (!id) return kInvalidArgument;

        values_[id] = std::move(value);

        return kResultOk;
    }

    template <typename T>
    const T* find(AttrID id) const {
        const auto found = id ? values_.find(id) : values_.end();

        return found != values_.end() ? std::get_if<T>(&found->second) : nullptr;
    }

    template <typename T>
    tresult get(AttrID id, T& value) const {
        const T* found = find<T>(id);

        if (!found) return kResultFalse;

        value = *found;

        return kResultOk;
    }

    std::unordered_map<std::string, Value> values_;
};

class Message : public Vst3Object<IMessage> {
public:
    FIDString PLUGIN_API getMessageID() override { return id_.c_str(); }
    void PLUGIN_API setMessageID(FIDString id) override { id_ = id ? id : ""; }
    IAttributeList* PLUGIN_API getAttributes() override { return attributes_; }

private:
    std::string id_;
    IPtr<AttributeList> attributes_ = owned(new AttributeList());
};

} // namespace

tresult PLUGIN_API Vst3HostContext::getName(String128 name) {
    const std::u16string text = utf16From(name_);
    const size_t length = std::min<size_t>(text.size(), 127);

    std::memcpy(name, text.data(), length * sizeof(char16));
    name[length] = 0;

    return kResultOk;
}

tresult PLUGIN_API Vst3HostContext::createInstance(TUID classId, TUID interfaceId, void** object) {
    *object = nullptr;

    if (FUnknownPrivate::iidEqual(classId, IMessage::iid) && FUnknownPrivate::iidEqual(interfaceId, IMessage::iid)) {
        *object = static_cast<IMessage*>(new Message());
    } else if (FUnknownPrivate::iidEqual(classId, IAttributeList::iid) &&
               FUnknownPrivate::iidEqual(interfaceId, IAttributeList::iid)) {
        *object = static_cast<IAttributeList*>(new AttributeList());
    }

    return *object ? kResultOk : kNoInterface;
}

// The plugin interfaces this host uses
tresult PLUGIN_API Vst3HostContext::isPlugInterfaceSupported(const TUID interfaceId) {
    for (const FUID* supported : {&IComponent::iid, &IAudioProcessor::iid, &IEditController::iid, &IConnectionPoint::iid,
                                  &IMidiMapping::iid, &IPlugViewContentScaleSupport::iid}) {
        if (FUnknownPrivate::iidEqual(interfaceId, *supported)) return kResultTrue;
    }

    return kResultFalse;
}

// ---------------------------------------------------------------------------
// The stream.
// ---------------------------------------------------------------------------
tresult PLUGIN_API Vst3Stream::read(void* buffer, int32 size, int32* done) {
    if (!buffer || size < 0) return kInvalidArgument;

    const size_t count = std::min<size_t>(static_cast<size_t>(size), bytes.size() - std::min(position_, bytes.size()));

    if (count > 0) std::memcpy(buffer, bytes.data() + position_, count);

    position_ += count;

    if (done) *done = static_cast<int32>(count);

    return kResultOk;
}

tresult PLUGIN_API Vst3Stream::write(void* buffer, int32 size, int32* done) {
    if (!buffer || size < 0) return kInvalidArgument;

    const size_t end = position_ + static_cast<size_t>(size);

    try {
        if (end > bytes.size()) bytes.resize(end);
    } catch (...) {
        return kOutOfMemory;
    }

    if (size > 0) std::memcpy(bytes.data() + position_, buffer, static_cast<size_t>(size));

    position_ = end;

    if (done) *done = size;

    return kResultOk;
}

tresult PLUGIN_API Vst3Stream::seek(int64 offset, int32 mode, int64* result) {
    const int64 base = mode == kIBSeekSet   ? 0
                       : mode == kIBSeekCur ? static_cast<int64>(position_)
                                            : static_cast<int64>(bytes.size());

    if (base + offset < 0) return kInvalidArgument;

    position_ = static_cast<size_t>(base + offset);

    if (result) *result = base + offset;

    return kResultOk;
}

tresult PLUGIN_API Vst3Stream::tell(int64* position) {
    if (!position) return kInvalidArgument;

    *position = static_cast<int64>(position_);

    return kResultOk;
}

// ---------------------------------------------------------------------------
// Events and parameter changes (audio thread).
// ---------------------------------------------------------------------------
tresult PLUGIN_API Vst3EventList::getEvent(int32 index, Event& event) {
    if (index < 0 || static_cast<uint32_t>(index) >= count_) return kInvalidArgument;

    event = events_[static_cast<size_t>(index)];

    return kResultOk;
}

tresult PLUGIN_API Vst3EventList::addEvent(Event& event) {
    if (count_ == events_.size()) return kOutOfMemory;

    events_[count_++] = event;

    return kResultOk;
}

void Vst3ParameterChanges::prepare(const std::vector<ParamID>& ids, size_t extraPoints) {
    queues_ = std::vector<Queue>(ids.size());
    order_.assign(ids.size(), 0);
    points_.assign(ids.size() + extraPoints, {});
    indices_.clear();
    usedQueues_ = 0;
    usedPoints_ = 0;

    for (uint32_t i = 0; i < ids.size(); ++i) {
        queues_[i].owner = this;
        queues_[i].id = ids[i];
        indices_[ids[i]] = i;
    }
}

void Vst3ParameterChanges::clear() {
    for (uint32_t i = 0; i < usedQueues_; ++i) {
        Queue& queue = queues_[order_[i]];
        queue.position = -1;
        queue.count = 0;
    }

    usedQueues_ = 0;
    usedPoints_ = 0;
}

bool Vst3ParameterChanges::add(ParamID id, int32 offset, double value) {
    int32 index = 0;
    IParamValueQueue* queue = addParameterData(id, index);

    return queue && queue->addPoint(offset, value, index) == kResultOk;
}

IParamValueQueue* PLUGIN_API Vst3ParameterChanges::getParameterData(int32 index) {
    return index >= 0 && static_cast<uint32_t>(index) < usedQueues_ ? &queues_[order_[static_cast<size_t>(index)]] : nullptr;
}

IParamValueQueue* PLUGIN_API Vst3ParameterChanges::addParameterData(const ParamID& id, int32& index) {
    const auto found = indices_.find(id);

    if (found == indices_.end()) return nullptr;

    Queue& queue = queues_[found->second];

    if (queue.position < 0) {
        queue.position = static_cast<int32_t>(usedQueues_);
        order_[usedQueues_++] = found->second;
    }

    index = queue.position;

    return &queue;
}

tresult PLUGIN_API Vst3ParameterChanges::Queue::getPoint(int32 index, int32& offset, ParamValue& value) {
    if (index < 0 || static_cast<uint32_t>(index) >= count) return kInvalidArgument;

    const auto wanted = static_cast<uint32_t>(index);

    if (wanted < readIndex) {
        readIndex = 0;
        readPoint = first;
    }

    for (; readIndex < wanted; ++readIndex) readPoint = owner->points_[readPoint].next;

    offset = owner->points_[readPoint].offset;
    value = owner->points_[readPoint].value;

    return kResultOk;
}

tresult PLUGIN_API Vst3ParameterChanges::Queue::addPoint(int32 offset, ParamValue value, int32& index) {
    if (owner->usedPoints_ == owner->points_.size()) return kOutOfMemory;

    const uint32_t added = owner->usedPoints_++;
    owner->points_[added] = {offset, value, 0};

    if (count == 0) {
        first = added;
        readIndex = 0;
        readPoint = added;
    } else {
        owner->points_[last].next = added;
    }

    last = added;
    index = static_cast<int32>(count++);

    return kResultOk;
}

} // namespace pluginhost
