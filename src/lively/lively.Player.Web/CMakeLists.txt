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
)
target_include_directories(lively-player-web-core PUBLIC ${CMAKE_CURRENT_SOURCE_DIR})
target_link_libraries(lively-player-web-core PUBLIC Qt6::Core)
lively_web_target_options(lively-player-web-core)

qt_add_executable(lively-player-web
    main.cpp
    ConsoleLimiter.h ConsoleLimiter.cpp
    PlayerLog.h PlayerLog.cpp
    PosixInput.h PosixInput.cpp
    Screenshot.h Screenshot.cpp
    WaylandProbe.h WaylandProbe.cpp
)

qt_add_qml_module(lively-player-web
    URI LivelyPlayerWeb
    VERSION 1.0
    QML_FILES Wallpaper.qml
    SOURCES Player.h Player.cpp
)

lively_web_target_options(lively-player-web)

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
