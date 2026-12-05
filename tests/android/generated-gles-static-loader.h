/* Test-only loader for these dependency-free, relocation-free ELF64 files.
 * This bypasses the system dynamic linker when diagnosing the browser's
 * dynamic-load path; production clients use Bionic dlopen. */
#include <elf.h>
#include <fcntl.h>
#include <string.h>
#include <sys/mman.h>
#include <sys/stat.h>
#include <unistd.h>

struct fixture_image {
    unsigned char* base;
    size_t length;
    const Elf64_Sym* symbols;
    const char* strings;
    uint32_t count;
};
static struct fixture_image fixture;

static void* fixture_dlopen(const char* path, int flags) {
    (void)flags;
    int fd = open(path, O_RDONLY | O_CLOEXEC);
    struct stat st;
    if (fd < 0)
        return NULL;
    if (fstat(fd, &st) || st.st_size < (off_t)sizeof(Elf64_Ehdr) || st.st_size > 1024 * 1024) {
        close(fd);
        return NULL;
    }
    size_t length = (size_t)st.st_size;
    unsigned char* file = mmap(NULL, length, PROT_READ, MAP_PRIVATE, fd, 0);
    close(fd);
    if (file == MAP_FAILED)
        return NULL;
    const Elf64_Ehdr* eh = (const Elf64_Ehdr*)file;
    if (memcmp(eh->e_ident, ELFMAG, SELFMAG) || eh->e_ident[EI_CLASS] != ELFCLASS64 || eh->e_type != ET_DYN ||
        eh->e_machine != EM_AARCH64 || eh->e_phnum != 4 || eh->e_phentsize != sizeof(Elf64_Phdr) ||
        eh->e_phoff > length || eh->e_phnum * sizeof(Elf64_Phdr) > length - eh->e_phoff)
        goto fail;
    const Elf64_Phdr* ph = (const Elf64_Phdr*)(file + eh->e_phoff);
    size_t limit = 0;
    const Elf64_Phdr* dynamic = NULL;
    for (int i = 0; i < eh->e_phnum; ++i) {
        if (ph[i].p_type == PT_DYNAMIC)
            dynamic = &ph[i];
        if (ph[i].p_type != PT_LOAD)
            continue;
        if (ph[i].p_filesz != ph[i].p_memsz || ph[i].p_vaddr != ph[i].p_offset || ph[i].p_offset > length ||
            ph[i].p_filesz > length - ph[i].p_offset || (ph[i].p_vaddr & 4095) ||
            (ph[i].p_flags & (PF_W | PF_X)) == (PF_W | PF_X))
            goto fail;
        size_t end = (size_t)(ph[i].p_vaddr + ph[i].p_memsz);
        if (end > limit)
            limit = end;
    }
    if (!dynamic || !limit || dynamic->p_offset > length || dynamic->p_filesz > length - dynamic->p_offset)
        goto fail;
    limit = (limit + 4095) & ~(size_t)4095;
    unsigned char* base = mmap(NULL, limit, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
    if (base == MAP_FAILED)
        goto fail;
    for (int i = 0; i < eh->e_phnum; ++i) {
        if (ph[i].p_type != PT_LOAD)
            continue;
        memcpy(base + ph[i].p_vaddr, file + ph[i].p_offset, ph[i].p_filesz);
        int prot = PROT_READ | ((ph[i].p_flags & PF_W) ? PROT_WRITE : 0) | ((ph[i].p_flags & PF_X) ? PROT_EXEC : 0);
        if (mprotect(base + ph[i].p_vaddr, ph[i].p_memsz, prot))
            goto fail_mapping;
    }
    const Elf64_Dyn* dyn = (const Elf64_Dyn*)(file + dynamic->p_offset);
    const Elf64_Sym* symbols = NULL;
    const char* strings = NULL;
    const uint32_t* hash = NULL;
    for (size_t i = 0; i < dynamic->p_filesz / sizeof(*dyn) && dyn[i].d_tag; ++i) {
        if (dyn[i].d_tag == DT_NEEDED || dyn[i].d_tag == DT_REL || dyn[i].d_tag == DT_RELA)
            goto fail_mapping;
        if (dyn[i].d_tag == DT_SYMTAB || dyn[i].d_tag == DT_STRTAB || dyn[i].d_tag == DT_HASH) {
            if (dyn[i].d_un.d_ptr >= limit)
                goto fail_mapping;
            const void* pointer = base + dyn[i].d_un.d_ptr;
            if (dyn[i].d_tag == DT_SYMTAB)
                symbols = pointer;
            if (dyn[i].d_tag == DT_STRTAB)
                strings = pointer;
            if (dyn[i].d_tag == DT_HASH)
                hash = pointer;
        }
    }
    if (!symbols || !strings || !hash || hash[1] > 1024)
        goto fail_mapping;
    fixture = (struct fixture_image){base, limit, symbols, strings, hash[1]};
    munmap(file, length);
    return &fixture;
fail_mapping:
    munmap(base, limit);
fail:
    munmap(file, length);
    return NULL;
}

static void* fixture_dlsym(void* handle, const char* name) {
    if (handle != &fixture)
        return NULL;
    for (uint32_t i = 1; i < fixture.count; ++i)
        if (!strcmp(fixture.strings + fixture.symbols[i].st_name, name))
            return fixture.base + fixture.symbols[i].st_value;
    return NULL;
}
static const char* fixture_dlerror(void) {
    return "test ELF load failed";
}
static int fixture_dlclose(void* handle) {
    return handle == &fixture ? munmap(fixture.base, fixture.length) : -1;
}
#define dlopen fixture_dlopen
#define dlsym fixture_dlsym
#define dlerror fixture_dlerror
#define dlclose fixture_dlclose
