// Vst3Plugin.h - one VST3 plugin instance behind the plugin ABI.
//
// A VST3 plugin has two parts, the component (audio) and the controller (parameters and editor), which may be one object or
// two that share nothing. So a parameter's value goes to both: values set on the controller go to the component with the
// next block, and values from the audio thread go to the controller on the main thread.
#pragma once

#include "HostedPlugin.h"
#include "Vst3HostObjects.h"
#include "Vst3Module.h"

#include "pluginterfaces/gui/iplugview.h"
#include "pluginterfaces/vst/ivstaudioprocessor.h"
#include "pluginterfaces/vst/ivstcomponent.h"
#include "pluginterfaces/vst/ivsteditcontroller.h"
#include "pluginterfaces/vst/ivstmessage.h"
#include "pluginterfaces/vst/ivstmidicontrollers.h"

#include <unordered_map>

namespace pluginhost {

class Vst3Plugin : public HostedPlugin {
public:
    Vst3Plugin(PluginHost& owner, std::shared_ptr<Vst3Module> module, const Vst3Class& info, const aps_host_api& host);
    ~Vst3Plugin() override;

    bool initialize(std::string& error);

private:
    struct Param {
        Steinberg::Vst::ParamID id = 0;
        std::string name;
        std::string units;
        uint32_t steps = 0;
        int32_t flags = 0;
        double defaultValue = 0;
        bool inGroup = false;
        bool isController = false; // only there to take a MIDI controller: not shown to the ABI's host
    };

    // Values on their way to one of the plugin's parts, from any thread
    struct PendingValues {
        std::unique_ptr<PendingValue[]> values; // per parameter
        std::atomic<bool> any{false};

        void set(uint32_t param, double normalized);
    };

    // The host as the controller sees it
    class Handler : public Vst3Part<Steinberg::Vst::IComponentHandler, Steinberg::Vst::IComponentHandler2> {
    public:
        explicit Handler(Vst3Plugin& plugin) : plugin_(plugin) {}

        Steinberg::tresult PLUGIN_API beginEdit(Steinberg::Vst::ParamID id) override;
        Steinberg::tresult PLUGIN_API performEdit(Steinberg::Vst::ParamID id, Steinberg::Vst::ParamValue value) override;
        Steinberg::tresult PLUGIN_API endEdit(Steinberg::Vst::ParamID id) override;
        Steinberg::tresult PLUGIN_API restartComponent(Steinberg::int32 flags) override;
        Steinberg::tresult PLUGIN_API setDirty(Steinberg::TBool state) override;
        Steinberg::tresult PLUGIN_API requestOpenEditor(Steinberg::FIDString name) override;
        Steinberg::tresult PLUGIN_API startGroupEdit() override { return Steinberg::kResultOk; }
        Steinberg::tresult PLUGIN_API finishGroupEdit() override { return Steinberg::kResultOk; }

    private:
        Vst3Plugin& plugin_;
    };

    // ... and as its editor does
    class Frame : public Vst3Part<Steinberg::IPlugFrame> {
    public:
        explicit Frame(Vst3Plugin& plugin) : plugin_(plugin) {}

        Steinberg::tresult PLUGIN_API resizeView(Steinberg::IPlugView* view, Steinberg::ViewRect* size) override;

    private:
        Vst3Plugin& plugin_;
    };

    static constexpr int kNumChannels = 16;

    // ---- HostedPlugin ----
    void getInfo(aps_plugin_info& info) const override;
    uint32_t paramCount() const override { return static_cast<uint32_t>(listed_.size()); }
    void getParamInfo(uint32_t index, aps_param_info& info) const override;
    double getParam(uint32_t index) const override;
    void setParam(uint32_t index, double normalized) override;
    aps_result formatParam(uint32_t index, double normalized, aps_param_text& text) const override;
    bool parseParam(uint32_t index, const char* text, double& normalized) const override;
    uint32_t latency() const override;
    aps_result writeState(std::vector<uint8_t>& state) override;
    aps_result readState(const uint8_t* data, uint32_t count) override;
    bool startPlugin() override;
    void stopPlugin() override;
    aps_result processBlock(aps_process_data& data) override;
    void flushParams() override;
    void doMainThreadWork() override;
    bool hasGui() const override;
    bool createGuiObject() override;
    void destroyGuiObject() override;
    bool attachGui(intptr_t window) override;
    void detachGui() override;
    void setGuiScale(double scale) override;
    bool canResizeGui() const override;
    bool getGuiSize(uint32_t& width, uint32_t& height) const override;
    void setGuiSize(uint32_t width, uint32_t height) override;

    // ---- helpers ----
    bool createController(std::string& error);
    void connectParts();
    void readBuses();
    void readParams();
    void readParamNames();
    void readControllerMap();
    void reportGaps();
    std::vector<Steinberg::Vst::AudioBusBuffers> busBuffers(PortBuffers& ports) const;
    void addEvent(const aps_audio_event& event);
    void addValue(uint32_t param, double normalized, uint32_t offset);
    void takeOutput(aps_process_data& data);
    void updateController();
    void edit(Edit::Kind kind, Steinberg::Vst::ParamID id, double normalized);
    void reportThreadEdits();
    void handleRestart(Steinberg::int32 flags);

    std::shared_ptr<Vst3Module> module_;
    const Vst3Class info_;
    Handler handler_{*this};
    Frame frame_{*this};

    Steinberg::IPtr<Vst3HostContext> context_;
    Steinberg::IPtr<Steinberg::Vst::IComponent> component_;
    Steinberg::IPtr<Steinberg::Vst::IAudioProcessor> processor_;
    Steinberg::IPtr<Steinberg::Vst::IEditController> controller_;
    Steinberg::IPtr<Steinberg::IPlugView> view_;
    Steinberg::IPtr<Steinberg::Vst::IConnectionPoint> componentPoint_; // both null unless the parts are connected
    Steinberg::IPtr<Steinberg::Vst::IConnectionPoint> controllerPoint_;
    bool controllerIsSeparate_ = false;

    std::vector<Param> params_;    // all the plugin's
    std::vector<uint32_t> listed_; // the ABI's: indices in params_
    std::vector<int32_t> abiIndices_;
    std::unordered_map<Steinberg::Vst::ParamID, uint32_t> paramIndices_;
    bool hasEventInput_ = false;

    // Which parameter a MIDI channel's controller goes to, or -1. Read on the audio thread.
    std::array<std::atomic<int32_t>, kNumChannels * Steinberg::Vst::kCountCtrlNumber> controllerMap_;

    PendingValues toComponent_;
    PendingValues toController_;
    PendingValues toHost_; // edits made on other threads than the main one
    std::atomic<int32_t> restartFlags_{0};
    std::atomic<bool> stateChanged_{false};
    uint32_t startedLatency_ = 0;
    bool reportedOutputValues_ = false;
    std::atomic<bool> hasOutputValues_{false};

    // Audio thread
    std::vector<Steinberg::Vst::AudioBusBuffers> busInputs_;
    std::vector<Steinberg::Vst::AudioBusBuffers> busOutputs_;
    Vst3ParameterChanges changesIn_;
    Vst3ParameterChanges changesOut_;
    Vst3EventList eventsIn_;
    Vst3EventList eventsOut_;
    int64_t steadyTime_ = 0;
};

} // namespace pluginhost
