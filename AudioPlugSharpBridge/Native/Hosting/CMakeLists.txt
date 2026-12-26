# Hosting plugins: loads third-party CLAP and VST3 plugins and presents them through the plugin ABI (aps_plugin_api), the
# same table the adapters use from the other side. Included from ../CMakeLists.txt after Clap/ and Vst3/, which fetch the
# formats' headers. It needs only the ABI's headers: no .NET, and nothing of aps_native_core.

FetchContent_GetProperties(clap)
FetchContent_GetProperties(vst3_pluginterfaces) # in a folder named "pluginterfaces": the include path is its parent
get_filename_component(_vst3_root "${vst3_pluginterfaces_SOURCE_DIR}" DIRECTORY)

add_library(aps_hosting STATIC
    ClapModule.cpp
    ClapModule.h
    ClapPlugin.cpp
    ClapPlugin.h
    HostedPlugin.cpp
    HostedPlugin.h
    PluginHost.cpp
    PluginHost.h
    PluginModule.cpp
    PluginModule.h
    Vst3HostObjects.cpp
    Vst3HostObjects.h
    Vst3Ids.cpp
    Vst3Module.cpp
    Vst3Module.h
    Vst3Plugin.cpp
    Vst3Plugin.h
    "${_vst3_root}/pluginterfaces/base/funknown.cpp")
target_include_directories(aps_hosting PUBLIC "${CMAKE_CURRENT_SOURCE_DIR}" ../Include
                                       PRIVATE "${clap_SOURCE_DIR}/include" "${_vst3_root}")
target_link_libraries(aps_hosting PUBLIC Threads::Threads ${CMAKE_DL_LIBS})
add_dependencies(aps_hosting managed) # the managed build regenerates the ABI headers
if(WIN32)
    target_link_libraries(aps_hosting PUBLIC ole32) # funknown.cpp: CoCreateGuid
endif()
aps_warnings(aps_hosting)
if(MSVC) # the SDK file uses sprintf/strcpy/sscanf
    set_source_files_properties("${_vst3_root}/pluginterfaces/base/funknown.cpp" PROPERTIES COMPILE_DEFINITIONS _CRT_SECURE_NO_WARNINGS)
endif()

# The library's C API (CApi.cpp), for AudioPlugSharpHosting (C#)
add_library(AudioPlugSharpHostingNative SHARED CApi.cpp)
target_link_libraries(AudioPlugSharpHostingNative PRIVATE aps_hosting)
set_target_properties(AudioPlugSharpHostingNative PROPERTIES PREFIX ""
    RUNTIME_OUTPUT_DIRECTORY "${APS_OUT}" LIBRARY_OUTPUT_DIRECTORY "${APS_OUT}")
if(UNIX AND NOT APPLE)
    # As the adapters: no dependency on, or symbols in common with, another C++ runtime in the process
    target_link_options(AudioPlugSharpHostingNative PRIVATE -static-libstdc++ -static-libgcc "LINKER:--exclude-libs,ALL"
        "LINKER:--version-script=${CMAKE_CURRENT_SOURCE_DIR}/exports.map")
    set_property(TARGET AudioPlugSharpHostingNative APPEND PROPERTY LINK_DEPENDS "${CMAKE_CURRENT_SOURCE_DIR}/exports.map")
endif()
aps_warnings(AudioPlugSharpHostingNative)

# Tries plugins through the plugin ABI only: by default the example bundles, so the adapters and the hosting test each other
add_executable(HostTool "${APS_BRIDGE_DIR}/Tests/HostTool/HostTool.cpp")
target_link_libraries(HostTool PRIVATE aps_hosting)
set_target_properties(HostTool PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${APS_OUT}")
aps_warnings(HostTool)

# Staged for AudioPlugSharpHosting's project. Not with the adapters: AudioPlugSharpBridge's package has all of that folder.
set(_stage "${APS_ROOT_DIR}/AudioPlugSharpHosting/bin/native/${APS_RID}")
add_custom_target(stage_hosting ALL
    COMMAND "${CMAKE_COMMAND}" -E make_directory "${_stage}"
    COMMAND "${CMAKE_COMMAND}" -E copy_if_different "$<TARGET_FILE:AudioPlugSharpHostingNative>" "${_stage}"
    DEPENDS AudioPlugSharpHostingNative
    COMMENT "Staging the hosting library in ${_stage}"
    VERBATIM)
