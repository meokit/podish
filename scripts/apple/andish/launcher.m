// Native welcome/settings screen for the separate Andish emulator app.
// After setup, replace this process so SDL owns the main thread and display.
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

static void addPreference(NSView *view, NSString *title, NSPopUpButton *control, CGFloat y)
{
    NSTextField *label = [NSTextField labelWithString:title];
    label.frame = NSMakeRect(0, y + 3, 118, 22);
    control.frame = NSMakeRect(120, y, 200, 28);
    control.accessibilityLabel = title;
    [view addSubview:label];
    [view addSubview:control];
}

// This is the only native setup screen. Keep the bundled config authoritative
// and persist just the user's choices in a separate local JSON profile.
static BOOL configureDevice(NSString *bundledProfile, NSString *savedProfile, NSString *data, NSError **error)
{
    NSData *source = [NSData dataWithContentsOfFile:bundledProfile options:0 error:error];
    if (!source) return NO;
    id parsed = [NSJSONSerialization JSONObjectWithData:source options:NSJSONReadingMutableContainers error:error];
    if (![parsed isKindOfClass:[NSMutableDictionary class]]) {
        if (error && !*error)
            *error = [NSError errorWithDomain:@"Andish" code:1
                userInfo:@{NSLocalizedDescriptionKey: @"The packaged device profile is invalid."}];
        return NO;
    }
    NSMutableDictionary *profile = parsed;
    NSData *previous = [NSData dataWithContentsOfFile:savedProfile];
    id settings = previous ? [NSJSONSerialization JSONObjectWithData:previous options:0 error:NULL] : nil;
    NSArray *orientations = @[@"landscape", @"portrait"];
    NSArray *memory = @[@1024, @1536, @2048];
    NSArray *limits = @[@15, @30, @60];
    if ([settings isKindOfClass:[NSDictionary class]]) {
        if ([orientations containsObject:settings[@"orientation"]]) profile[@"orientation"] = settings[@"orientation"];
        if ([limits containsObject:settings[@"fps"]]) profile[@"fps"] = settings[@"fps"];
        if ([memory containsObject:settings[@"memoryMiB"]]) profile[@"memoryMiB"] = settings[@"memoryMiB"];
    }

    [NSApplication sharedApplication];
    [NSApp setActivationPolicy:NSApplicationActivationPolicyRegular];
    [NSApp activateIgnoringOtherApps:YES];
    NSPopUpButton *orientation = [[NSPopUpButton alloc] initWithFrame:NSZeroRect pullsDown:NO];
    [orientation addItemsWithTitles:@[@"Landscape", @"Portrait"]];
    NSUInteger selected = [orientations indexOfObject:profile[@"orientation"]];
    [orientation selectItemAtIndex:selected == NSNotFound ? 0 : (NSInteger)selected];
    NSPopUpButton *budget = [[NSPopUpButton alloc] initWithFrame:NSZeroRect pullsDown:NO];
    [budget addItemsWithTitles:@[@"1 GiB", @"1.5 GiB (recommended)", @"2 GiB"]];
    selected = [memory indexOfObject:profile[@"memoryMiB"]];
    [budget selectItemAtIndex:selected == NSNotFound ? 1 : (NSInteger)selected];

    NSPopUpButton *limit = [[NSPopUpButton alloc] initWithFrame:NSZeroRect pullsDown:NO];
    for (NSNumber *fps in limits)
        [limit addItemWithTitle:[NSString stringWithFormat:@"%@ fps", fps]];
    selected = [limits indexOfObject:profile[@"fps"]];
    [limit selectItemAtIndex:selected == NSNotFound ? 2 : (NSInteger)selected];

    NSView *accessory = [[NSView alloc] initWithFrame:NSMakeRect(0, 0, 320, 116)];
    addPreference(accessory, @"Orientation", orientation, 81);
    addPreference(accessory, @"Memory", budget, 45);
    addPreference(accessory, @"Frame rate limit", limit, 9);

    while (YES) {
        NSAlert *welcome = [NSAlert new];
        welcome.messageText = @"Welcome to Andish";
        welcome.informativeText = @"Android 13 on your Mac. Choose your display and memory. Your apps and data are saved locally.";
        welcome.accessoryView = accessory;
        [welcome addButtonWithTitle:@"Start Android"];
        [welcome addButtonWithTitle:@"Quit"];
        [welcome addButtonWithTitle:@"Reset Android data…"];
        NSInteger response = [welcome runModal];
        if (response == NSAlertFirstButtonReturn) {
            profile[@"orientation"] = orientations[(NSUInteger)orientation.indexOfSelectedItem];
            profile[@"fps"] = limits[(NSUInteger)limit.indexOfSelectedItem];
            profile[@"memoryMiB"] = memory[(NSUInteger)budget.indexOfSelectedItem];
            NSData *encoded = [NSJSONSerialization dataWithJSONObject:profile options:NSJSONWritingPrettyPrinted error:error];
            return encoded && [encoded writeToFile:savedProfile options:NSDataWritingAtomic error:error];
        }
        if (response != NSAlertThirdButtonReturn) return NO;
        NSAlert *confirm = [NSAlert new];
        confirm.alertStyle = NSAlertStyleWarning;
        confirm.messageText = @"Reset Android data?";
        confirm.informativeText = @"This permanently deletes all Android apps, files and settings. The bundled Android image and your emulator preferences are kept.";
        [confirm addButtonWithTitle:@"Cancel"];
        [confirm addButtonWithTitle:@"Erase data"];
        if ([confirm runModal] == NSAlertSecondButtonReturn) {
            // The launcher already holds session.lock exclusively.
            NSFileManager *fm = [NSFileManager defaultManager];
            if ([fm fileExistsAtPath:data] && ![fm removeItemAtPath:data error:error]) return NO;
            if (!createDirectory(data, error)) return NO;
            NSAlert *done = [NSAlert new];
            done.messageText = @"Android data reset";
            done.informativeText = @"The next launch will start with a clean device.";
            [done runModal];
        }
        // A new alert can own the same controls after the previous modal closes.
        welcome.accessoryView = nil;
    }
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
        unsetenv("PODISH_WAYLAND_IMMERSIVE");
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
        NSString *runtimeRoot = [state stringByAppendingPathComponent:@".fiberpod"];
        NSString *data = [state stringByAppendingPathComponent:@"data"];
        NSString *logs = [state stringByAppendingPathComponent:@"logs"];
        NSString *engineLog = [logs stringByAppendingPathComponent:@"engine.log"];
        NSString *volume = [data stringByAppendingString:@":/data"];
        NSArray<NSString *> *run = @[runtime, @"--root", runtimeRoot, @"android", @"run", @"--config", profile,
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
        if (!createDirectory(state, &error) || !createDirectory(logs, &error))
            return fail(error.localizedDescription, gui);
        // The lock is deliberately retained across exec. It serializes access
        // to the persistent SilkFS volume even for direct Terminal launches.
        NSString *lockPath = [state stringByAppendingPathComponent:@"session.lock"];
        int lockfd = open(lockPath.fileSystemRepresentation, O_CREAT | O_RDWR | O_NOFOLLOW, 0600);
        if (lockfd < 0 || flock(lockfd, LOCK_EX | LOCK_NB) != 0) {
            if (lockfd >= 0) close(lockfd);
            return fail(@"Another Andish session is using this device, or its lock is unavailable.", gui);
        }
        if (gui) {
            NSString *savedProfile = [state stringByAppendingPathComponent:@"device.json"];
            if (!configureDevice(profile, savedProfile, data, &error)) {
                close(lockfd);
                return error ? fail(error.localizedDescription, YES) : 0;
            }
            run = @[runtime, @"--root", runtimeRoot, @"android", @"run", @"--config", savedProfile,
                    @"--image", image, @"--data-volume", volume,
                    @"--log-level", @"info", @"--log-file", engineLog];
            setenv("PODISH_WAYLAND_IMMERSIVE", "1", 1);
        }
        if (!createDirectory(data, &error))
            return fail(error.localizedDescription, gui);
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
