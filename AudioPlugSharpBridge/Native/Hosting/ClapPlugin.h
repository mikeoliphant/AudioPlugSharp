// ClapPlugin.h - one CLAP plugin instance behind the plugin ABI.
#pragma once

#include "HostedPlugin.h"

#include <clap/clap.h>

#include <unordered_map>

namespace pluginhost {

class ClapModule;

class ClapPlugin : public HostedPlugin {
public:
    ClapPlugin(PluginHost& owner, std::shared_ptr<ClapModule> module, const aps_host_api& host);
    ~ClapPlugin() override;

    bool initialize(const std::string& id, std::string& error);

private:
    struct Param {
        clap_id id = 0;
        void* cookie = nullptr;
        uint32_t flags = 0;
        std::string name;
        double min = 0;
        double max = 1;
        double defaultValue = 0;
        uint32_t steps = 0; // as in the ABI: 0 for a continuous parameter

        double toPlain(double normalized) const;
        double toNormalized(double plain) const;
    };

    union Event {
        clap_event_header_t header;
        clap_event_note_t note;
        clap_event_note_expression_t expression;
        clap_event_param_value_t param;
        clap_event_midi_t midi;
    };

    struct HostThunks; // the CLAP host's functions

    // ---- HostedPlugin ----
    void getInfo(aps_plugin_info& info) const override;
    uint32_t paramCount() const override { return static_cast<uint32_t>(params_.size()); }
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
    bool hasGui() const override { return guiExt_ != nullptr; }
    bool createGuiObject() override;
    void destroyGuiObject() override;
    bool attachGui(intptr_t window) override;
    void detachGui() override;
    void setGuiScale(double scale) override;
    bool canResizeGui() const override;
    bool getGuiSize(uint32_t& width, uint32_t& height) const override;
    void setGuiSize(uint32_t width, uint32_t height) override;

    // ---- helpers ----
    void readParams();
    void paramsChanged(clap_param_rescan_flags flags);
    void readPorts();
    void reportGaps();
    std::vector<clap_audio_buffer_t> clapBuffers(PortBuffers& ports) const;
    void addPendingValues();
    void addEvent(const aps_audio_event& event);
    Event* newEvent(uint32_t size, uint16_t type, uint32_t time);
    void addParamEvent(uint32_t index, double normalized, uint32_t time);
    bool handleOutput(const clap_event_header_t& header);

    std::shared_ptr<ClapModule> module_;
    clap_host_t clapHost_{};

    const clap_plugin_t* plugin_ = nullptr;
    const clap_plugin_params_t* paramsExt_ = nullptr;
    const clap_plugin_state_t* stateExt_ = nullptr;
    const clap_plugin_latency_t* latencyExt_ = nullptr;
    const clap_plugin_gui_t* guiExt_ = nullptr; // null too when the editor can't be shown on this platform

    std::vector<Param> params_;
    std::unordered_map<clap_id, uint32_t> paramIndices_;
    std::unique_ptr<PendingValue[]> pending_; // set by the host
    std::atomic<bool> anyPending_{false};
    uint32_t noteDialects_ = 0;

    // Audio thread
    bool clapProcessing_ = false; // or the main thread while the host isn't active
    std::vector<clap_audio_buffer_t> clapInputs_;
    std::vector<clap_audio_buffer_t> clapOutputs_;
    std::vector<Event> events_;
    uint32_t numEvents_ = 0;
    int64_t steadyTime_ = 0;
    aps_process_data* current_ = nullptr;
    clap_input_events_t eventsIn_{};
    clap_output_events_t eventsOut_{};

    // Requests, from any thread
    std::atomic<bool> callbackRequested_{false};
    std::atomic<bool> flushRequested_{false};
};

} // namespace pluginhost
