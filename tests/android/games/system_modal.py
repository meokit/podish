"""Mechanical Android system-dialog interaction, not visual or gameplay QA."""
import re
import json
import xml.etree.ElementTree as ET

def immersive_ok_target(xml, width, height):
    # Android 13 framework immersive_mode_cling.xml uses android:id/ok.
    # Accept exactly one visible/in-bounds, enabled clickable system button.
    try:
        tree=ET.fromstring(xml)
    except ET.ParseError:
        return None
    candidates=[]
    for node in tree.iter("node"):
        a=node.attrib
        if (a.get("resource-id")!="android:id/ok" or a.get("package")!="android"
                or a.get("class")!="android.widget.Button" or a.get("enabled")!="true"
                or a.get("clickable")!="true"):
            continue
        m=re.fullmatch(r"\[(\d+),(\d+)\]\[(\d+),(\d+)\]",a.get("bounds",""))
        if not m:
            continue
        x1,y1,x2,y2=map(int,m.groups())
        if 0<=x1<x2<=width and 0<=y1<y2<=height:
            candidates.append(((x1+x2)//2,(y1+y2)//2))
    return candidates[0] if len(candidates)==1 else None

def reviewed_native_tap(path, request):
    """Operator supplies guest-display coordinates after viewing this run's PNG."""
    try:
        reviewed = json.loads(path.read_text())
    except (OSError, ValueError):
        return None
    if not isinstance(reviewed, dict):
        return None
    tap = reviewed.pop("tap", None)
    if reviewed != request or not isinstance(tap, list) or len(tap) != 2:
        return None
    if any(type(value) is not int for value in tap):
        return None
    width, height = request["guest_size"]
    return tuple(tap) if 0 <= tap[0] < width and 0 <= tap[1] < height else None

def write_native_tap(target, tap):
    """Publish one complete line for the guest shell's read command."""
    pending = target.with_suffix(".tmp")
    pending.write_text(f"{tap[0]} {tap[1]}" + chr(10))
    pending.replace(target)


# The operator must review an actual current screenshot of the ordinary
# immersive confirmation, not guess a coordinate from an earlier trial.
GUEST_NATIVE_MODAL = """if [ "$modal_requested" = false ] &&
    printf '%s\\n' "$windows" | grep -F mCurrentFocus | grep -F ImmersiveModeConfirmation &&
    printf '%s\\n' "$activities" | grep -E 'topResumedActivity|mResumedActivity' | grep -F "$PACKAGE/" &&
    [ "$(wm size)" = 'Physical size: 540x320' ]; then
    modal_requested=true
    emit QA_MODAL_WAIT
    received=false
    for tick in $(seq 1 60); do
        if [ -f /podish-desktop/qa-modal-command.txt ]; then
            received=true
            read -r x y extra < /podish-desktop/qa-modal-command.txt
            case "$x" in ''|*[!0-9]*) emit QA_MODAL_REJECTED; break ;; esac
            case "$y" in ''|*[!0-9]*) emit QA_MODAL_REJECTED; break ;; esac
            if [ -z "$extra" ] && [ "$x" -lt 540 ] && [ "$y" -lt 320 ] &&
                [ "$(wm size)" = 'Physical size: 540x320' ] &&
                timeout 8 dumpsys window | grep -F mCurrentFocus | grep -F ImmersiveModeConfirmation &&
                timeout 8 dumpsys activity activities | grep -E 'topResumedActivity|mResumedActivity' | grep -F "$PACKAGE/"; then
                emit QA_MODAL_TAP_BEGIN
                timeout 8 input tap "$x" "$y"
                rc=$?
                emit QA_MODAL_TAP_RC=$rc
                if [ "$rc" = 0 ]; then
                    sleep 4
                    emit QA_MODAL_AFTER
                    sleep 5
                fi
            else
                emit QA_MODAL_REJECTED
            fi
            break
        fi
        sleep 1
    done
    $received || emit QA_MODAL_NOT_APPROVED
fi"""

# Separate opt-in game input: only a reviewed current Unciv language menu.
# No guessed coordinates or confirmation of an unlabeled subsequent button.
GUEST_UNCIV_LANGUAGE = """if [ "$focused_observations" -ge 2 ] &&
    [ "$(wm size)" = 'Physical size: 540x320' ] &&
    timeout 8 dumpsys window | grep -F mCurrentFocus | grep -F "$PACKAGE/"; then
    emit QA_LANGUAGE_WAIT
    received=false
    for tick in $(seq 1 60); do
        if [ -f /podish-desktop/qa-language-command.txt ]; then
            received=true
            read -r x y extra < /podish-desktop/qa-language-command.txt
            case "$x" in ''|*[!0-9]*) emit QA_LANGUAGE_REJECTED; break ;; esac
            case "$y" in ''|*[!0-9]*) emit QA_LANGUAGE_REJECTED; break ;; esac
            if [ -z "$extra" ] && [ "$x" -lt 540 ] && [ "$y" -lt 320 ] &&
                [ "$(wm size)" = 'Physical size: 540x320' ] &&
                timeout 8 dumpsys window | grep -F mCurrentFocus | grep -F "$PACKAGE/" &&
                timeout 8 dumpsys activity activities | grep -E 'topResumedActivity|mResumedActivity' | grep -F "$PACKAGE/"; then
                emit QA_LANGUAGE_TAP_BEGIN
                timeout 8 input tap "$x" "$y"
                rc=$?
                emit QA_LANGUAGE_TAP_RC=$rc
                if [ "$rc" = 0 ]; then
                    sleep 4
                    emit QA_LANGUAGE_AFTER
                    sleep 5
                fi
            else
                emit QA_LANGUAGE_REJECTED
            fi
            break
        fi
        sleep 1
    done
    $received || emit QA_LANGUAGE_NOT_APPROVED
fi"""
