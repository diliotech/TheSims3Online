cmake_minimum_required(VERSION 3.20)
project(TS3ChatOverlay VERSION 0.1.0 LANGUAGES CXX)

if(NOT WIN32)
  message(FATAL_ERROR "Este projeto deve ser compilado no Windows.")
endif()
if(CMAKE_SIZEOF_VOID_P EQUAL 8)
  message(FATAL_ERROR "Compile com o gerador Win32/x86. The Sims 3 é 32 bits.")
endif()

set(CMAKE_CXX_STANDARD 17)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_CXX_EXTENSIONS OFF)

include(FetchContent)

FetchContent_Declare(
  imgui
  GIT_REPOSITORY https://github.com/ocornut/imgui.git
  GIT_TAG v1.91.9b
  GIT_SHALLOW TRUE
)
FetchContent_Declare(
  minhook
  GIT_REPOSITORY https://github.com/TsudaKageyu/minhook.git
  GIT_TAG v1.3.4
  GIT_SHALLOW TRUE
)
FetchContent_MakeAvailable(imgui minhook)

add_library(TS3ChatOverlay SHARED
  src/dllmain.cpp
  src/d3d9_hook.cpp
  src/chat_overlay.cpp
  src/car_audio.cpp
  src/drive_visual_pose.cpp
  src/build_wall_sync.cpp
  src/build_wallpaper_sync.cpp
  src/build_roof_sync.cpp
  src/build_stair_sync.cpp
  src/build_wall_openings.cpp
  src/build_floor_sync.cpp
  src/build_elevation_sync.cpp
  src/build_basement_sync.cpp
  src/build_floor_recipes.cpp
  src/build_terrain_sync.cpp
  src/build_terrain_paint_sync.cpp
  src/build_pool_capture.cpp
  src/chat_network.cpp
  src/logger.cpp
  ${imgui_SOURCE_DIR}/imgui.cpp
  ${imgui_SOURCE_DIR}/imgui_draw.cpp
  ${imgui_SOURCE_DIR}/imgui_tables.cpp
  ${imgui_SOURCE_DIR}/imgui_widgets.cpp
  ${imgui_SOURCE_DIR}/backends/imgui_impl_win32.cpp
  ${imgui_SOURCE_DIR}/backends/imgui_impl_dx9.cpp
)

target_include_directories(TS3ChatOverlay PRIVATE
  src
  ${imgui_SOURCE_DIR}
  ${imgui_SOURCE_DIR}/backends
  ${minhook_SOURCE_DIR}/include
)

target_compile_definitions(TS3ChatOverlay PRIVATE
  WIN32_LEAN_AND_MEAN
  NOMINMAX
  _CRT_SECURE_NO_WARNINGS
)

target_compile_options(TS3ChatOverlay PRIVATE /W4 /EHsc /permissive- /utf-8)
target_link_libraries(TS3ChatOverlay PRIVATE d3d9 user32 gdi32 ws2_32 xaudio2 advapi32 minhook)

set_target_properties(TS3ChatOverlay PROPERTIES
  OUTPUT_NAME "TS3ChatOverlay"
  SUFFIX ".asi"
  PREFIX ""
)

if(MSVC)
  target_link_options(TS3ChatOverlay PRIVATE /INCREMENTAL:NO)
endif()
