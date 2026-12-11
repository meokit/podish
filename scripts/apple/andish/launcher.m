// Small native bootstrapper for the separate Andish emulator app.
// Replace this process with the packaged NativeAOT renderer/runtime so SDL owns
// the main thread, window, menu, and normal close lifecycle.
#import <AppKit/AppKit.h>
#import <Foundation/Foundation.h>
#include <dlfcn.h>
#include <errno.h>
#include <fcntl.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/file.h>
#include <unistd.h>

static int fail(NSString *message, BOOL showAlert)
{
    fprintf(stderr, "Andish: %s\n", message.UTF8String);
    if (showAlert) {
        [NSApplication sharedApplication];
        [NSApp activateIgnoringOtherApps:YES];
        NSAlert *alert = [NSAlert new];
        alert.messageText = @"Andish could not start";
        alert.informativeText = message;
        [alert runModal];
    }
    return 125;
}

static BOOL createDirectory(NSString *path, NSError **error)
{
    return [[NSFileManager defaultManager] createDirectoryAtPath:path
                     withIntermediateDirectories:YES
                                      attributes:@{NSFilePosixPermissions: @0700}
                                           error:error];
}

static int launch(NSArray<NSString *> *arguments)
{
    NSMutableArray<NSData *> *storage = [NSMutableArray array];
    for (NSString *arg in arguments) {
        const char *value = arg.fileSystemRepresentation;
        [storage addObject:[NSData dataWithBytes:value length:strlen(value) + 1]];
    }
    char **argv = calloc(storage.count + 1, sizeof(char *));
    if (!argv) return ENOMEM;
    for (NSUInteger i = 0; i < storage.count; ++i) argv[i] = (char *)storage[i].bytes;
    execv(argv[0], argv);
    int saved = errno;
    free(argv);
    return saved;
}

int main(int argc, const char *argv[])
{
    @autoreleasepool {
        NSBundle *bundle = [NSBundle mainBundle];
        BOOL fixture = [[bundle objectForInfoDictionaryKey:@"AndishFixture"] boolValue];
        BOOL preflight = NO, version = NO;
        NSString *stateOverride = nil;
        for (int i = 1; i < argc; ++i) {
            if (strcmp(argv[i], "--preflight") == 0) preflight = YES;
            else if (strcmp(argv[i], "--version") == 0) version = YES;
            else if (fixture && strcmp(argv[i], "--state-dir") == 0 && i + 1 < argc) {
                stateOverride = [NSString stringWithUTF8String:argv[++i]];
            } else if (strncmp(argv[i], "-psn_", 5) != 0) {
                return fail(@"Unknown launcher argument.", NO);
            }
        }
        if (preflight && version) return fail(@"Choose one launcher check.", NO);
        if (stateOverride && ![stateOverride isAbsolutePath])
            return fail(@"Fixture --state-dir must be an absolute path.", NO);
        BOOL gui = !preflight && !version && !stateOverride && !isatty(STDERR_FILENO);

        NSString *bin = [[bundle executablePath] stringByDeletingLastPathComponent];
        NSString *resources = [bundle resourcePath];
        NSString *runtime = [bin stringByAppendingPathComponent:@"Podish.Cli"];
        NSString *image = [resources stringByAppendingPathComponent:@"native"];
        NSString *profile = [resources stringByAppendingPathComponent:@"device.json"];
        NSArray<NSString *> *libraries = @[@"libSDL2-2.0.dylib", @"libSkiaSharp.dylib",
                                           @"libHarfBuzzSharp.dylib", @"libEGL.dylib", @"libGLESv2.dylib"];
        NSFileManager *fm = [NSFileManager defaultManager];
        if (![fm isExecutableFileAtPath:runtime] ||
            ![fm isReadableFileAtPath:profile] ||
            ![fm isReadableFileAtPath:[image stringByAppendingPathComponent:@"image.json"]])
            return fail(@"The packaged runtime, device profile, or image is missing.", gui);
        for (NSString *name in libraries) {
            if (![fm isReadableFileAtPath:[bin stringByAppendingPathComponent:name]])
                return fail([NSString stringWithFormat:@"Packaged native library is missing: %@", name], gui);
        }

        // Do not inherit a developer's graphics backend or path. All libraries
        // are siblings of the NativeAOT executable, and ANGLE uses an absolute
        // bundle-local directory for its dlopen.
        setenv("PODISH_HOST_GL_BACKEND", "angle", 1);
        setenv("PODISH_ANGLE_DIR", bin.fileSystemRepresentation, 1);
        setenv("SDL_APP_NAME", fixture ? "Andish Fixture" : "Andish", 1);
        setenv("PODISH_WAYLAND_WINDOW_TITLE", fixture ? "Andish Fixture" : "Andish", 1);
        unsetenv("PODISH_HOST_ZINK_LIBRARY");
        unsetenv("PODISH_WAYLAND_SCALE");
        unsetenv("DYLD_LIBRARY_PATH");
        unsetenv("DYLD_FALLBACK_LIBRARY_PATH");
        unsetenv("DYLD_FRAMEWORK_PATH");

        if (version) {
            int error = launch(@[runtime, @"--version"]);
            return fail([NSString stringWithUTF8String:strerror(error)], NO);
        }
        NSString *support = NSSearchPathForDirectoriesInDomains(NSApplicationSupportDirectory, NSUserDomainMask, YES).firstObject;
        if (!support) return fail(@"Cannot find the user Application Support directory.", gui);
        NSString *state = stateOverride ?: [support stringByAppendingPathComponent:fixture ? @"Andish Fixture" : @"Andish"];
        NSString *data = [state stringByAppendingPathComponent:@"data"];
        NSString *logs = [state stringByAppendingPathComponent:@"logs"];
        NSString *engineLog = [logs stringByAppendingPathComponent:@"engine.log"];
        NSString *volume = [data stringByAppendingString:@":/data"];
        NSArray<NSString *> *run = @[runtime, @"android-run", @"--config", profile,
                                     @"--image", image, @"--data-volume", volume,
                                     @"--log-level", @"info", @"--log-file", engineLog];

        if (preflight) {
            // Headless CI: resolve the exact packaged dylibs without invoking
            // SDL or guest graphics, and ask the real CLI to parse the launch.
            for (NSString *name in libraries) {
                NSString *path = [bin stringByAppendingPathComponent:name];
                void *handle = dlopen(path.fileSystemRepresentation, RTLD_NOW | RTLD_LOCAL);
                if (!handle)
                    return fail([NSString stringWithFormat:@"Cannot load %@: %s", name, dlerror()], NO);
                dlclose(handle);
            }
            int error = launch([run arrayByAddingObjectsFromArray:@[@"--dry-run", @"--check-runtime"]]);
            return fail([NSString stringWithUTF8String:strerror(error)], NO);
        }

        NSError *error = nil;
        if (!createDirectory(state, &error) || !createDirectory(data, &error) || !createDirectory(logs, &error))
            return fail(error.localizedDescription, gui);
        // The lock is deliberately retained across exec. It serializes access
        // to the persistent SilkFS volume even for direct Terminal launches.
        NSString *lockPath = [state stringByAppendingPathComponent:@"session.lock"];
        int lockfd = open(lockPath.fileSystemRepresentation, O_CREAT | O_RDWR | O_NOFOLLOW, 0600);
        if (lockfd < 0 || flock(lockfd, LOCK_EX | LOCK_NB) != 0) {
            if (lockfd >= 0) close(lockfd);
            return fail(@"Another Andish session is using this device, or its lock is unavailable.", gui);
        }
        if (chdir(state.fileSystemRepresentation) != 0)
            return fail(@"Cannot enter the writable Android state directory.", gui);

        // Keep current-session diagnostics in Application Support, never in the
        // application bundle (which may be on a read-only mounted DMG).
        NSString *console = [logs stringByAppendingPathComponent:@"console.log"];
        int logfd = open(console.fileSystemRepresentation, O_CREAT | O_WRONLY | O_TRUNC | O_NOFOLLOW, 0600);
        int enginefd = open(engineLog.fileSystemRepresentation, O_CREAT | O_WRONLY | O_TRUNC | O_NOFOLLOW, 0600);
        if (logfd < 0 || enginefd < 0)
            return fail(@"Cannot create the emulator log files.", gui);
        close(enginefd);
        if (dup2(logfd, STDOUT_FILENO) < 0 || dup2(logfd, STDERR_FILENO) < 0)
            return fail(@"Cannot redirect emulator logs.", gui);
        if (logfd > STDERR_FILENO) close(logfd);
        fprintf(stderr, "Andish: launching packaged Android image %s\n", image.fileSystemRepresentation);
        int execError = launch(run);
        return fail([NSString stringWithFormat:@"Cannot execute the packaged runtime: %s", strerror(execError)], gui);
    }
}
