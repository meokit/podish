# BEGIN Q03 SCHEDULED BROWSER LIFECYCLE
# Explicit diagnostic opt-in. There is no live Browser guest command channel.
# The operator must reach/review gameplay before the predeclared heartbeat or
# finish the trial. These are real Android shell lifecycle actions, not taps.
q03_schedule_tick=@SCHEDULED_HEARTBEAT@
q03_schedule_hold_seconds=@SCHEDULED_HOLD@
q03_schedule_status=pending
q03_schedule_held=false
q03_schedule_deadline=0
emit "Q03_SCHEDULED_PREDECLARED $q03_schedule_tick $q03_schedule_hold_seconds"
q03_scheduled_block() {
    emit "Q03_SCHEDULED_BLOCKED $1"
    q03_schedule_status=blocked
}
q03_scheduled_hold() {
    if [ "$q03_schedule_status" = await_home ] && [ "$q03_schedule_held" = false ]; then
        emit "Q03_SCHEDULED_HOME_HOLD_BEGIN $q03_schedule_hold_seconds"
        sleep "$q03_schedule_hold_seconds"
        q03_activity_snapshot
        if [ "$q03_state" != home ]; then
            q03_scheduled_block home_focus_lost_during_hold
            return
        fi
        q03_schedule_held=true
        emit Q03_SCHEDULED_HOME_HOLD_END
    else
        sleep 3
    fi
}
q03_scheduled_step() {
    case "$q03_schedule_status" in
        pending)
            [ "$q03_tick" = "$q03_schedule_tick" ] || return
            q03_activity_snapshot
            # Exact scheduled heartbeat, not a delayed retry in another UI.
            if [ "$q03_state" != app ] || [ "$q03_home_component" = unresolved ] ||
               [ "$q03_background_seen" = true ] || [ "$q03_reentered" = true ] ||
               [ -z "$q03_scene_lifecycle_dir" ] ||
               ! grep -F wm_on_resume_called "$q03_scene_lifecycle_dir/BASELINE" | grep -F "$ACTIVITY" >/dev/null; then
                q03_scheduled_block precondition_failed
                return
            fi
            @SCHEDULED_PRE_HOME_SAMPLE@
            emit "Q03_SCHEDULED_HOME_BEGIN $q03_tick"
            timeout 12 input keyevent KEYCODE_HOME
            q03_schedule_rc=$?
            emit "Q03_SCHEDULED_HOME_RC $q03_schedule_rc"
            if [ "$q03_schedule_rc" != 0 ]; then
                q03_scheduled_block home_command_failed
                return
            fi
            q03_schedule_status=await_home
            q03_schedule_deadline=$((q03_tick+8))
            ;;
        await_home)
            # The main loop emits an actual HOME state and collects onPause
            # and onStop after the hold. Do not reenter on a command rc alone.
            if [ "$q03_state" = home ] && [ "$q03_schedule_held" = true ] &&
               [ "$q03_background_seen" = true ]; then
                if ! q03_new_event BACKGROUND wm_on_paused_called ||
                   ! q03_new_event BACKGROUND wm_on_stop_called; then
                    q03_scheduled_block background_callbacks_unavailable
                    return
                fi
                q03_activity_snapshot
                if [ "$q03_state" != home ]; then
                    q03_scheduled_block home_focus_lost_before_reentry
                    return
                fi
                emit Q03_SCHEDULED_REENTRY_BEGIN
                timeout 180 am start -W --user 0 -n "$PACKAGE/$ACTIVITY"
                q03_schedule_rc=$?
                emit "Q03_SCHEDULED_REENTRY_RC $q03_schedule_rc"
                if [ "$q03_schedule_rc" != 0 ]; then
                    q03_scheduled_block reentry_command_failed
                    return
                fi
                q03_schedule_status=await_reentry
                q03_schedule_deadline=$((q03_tick+12))
            elif [ "$q03_tick" -ge "$q03_schedule_deadline" ]; then
                q03_scheduled_block actual_home_not_observed
            fi
            ;;
        await_reentry)
            if [ "$q03_state" = app ] && [ "$q03_reentered" = true ]; then
                if [ "$q03_lifecycle_valid" = true ] &&
                   q03_new_event REENTRY wm_on_resume_called; then
                    q03_schedule_status=complete
                    emit Q03_SCHEDULED_COMPLETE
                else
                    q03_scheduled_block reentry_callbacks_unavailable
                fi
            elif [ "$q03_tick" -ge "$q03_schedule_deadline" ]; then
                q03_scheduled_block actual_reentry_not_observed
            fi
            ;;
    esac
}
# END Q03 SCHEDULED BROWSER LIFECYCLE
