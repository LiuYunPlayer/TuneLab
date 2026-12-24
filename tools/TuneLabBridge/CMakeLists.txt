cmake_minimum_required(VERSION 3.22)
project(TuneLabBridge VERSION 0.1.0 LANGUAGES CXX C)
if(NOT APPLE)
    message(FATAL_ERROR "This optional transport currently targets macOS")
endif()
set(CMAKE_CXX_STANDARD 17)
set(JUCE_SOURCE_DIR "" CACHE PATH "Path to a JUCE 8 checkout")
add_subdirectory("${JUCE_SOURCE_DIR}" juce EXCLUDE_FROM_ALL)
juce_add_plugin(TuneLabBridge
    COMPANY_NAME "TuneLab"
    BUNDLE_ID "org.tunelab.dawbridge"
    PLUGIN_MANUFACTURER_CODE Tune PLUGIN_CODE TlD3
    FORMATS VST3 PRODUCT_NAME "TuneLab DAW Bridge"
    IS_SYNTH TRUE NEEDS_MIDI_INPUT TRUE
    VST3_CATEGORIES Instrument Synth)
target_sources(TuneLabBridge PRIVATE Processor.cpp)
target_compile_definitions(TuneLabBridge PUBLIC
    JUCE_USE_CURL=0 JUCE_WEB_BROWSER=0 JUCE_VST3_CAN_REPLACE_VST2=0)
target_link_libraries(TuneLabBridge PRIVATE juce::juce_audio_processors)
include(CTest)
if(BUILD_TESTING)
    add_executable(BridgeTests Tests.cpp)
    target_link_libraries(BridgeTests PRIVATE TuneLabBridge juce::juce_audio_processors)
    add_test(NAME BridgeTests COMMAND BridgeTests)
endif()
