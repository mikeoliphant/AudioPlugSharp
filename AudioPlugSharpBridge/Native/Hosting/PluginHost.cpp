#include "PluginHost.h"

#include "PluginModule.h"

#include <algorithm>
#include <mutex>

namespace fs = std::filesystem;

namespace pluginhost {

PluginHost::PluginHost() = default;
PluginHost::~PluginHost() = default;

std::shared_ptr<PluginModule> PluginHost::module(const fs::path& file, std::string& error) {
    std::error_code ignored;
    fs::path path = fs::weakly_canonical(file, ignored);

    if (path.empty()) path = fs::absolute(file, ignored);

    for (const auto& loaded : modules_) {
        if (loaded->path() == path) return loaded;
    }

    // Other hosts' modules: a plugin file's entry and exit functions may be called once
    static std::mutex mutex;
    static std::vector<std::weak_ptr<PluginModule>> processModules;

    const std::lock_guard lock(mutex);

    std::shared_ptr<PluginModule> found;

    for (const auto& known : processModules) {
        const auto loaded = known.lock();

        if (loaded && loaded->path() == path) found = loaded;
    }

    if (!found) {
        found = PluginModule::load(path, error);

        std::erase_if(processModules, [](const auto& known) { return known.expired(); });

        if (found) processModules.push_back(found);
    }

    if (found) modules_.push_back(found);

    return found;
}

std::vector<PluginDescriptor> PluginHost::listPlugins(const fs::path& file, std::string& error) {
    const auto loaded = module(file, error);

    if (!loaded) return {};

    auto result = loaded->listPlugins();

    if (result.empty()) error = "no plugins in the file";

    return result;
}

std::unique_ptr<aps::PluginApi> PluginHost::createPlugin(const fs::path& file, const std::string& id,
                                                         const aps_host_api& host, std::string& error) {
    aps_plugin_api table{};

    if (!createPlugin(file, id, host, table, error)) return nullptr;

    return std::make_unique<aps::PluginApi>(table);
}

bool PluginHost::createPlugin(const fs::path& file, const std::string& id, const aps_host_api& host,
                              aps_plugin_api& result, std::string& error) {
    if (host.abi_version != APS_ABI_VERSION) {
        error = "the host's ABI version doesn't match";

        return false;
    }

    auto loaded = module(file, error);

    if (!loaded) return false;

    std::string pluginId = id;

    if (pluginId.empty()) {
        const auto plugins = listPlugins(file, error);

        if (plugins.empty()) return false;

        pluginId = plugins[0].id;
    }

    auto plugin = loaded->createPlugin(*this, pluginId, host, error);

    if (!plugin) return false;

    plugins_.push_back(plugin.get());

    // The table's destroy() deletes the plugin
    result = plugin.release()->table();

    return true;
}

void PluginHost::runMainThread() {
    // Over a copy: a host's callback may create or destroy plugins
    const auto plugins = plugins_;

    for (HostedPlugin* plugin : plugins) {
        if (std::find(plugins_.begin(), plugins_.end(), plugin) != plugins_.end()) plugin->runMainThread();
    }
}

void PluginHost::remove(HostedPlugin* plugin) { std::erase(plugins_, plugin); }

} // namespace pluginhost
