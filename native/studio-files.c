// Called only for a newly created staging file, never to change the original.
#include <errno.h>
#include <fcntl.h>
#include <stdlib.h>
#include <string.h>
#include <sys/stat.h>
#include <sys/xattr.h>
#include <unistd.h>

#ifdef __APPLE__
#include <sys/acl.h>
#define list_attrs(fd,p,n) flistxattr(fd,p,n,0)
#define get_attr(fd,k,p,n) fgetxattr(fd,k,p,n,0,0)
#define set_attr(fd,k,p,n) fsetxattr(fd,k,p,n,0,0)
#define missing_attr ENOATTR
#else
#define list_attrs(fd,p,n) flistxattr(fd,p,n)
#define get_attr(fd,k,p,n) fgetxattr(fd,k,p,n)
#define set_attr(fd,k,p,n) fsetxattr(fd,k,p,n,0)
#define missing_attr ENODATA
#define POSIX_ACL "system.posix_acl_access"
#endif

#ifdef __APPLE__
// macOS ACLs are independent of mode bits. Compare the ordered binary entries,
// including deny entries and inheritance flags, without resolving account names.
static acl_t read_acl(int fd) {
    acl_t acl = acl_get_fd(fd);
    if (!acl && errno == ENOENT) return acl_init(0);
    return acl;
}

static int same_acl(acl_t a, acl_t b) {
    ssize_t n = acl_size(a);
    if (n <= 0 || acl_size(b) != n) return 0;
    void *x = calloc(1, n), *y = calloc(1, n);
    int equal = x && y && acl_copy_ext(x, a, n) == n && acl_copy_ext(y, b, n) == n &&
                !memcmp(x, y, n);
    free(x);
    free(y);
    return equal;
}

static int apply_acl(int src, int dst) {
    acl_t wanted = src < 0 ? acl_init(0) : read_acl(src);
    acl_t actual = read_acl(dst);
    int ok = 0;
    if (wanted && actual) {
        if (!same_acl(wanted, actual) && acl_set_fd(dst, wanted) == 0) {
            acl_free(actual);
            actual = read_acl(dst);
        }
        ok = actual && same_acl(wanted, actual);
    }
    if (wanted) acl_free(wanted);
    if (actual) acl_free(actual);
    return ok ? 0 : -1;
}
#endif

// Remove inherited grants before the first byte is written. chmod alone can
// leave named users in a Linux ACL, or active inherited grants on macOS.
int studio_private(int fd) {
    struct stat s;
    if (fstat(fd, &s) || !S_ISREG(s.st_mode) || s.st_nlink != 1 || s.st_uid != geteuid()) return -1;
#ifdef __APPLE__
    if (apply_acl(-1, fd)) return -1;
#else
    if (fremovexattr(fd, POSIX_ACL) && errno != ENODATA && errno != ENOTSUP) return -1;
    if (get_attr(fd, POSIX_ACL, NULL, 0) >= 0 || (errno != ENODATA && errno != ENOTSUP)) return -1;
#endif
    return fchmod(fd, 0600) || fstat(fd, &s) || (s.st_mode & 07777) != 0600 ? -1 : 0;
}

// Never blindly carry executable capabilities or integrity signatures over
// to different content. Unknown security attributes require manual handling.
static int transfer_attr(int src, int dst, const char *name, int copy) {
#ifndef __APPLE__
    if (strncmp(name, "user.", 5) && strcmp(name, POSIX_ACL) && strcmp(name, "security.selinux"))
        return -1;
#endif
    ssize_t n = get_attr(src, name, NULL, 0);
    if (n < 0 || n > 16 * 1024 * 1024) return -1;
    void *a = malloc(n + 1), *b = malloc(n + 1);
    int ok = 0;
    if (a && b && get_attr(src, name, a, n + 1) == n) {
        ssize_t m = get_attr(dst, name, b, n + 1);
        if (m == n && !memcmp(a, b, n)) ok = 1;
        else if (copy && (m >= 0 || errno == missing_attr || errno == ERANGE) &&
                 !set_attr(dst, name, a, n) && get_attr(dst, name, b, n + 1) == n &&
                 !memcmp(a, b, n)) ok = 1;
    }
    free(a);
    free(b);
    return ok ? 0 : -1;
}

static int attributes(int src, int dst, int copy, int config) {
    ssize_t n = list_attrs(src, NULL, 0);
    if (n == 0) return 0;
    if (n < 0 || n > 1024 * 1024) return -1;
    char *names = malloc(n);
    int ok = names && list_attrs(src, names, n) == n;
    for (ssize_t i = 0; ok && i < n; i += strlen(names + i) + 1) {
#ifndef __APPLE__
        if (!config && !strcmp(names + i, POSIX_ACL)) continue;
#else
        (void)config;
#endif
        ok = transfer_attr(src, dst, names + i, copy) == 0;
    }
    free(names);
    return ok ? 0 : -1;
}

static int same_file(const char *path, const struct stat *s) {
    struct stat now;
    return lstat(path, &now) == 0 && S_ISREG(now.st_mode) && now.st_nlink == 1 &&
           now.st_ino == s->st_ino && now.st_dev == s->st_dev;
}

static int prepare(int src, int dst, int config, const struct stat *s) {
    struct stat d;
    if (fstat(dst, &d) || (s->st_mode & 07000) || !(s->st_mode & 0222)) return -1;
    if (!config && s->st_uid != geteuid()) return -1;
    if (config) {
        if ((s->st_uid != d.st_uid || s->st_gid != d.st_gid) && fchown(dst, s->st_uid, s->st_gid)) return -1;
#ifdef __APPLE__
        if (apply_acl(src, dst) || fchmod(dst, s->st_mode & 0777)) return -1;
#else
        // Group mode bits are the ACL mask, not necessarily group permissions.
        // Never install them without the ACL, even for an instant.
        if (get_attr(src, POSIX_ACL, NULL, 0) < 0) {
            if (errno != ENODATA && errno != ENOTSUP) return -1;
            if (fchmod(dst, s->st_mode & 0777)) return -1;
        }
#endif
    }
#ifdef __APPLE__
    if (s->st_flags & ~(UF_HIDDEN | UF_NODUMP)) return -1;
    if (s->st_flags != d.st_flags && fchflags(dst, s->st_flags)) return -1;
#endif
    // On Linux the access ACL also contains the group mask, so install it last.
    if (attributes(src, dst, 1, config) || attributes(dst, src, 0, config) || fstat(dst, &d)) return -1;
    if (config && (d.st_uid != s->st_uid || d.st_gid != s->st_gid ||
                   (d.st_mode & 07777) != (s->st_mode & 07777))) return -1;
    if (!config && (d.st_uid != geteuid() || (d.st_mode & 07777) != 0600)) return -1;
    return 0;
}

int studio_prepare(const char *path, const char *temp, int dst, int config) {
    struct stat s, d, end;
    if (lstat(path, &s) || !S_ISREG(s.st_mode) || s.st_nlink != 1) return -1;
    // Do not bypass a read-only file just because the parent permits rename.
    int src = open(path, O_RDWR | O_NOFOLLOW | O_NONBLOCK | O_CLOEXEC);
    if (src < 0) return -1;
    int ok = !fstat(src, &s) && same_file(path, &s) && !prepare(src, dst, config, &s) &&
             !fstat(dst, &d) && same_file(temp, &d) && !fstat(src, &end) && same_file(path, &s);
#ifdef __APPLE__
    ok = ok && s.st_ctimespec.tv_sec == end.st_ctimespec.tv_sec &&
         s.st_ctimespec.tv_nsec == end.st_ctimespec.tv_nsec && s.st_flags == d.st_flags;
#else
    ok = ok && s.st_ctim.tv_sec == end.st_ctim.tv_sec && s.st_ctim.tv_nsec == end.st_ctim.tv_nsec;
#endif
    close(src);
    return ok ? 0 : -1;
}
