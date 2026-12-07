# Windows Port - Status (Engine)

What is already implemented for running **Crucible on Windows**. The engine
(`crucible.exe`) builds and runs on Windows; the grammar helper is ported; the Python
server is being replaced by a native .NET server (see
[`NET_SERVER_PLAN.md`](NET_SERVER_PLAN.md)).

## Summary

| Milestone | State |
|---|---|
| M0 gfx1151 smoke compile | Done |
| M1 engine binary builds + runs on Windows | Done |
| M2 grammar helper (xgrammar) on Windows | Done + verified |
| Release `-O3` build | Done (default) |
| M3 run inference on a gfx1151 box (real model) | Done on target (gen serial+spec, serial + batched) |
| M4 server on Windows | .NET port under way - chat/completions, SSE streaming, thinking split, tool calls and the end-of-turn guard landed (suite 290/290); see [`NET_SERVER_PLAN.md`](NET_SERVER_PLAN.md) sec.7 |

## Environment

- **GPU target:** `gfx1151` (the engine's target). This build machine is `gfx1103`
  (Radeon 780M, ~30 GB) - it can **compile** but cannot **run** the ~107 GB model.
- **ROCm SDK (TheRock):** `C:\TheRock\build`
  - `bin\hipcc.exe`, `lib\amdhip64.lib`, runtime DLLs in `bin`, device bitcode in
    `lib\llvm\amdgcn\bitcode`. HIP `7.15.x`, clang target `x86_64-pc-windows-msvc`.
- **Compiler env:** Visual Studio 18 Community (`vcvars64.bat`); bundled CMake + Ninja.
- **.NET:** SDK 10.0.400 + ASP.NET Core 10.0.11 (for the M4 server).
- **Validated engine flags:** `-std=c++20`, `-D_CRT_NONSTDC_NO_DEPRECATE`,
  `-D_CRT_SECURE_NO_WARNINGS`, `--offload-arch=gfx1151`, `--rocm-path=C:\TheRock\build`,
  `--rocm-device-lib-path=C:\TheRock\build\lib\llvm\amdgcn\bitcode`, `-Iengine`,
  `-Iengine\compat\win`.

## Build system

- **`CMakeLists.txt`** (repo root) drives `hipcc` through custom commands (project has
  no languages; CMake's HIP-on-Windows is unreliable). Cache knobs: `HIPCC`, `ROCM_PATH`,
  `TARGET_ARCH`, `OPT_LEVEL`.
- **`build.ps1`** imports `vcvars64`, locates CMake/Ninja, configures + builds.
  - `.\build.ps1` -> release `-O3` (default), gfx1151, `C:\TheRock\build`.
  - `.\build.ps1 -Opt 0` -> fast iteration build.
- **`run.ps1`** puts the ROCm `bin` on `PATH` and runs `build\crucible.exe`.
- **Targets built:** `engine.obj` (unity host+device TU), `shim.obj`, 29 xgrammar
  objects, `constraint_xgr.obj`, `helper_main.obj`, then **`crucible.exe`** and
  **`crucible_grammar_helper.exe`**.
- **Link libs:** `-lamdhip64 -lws2_32 -lpsapi`.

## Windows POSIX compatibility layer

The engine is a single unity TU (`engine/engine.hip`) with host + device code; the
gfx1151 device pass parses host bodies, so compat headers must stay device-parseable and
must NOT include `<windows.h>`. Win32 implementations live in a host-only shim.

- `engine/compat/win/compat_win.h` - central declarations (device-parseable): `cpath`
  UTF-8/UTF-16 helpers, `stat`/`fstat`/`lstat`/`openat`/`renameat`/`unlinkat`/`fstatat`,
  `pread`/`pwrite`, `mmap`/`munmap`/`madvise`, `pipe2`, `poll`, `socketpair`, clock/
  time, `environ`, 64-bit `off_t` (`crucible_off_t`), `crucible_aligned_alloc/free`,
  `statvfs`, `EDQUOT`, etc.
- `engine/compat/win32_shim.cpp` - host-only Win32 implementations (uses `<windows.h>`,
  `<psapi.h>`, `<winsock2.h>`; `WSAPoll`; `mmap` via the page-file; `environ` from
  `_environ`).
- Drop-in headers: `unistd.h`, `poll.h`, `pthread.h`, `spawn.h`, `sys/{mman,resource,
  socket,uio,wait,file,statvfs}.h`.
- Macro rules learned: do NOT macro `open`/`rename` (breaks members/`std::filesystem`);
  safe to macro `stat`/`fstat`/`unlink`/`chmod`/`rmdir`; `#undef environ` and provide a
  real global; `#undef` winsock `LOCK_*` before compat; rename winsock `pollfd`/`timeval`
  tags to avoid collisions.

## Engine source changes (Windows)

- `engine/serve/batched_serve.h` - renamed a local `bool open` member to `is_open`.
- `engine/serve/draft_tally.h` - `long` -> `long long` for a 62-bit constant.
- `engine/runtime/state_disk.h` - `::stat`->`::crucible_stat`, `::rename`->
  `::crucible_rename`, raw `open`->`openat`, `std::aligned_alloc`->
  `crucible_aligned_alloc`, `path.filename()`->`path.filename().string()`.
- `engine/runtime/state_root.h` - `::stat`->`::crucible_stat`; `push_back(filename)`.
- `engine/runtime/state_private_dir.h` - `open("/", O_PATH...)`->`openat(AT_FDCWD, ...)`.
- `engine/model/flashnext/model.h` - fixed a `%s`/`wchar_t*` printf warning.
- `engine/switches.h` - works once compat provides a real `environ` global.

## Runtime fixes for real inference (M3)

Two engine bugs only surfaced once the model actually ran on a gfx1151 box. Both are
Windows-specific and fixed in-tree.

### 1. Device/host memory query on the APU (`hipMemGetInfo` reports free == 0)

On the gfx1151 APU under Windows `hipMemGetInfo` returns `free == 0`, and `/proc/meminfo`
does not exist, so the engine's memory-fit gates (`EnsureMtpCache`, batched stream setup,
serve admission) all refused to allocate. Fixed with a cross-platform query:

- `engine/compat/meminfo.h` - `crucible::DeviceMemoryInfo(free, total)`: on Windows reads
  physical memory via `GlobalMemoryStatusEx` (an APU shares system RAM with the GPU);
  elsewhere `hipMemGetInfo`. Honors the `CRUCIBLE_MEM_FREE_MIB` override (MiB; 0 = auto).
- `engine/compat/win/compat_win.h` + `engine/compat/win32_shim.cpp` - `crucible_host_memory`
  (`ullAvailPhys`/`ullTotalPhys`), also used by `AvailableHostMemory` in
  `engine/runtime/batch_admission.h`.
- Call sites switched to `DeviceMemoryInfo`: `engine/engine.hip` (`ReportMemory`,
  `EnsureMtpCache`), `engine/runtime/batch_forward.h` (`ConfigureStreams`, `ServeAdmission`).
- `engine/switches.h` - added `CRUCIBLE_MEM_FREE_MIB` (diagnostic testing valve).

### 2. Lookahead prefetch helper deadlocks on Windows

Decode launches a persistent prefetch kernel (`LookaheadKernel`) on a non-blocking side
stream; it reads `s->progress` (written by the main kernels on stream 0) and is stopped by
`s->active` (written by `LookaheadStopKernel` on stream 0). On Windows the first decode step
hung (0% GPU, no error).

Root cause (isolated with `tools/probe_streams.hip`): **the Windows HIP runtime does not make
a device-memory write from a kernel on one stream visible to a concurrently-running kernel on
another stream.** The helper can therefore neither prefetch nor observe its stop flag, so
`Stop()`'s `hipStreamSynchronize(stream_)` deadlocks. Stream *concurrency* itself works; it is
cross-stream *memory visibility* that is missing. Reproduced on gfx1103/TheRock as well as the
gfx1151/Adrenalin target, so it is not driver-specific.

Fix: `engine/exl3/lookahead.h` `Start()` never launches the helper under `#ifdef _WIN32`
(`Init` still runs so the null-guarded writers stay valid). Linux keeps the prefetch.
**Cost:** Windows decode loses the L2 prefetch, so decode tok/s is below Linux; correctness is
unaffected and `CRUCIBLE_LOOKAHEAD` is inert on Windows.

### Diagnostic probe

`tools/probe_streams.hip` -> `probe_streams.exe` (built for gfx1151, run from the port folder).
A/B test two-stream concurrency, C is a same-stream control, D/E test whether a persistent
helper observes a stop flag written by another agent via a **device** flag (D) vs a
**host-mapped** flag (E). On Windows: A/B concurrent, C serialized, **D stuck / E ok** (the
smoking gun). Build lines are in the file header.

## Grammar helper (M2) - done + verified

The grammar compiler (xgrammar) runs on network text, so it never runs in the engine
process. On Linux the helper is an embedded ELF started from a sealed `memfd` and it
`fork()`s per compile. Windows has no `fork`/`memfd`, so the design was re-cast:

- **Engine side** (`engine/runtime/constraint_xgr.cc`, `#ifdef _WIN32`): serialize the
  vocabulary once (`TokenizerInfo::SerializeJSON`) to a temp file, then spawn
  **`crucible_grammar_helper.exe --compile <vocab>`** per cache-miss compile. The worker
  reads the request on stdin and writes the result on stdout (anonymous pipes). A **Job
  Object** enforces the 2 GiB memory limit + kill-on-close; a wall-clock deadline +
  `GetProcessMemoryInfo` classify timeout / memory / crash. The Linux `fork`/`memfd`/
  `socketpair` path is kept under `#ifndef _WIN32`.
- **Worker** (`ConstraintHelperCompileWorker`): `DeserializeJSON` the vocab, compile,
  matcher-check, encode, write the result frame.
- **Entry** (`engine/runtime/constraint_helper_main.cc`): Windows `main` dispatches to
  the worker; Linux keeps the supervisor loop.
- **Header** (`engine/runtime/constraint_helper.h`): declares
  `ConstraintHelperCompileWorker`.

**xgrammar integration:** all 29 `.cc` sources compile host-only with `hipcc`
(`-std=c++17`, `-DXGRAMMAR_ENABLE_CPPTRACE=0 -DXGRAMMAR_LOG_CUSTOMIZE=1`, picojson +
dlpack includes). The vendor patch
`third_party/patches/xgrammar/0001-bounded-string-control-characters.patch` is applied at
build time via `tools/vendor_patch.py` (the tree keeps the upstream file). The old
`constraint_stub.cpp` stopgap was removed; the engine now links the real backend.

## Release build

- Full `-O3` build succeeds (0 errors); `-O3` is the **default** (`build.ps1` `$Opt=3`,
  `CMakeLists.txt` `OPT_LEVEL "3"`). Use `-Opt 0` only for fast iteration.
- Outputs: `build\crucible.exe` (~75 MB at `-O3`), `build\crucible_grammar_helper.exe`
  (~3.2 MB). Both embed `gfx1151`.

## Verification status

- `crucible.exe --help` runs on Windows (exit 2, prints usage); `gfx1151` embedded.
- `crucible_grammar_helper.exe`: no-args -> exit 2; `--compile <missing>` with empty
  stdin -> exit 1.
- End-to-end host test of the Windows grammar path (no GPU): `{"type":"integer"}` and
  `{"type":"boolean"}` compile in a spawned worker, return over the pipe, decode,
  matcher-check, and cache; invalid schema -> `kSchema`; bad kind -> `kKind`; a
  vocab-inadequate grammar crashes only the worker -> `kCrash` (isolation working).

## Known limitations / not yet done

- **Inference verified on a gfx1151 target** (not on this `gfx1103` build box): `gen` serial
  (`--spec 0`) and speculative (`--spec 7`), serial `serve`, and the **batched packed path**
  (`gen --streams N` -> `ConfigureStreams` + `ForwardBatch`, the `MoeSgKernel` mode-12 verify
  path) all run. The NDJSON batched `serve --streams` protocol itself is driven by the M4 server.
- **Windows decode has no L2 prefetch** (lookahead helper disabled; see Runtime fixes above).
- `hipcc` runs a wasteful default `gfx1103`/`gfx906` device pass on the host-only
  objects (harmless, slow). A `cl.exe` cleanup was considered, not done.
- `socketpair` in the shim is a stub (`ENOSYS`); the engine does not use it.
- The Python server is only partly replaced. `dotnet/` serves `/v1/chat/completions` and
  `/v1/completions` (non-stream and SSE) with the thinking split, think-cap continuation, stop
  sequences, OpenAI tool calls and the end-of-turn guard, developed against
  `server/tests/fake_engine.py` on this build box. Not started: structured output, logprobs,
  vision, the Anthropic `/v1/messages` and Responses adapters, cache/shared-prefix token math,
  full metrics/log-line parity (the tool and guard lines landed), and hosting (CLI, API keys, host
  allow-list, Windows service). No real `crucible.exe` run yet - see [`E2E_GFX1151.md`](E2E_GFX1151.md).
  Detail in [`NET_SERVER_PLAN.md`](NET_SERVER_PLAN.md) sec.7.

## Key files

- Build: `CMakeLists.txt`, `build.ps1`, `run.ps1`.
- Compat: `engine/compat/win/compat_win.h`, `engine/compat/win32_shim.cpp`,
  `engine/compat/win/**` (drop-in headers).
- Grammar: `engine/runtime/constraint_xgr.cc`, `constraint_helper.h`,
  `constraint_helper_main.cc`; `third_party/xgrammar/**`;
  `third_party/patches/xgrammar/0001-*.patch`.
- Engine edits: `engine/runtime/state_{disk,root,private_dir}.h`,
  `engine/serve/{batched_serve,draft_tally}.h`, `engine/model/flashnext/model.h`,
  `engine/switches.h`.
- M3 runtime fixes: `engine/compat/meminfo.h`, `engine/exl3/lookahead.h`,
  `engine/runtime/batch_{admission,forward}.h`; probe `tools/probe_streams.hip`.
- M4 .NET server: `dotnet/Crucible.Server.slnx`, `dotnet/src/Server.{Http,Engine,Model,Tokens,
  Templates.Jinja,Thinking}`, `dotnet/tests/Server.Tests`. Parity oracles and their goldens live in
  `dotnet/tools/parity/`: `jinja_oracle.py` -> `py_jinja.json` (Jinja context) and
  `template_oracle.py` -> `py_template.json` (the real Python `ChatTemplate`, prompts included).
