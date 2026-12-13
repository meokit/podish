#import <AppKit/AppKit.h>
#import <QuartzCore/QuartzCore.h>
#include <stdatomic.h>

typedef void (*DisplayTick)(void *, uint64_t);

@interface PodishDisplayLink : NSObject {
@public
    DisplayTick callback;
    void *context;
    atomic_bool stopping;
    dispatch_semaphore_t stopped;
}
@end

@implementation PodishDisplayLink
- (void)tick:(CADisplayLink *)link {
    callback(context, (uint64_t)(link.timestamp * 1e9));
}
@end

void *podish_display_start(void *view, DisplayTick callback, void *context) {
    @autoreleasepool {
        PodishDisplayLink *sink = [PodishDisplayLink new];
        sink->context = context;
        sink->callback = callback;
        sink->stopped = dispatch_semaphore_create(0);
        CADisplayLink *link = [(__bridge NSView *)view displayLinkWithTarget:sink selector:@selector(tick:)];
        if (!link) return NULL;
        link.preferredFrameRateRange = CAFrameRateRangeMake(60, 60, 60);
        // The SDL thread can block in the renderer. Keep the display clock independent.
        [NSThread detachNewThreadWithBlock:^{
            @autoreleasepool {
                [link addToRunLoop:NSRunLoop.currentRunLoop forMode:NSDefaultRunLoopMode];
                while (!atomic_load(&sink->stopping)) {
                    @autoreleasepool { CFRunLoopRunInMode(kCFRunLoopDefaultMode, 0.05, true); }
                }
                [link invalidate];
                dispatch_semaphore_signal(sink->stopped);
            }
        }];
        return (__bridge_retained void *)sink;
    }
}

void podish_display_stop(void *handle) {
    PodishDisplayLink *sink = (__bridge_transfer PodishDisplayLink *)handle;
    atomic_store(&sink->stopping, true);
    dispatch_semaphore_wait(sink->stopped, DISPATCH_TIME_FOREVER);
}
