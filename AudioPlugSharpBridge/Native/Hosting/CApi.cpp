// CApi.cpp - PluginHost for other languages: a few C functions, and AudioPlugSharp's plugin ABI for the plugins.
// Everything is called on the thread that created the host.
#include "PluginHost.h"

#include <exception>

#ifdef _WIN32
#define PH_EXPORT extern "C" __declspec(dllexport)
#else
#define PH_EXPORT extern "C" __attribute__((visibility("default")))
#endif

namespace {

std::filesystem::path pathFrom(const char* utf8) { return std::filesystem::path(std::u8string(reinterpret_cast<const char8_t*>(utf8))); }

void writeText(const std::string& text, char* out, uint32_t capacity) {
    if (out && capacity > 0) aps::detail::writeFixed(text, out, capacity);
}

} // namespace

PH_EXPORT pluginhost::PluginHost* ph_create_host() noexcept {
    try {
        return new pluginhost::PluginHost();
    } catch (...) {
        return nullptr;
    }
}

// After its plugins
PH_EXPORT void ph_destroy_host(pluginhost::PluginHost* host) noexcept { delete host; }

PH_EXPORT void ph_run_main_thread(pluginhost::PluginHost* host) noexcept {
    try {
        host->runMainThread();
    } catch (...) {
        // out of memory; the work is done at a later call
    }
}

// Fills `plugin`, which the caller ends with its destroy(). Without an id, the file's first plugin. Text is UTF-8.
PH_EXPORT aps_result ph_create_plugin(pluginhost::PluginHost* host, const char* file, const char* id,
                                      const aps_host_api* pluginHostApi, aps_plugin_api* plugin, char* error,
                                      uint32_t errorCapacity) noexcept {
    if (!host || !file || !pluginHostApi || !plugin) return APS_INVALID_ARGUMENT;

    try {
        std::string message;

        if (host->createPlugin(pathFrom(file), id ? id : "", *pluginHostApi, *plugin, message)) return APS_OK;

        writeText(message, error, errorCapacity);

        return APS_ERROR;
    } catch (const std::exception& e) {
        writeText(e.what(), error, errorCapacity);

        return APS_EXCEPTION;
    }
}
