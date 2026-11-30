#include <inttypes.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include <zstd.h>

int main(void)
{
    static unsigned char input[256 * 1024];
    static unsigned char output[sizeof(input)];
    static const unsigned char phrase[] = "Independent translation units and a reproducible payload. ";
    uint32_t state = UINT32_C(0x86b9251b);
    for (size_t i = 0; i < sizeof(input); ++i) {
        state ^= state << 13;
        state ^= state >> 17;
        state ^= state << 5;
        input[i] = i % 128 < 100 ? phrase[i % (sizeof(phrase) - 1)] : (unsigned char)state;
    }

    size_t bound = ZSTD_compressBound(sizeof(input));
    unsigned char *compressed = malloc(bound);
    if (compressed == NULL)
        return 1;

    size_t length = ZSTD_compress(compressed, bound, input, sizeof(input), 9);
    if (ZSTD_isError(length)) {
        fprintf(stderr, "%s\n", ZSTD_getErrorName(length));
        free(compressed);
        return 1;
    }

    size_t decoded = ZSTD_decompress(output, sizeof(output), compressed, length);
    if (decoded != sizeof(input) || memcmp(input, output, sizeof(input)) != 0 ||
        ZSTD_versionNumber() != 10507) {
        free(compressed);
        return 1;
    }

    uint64_t checksum = UINT64_C(14695981039346656037);
    for (size_t i = 0; i < length; ++i) {
        checksum ^= compressed[i];
        checksum *= UINT64_C(1099511628211);
    }
    printf("roundtrip=%zu,%zu,%016" PRIx64 "\n", sizeof(input), length, checksum);
    free(compressed);
    return 0;
}
