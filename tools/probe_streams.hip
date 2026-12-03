// probe_streams.hip -- minimal two-stream concurrency probe for the Crucible
// gfx1151 Windows port. Decides whether the installed AMD driver runs kernels
// on two streams CONCURRENTLY, and whether using an explicit non-blocking main
// stream (instead of the legacy default stream 0) changes that. It mirrors the
// engine's lookahead pattern: a persistent spin kernel on a non-blocking side
// stream plus finite work on the main stream. If the driver serializes the two
// streams, the finite work cannot start until the spin kernel ends -- exactly
// the decode-step deadlock seen with the lookahead helper on.
//
// Build (repo root, after importing vcvars64; see build.ps1):
//   hipcc -c -std=c++20 -O3 --offload-arch=gfx1151 --rocm-path=C:/TheRock/build
//         --rocm-device-lib-path=C:/TheRock/build/lib/llvm/amdgcn/bitcode
//         tools/probe_streams.hip -o build/probe_streams.obj
//   hipcc build/probe_streams.obj -o build/probe_streams.exe
//         --rocm-path=C:/TheRock/build -L"C:/TheRock/build/lib" -lamdhip64
//
// Run on the target from the port folder (uses the bundled rocm\ DLLs):
//   probe_streams.exe        spin grid = 1 block (isolates scheduling)
//   probe_streams.exe 8      spin grid = 8 blocks (mirrors lookahead's max)
#include <hip/hip_runtime.h>
#include <cstdio>
#include <cstdint>
#include <cstdlib>
#include <chrono>
#include <thread>

#define CK(x) do { hipError_t e_=(x); if(e_!=hipSuccess){ \
  std::fprintf(stderr,"HIP error: %s -> %s\n", #x, hipGetErrorString(e_)); \
  std::fflush(stderr); std::exit(1);} } while(0)

// Persistent spin kernel: stays resident and busy until the host flips *stop
// (host-mapped, so the host can always reach it) or a large iteration backstop
// ends it. A small grid keeps it from starving the device of CUs, isolating
// stream scheduling from occupancy. The backstop is far beyond the host timeout
// so it never ends the spin before the host can, unless the mapped write fails.
__global__ void SpinKernel(volatile int* stop, unsigned long long* burn) {
  unsigned long long acc = threadIdx.x + 1, i = 1;
  const unsigned long long kCap = 1000000000000ull;  // 1e12 backstop
  while (i < kCap && *stop == 0)
    for (int k = 0; k < 65536; ++k) acc += (unsigned long long)k * i++;
  if (burn) *burn = acc;
}

// Finite kernel: writes a sentinel so we can confirm it actually executed.
__global__ void FiniteKernel(int* out) { if (threadIdx.x == 0) *out = 42; }

// --- scenario D/E: does a persistent helper observe a termination flag that is
// cleared by a DIFFERENT agent than the one polling it? This mirrors the engine:
// LookaheadStopKernel (stream 0) clears a DEVICE flag the helper (side stream)
// polls with an AGENT-scope atomic. *kill is a host-mapped backstop so the probe
// can always retire the helper and never hang.
struct LAState { unsigned active; unsigned next; };  // same-struct fields, like the engine
__global__ void SetActiveKernel(LAState* s, unsigned v) {
  __hip_atomic_store(&s->active, v, __ATOMIC_RELEASE, __HIP_MEMORY_SCOPE_AGENT);
}
// Polls s->active (RELAXED, AGENT) and writes s->next every iteration, exactly
// like LookaheadKernel. The same-struct write prevents the compiler hoisting the
// active load, so a STUCK result is a real cross-kernel visibility failure, not a
// codegen artifact.
__global__ void DevHelperKernel(LAState* s, volatile int* kill, unsigned long long* burn) {
  unsigned long long acc = threadIdx.x + 1, i = 1;
  while (*kill == 0 &&
         __hip_atomic_load(&s->active, __ATOMIC_RELAXED, __HIP_MEMORY_SCOPE_AGENT) == 1u) {
    if (threadIdx.x == 0) atomicAdd(&s->next, 1u);
    for (int k = 0; k < 65536; ++k) acc += (unsigned long long)k * i++;
  }
  if (burn) *burn = acc;
}
__global__ void HostHelperKernel(volatile int* active, volatile int* kill, unsigned long long* burn) {
  unsigned long long acc = threadIdx.x + 1, i = 1;
  while (*kill == 0 && *active == 1)
    for (int k = 0; k < 65536; ++k) acc += (unsigned long long)k * i++;
  if (burn) *burn = acc;
}

static double NowMs() {
  using namespace std::chrono;
  static const auto epoch = steady_clock::now();
  return duration<double, std::milli>(steady_clock::now() - epoch).count();
}

struct Result { double elapsed_ms; bool timed_out; int ran; };

static Result RunScenario(hipStream_t main_stream, int spin_blocks,
                          double timeout_ms, bool same_stream = false) {
  int* h_stop = nullptr; int* d_stop = nullptr;
  CK(hipHostMalloc((void**)&h_stop, sizeof(int), hipHostMallocMapped));
  CK(hipHostGetDevicePointer((void**)&d_stop, h_stop, 0));
  *h_stop = 0;

  int* d_out = nullptr; CK(hipMalloc(&d_out, sizeof(int)));
  CK(hipMemset(d_out, 0, sizeof(int)));
  unsigned long long* d_burn = nullptr; CK(hipMalloc(&d_burn, sizeof(unsigned long long)));
  hipStream_t side; CK(hipStreamCreateWithFlags(&side, hipStreamNonBlocking));

  // Enqueue the persistent spin FIRST, then finite work on the main stream. If
  // the driver serializes, the finite work queues behind a spin kernel that
  // will not end until the host flips the flag. same_stream forces the spin and
  // the finite work onto one stream, which must serialize (control case).
  SpinKernel<<<spin_blocks, 256, 0, same_stream ? main_stream : side>>>(d_stop, d_burn);
  CK(hipGetLastError());
  FiniteKernel<<<1, 32, 0, main_stream>>>(d_out);
  CK(hipGetLastError());

  const double t0 = NowMs();
  Result r{-1.0, true, 0};
  for (;;) {
    if (hipStreamQuery(main_stream) == hipSuccess) {
      r.elapsed_ms = NowMs() - t0; r.timed_out = false; break;
    }
    if (NowMs() - t0 > timeout_ms) break;
    std::this_thread::sleep_for(std::chrono::milliseconds(1));
  }
  *h_stop = 1;                 // release the spin kernel no matter what
  hipStreamSynchronize(side);  // drain it
  // Read the sentinel with a copy enqueued on the SAME stream as the finite
  // kernel, so it is ordered after that kernel regardless of which stream it
  // ran on (a stream-0 copy can miss a non-blocking stream's write here).
  CK(hipMemcpyAsync(&r.ran, d_out, sizeof(int), hipMemcpyDeviceToHost, main_stream));
  CK(hipStreamSynchronize(main_stream));

  hipStreamDestroy(side);
  hipFree(d_out); hipFree(d_burn); hipFreeHost(h_stop);
  return r;
}

static void Report(const char* label, const Result& r) {
  if (r.timed_out)
    std::printf("  %-24s TIMEOUT (finite blocked > timeout) -> SERIALIZED\n", label);
  else
    std::printf("  %-24s finite done in %7.1f ms (ran=%d) -> %s\n",
                label, r.elapsed_ms, r.ran,
                r.elapsed_ms < 250.0 ? "CONCURRENT" : "SERIALIZED-ish");
  std::fflush(stdout);
}

// device_flag=true  -> helper polls a DEVICE flag cleared by a kernel on stream 0
//                      (D, mirrors the engine's LookaheadStopKernel).
// device_flag=false -> helper polls a host-mapped flag cleared by the host (E, control).
// Returns true if the helper exited (flag observed) before the timeout.
static bool RunFlagScenario(const char* label, bool device_flag, int blocks, double timeout_ms) {
  int* h_kill = nullptr; int* d_kill = nullptr;
  CK(hipHostMalloc((void**)&h_kill, sizeof(int), hipHostMallocMapped));
  CK(hipHostGetDevicePointer((void**)&d_kill, h_kill, 0)); *h_kill = 0;

  int* h_active = nullptr; int* d_active_host = nullptr;
  CK(hipHostMalloc((void**)&h_active, sizeof(int), hipHostMallocMapped));
  CK(hipHostGetDevicePointer((void**)&d_active_host, h_active, 0));

  LAState* d_state = nullptr; CK(hipMalloc(&d_state, sizeof(LAState)));
  CK(hipMemset(d_state, 0, sizeof(LAState)));
  unsigned long long* d_burn = nullptr; CK(hipMalloc(&d_burn, sizeof(unsigned long long)));
  hipStream_t side; CK(hipStreamCreateWithFlags(&side, hipStreamNonBlocking));

  if (device_flag) {
    SetActiveKernel<<<1, 1>>>(d_state, 1u); CK(hipStreamSynchronize(0));   // active=1 (device)
    DevHelperKernel<<<blocks, 256, 0, side>>>(d_state, d_kill, d_burn);    // helper polls DEVICE flag
  } else {
    *h_active = 1;                                                          // host sets flag
    HostHelperKernel<<<blocks, 256, 0, side>>>((volatile int*)d_active_host, d_kill, d_burn);
  }
  CK(hipGetLastError());

  std::this_thread::sleep_for(std::chrono::milliseconds(200));  // let the helper get running

  if (device_flag) { SetActiveKernel<<<1, 1>>>(d_state, 0u); CK(hipGetLastError()); }  // Stop on stream 0
  else             { *h_active = 0; }                                                     // host clears flag

  const double t0 = NowMs();
  bool exited = false;
  for (;;) {
    if (hipStreamQuery(side) == hipSuccess) { exited = true; break; }
    if (NowMs() - t0 > timeout_ms) break;
    std::this_thread::sleep_for(std::chrono::milliseconds(1));
  }
  *h_kill = 1; hipStreamSynchronize(side);  // always retire the helper

  if (exited) std::printf("  %-24s helper EXITED in %6.1f ms -> flag OBSERVED\n", label, NowMs() - t0);
  else        std::printf("  %-24s helper STUCK (>%.0f ms) -> flag NOT observed\n", label, timeout_ms);
  std::fflush(stdout);

  hipStreamDestroy(side); hipFree(d_state); hipFree(d_burn);
  hipFreeHost(h_kill); hipFreeHost(h_active);
  return exited;
}

int main(int argc, char** argv) {
  _putenv_s("HSA_USERPTR_FOR_PAGED_MEM", "0");
  _putenv_s("HSA_USE_SVM", "0");
  _putenv_s("GPU_PINNED_MIN_XFER_SIZE", "65536");

  const int spin_blocks = (argc > 1) ? std::atoi(argv[1]) : 1;
  const double timeout_ms = 4000.0;

  hipDeviceProp_t prop; CK(hipGetDeviceProperties(&prop, 0));
  std::printf("device: %s\n", prop.name);
  std::printf("concurrentKernels=%d  asyncEngineCount=%d  spin_blocks=%d\n\n",
              prop.concurrentKernels, prop.asyncEngineCount, spin_blocks);
  std::fflush(stdout);

  // Baseline: finite work alone on the default stream (warms module load).
  {
    int* d_out = nullptr; CK(hipMalloc(&d_out, sizeof(int)));
    CK(hipMemset(d_out, 0, sizeof(int)));
    const double t = NowMs();
    FiniteKernel<<<1, 32>>>(d_out); CK(hipStreamSynchronize(0));
    std::printf("  %-24s baseline finite %.1f ms\n\n", "baseline (no spin)", NowMs() - t);
    hipFree(d_out);
  }

  // A: main on the legacy default stream (0) -- mirrors the engine today.
  Report("A main=legacy-default-0",
         RunScenario((hipStream_t)0, spin_blocks, timeout_ms));

  // B: main on an explicit non-blocking stream -- the proposed fix.
  hipStream_t main_nb; CK(hipStreamCreateWithFlags(&main_nb, hipStreamNonBlocking));
  Report("B main=non-blocking",
         RunScenario(main_nb, spin_blocks, timeout_ms));
  hipStreamDestroy(main_nb);

  // C: control -- spin and finite on the SAME stream (must serialize -> TIMEOUT).
  hipStream_t main_c; CK(hipStreamCreateWithFlags(&main_c, hipStreamNonBlocking));
  Report("C same-stream control",
         RunScenario(main_c, spin_blocks, timeout_ms, /*same_stream=*/true));
  hipStreamDestroy(main_c);

  // D/E: can a persistent helper observe a termination flag cleared by another
  // agent? D = device flag cleared by a stream-0 kernel (engine's Stop path);
  // E = host-mapped flag cleared by the host (control).
  std::printf("\n");
  bool d_ok = RunFlagScenario("D device-flag stop", /*device_flag=*/true, spin_blocks, timeout_ms);
  bool e_ok = RunFlagScenario("E host-flag stop", /*device_flag=*/false, spin_blocks, timeout_ms);

  std::printf("\nInterpretation:\n");
  std::printf("  D NOT observed + E observed => the driver does not propagate\n");
  std::printf("    device-scope atomics between concurrent kernels; the lookahead\n");
  std::printf("    helper can neither prefetch nor be stopped on Windows -> disable it.\n");
  std::printf("  D observed => device-scope atomics work; the engine hang is elsewhere.\n");
  std::printf("  (A/B/C above test stream concurrency; D/E test cross-kernel flags.)\n");
  std::printf("\nVERDICT: %s\n",
              (!d_ok && e_ok) ? "disable lookahead on Windows (device-scope atomics broken)"
              : d_ok          ? "device-scope atomics OK -> keep investigating, lookahead may be keepable"
                              : "unexpected (both stuck)");
  CK(hipDeviceSynchronize());
  return 0;
}
