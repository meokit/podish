// Test-only: identify the actual Podish CLI's presented window, not the
// Android guest or another host application's pixels.
import CoreGraphics
import Foundation

guard CommandLine.arguments.count == 2, let pid = Int(CommandLine.arguments[1]),
      let windows = CGWindowListCopyWindowInfo([.optionOnScreenOnly, .excludeDesktopElements],
                                                kCGNullWindowID) as? [[String: Any]] else { exit(1) }
for window in windows {
    if window[kCGWindowOwnerPID as String] as? Int == pid,
       window[kCGWindowLayer as String] as? Int == 0,
       let id = window[kCGWindowNumber as String] as? Int {
        print(id)
        exit(0)
    }
}
exit(1)
