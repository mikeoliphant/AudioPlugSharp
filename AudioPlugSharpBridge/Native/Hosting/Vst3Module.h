// Vst3Module.h - one loaded .vst3: a bundle folder, or a single file as older Windows plugins have.
#pragma once

#include "PluginModule.h"

#include "pluginterfaces/base/ipluginbase.h"
#include "pluginterfaces/base/smartpointer.h"

namespace pluginhost {

struct Vst3Class {
    Steinberg::FUID id;
    std::string name;
    std::string vendor;
    std::string version;
    std::string category; // "Fx|Delay"
};

class Vst3Module : public PluginModule {
public:
    static std::shared_ptr<Vst3Module> load(const std::filesystem::path& path, std::string& error);
    ~Vst3Module() override;

    std::vector<PluginDescriptor> listPlugins() const override;
    std::unique_ptr<HostedPlugin> createPlugin(PluginHost& owner, const std::string& id, const aps_host_api& host,
                                               std::string& error) override;

    Steinberg::IPluginFactory* factory() const { return factory_; }

private:
    using PluginModule::PluginModule;

    void readClasses();

    void* library_ = nullptr;
    Steinberg::IPtr<Steinberg::IPluginFactory> factory_;
    std::vector<Vst3Class> classes_; // the audio plugins
};

} // namespace pluginhost
