# Never interpret operator-provided text as a shell command. Each numbered
# approved command is atomically published once under its own immutable name.
# Discover only the existing directory entries; don't pre-cache future paths.
for q03_cmd in /podish-desktop/q03-scene-command.[0-6][0-9].txt; do
    [ -f "$q03_cmd" ] || continue
    q03_slot="${q03_cmd##*/q03-scene-command.}"
    q03_slot="${q03_slot%.txt}"
    q03_slot="${q03_slot#0}"
    [ -n "$q03_slot" ] || q03_slot=0
    case "$q03_slot" in [0-9]|[1-5][0-9]|6[0-3]) ;; *) continue ;; esac
    [ "$q03_slot" -gt "$q03_last" ] || continue
    if read -r q03_id q03_action q03_a q03_b q03_c q03_d q03_e q03_extra < "$q03_cmd" &&
       [ "$q03_id" = "$q03_slot" ]; then
        q03_last="$q03_id"
        q03_activity_snapshot
        emit "Q03_ACTION_BEGIN $q03_id $q03_action"
        q03_rc=1
        q03_unsigned() { case "$1" in ''|*[!0-9]*) return 1 ;; esac; }
        q03_xy() {
            q03_unsigned "$1" && q03_unsigned "$2" && [ "$1" -lt 540 ] && [ "$2" -lt 320 ]
        }
        if [ -z "$q03_extra" ]; then
            case "$q03_action" in
                tap)
                    if [ "$q03_state" = app ] && q03_xy "$q03_a" "$q03_b" && [ -z "$q03_c$q03_d$q03_e" ]; then
                        timeout 12 input tap "$q03_a" "$q03_b"; q03_rc=$?
                    fi ;;
                swipe)
                    if [ "$q03_state" = app ] && q03_xy "$q03_a" "$q03_b" && q03_xy "$q03_c" "$q03_d" &&
                       q03_unsigned "$q03_e" && [ "$q03_e" -ge 100 ] && [ "$q03_e" -le 2000 ]; then
                        timeout 12 input swipe "$q03_a" "$q03_b" "$q03_c" "$q03_d" "$q03_e"; q03_rc=$?
                    fi ;;
                text)
                    if [ "$q03_state" = app ] && q03_unsigned "$q03_a" && [ "${#q03_a}" -le 19 ] && [ -z "$q03_b$q03_c$q03_d$q03_e" ]; then
                        timeout 12 input text "$q03_a"; q03_rc=$?
                    fi ;;
                key)
                    if [ "$q03_state" = app ] && [ -z "$q03_b$q03_c$q03_d$q03_e" ]; then
                        case "$q03_a" in
                            KEYCODE_ENTER|KEYCODE_SPACE) timeout 12 input keyevent "$q03_a"; q03_rc=$? ;;
                        esac
                    fi ;;
                home)
                    if [ "$q03_state" = app ] && [ -z "$q03_a$q03_b$q03_c$q03_d$q03_e" ]; then
                        timeout 12 input keyevent KEYCODE_HOME; q03_rc=$?
                    fi ;;
                reentry)
                    if [ "$q03_state" = home ] && [ -z "$q03_a$q03_b$q03_c$q03_d$q03_e" ]; then
                        timeout 180 am start -W --user 0 -n "$PACKAGE/$ACTIVITY"; q03_rc=$?
                    fi ;;
                sample)
                    if [ "$q03_state" = app ] && [ "$q03_sampled" = false ] && [ -z "$q03_a$q03_b$q03_c$q03_d$q03_e" ]; then
                        q03_sampled=true
                        @SAMPLE@; q03_rc=$?
                    fi ;;
                finish)
                    if [ -z "$q03_a$q03_b$q03_c$q03_d$q03_e" ]; then
                        emit "Q03_ACTION_END $q03_id 0"
                        break 2
                    fi ;;
            esac
        fi
        emit "Q03_ACTION_END $q03_id $q03_rc"
        sleep 3
        # At most one real action per live focus heartbeat.
        break
    fi
done
