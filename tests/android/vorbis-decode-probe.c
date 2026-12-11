#include <fcntl.h>
#include <media/NdkMediaCodec.h>
#include <media/NdkMediaExtractor.h>
#include <media/NdkMediaFormat.h>
#include <stdbool.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/stat.h>
#include <unistd.h>

static void check(bool ok, const char* message) {
    if (ok)
        return;
    fprintf(stderr, "%s\n", message);
    exit(EXIT_FAILURE);
}

static void check_media(media_status_t status, const char* action) {
    if (status == AMEDIA_OK)
        return;
    fprintf(stderr, "%s failed (%d)\n", action, status);
    exit(EXIT_FAILURE);
}

int main(int argc, char** argv) {
    check(argc == 2, "usage: vorbis-decode-probe sample.ogg");

    AMediaCodec* named = AMediaCodec_createCodecByName("c2.android.vorbis.decoder");
    check(named != NULL, "c2.android.vorbis.decoder is unavailable");
    check_media(AMediaCodec_delete(named), "release named decoder");
    AMediaCodec* codec = AMediaCodec_createDecoderByType("audio/vorbis");
    check(codec != NULL, "audio/vorbis decoder is unavailable");

    int fd = open(argv[1], O_RDONLY | O_CLOEXEC);
    struct stat sample;
    if (fd < 0 || fstat(fd, &sample) != 0) {
        perror(argv[1]);
        return EXIT_FAILURE;
    }
    AMediaExtractor* extractor = AMediaExtractor_new();
    check(extractor != NULL, "could not create media extractor");
    check_media(AMediaExtractor_setDataSourceFd(extractor, fd, 0, sample.st_size), "open media source");
    close(fd);
    AMediaFormat* format = AMediaExtractor_getTrackFormat(extractor, 0);
    const char* mime;
    check(format != NULL && AMediaFormat_getString(format, AMEDIAFORMAT_KEY_MIME, &mime) &&
              strcmp(mime, "audio/vorbis") == 0,
          "first track is not Vorbis");
    check_media(AMediaExtractor_selectTrack(extractor, 0), "select Vorbis track");
    check_media(AMediaCodec_configure(codec, format, NULL, NULL, 0), "configure decoder");
    AMediaFormat_delete(format);
    check_media(AMediaCodec_start(codec), "start decoder");

    size_t pcm_bytes = 0;
    bool nonzero = false, input_eos = false, output_eos = false;
    for (int attempt = 0; attempt < 250 && !output_eos && (pcm_bytes < 4096 || !nonzero); ++attempt) {
        if (!input_eos) {
            ssize_t index = AMediaCodec_dequeueInputBuffer(codec, 10000);
            check(index >= 0 || index == AMEDIACODEC_INFO_TRY_AGAIN_LATER, "dequeue input buffer failed");
            if (index >= 0) {
                size_t capacity;
                uint8_t* buffer = AMediaCodec_getInputBuffer(codec, index, &capacity);
                check(buffer != NULL, "input buffer is unavailable");
                ssize_t size = AMediaExtractor_readSampleData(extractor, buffer, capacity);
                input_eos = size < 0;
                int64_t time = input_eos ? 0 : AMediaExtractor_getSampleTime(extractor);
                check_media(AMediaCodec_queueInputBuffer(codec, index, 0, input_eos ? 0 : (size_t)size, time,
                                                         input_eos ? AMEDIACODEC_BUFFER_FLAG_END_OF_STREAM : 0),
                            "queue Vorbis packet");
                if (!input_eos)
                    AMediaExtractor_advance(extractor);
            }
        }
        AMediaCodecBufferInfo info;
        ssize_t index = AMediaCodec_dequeueOutputBuffer(codec, &info, 10000);
        if (index < 0) {
            check(index == AMEDIACODEC_INFO_TRY_AGAIN_LATER || index == AMEDIACODEC_INFO_OUTPUT_FORMAT_CHANGED ||
                      index == AMEDIACODEC_INFO_OUTPUT_BUFFERS_CHANGED,
                  "dequeue output buffer failed");
            continue;
        }
        if (info.size > 0) {
            size_t capacity;
            const uint8_t* buffer = AMediaCodec_getOutputBuffer(codec, index, &capacity);
            check(buffer != NULL && info.offset >= 0 && (size_t)info.offset <= capacity &&
                      (size_t)info.size <= capacity - (size_t)info.offset,
                  "invalid output buffer");
            for (int32_t offset = 0; !nonzero && offset < info.size; ++offset)
                nonzero = buffer[(size_t)info.offset + (size_t)offset] != 0;
            pcm_bytes += (size_t)info.size;
        }
        output_eos = (info.flags & AMEDIACODEC_BUFFER_FLAG_END_OF_STREAM) != 0;
        check_media(AMediaCodec_releaseOutputBuffer(codec, index, false), "release output buffer");
    }

    check_media(AMediaCodec_stop(codec), "stop decoder");
    check_media(AMediaCodec_delete(codec), "release decoder");
    check_media(AMediaExtractor_delete(extractor), "release extractor");
    check(pcm_bytes >= 4096 && nonzero, "decoder produced insufficient nonzero PCM");
    printf("Decoded %zu bytes of PCM\n", pcm_bytes);
    return EXIT_SUCCESS;
}
