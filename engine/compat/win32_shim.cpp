// win32_shim.cpp - host-only Win32 implementations of the POSIX surface declared
// in compat/win/compat_win.h.
//
// This is the ONLY translation unit in the port that includes <windows.h>. The
// engine (engine.hip) includes compat/win/compat_win.h through the drop-in
// <unistd.h>/<sys/mman.h>/... shims and only sees the declarations there, so the
// gfx1151 device pass never has to parse <windows.h>.
//
// It is compiled host-only (no --offload-arch) with the same clang/MSVC ABI the
// engine uses, so the C++-mangled symbols match the engine's references.

#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <psapi.h>

#include <errno.h>
#include <io.h>
#include <fcntl.h>
#include <direct.h>
#include <process.h>
#include <malloc.h>
#include <sys/stat.h>
#include <sys/types.h>
#include <time.h>
#include <signal.h>

#include <cstdarg>
#include <cstdio>
#include <cstdlib>
#include <string>
#include <vector>
#include <unordered_map>
#include <mutex>

// windows.h defines LOCK_SH/LOCK_EX/LOCK_NB (for LockFile) with values that do
// NOT match the POSIX flock() constants the engine compiles its flock() calls
// against (the engine only sees compat's values). Drop windows.h's so compat's
// definitions win and both translation units agree.
#ifdef LOCK_SH
#undef LOCK_SH
#endif
#ifdef LOCK_EX
#undef LOCK_EX
#endif
#ifdef LOCK_NB
#undef LOCK_NB
#endif
#ifdef LOCK_UN
#undef LOCK_UN
#endif

#include "compat/win/compat_win.h"

// The shim defines every function by its real name (crucible_stat, ...); the
// stat/unlink/chmod/rmdir/fstat macros exist only for the engine's call sites.
// Remove them here so they cannot corrupt the winsock headers or our own code.
#undef stat
#undef fstat
#undef unlink
#undef chmod
#undef rmdir

// winsock2 also declares `struct pollfd` (with a SOCKET fd) and `struct timeval`.
// The engine and this shim must agree on compat's `struct pollfd` (int fd), so
// rename winsock's struct tags out of the way; we only use WSAPoll via WSAPOLLFD.
#define pollfd crucible_wsapollfd_
#define timeval crucible_wstimeval_
#include <winsock2.h>
#include <ws2tcpip.h>
#undef pollfd
#undef timeval

#ifndef ENOSYS
#define ENOSYS 40
#endif
#ifndef EWOULDBLOCK
#define EWOULDBLOCK 10038
#endif

namespace {

// ---- path conversion ------------------------------------------------------
std::wstring ToWide(const cpath& p) {
  if (p.wide) return std::wstring(p.wide);
  if (p.narrow) {
    int n = MultiByteToWideChar(CP_UTF8, 0, p.narrow, -1, nullptr, 0);
    if (n <= 0) return std::wstring();
    std::wstring w(static_cast<size_t>(n - 1), L'\0');
    MultiByteToWideChar(CP_UTF8, 0, p.narrow, -1, &w[0], n);
    return w;
  }
  return std::wstring();
}

bool IsAbsoluteW(const std::wstring& w) {
  if (w.size() >= 2 && w[1] == L':') return true;  // C:\... or C:/...
  if (w.size() >= 1 && (w[0] == L'\\' || w[0] == L'/')) return true;
  return false;
}

std::wstring FinalPathW(HANDLE h) {
  wchar_t buf[4096];
  DWORD n = GetFinalPathNameByHandleW(h, buf, 4096, 0);
  std::wstring p;
  if (n > 0 && n < std::size(buf)) p.assign(buf, n);
  if (p.rfind(L"\\\\?\\", 0) == 0) p.erase(0, 4);  // strip \\?\ prefix
  return p;
}

std::wstring JoinPathW(const std::wstring& dir, const std::wstring& child) {
  if (child.empty()) return dir;
  if (IsAbsoluteW(child)) return child;
  std::wstring out = dir;
  if (!out.empty() && out.back() != L'\\' && out.back() != L'/') out.push_back(L'\\');
  out += child;
  return out;
}

// Resolve a possibly-relative path against a directory fd (AT_FDCWD => cwd).
std::wstring ResolveW(int dirfd, const cpath& p) {
  std::wstring w = ToWide(p);
  if (dirfd == AT_FDCWD || IsAbsoluteW(w)) return w;
  HANDLE dh = reinterpret_cast<HANDLE>(_get_osfhandle(dirfd));
  if (dh == INVALID_HANDLE_VALUE || dh == nullptr) return w;
  return JoinPathW(FinalPathW(dh), w);
}

// ---- time conversion ------------------------------------------------------
void FileTimeToTimespec(const FILETIME& ft, struct timespec* ts) {
  ULARGE_INTEGER u;
  u.LowPart = ft.dwLowDateTime;
  u.HighPart = ft.dwHighDateTime;
  // FILETIME is 100ns intervals since 1601; Unix epoch offset is 11644473600s.
  const unsigned long long kEpoch1601To1970 = 116444736000000000ull;
  unsigned long long ns100 = (u.QuadPart > kEpoch1601To1970) ? (u.QuadPart - kEpoch1601To1970) : 0;
  ts->tv_sec = static_cast<time_t>(ns100 / 10000000ull);
  ts->tv_nsec = static_cast<long>((ns100 % 10000000ull) * 100);
}

void FileTimeToTimeval(const FILETIME& ft, struct timeval* tv) {
  ULARGE_INTEGER u;
  u.LowPart = ft.dwLowDateTime;
  u.HighPart = ft.dwHighDateTime;
  tv->tv_sec = static_cast<long>(u.QuadPart / 10000000ull);
  tv->tv_usec = static_cast<long>((u.QuadPart % 10000000ull) / 10);
}

void TimespecToFileTime(const struct timespec& ts, FILETIME* ft) {
  const unsigned long long kEpoch1601To1970 = 116444736000000000ull;
  ULARGE_INTEGER u;
  u.QuadPart = kEpoch1601To1970 + static_cast<unsigned long long>(ts.tv_sec) * 10000000ull +
               static_cast<unsigned long long>(ts.tv_nsec) / 100ull;
  ft->dwLowDateTime = u.LowPart;
  ft->dwHighDateTime = u.HighPart;
}

// ---- stat filling ---------------------------------------------------------
void FillStatFromInfo(const BY_HANDLE_FILE_INFORMATION& bi, crucible_stat_t* st) {
  st->st_dev = bi.dwVolumeSerialNumber;
  st->st_ino = (static_cast<unsigned long long>(bi.nFileIndexHigh) << 32) | bi.nFileIndexLow;
  unsigned int mode = 0;
  if (bi.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) mode |= S_IFLNK | 0777;
  else if (bi.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) mode |= S_IFDIR | 0755;
  else mode |= S_IFREG | 0644;
  st->st_mode = mode;
  st->st_nlink = bi.nNumberOfLinks ? bi.nNumberOfLinks : 1;
  st->st_uid = 0;
  st->st_gid = 0;
  st->st_rdev = 0;
  st->st_size = (static_cast<long long>(bi.nFileSizeHigh) << 32) | bi.nFileSizeLow;
  st->st_blksize = 4096;
  st->st_blocks = (st->st_size + 511) / 512;
  FileTimeToTimespec(bi.ftLastAccessTime, &st->st_atim);
  FileTimeToTimespec(bi.ftLastWriteTime, &st->st_mtim);
  FileTimeToTimespec(bi.ftCreationTime, &st->st_ctim);
}

int StatPathW(const std::wstring& wpath, crucible_stat_t* st, bool follow) {
  DWORD flags = FILE_FLAG_BACKUP_SEMANTICS | (follow ? 0 : FILE_FLAG_OPEN_REPARSE_POINT);
  HANDLE h = CreateFileW(wpath.c_str(), 0, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                         nullptr, OPEN_EXISTING, flags, nullptr);
  if (h == INVALID_HANDLE_VALUE) return -1;
  BY_HANDLE_FILE_INFORMATION bi;
  BOOL ok = GetFileInformationByHandle(h, &bi);
  CloseHandle(h);
  if (!ok) return -1;
  FillStatFromInfo(bi, st);
  return 0;
}

// ---- open -----------------------------------------------------------------
int OpenHandleTo(const std::wstring& wpath, int flags, mode_t mode) {
  DWORD access = 0;
  bool is_dir = (flags & O_DIRECTORY) != 0 || (flags & O_PATH) != 0;
  if (is_dir) {
    access = 0;  // query-only; directories do not grant data access
  } else if (flags & O_RDWR) {
    access = GENERIC_READ | GENERIC_WRITE;
  } else if (flags & O_WRONLY) {
    access = GENERIC_WRITE;
  } else {
    access = GENERIC_READ;
  }
  if ((flags & O_APPEND) && !is_dir) access |= FILE_APPEND_DATA;

  DWORD disp;
  if (flags & O_CREAT) disp = (flags & O_EXCL) ? CREATE_NEW : OPEN_ALWAYS;
  else disp = OPEN_EXISTING;

  DWORD attrs = FILE_FLAG_BACKUP_SEMANTICS;  // allow opening directories too

  HANDLE h = CreateFileW(wpath.c_str(), access,
                         FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, disp,
                         attrs, nullptr);
  if (h == INVALID_HANDLE_VALUE) return -1;
  if ((flags & O_TRUNC) && !is_dir) {
    SetFilePointer(h, 0, nullptr, FILE_BEGIN);
    SetEndOfFile(h);
  }
  (void)mode;
  int fd = _open_osfhandle(reinterpret_cast<intptr_t>(h), _O_BINARY | _O_NOINHERIT);
  if (fd < 0) {
    CloseHandle(h);
    return -1;
  }
  return fd;
}

// ---- mmap bookkeeping -----------------------------------------------------
std::mutex g_map_mu;
std::unordered_map<void*, void*> g_maps;  // returned ptr -> view base

// ---- winsock init ---------------------------------------------------------
struct WsaInit {
  WsaInit() {
    WSADATA d;
    WSAStartup(MAKEWORD(2, 2), &d);
  }
} g_wsa;

// ---- environment ----------------------------------------------------------
void SyncEnviron() { environ = _environ; }

}  // namespace

// The process environment global (compat declares `extern char** environ`).
char** environ = nullptr;
namespace {
struct EnvironInit {
  EnvironInit() { SyncEnviron(); }
} g_environ_init;
}  // namespace

// ---- 64-bit / directory-aware stat and open -------------------------------
int crucible_open(const cpath& path, int flags, ...) {
  mode_t mode = 0;
  if (flags & O_CREAT) {
    va_list ap;
    va_start(ap, flags);
    mode = static_cast<mode_t>(va_arg(ap, int));
    va_end(ap);
  }
  return OpenHandleTo(ToWide(path), flags, mode);
}

int crucible_stat(const cpath& path, struct crucible_stat_t* st) {
  return StatPathW(ToWide(path), st, /*follow=*/true);
}

int crucible_fstat(int fd, struct crucible_stat_t* st) {
  HANDLE h = reinterpret_cast<HANDLE>(_get_osfhandle(fd));
  if (h == INVALID_HANDLE_VALUE) return -1;
  BY_HANDLE_FILE_INFORMATION bi;
  if (!GetFileInformationByHandle(h, &bi)) return -1;
  FillStatFromInfo(bi, st);
  return 0;
}

int lstat(const cpath& path, struct crucible_stat_t* st) {
  return StatPathW(ToWide(path), st, /*follow=*/false);
}

// ---- descriptor-relative and positional I/O -------------------------------
int openat(int dirfd, const cpath& path, int flags, ...) {
  mode_t mode = 0;
  if (flags & O_CREAT) {
    va_list ap;
    va_start(ap, flags);
    mode = static_cast<mode_t>(va_arg(ap, int));
    va_end(ap);
  }
  return OpenHandleTo(ResolveW(dirfd, path), flags, mode);
}

int renameat(int olddirfd, const cpath& oldpath, int newdirfd, const cpath& newpath) {
  std::wstring from = ResolveW(olddirfd, oldpath);
  std::wstring to = ResolveW(newdirfd, newpath);
  if (MoveFileExW(from.c_str(), to.c_str(), MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH))
    return 0;
  return -1;
}

int unlinkat(int dirfd, const cpath& path, int flags) {
  std::wstring w = ResolveW(dirfd, path);
  BOOL ok = (flags & AT_REMOVEDIR) ? RemoveDirectoryW(w.c_str()) : DeleteFileW(w.c_str());
  return ok ? 0 : -1;
}

int fstatat(int dirfd, const cpath& path, struct crucible_stat_t* st, int flags) {
  return StatPathW(ResolveW(dirfd, path), st, (flags & AT_SYMLINK_NOFOLLOW) ? false : true);
}

int mkdirat(int dirfd, const cpath& path, mode_t mode) {
  (void)mode;
  std::wstring w = ResolveW(dirfd, path);
  if (CreateDirectoryW(w.c_str(), nullptr)) return 0;
  DWORD e = GetLastError();
  if (e == ERROR_ALREADY_EXISTS) { errno = EEXIST; return -1; }
  return -1;
}

int fchmod(int fd, mode_t mode) { (void)fd; (void)mode; return 0; }

int futimens(int fd, const struct timespec times[2]) {
  HANDLE h = reinterpret_cast<HANDLE>(_get_osfhandle(fd));
  if (h == INVALID_HANDLE_VALUE) return -1;
  FILETIME atime, mtime;
  FILETIME* pa = nullptr;
  FILETIME* pm = nullptr;
  if (times) {
    TimespecToFileTime(times[0], &atime);
    TimespecToFileTime(times[1], &mtime);
    pa = &atime;
    pm = &mtime;
  } else {
    GetSystemTimeAsFileTime(&atime);
    mtime = atime;
    pa = &atime;
    pm = &mtime;
  }
  return SetFileTime(h, nullptr, pa, pm) ? 0 : -1;
}

ssize_t pread(int fd, void* buf, size_t count, off_t offset) {
  HANDLE h = reinterpret_cast<HANDLE>(_get_osfhandle(fd));
  if (h == INVALID_HANDLE_VALUE) return -1;
  OVERLAPPED ov;
  ZeroMemory(&ov, sizeof(ov));
  ov.Offset = static_cast<DWORD>(offset & 0xffffffff);
  ov.OffsetHigh = static_cast<DWORD>((offset >> 32) & 0xffffffff);
  DWORD read = 0;
  if (!ReadFile(h, buf, static_cast<DWORD>(count), &read, &ov)) return -1;
  return static_cast<ssize_t>(read);
}

ssize_t pwrite(int fd, const void* buf, size_t count, off_t offset) {
  HANDLE h = reinterpret_cast<HANDLE>(_get_osfhandle(fd));
  if (h == INVALID_HANDLE_VALUE) return -1;
  OVERLAPPED ov;
  ZeroMemory(&ov, sizeof(ov));
  ov.Offset = static_cast<DWORD>(offset & 0xffffffff);
  ov.OffsetHigh = static_cast<DWORD>((offset >> 32) & 0xffffffff);
  DWORD written = 0;
  if (!WriteFile(h, buf, static_cast<DWORD>(count), &written, &ov)) return -1;
  return static_cast<ssize_t>(written);
}

// ---- aligned allocation ---------------------------------------------------
void* crucible_aligned_alloc(size_t alignment, size_t size) {
  return _aligned_malloc(size, alignment);
}
void crucible_aligned_free(void* ptr) { _aligned_free(ptr); }

// ---- unlink/rename/chmod/rmdir/statvfs ------------------------------------
int crucible_unlink(const cpath& path) { return DeleteFileW(ToWide(path).c_str()) ? 0 : -1; }

int crucible_rename(const cpath& from, const cpath& to) {
  if (MoveFileExW(ToWide(from).c_str(), ToWide(to).c_str(),
                  MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH))
    return 0;
  return -1;
}

int crucible_chmod(const cpath& path, mode_t mode) {
  std::wstring w = ToWide(path);
  DWORD attr = GetFileAttributesW(w.c_str());
  if (attr == INVALID_FILE_ATTRIBUTES) return -1;
  if (mode & S_IWUSR) attr &= ~FILE_ATTRIBUTE_READONLY;
  else attr |= FILE_ATTRIBUTE_READONLY;
  return SetFileAttributesW(w.c_str(), attr) ? 0 : -1;
}

int crucible_rmdir(const cpath& path) { return RemoveDirectoryW(ToWide(path).c_str()) ? 0 : -1; }

int statvfs(const cpath& path, struct statvfs* buf) {
  std::wstring w = ToWide(path);
  // GetDiskFreeSpaceExW wants a root or existing dir; walk up to an existing one.
  ULARGE_INTEGER free_avail, total, total_free;
  if (!GetDiskFreeSpaceExW(w.c_str(), &free_avail, &total, &total_free)) {
    // Try the drive root of the path.
    if (w.size() >= 2 && w[1] == L':') {
      std::wstring root = w.substr(0, 2) + L"\\";
      if (!GetDiskFreeSpaceExW(root.c_str(), &free_avail, &total, &total_free)) return -1;
    } else {
      return -1;
    }
  }
  const unsigned long long bs = 4096;
  ZeroMemory(buf, sizeof(*buf));
  buf->f_bsize = bs;
  buf->f_frsize = bs;
  buf->f_blocks = total.QuadPart / bs;
  buf->f_bfree = total_free.QuadPart / bs;
  buf->f_bavail = free_avail.QuadPart / bs;
  buf->f_namemax = 255;
  return 0;
}

// ---- synchronisation and truncation ---------------------------------------
int fsync(int fd) {
  HANDLE h = reinterpret_cast<HANDLE>(_get_osfhandle(fd));
  if (h == INVALID_HANDLE_VALUE) return -1;
  return FlushFileBuffers(h) ? 0 : -1;
}
int fdatasync(int fd) { return fsync(fd); }

int ftruncate(int fd, off_t length) {
  HANDLE h = reinterpret_cast<HANDLE>(_get_osfhandle(fd));
  if (h == INVALID_HANDLE_VALUE) return -1;
  LARGE_INTEGER li;
  li.QuadPart = length;
  if (!SetFilePointerEx(h, li, nullptr, FILE_BEGIN)) return -1;
  return SetEndOfFile(h) ? 0 : -1;
}

int flock(int fd, int operation) {
  HANDLE h = reinterpret_cast<HANDLE>(_get_osfhandle(fd));
  if (h == INVALID_HANDLE_VALUE) return -1;
  if (operation & LOCK_UN) return UnlockFile(h, 0, 0, 0, 0) ? 0 : -1;
  DWORD flags = 0;
  if (operation & LOCK_EX) flags |= LOCKFILE_EXCLUSIVE_LOCK;
  if (operation & LOCK_NB) flags |= LOCKFILE_FAIL_IMMEDIATELY;
  if (LockFileEx(h, flags, 0, 0xffffffff, 0xffffffff, nullptr)) return 0;
  errno = EWOULDBLOCK;
  return -1;
}

int pipe2(int pipefd[2], int flags) {
  (void)flags;
  int fds[2];
  if (_pipe(fds, 65536, _O_BINARY) != 0) return -1;
  pipefd[0] = fds[0];
  pipefd[1] = fds[1];
  return 0;
}

// ---- memory mapping -------------------------------------------------------
void* mmap(void* addr, size_t length, int prot, int flags, int fd, off_t offset) {
  (void)addr;
  DWORD protect;
  if (prot & PROT_EXEC) {
    if (prot & PROT_WRITE) protect = PAGE_EXECUTE_READWRITE;
    else if (prot & PROT_READ) protect = PAGE_EXECUTE_READ;
    else protect = PAGE_EXECUTE;
  } else if (prot & PROT_WRITE) {
    protect = PAGE_READWRITE;
  } else if (prot & PROT_READ) {
    protect = PAGE_READONLY;
  } else {
    protect = PAGE_NOACCESS;
  }

  HANDLE hmap;
  if (flags & MAP_ANONYMOUS) {
    hmap = CreateFileMappingW(INVALID_HANDLE_VALUE, nullptr, protect,
                              static_cast<DWORD>((static_cast<unsigned long long>(length) >> 32) & 0xffffffff),
                              static_cast<DWORD>(length & 0xffffffff), nullptr);
  } else {
    HANDLE fh = reinterpret_cast<HANDLE>(_get_osfhandle(fd));
    if (fh == INVALID_HANDLE_VALUE) return MAP_FAILED;
    hmap = CreateFileMappingW(fh, nullptr, protect, 0, 0, nullptr);
  }
  if (!hmap) return MAP_FAILED;

  DWORD access;
  if ((flags & MAP_PRIVATE) && !(flags & MAP_SHARED)) access = FILE_MAP_COPY;
  else if (prot & PROT_WRITE) access = FILE_MAP_WRITE;
  else access = FILE_MAP_READ;

  SYSTEM_INFO si;
  GetSystemInfo(&si);
  DWORD gran = si.dwAllocationGranularity;
  off_t base_off = offset - (offset % static_cast<off_t>(gran));
  size_t extra = static_cast<size_t>(offset - base_off);
  LARGE_INTEGER li;
  li.QuadPart = base_off;
  void* view = MapViewOfFile(hmap, access, li.HighPart, li.LowPart, length + extra);
  CloseHandle(hmap);
  if (!view) return MAP_FAILED;
  void* ret = static_cast<char*>(view) + extra;
  {
    std::lock_guard<std::mutex> lk(g_map_mu);
    g_maps[ret] = view;
  }
  return ret;
}

int munmap(void* addr, size_t length) {
  (void)length;
  void* view = nullptr;
  {
    std::lock_guard<std::mutex> lk(g_map_mu);
    auto it = g_maps.find(addr);
    if (it != g_maps.end()) {
      view = it->second;
      g_maps.erase(it);
    }
  }
  if (!view) view = addr;
  return UnmapViewOfFile(view) ? 0 : -1;
}

int madvise(void* addr, size_t length, int advice) { (void)addr; (void)length; (void)advice; return 0; }

int posix_fadvise(int fd, off_t offset, off_t length, int advice) {
  (void)fd; (void)offset; (void)length; (void)advice;
  return 0;
}

// ---- vectored I/O and polling ---------------------------------------------
ssize_t readv(int fd, const struct iovec* iov, int iovcnt) {
  ssize_t total = 0;
  for (int i = 0; i < iovcnt; ++i) {
    ssize_t n = _read(fd, iov[i].iov_base, static_cast<unsigned int>(iov[i].iov_len));
    if (n < 0) return -1;
    total += n;
    if (static_cast<size_t>(n) < iov[i].iov_len) break;
  }
  return total;
}

ssize_t writev(int fd, const struct iovec* iov, int iovcnt) {
  ssize_t total = 0;
  for (int i = 0; i < iovcnt; ++i) {
    ssize_t n = _write(fd, iov[i].iov_base, static_cast<unsigned int>(iov[i].iov_len));
    if (n < 0) return -1;
    total += n;
    if (static_cast<size_t>(n) < iov[i].iov_len) break;
  }
  return total;
}

int poll(struct pollfd* fds, unsigned long nfds, int timeout) {
  std::vector<WSAPOLLFD> w(nfds);
  for (unsigned long i = 0; i < nfds; ++i) {
    w[i].fd = static_cast<SOCKET>(_get_osfhandle(fds[i].fd));
    w[i].events = fds[i].events;
    w[i].revents = 0;
  }
  int r = WSAPoll(w.data(), static_cast<ULONG>(nfds), timeout);
  if (r >= 0) {
    for (unsigned long i = 0; i < nfds; ++i) fds[i].revents = static_cast<short>(w[i].revents);
    return r;
  }
  // Non-socket fds (console/pipe): report the requested events as ready so the
  // caller proceeds to a (blocking) read instead of spinning on an error.
  for (unsigned long i = 0; i < nfds; ++i) fds[i].revents = fds[i].events;
  return static_cast<int>(nfds);
}

// ---- process / identity / time --------------------------------------------
uid_t getuid(void) { return 0; }
uid_t geteuid(void) { return 0; }
gid_t getgid(void) { return 0; }
gid_t getegid(void) { return 0; }

long sysconf(int name) {
  if (name == _SC_PAGESIZE) {
    SYSTEM_INFO si;
    GetSystemInfo(&si);
    return static_cast<long>(si.dwPageSize);
  }
  return -1;
}

int crucible_host_memory(unsigned long long* avail_bytes, unsigned long long* total_bytes) {
  MEMORYSTATUSEX ms;
  ms.dwLength = sizeof(ms);
  if (!GlobalMemoryStatusEx(&ms)) return 0;
  if (avail_bytes) *avail_bytes = ms.ullAvailPhys;
  if (total_bytes) *total_bytes = ms.ullTotalPhys;
  return 1;
}

unsigned int usleep(unsigned int usec) {
  if (usec) Sleep((usec + 999) / 1000);
  return 0;
}

int clock_gettime(int clk_id, struct timespec* tp) {
  if (clk_id == CLOCK_MONOTONIC) {
    static LARGE_INTEGER freq = [] { LARGE_INTEGER f; QueryPerformanceFrequency(&f); return f; }();
    LARGE_INTEGER c;
    QueryPerformanceCounter(&c);
    tp->tv_sec = static_cast<time_t>(c.QuadPart / freq.QuadPart);
    tp->tv_nsec = static_cast<long>(((c.QuadPart % freq.QuadPart) * 1000000000ll) / freq.QuadPart);
    return 0;
  }
  FILETIME ft;
  GetSystemTimePreciseAsFileTime(&ft);
  struct timespec ts;
  FileTimeToTimespec(ft, &ts);
  *tp = ts;
  return 0;
}

struct tm* localtime_r(const time_t* timep, struct tm* result) {
  if (localtime_s(result, timep) == 0) return result;
  return nullptr;
}

int setenv(const char* name, const char* value, int overwrite) {
  if (!overwrite && getenv(name)) { SyncEnviron(); return 0; }
  int rc = _putenv_s(name, value);
  SyncEnviron();
  return rc;
}

int unsetenv(const char* name) {
  int rc = _putenv_s(name, "");
  SyncEnviron();
  return rc;
}

char* strsignal(int sig) {
  static char buf[64];
  std::snprintf(buf, sizeof(buf), "signal %d", sig);
  return buf;
}

// ---- resource limits and processes ----------------------------------------
int getrlimit(int resource, struct rlimit* rl) {
  (void)resource;
  rl->rlim_cur = RLIM_INFINITY;
  rl->rlim_max = RLIM_INFINITY;
  return 0;
}
int setrlimit(int resource, const struct rlimit* rl) { (void)resource; (void)rl; return 0; }

int getrusage(int who, struct rusage* usage) {
  ZeroMemory(usage, sizeof(*usage));
  HANDLE proc = GetCurrentProcess();
  HANDLE thr = GetCurrentThread();
  FILETIME c0, e0, k0, u0;
  if (who == RUSAGE_THREAD) {
    if (GetThreadTimes(thr, &c0, &e0, &k0, &u0)) {
      FileTimeToTimeval(u0, &usage->ru_utime);
      FileTimeToTimeval(k0, &usage->ru_stime);
    }
  } else {
    if (GetProcessTimes(proc, &c0, &e0, &k0, &u0)) {
      FileTimeToTimeval(u0, &usage->ru_utime);
      FileTimeToTimeval(k0, &usage->ru_stime);
    }
  }
  PROCESS_MEMORY_COUNTERS pmc;
  pmc.cb = sizeof(pmc);
  if (GetProcessMemoryInfo(GetCurrentProcess(), &pmc, sizeof(pmc)))
    usage->ru_maxrss = static_cast<long long>(pmc.PeakWorkingSetSize / 1024);
  return 0;
}

int setpriority(int which, id_t who, int prio) {
  (void)which;
  (void)who;
  // prio 19 (lowest nice) => lowest thread priority; used for the PLE loader thread.
  int tp = prio >= 10 ? THREAD_PRIORITY_LOWEST : (prio >= 1 ? THREAD_PRIORITY_BELOW_NORMAL
                                                            : THREAD_PRIORITY_NORMAL);
  return SetThreadPriority(GetCurrentThread(), tp) ? 0 : -1;
}

int getpriority(int which, id_t who) { (void)which; (void)who; return 0; }

int kill(pid_t pid, int sig) {
  (void)sig;
  HANDLE h = OpenProcess(PROCESS_TERMINATE, FALSE, static_cast<DWORD>(pid));
  if (!h) return -1;
  BOOL ok = TerminateProcess(h, static_cast<UINT>(sig));
  CloseHandle(h);
  return ok ? 0 : -1;
}

pid_t wait4(pid_t pid, int* wstatus, int options, struct rusage* usage) {
  (void)usage;
  HANDLE h = OpenProcess(SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION, FALSE,
                         static_cast<DWORD>(pid));
  if (!h) return -1;
  DWORD r = WaitForSingleObject(h, (options & WNOHANG) ? 0 : INFINITE);
  pid_t done = 0;
  if (r == WAIT_OBJECT_0) {
    DWORD code = 0;
    GetExitCodeProcess(h, &code);
    if (wstatus) *wstatus = static_cast<int>((code & 0xff) << 8);
    done = pid;
  }
  CloseHandle(h);
  return done;
}

int socketpair(int domain, int type, int protocol, int sv[2]) {
  (void)domain; (void)type; (void)protocol;
  errno = ENOSYS;  // not used by the engine; the grammar helper is ported separately.
  return -1;
}

// ---- signals and threads --------------------------------------------------
int sigaction(int sig, const struct sigaction* act, struct sigaction* oldact) {
  if (oldact) ZeroMemory(oldact, sizeof(*oldact));
  if (!act) return 0;
  void (*h)(int) = act->sa_handler;
  if (h == SIG_DFL || h == SIG_IGN || h) {
    if (signal(sig, h) == SIG_ERR) return -1;
  }
  return 0;
}

int pthread_setname_np(void* thread, const char* name) { (void)thread; (void)name; return 0; }
