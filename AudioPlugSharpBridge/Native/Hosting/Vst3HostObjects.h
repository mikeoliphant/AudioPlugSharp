// Vst3HostObjects.h - the objects a VST3 host gives its plugins, apart from the ones that act on a plugin (Vst3Plugin).
#pragma once

#include "pluginterfaces/base/ibstream.h"
#include "pluginterfaces/base/smartpointer.h"
#include "pluginterfaces/vst/ivstevents.h"
#include "pluginterfaces/vst/ivsthostapplication.h"
#include "pluginterfaces/vst/ivstparameterchanges.h"
#include "pluginterfaces/vst/ivstpluginterfacesupport.h"

#include <atomic>
#include <cstdint>
#include <string>
#include <string_view>
#include <unordered_map>
#include <vector>

namespace pluginhost {

std::string utf8From(const Steinberg::char16* text, size_t capacity = 128); // String128's
std::u16string utf16From(std::string_view text);

// Finds `iid` among Interfaces, the first of which also stands for FUnknown
template <typename First, typename... Others, typename Object>
Steinberg::tresult queryFor(Object* object, const Steinberg::TUID iid, void** out) {
    *out = nullptr;

    if (Steinberg::FUnknownPrivate::iidEqual(iid, Steinberg::FUnknown::iid) ||
        Steinberg::FUnknownPrivate::iidEqual(iid, First::iid)) {
        *out = static_cast<First*>(object);
    }

    ((*out == nullptr && Steinberg::FUnknownPrivate::iidEqual(iid, Others::iid)
          ? void(*out = static_cast<Others*>(object))
          : void()),
     ...);

    if (!*out) return Steinberg::kNoInterface;

    object->addRef();

    return Steinberg::kResultOk;
}

// An object with a reference count, created with one reference
template <typename... Interfaces>
class Vst3Object : public Interfaces... {
public:
    virtual ~Vst3Object() = default;

    Steinberg::tresult PLUGIN_API queryInterface(const Steinberg::TUID iid, void** object) override {
        return queryFor<Interfaces...>(this, iid, object);
    }

    Steinberg::uint32 PLUGIN_API addRef() override { return ++references_; }

    Steinberg::uint32 PLUGIN_API release() override {
        const Steinberg::uint32 left = --references_;

        if (left == 0) delete this;

        return left;
    }

private:
    std::atomic<Steinberg::uint32> references_{1};
};

// A part of another object, which decides its lifetime
template <typename... Interfaces>
class Vst3Part : public Interfaces... {
public:
    Steinberg::tresult PLUGIN_API queryInterface(const Steinberg::TUID iid, void** object) override {
        return queryFor<Interfaces...>(this, iid, object);
    }

    Steinberg::uint32 PLUGIN_API addRef() override { return 1; }
    Steinberg::uint32 PLUGIN_API release() override { return 1; }

protected:
    ~Vst3Part() = default;
};

// What plugins get as their context: the host's name, and messages for a plugin's two parts to talk with
class Vst3HostContext : public Vst3Object<Steinberg::Vst::IHostApplication, Steinberg::Vst::IPlugInterfaceSupport> {
public:
    explicit Vst3HostContext(std::string name) : name_(std::move(name)) {}

    Steinberg::FUnknown* unknown() { return static_cast<Steinberg::Vst::IHostApplication*>(this); }

    Steinberg::tresult PLUGIN_API getName(Steinberg::Vst::String128 name) override;
    Steinberg::tresult PLUGIN_API createInstance(Steinberg::TUID classId, Steinberg::TUID iid, void** object) override;
    Steinberg::tresult PLUGIN_API isPlugInterfaceSupported(const Steinberg::TUID iid) override;

private:
    const std::string name_;
};

class Vst3Stream : public Vst3Object<Steinberg::IBStream> {
public:
    Vst3Stream() = default;
    Vst3Stream(const uint8_t* data, size_t size) : bytes(data, data + size) {}

    Steinberg::tresult PLUGIN_API read(void* buffer, Steinberg::int32 size, Steinberg::int32* done) override;
    Steinberg::tresult PLUGIN_API write(void* buffer, Steinberg::int32 size, Steinberg::int32* done) override;
    Steinberg::tresult PLUGIN_API seek(Steinberg::int64 offset, Steinberg::int32 mode, Steinberg::int64* result) override;
    Steinberg::tresult PLUGIN_API tell(Steinberg::int64* position) override;

    std::vector<uint8_t> bytes;

private:
    size_t position_ = 0;
};

// A block's events, in or out. No allocation while processing.
class Vst3EventList : public Vst3Part<Steinberg::Vst::IEventList> {
public:
    void prepare(size_t capacity) { events_.resize(capacity); }
    void clear() { count_ = 0; }
    uint32_t count() const { return count_; }
    const Steinberg::Vst::Event& operator[](uint32_t index) const { return events_[index]; }

    Steinberg::int32 PLUGIN_API getEventCount() override { return static_cast<Steinberg::int32>(count_); }
    Steinberg::tresult PLUGIN_API getEvent(Steinberg::int32 index, Steinberg::Vst::Event& event) override;
    Steinberg::tresult PLUGIN_API addEvent(Steinberg::Vst::Event& event) override;

private:
    std::vector<Steinberg::Vst::Event> events_;
    uint32_t count_ = 0;
};

// A block's parameter changes, in or out: a queue of points per parameter. No allocation while processing: the queues
// share one array of points, each a linked list in it.
class Vst3ParameterChanges : public Vst3Part<Steinberg::Vst::IParameterChanges> {
public:
    void prepare(const std::vector<Steinberg::Vst::ParamID>& ids, size_t extraPoints);
    void clear();
    bool add(Steinberg::Vst::ParamID id, Steinberg::int32 offset, double value); // false when full

    // Calls function(parameter's index in prepare's ids, last value) for each queue
    template <typename F>
    void forEachLast(F&& function) const {
        for (uint32_t i = 0; i < usedQueues_; ++i) {
            const Queue& queue = queues_[order_[i]];

            if (queue.count > 0) function(order_[i], points_[queue.last].value);
        }
    }

    Steinberg::int32 PLUGIN_API getParameterCount() override { return static_cast<Steinberg::int32>(usedQueues_); }
    Steinberg::Vst::IParamValueQueue* PLUGIN_API getParameterData(Steinberg::int32 index) override;
    Steinberg::Vst::IParamValueQueue* PLUGIN_API addParameterData(const Steinberg::Vst::ParamID& id,
                                                                  Steinberg::int32& index) override;

private:
    struct Point {
        Steinberg::int32 offset;
        double value;
        uint32_t next;
    };

    class Queue : public Vst3Part<Steinberg::Vst::IParamValueQueue> {
    public:
        Steinberg::Vst::ParamID PLUGIN_API getParameterId() override { return id; }
        Steinberg::int32 PLUGIN_API getPointCount() override { return static_cast<Steinberg::int32>(count); }
        Steinberg::tresult PLUGIN_API getPoint(Steinberg::int32 index, Steinberg::int32& offset,
                                               Steinberg::Vst::ParamValue& value) override;
        Steinberg::tresult PLUGIN_API addPoint(Steinberg::int32 offset, Steinberg::Vst::ParamValue value,
                                               Steinberg::int32& index) override;

        Vst3ParameterChanges* owner = nullptr;
        Steinberg::Vst::ParamID id = 0;
        int32_t position = -1; // in order_, when used in this block
        uint32_t count = 0;
        uint32_t first = 0;
        uint32_t last = 0;
        uint32_t readIndex = 0; // the point read last: they are read in order
        uint32_t readPoint = 0;
    };

    std::vector<Queue> queues_; // one per parameter
    std::vector<uint32_t> order_;
    std::vector<Point> points_;
    std::unordered_map<Steinberg::Vst::ParamID, uint32_t> indices_;
    uint32_t usedQueues_ = 0;
    uint32_t usedPoints_ = 0;
};

} // namespace pluginhost
