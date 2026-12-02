// Windows POSIX compatibility layer for the Crucible engine.
//
// This header is included (through the drop-in <unistd.h>, <sys/mman.h>, ...
// shims in this directory) by the engine's host code. It must be parseable by
// BOTH the host pass and the gfx1151 device pass of hipcc, because the engine
// is one unity translation unit (engine.hip) that holds host and device code.
// Therefore this header only declares POSIX types, macros and functions; it
// never includes <windows.h>. The implementations live in compat/win32_shim.cpp,
// a host-only translation unit that does include <windows.h>.
//
// MSVC already declares open/read/write/close/dup/dup2/unlink/rename/chmod/
// getpid (as deprecated non-underscore names). We use those directly for plain
// file I/O and only declare the POSIX calls MSVC lacks. The three calls whose
// semantics MSVC gets wrong for us (open: O_DIRECTORY/O_PATH; fstat/stat:
// 32-bit st_size) are redirected to crucible_* implementations by macros below.
#pragma once

#if defined(_WIN32)

#include <cstddef>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <ctime>
#include <errno.h>
#include <io.h>
#include <fcntl.h>
#include <direct.h>
#include <process.h>
#include <sys/stat.h>
#include <sys/types.h>
#include <time.h>

// ---- basic POSIX types ----------------------------------------------------
#ifndef _SSIZE_T_DEFINED
#define _SSIZE_T_DEFINED
typedef long long ssize_t;
#endif
#ifndef _PID_T_DEFINED
#define _PID_T_DEFINED
typedef int pid_t;
#endif
// MSVC's <sys/types.h> defines off_t as 32-bit `long` (and sets _OFF_T_DEFINED).
// The engine and Linux use 64-bit file offsets (safetensors shards and state files
// exceed 2 GiB), so force off_t to 64-bit for all code after this header. It maps to
// a single-token typedef so the engine's `off_t(x)` function-style casts stay valid.
// <sys/types.h> is include-guarded and already pulled in above, so its own
// `typedef ... off_t` will not run again after this macro.
typedef long long crucible_off_t;
#ifdef off_t
#undef off_t
#endif
#define off_t crucible_off_t
#ifndef _UID_T_DEFINED
#define _UID_T_DEFINED
typedef unsigned int uid_t;
#endif
#ifndef _GID_T_DEFINED
#define _GID_T_DEFINED
typedef unsigned int gid_t;
#endif
#ifndef _MODE_T_DEFINED
#define _MODE_T_DEFINED
typedef unsigned int mode_t;
#endif
#ifndef _TIMEVAL_DEFINED
#define _TIMEVAL_DEFINED
struct timeval {
  long tv_sec;
  long tv_usec;
};
#endif

// ---- file open flags missing from <fcntl.h> -------------------------------
#ifndef O_CLOEXEC
#define O_CLOEXEC 0
#endif
#ifndef O_NOFOLLOW
#define O_NOFOLLOW 0
#endif
#ifndef O_NONBLOCK
#define O_NONBLOCK 0
#endif
#ifndef O_DIRECT
#define O_DIRECT 0
#endif
#ifndef O_SYNC
#define O_SYNC 0
#endif
// Sentinel bits crucible_open recognises and masks before the CRT call.
#ifndef O_DIRECTORY
#define O_DIRECTORY 0x02000000
#endif
#ifndef O_PATH
#define O_PATH 0x04000000
#endif

#ifndef STDIN_FILENO
#define STDIN_FILENO 0
#endif
#ifndef STDOUT_FILENO
#define STDOUT_FILENO 1
#endif
#ifndef STDERR_FILENO
#define STDERR_FILENO 2
#endif

// ---- openat / fstatat -----------------------------------------------------
#ifndef AT_FDCWD
#define AT_FDCWD (-100)
#endif
#ifndef AT_SYMLINK_NOFOLLOW
#define AT_SYMLINK_NOFOLLOW 0x100
#endif
#ifndef AT_REMOVEDIR
#define AT_REMOVEDIR 0x200
#endif
#ifndef AT_EMPTY_PATH
#define AT_EMPTY_PATH 0x1000
#endif

// ---- permission / file-type macros missing from <sys/stat.h> --------------
#ifndef S_IFLNK
#define S_IFLNK 0xA000
#endif
#ifndef S_IRUSR
#define S_IRUSR 0000400
#endif
#ifndef S_IWUSR
#define S_IWUSR 0000200
#endif
#ifndef S_IXUSR
#define S_IXUSR 0000100
#endif
#ifndef S_IRWXU
#define S_IRWXU (S_IRUSR | S_IWUSR | S_IXUSR)
#endif
#ifndef S_IRGRP
#define S_IRGRP 0000040
#endif
#ifndef S_IWGRP
#define S_IWGRP 0000020
#endif
#ifndef S_IXGRP
#define S_IXGRP 0000010
#endif
#ifndef S_IROTH
#define S_IROTH 0000004
#endif
#ifndef S_IWOTH
#define S_IWOTH 0000002
#endif
#ifndef S_IXOTH
#define S_IXOTH 0000001
#endif
#ifndef S_ISVTX
#define S_ISVTX 0001000
#endif
#ifndef S_ISREG
#define S_ISREG(m) (((m) & S_IFMT) == S_IFREG)
#endif
#ifndef S_ISDIR
#define S_ISDIR(m) (((m) & S_IFMT) == S_IFDIR)
#endif
#ifndef S_ISLNK
#define S_ISLNK(m) (((m) & S_IFMT) == S_IFLNK)
#endif

// ---- 64-bit stat ----------------------------------------------------------
// MSVC's struct stat has a 32-bit st_size, which cannot describe the multi-GB
// safetensors shards. The engine's `struct stat` is redirected here (see the
// `stat` macro at the bottom of this header) to this 64-bit layout, whose field
// names match the POSIX names the engine reads (st_size, st_mode, st_mtim, ...).
struct crucible_stat_t {
  unsigned long long st_dev;
  unsigned long long st_ino;
  unsigned int st_mode;
  unsigned int st_nlink;
  unsigned int st_uid;
  unsigned int st_gid;
  unsigned long long st_rdev;
  long long st_size;
  long st_blksize;
  long long st_blocks;
  struct timespec st_atim;
  struct timespec st_mtim;
  struct timespec st_ctim;
};

// ---- vectored I/O ---------------------------------------------------------
#ifndef _IOVEC_DEFINED
#define _IOVEC_DEFINED
struct iovec {
  void* iov_base;
  size_t iov_len;
};
#endif

// ---- statvfs --------------------------------------------------------------
#ifndef _STATVFS_DEFINED
#define _STATVFS_DEFINED
struct statvfs {
  unsigned long f_bsize;
  unsigned long f_frsize;
  unsigned long long f_blocks;
  unsigned long long f_bfree;
  unsigned long long f_bavail;
  unsigned long long f_files;
  unsigned long long f_ffree;
  unsigned long long f_favail;
  unsigned long f_fsid;
  unsigned long f_flag;
  unsigned long f_namemax;
};
#endif

// ---- poll -----------------------------------------------------------------
#ifndef _POLL_STRUCT_POLLFD
#define _POLL_STRUCT_POLLFD
struct pollfd {
  int fd;
  short events;
  short revents;
};
#endif
#ifndef POLLIN
#define POLLIN 0x0001
#endif
#ifndef POLLPRI
#define POLLPRI 0x0002
#endif
#ifndef POLLOUT
#define POLLOUT 0x0004
#endif
#ifndef POLLERR
#define POLLERR 0x0008
#endif
#ifndef POLLHUP
#define POLLHUP 0x0010
#endif
#ifndef POLLNVAL
#define POLLNVAL 0x0020
#endif

// ---- resource limits (grammar helper child) -------------------------------
#ifndef _RLIMIT_DEFINED
#define _RLIMIT_DEFINED
struct rlimit {
  unsigned long long rlim_cur;
  unsigned long long rlim_max;
};
#endif
#ifndef _RUSAGE_DEFINED
#define _RUSAGE_DEFINED
struct rusage {
  struct timeval ru_utime;
  struct timeval ru_stime;
  long long ru_maxrss;
  long long ru_majflt;
  long long ru_minflt;
};
#endif
#ifndef RUSAGE_SELF
#define RUSAGE_SELF 0
#endif
#ifndef RUSAGE_CHILDREN
#define RUSAGE_CHILDREN (-1)
#endif
#ifndef RUSAGE_THREAD
#define RUSAGE_THREAD 1
#endif
#ifndef PRIO_PROCESS
#define PRIO_PROCESS 0
#endif
#ifndef _ID_T_DEFINED
#define _ID_T_DEFINED
typedef unsigned long long id_t;
#endif
#ifndef RLIMIT_CPU
#define RLIMIT_CPU 0
#endif
#ifndef RLIMIT_FSIZE
#define RLIMIT_FSIZE 1
#endif
#ifndef RLIMIT_DATA
#define RLIMIT_DATA 2
#endif
#ifndef RLIMIT_STACK
#define RLIMIT_STACK 3
#endif
#ifndef RLIMIT_CORE
#define RLIMIT_CORE 4
#endif
#ifndef RLIMIT_AS
#define RLIMIT_AS 5
#endif
#ifndef RLIM_INFINITY
#define RLIM_INFINITY (~0ull)
#endif

// ---- wait -----------------------------------------------------------------
#ifndef WNOHANG
#define WNOHANG 1
#endif
#ifndef WIFEXITED
#define WIFEXITED(s) (((s) & 0x7f) == 0)
#endif
#ifndef WEXITSTATUS
#define WEXITSTATUS(s) (((s) >> 8) & 0xff)
#endif
#ifndef WIFSIGNALED
#define WIFSIGNALED(s) (((s) & 0x7f) != 0 && ((s) & 0x7f) != 0x7f)
#endif
#ifndef WTERMSIG
#define WTERMSIG(s) ((s) & 0x7f)
#endif

// ---- sockets (only what the grammar helper needs) -------------------------
#ifndef AF_UNIX
#define AF_UNIX 1
#endif
#ifndef SOCK_STREAM
#define SOCK_STREAM 1
#endif
#ifndef SOCK_CLOEXEC
#define SOCK_CLOEXEC 0x8000
#endif

// ---- signals --------------------------------------------------------------
#include <signal.h>
#ifndef SIGKILL
#define SIGKILL 9
#endif
#ifndef SIGXCPU
#define SIGXCPU 24
#endif
#ifndef SIGUSR1
#define SIGUSR1 30
#endif
#ifndef SIGUSR2
#define SIGUSR2 31
#endif
#ifndef SIGPIPE
#define SIGPIPE 13
#endif
#ifndef SIGHUP
#define SIGHUP 1
#endif
#ifndef SIGALRM
#define SIGALRM 14
#endif
#ifndef SIGWINCH
#define SIGWINCH 28
#endif
#ifndef SA_RESTART
#define SA_RESTART 0x1
#endif
#ifndef SA_SIGINFO
#define SA_SIGINFO 0x4
#endif
#ifndef _SIGINFO_T_DEFINED
#define _SIGINFO_T_DEFINED
typedef struct {
  int si_signo;
  int si_code;
} siginfo_t;
#endif
typedef unsigned long sigset_t;
struct sigaction {
  void (*sa_handler)(int);
  void (*sa_sigaction)(int, siginfo_t*, void*);
  sigset_t sa_mask;
  int sa_flags;
};
static __inline void sigemptyset(sigset_t* s) { *s = 0; }
static __inline void sigfillset(sigset_t* s) { *s = ~0ul; }

// ---- mmap -----------------------------------------------------------------
#ifndef PROT_NONE
#define PROT_NONE 0x0
#endif
#ifndef PROT_READ
#define PROT_READ 0x1
#endif
#ifndef PROT_WRITE
#define PROT_WRITE 0x2
#endif
#ifndef PROT_EXEC
#define PROT_EXEC 0x4
#endif
#ifndef MAP_PRIVATE
#define MAP_PRIVATE 0x02
#endif
#ifndef MAP_SHARED
#define MAP_SHARED 0x01
#endif
#ifndef MAP_ANONYMOUS
#define MAP_ANONYMOUS 0x20
#endif
#ifndef MAP_FAILED
#define MAP_FAILED ((void*)-1)
#endif
#ifndef MADV_NORMAL
#define MADV_NORMAL 0
#endif
#ifndef MADV_RANDOM
#define MADV_RANDOM 1
#endif
#ifndef MADV_SEQUENTIAL
#define MADV_SEQUENTIAL 2
#endif
#ifndef MADV_WILLNEED
#define MADV_WILLNEED 3
#endif
#ifndef MADV_DONTNEED
#define MADV_DONTNEED 4
#endif
#ifndef POSIX_FADV_NORMAL
#define POSIX_FADV_NORMAL 0
#endif
#ifndef POSIX_FADV_RANDOM
#define POSIX_FADV_RANDOM 1
#endif
#ifndef POSIX_FADV_SEQUENTIAL
#define POSIX_FADV_SEQUENTIAL 2
#endif
#ifndef POSIX_FADV_WILLNEED
#define POSIX_FADV_WILLNEED 3
#endif
#ifndef POSIX_FADV_DONTNEED
#define POSIX_FADV_DONTNEED 6
#endif

// ---- flock ----------------------------------------------------------------
#ifndef LOCK_SH
#define LOCK_SH 1
#endif
#ifndef LOCK_EX
#define LOCK_EX 2
#endif
#ifndef LOCK_NB
#define LOCK_NB 4
#endif
#ifndef LOCK_UN
#define LOCK_UN 8
#endif

// ---- sysconf / clock names ------------------------------------------------
#ifndef _SC_PAGESIZE
#define _SC_PAGESIZE 3
#endif
#ifndef EDQUOT
#define EDQUOT 122
#endif
#ifndef EDQUOT_BACKING
#define EDQUOT_BACKING EDQUOT
#endif
#ifndef CLOCK_MONOTONIC
#define CLOCK_MONOTONIC 1
#endif
#ifndef CLOCK_REALTIME
#define CLOCK_REALTIME 0
#endif
#ifndef CLOCK_PROCESS_CPUTIME_ID
#define CLOCK_PROCESS_CPUTIME_ID 2
#endif

// ---- path argument (narrow char* or wide wchar_t*) ------------------------
// std::filesystem::path::c_str() is wchar_t* on Windows but char* on Linux, and
// the engine passes it to these calls. cpath binds to either form; the shim
// converts to UTF-8/UTF-16 as needed.
struct cpath {
  const char* narrow;
  const wchar_t* wide;
  cpath(const char* p) : narrow(p), wide(nullptr) {}
  cpath(const wchar_t* p) : narrow(nullptr), wide(p) {}
};

// ---- function declarations (implemented in compat/win32_shim.cpp) ---------
// Plain file I/O (read/write/close/dup/dup2/getpid) uses MSVC's own. The calls
// MSVC lacks, or gets wrong for us (64-bit st_size, directory opens, wide
// paths), are declared here with C++ linkage so they can take a cpath.

// 64-bit / directory-aware stat and open.
int crucible_open(const cpath& path, int flags, ...);
int crucible_stat(const cpath& path, struct crucible_stat_t* st);
int crucible_fstat(int fd, struct crucible_stat_t* st);
int lstat(const cpath& path, struct crucible_stat_t* st);

// Descriptor-relative and positional I/O.
int openat(int dirfd, const cpath& path, int flags, ...);
int renameat(int olddirfd, const cpath& oldpath, int newdirfd, const cpath& newpath);
int unlinkat(int dirfd, const cpath& path, int flags);
int fstatat(int dirfd, const cpath& path, struct crucible_stat_t* st, int flags);
int mkdirat(int dirfd, const cpath& path, mode_t mode);
int fchmod(int fd, mode_t mode);
int futimens(int fd, const struct timespec times[2]);
ssize_t pread(int fd, void* buf, size_t count, off_t offset);
ssize_t pwrite(int fd, const void* buf, size_t count, off_t offset);

// Aligned allocation (MSVC has no std::aligned_alloc; it uses _aligned_malloc).
void* crucible_aligned_alloc(size_t alignment, size_t size);
void crucible_aligned_free(void* ptr);

// unlink/rename/chmod/rmdir wrappers (narrow and wide). rename is NOT macro'd
// (it would corrupt std::filesystem::rename); the engine calls crucible_rename.
int crucible_unlink(const cpath& path);
int crucible_rename(const cpath& from, const cpath& to);
int crucible_chmod(const cpath& path, mode_t mode);
int crucible_rmdir(const cpath& path);
int statvfs(const cpath& path, struct statvfs* buf);

// Synchronisation and truncation.
int fsync(int fd);
int fdatasync(int fd);
int ftruncate(int fd, off_t length);
int flock(int fd, int operation);
int pipe2(int pipefd[2], int flags);

// Memory mapping.
void* mmap(void* addr, size_t length, int prot, int flags, int fd, off_t offset);
int munmap(void* addr, size_t length);
int madvise(void* addr, size_t length, int advice);
int posix_fadvise(int fd, off_t offset, off_t length, int advice);

// Vectored I/O and polling.
ssize_t readv(int fd, const struct iovec* iov, int iovcnt);
ssize_t writev(int fd, const struct iovec* iov, int iovcnt);
int poll(struct pollfd* fds, unsigned long nfds, int timeout);

// Process / identity / time.
uid_t getuid(void);
uid_t geteuid(void);
gid_t getgid(void);
gid_t getegid(void);
long sysconf(int name);
unsigned int usleep(unsigned int usec);
int clock_gettime(int clk_id, struct timespec* tp);
struct tm* localtime_r(const time_t* timep, struct tm* result);
int setenv(const char* name, const char* value, int overwrite);
int unsetenv(const char* name);
char* strsignal(int sig);

// Resource limits and processes (grammar helper).
int getrlimit(int resource, struct rlimit* rl);
int setrlimit(int resource, const struct rlimit* rl);
int getrusage(int who, struct rusage* usage);
int setpriority(int which, id_t who, int prio);
int getpriority(int which, id_t who);
int kill(pid_t pid, int sig);
pid_t wait4(pid_t pid, int* wstatus, int options, struct rusage* usage);
int socketpair(int domain, int type, int protocol, int sv[2]);

// Signals and threads.
int sigaction(int sig, const struct sigaction* act, struct sigaction* oldact);
int pthread_setname_np(void* thread, const char* name);

// Physical memory (GlobalMemoryStatusEx): available and total bytes. Returns 1
// on success, 0 on failure. The gfx1151 APU shares system RAM with the GPU, and
// hipMemGetInfo misreports free on the Windows driver, so the engine reads
// physical memory instead (see compat/meminfo.h).
int crucible_host_memory(unsigned long long* avail_bytes, unsigned long long* total_bytes);

// The process environment (the engine reads ::environ for the settings record).
// MSVC defines `environ` as a macro to `(*__p__environ())`, which cannot follow
// a `::` qualifier; drop it and expose a real global the shim initialises.
#ifdef environ
#undef environ
#endif
extern char** environ;

// ---- macro redirects ------------------------------------------------------
// `stat`/`fstat` are never bare identifiers in the engine. `unlink`/`chmod`/
// `rmdir` are not std::filesystem names. `open` and `rename` are NOT macro'd
// (they collide with spec_.open() and std::filesystem::rename); the engine uses
// openat()/crucible_rename() at the few sites that need wide or directory paths.
#define stat crucible_stat_t
#define fstat crucible_fstat
#define unlink crucible_unlink
#define chmod crucible_chmod
#define rmdir crucible_rmdir

#endif  // _WIN32
