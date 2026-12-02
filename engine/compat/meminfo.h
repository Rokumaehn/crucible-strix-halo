// Cross-platform device-memory query for the engine's memory-fit checks.
//
// On the gfx1151 APU under Windows, hipMemGetInfo reports free == 0 (the driver
// counts the shared/GTT pool as used) and /proc/meminfo is absent, so the
// engine's memory-fit checks (EnsureMtpCache, ConfigureStreams, ServeAdmission)
// wrongly refuse even when memory is free. On an APU the GPU shares system RAM,
// so physical-memory availability is the correct free-device proxy; the Windows
// path reads it in compat/win32_shim.cpp via GlobalMemoryStatusEx.
//
// Device-parseable: this header never includes <windows.h>.
#pragma once
#include <cstddef>
#include <cstdint>
#include <cstdlib>
#include <hip/hip_runtime_api.h>
#include "switches.h"
#if defined(_WIN32)
#include "win/compat_win.h"
#endif

namespace crucible {
// Device-addressable free and total bytes. On Windows this is physical memory
// (an APU shares it with the GPU); elsewhere it is hipMemGetInfo.
inline void DeviceMemoryInfo(std::size_t& free, std::size_t& total) {
#if defined(_WIN32)
  unsigned long long avail = 0, tot = 0;
  crucible_host_memory(&avail, &tot);
  free = static_cast<std::size_t>(avail);
  total = static_cast<std::size_t>(tot);
  // Testing valve: force the reported free value in MiB (0: auto).
  if (const char* over = SwitchText("CRUCIBLE_MEM_FREE_MIB")) {
    const unsigned long long mib = std::strtoull(over, nullptr, 10);
    if (mib > 0) free = static_cast<std::size_t>(mib) << 20;
  }
#else
  hipMemGetInfo(&free, &total);
#endif
}
}  // namespace crucible
