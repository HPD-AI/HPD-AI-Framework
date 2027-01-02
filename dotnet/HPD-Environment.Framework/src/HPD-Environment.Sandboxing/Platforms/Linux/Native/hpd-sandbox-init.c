/*
 * The first process inside a Linux sandbox. It starts one command that can open no socket of a virtual machine and no
 * Unix socket, or only for its own programs among each other (--own-unix-sockets), collects the processes the command leaves behind, and carries connections over the sandbox's edge: those to 127.0.0.1 inside go to Unix
 * sockets that were bound into it, behind which the internet filter listens (--forward), and those to a Unix socket it makes in a folder
 * that was bound into it go to a port of the command's on 127.0.0.1 (--port). The sandbox itself has no network. The programs in a folder
 * can come before all others (--programs).
 *
 * Usage: hpd-sandbox-init [--own-domain] [--own-unix-sockets | --allow-unix-sockets] [--programs FOLDER]
 *                         [--forward PORT SOCKET]... [--port PORT SOCKET]... -- COMMAND [ARGUMENT]...
 *
 *        hpd-sandbox-init --check, which only succeeds
 *        hpd-sandbox-init --hold-home HOME CHANGES WORK LAYER, outside the sandboxes, for one of them
 *        hpd-sandbox-init --hold-home LAYER, when bubblewrap has made the layer
 *        hpd-sandbox-init --with-home PROCESS DEVICE LAYER PROGRAM [ARGUMENT]..., which becomes the program that starts a sandbox
 *
 * As process 1 of the sandbox's process namespace (bwrap --as-pid-1) it takes everything else with it when it ends. It cannot be traced,
 * because it is without the command's restrictions. A signal it gets goes to the command.
 *
 * A container may not mount a /proc for such a namespace, and with the container's a program finds no process under the number it knows.
 * There the sandbox keeps the container's numbers (--own-domain), and Landlock domains take the namespace's place: whoever is in one can
 * signal, trace and look into only what is in the same domain or in one made inside it. This process is in one, and the command in a second
 * inside that. So the command reaches neither this process nor another sandbox, and this process can end all of its own at once. For the
 * calls a domain leaves open, this process is asked whether they are for a process of its own.
 */
#define _GNU_SOURCE

#include <arpa/inet.h>
#include <errno.h>
#include <fcntl.h>
#include <limits.h>
#include <poll.h>
#include <pthread.h>
#include <sched.h>
#include <signal.h>
#include <stddef.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/ioctl.h>
#include <sys/mount.h>
#include <sys/prctl.h>
#include <sys/signalfd.h>
#include <sys/socket.h>
#include <sys/syscall.h>
#include <sys/time.h>
#include <sys/un.h>
#include <sys/wait.h>
#include <time.h>
#include <unistd.h>
#include <linux/audit.h>
#include <linux/filter.h>
#include <linux/magic.h>
#include <linux/seccomp.h>
#include <linux/netlink.h>
#include <linux/openat2.h>
#include <linux/rtnetlink.h>
#include <linux/sock_diag.h>
#include <linux/unix_diag.h>
#include <netinet/tcp.h>
#include <sys/stat.h>
#include <sys/statfs.h>
#include <sys/statvfs.h>
#include <sys/sysmacros.h>
#include <sys/uio.h>

#define FAILED 126

/* The C libraries name it differently. */
#ifndef sigev_notify_thread_id
#define sigev_notify_thread_id _sigev_un._tid
#endif

/* ---- The processes of a sandbox that shares its numbers ---- */

static int own_domain;

/* In this process, once it has started others. */
static int leads;

/* Nothing is left when this returns. No process can slip away by starting another: the kernel does not let one that is to end do that. */
static void end_all(void) {
    kill(-1, SIGKILL);
    while (waitpid(-1, NULL, 0) > 0 || errno == EINTR)
        ;
}

static _Noreturn void leave(int code) {
    if (own_domain && leads)
        end_all();
    _exit(code);
}

static _Noreturn void fail(const char *what) {
    fprintf(stderr, "hpd-sandbox-init: %s: %s\n", what, strerror(errno));
    leave(FAILED);
}

/* From Linux 6.12; an older one refuses it (LinuxProcessDomain). A domain without a rule about files leaves those as they are. */
static void enter_domain(void) {
    struct { uint64_t files, network, scoped; } rules = { .scoped = 1 << 1 /* signals */ };
    int domain = (int)syscall(444 /* landlock_create_ruleset */, &rules, sizeof rules, 0);
    if (domain < 0 || syscall(446 /* landlock_restrict_self */, domain, 0) != 0)
        fail("cannot keep the processes apart");
    close(domain);
    /* Tried, because what ends a sandbox would otherwise end everything around it as well. */
    if (kill(getppid(), 0) == 0) {
        errno = EPERM;
        fail("the processes are not apart");
    }
}

static pid_t watcher;

/*
 * Ends the sandbox if this process is ended before it could, as when memory runs out. In a namespace the kernel does that. The command
 * cannot end the watcher either, and without it this process does not go on.
 */
static void start_watcher(void) {
    int alive[2];
    if (pipe2(alive, O_CLOEXEC) != 0)
        fail("pipe");
    watcher = fork();
    if (watcher < 0)
        fail("fork");
    if (watcher > 0) {
        close(alive[0]); /* The other end stays open for as long as this process lives. */
        return;
    }
    /* Whoever reads what the command writes must not wait for this process. */
    for (int standard = 0; standard < 3; standard++)
        close(standard);
    close(alive[1]);
    char nothing;
    while (read(alive[0], &nothing, 1) < 0 && errno == EINTR)
        ;
    kill(-1, SIGKILL);
    _exit(0);
}

/* How long to wait before what gives no sign is tried again. */
#define PAUSE_MILLISECONDS 20

/* ---- What the command may not do ---- */

/* The Unix sockets the command may connect to: none, those made in this sandbox, or all it finds. */
static enum { NO_SOCKETS, OWN_SOCKETS, ALL_SOCKETS } unix_sockets;

/* Whether this process decides on some of the command's calls. */
static int is_asked(void) {
    return own_domain || unix_sockets == OWN_SOCKETS;
}

static struct sock_filter program[384];
static unsigned short length;
static unsigned short open_jumps[8];
static int open_count;

static void emit(uint16_t code, uint32_t k) {
    program[length++] = (struct sock_filter){ .code = code, .k = k };
}

/* A rule is a list of needs and ends with refuse() or finish(). A need that is not met goes on to the next rule. */
static void need(uint16_t comparison, uint32_t value) {
    open_jumps[open_count++] = length;
    emit(BPF_JMP | comparison | BPF_K, value);
}

static void load(size_t offset) {
    emit(BPF_LD | BPF_W | BPF_ABS, (uint32_t)offset);
}

/* The low half: every architecture here is little-endian, and the kernel takes these arguments as int. */
static void load_argument(int index) {
    load(offsetof(struct seccomp_data, args) + (size_t)index * sizeof(uint64_t));
}

static void finish(uint32_t answer) {
    emit(BPF_RET | BPF_K, answer);
    while (open_count > 0) {
        unsigned short jump = open_jumps[--open_count];
        program[jump].jf = (uint8_t)(length - jump - 1);
    }
}

static void refuse(int error) {
    finish(SECCOMP_RET_ERRNO | (uint32_t)error);
}

static void need_call(uint32_t architecture, uint32_t call) {
    load(offsetof(struct seccomp_data, arch));
    need(BPF_JEQ, architecture);
    load(offsetof(struct seccomp_data, nr));
    need(BPF_JEQ, call);
}

/*
 * What a domain leaves open against other processes of the same user: limits that end them, and a lower priority or fewer processors.
 * The first ones name a process, or 0 for the caller. The last two name what the number after it is.
 */
#define FOR_A_PROCESS 5
#define FOR_SOME 2

/* A machine also runs programs of its 32-bit predecessor, which have call numbers of their own. */
static const struct {
    uint32_t architecture, socket, socketpair, connect, io_uring_setup, kill;
    uint32_t process[FOR_A_PROCESS]; /* prlimit64, sched_setparam, sched_setscheduler, sched_setattr, sched_setaffinity */
    uint32_t some[FOR_SOME];         /* setpriority, ioprio_set */
} kinds[] = {
#if defined(__x86_64__)
    { AUDIT_ARCH_X86_64, 41, 53, 42, 425, 62, { 302, 142, 144, 314, 203 }, { 141, 251 } },
    { AUDIT_ARCH_I386, 359, 360, 362, 425, 37, { 340, 154, 156, 351, 241 }, { 97, 289 } },
#elif defined(__aarch64__)
    { AUDIT_ARCH_AARCH64, 198, 199, 203, 425, 129, { 261, 118, 119, 274, 122 }, { 140, 30 } },
    { AUDIT_ARCH_ARM, 281, 288, 283, 425, 37, { 369, 154, 156, 380, 241 }, { 97, 314 } },
#else
#error "This architecture has no rules."
#endif
};
#define KINDS (sizeof kinds / sizeof kinds[0])

/*
 * A socket of a virtual machine (AF_VSOCK) leaves every network namespace: it reaches the machine around this one, and what serves it in
 * this one. No sandbox may have one. Returns where the questions of the command's calls
 * arrive, or -1 when none are asked. FIRST is this sandbox's first process.
 */
static int restrict_command(pid_t first) {
    length = 0;
    for (size_t i = 0; i < KINDS; i++) {
        need_call(kinds[i].architecture, kinds[i].socket);
        load_argument(0);
        need(BPF_JEQ, AF_VSOCK);
        refuse(EACCES);

        if (unix_sockets == NO_SOCKETS) {
            need_call(kinds[i].architecture, kinds[i].socket);
            load_argument(0);
            need(BPF_JEQ, AF_UNIX);
            refuse(EACCES);
        }
        /*
         * One for datagrams, which the kernel also makes of a raw one, can send to any path without a connection, and so can the ends of
         * a pair. Those of a stream pair cannot, and programs start their children with one.
         */
        uint32_t makers[] = { kinds[i].socket, kinds[i].socketpair }, kinds_of_datagram[] = { SOCK_DGRAM, SOCK_RAW };
        for (int which = 0; unix_sockets != ALL_SOCKETS && which < 4; which++) {
            need_call(kinds[i].architecture, makers[which / 2]);
            load_argument(0);
            need(BPF_JEQ, AF_UNIX);
            load_argument(1);
            emit(BPF_ALU | BPF_AND | BPF_K, 0xf);
            need(BPF_JEQ, kinds_of_datagram[which % 2]);
            refuse(EACCES);
        }
        /* Every connection, because the call does not say what kind of socket it is for. */
        if (unix_sockets == OWN_SOCKETS) {
            need_call(kinds[i].architecture, kinds[i].connect);
            finish(SECCOMP_RET_USER_NOTIF);
        }

        /* Its requests open sockets without a call that could be refused. */
        need_call(kinds[i].architecture, kinds[i].io_uring_setup);
        refuse(ENOSYS);

        /*
         * A program asks this way whether the one that started it is still there, and a server ends when it is not. The domain refuses the
         * question. The first process is there for as long as anyone who could ask.
         */
        if (own_domain) {
            need_call(kinds[i].architecture, kinds[i].kill);
            load_argument(0);
            need(BPF_JEQ, (uint32_t)first);
            load_argument(1);
            need(BPF_JEQ, 0);
            refuse(0);
        }

        for (int call = 0; own_domain && call < FOR_A_PROCESS; call++) {
            need_call(kinds[i].architecture, kinds[i].process[call]);
            load_argument(0);
            need(BPF_JGE, 1);
            finish(SECCOMP_RET_USER_NOTIF);
        }
        for (int call = 0; own_domain && call < FOR_SOME; call++) {
            need_call(kinds[i].architecture, kinds[i].some[call]);
            finish(SECCOMP_RET_USER_NOTIF);
        }
    }

#if defined(__x86_64__)
    /* The older 32-bit way: one call for every socket operation, with the domain out of reach in memory. */
    static const uint32_t operations[] = { 1 /* socket */, 3 /* connect */, 8 /* socketpair */ };
    for (size_t i = 0; i < sizeof operations / sizeof operations[0]; i++) {
        need_call(AUDIT_ARCH_I386, 102 /* socketcall */);
        load_argument(0);
        need(BPF_JEQ, operations[i]);
        refuse(EACCES);
    }

    /* Programs with 32-bit pointers use the same calls under other numbers. */
    load(offsetof(struct seccomp_data, arch));
    need(BPF_JEQ, AUDIT_ARCH_X86_64);
    load(offsetof(struct seccomp_data, nr));
    need(BPF_JGE, 0x40000000);
    refuse(ENOSYS);
#endif

    emit(BPF_RET | BPF_K, SECCOMP_RET_ALLOW);
    struct sock_fprog filter = { .len = length, .filter = program };
    int questions = (int)syscall(SYS_seccomp, SECCOMP_SET_MODE_FILTER, is_asked() ? SECCOMP_FILTER_FLAG_NEW_LISTENER : 0, &filter);
    if (questions < 0 && errno == EBUSY && !own_domain) {
        unix_sockets = NO_SOCKETS; /* Something around this sandbox answers questions already, and the kernel allows only one. */
        return restrict_command(first);
    }
    if (questions < 0)
        fail("cannot restrict the command");
    return is_asked() ? questions : -1;
}

/* ---- The questions of the command's calls ---- */

/* The one who asks is the process with the filter, and the one who answers is this one, so the way there goes over a socket. */
static void hand_over(int socket, int questions) {
    char byte = 0;
    union { struct cmsghdr head; char room[CMSG_SPACE(sizeof(int))]; } control = { 0 };
    struct iovec bytes = { &byte, 1 };
    struct msghdr message = { .msg_iov = &bytes, .msg_iovlen = 1, .msg_control = &control, .msg_controllen = sizeof control };
    struct cmsghdr *head = CMSG_FIRSTHDR(&message);
    head->cmsg_level = SOL_SOCKET;
    head->cmsg_type = SCM_RIGHTS;
    head->cmsg_len = CMSG_LEN(sizeof(int));
    memcpy(CMSG_DATA(head), &questions, sizeof questions);
    if (sendmsg(socket, &message, MSG_NOSIGNAL) != 1)
        fail("cannot restrict the command");
    close(questions);
    close(socket);
}

/* Returns -1 when the command ended before it could start. */
static int take_over(int socket) {
    char byte;
    union { struct cmsghdr head; char room[CMSG_SPACE(sizeof(int))]; } control;
    struct iovec bytes = { &byte, 1 };
    struct msghdr message = { .msg_iov = &bytes, .msg_iovlen = 1, .msg_control = &control, .msg_controllen = sizeof control };
    ssize_t got;
    while ((got = recvmsg(socket, &message, MSG_CMSG_CLOEXEC)) < 0 && errno == EINTR)
        ;
    close(socket);
    struct cmsghdr *head = got == 1 ? CMSG_FIRSTHDR(&message) : NULL;
    int questions = -1;
    if (head != NULL && head->cmsg_type == SCM_RIGHTS)
        memcpy(&questions, CMSG_DATA(head), sizeof questions);
    return questions;
}

/* The process a thread belongs to. */
static pid_t process_of(pid_t thread) {
    char name[64], text[1024];
    snprintf(name, sizeof name, "/proc/%d/status", thread);
    int status = open(name, O_RDONLY | O_CLOEXEC);
    ssize_t got = status < 0 ? -1 : read(status, text, sizeof text - 1);
    close(status);
    text[got > 0 ? got : 0] = '\0';
    const char *line = strstr(text, "\nTgid:");
    return line == NULL ? -1 : (pid_t)atoi(line + 6);
}

/* Whether the call is for a process, or a thread, that the command could signal as well. */
static int is_own(const struct seccomp_data *call) {
    pid_t target = (pid_t)call->args[0];
    for (size_t i = 0; i < KINDS; i++) {
        for (int some = 0; some < FOR_SOME; some++) {
            if (call->arch != kinds[i].architecture || (uint32_t)call->nr != kinds[i].some[some])
                continue;
            /* Not for a group or a user, which reach further. */
            if (call->args[0] != (some == 0 ? 0 /* PRIO_PROCESS */ : 1 /* IOPRIO_WHO_PROCESS */))
                return 0;
            target = (pid_t)call->args[1];
        }
    }
    if (target == 0)
        return 1;
    /* Also not for a thread of this process: they share its limits. */
    pid_t process = target > 0 ? process_of(target) : -1;
    return process > 0 && process != getpid() && process != watcher && kill(target, 0) == 0;
}

/* ---- Unix sockets of the sandbox's own ---- */

/*
 * The one thing a network of the sandbox's own does not keep apart is a Unix socket with a path: whoever sees the path reaches it, also a
 * container engine's. The kernel lists the sockets that were made in this network, with the files they were bound to, so one of the
 * sandbox's own can be told from others. The connection is then made here. Were the command to go on with its call after the check, another
 * of its threads could have put another path, or another socket, in place. The price is that every connection is made here, also one by
 * TCP: a program's own Landlock rules about connections do not count then, and a program nobody may look into can make none.
 *
 * Many systems let a process look only into those it started, or that come from them (Yama). All in the sandbox come from this one, so its
 * own threads make the connections, not another process.
 */

/*
 * On a layer (overlayfs) a file has another number and device for programs than in the kernel's list, unless all is on one disk. The
 * number is then the one /proc gives for the opened file, and the device that of its mount. An older kernel gives none (5.14), and a mount
 * only the command has is not found; both are refused.
 */
static int name_on_layer(int file, struct stat *found) {
    char path[64], line[8192];
    unsigned long number = 0;
    int mount = -1, listed, major_number, minor_number, known = 0;
    snprintf(path, sizeof path, "/proc/self/fdinfo/%d", file);
    FILE *text = fopen(path, "re");
    if (text == NULL)
        return 0;
    while (fgets(line, sizeof line, text) != NULL) {
        sscanf(line, "mnt_id: %d", &mount);
        sscanf(line, "ino: %lu", &number);
    }
    fclose(text);
    text = fopen("/proc/self/mountinfo", "re");
    if (text == NULL)
        return 0;
    while (!known && fgets(line, sizeof line, text) != NULL)
        known = sscanf(line, "%d %*d %d:%d ", &listed, &major_number, &minor_number) == 3 && listed == mount;
    fclose(text);
    if (!known || number == 0)
        return 0;
    found->st_ino = number;
    found->st_dev = makedev((unsigned)major_number, (unsigned)minor_number);
    return 1;
}

/*
 * Whether a socket of this network listens at the file. With file == NULL, whether the kernel can say. One that does not listen proves
 * nothing: what a listener outside accepted from here is listed as well, with the listener's file.
 */
static int is_made_here(const struct stat *file) {
    int kernel = socket(AF_NETLINK, SOCK_RAW | SOCK_CLOEXEC, NETLINK_SOCK_DIAG);
    if (kernel < 0)
        return 0;
    struct { struct nlmsghdr head; struct unix_diag_req text; } request = {
        .head = { .nlmsg_len = sizeof request, .nlmsg_type = SOCK_DIAG_BY_FAMILY, .nlmsg_flags = NLM_F_REQUEST | NLM_F_DUMP },
        .text = { .sdiag_family = AF_UNIX, .udiag_states = 1U << 10 /* listening */, .udiag_show = UDIAG_SHOW_VFS },
    };
    int found = 0, more = send(kernel, &request, sizeof request, 0) == sizeof request;
    while (more) {
        _Alignas(struct nlmsghdr) char part[32768];
        ssize_t got = recv(kernel, part, sizeof part, 0);
        if (got <= 0)
            break;
        for (struct nlmsghdr *head = (struct nlmsghdr *)part; NLMSG_OK(head, got); head = NLMSG_NEXT(head, got)) {
            if (head->nlmsg_type == NLMSG_DONE || head->nlmsg_type == NLMSG_ERROR) {
                found |= file == NULL && head->nlmsg_type == NLMSG_DONE;
                more = 0;
                break;
            }
            struct unix_diag_msg *entry = NLMSG_DATA(head);
            struct rtattr *item = (struct rtattr *)(entry + 1);
            for (int left = (int)NLMSG_PAYLOAD(head, sizeof *entry); file != NULL && RTA_OK(item, left); item = RTA_NEXT(item, left)) {
                if (item->rta_type != UNIX_DIAG_VFS)
                    continue;
                struct unix_diag_vfs *bound = RTA_DATA(item);
                /*
                 * It gives half of the file's number. A file whose number needs more is refused. On btrfs the two devices differ, so
                 * every one is, which is as well: files of different subvolumes have the same number there.
                 */
                found |= file->st_ino == bound->udiag_vfs_ino &&
                    (major(file->st_dev) << 20 | minor(file->st_dev)) == bound->udiag_vfs_dev;
            }
        }
    }
    close(kernel);
    return found;
}

/* The thread itself from Linux 6.9 on, because it can outlive the first of its process. */
static int open_thread(pid_t thread) {
    int opened = (int)syscall(434 /* pidfd_open */, thread, O_EXCL /* PIDFD_THREAD */);
    return opened >= 0 ? opened : (int)syscall(434, process_of(thread), 0);
}

static int take_descriptor(int process, int descriptor) {
    return (int)syscall(438 /* pidfd_getfd */, process, descriptor, 0);
}

/*
 * An older kernel, a container that forbids one of the calls, or a system where nobody may look into others cannot do it. Neither can one
 * whose /proc has other numbers than here. Tried on another process, because every one may look into itself.
 */
static int can_connect_for_others(void) {
    char self[16] = { 0 };
    int ends[2], copy[2] = { -1, -1 };
    if (readlink("/proc/self", self, sizeof self - 1) <= 0 || atoi(self) != getpid() || pipe2(ends, O_CLOEXEC) != 0)
        return 0;
    pid_t other = fork();
    if (other == 0) {
        close(ends[1]);
        _exit(read(ends[0], self, 1) != 0);
    }
    int process = other < 0 ? -1 : open_thread(other), taken = process < 0 ? -1 : take_descriptor(process, ends[0]);
    struct iovec here = { copy, sizeof copy }, there = { ends, sizeof ends };
    int can = taken >= 0 && process_vm_readv(other, &here, 1, &there, 1, 0) == sizeof copy && copy[0] == ends[0] && is_made_here(NULL);
    close(taken);
    close(process);
    close(ends[0]);
    close(ends[1]); /* The other one ends. */
    while (other > 0 && waitpid(other, NULL, 0) < 0 && errno == EINTR)
        ;
    return can;
}

/* Opens the file at the path as the thread sees it, without following it further than to the socket. */
static int open_socket(pid_t thread, const char *path) {
    char folder[64];
    snprintf(folder, sizeof folder, "/proc/%d/%s", thread, *path == '/' ? "root" : "cwd");
    int start = open(folder, O_PATH | O_CLOEXEC);
    struct open_how how = { .flags = O_PATH | O_CLOEXEC, .resolve = *path == '/' ? RESOLVE_IN_ROOT : 0 };
    int file = start < 0 ? -1 : (int)syscall(SYS_openat2, start, path, &how, sizeof how);
    int error = errno;
    close(start);
    errno = error;
    return file;
}

static int is_waiting(int questions, uint64_t question) {
    return ioctl(questions, SECCOMP_IOCTL_NOTIF_ID_VALID, &question) == 0;
}

static int64_t milliseconds(void) {
    struct timespec time;
    clock_gettime(CLOCK_MONOTONIC, &time);
    return time.tv_sec * 1000LL + time.tv_nsec / 1000000;
}

static void wake(int signal) {
    (void)signal;
}

/* Whether the socket is connected to the address already. A Unix socket can have been reached by another path, so it only is connected. */
static int is_connected_to(int socket, const struct sockaddr *address, socklen_t size) {
    struct sockaddr_storage peer = { 0 };
    socklen_t length_of_peer = sizeof peer;
    if (getpeername(socket, (struct sockaddr *)&peer, &length_of_peer) != 0)
        return 0;
    if (peer.ss_family == AF_INET && size >= sizeof(struct sockaddr_in)) {
        const struct sockaddr_in *one = (const struct sockaddr_in *)&peer, *other = (const struct sockaddr_in *)address;
        return other->sin_family == AF_INET && one->sin_port == other->sin_port && one->sin_addr.s_addr == other->sin_addr.s_addr;
    }
    if (peer.ss_family == AF_INET6 && size >= sizeof(struct sockaddr_in6)) {
        const struct sockaddr_in6 *one = (const struct sockaddr_in6 *)&peer, *other = (const struct sockaddr_in6 *)address;
        return other->sin6_family == AF_INET6 && one->sin6_port == other->sin6_port &&
            memcmp(&one->sin6_addr, &other->sin6_addr, sizeof one->sin6_addr) == 0;
    }
    return peer.ss_family == AF_UNIX;
}

/*
 * Connects as the socket would by itself, waiting or not. A timer interrupts the wait, which ends when the thread's does: a signal takes
 * the thread out of its call, and it may then ask again. Whoever is connected already had such a signal between the connection and the
 * answer. Nothing of the socket is changed, because the command has it as well.
 */
static int connect_patiently(int questions, uint64_t question, int socket, const struct sockaddr *address, socklen_t size) {
    /* The kernel counts the socket's own limit anew after each interruption. */
    struct timeval limit = { 0 };
    socklen_t length_of_limit = sizeof limit;
    getsockopt(socket, SOL_SOCKET, SO_SNDTIMEO, &limit, &length_of_limit);
    int limited = limit.tv_sec != 0 || limit.tv_usec != 0;
    int64_t end = milliseconds() + limit.tv_sec * 1000LL + (limit.tv_usec + 999) / 1000;
    for (;;) {
        if (connect(socket, address, size) == 0)
            return 0;
        int error = errno;
        if (error == EISCONN && is_connected_to(socket, address, size))
            return 0;
        if (error != EINTR || !is_waiting(questions, question))
            return error;
        if (limited && milliseconds() >= end)
            return address->sa_family == AF_UNIX ? EAGAIN : EINPROGRESS;
    }
}

/* Makes the connection a thread of the command asked for with the socket. Returns the error, or 0. */
static int connect_socket(int questions, const struct seccomp_notif *question, int socket) {
    union { struct sockaddr any; struct sockaddr_un text; struct sockaddr_storage all; char room[sizeof(struct sockaddr_storage) + 1]; } address = { 0 };
    int size = (int)question->data.args[2];
    if (size < 0 || (size_t)size > sizeof address.all)
        return EINVAL;
    struct iovec here = { &address, (size_t)size }, there = { (void *)(uintptr_t)question->data.args[1], (size_t)size };
    if (size > 0 && process_vm_readv((pid_t)question->pid, &here, 1, &there, 1, 0) != size)
        return EFAULT;
    /* All of that was the thread's own only if it still waits: its number could be another's by now. */
    if (!is_waiting(questions, question->id))
        return EACCES;

    int family;
    socklen_t length_of_family = sizeof family;
    if (getsockopt(socket, SOL_SOCKET, SO_DOMAIN, &family, &length_of_family) != 0)
        return errno;
    /* A name without a file belongs to one network anyway. */
    if (family == AF_UNIX && address.any.sa_family == AF_UNIX && size > (int)offsetof(struct sockaddr_un, sun_path) &&
        address.text.sun_path[0] != '\0') {
        if ((size_t)size > sizeof address.text)
            return EINVAL;
        int file = open_socket((pid_t)question->pid, address.text.sun_path);
        if (file < 0)
            return errno;
        struct stat status;
        /* As for one whose program has ended: programs then start another, and in this sandbox nobody is behind either. */
        struct statfs disk;
        int error = fstat(file, &status) != 0 || fstatfs(file, &disk) != 0 ? errno
            : !S_ISSOCK(status.st_mode) || (disk.f_type == OVERLAYFS_SUPER_MAGIC && !name_on_layer(file, &status)) || !is_made_here(&status)
                ? ECONNREFUSED : 0;
        if (error == 0) {
            /* This very file, whatever is at the path by now. */
            size = (int)offsetof(struct sockaddr_un, sun_path) +
                snprintf(address.text.sun_path, sizeof address.text.sun_path, "/proc/self/fd/%d", file) + 1;
            error = connect_patiently(questions, question->id, socket, &address.any, (socklen_t)size);
        }
        close(file);
        return error;
    }
    return connect_patiently(questions, question->id, socket, &address.any, (socklen_t)size);
}

static int connect_for(int questions, const struct seccomp_notif *question) {
    int process = open_thread((pid_t)question->pid);
    if (process < 0)
        return EACCES;
    int socket = take_descriptor(process, (int)question->data.args[0]);
    int error = socket < 0 ? errno : connect_socket(questions, question, socket);
    close(socket);
    close(process);
    return error;
}

/* ---- Answers ---- */

static int is_connection(const struct seccomp_data *call) {
    for (size_t i = 0; i < KINDS; i++) {
        if (call->arch == kinds[i].architecture && (uint32_t)call->nr == kinds[i].connect)
            return 1;
    }
    return 0;
}

/* The kernel's own may have grown since this was built. */
union reply { struct seccomp_notif_resp text; char room[1024]; };

struct connection { int questions; struct seccomp_notif question; };

static void *make_connection(void *given) {
    struct connection *connection = given;
    /* What wakes this thread, and no other. */
    sigset_t alarms;
    sigemptyset(&alarms);
    sigaddset(&alarms, SIGALRM);
    pthread_sigmask(SIG_UNBLOCK, &alarms, NULL);
    struct sigevent event = { .sigev_notify = SIGEV_THREAD_ID, .sigev_signo = SIGALRM };
    event.sigev_notify_thread_id = (pid_t)syscall(SYS_gettid);
    struct itimerspec pauses = { { 0, PAUSE_MILLISECONDS * 1000000 }, { 0, PAUSE_MILLISECONDS * 1000000 } };
    timer_t timer;
    int timed = timer_create(CLOCK_MONOTONIC, &event, &timer) == 0;

    union reply reply = { .text = { .id = connection->question.id, .error = -EAGAIN } };
    if (timed && timer_settime(timer, 0, &pauses, NULL) == 0)
        reply.text.error = -connect_for(connection->questions, &connection->question);
    ioctl(connection->questions, SECCOMP_IOCTL_NOTIF_SEND, &reply);
    if (timed)
        timer_delete(timer);
    free(connection);
    return NULL;
}

/* In a thread of its own, because one that is accepted late must hold up nobody else. */
static int start_connection(int questions, const struct seccomp_notif *question) {
    struct connection *connection = malloc(sizeof *connection);
    pthread_attr_t kind;
    if (connection == NULL)
        return 0;
    *connection = (struct connection){ questions, *question };
    pthread_attr_init(&kind);
    pthread_attr_setdetachstate(&kind, PTHREAD_CREATE_DETACHED);
    pthread_attr_setstacksize(&kind, 256 * 1024);
    pthread_t thread;
    int started = pthread_create(&thread, &kind, make_connection, connection) == 0;
    pthread_attr_destroy(&kind);
    if (!started)
        free(connection);
    return started;
}

static void answer(int questions) {
    union { struct seccomp_notif text; char room[1024]; } question = { 0 };
    union reply reply = { 0 };
    if (ioctl(questions, SECCOMP_IOCTL_NOTIF_RECV, &question) != 0)
        return; /* Whoever asked is gone. */
    reply.text.id = question.text.id;
    if (is_connection(&question.text.data)) {
        if (start_connection(questions, &question.text))
            return;
        reply.text.error = -EAGAIN;
    } else if (is_own(&question.text.data)) {
        reply.text.flags = SECCOMP_USER_NOTIF_FLAG_CONTINUE;
    } else {
        reply.text.error = -EPERM;
    }
    ioctl(questions, SECCOMP_IOCTL_NOTIF_SEND, &reply);
}

/* ---- Connections to the filter and to the command's ports ---- */

#define MAX_FORWARDS 32
#define BUFFER_SIZE 65536

/* What is accepted at the listener goes on to a Unix socket outside or, with a port, to the command. */
static struct forward { int listener; const char *path; uint16_t port; } forwards[MAX_FORWARDS];
static int forward_count;

/* Bytes read from ends[i] wait in buffers[i] until ends[!i] takes them. */
struct link {
    int ends[2];
    int opening; /* The connection to ends[1] is not there yet. */
    /* Set while a Unix socket has no room for one more connection. Nothing tells when it has, so it is tried again until then. */
    const char *full;
    time_t until;
    int ended[2];
    size_t start[2], stop[2];
    char buffers[2][BUFFER_SIZE];
};

static struct link **links;
static int link_count, link_room;

static void add(struct forward forward, const char *option) {
    if (forward_count == MAX_FORWARDS) {
        errno = E2BIG;
        fail(option);
    }
    forwards[forward_count++] = forward;
}

static struct sockaddr_in loopback(uint16_t port) {
    struct sockaddr_in address = { .sin_family = AF_INET, .sin_port = htons(port) };
    address.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
    return address;
}

static struct sockaddr_un unix_address(const char *path) {
    struct sockaddr_un address = { .sun_family = AF_UNIX };
    strncpy(address.sun_path, path, sizeof address.sun_path - 1);
    return address;
}

static void add_forward(const char *port, const char *path) {
    struct sockaddr_in address = loopback((uint16_t)atoi(port));
    int listener = socket(AF_INET, SOCK_STREAM | SOCK_CLOEXEC | SOCK_NONBLOCK, 0);
    int yes = 1;
    if (listener < 0 || setsockopt(listener, SOL_SOCKET, SO_REUSEADDR, &yes, sizeof yes) != 0 ||
        bind(listener, (struct sockaddr *)&address, sizeof address) != 0 || listen(listener, 128) != 0)
        fail("cannot listen for the internet filter");
    add((struct forward){ .listener = listener, .path = path }, "--forward");
}

/* A port of the command's own, offered outside as a Unix socket. */
static void add_port(const char *port, const char *path) {
    struct sockaddr_un address = unix_address(path);
    int listener = socket(AF_UNIX, SOCK_STREAM | SOCK_CLOEXEC | SOCK_NONBLOCK, 0);
    unlink(path); /* The one of the process before this one. */
    if (listener < 0 || bind(listener, (struct sockaddr *)&address, sizeof address) != 0 || listen(listener, 128) != 0)
        fail("cannot offer a port");
    add((struct forward){ .listener = listener, .port = (uint16_t)atoi(port) }, "--port");
}

#define PATIENCE_SECONDS 10

static time_t now(void) {
    struct timespec time;
    clock_gettime(CLOCK_MONOTONIC, &time);
    return time.tv_sec;
}

static int reach_path(int server, const char *path) {
    struct sockaddr_un address = unix_address(path);
    return connect(server, (struct sockaddr *)&address, sizeof address) == 0;
}

/* Returns a socket on its way to where the forward leads, or -1. It never waits: everything else here would wait with it. */
static int reach(const struct forward *forward, int *full) {
    int server = socket(forward->port != 0 ? AF_INET : AF_UNIX, SOCK_STREAM | SOCK_CLOEXEC | SOCK_NONBLOCK, 0);
    *full = 0;
    if (server < 0)
        return -1;
    int reached;
    if (forward->port != 0) {
        struct sockaddr_in address = loopback(forward->port);
        int yes = 1;
        setsockopt(server, IPPROTO_TCP, TCP_NODELAY, &yes, sizeof yes);
        reached = connect(server, (struct sockaddr *)&address, sizeof address) == 0 || errno == EINPROGRESS;
    } else {
        reached = reach_path(server, forward->path);
        *full = !reached && errno == EAGAIN;
    }
    if (reached || *full)
        return server;
    close(server);
    return -1;
}

static void open_link(const struct forward *forward) {
    int client = accept4(forward->listener, NULL, NULL, SOCK_CLOEXEC | SOCK_NONBLOCK);
    if (client < 0)
        return;

    int full, server = reach(forward, &full);
    struct link *link = calloc(1, sizeof *link);
    if (link_count == link_room) {
        int room = link_room == 0 ? 16 : link_room * 2;
        struct link **larger = realloc(links, (size_t)room * sizeof *links);
        if (larger != NULL) {
            links = larger;
            link_room = room;
        }
    }
    if (server < 0 || link == NULL || link_count == link_room) {
        close(client);
        if (server >= 0)
            close(server);
        free(link);
        return;
    }

    link->ends[0] = client;
    link->ends[1] = server;
    link->opening = forward->port != 0;
    link->full = full ? forward->path : NULL;
    link->until = now() + PATIENCE_SECONDS;
    links[link_count++] = link;
}

static int waiting(const struct link *link, int side) {
    return link->stop[side] > link->start[side];
}

/* Moves what can be moved. Returns whether the link is still of use. */
static int move(struct link *link) {
    if (link->full != NULL) {
        if (!reach_path(link->ends[1], link->full))
            return errno == EAGAIN && now() < link->until;
        link->full = NULL;
    }
    if (link->opening) {
        int error = 0;
        socklen_t size = sizeof error;
        if (getsockopt(link->ends[1], SOL_SOCKET, SO_ERROR, &error, &size) != 0 || error != 0)
            return 0;
        link->opening = 0;
        /* Whoever connected cannot see this side. One byte ahead of the command's own tells them that it answered. */
        link->buffers[1][0] = 1;
        link->stop[1] = 1;
    }
    for (int side = 0; side < 2; side++) {
        int from = link->ends[side], to = link->ends[!side];
        if (!waiting(link, side) && !link->ended[side]) {
            ssize_t got = read(from, link->buffers[side], BUFFER_SIZE);
            if (got < 0 && errno != EAGAIN && errno != EINTR)
                return 0;
            link->start[side] = 0;
            link->stop[side] = got > 0 ? (size_t)got : 0;
            if (got == 0) {
                link->ended[side] = 1;
                shutdown(to, SHUT_WR);
            }
        }
        if (waiting(link, side)) {
            ssize_t sent = send(to, link->buffers[side] + link->start[side], link->stop[side] - link->start[side], MSG_NOSIGNAL);
            if (sent < 0 && errno != EAGAIN && errno != EINTR)
                return 0;
            if (sent > 0)
                link->start[side] += (size_t)sent;
        }
    }
    return !(link->ended[0] && link->ended[1]);
}

/* ---- Programs ---- */

/* Without a PATH the C library looks in places of its own, which then have to be named. */
static void add_programs(const char *folder) {
    const char *path = getenv("PATH");
    if (path == NULL || *path == '\0')
        path = "/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin";
    char *all = malloc(strlen(folder) + 1 + strlen(path) + 1);
    if (all == NULL)
        fail("PATH");
    sprintf(all, "%s:%s", folder, path);
    if (setenv("PATH", all, 1) != 0)
        fail("PATH");
    free(all);
}

/* ---- The first process ---- */

static int code_of(int status) {
    return WIFSIGNALED(status) ? 128 + WTERMSIG(status) : WEXITSTATUS(status);
}

static _Noreturn void serve(pid_t command, int signals, int questions) {
    struct pollfd *polls = NULL;
    int room = 0;
    for (;;) {
        int fixed = 2 + forward_count, count = fixed + 2 * link_count;
        if (count > room) {
            struct pollfd *larger = realloc(polls, (size_t)(count * 2) * sizeof *polls);
            if (larger == NULL)
                fail("poll");
            polls = larger;
            room = count * 2;
        }

        polls[0] = (struct pollfd){ .fd = signals, .events = POLLIN };
        polls[1] = (struct pollfd){ .fd = questions, .events = POLLIN };
        for (int i = 0; i < forward_count; i++)
            polls[2 + i] = (struct pollfd){ .fd = forwards[i].listener, .events = POLLIN };
        int pause = -1;
        for (int i = 0; i < link_count; i++) {
            const struct link *link = links[i];
            if (link->full != NULL)
                pause = PAUSE_MILLISECONDS;
            for (int side = 0; side < 2; side++) {
                if (link->full != NULL) {
                    polls[fixed + 2 * i + side] = (struct pollfd){ .fd = -1 };
                    continue;
                }
                if (link->opening) {
                    polls[fixed + 2 * i + side] = (struct pollfd){ .fd = side == 1 ? link->ends[1] : -1, .events = POLLOUT };
                    continue;
                }
                short events = (short)((!waiting(link, side) && !link->ended[side] ? POLLIN : 0) | (waiting(link, !side) ? POLLOUT : 0));
                /* An end nothing is wanted of is left out, or its hang-up would wake this loop without end. */
                polls[fixed + 2 * i + side] = (struct pollfd){ .fd = events != 0 ? link->ends[side] : -1, .events = events };
            }
        }

        if (poll(polls, (nfds_t)count, pause) < 0 && errno != EINTR)
            fail("poll");

        /* Asked first and by itself: read in turn, it comes after every child that has ended, and there can always be another. */
        sigset_t pending;
        if (own_domain && sigpending(&pending) == 0 && sigismember(&pending, SIGRTMIN) == 1)
            leave(128 + SIGKILL);

        for (int i = link_count - 1; i >= 0; i--) {
            if ((links[i]->full == NULL && (polls[fixed + 2 * i].revents | polls[fixed + 2 * i + 1].revents) == 0) || move(links[i]))
                continue;
            close(links[i]->ends[0]);
            close(links[i]->ends[1]);
            free(links[i]);
            links[i] = links[--link_count];
        }

        for (int i = 0; i < forward_count; i++) {
            if (polls[2 + i].revents != 0)
                open_link(&forwards[i]);
        }

        if ((polls[1].revents & POLLIN) != 0)
            answer(questions);
        else if (polls[1].revents != 0)
            questions = -1; /* Nobody is left who could ask. */

        struct signalfd_siginfo signal;
        if ((polls[0].revents & POLLIN) == 0 || read(signals, &signal, sizeof signal) != sizeof signal)
            continue;
        if (own_domain && signal.ssi_signo == (uint32_t)SIGRTMIN)
            leave(128 + SIGKILL); /* It came just now. */
        if (signal.ssi_signo != SIGCHLD) {
            kill(command, (int)signal.ssi_signo);
            continue;
        }

        int status;
        for (pid_t ended; (ended = waitpid(-1, &status, WNOHANG)) > 0;) {
            if (ended == command)
                leave(code_of(status));
            if (own_domain && ended == watcher)
                leave(128 + SIGKILL);
        }
    }
}

/* ---- A home folder that can be written ---- */

static int open_folder(const char *path) {
    int folder = open(path, O_PATH | O_DIRECTORY | O_CLOEXEC);
    if (folder < 0)
        fail(path);
    return folder;
}

/*
 * Keeps a layer over the home folder mounted, in a mount namespace bubblewrap made for this process, until its input ends. What is read
 * comes from the home folder and what is written goes to another. It is not mounted over the home folder itself: a folder in there that the
 * sandbox was given would be taken from the layer too, and what is written to it would not arrive.
 *
 * Every command of the sandbox enters this namespace. A layer of its own for each, over the same two folders, is not defined.
 */
static _Noreturn void hold_layer(const char *path);

static _Noreturn void hold_home(char *folders[]) {
    /* By number, because a path may have characters that separate the options. */
    char options[200];
    snprintf(options, sizeof options, "userxattr,lowerdir=/proc/self/fd/%d,upperdir=/proc/self/fd/%d,workdir=/proc/self/fd/%d",
        open_folder(folders[0]), open_folder(folders[1]), open_folder(folders[2]));
    if (mount("overlay", folders[3], "overlay", MS_NOSUID | MS_NODEV, options) != 0)
        fail("cannot make a layer over the home folder");
    hold_layer(folders[3]);
}

static _Noreturn void hold_layer(const char *path) {
    struct statvfs layer;
    struct stat root;
    if (statvfs(path, &layer) != 0 || stat(path, &root) != 0)
        fail(path);
    if (layer.f_flag & ST_RDONLY) {
        errno = EROFS;
        fail("cannot make a layer over the home folder");
    }
    /* In a container a sandbox sees this process in /proc, and through it the files without what hides some of them. */
    if (prctl(PR_SET_DUMPABLE, 0, 0, 0, 0) != 0)
        fail("cannot protect the home folder");
    printf("%d %llu\n", getpid(), (unsigned long long)root.st_dev);
    fflush(stdout);
    char nothing;
    while (read(STDIN_FILENO, &nothing, 1) < 0 && errno == EINTR)
        ;
    _exit(0);
}

/* Becomes the program, in the namespace of the process that holds the home folder. */
static _Noreturn void with_home(const char *holder, const char *device, const char *layer, char *program[]) {
    char path[64], directory[PATH_MAX];
    struct stat own, other, root;
    if (!getcwd(directory, sizeof directory))
        fail("getcwd");
    int process = (int)syscall(SYS_pidfd_open, atoi(holder), 0);
    snprintf(path, sizeof path, "/proc/%d/ns/user", atoi(holder));
    if (process < 0 || stat("/proc/self/ns/user", &own) != 0 || stat(path, &other) != 0)
        fail("the sandbox's home folder is gone");
    if (setns(process, CLONE_NEWNS | (own.st_ino == other.st_ino ? 0 : CLONE_NEWUSER)) != 0)
        fail("cannot use the sandbox's home folder");
    /* A number is used again, and without the layer the home folder itself would be written. */
    if (stat(layer, &root) != 0 || root.st_dev != strtoull(device, NULL, 10)) {
        errno = ENOENT;
        fail("the sandbox's home folder is gone");
    }
    if (chdir(directory) != 0)
        fail(directory);
    close(process);
    execvp(program[0], program);
    fail(program[0]);
}

int main(int argc, char *argv[]) {
    if (argc == 2 && strcmp(argv[1], "--check") == 0)
        return 0;
    if (argc == 6 && strcmp(argv[1], "--hold-home") == 0)
        hold_home(&argv[2]);
    if (argc == 3 && strcmp(argv[1], "--hold-home") == 0)
        hold_layer(argv[2]);
    if (argc > 5 && strcmp(argv[1], "--with-home") == 0)
        with_home(argv[2], argv[3], argv[4], &argv[5]);

    /* What was left open outside is not for the command. Kernels before 5.9 cannot do this; there it is only a pipe of bubblewrap's. */
    syscall(SYS_close_range, 3, ~0U, 0);

    int next = 1;
    for (; next < argc && strcmp(argv[next], "--") != 0; next++) {
        if (strcmp(argv[next], "--own-domain") == 0) {
            own_domain = 1;
        } else if (strcmp(argv[next], "--allow-unix-sockets") == 0) {
            unix_sockets = ALL_SOCKETS;
        } else if (strcmp(argv[next], "--own-unix-sockets") == 0) {
            unix_sockets = can_connect_for_others() ? OWN_SOCKETS : NO_SOCKETS;
        } else if (strcmp(argv[next], "--programs") == 0 && next + 1 < argc) {
            add_programs(argv[++next]);
        } else if (strcmp(argv[next], "--forward") == 0 && next + 2 < argc) {
            add_forward(argv[next + 1], argv[next + 2]);
            next += 2;
        } else if (strcmp(argv[next], "--port") == 0 && next + 2 < argc) {
            add_port(argv[next + 1], argv[next + 2]);
            next += 2;
        } else {
            break;
        }
    }
    if (next + 1 >= argc || strcmp(argv[next], "--") != 0) {
        fprintf(stderr, "Usage: %s [--own-domain] [--own-unix-sockets | --allow-unix-sockets] [--programs FOLDER] "
            "[--forward PORT SOCKET]... [--port PORT SOCKET]... -- COMMAND [ARGUMENT]...\n", argv[0]);
        return FAILED;
    }
    char **command_line = &argv[next + 1];

    if (prctl(PR_SET_DUMPABLE, 0, 0, 0, 0) != 0 || prctl(PR_SET_NO_NEW_PRIVS, 1, 0, 0, 0) != 0)
        fail("cannot protect the sandbox");

    sigset_t handled, before;
    sigemptyset(&handled);
    int numbers[] = { SIGCHLD, SIGTERM, SIGINT, SIGHUP, SIGQUIT, SIGUSR1, SIGUSR2 };
    for (size_t i = 0; i < sizeof numbers / sizeof numbers[0]; i++)
        sigaddset(&handled, numbers[i]);
    if (own_domain)
        sigaddset(&handled, SIGRTMIN);
    sigprocmask(SIG_BLOCK, &handled, &before);
    int signals = signalfd(-1, &handled, SFD_CLOEXEC | SFD_NONBLOCK);
    if (signals < 0)
        fail("signalfd");

    if (own_domain) {
        enter_domain();
        /* What the command leaves behind comes to this process, and bubblewrap's end is told instead of being the end of this one. */
        if (prctl(PR_SET_CHILD_SUBREAPER, 1, 0, 0, 0) != 0 || prctl(PR_SET_PDEATHSIG, SIGRTMIN, 0, 0, 0) != 0)
            fail("cannot look after the processes");
        leads = 1;
        start_watcher();
    }

    int way[2] = { -1, -1 };
    if (is_asked() && socketpair(AF_UNIX, SOCK_STREAM | SOCK_CLOEXEC, 0, way) != 0)
        fail("socketpair");
    pid_t command = fork();
    if (command < 0)
        fail("fork");
    if (command == 0) {
        leads = 0;
        sigprocmask(SIG_SETMASK, &before, NULL);
        if (own_domain)
            enter_domain();
        int asks = is_asked(), questions = restrict_command(getppid());
        if (asks && questions >= 0)
            hand_over(way[1], questions);
        execvp(command_line[0], command_line);
        /* StartFailure.cs reads it. */
        fprintf(stderr, "hpd-sandbox-init: could not start '%s': %s\n", command_line[0], strerror(errno));
        _exit(errno == ENOENT ? 127 : FAILED);
    }

    int questions = -1;
    if (is_asked()) {
        /* For the threads that connect. This one is not to be woken, also not by the command, which can signal a process with a handler. */
        sigset_t alarms;
        sigemptyset(&alarms);
        sigaddset(&alarms, SIGALRM);
        sigprocmask(SIG_BLOCK, &alarms, NULL);
        struct sigaction action = { .sa_handler = wake };
        sigaction(SIGALRM, &action, NULL);
        close(way[1]);
        questions = take_over(way[0]);
    }
    serve(command, signals, questions);
}
