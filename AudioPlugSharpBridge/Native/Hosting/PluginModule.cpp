#include "PluginModule.h"

#include "ClapModule.h"
#include "Vst3Module.h"

#ifdef _WIN32
#define NOMINMAX
#include <windows.h>
#else
#include <dlfcn.h>
#endif

namespace fs = std::filesystem;

namespace pluginhost {

std::shared_ptr<PluginModule> PluginModule::load(const fs::path& path, std::string& error) {
    if (path.extension() == ".vst3") return Vst3Module::load(path, error);

    return ClapModule::load(path, error);
}

void* loadLibrary(const fs::path& path, std::string& error) {
#ifdef _WIN32
    HMODULE library = LoadLibraryExW(path.c_str(), nullptr, LOAD_WITH_ALTERED_SEARCH_PATH);

    if (!library) error = "could not load the file (error " + std::to_string(GetLastError()) + ")";
#else
    void* library = dlopen(path.c_str(), RTLD_NOW | RTLD_LOCAL);

    if (!library) {
        const char* message = dlerror();
        error = std::string("could not load the file: ") + (message ? message : "unknown error");
    }
#endif

    return library;
}

void* findSymbol(void* library, const char* name) {
#ifdef _WIN32
    return reinterpret_cast<void*>(GetProcAddress(static_cast<HMODULE>(library), name));
#else
    return dlsym(library, name);
#endif
}

} // namespace pluginhost
