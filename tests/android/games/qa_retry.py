"""Operator-reviewed, one-key Godot retry checkpoint; no automated image QA."""
import json
from pathlib import Path


def approval_matches(path: Path, request: dict) -> bool:
    """A reviewed PNG hash and exact scene/action must match this trial."""
    try:
        return json.loads(path.read_text()) == request
    except (OSError, ValueError):
        return False


GUEST_RETRY = '''if [ "$focused_observations" -ge 2 ] &&
    timeout 15 logcat -d -v brief -s godot:V | grep -F 'PODISH_GAME_RENDERER rd=false'; then
    emit QA_RETRY_WAIT
    approved=false
    for tick in $(seq 1 60); do
        if [ -f /podish-desktop/qa-retry-command.txt ]; then
            approved=true
            if [ "$(cat /podish-desktop/qa-retry-command.txt)" = KEYCODE_ENTER ] &&
                timeout 8 dumpsys window | grep -F mCurrentFocus | grep -F "$PACKAGE/"; then
                emit QA_RETRY_INPUT_BEGIN
                timeout 8 input keyevent KEYCODE_ENTER
                rc=$?
                emit QA_RETRY_INPUT_RC=$rc
                if [ "$rc" = 0 ]; then
                    sleep 4
                    emit QA_RETRY_AFTER
                    sleep 5
                fi
            else
                emit QA_RETRY_FOCUS_OR_ACTION_REJECTED
            fi
            break
        fi
        sleep 1
    done
    $approved || emit QA_RETRY_NOT_APPROVED
fi'''
