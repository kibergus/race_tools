cmake_minimum_required(VERSION 3.12)
project(BrBrDbTelemetry VERSION 1.0 LANGUAGES C CXX)

# Require C++17 for thread safety features and standard compliance
set(CMAKE_CXX_STANDARD 17)
set(CMAKE_CXX_STANDARD_REQUIRED ON)

# Determine version from Git
find_package(Git QUIET)

set(VERSION_MAJOR 1)
set(VERSION_MINOR 0)
set(VERSION_PATCH 0)
set(VERSION_BUILD 0)

if(GIT_FOUND)
    # Fallback to total commits if no tag is found
    execute_process(
        COMMAND ${GIT_EXECUTABLE} rev-list --count HEAD
        WORKING_DIRECTORY ${CMAKE_CURRENT_SOURCE_DIR}
        OUTPUT_VARIABLE GIT_COMMIT_COUNT
        OUTPUT_STRIP_TRAILING_WHITESPACE
        ERROR_QUIET
    )
    if(GIT_COMMIT_COUNT)
        set(VERSION_BUILD ${GIT_COMMIT_COUNT})
    endif()

    execute_process(
        COMMAND ${GIT_EXECUTABLE} describe --tags --match "v[0-9]*" --long --always
        WORKING_DIRECTORY ${CMAKE_CURRENT_SOURCE_DIR}
        OUTPUT_VARIABLE GIT_DESCRIBE_OUT
        OUTPUT_STRIP_TRAILING_WHITESPACE
        ERROR_QUIET
    )

    if(GIT_DESCRIBE_OUT)
        if(GIT_DESCRIBE_OUT MATCHES "^v?([0-9]+)\\.([0-9]+)\\.([0-9]+)-([0-9]+)-g([0-9a-f]+)")
            set(VERSION_MAJOR "${CMAKE_MATCH_1}")
            set(VERSION_MINOR "${CMAKE_MATCH_2}")
            set(VERSION_PATCH "${CMAKE_MATCH_3}")
            set(VERSION_BUILD "${CMAKE_MATCH_4}")
        elseif(GIT_DESCRIBE_OUT MATCHES "^v?([0-9]+)\\.([0-9]+)-([0-9]+)-g([0-9a-f]+)")
            set(VERSION_MAJOR "${CMAKE_MATCH_1}")
            set(VERSION_MINOR "${CMAKE_MATCH_2}")
            set(VERSION_PATCH "0")
            set(VERSION_BUILD "${CMAKE_MATCH_3}")
        endif()
    endif()
endif()

message(STATUS "Building plugin version ${VERSION_MAJOR}.${VERSION_MINOR}.${VERSION_PATCH}.${VERSION_BUILD}")

# Generate version.rc from template
configure_file(
    ${CMAKE_CURRENT_SOURCE_DIR}/src/version.rc.in
    ${CMAKE_CURRENT_BINARY_DIR}/src/version.rc
    @ONLY
)

# Configure output directories for built targets
set(CMAKE_ARCHIVE_OUTPUT_DIRECTORY ${CMAKE_BINARY_DIR}/lib)
set(CMAKE_LIBRARY_OUTPUT_DIRECTORY ${CMAKE_BINARY_DIR}/lib)
set(CMAKE_RUNTIME_OUTPUT_DIRECTORY ${CMAKE_BINARY_DIR}/bin)

# Brotli compression library
set(BROTLI_DIR "${CMAKE_CURRENT_SOURCE_DIR}/../thirdparty/brotli/c")
file(GLOB BROTLI_COMMON_SOURCES "${BROTLI_DIR}/common/*.c")
file(GLOB BROTLI_ENC_SOURCES "${BROTLI_DIR}/enc/*.c")
file(GLOB BROTLI_DEC_SOURCES "${BROTLI_DIR}/dec/*.c")

add_library(brotli_static STATIC
    ${BROTLI_COMMON_SOURCES}
    ${BROTLI_ENC_SOURCES}
    ${BROTLI_DEC_SOURCES}
)
target_include_directories(brotli_static PUBLIC
    "${BROTLI_DIR}/include"
    "${BROTLI_DIR}"
)
if(MSVC)
    target_compile_options(brotli_static PRIVATE /W3 /wd4244 /wd4267)
endif()

# Create a Shared Library target (DLL on Windows)
add_library(BrBrDbTelemetry SHARED 
    src/brbrdb_telemetry_plugin.cpp 
    src/brbrdb_telemetry_plugin.h
    src/brt1_protocol.cpp
    src/brt1_protocol.h
    src/camera_config.cpp
    src/camera_config.h
    src/sink.cpp
    src/sink.h
    src/config.cpp
    src/config.h
    src/safe_queue.h
    src/math_utils.cpp
    src/math_utils.h
    src/net_utils.cpp
    src/net_utils.h
    ${CMAKE_CURRENT_BINARY_DIR}/src/version.rc
)

# Apply specific suffix/naming rules matching rFactor 2 expectations
set_target_properties(BrBrDbTelemetry PROPERTIES
    PREFIX ""
    SUFFIX "64.dll"
)

# No external Windows-specific libraries needed: std::filesystem replaces shell32

# Add Windows specific link options (e.g. standard runtime libraries)
if(MSVC)
    target_compile_options(BrBrDbTelemetry PRIVATE /W4 /WX /EHsc)
    target_link_options(BrBrDbTelemetry PRIVATE /INCREMENTAL:NO)
endif()

# Create Mock Runner executable target
add_executable(mock_runner 
    src/mock_runner.cpp
    src/brbrdb_telemetry_plugin.cpp 
    src/brbrdb_telemetry_plugin.h
    src/brt1_protocol.cpp
    src/brt1_protocol.h
    src/camera_config.cpp
    src/camera_config.h
    src/sink.cpp
    src/sink.h
    src/config.cpp
    src/config.h
    src/safe_queue.h
    src/math_utils.cpp
    src/math_utils.h
    src/net_utils.cpp
    src/net_utils.h
)
if(MSVC)
    target_compile_options(mock_runner PRIVATE /W4 /WX /EHsc)
    target_link_options(mock_runner PRIVATE /INCREMENTAL:NO)
endif()

# Create Unit Tests executable target
add_executable(unit_tests 
    src/unit_tests.cpp
    src/brbrdb_telemetry_plugin.cpp
    src/brbrdb_telemetry_plugin.h
    src/brt1_protocol.cpp
    src/brt1_protocol.h
    src/camera_config.cpp
    src/camera_config.h
    src/config.cpp
    src/config.h
    src/safe_queue.h
    src/math_utils.cpp
    src/math_utils.h
    src/net_utils.cpp
    src/net_utils.h
    src/sink.cpp
    src/sink.h
)
if(MSVC)
    target_compile_options(unit_tests PRIVATE /W4 /WX /EHsc)
    target_link_options(unit_tests PRIVATE /INCREMENTAL:NO)
endif()

target_link_libraries(BrBrDbTelemetry PRIVATE winhttp brotli_static)
target_link_libraries(mock_runner PRIVATE winhttp brotli_static)
target_link_libraries(unit_tests PRIVATE winhttp brotli_static ws2_32)

enable_testing()
add_test(NAME unit_tests COMMAND unit_tests)

# Custom target to compile unit_tests and run ctest
add_custom_target(run_tests
    COMMAND ${CMAKE_CTEST_COMMAND} -C $<CONFIG> --output-on-failure
    DEPENDS unit_tests
    COMMENT "Running test suite via CTest..."
)

# Custom target to compile and run mock_runner
add_custom_target(run_mock
    COMMAND mock_runner
    DEPENDS mock_runner
    COMMENT "Running mock telemetry runner..."
)
