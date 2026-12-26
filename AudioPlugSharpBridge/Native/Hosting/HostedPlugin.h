// HostedPlugin.h - a loaded plugin instance behind the plugin ABI: what the plugin formats share. It fills the
// aps_plugin_api table, checks the calls, and has the parts that don't depend on the format: buffers, edits, state's two
// calls, the editor's size and scale, logging. ClapPlugin and Vst3Plugin do the rest.
//
// Threads: the ABI's main-thread members are called on PluginHost's thread, process() on any one thread at a time.
#pragma once

#include "aps/generated/abi.hpp"

#include <array>
#include <atomic>
#include <cstdint>
#include <memory>
#include <string>
#include <thread>
#include <vector>

namespace pluginhost {

class PluginHost;

template <size_t N>
void copyText(const char* text, char (&out)[N]) {
    aps::detail::writeFixed(text ? text : "", out, N);
}

class HostedPlugin {
public:
    virtual ~HostedPlugin() = default; // the format's destructor ends the editor and the processing
    HostedPlugin(const HostedPlugin&) = delete;
    HostedPlugin& operator=(const HostedPlugin&) = delete;

    aps_plugin_api table();

    void runMainThread();

protected:
    HostedPlugin(PluginHost& owner, const aps_host_api& host);

    struct Port {
        std::string name;
        uint32_t channels = 0;
        bool isMain = true;
        int32_t inPlaceInput = -1; // outputs: the input that may share its buffers
    };

    // The buffers given to the plugin, for one direction: per port, its channels
    struct PortBuffers {
        std::vector<std::vector<void*>> channels;
        std::vector<std::vector<std::vector<double>>> scratch; // used as floats too

        void prepare(const std::vector<Port>& ports, uint32_t maxFrames);
    };

    // A value for the plugin that it hasn't been given yet
    struct PendingValue {
        std::atomic<bool> isSet{false};
        std::atomic<double> normalized{0};
    };

    struct Edit {
        enum class Kind { Begin, Value, End } kind;
        uint32_t index;
        double normalized;
    };

    // ---- the format's part of the ABI. Indices and arguments are checked before. ----
    virtual void getInfo(aps_plugin_info& info) const = 0; // all but the formats and ports
    virtual uint32_t paramCount() const = 0;
    virtual void getParamInfo(uint32_t index, aps_param_info& info) const = 0;
    virtual double getParam(uint32_t index) const = 0;
    virtual void setParam(uint32_t index, double normalized) = 0;
    virtual aps_result formatParam(uint32_t index, double normalized, aps_param_text& text) const = 0;
    virtual bool parseParam(uint32_t index, const char* text, double& normalized) const = 0;
    virtual uint32_t latency() const = 0; // while active
    virtual aps_result writeState(std::vector<uint8_t>& state) = 0;
    virtual aps_result readState(const uint8_t* data, uint32_t count) = 0;

    // With sampleRate_, maxFrames_, format_ and the buffers set
    virtual bool startPlugin() = 0;
    virtual void stopPlugin() = 0;

    // Gives an active plugin its events; without audio when there are no frames
    virtual aps_result processBlock(aps_process_data& data) = 0;

    // Gives the plugin the values it hasn't had yet. Main thread, only while the host isn't processing.
    virtual void flushParams() = 0;

    virtual void doMainThreadWork() = 0;

    // ---- the editor, in window pixels. hasGui() is asked once; the others only if it's true. ----
    virtual bool hasGui() const = 0;
    virtual bool createGuiObject() = 0; // after this its size is known
    virtual void destroyGuiObject() = 0;
    virtual bool attachGui(intptr_t window) = 0;
    virtual void detachGui() = 0;
    virtual void setGuiScale(double scale) = 0;
    virtual bool canResizeGui() const = 0;
    virtual bool getGuiSize(uint32_t& width, uint32_t& height) const = 0;
    virtual void setGuiSize(uint32_t width, uint32_t height) = 0;

    // ---- for the formats ----
    bool activate();
    void deactivate();
    void destroyGui();
    bool requestResize(uint32_t width, uint32_t height); // pixels. Any thread.
    void mapBuffers(const aps_process_data& data);
    size_t sampleSize() const { return format_ == APS_SAMPLE_FORMAT_FLOAT64 ? sizeof(double) : sizeof(float); }
    void pushEdit(const Edit& edit); // from one thread at a time
    bool pushOutput(aps_process_data& data, const aps_audio_event& event);
    void log(aps_log_level level, const char* message); // any thread
    void logGap(const std::string& message);
    void logGapCount(uint32_t count, const char* what); // nothing for 0
    void logPortGaps();
    bool isMainThread() const;

    std::string hostName_;

    std::vector<Port> inputs_;
    std::vector<Port> outputs_;
    bool supports64_ = false;

    double sampleRate_ = 0;
    uint32_t maxFrames_ = 0;
    aps_sample_format format_ = APS_SAMPLE_FORMAT_FLOAT32;
    bool active_ = false;     // main thread: the plugin is. The ABI's latency is known after SetupProcessing, the formats'
                              // only while active: so SetupProcessing activates.
    bool hostActive_ = false; // main thread: between the ABI's SetActive(true) and SetActive(false)

    PortBuffers inputBuffers_;
    PortBuffers outputBuffers_;

    std::atomic<bool> latencyChanged_{false};   // for the host, while active. Any thread.
    std::atomic<bool> restartRequested_{false};
    std::atomic<uint32_t> paramChanges_{0}; // aps_param_changes, for the host. Any thread.
    std::atomic<bool> stateChanged_{false};  // for the host. Any thread.
    std::atomic<uint32_t> eventsDropped_{0};

    bool guiOpen_ = false;

private:
    struct LogMessage {
        aps_log_level level;
        char text[256];
    };

    struct Thunks;

    aps_result setupProcessing(double sampleRate, uint32_t maxFrames, aps_sample_format format);
    aps_result setActive(bool active);
    aps_result saveState(uint8_t* buffer, uint32_t capacity, uint32_t& count);
    aps_result process(aps_process_data& data);
    void getEditorInfo(aps_editor_info& info);
    aps_result openEditor(intptr_t window, aps_editor_window_type windowType, double scale);
    void closeEditor();
    bool setEditorSize(uint32_t width, uint32_t height);
    void setEditorScale(double scale);

    bool createGui();
    void readGuiSize();
    bool isOutputOf(const void* input, const aps_process_data& data, uint32_t inputPort, uint32_t channel) const;
    void reportEdits();
    void reportRestart();
    void reportMessages();

    PluginHost& owner_;
    aps_host_api host_{};
    const std::thread::id mainThread_;

    // From the thread that has the plugin's edits to the main thread
    std::array<Edit, 4096> edits_{};
    std::atomic<uint32_t> editsWritten_{0};
    std::atomic<uint32_t> editsRead_{0};
    std::vector<bool> inGesture_; // main thread

    // Log messages from other threads than the main one
    std::array<LogMessage, 32> messages_{};
    uint32_t numMessages_ = 0;
    std::atomic_flag messagesLock_ = ATOMIC_FLAG_INIT;

    // The editor's size is in the ABI's logical units, and kept while the gui doesn't exist
    bool guiCreated_ = false;
    bool guiResizable_ = false;
    double guiScale_ = 1;
    uint32_t guiWidth_ = 0;
    uint32_t guiHeight_ = 0;

    std::vector<uint8_t> savedState_; // between SaveState's size query and its second call
    bool hasSavedState_ = false;
};

} // namespace pluginhost
