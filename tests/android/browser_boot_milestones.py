"""Parse only real guest-observation milestones, not UI state or property names."""

import re


def boot_milestones(message: str) -> tuple[str, ...]:
    if "[guest kmsg]" not in message:
        return ()
    milestones = []
    # The existing prepared-image shell observation reads getprop; the init
    # property name or a first-frame notification isn't a value.
    if "[wasm-boot] uptime=" in message and re.search(r"\bboot_completed=1(?:\s|$)", message):
        milestones.append("boot_completed")
    # ActivityTaskManager's displayed event is guest-side evidence. It still
    # needs a real canvas capture to establish visible Launcher output.
    if re.search(r"Displayed com\.android\.launcher3/", message):
        milestones.append("launcher_displayed")
    return tuple(milestones)
