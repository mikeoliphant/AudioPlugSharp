#include "Vst3Module.h"

#include "Vst3HostObjects.h"
#include "Vst3Plugin.h"

#include "pluginterfaces/vst/ivstaudioprocessor.h"

#include <algorithm>

namespace fs = std::filesystem;
using namespace Steinberg;

namespace pluginhost {
namespace {

#ifdef _WIN32
#if defined(_M_ARM64)
constexpr const char* kArchFolder = "arm64-win";
#else
constexpr const char* kArchFolder = "x86_64-win";
#endif
constexpr const char* kSuffix = ".vst3";
constexpr const char* kEntry = "InitDll";
constexpr const char* kExit = "ExitDll";
#else
#if defined(__aarch64__)
constexpr const char* kArchFolder = "aarch64-linux";
#else
constexpr const char* kArchFolder = "x86_64-linux";
#endif
constexpr const char* kSuffix = ".so";
constexpr const char* kEntry = "ModuleEntry";
constexpr const char* kExit = "ModuleExit";
#endif

bool enterModule(void* library) {
#ifdef _WIN32
    const auto entry = reinterpret_cast<bool(PLUGIN_API*)()>(findSymbol(library, kEntry));

    return !entry || entry(); // optional on Windows
#else
    const auto entry = reinterpret_cast<bool (*)(void*)>(findSymbol(library, kEntry));

    return entry && entry(library);
#endif
}

// Fixed-size text, not always terminated
template <size_t N>
std::string text(const char8 (&in)[N]) {
    return aps::detail::readFixed(in, N);
}

std::string idText(const FUID& id) {
    char8 text[33] = {};
    id.toString(text);

    return text;
}

} // namespace

std::shared_ptr<Vst3Module> Vst3Module::load(const fs::path& path, std::string& error) {
    std::error_code ignored;
    fs::path binary = path;

    if (fs::is_directory(path, ignored)) {
        binary = path / "Contents" / kArchFolder / path.stem();
        binary += kSuffix;
    }

    void* library = loadLibrary(binary, error);

    if (!library) return nullptr;

    const auto getFactory = reinterpret_cast<IPluginFactory*(PLUGIN_API*)()>(findSymbol(library, "GetPluginFactory"));

    if (!getFactory) {
        error = "no GetPluginFactory in the file";

        return nullptr;
    }

    if (!enterModule(library)) {
        error = "the module's entry function failed";

        return nullptr;
    }

    std::shared_ptr<Vst3Module> module(new Vst3Module(path));
    module->library_ = library; // from here on the destructor calls the exit function
    module->factory_ = owned(getFactory());

    if (!module->factory_) {
        error = "the module has no plugin factory";

        return nullptr;
    }

    module->readClasses();

    return module;
}

Vst3Module::~Vst3Module() {
    factory_ = nullptr;

    if (!library_) return;

    if (const auto exit = reinterpret_cast<bool(PLUGIN_API*)()>(findSymbol(library_, kExit))) exit();
}

void Vst3Module::readClasses() {
    FUnknownPtr<IPluginFactory2> factory2(factory_.get());
    FUnknownPtr<IPluginFactory3> factory3(factory_.get());

    if (factory3) factory3->setHostContext(owned(new Vst3HostContext("PluginHost"))->unknown());

    PFactoryInfo factoryInfo{};
    factory_->getFactoryInfo(&factoryInfo);

    for (int32 i = 0; i < factory_->countClasses(); ++i) {
        PClassInfo info{};

        if (factory_->getClassInfo(i, &info) != kResultOk || text(info.category) != kVstAudioEffectClass) continue;

        Vst3Class found;
        found.id = FUID::fromTUID(info.cid);
        found.name = text(info.name);

        PClassInfo2 info2{};

        if (factory2 && factory2->getClassInfo2(i, &info2) == kResultOk) {
            found.vendor = text(info2.vendor);
            found.version = text(info2.version);
            found.category = text(info2.subCategories);
        }

        PClassInfoW infoW{};

        if (factory3 && factory3->getClassInfoUnicode(i, &infoW) == kResultOk) found.name = utf8From(infoW.name);
        if (found.vendor.empty()) found.vendor = text(factoryInfo.vendor);

        classes_.push_back(std::move(found));
    }
}

std::vector<PluginDescriptor> Vst3Module::listPlugins() const {
    std::vector<PluginDescriptor> result;

    for (const Vst3Class& found : classes_) result.push_back({idText(found.id), found.name, found.vendor, found.version});

    return result;
}

std::unique_ptr<HostedPlugin> Vst3Module::createPlugin(PluginHost& owner, const std::string& id, const aps_host_api& host,
                                                       std::string& error) {
    const auto found =
        std::find_if(classes_.begin(), classes_.end(), [&](const Vst3Class& entry) { return idText(entry.id) == id; });

    if (found == classes_.end()) {
        error = "no plugin with the id " + id;

        return nullptr;
    }

    auto plugin = std::make_unique<Vst3Plugin>(owner, std::static_pointer_cast<Vst3Module>(shared_from_this()), *found, host);

    if (!plugin->initialize(error)) return nullptr;

    return plugin;
}

} // namespace pluginhost
