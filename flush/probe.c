#include <errno.h>
#include <fcntl.h>
#include <stdio.h>
#include <string.h>
#include <sys/ioctl.h>
#include <time.h>
#include "atto_predictor_flush.h"
static long long now(void) { struct timespec t; clock_gettime(CLOCK_MONOTONIC, &t); return t.tv_sec * 1000000000ll + t.tv_nsec; }
int main(void) {
    int fd = open("/dev/atto_predictor_flush", O_RDWR | O_CLOEXEC);
    if (fd < 0) { printf("RESULT no device: %s\n", strerror(errno)); return 1; }
    printf("RESULT wrong command refused: %d\n", ioctl(fd, ATTO_PREDICTOR_FLUSH + 1, 0) < 0 && errno == ENOTTY);
    long long t = now(); for (int i = 0; i < 20000; ++i) ioctl(fd, ATTO_PREDICTOR_FLUSH + 1, 0); long long empty = (now() - t) / 20000;
    t = now(); for (int i = 0; i < 20000; ++i) if (ioctl(fd, ATTO_PREDICTOR_FLUSH, 0)) { printf("RESULT flush failed: %s\n", strerror(errno)); return 1; }
    printf("RESULT 20000 flushes, %lld ns each, an empty call %lld ns\n", (now() - t) / 20000, empty); return 0;
}
