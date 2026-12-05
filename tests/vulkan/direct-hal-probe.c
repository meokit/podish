// Real Bionic loader, generated HMI data relocations and hwvulkan open/close.
#include "direct-hal-abi.h"
extern void* dlopen(const char*, int);
extern void* dlsym(void*, const char*);
extern const char* dlerror(void);
extern int dlclose(void*);
extern long write(int, const void*, unsigned long);
extern int close(int);
extern int ioctl(int, unsigned long, ...);
extern int fork(void);
extern int waitpid(int, int*, int);
extern void _exit(int) __attribute__((noreturn));

static void line(const char* s) {
    if (!s)
        return;
    size_t n = 0;
    while (s[n])
        ++n;
    write(1, s, n);
    write(1, "\n", 1);
}
#define CHECK(x)                                                                                                       \
    do {                                                                                                               \
        if (!(x)) {                                                                                                    \
            line("FAIL: " #x);                                                                                         \
            return 1;                                                                                                  \
        }                                                                                                              \
    } while (0)
static int equals(const char* a, const char* b) {
    if (!a || !b)
        return 0;
    while (*a && *a == *b) {
        ++a;
        ++b;
    }
    return *a == *b;
}
static int* route_fd(struct hal_device* d) {
    return (int*)((unsigned char*)d + PODISH_HAL_DEVICE_FD);
}
static int open_device(struct hal_module* m, struct hal_device** d) {
    return m->methods->open(m, "vk0", (struct hal_device_common**)d);
}
static int check_device(struct hal_module* m, struct hal_device* d) {
    CHECK(d && d->common.tag == 0x48574454u && d->common.version == 0x10000 && d->common.module == m);
    CHECK(d->common.close && d->enumerate && d->create && d->get);
    uint32_t count = 99;
    CHECK(d->enumerate(NULL, &count, NULL) == VK_SUCCESS && count == 0);
    CHECK(d->get(NULL, "vkCreateInstance") == (PFN_vkVoidFunction)d->create);
    CHECK(d->get(NULL, "vkEnumerateInstanceExtensionProperties") == (PFN_vkVoidFunction)d->enumerate);
    CHECK(!d->get(NULL, "vkCreateSwapchainKHR"));
    return 0;
}
static int run_lifetime(struct hal_module* m, int check_owner) {
    struct hal_device *a = NULL, *b = NULL, *c = NULL;
    CHECK(open_device(m, &a) == 0 && check_device(m, a) == 0);
    CHECK(open_device(m, &b) == 0 && b != a && check_device(m, b) == 0);
    int fd_a = *route_fd(a), fd_b = *route_fd(b);
    CHECK(fd_a >= 0 && fd_b >= 0 && fd_a != fd_b);
    // Routing fd in guest writable memory is not authorization.
    *route_fd(a) = fd_b;
    CHECK(a->common.close(&a->common) != 0);
    *route_fd(a) = fd_a;
    uint64_t frame[8] = {PODISH_HAL_CLOSE, (uint64_t)(uintptr_t)a, 0, 0, 0, 0, 0, (uint64_t)fd_b};
    CHECK(ioctl(fd_a, PODISH_HAL_REQUEST, frame) != 0);
    frame[0] = 10;
    frame[1] = (uint64_t)(uintptr_t)&fd_b;
    frame[7] = (uint64_t)fd_a;
    CHECK(ioctl(fd_a, 0xc0405056u, frame) != 0); // token personality cannot use HAL control fd
    frame[1] = (uint64_t)(uintptr_t)a;           // incorrect descriptor in frame rejected
    if (check_owner) {
        int child = fork();
        CHECK(child >= 0);
        if (child == 0) {
            frame[0] = PODISH_HAL_CLOSE;
            frame[7] = (uint64_t)fd_a;
            _exit(ioctl(fd_a, PODISH_HAL_REQUEST, frame) == 0 ? 1 : 0);
        }
        int status = -1;
        CHECK(waitpid(child, &status, 0) == child && status == 0);
    }
    CHECK(a->common.close(&a->common) == 0);
    CHECK(open_device(m, &c) == 0 && c != a && c != b && check_device(m, c) == 0);
    // Address slots are not recycled even if an fd is. Stale close cannot
    // act on the newly opened HAL device.
    CHECK(a->common.close(&a->common) != 0);
    CHECK(check_device(m, b) == 0 && check_device(m, c) == 0);
    CHECK(close(fd_b) == 0); // VFS Release without hw_device_t::close
    CHECK(b->common.close(&b->common) != 0);
    CHECK(c->common.close(&c->common) == 0);
    return 0;
}
#ifdef PODISH_VK_SMP
typedef long guest_pthread_t;
extern int pthread_create(guest_pthread_t*, const void*, void* (*)(void*), void*);
extern int pthread_join(guest_pthread_t, void**);
extern int sched_yield(void);
struct work {
    struct hal_module* module;
    int* ready;
};
static void* worker(void* raw) {
    struct work* w = raw;
    __atomic_fetch_add(w->ready, 1, __ATOMIC_SEQ_CST);
    while (__atomic_load_n(w->ready, __ATOMIC_SEQ_CST) != 4)
        sched_yield();
    for (int i = 0; i < 8; ++i)
        if (run_lifetime(w->module, 0))
            return (void*)1;
    return NULL;
}
#endif
int main(void) {
    void* lib = dlopen("/run/podish-vulkan-direct/vulkan.podish-direct.so", 2);
    if (!lib) {
        line(dlerror());
        return 1;
    }
    struct hal_module* m = dlsym(lib, "HMI");
    CHECK(m && m->tag == 0x48574d54 && m->module_api_version == 1 && m->hal_api_version == 0x100);
    CHECK(equals(m->id, "vulkan") && equals(m->author, "Podish") && m->name && m->methods && m->methods->open);
    CHECK(!dlsym(lib, "vkCreateInstance")); // HMI-only export, like Android Mesa HAL
    CHECK(!m->dso);
    m->dso = lib; // stock loader writes this field
    struct hal_device* bad = NULL;
    CHECK(m->methods->open(m, "bad", (struct hal_device_common**)&bad) != 0 && !bad);
    CHECK(m->methods->open(m, "vk0", (struct hal_device_common**)(uintptr_t)1) != 0);
    CHECK(run_lifetime(m, 1) == 0);
    line("PASS: Bionic HMI relocation, hwvulkan open/close, owner/fd identity, stale and abandoned HAL records");
#ifdef PODISH_VK_SMP
    int ready = 0;
    struct work w = {m, &ready};
    guest_pthread_t t[4];
    for (int i = 0; i < 4; ++i)
        CHECK(pthread_create(&t[i], NULL, worker, &w) == 0);
    for (int i = 0; i < 4; ++i) {
        void* result = (void*)1;
        CHECK(pthread_join(t[i], &result) == 0 && !result);
    }
    line("PASS: 4 concurrent HAL threads, 96 open/close or abandoned device records");
#endif
    CHECK(dlclose(lib) == 0);
    return 0;
}
