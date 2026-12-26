// ClapModule.h - one loaded .clap file.
#pragma once

#include "PluginModule.h"

#include <clap/clap.h>

namespace pluginhost {

class ClapModule : public PluginModule {
public:
    static std::shared_ptr<ClapModule> load(const std::filesystem::path& path, std::string& error);
    ~ClapModule() override;

    std::vector<PluginDescriptor> listPlugins() const override;
    std::unique_ptr<HostedPlugin> createPlugin(PluginHost& owner, const std::string& id, const aps_host_api& host,
                                               std::string& error) override;

    const clap_plugin_factory_t* factory() const { return factory_; }

private:
    using PluginModule::PluginModule;

    const clap_plugin_entry_t* entry_ = nullptr;
    const clap_plugin_factory_t* factory_ = nullptr;
};

} // namespace pluginhost
