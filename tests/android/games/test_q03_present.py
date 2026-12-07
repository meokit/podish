"""Synthetic protocol fixtures: these are parser tests, not measured game FPS."""
from pathlib import Path
import tempfile
import subprocess
import unittest

from surface_latency import parse_q03, save_q03, q03_guest_script, PENDING

PACKAGE = "com.unciv.app"
ACTIVITY = "com.unciv.app.AndroidLauncher"
LAYER = f"SurfaceView[{PACKAGE}/{ACTIVITY}](BLAST)#95"
SECOND = 1_000_000_000


def marker(value):
    return f"GAME_ADMISSION Q03_PRESENT_{value}"


def poll(i, before, after, actuals, *, period=16_666_666, rc=0, window=1):
    lines = [marker(f"POLL {window} {i} {before} {after} {rc} {len(actuals)}"),
             marker(f"PERIOD {window} {i} {period}")]
    # Deliberately independent desired and ready values; only actual counts.
    for ordinal, actual in enumerate(actuals):
        lines.append(marker(f"ROW {window} {i} {ordinal} {before} {actual} {after}"))
    lines.append(marker(f"END_POLL {window} {i}"))
    return lines


def fixture(*, layer=LAYER, second_actuals=None, final_actuals=None, final_before=None,
            end_marker=True, window_status="OK"):
    start = 20 * SECOND
    end = start + SECOND
    first = start - 4_000_000
    after = start + 1
    previous = start - 2_000_000
    midpoint = start + 400_000_000
    latest = end - 100_000_000
    second_actuals = [first, previous, after, midpoint] if second_actuals is None else second_actuals
    final_actuals = [previous, after, midpoint, latest] if final_actuals is None else final_actuals
    final_before = end if final_before is None else final_before
    lines = [marker("BEGIN 15 1 1"), marker(f"WARMUP {SECOND} {16*SECOND}"),
             marker(f"WINDOW 1 {start} {end} {layer}")]
    lines += poll(0, start-10_000_000, start, [0, first, previous, PENDING])
    lines += poll(1, start+500_000_000, start+510_000_000, second_actuals)
    lines += poll(2, final_before, max(final_before+10_000_000, latest+1), final_actuals)
    lines += [marker(f"WINDOW_END 1 {window_status}")]
    if end_marker:
        lines += [marker("END")]
    return "\n".join(lines)


class Q03PresentTests(unittest.TestCase):
    def parse(self, raw):
        return parse_q03(raw, PACKAGE, ACTIVITY, 60)

    def assert_unavailable(self, raw):
        report = self.parse(raw)
        self.assertEqual(report["status"], "UNAVAILABLE")
        self.assertFalse(report["standard_q03"])
        for window in report["windows"]:
            self.assertIsNone(window.get("metrics"))
        return report

    def test_other_scene_markers_are_not_present_records(self):
        raw = "\n".join(["GAME_ADMISSION Q03_STATE app 1",
                         "GAME_ADMISSION Q03_REENTRY_SAMPLE_BEGIN",
                         fixture(),
                         "GAME_ADMISSION Q03_REENTRY_SAMPLE_END",
                         "GAME_ADMISSION Q03_STATE app 2"])
        self.assertEqual(self.parse(raw)["status"], "MEASURED_PARTIAL_PROTOCOL")

    def test_genuine_actual_only_with_rolling_overlap(self):
        report = self.parse(fixture())
        self.assertEqual(report["status"], "MEASURED_PARTIAL_PROTOCOL")
        self.assertFalse(report["standard_q03"])
        window = report["windows"][0]
        self.assertEqual(window["layer"], LAYER)
        self.assertEqual(window["metrics"]["count"], 3)
        self.assertEqual(window["metrics"]["fps"], 3)
        self.assertEqual(window["metrics"]["duration_s"], 1)
        self.assertEqual(window["source"], "surfaceflinger_layer_presented")

    def test_never_count_refresh_desired_or_ready_when_actual_missing(self):
        raw = fixture(second_actuals=[0, PENDING], final_actuals=[0, PENDING])
        self.assert_unavailable(raw)

    def test_target_must_match_exact_game_surface(self):
        for layer in ["Display 0", "Wallpaper", LAYER.replace(PACKAGE, PACKAGE + ".fake"),
                      LAYER.replace("(BLAST)", ""), "Background for " + LAYER]:
            with self.subTest(layer=layer):
                self.assert_unavailable(fixture(layer=layer))

    def test_shortened_activity_name_supported(self):
        raw = fixture(layer=f"SurfaceView[{PACKAGE}/.AndroidLauncher](BLAST)#95")
        self.assertEqual(self.parse(raw)["status"], "MEASURED_PARTIAL_PROTOCOL")

    def test_duplicate_or_reversed_internal_history_is_rejected(self):
        start = 20*SECOND
        for second_actuals in ([start - 2_000_000, start + 1, start + 1],
                               [start - 2_000_000, start + 2, start + 1]):
            with self.subTest(actuals=second_actuals):
                self.assert_unavailable(fixture(second_actuals=second_actuals))

    def test_missing_overlap_or_future_present_time_is_unavailable(self):
        start = 20*SECOND
        self.assert_unavailable(fixture(second_actuals=[start + 1, start + 2]))
        self.assert_unavailable(fixture(final_actuals=[start+1, start+400_000_000, 30*SECOND]))

    def test_coverage_requires_post_deadline_query_and_complete_polls(self):
        self.assert_unavailable(fixture(final_before=20*SECOND + 900_000_000))
        raw = fixture().replace(marker("END_POLL 1 1"), "")
        self.assert_unavailable(raw)
        raw = fixture().replace(marker("ROW 1 1 2 "), marker("ROW 1 1 9 "))
        self.assert_unavailable(raw)

    def test_requires_foreground_and_completed_run(self):
        self.assert_unavailable(fixture(window_status="FOCUS_LOST"))
        self.assert_unavailable(fixture(end_marker=False))
        self.assert_unavailable(fixture().replace(marker(f"WARMUP {SECOND} {16*SECOND}"),
                                                   marker(f"WARMUP {SECOND} {10*SECOND}")))

    def test_failed_poll_and_refresh_period_change_invalid(self):
        raw = fixture().replace(marker(f"POLL 1 1 {20*SECOND+500_000_000} {20*SECOND+510_000_000} 0 4"),
                                marker(f"POLL 1 1 {20*SECOND+500_000_000} {20*SECOND+510_000_000} 1 4"))
        self.assert_unavailable(raw)
        self.assert_unavailable(fixture().replace(marker("PERIOD 1 1 16666666"),
                                                   marker("PERIOD 1 1 33333333")))


    def test_missing_layer_retains_actual_elapsed_and_three_attempts(self):
        lines = [marker("BEGIN 15 60 3"), marker(f"WARMUP {SECOND} {16*SECOND}")]
        for i in range(1,4):
            start = (20 + 65*(i-1))*SECOND
            end = start + 60*SECOND
            lines += [marker(f"WINDOW {i} {start} {end} UNAVAILABLE"),
                      marker(f"WINDOW_ELAPSED {i} {end+500_000_000}"),
                      marker(f"WINDOW_END {i} LAYER_UNAVAILABLE")]
        lines += [marker("END")]
        report = self.assert_unavailable("\n".join(lines))
        self.assertEqual(report["requested_repeats"], 3)
        self.assertEqual(len(report["windows"]), 3)
        self.assertEqual([w["actual_elapsed_s"] for w in report["windows"]], [60.5]*3)

    def test_standard_schedule_must_be_completed_and_all_windows_valid(self):
        lines = [marker("BEGIN 15 60 3"), marker(f"WARMUP {SECOND} {16*SECOND}")]
        for i in range(1,4):
            start = (20 + 65*(i-1))*SECOND
            end = start + 60*SECOND
            old = start-SECOND
            middle = start+10*SECOND
            recent = end-SECOND
            lines += [marker(f"WINDOW {i} {start} {end} {LAYER}")]
            lines += poll(0,start-SECOND,start,[old],window=i)
            lines += poll(1,start+30*SECOND,start+31*SECOND,[old,middle],window=i)
            lines += poll(2,end,end+SECOND,[old,middle,recent],window=i)
            lines += [marker(f"WINDOW_ELAPSED {i} {end+SECOND}"),
                      marker(f"WINDOW_END {i} OK")]
        lines += [marker("END")]
        raw = "\n".join(lines)
        report = self.parse(raw)
        self.assertTrue(report["standard_q03"])
        self.assertEqual(report["status"], "MEASURED_STANDARD_PROTOCOL")
        self.assertEqual([w["metrics"]["fps"] for w in report["windows"]], [2/60]*3)
        # Individual failed window does not conjure a standard or zero-FPS result.
        report = self.parse(raw.replace(marker("WINDOW_END 2 OK"),marker("WINDOW_END 2 LAYER_CHANGED")))
        self.assertFalse(report["standard_q03"])
        self.assertEqual(report["status"], "MEASURED_PARTIAL_PROTOCOL")
        self.assertEqual([w["status"] for w in report["windows"]], ["MEASURED","UNAVAILABLE","MEASURED"])

    def test_output_does_not_claim_compatibility_or_leak_host_paths(self):
        with tempfile.TemporaryDirectory() as td:
            out = Path(td); raw = out / "guest.log"; raw.write_text(fixture())
            result = save_q03(raw, out, PACKAGE, ACTIVITY, 60)
            self.assertEqual(result["status"], "MEASURED_PARTIAL_PROTOCOL")
            self.assertEqual((out/"q03-present-frames.csv").read_text().splitlines(),
                             ["window,layer,timestamp_ns", f"1,{LAYER},20000000001",
                              f"1,{LAYER},20400000000", f"1,{LAYER},20900000000"])
            summary = (out/"q03-present-summary.json").read_text()
            self.assertNotIn(str(out), summary)
            self.assertNotIn("compatibility_pass", summary)

    def test_missing_run_log_is_unavailable(self):
        with tempfile.TemporaryDirectory() as td:
            out = Path(td)
            report = save_q03(out/"missing.log", out, PACKAGE, ACTIVITY, 60)
            self.assertEqual(report["status"], "UNAVAILABLE")
            self.assertFalse(report["standard_q03"])
            self.assertEqual(report["windows"], [])
            self.assertTrue((out/"q03-present-summary.json").is_file())

    def test_guest_history_emits_each_raw_record_through_single_marker(self):
        # Browser Kmsg records one write buffer, so use the guest emit
        # function for every record rather than a multi-row AWK stdio buffer.
        # This host shell fixture tests formatting only, never real FPS.
        with tempfile.TemporaryDirectory() as td:
            out = Path(td)
            (out/"meta-0").write_text("100 200 0\n")
            (out/"poll-0").write_text(f"16666666\n0 0 0\n900000000000000 {PENDING} 999999999999999\n")
            script = Path(__file__).resolve().parent/"q03-measure.sh"
            result = subprocess.check_output(["sh", "-c",
                'emit() { printf "<EMIT>%s\\n" "$*"; }; . "$1"; '
                'q03_tmp="$2"; q03_window=1; q03_poll_count=1; q03_emit_history',
                "fixture", str(script), str(out)], text=True).splitlines()
            self.assertEqual(result, ["<EMIT>Q03_PRESENT_POLL 1 0 100 200 0 2",
                "<EMIT>Q03_PRESENT_PERIOD 1 0 16666666",
                "<EMIT>Q03_PRESENT_ROW 1 0 0 0 0 0",
                f"<EMIT>Q03_PRESENT_ROW 1 0 1 900000000000000 {PENDING} 999999999999999",
                "<EMIT>Q03_PRESENT_END_POLL 1 0"])

    def test_guest_script_uses_exact_layer_and_direct_clock(self):
        # Real clock build is checked separately, not a fake measurement.
        with tempfile.TemporaryDirectory() as td:
            script = q03_guest_script(Path(td))
        self.assertIn("q03_sample()", script)
        self.assertIn('dumpsys SurfaceFlinger --latency "$q03_layer"', script)
        self.assertNotIn("/proc/uptime", script)
        self.assertNotIn("date +%s", script)
        self.assertIn("CLOCK_MONOTONIC", script)


if __name__ == "__main__":
    unittest.main()
