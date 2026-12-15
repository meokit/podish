#include "logger.h"
#include <cstdarg>
#include <cstdio>
#include "browser_smp.h"
#include "state.h"
#include "worker_defer.h"

static LogCallback g_LogCallback = nullptr;
static void* g_LogUserdata = nullptr;

void SetGlobalLogCallback(LogCallback callback, void* userdata) {
    g_LogCallback = callback;
    g_LogUserdata = userdata;
}

void LogMsg(int level, const char* fmt, ...) {
#if FIBERCPU_BROWSER_SMP
    if (fiberish::browser_lane) return;  // Log callbacks can re-enter CoreCLR.
#endif
    if (fiberish::WorkerDeferGlobalLog()) return;
    if (!g_LogCallback) return;

    char buffer[2048];
    va_list args;
    va_start(args, fmt);
    vsnprintf(buffer, sizeof(buffer), fmt, args);
    va_end(args);

    g_LogCallback(level, buffer, g_LogUserdata);
}

void LogMsgState(EmuState* state, int level, const char* fmt, ...) {
#if FIBERCPU_BROWSER_SMP
    if (fiberish::browser_lane) return;  // Log callbacks can re-enter CoreCLR.
#endif
    if (fiberish::WorkerDeferActive(state)) {
        fiberish::WorkerDeferLog(state);
        return;
    }
    if (state && state->log_callback) {
        char buffer[2048];
        va_list args;
        va_start(args, fmt);
        vsnprintf(buffer, sizeof(buffer), fmt, args);
        va_end(args);
        state->log_callback(level, buffer, state->log_userdata);
        return;
    }
    if (state && state->log_callback) {
        char buffer[2048];
        va_list args;
        va_start(args, fmt);
        vsnprintf(buffer, sizeof(buffer), fmt, args);
        va_end(args);
        state->log_callback(level, buffer, state->log_userdata);
        return;
    }
    // No fallback to global logger for per-task logging isolation
}
