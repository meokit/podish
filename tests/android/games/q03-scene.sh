# This script runs inside the disposable guest, after ordinary app admission.
# All real input in Native is received from a screenshot-bound host review.
# Browser game input stays on the actual canvas. The opt-in scheduled Browser
# lifecycle diagnostic uses real Android shell HOME/reentry, never gameplay input.
if [ "$rc" = 0 ] && [ "$focused_observations" -ge 2 ]; then
    q03_home_component="$(timeout 10 cmd package resolve-activity --brief --user 0 -a android.intent.action.MAIN -c android.intent.category.HOME | tail -1)"
    case "$q03_home_component" in
        */*) ;;
        *) q03_home_component=unresolved ;;
    esac
    q03_activity_snapshot() {
        q03_state=other
        q03_windows="$(timeout 8 dumpsys window)" || return
        q03_activities="$(timeout 8 dumpsys activity activities)" || return
        q03_focus="$(printf '%s\n' "$q03_windows" | grep -F mCurrentFocus)"
        q03_resume="$(printf '%s\n' "$q03_activities" | grep -E 'topResumedActivity|mResumedActivity')"
        if [ "$(wm size)" = 'Physical size: 540x320' ]; then
            if printf '%s\n' "$q03_focus" | grep -F "$PACKAGE/" >/dev/null &&
               printf '%s\n' "$q03_resume" | grep -F "$PACKAGE/" >/dev/null; then
                q03_state=app
            elif [ "$q03_home_component" != unresolved ] &&
                 q03_component_matches "$q03_home_component" "$q03_focus" &&
                 q03_component_matches "$q03_home_component" "$q03_resume"; then
                q03_state=home
            fi
        fi
    }
    q03_scene_lifecycle_dir="$(mktemp -d /data/local/tmp/podish-q03-lifecycle.XXXXXX)"
    q03_lifecycle_snapshot() {
        emit "Q03_LIFECYCLE_${1}_BEGIN"
        if [ -n "$q03_scene_lifecycle_dir" ] &&
            timeout 8 logcat -b events -d -v threadtime -s wm_on_paused_called:I wm_on_stop_called:I wm_on_resume_called:I > "$q03_scene_lifecycle_dir/raw"; then
            # Match the exact component/class prefix used by Android callback event tags.
            grep -F "$PACKAGE" "$q03_scene_lifecycle_dir/raw" > "$q03_scene_lifecycle_dir/$1"
            cat "$q03_scene_lifecycle_dir/$1"
        else
            emit "Q03_LIFECYCLE_QUERY_FAILED $1"
        fi
        emit "Q03_LIFECYCLE_${1}_END"
    }
    q03_new_event() {
        # Accept only new timestamped callback rows absent from prior snapshots.
        [ -f "$q03_scene_lifecycle_dir/$1" ] && [ -f "$q03_scene_lifecycle_dir/BASELINE" ] || return 1
        if [ "$1" = REENTRY ]; then
            [ -f "$q03_scene_lifecycle_dir/BACKGROUND" ] || return 1
            grep -vFx -f "$q03_scene_lifecycle_dir/BASELINE" -f "$q03_scene_lifecycle_dir/BACKGROUND" "$q03_scene_lifecycle_dir/$1"
        else
            grep -vFx -f "$q03_scene_lifecycle_dir/BASELINE" "$q03_scene_lifecycle_dir/$1"
        fi | grep -F "$2" | grep -F "$ACTIVITY" >/dev/null
    }
    emit "Q03_HOME_COMPONENT=$q03_home_component"
    q03_lifecycle_snapshot BASELINE
    q03_background_seen=false
    q03_reentered=false
    q03_lifecycle_valid=false
    q03_sampled=false
    q03_last=-1
    q03_previous=other
    @SCHEDULED_LIFECYCLE_HELPERS@
    emit Q03_SCENE_ARMED
    for q03_tick in $(seq 1 300); do
        q03_activity_snapshot
        # Publish the observed focus pair, not ActivityManager's command rc.
        if [ "$q03_state" != "$q03_previous" ]; then
            emit Q03_FOCUS_EVIDENCE_BEGIN
            printf '%s\n' "$q03_focus" "$q03_resume"
            printf '%s\n' "$q03_activities" | grep -E 'ActivityRecord|mState=|reportedDrawn='
            emit Q03_FOCUS_EVIDENCE_END
        fi
        emit "Q03_STATE $q03_state $q03_tick"
        if [ "$q03_state" = home ] && [ "$q03_background_seen" = false ]; then
            # Require time for onStop after the real HOME transition.
            @SCHEDULED_HOME_HOLD@
            q03_activity_snapshot
            if [ "$q03_state" = home ]; then
                q03_lifecycle_snapshot BACKGROUND
                q03_background_seen=true
            fi
        elif [ "$q03_state" = app ] && [ "$q03_background_seen" = true ] && [ "$q03_reentered" = false ]; then
            sleep 3
            q03_activity_snapshot
            if [ "$q03_state" = app ]; then
                q03_lifecycle_snapshot REENTRY
                q03_reentered=true
                if q03_new_event BACKGROUND wm_on_paused_called &&
                   q03_new_event BACKGROUND wm_on_stop_called &&
                   q03_new_event REENTRY wm_on_resume_called; then
                    q03_lifecycle_valid=true
                else
                    emit Q03_LIFECYCLE_CALLBACKS_UNAVAILABLE
                fi
            fi
        fi
        @SCHEDULED_LIFECYCLE_STEP@
        @AUTO_SAMPLE@
        @NATIVE_COMMANDS@
        q03_previous="$q03_state"
        sleep 2
    done
    [ -z "$q03_scene_lifecycle_dir" ] || rm -rf "$q03_scene_lifecycle_dir"
    emit Q03_SCENE_ENDED
fi
