/*
 * What the container engine starts for one command in a container. It hands the request on its standard input to hpd-sandbox-helper, and
 * becomes the sandbox the helper answers with. The rest of its standard input is the command's.
 *
 * Usage: hpd-sandbox-run SOCKET
 *        hpd-sandbox-run --map-users BUBBLEWRAP [ARGUMENT]..., which becomes bubblewrap with all the users there are here
 *
 * A request is its length, four bytes with the lowest first, and that many bytes. The answer is a list of texts, each ended by a zero byte:
 *   "run", a number, that many arguments, a number, and that many times "NAME=value", or "NAME" for a variable to take away;
 *   "connect" and the path of a Unix socket, to carry bytes between that and its standard input and output until one of them ends;
 *   "done"; or "failed" and the reason.
 */
#define _GNU_SOURCE

#include <errno.h>
#include <fcntl.h>
#include <signal.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <sys/un.h>
#include <sys/wait.h>
#include <unistd.h>

#define FAILED 126
#define WAIT_FOR_HELPER_MS 10000

static void stop(const char *what, const char *why) {
    fprintf(stderr, "hpd-sandbox-run: %s: %s\n", what, why);
    _exit(FAILED);
}

static void fail(const char *what) {
    stop(what, strerror(errno));
}

static void *room(void *memory, size_t size) {
    memory = realloc(memory, size);
    if (memory == NULL)
        fail("memory");
    return memory;
}

static void read_all(int from, void *to, size_t size) {
    for (size_t done = 0; done < size;) {
        ssize_t got = read(from, (char *)to + done, size - done);
        if (got == 0)
            stop("the request", "it ended early");
        if (got < 0 && errno != EINTR)
            fail("the request");
        if (got > 0)
            done += (size_t)got;
    }
}

static void write_all(int to, const void *from, size_t size) {
    for (size_t done = 0; done < size;) {
        ssize_t sent = write(to, (const char *)from + done, size - done);
        if (sent < 0 && errno != EINTR)
            fail("the sandbox helper");
        if (sent > 0)
            done += (size_t)sent;
    }
}

/* The container's first process may not be ready yet. */
static int connect_to(const char *path) {
    struct sockaddr_un address = { .sun_family = AF_UNIX };
    if (strlen(path) >= sizeof address.sun_path)
        stop("the sandbox helper", "its socket's path is too long");
    strcpy(address.sun_path, path);
    for (int waited = 0;; waited += 5) {
        int helper = socket(AF_UNIX, SOCK_STREAM | SOCK_CLOEXEC, 0);
        if (helper < 0)
            fail("the sandbox helper");
        if (connect(helper, (struct sockaddr *)&address, sizeof address) == 0)
            return helper;
        if ((errno != ENOENT && errno != ECONNREFUSED) || waited >= WAIT_FOR_HELPER_MS)
            fail("the sandbox helper");
        close(helper);
        usleep(5000);
    }
}

/* ---- The answer ---- */

static char *answer, *answer_end;

static char *next_text(void) {
    if (answer >= answer_end)
        stop("the sandbox helper", "its answer ended early");
    char *text = answer;
    answer += strlen(answer) + 1;
    return text;
}

static void read_answer(int helper) {
    size_t size = 0, space = 65536;
    char *bytes = room(NULL, space);
    for (;;) {
        ssize_t got = read(helper, bytes + size, space - size - 1);
        if (got == 0)
            break;
        if (got < 0 && errno != EINTR)
            fail("the sandbox helper");
        if (got > 0)
            size += (size_t)got;
        if (space - size == 1)
            bytes = room(bytes, space *= 2);
    }
    bytes[size] = 0;
    answer = bytes;
    answer_end = bytes + size;
}

/* ---- Root's users ---- */

/*
 * The sandbox of a root user gets every user the container has, or root could not work with files that belong to another, such as the
 * project of a developer. bubblewrap can only map its own user, so it waits until the maps are written from here, by a process that is in
 * no sandbox and gone before the command starts. bubblewrap's own process outside the sandbox has to stay out of its users as well: a
 * command could otherwise look through that process at what is hidden from it.
 */
static void write_map(const char *child, const char *name) {
    char path[64], text[4096], line[128];
    snprintf(path, sizeof path, "/proc/self/%s", name);
    FILE *own = fopen(path, "re");
    if (own == NULL)
        fail(path);
    size_t length = 0;
    unsigned long inside, outside, count;
    while (fgets(line, sizeof line, own) != NULL && sscanf(line, "%lu %lu %lu", &inside, &outside, &count) == 3 && length < sizeof text - 64)
        length += (size_t)sprintf(text + length, "%lu %lu %lu\n", inside, inside, count);
    fclose(own);

    snprintf(path, sizeof path, "/proc/%s/%s", child, name);
    int map = open(path, O_WRONLY | O_CLOEXEC);
    if (map < 0 || write(map, text, length) != (ssize_t)length)
        fail(path);
    close(map);
}

static void map_users(int information, int go) {
    char text[1024];
    size_t length = 0;
    for (;;) {
        ssize_t got = read(information, text + length, sizeof text - 1 - length);
        if (got <= 0)
            _exit(FAILED); /* bubblewrap failed, and has said why. */
        length += (size_t)got;
        text[length] = 0;
        if (strchr(text, '}') == NULL)
            continue; /* There is more of it, and bubblewrap must not lose its reader. */
        char *child = strstr(text, "\"child-pid\":");
        if (child == NULL)
            stop("bubblewrap", "it did not say which process it started");
        child += strlen("\"child-pid\":");
        child += strspn(child, " ");
        child[strspn(child, "0123456789")] = 0;
        write_map(child, "gid_map");
        write_map(child, "uid_map");
        write_all(go, "1", 1);
        _exit(0);
    }
}

/* Returns the arguments bubblewrap needs for it. */
static char **start_mapping(void) {
    int information[2], go[2];
    if (pipe(information) != 0 || pipe(go) != 0)
        fail("pipe");
    pid_t between = fork();
    if (between < 0)
        fail("fork");
    if (between == 0) {
        /* A child of its own, or it would be left to bubblewrap, which does not expect one. */
        pid_t mapper = fork();
        if (mapper != 0)
            _exit(mapper < 0 ? FAILED : 0);
        close(information[1]);
        close(go[0]);
        map_users(information[0], go[1]);
    }
    int status;
    if (waitpid(between, &status, 0) != between || status != 0)
        stop("fork", "the users could not be mapped");
    close(information[0]);
    close(go[1]);

    static char numbers[2][16];
    static char *arguments[] = { "--info-fd", numbers[0], "--userns-block-fd", numbers[1], NULL };
    snprintf(numbers[0], sizeof numbers[0], "%d", information[1]);
    snprintf(numbers[1], sizeof numbers[1], "%d", go[0]);
    return arguments;
}

/* ---- A connection to a port of a sandbox ---- */

static void copy(int from, int to) {
    static char bytes[65536];
    for (;;) {
        ssize_t got = read(from, bytes, sizeof bytes);
        if (got == 0 || (got < 0 && errno != EINTR))
            return;
        for (ssize_t done = 0; done < got;) {
            ssize_t sent = write(to, bytes + done, (size_t)(got - done));
            if (sent < 0 && errno != EINTR)
                return;
            if (sent > 0)
                done += sent;
        }
    }
}

static void ended(int number) {
    (void)number;
    _exit(0);
}

static int carry(const char *path) {
    /* What runs in the sandbox can put something else at this path, so a link there is not followed. */
    int file = open(path, O_PATH | O_NOFOLLOW | O_CLOEXEC);
    struct stat found;
    if (file < 0 || fstat(file, &found) != 0 || !S_ISSOCK(found.st_mode))
        stop("the port", "nothing offers it");
    struct sockaddr_un address = { .sun_family = AF_UNIX };
    snprintf(address.sun_path, sizeof address.sun_path, "/proc/self/fd/%d", file);
    int port = socket(AF_UNIX, SOCK_STREAM | SOCK_CLOEXEC, 0);
    if (port < 0 || connect(port, (struct sockaddr *)&address, sizeof address) != 0)
        fail("the port");
    close(file);

    /* One process for each direction, so that neither waits for the other. Either ends both. */
    signal(SIGPIPE, SIG_IGN);
    signal(SIGCHLD, ended);
    pid_t back = fork();
    if (back < 0)
        fail("fork");
    if (back == 0) {
        copy(port, STDOUT_FILENO);
        _exit(0);
    }
    copy(STDIN_FILENO, port);
    kill(back, SIGKILL);
    return 0;
}

static int become_with_users(char *command[], int count) {
    char **program = command;
    /* The helper, which starts this one for itself as well, lets its children go unnoticed, and that is inherited. */
    signal(SIGCHLD, SIG_DFL);
    if (geteuid() == 0) {
        program = room(NULL, ((size_t)count + 8) * sizeof *program);
        int length = 0;
        program[length++] = command[0];
        for (char **extra = start_mapping(); *extra != NULL; extra++)
            program[length++] = *extra;
        for (int i = 1; i < count; i++)
            program[length++] = command[i];
        program[length] = NULL;
    }
    execv(program[0], program);
    fail(program[0]);
    return FAILED;
}

int main(int argc, char *argv[]) {
    if (argc > 2 && strcmp(argv[1], "--map-users") == 0)
        return become_with_users(&argv[2], argc - 2);
    if (argc != 2) {
        fprintf(stderr, "Usage: %s SOCKET\n", argv[0]);
        return FAILED;
    }

    uint8_t head[4];
    read_all(STDIN_FILENO, head, sizeof head);
    size_t size = (size_t)head[0] | (size_t)head[1] << 8 | (size_t)head[2] << 16 | (size_t)head[3] << 24;
    char *request = room(NULL, size + 1);
    read_all(STDIN_FILENO, request, size);

    signal(SIGPIPE, SIG_IGN);
    int helper = connect_to(argv[1]);
    write_all(helper, head, sizeof head);
    write_all(helper, request, size);
    read_answer(helper);
    signal(SIGPIPE, SIG_DFL);

    const char *kind = next_text();
    if (strcmp(kind, "done") == 0)
        return 0;
    if (strcmp(kind, "connect") == 0)
        return carry(next_text());
    if (strcmp(kind, "run") != 0) {
        fprintf(stderr, "%s\n", strcmp(kind, "failed") == 0 ? next_text() : "hpd-sandbox-run: the sandbox helper gave no answer.");
        return FAILED;
    }

    int count = atoi(next_text()), length = 0;
    if (count < 1)
        stop("the sandbox helper", "its answer names no program");
    char **command = room(NULL, ((size_t)count + 1) * sizeof *command);
    while (length < count)
        command[length++] = next_text();
    command[length] = NULL;
    for (int i = atoi(next_text()); i > 0; i--) {
        char *variable = next_text();
        if (strchr(variable, '=') == NULL ? unsetenv(variable) != 0 : putenv(variable) != 0)
            fail("environment");
    }

    execv(command[0], command);
    fail(command[0]);
}
