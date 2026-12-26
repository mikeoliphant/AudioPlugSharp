#include "ClapModule.h"

#include "ClapPlugin.h"

namespace fs = std::filesystem;

namespace pluginhost {
namespace {

std::string orEmpty(const char* text) { return text ? text : ""; }

} // namespace

std::shared_ptr<ClapModule> ClapModule::load(const fs::path& path, std::string& error) {
    void* library = loadLibrary(path, error);

    if (!library) return nullptr;

    const auto* entry = static_cast<const clap_plugin_entry_t*>(findSymbol(library, "clap_entry"));

    if (!entry) {
        error = "no clap_entry in the file";

        return nullptr;
    }

    if (!clap_version_is_compatible(entry->clap_version)) {
        error = "incompatible CLAP version";

        return nullptr;
    }

    const auto pathText = path.u8string(); // CLAP paths are UTF-8

    if (!entry->init(reinterpret_cast<const char*>(pathText.c_str()))) {
        error = "the module's init failed";

        return nullptr;
    }

    std::shared_ptr<ClapModule> module(new ClapModule(path));
    module->entry_ = entry; // from here on the destructor calls deinit
    module->factory_ = static_cast<const clap_plugin_factory_t*>(entry->get_factory(CLAP_PLUGIN_FACTORY_ID));

    if (!module->factory_) {
        error = "the module has no plugin factory";

        return nullptr;
    }

    return module;
}

ClapModule::~ClapModule() {
    if (entry_) entry_->deinit();
}

std::vector<PluginDescriptor> ClapModule::listPlugins() const {
    std::vector<PluginDescriptor> result;
    const uint32_t count = factory_->get_plugin_count(factory_);

    for (uint32_t i = 0; i < count; ++i) {
        const auto* descriptor = factory_->get_plugin_descriptor(factory_, i);

        if (!descriptor || !descriptor->id) continue;

        result.push_back({descriptor->id, orEmpty(descriptor->name), orEmpty(descriptor->vendor),
                          orEmpty(descriptor->version)});
    }

    return result;
}

std::unique_ptr<HostedPlugin> ClapModule::createPlugin(PluginHost& owner, const std::string& id, const aps_host_api& host,
                                                       std::string& error) {
    auto plugin = std::make_unique<ClapPlugin>(owner, std::static_pointer_cast<ClapModule>(shared_from_this()), host);

    if (!plugin->initialize(id, error)) return nullptr;

    return plugin;
}

} // namespace pluginhost
