/*
 * The first process inside a Linux sandbox. It starts one command that can open no Unix socket and no socket of a virtual machine,
 * collects the processes the command leaves behind, and carries connections over the sandbox's edge: those to 127.0.0.1 inside go to Unix
 * sockets that were bound into it, behind which the internet filter listens (--forward), and those to a Unix socket it makes in a folder
 * that was bound into it go to a port of the command's on 127.0.0.1 (--port). The sandbox itself has no network. The programs in a folder
 * can come before all others (--programs).
 *
 * Usage: hpd-sandbox-init [--own-domain] [--allow-unix-sockets] [--programs FOLDER] [--forward PORT SOCKET]... [--port PORT SOCKET]...
 *                         -- COMMAND [ARGUMENT]...
 *
 *        hpd-sandbox-init --check, which only succeeds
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
#include <poll.h>
#include <signal.h>
#include <stddef.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/ioctl.h>
#include <sys/prctl.h>
#include <sys/signalfd.h>
#include <sys/socket.h>
#include <sys/syscall.h>
#include <sys/un.h>
#include <sys/wait.h>
#include <unistd.h>
#include <linux/audit.h>
#include <linux/filter.h>
#include <linux/seccomp.h>
#include <netinet/tcp.h>

#define FAILED 126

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

/* ---- What the command may not do ---- */

static struct sock_filter program[256];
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
    uint32_t architecture, socket, socketpair, io_uring_setup;
    uint32_t process[FOR_A_PROCESS]; /* prlimit64, sched_setparam, sched_setscheduler, sched_setattr, sched_setaffinity */
    uint32_t some[FOR_SOME];         /* setpriority, ioprio_set */
} kinds[] = {
#if defined(__x86_64__)
    { AUDIT_ARCH_X86_64, 41, 53, 425, { 302, 142, 144, 314, 203 }, { 141, 251 } },
    { AUDIT_ARCH_I386, 359, 360, 425, { 340, 154, 156, 351, 241 }, { 97, 289 } },
#elif defined(__aarch64__)
    { AUDIT_ARCH_AARCH64, 198, 199, 425, { 261, 118, 119, 274, 122 }, { 140, 30 } },
    { AUDIT_ARCH_ARM, 281, 288, 425, { 369, 154, 156, 380, 241 }, { 97, 314 } },
#else
#error "This architecture has no rules."
#endif
};
#define KINDS (sizeof kinds / sizeof kinds[0])

/*
 * A socket of a virtual machine (AF_VSOCK) leaves every network namespace: it reaches the machine around this one, and what serves it in
 * this one. No sandbox may have one. Unix sockets are for those that are allowed them. Returns where the questions of the command's calls
 * arrive, or -1 when none are asked.
 */
static int restrict_command(int allow_unix_sockets) {
    for (size_t i = 0; i < KINDS; i++) {
        need_call(kinds[i].architecture, kinds[i].socket);
        load_argument(0);
        need(BPF_JEQ, AF_VSOCK);
        refuse(EACCES);

        if (!allow_unix_sockets) {
            need_call(kinds[i].architecture, kinds[i].socket);
            load_argument(0);
            need(BPF_JEQ, AF_UNIX);
            refuse(EACCES);

            /* The ends of a datagram pair can send to any path. Those of a stream pair cannot, and programs start their children with one. */
            need_call(kinds[i].architecture, kinds[i].socketpair);
            load_argument(0);
            need(BPF_JEQ, AF_UNIX);
            load_argument(1);
            emit(BPF_ALU | BPF_AND | BPF_K, 0xf);
            need(BPF_JEQ, SOCK_DGRAM);
            refuse(EACCES);
        }

        /* Its requests open sockets without a call that could be refused. */
        need_call(kinds[i].architecture, kinds[i].io_uring_setup);
        refuse(ENOSYS);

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
    static const uint32_t operations[] = { 1 /* socket */, 8 /* socketpair */ };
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
    int questions = (int)syscall(SYS_seccomp, SECCOMP_SET_MODE_FILTER, own_domain ? SECCOMP_FILTER_FLAG_NEW_LISTENER : 0, &filter);
    if (questions < 0)
        fail("cannot restrict the command");
    return own_domain ? questions : -1;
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
    return target > 0 && target != getpid() && target != watcher && kill(target, 0) == 0;
}

static void answer(int questions) {
    /* The kernel's own may have grown since this was built. */
    union { struct seccomp_notif text; char room[1024]; } question = { 0 };
    union { struct seccomp_notif_resp text; char room[1024]; } reply = { 0 };
    if (ioctl(questions, SECCOMP_IOCTL_NOTIF_RECV, &question) != 0)
        return; /* Whoever asked is gone. */
    reply.text.id = question.text.id;
    if (is_own(&question.text.data))
        reply.text.flags = SECCOMP_USER_NOTIF_FLAG_CONTINUE;
    else
        reply.text.error = -EPERM;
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

/* Returns a socket on its way to where the forward leads, or -1. */
static int reach(const struct forward *forward) {
    int server = socket(forward->port != 0 ? AF_INET : AF_UNIX, SOCK_STREAM | SOCK_CLOEXEC | (forward->port != 0 ? SOCK_NONBLOCK : 0), 0);
    if (server < 0)
        return -1;
    int reached;
    if (forward->port != 0) {
        struct sockaddr_in address = loopback(forward->port);
        int yes = 1;
        setsockopt(server, IPPROTO_TCP, TCP_NODELAY, &yes, sizeof yes);
        reached = connect(server, (struct sockaddr *)&address, sizeof address) == 0 || errno == EINPROGRESS;
    } else {
        struct sockaddr_un address = unix_address(forward->path);
        /* Nothing else happens here while this waits, not even the end of the sandbox. */
        struct timeval limit = { .tv_sec = 1 };
        setsockopt(server, SOL_SOCKET, SO_SNDTIMEO, &limit, sizeof limit);
        reached = connect(server, (struct sockaddr *)&address, sizeof address) == 0 && fcntl(server, F_SETFL, O_NONBLOCK) == 0;
    }
    if (reached)
        return server;
    close(server);
    return -1;
}

static void open_link(const struct forward *forward) {
    int client = accept4(forward->listener, NULL, NULL, SOCK_CLOEXEC | SOCK_NONBLOCK);
    if (client < 0)
        return;

    int server = reach(forward);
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
    links[link_count++] = link;
}

static int waiting(const struct link *link, int side) {
    return link->stop[side] > link->start[side];
}

/* Moves what can be moved. Returns whether the link is still of use. */
static int move(struct link *link) {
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
        for (int i = 0; i < link_count; i++) {
            const struct link *link = links[i];
            for (int side = 0; side < 2; side++) {
                if (link->opening) {
                    polls[fixed + 2 * i + side] = (struct pollfd){ .fd = side == 1 ? link->ends[1] : -1, .events = POLLOUT };
                    continue;
                }
                short events = (short)((!waiting(link, side) && !link->ended[side] ? POLLIN : 0) | (waiting(link, !side) ? POLLOUT : 0));
                /* An end nothing is wanted of is left out, or its hang-up would wake this loop without end. */
                polls[fixed + 2 * i + side] = (struct pollfd){ .fd = events != 0 ? link->ends[side] : -1, .events = events };
            }
        }

        if (poll(polls, (nfds_t)count, -1) < 0 && errno != EINTR)
            fail("poll");

        /* Asked first and by itself: read in turn, it comes after every child that has ended, and there can always be another. */
        sigset_t pending;
        if (own_domain && sigpending(&pending) == 0 && sigismember(&pending, SIGRTMIN) == 1)
            leave(128 + SIGKILL);

        for (int i = link_count - 1; i >= 0; i--) {
            if ((polls[fixed + 2 * i].revents | polls[fixed + 2 * i + 1].revents) == 0 || move(links[i]))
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

int main(int argc, char *argv[]) {
    if (argc == 2 && strcmp(argv[1], "--check") == 0)
        return 0;

    /* What was left open outside is not for the command. Kernels before 5.9 cannot do this; there it is only a pipe of bubblewrap's. */
    syscall(SYS_close_range, 3, ~0U, 0);

    int allow_unix_sockets = 0, next = 1;
    for (; next < argc && strcmp(argv[next], "--") != 0; next++) {
        if (strcmp(argv[next], "--own-domain") == 0) {
            own_domain = 1;
        } else if (strcmp(argv[next], "--allow-unix-sockets") == 0) {
            allow_unix_sockets = 1;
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
        fprintf(stderr, "Usage: %s [--own-domain] [--allow-unix-sockets] [--programs FOLDER] [--forward PORT SOCKET]... [--port PORT SOCKET]... -- COMMAND [ARGUMENT]...\n", argv[0]);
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
    if (own_domain && socketpair(AF_UNIX, SOCK_STREAM | SOCK_CLOEXEC, 0, way) != 0)
        fail("socketpair");
    pid_t command = fork();
    if (command < 0)
        fail("fork");
    if (command == 0) {
        leads = 0;
        sigprocmask(SIG_SETMASK, &before, NULL);
        if (own_domain)
            enter_domain();
        int questions = restrict_command(allow_unix_sockets);
        if (own_domain)
            hand_over(way[1], questions);
        execvp(command_line[0], command_line);
        fprintf(stderr, "hpd-sandbox-init: %s: %s\n", command_line[0], strerror(errno));
        _exit(errno == ENOENT ? 127 : FAILED);
    }

    int questions = -1;
    if (own_domain) {
        close(way[1]);
        questions = take_over(way[0]);
    }
    serve(command, signals, questions);
}
