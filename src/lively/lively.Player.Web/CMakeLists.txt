cmake_minimum_required(VERSION 3.21)

project(lively-player-web VERSION 0.1.0 LANGUAGES CXX)

if(NOT CMAKE_BUILD_TYPE AND NOT CMAKE_CONFIGURATION_TYPES)
    set(CMAKE_BUILD_TYPE Release CACHE STRING "Build type" FORCE)
endif()

set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_CXX_EXTENSIONS OFF)

find_package(Qt6 6.8 REQUIRED COMPONENTS Core Gui Qml Quick WebEngineCore WebEngineQuick)
find_package(LayerShellQt 6.0 REQUIRED)
find_package(PkgConfig REQUIRED)
pkg_check_modules(WaylandClient REQUIRED IMPORTED_TARGET wayland-client)

qt_standard_project_setup(REQUIRES 6.8)
include(GNUInstallDirs)

option(LIVELY_WEB_TESTS "Build the unit tests" ON)
option(LIVELY_WEB_AUDIO "Audio data for visualizers through PipeWire" ON)

# Warnings and the Qt string rules of every target here.
function(lively_web_target_options target)
    target_compile_definitions(${target} PRIVATE
        QT_NO_CAST_FROM_ASCII
        QT_NO_URL_CAST_FROM_STRING
    )
    target_compile_options(${target} PRIVATE -Wall -Wextra)
endfunction()

# The Qt Core-only code shared by the player and the unit tests.
qt_add_library(lively-player-web-core STATIC
    AudioSpectrum.h AudioSpectrum.cpp
    LivelyProperties.h LivelyProperties.cpp
    Options.h Options.cpp
    PageScript.h PageScript.cpp
    Protocol.h Protocol.cpp
    SpanLayout.h SpanLayout.cpp
)
target_include_directories(lively-player-web-core PUBLIC ${CMAKE_CURRENT_SOURCE_DIR})
target_link_libraries(lively-player-web-core PUBLIC Qt6::Core)
lively_web_target_options(lively-player-web-core)

qt_add_executable(lively-player-web
    main.cpp
    ConsoleLimiter.h ConsoleLimiter.cpp
    LayerSurface.h LayerSurface.cpp
    PlayerLog.h PlayerLog.cpp
    PosixInput.h PosixInput.cpp
    Screenshot.h Screenshot.cpp
    SliceInput.h SliceInput.cpp
    SliceItem.h SliceItem.cpp
    SpanSurface.h SpanSurface.cpp
    WaylandProbe.h WaylandProbe.cpp
)

qt_add_qml_module(lively-player-web
    URI LivelyPlayerWeb
    VERSION 1.0
    QML_FILES Wallpaper.qml WallpaperView.qml
    SOURCES Player.h Player.cpp
)

lively_web_target_options(lively-player-web)

# Audio data for livelyAudioListener is optional: without libpipewire-0.3 the player builds with a stub capture
# that reports itself unavailable. lively.Player.Web.proj looks for the "lively-player-web audio: missing" line in
# the configure log (a STATUS line, as CMake wraps the text of warnings) to warn that PipeWire was not found.
if(LIVELY_WEB_AUDIO)
    pkg_check_modules(PipeWire IMPORTED_TARGET libpipewire-0.3)
endif()
if(LIVELY_WEB_AUDIO AND PipeWire_FOUND)
    target_sources(lively-player-web PRIVATE AudioCapture.h AudioCapture.cpp)
    target_link_libraries(lively-player-web PRIVATE PkgConfig::PipeWire)
    target_compile_definitions(lively-player-web PRIVATE LIVELY_WEB_AUDIO)
    message(STATUS "Audio data: PipeWire ${PipeWire_VERSION}")
    message(STATUS "lively-player-web audio: on")
else()
    target_sources(lively-player-web PRIVATE AudioCapture.h AudioCaptureStub.cpp)
    if(LIVELY_WEB_AUDIO)
        message(WARNING "libpipewire-0.3 not found: lively-player-web is built without audio data for visualizers (LIVELY_WEB_AUDIO=OFF to silence this)")
        message(STATUS "lively-player-web audio: missing")
    else()
        message(STATUS "Audio data: off (LIVELY_WEB_AUDIO=OFF)")
        message(STATUS "lively-player-web audio: off")
    endif()
endif()

target_link_libraries(lively-player-web PRIVATE
    lively-player-web-core
    Qt6::Core
    Qt6::Gui
    Qt6::Qml
    Qt6::Quick
    Qt6::WebEngineCore
    Qt6::WebEngineQuick
    LayerShellQt::Interface
    PkgConfig::WaylandClient
)

install(TARGETS lively-player-web RUNTIME DESTINATION ${CMAKE_INSTALL_BINDIR})

if(LIVELY_WEB_TESTS)
    find_package(Qt6 COMPONENTS Test REQUIRED)
    enable_testing()

    qt_add_executable(lively-player-web-tests tests/tst_playerweb.cpp)
    lively_web_target_options(lively-player-web-tests)
    target_link_libraries(lively-player-web-tests PRIVATE lively-player-web-core Qt6::Core Qt6::Test)
    add_test(NAME lively-player-web-tests COMMAND lively-player-web-tests)
endif()
