# Opt-in Q03 per-app presentation collector. Only invoke after actual gameplay
# has been independently reviewed. No host display/canvas/refresh substitution.
# Embedded test-only helper calls CLOCK_MONOTONIC via Linux AArch64 syscall.
q03_emit() { emit "Q03_PRESENT_$*"; }
q03_clock() { "$q03_tmp/clock"; }
# Android mksh arithmetic may be 32-bit. AWK's doubles represent every
# integer ns exactly through 2^53; reject a larger epoch instead of rounding.
q03_deadline() {
    awk -v start="$1" -v seconds="$2" 'BEGIN {
        end=start+seconds*1000000000
        if (start<=0 || end>9007199254740991) exit 1
        printf "%.0f\n",end
    }'
}
q03_before_end() {
    awk -v now="$1" -v end="$2" 'BEGIN {exit !(now<end)}'
}
q03_foreground() {
    timeout 8 dumpsys window | grep -F mCurrentFocus | grep -F "$PACKAGE/" >/dev/null &&
    timeout 8 dumpsys activity activities | grep -E 'topResumedActivity|mResumedActivity' |
        grep -F "$PACKAGE/" >/dev/null
}
q03_get_layer() {
    q03_list="$(timeout 8 dumpsys SurfaceFlinger --list)" || return 1
    q03_short_activity=".${ACTIVITY#"$PACKAGE."}"
    # Select one exact SurfaceView BLAST name for this component, not parent,
    # background, activity decoration, display or another application.
    q03_candidates="$(printf '%s\n' "$q03_list" |
        awk -v full="SurfaceView[$PACKAGE/$ACTIVITY](BLAST)#" -v short="SurfaceView[$PACKAGE/$q03_short_activity](BLAST)#" '
            { for (i=1;i<=2;i++) {
                p = (i==1 ? full : short)
                if (index($0,p)==1 && substr($0,length(p)+1) ~ /^[0-9]+$/) {print; break}
            }}')"
    [ "$(printf '%s\n' "$q03_candidates" | grep -c .)" = 1 ] || return 1
    printf '%s\n' "$q03_candidates"
}
q03_poll() {
    # Keep raw snapshot in guest scratch until the measurement window closes.
    # No kmsg stream of 128 rows inside the timed window.
    q03_before="$(q03_clock)" || return 1
    timeout 8 dumpsys SurfaceFlinger --latency "$q03_layer" > "$q03_tmp/poll-$1"
    q03_rc=$?
    q03_after="$(q03_clock)" || return 1
    printf '%s %s %s\n' "$q03_before" "$q03_after" "$q03_rc" > "$q03_tmp/meta-$1"
}
q03_emit_history() {
    q03_index=0
    while [ "$q03_index" -lt "$q03_poll_count" ]; do
        read -r qb qa qrc < "$q03_tmp/meta-$q03_index"
        # Keep every raw data row, including zero/pending actual timestamps.
        # Explicit row ordinals and row counts detect kmsg truncation/loss.
        qrows="$(awk 'NF==3 && $1 ~ /^[0-9]+$/ && $2 ~ /^[0-9]+$/ && $3 ~ /^[0-9]+$/ {n++} END {print n+0}' "$q03_tmp/poll-$q03_index")"
        q03_emit "POLL $q03_window $q03_index $qb $qa $qrc $qrows"
        awk -v w="$q03_window" -v p="$q03_index" '
            BEGIN { n=0 }
            NF==1 && $1 ~ /^[0-9]+$/ { print "PERIOD",w,p,$1; next }
            NF==3 && $1 ~ /^[0-9]+$/ && $2 ~ /^[0-9]+$/ && $3 ~ /^[0-9]+$/ {
                print "ROW",w,p,n++,$1,$2,$3; next
            }
            NF!=0 { print "BAD_HISTORY",w,p }
        ' "$q03_tmp/poll-$q03_index" | while IFS= read -r q03_record; do
            # One marker per write; a large AWK stdio buffer to Browser's
            # /dev/kmsg can otherwise split a row between logger messages.
            # This happens only after the measurement window has ended.
            q03_emit "$q03_record"
        done
        q03_emit "END_POLL $q03_window $q03_index"
        q03_index=$((q03_index+1))
    done
}
q03_sample() (
    # Subshell prevents test scratch variables from contaminating scene logic.
    q03_warmup="$1"; q03_seconds="$2"; q03_repeats="$3"
    for q03_arg in "$@"; do
        case "$q03_arg" in ''|*[!0-9]*) return 1 ;; esac
    done
    [ "$#" = 3 ] && [ "$q03_warmup" -ge 1 ] && [ "$q03_warmup" -le 120 ] &&
        [ "$q03_seconds" -ge 1 ] && [ "$q03_seconds" -le 120 ] &&
        [ "$q03_repeats" -ge 1 ] && [ "$q03_repeats" -le 10 ] || return 1
    q03_tmp="$(mktemp -d /data/local/tmp/podish-q03.XXXXXX)" || return 1
    trap 'rm -rf "$q03_tmp"' EXIT
    q03_emit "BEGIN $q03_warmup $q03_seconds $q03_repeats"
    if ! printf '%s' '@Q03_CLOCK_BASE64@' | base64 -d > "$q03_tmp/clock" ||
       ! chmod 700 "$q03_tmp/clock"; then
        q03_emit CLOCK_UNAVAILABLE
        q03_emit END
        return 1
    fi
    if ! q03_foreground; then
        q03_emit FOCUS_LOST
        q03_emit END
        return 1
    fi
    q03_wb="$(q03_clock)" || { q03_emit CLOCK_UNAVAILABLE; q03_emit END; return 1; }
    sleep "$q03_warmup"
    q03_we="$(q03_clock)" || { q03_emit CLOCK_UNAVAILABLE; q03_emit END; return 1; }
    q03_emit "WARMUP $q03_wb $q03_we"
    for q03_window in $(seq 1 "$q03_repeats"); do
        q03_status=OK
        q03_poll_count=0
        if ! q03_foreground; then
            q03_emit "WINDOW_END $q03_window FOCUS_LOST"
            break
        fi
        q03_layer="$(q03_get_layer)"
        if [ -z "$q03_layer" ]; then
            # Preserve the requested elapsed window even if layer missing.
            q03_start="$(q03_clock)" || { q03_emit CLOCK_UNAVAILABLE; break; }
            q03_end="$(q03_deadline "$q03_start" "$q03_seconds")" || { q03_emit CLOCK_UNAVAILABLE; break; }
            q03_emit "WINDOW $q03_window $q03_start $q03_end UNAVAILABLE"
            sleep "$q03_seconds"
            q03_observed="$(q03_clock)" || { q03_emit CLOCK_UNAVAILABLE; break; }
            q03_emit "WINDOW_ELAPSED $q03_window $q03_observed"
            q03_emit "WINDOW_END $q03_window LAYER_UNAVAILABLE"
            continue
        fi
        if ! q03_poll 0; then
            q03_emit CLOCK_UNAVAILABLE
            break
        fi
        q03_poll_count=1
        q03_start="$q03_after"
        q03_end="$(q03_deadline "$q03_start" "$q03_seconds")" || { q03_emit CLOCK_UNAVAILABLE; break; }
        q03_emit "WINDOW $q03_window $q03_start $q03_end $q03_layer"
        # Obtain queries across the fixed monotonic window and one query
        # beginning after its end. A stalled collector is bounded.
        while [ "$q03_poll_count" -le $((q03_seconds*4+8)) ]; do
            sleep 0.5
            if ! q03_poll "$q03_poll_count"; then
                q03_status=CLOCK_UNAVAILABLE
                break
            fi
            q03_poll_count=$((q03_poll_count+1))
            q03_before_end "$q03_before" "$q03_end" || break
            # Recheck resumed/focused state periodically as well as at both
            # boundaries; this is a controlled no-input measurement scene.
            if [ $((q03_poll_count%10)) = 0 ] && ! q03_foreground; then
                q03_status=FOCUS_LOST
                break
            fi
        done
        q03_emit "WINDOW_ELAPSED $q03_window $q03_after"
        if ! q03_foreground; then
            q03_status=FOCUS_LOST
        elif [ "$(q03_get_layer)" != "$q03_layer" ]; then
            q03_status=LAYER_CHANGED
        fi
        q03_emit_history
        q03_emit "WINDOW_END $q03_window $q03_status"
        rm -f "$q03_tmp"/poll-* "$q03_tmp"/meta-*
        [ "$q03_status" != FOCUS_LOST ] || break
    done
    q03_emit END
)
