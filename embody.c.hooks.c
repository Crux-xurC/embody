/* embody.c.hooks.c -- linked into the C library that embody.c.fsx calls (built with it, as one more source
   file). The functions embody.c.fsx asks of the library around each row; each does nothing when the library
   was built without what it serves (the sanitizer and profile functions are weak):

     xt_report_path(path)  sanitizer reports go to <path>.<pid> (one file a row: UBSan's reports that let the
                           call go on are read back by embody.c.fsx); when a sanitizer ends the process, the
                           report is written to standard error too (a death callback), where the REPL's
                           reader -- Xipe Totec, ecdysis -- sees it
     xt_detach()           reports to standard error again, no death callback: called before the library is
                           unloaded, so nothing points into it
     xt_profile_reset()    LLVM's coverage counters to zero
     xt_profile_write(p)   LLVM's coverage counters written to p; then the runtime's own write (at exit, at
                           unload) goes to /dev/null, so no row is counted twice

   LLVM's profile runtime keeps its own functions hidden inside a shared library; these wrappers are what
   P/Invoke can find (checked with clang 21.1.8). */

#include <fcntl.h>
#include <stdio.h>
#include <unistd.h>

extern void __sanitizer_set_report_path(const char *path) __attribute__((weak));
extern void __sanitizer_set_death_callback(void (*callback)(void)) __attribute__((weak));
extern void __llvm_profile_reset_counters(void) __attribute__((weak));
extern void __llvm_profile_set_filename(const char *name) __attribute__((weak));
extern int __llvm_profile_write_file(void) __attribute__((weak));

#define XT_EXPORT __attribute__((visibility("default")))

static char report_path[4096];

/* the report a sanitizer just wrote to the row's file, copied to standard error */
static void echo_report(void) {
  char name[4200];
  snprintf(name, sizeof name, "%s.%d", report_path, (int)getpid());
  int fd = open(name, O_RDONLY);
  if (fd < 0) return;
  char buf[4096];
  ssize_t n;
  while ((n = read(fd, buf, sizeof buf)) > 0) {
    if (write(2, buf, (size_t)n) < 0) break;
  }
  close(fd);
}

XT_EXPORT void xt_report_path(const char *path) {
  snprintf(report_path, sizeof report_path, "%s", path);
  if (__sanitizer_set_report_path) __sanitizer_set_report_path(path);
  if (__sanitizer_set_death_callback) __sanitizer_set_death_callback(echo_report);
}

XT_EXPORT void xt_detach(void) {
  if (__sanitizer_set_death_callback) __sanitizer_set_death_callback(0);
  if (__sanitizer_set_report_path) __sanitizer_set_report_path("stderr");
}

XT_EXPORT void xt_profile_reset(void) {
  if (__llvm_profile_reset_counters) __llvm_profile_reset_counters();
}

XT_EXPORT int xt_profile_write(const char *path) {
  if (!__llvm_profile_set_filename || !__llvm_profile_write_file) return -1;
  __llvm_profile_set_filename(path);
  int rc = __llvm_profile_write_file();
  __llvm_profile_set_filename("/dev/null");
  return rc;
}
