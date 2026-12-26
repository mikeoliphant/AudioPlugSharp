// PluginModule.h - one loaded plugin file, of either format.
#pragma once

#include "HostedPlugin.h"
#include "PluginHost.h"

#include <filesystem>
#include <memory>
#include <string>
#include <vector>

namespace pluginhost {

class PluginModule : public std::enable_shared_from_this<PluginModule> {
public:
    // By the file's extension: .vst3, else CLAP
    static std::shared_ptr<PluginModule> load(const std::filesystem::path& path, std::string& error);
    virtual ~PluginModule() = default;
    PluginModule(const PluginModule&) = delete;
    PluginModule& operator=(const PluginModule&) = delete;

    virtual std::vector<PluginDescriptor> listPlugins() const = 0;
    virtual std::unique_ptr<HostedPlugin> createPlugin(PluginHost& owner, const std::string& id, const aps_host_api& host,
                                                       std::string& error) = 0;

    const std::filesystem::path& path() const { return path_; }

protected:
    explicit PluginModule(std::filesystem::path path) : path_(std::move(path)) {}

private:
    std::filesystem::path path_;
};

// The loaded library. It stays loaded for the life of the process: some plugins (AudioPlugSharp's, for one) start a runtime
// that can't be unloaded.
void* loadLibrary(const std::filesystem::path& path, std::string& error);
void* findSymbol(void* library, const char* name);

} // namespace pluginhost
