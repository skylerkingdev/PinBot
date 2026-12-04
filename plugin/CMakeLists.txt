# PinBot bridge plugin for Visual Pinball X 10.9 (GPLv3+, see LICENSE in this folder; PinBot itself is MIT).
# Built by publish.ps1 and embedded in pinbot.exe, which installs it into each VPX 10.9 it finds.
#   cmake -S plugin -B plugin/build -A x64
#   cmake --build plugin/build --config Release      ->  plugin/build/pinbot/{plugin.cfg, plugin-pinbot64.dll}
# vpx/plugins/*.h are VPX's plugin API headers (GPLv3+), unchanged from vpinball 3c345b007db38932b95e2bc36f8ebb2f8da57f56.
cmake_minimum_required(VERSION 3.20)
project(pinbot-vpx-plugin CXX)

if(NOT WIN32 OR NOT CMAKE_SIZEOF_VOID_P EQUAL 8)
   message(FATAL_ERROR "The PinBot plugin is built for 64-bit Windows only")
endif()

set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)

set(OUT_DIR "${CMAKE_BINARY_DIR}/pinbot")
add_library(PinBotPlugin MODULE PinBotPlugin.cpp)
target_include_directories(PinBotPlugin PRIVATE "${CMAKE_CURRENT_SOURCE_DIR}/vpx")
target_compile_definitions(PinBotPlugin PRIVATE UNICODE _UNICODE WIN32_LEAN_AND_MEAN NOMINMAX)
target_link_libraries(PinBotPlugin PRIVATE shell32 ole32)
if(MSVC)
   # static CRT like VPX's own plugins: no runtime dependency on the VPin
   set_target_properties(PinBotPlugin PROPERTIES MSVC_RUNTIME_LIBRARY "MultiThreaded$<$<CONFIG:Debug>:Debug>")
   target_compile_options(PinBotPlugin PRIVATE /W4 /WX /wd4201 /permissive- /Zc:__cplusplus /utf-8) # C4201: VPX headers use anonymous unions
endif()
set_target_properties(PinBotPlugin PROPERTIES
   PREFIX ""
   OUTPUT_NAME "plugin-pinbot64"
   LIBRARY_OUTPUT_DIRECTORY "${OUT_DIR}"
   LIBRARY_OUTPUT_DIRECTORY_DEBUG "${OUT_DIR}"
   LIBRARY_OUTPUT_DIRECTORY_RELEASE "${OUT_DIR}")
add_custom_command(TARGET PinBotPlugin POST_BUILD
   COMMAND "${CMAKE_COMMAND}" -E copy "${CMAKE_CURRENT_SOURCE_DIR}/plugin.cfg" "${OUT_DIR}/plugin.cfg")
