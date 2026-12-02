# Crucible engine - Windows build (TheRock ROCm + Visual Studio).
#
# The engine is a single unity translation unit (engine/engine.hip) that holds both
# host and gfx1151 device code, compiled by hipcc. The grammar backend (xgrammar +
# engine/runtime/constraint_xgr.cc) is a host-only set of objects linked into both the
# engine and the grammar helper (crucible_grammar_helper.exe), which the engine spawns
# once per cache-miss compile (constraint_helper.h). win32_shim.cpp supplies the Win32
# POSIX implementations.
#
# We drive hipcc through custom commands (project has no languages) instead of CMake's
# HIP language, whose Windows support is unreliable. Run build.ps1, which imports the
# Visual Studio environment (vcvars64) that hipcc needs, then configures and builds.
#
#   cmake -S . -B build -G Ninja            # or -G "NMake Makefiles"
#   cmake --build build
#
# Cache knobs: HIPCC, ROCM_PATH, TARGET_ARCH, OPT_LEVEL.

cmake_minimum_required(VERSION 3.24)
project(crucible LANGUAGES NONE)

set(HIPCC "C:/TheRock/build/bin/hipcc.exe" CACHE FILEPATH "Path to hipcc.exe")
set(ROCM_PATH "C:/TheRock/build" CACHE PATH "ROCm/TheRock build root (contains bin/ and lib/)")
set(TARGET_ARCH "gfx1151" CACHE STRING "AMDGPU target to build kernels for")
set(OPT_LEVEL "3" CACHE STRING "Optimization level passed to hipcc (0 for fast iteration, 3 for release)")

if(NOT EXISTS "${HIPCC}")
  message(FATAL_ERROR "hipcc not found at ${HIPCC}. Set -DHIPCC=<path>.")
endif()
find_program(PYTHON3 NAMES python python3 py)
if(NOT PYTHON3)
  message(FATAL_ERROR "python not found (needed to apply the xgrammar vendor patch).")
endif()

set(ENGINE_DIR "${CMAKE_CURRENT_SOURCE_DIR}/engine")
set(OUT "${CMAKE_CURRENT_BINARY_DIR}")

# Headers are globbed so editing any of them rebuilds the unity object.
file(GLOB_RECURSE ENGINE_HEADERS CONFIGURE_DEPENDS
     "${ENGINE_DIR}/*.h" "${ENGINE_DIR}/*.hpp" "${ENGINE_DIR}/*.inc")

set(COMMON_DEFINES -D_CRT_NONSTDC_NO_DEPRECATE -D_CRT_SECURE_NO_WARNINGS)
set(HIP_FLAGS
    -std=c++20 ${COMMON_DEFINES}
    -O${OPT_LEVEL}
    --offload-arch=${TARGET_ARCH}
    --rocm-path=${ROCM_PATH}
    --rocm-device-lib-path=${ROCM_PATH}/lib/llvm/amdgcn/bitcode)
set(HOST_FLAGS -std=c++20 ${COMMON_DEFINES} -O${OPT_LEVEL})

# ---- xgrammar (host-only, C++17) ----
set(XGR_DIR "${CMAKE_CURRENT_SOURCE_DIR}/third_party/xgrammar")
set(XGR_INCLUDES -I"${XGR_DIR}/include" -isystem "${XGR_DIR}/3rdparty/picojson" -isystem "${XGR_DIR}/3rdparty/dlpack/include")
set(XGR_DEFINES -DXGRAMMAR_ENABLE_CPPTRACE=0 -DXGRAMMAR_LOG_CUSTOMIZE=1)
set(XGR_CXX_FLAGS -std=c++17 ${COMMON_DEFINES} ${XGR_DEFINES} -O${OPT_LEVEL})
file(GLOB XGR_SOURCES CONFIGURE_DEPENDS
     "${XGR_DIR}/cpp/*.cc" "${XGR_DIR}/cpp/support/*.cc" "${XGR_DIR}/cpp/converter_ext/*.cc")

# The one patched file (third_party/README.md): a length-bounded JSON string excludes raw control characters.
set(XGR_PATCH "${CMAKE_CURRENT_SOURCE_DIR}/third_party/patches/xgrammar/0001-bounded-string-control-characters.patch")
set(XGR_PATCHED_SRC "${XGR_DIR}/cpp/json_schema_converter.cc")
set(XGR_PATCHED_REL "third_party/xgrammar/cpp/json_schema_converter.cc")

set(XGR_OBJS "")
foreach(src ${XGR_SOURCES})
  get_filename_component(base "${src}" NAME_WE)
  set(obj "${OUT}/xgr_${base}.obj")
  set(src_to_compile "${src}")
  if("${src}" STREQUAL "${XGR_PATCHED_SRC}")
    set(patched "${OUT}/xgr_patched_${base}.cc")
    add_custom_command(
      OUTPUT "${patched}"
      COMMAND "${PYTHON3}" -I "${CMAKE_CURRENT_SOURCE_DIR}/tools/vendor_patch.py"
              "${src}" "${XGR_PATCH}" "${patched}" --path "${XGR_PATCHED_REL}"
      DEPENDS "${src}" "${XGR_PATCH}"
      VERBATIM)
    set(src_to_compile "${patched}")
  endif()
  add_custom_command(
    OUTPUT "${obj}"
    COMMAND "${HIPCC}" -c ${XGR_CXX_FLAGS} -iquote "${XGR_DIR}/cpp" ${XGR_INCLUDES}
            "${src_to_compile}" -o "${obj}"
    DEPENDS "${src_to_compile}"
    VERBATIM)
  list(APPEND XGR_OBJS "${obj}")
endforeach()

# constraint_xgr.cc: the grammar backend (host-only, C++20). Linked into the engine and the helper.
add_custom_command(
  OUTPUT "${OUT}/constraint_xgr.obj"
  COMMAND "${HIPCC}" -c -std=c++20 ${COMMON_DEFINES} ${XGR_DEFINES} -O${OPT_LEVEL}
          -isystem "${XGR_DIR}/cpp" ${XGR_INCLUDES} -I"${ENGINE_DIR}"
          "${ENGINE_DIR}/runtime/constraint_xgr.cc" -o "${OUT}/constraint_xgr.obj"
  DEPENDS "${ENGINE_DIR}/runtime/constraint_xgr.cc" ${ENGINE_HEADERS}
  VERBATIM)

# constraint_helper_main.cc: the helper program's entry (host-only, C++20).
add_custom_command(
  OUTPUT "${OUT}/helper_main.obj"
  COMMAND "${HIPCC}" -c ${HOST_FLAGS} -I"${ENGINE_DIR}"
          "${ENGINE_DIR}/runtime/constraint_helper_main.cc" -o "${OUT}/helper_main.obj"
  DEPENDS "${ENGINE_DIR}/runtime/constraint_helper_main.cc" "${ENGINE_DIR}/runtime/constraint_helper.h"
  VERBATIM)

# engine.hip: host + device (unity TU).
add_custom_command(
  OUTPUT "${OUT}/engine.obj"
  COMMAND "${HIPCC}" -c ${HIP_FLAGS} -I"${ENGINE_DIR}" -I"${ENGINE_DIR}/compat/win"
          "${ENGINE_DIR}/engine.hip" -o "${OUT}/engine.obj"
  DEPENDS "${ENGINE_DIR}/engine.hip" ${ENGINE_HEADERS}
  VERBATIM)

# win32_shim.cpp: host-only Win32 POSIX implementations.
add_custom_command(
  OUTPUT "${OUT}/shim.obj"
  COMMAND "${HIPCC}" -c ${HOST_FLAGS} -I"${ENGINE_DIR}"
          "${ENGINE_DIR}/compat/win32_shim.cpp" -o "${OUT}/shim.obj"
  DEPENDS "${ENGINE_DIR}/compat/win32_shim.cpp" "${ENGINE_DIR}/compat/win/compat_win.h"
  VERBATIM)

# crucible_grammar_helper.exe: the compile worker (engine/runtime/constraint_helper.h).
add_custom_command(
  OUTPUT "${OUT}/crucible_grammar_helper.exe"
  COMMAND "${HIPCC}" "${OUT}/helper_main.obj" "${OUT}/constraint_xgr.obj" ${XGR_OBJS}
          -o "${OUT}/crucible_grammar_helper.exe"
          --rocm-path=${ROCM_PATH} -L"${ROCM_PATH}/lib" -lamdhip64 -lpsapi
  DEPENDS "${OUT}/helper_main.obj" "${OUT}/constraint_xgr.obj" ${XGR_OBJS}
  VERBATIM)

# crucible.exe: the engine, linked against the real grammar backend (no stub).
add_custom_command(
  OUTPUT "${OUT}/crucible.exe"
  COMMAND "${HIPCC}" "${OUT}/engine.obj" "${OUT}/shim.obj" "${OUT}/constraint_xgr.obj" ${XGR_OBJS}
          -o "${OUT}/crucible.exe"
          --rocm-path=${ROCM_PATH} -L"${ROCM_PATH}/lib" -lamdhip64 -lws2_32 -lpsapi
  DEPENDS "${OUT}/engine.obj" "${OUT}/shim.obj" "${OUT}/constraint_xgr.obj" ${XGR_OBJS}
  VERBATIM)

add_custom_target(crucible ALL DEPENDS "${OUT}/crucible.exe" "${OUT}/crucible_grammar_helper.exe")
