// PluginHost.h - loads CLAP and VST3 plugins and presents them through AudioPlugSharp's plugin ABI (aps_plugin_api).
#pragma once

#include "aps/generated/abi.hpp"

#include <filesystem>
#include <memory>
#include <string>
#include <vector>

namespace pluginhost {

class HostedPlugin;
class PluginModule;

struct PluginDescriptor {
    std::string id;
    std::string name;
    std::string vendor;
    std::string version;
};

// Loads plugins, and has their main-thread work. The thread that creates it is its plugins' main thread, and the only one
// that may use it. It must outlive its plugins. A process may have several: a file is still loaded only once.
class PluginHost {
public:
    PluginHost();
    ~PluginHost();
    PluginHost(const PluginHost&) = delete;
    PluginHost& operator=(const PluginHost&) = delete;

    // The plugins in a file. Runs the plugin's code. Empty, with `error` set, when it can't be loaded.
    std::vector<PluginDescriptor> listPlugins(const std::filesystem::path& file, std::string& error);

    // `host` is copied, but what its ctx points to must outlive the plugin.
    std::unique_ptr<aps::PluginApi> createPlugin(const std::filesystem::path& file, const std::string& id,
                                                 const aps_host_api& host, std::string& error);

    // The same as a bare table, which the caller ends with its destroy(). An empty id: the file's first plugin.
    bool createPlugin(const std::filesystem::path& file, const std::string& id, const aps_host_api& host,
                      aps_plugin_api& plugin, std::string& error);

    // Does the work plugins asked for, and reports their edits to their hosts. Call it regularly (30-60 times a second).
    void runMainThread();

private:
    friend class HostedPlugin;

    std::shared_ptr<PluginModule> module(const std::filesystem::path& file, std::string& error);
    void remove(HostedPlugin* plugin);

    std::vector<std::shared_ptr<PluginModule>> modules_;
    std::vector<HostedPlugin*> plugins_;
};

} // namespace pluginhost
