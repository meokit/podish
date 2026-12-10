"""The WebView provider payload, shared by its extractor and its injector.

`android/extract-webview-provider.py` copies exactly these members out of a
Native export, and `tests/tailnet/chrome-webview-exit-node.py` injects exactly
the same list back as a diagnostic overlay. Keeping one list means the overlay
cannot quietly grow an extra path (or lose one) because only one side was
edited, and both sides validate the same properties: each member must be a
regular file with no symlinked ancestors or links, and a second member for the
same destination is an error rather than a silently ignored duplicate.
"""

MEMBERS = (
    "system/product/app/webview/webview.apk",
    "system/product/app/webview/oat/arm64/webview.odex",
    "system/product/app/webview/oat/arm64/webview.vdex",
    # The Browser profile also trims its WebView client app; the same build's
    # Native profile keeps `org.chromium.webview_shell` (Browser2) with its
    # precompiled dex, so the diagnostic layer can open a URL with it.
    "system/product/app/Browser2/Browser2.apk",
    "system/product/app/Browser2/oat/arm64/Browser2.odex",
    "system/product/app/Browser2/oat/arm64/Browser2.vdex",
    "system/etc/permissions/android.software.webview.xml",
)
