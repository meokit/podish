import json
import unittest
from pathlib import Path
from tempfile import TemporaryDirectory

from drag_report import cpu_breakdown, gap_rows, matched_touches
from android_settings import active_commands, frame_stats, has_tutorial, is_home, stall_stats


class FrameStatsTests(unittest.TestCase):
    def test_pipeline_clips_waits_and_counts_independent_surfaces(self):
        trace = dict(owner=dict(ticks=[[10, 1], [30, 0]], touch=[[15, 1, 2, 1]],
                                sleep=[[21, 3]], fences=[[28, 4]]),
                     gpu=dict(fences=[[17, 21, 1, 9, 0, 1], [20, 21, 1, 7, 0, 1],
                                      [26, 24, 1, 0, 0, 1], [29, 5, 0, 0, 3, 2]],
                              draws=[[16, 105, 1, 9], [30, 105, 1, 9]]),
                     waits=[[8, 1, 4], [15, 105, 5]], indexedDraws=[[16, 105, 2]])
        frames = [[10, 11], [30], [50], [100]]
        drags = [dict(start=0, end=50, inputs=[0, 14, 23, 47]), dict(start=90, end=101, inputs=[])]
        row, = gap_rows(frames, drags, trace)
        self.assertEqual((row['glesMs'], row['indexedMs'], row['otherMs']), (7, 2, 8))
        self.assertEqual((row['ticks'], row['touches'], row['prevDoneMs']), (1, 1, 1))
        self.assertEqual((row['windowFinishes'], row['indexedCalls']), (2, 1))
        self.assertEqual((row['lastFenceToSubmitMs'], row['encodeMs']), (4, 1))
        self.assertEqual((row['firstIndexedMs'], row['afterFirstIndexedMs']), (6, 14))
        self.assertEqual(row['longestNoGlesMs'], 10)
        self.assertEqual((row['sendGapMs'], row['dequeueGapMs'], row['tickGapMs']), (9, 15, 20))

    def test_cpu_time_excludes_pauses_and_overlapping_samples(self):
        run = dict(profileNavigationStart=1, profileStartedByMs=10,
                   profile=dict(drags=[dict(start=10, end=20), dict(start=50, end=110)]))
        raw = dict(startTime=1000000, endTime=1120000, samples=[1, 2, 1, 2],
                   timeDeltas=[20000, 30000, -1000, 71000],
                   nodes=[dict(id=1, callFrame=dict(functionName='(idle)', url='')),
                          dict(id=2, callFrame=dict(functionName='f', url='worker.js'))])
        with TemporaryDirectory() as tmp:
            root = Path(tmp)
            symbols = root / 'native.symbols'
            symbols.write_text('')
            (root / 'scroll.cpuprofile').write_text(json.dumps(raw))
            summary = cpu_breakdown(root, run, symbols, [dict(start=50, ms=60)])['owner']
            self.assertEqual(summary['sampledMs'], 70)
            self.assertEqual(summary['over50Percent'], {'JS host/interop': 100})
            run['profileNavigationStart'] = 10
            with self.assertRaises(ValueError):
                cpu_breakdown(root, run, symbols, [])

    def test_native_browser_round_categories_are_distinct(self):
        run = dict(profileNavigationStart=1, profileStartedByMs=5,
                   profile=dict(drags=[dict(start=5, end=105)]))
        raw = dict(startTime=1005000, endTime=1105000, samples=[1, 2, 3],
                   timeDeltas=[10000, 10000, 10000],
                   nodes=[
                       dict(id=1, callFrame=dict(functionName='wasm-function[1]',
                                                 url='dotnet.native.test.wasm.br')),
                       dict(id=2, callFrame=dict(functionName='wasm-function[2]',
                                                 url='dotnet.native.test.wasm.br')),
                       dict(id=3, callFrame=dict(functionName='wasm-function[3]',
                                                 url='dotnet.native.test.wasm.br')),
                   ])
        with TemporaryDirectory() as tmp:
            root = Path(tmp)
            symbols = root / 'native.symbols'
            symbols.write_text(
                '1:AArch64_RunBrowserRound\n'
                '2:AArch64_BeginBrowserRound\n'
                '3:AArch64_AdvanceBrowserRound\n'
            )
            (root / 'scroll.cpuprofile').write_text(json.dumps(raw))
            report = cpu_breakdown(root, run, symbols, [])['owner']
            self.assertEqual(report['sampledMs'], 30)
            self.assertEqual(report['activePercent'], {
                'AArch64_RunBrowserRound': 33.33,
                'AArch64_BeginBrowserRound': 33.33,
                'AArch64_AdvanceBrowserRound': 33.33,
            })

    def test_dequeue_gap_has_distinct_inclusive_and_leaf_samples(self):
        run = dict(profileNavigationStart=1, profileStartedByMs=5,
                   profile=dict(drags=[dict(start=5, end=90)]))
        raw = dict(startTime=1000000, endTime=1100000, samples=[2, 1],
                   timeDeltas=[65000, 35000],
                   nodes=[dict(id=1, children=[2], callFrame=dict(
                       functionName='wasm-function[7]', url='app.r2r.hash.wasm.br')),
                       dict(id=2, callFrame=dict(functionName='check', url='worker.js'))])
        with TemporaryDirectory() as tmp:
            root = Path(tmp)
            symbols = root / 'test.symbols'
            symbols.write_text('7:ManagedCaller')
            (root / 'scroll.cpuprofile').write_text(json.dumps(raw))
            rows = [dict(start=5, ms=85, dequeueGapStart=10, dequeueGapMs=70)]
            report = cpu_breakdown(root, run, symbols, rows, symbols)
            gap, = report['owner']['dequeueGapsOver50']
            self.assertEqual(gap['topLeafMs']['ManagedCaller'], 15)
            self.assertEqual(gap['inclusiveMs']['ManagedCaller'], 70)
            self.assertEqual(gap['topLeafMs']['check worker.js'], 55)

    def test_touch_coalescing_does_not_shift_later_packets(self):
        drag = dict(start=0, end=20, touches=[[0, 1, 1, 1], [9, 1, 2, 1], [19, 1, 3, 0]])
        stats = matched_touches([drag], [[1, 1, 1, 1], [21, 1, 3, 0]])
        self.assertEqual((stats['sent'], stats['delivered'], stats['matched']), (3, 2, 2))
        self.assertEqual(stats['dequeueMs']['maximum'], 2)

    def test_stalls_clip_boundary_commands_and_exclude_pauses(self):
        drags = [dict(start=0, end=150, inputs=[0, 25, 65, 140]), dict(start=500, end=600, inputs=[500])]
        rows = [[10, 12], [110, 111], [120], [500, 501]]
        waits = [[5, 9, 10], [15, 4, 20], [105, 3, 12], [200, 1, 10]]
        gap, = stall_stats(rows, drags, waits, [])
        self.assertEqual(gap['ms'], 100)
        self.assertEqual(gap['queueDoneMs'], 2)
        self.assertEqual(gap['inputGapMs'], 45)
        self.assertEqual(gap['waits'], dict(count=3, ms=30, maxMs=20, maxOp=4, quietMs=70))
        self.assertEqual(gap['calls']['quietMs'], 100)
        self.assertIsNone(gap['calls']['maxOp'])

    def test_worker_samples_use_the_same_touch_windows(self):
        drags = [dict(start=10, end=50), dict(start=80, end=100)]
        rows = [[0, 1, 2], [10, 2, 3], [49, 1, 4], [50, 1, 5], [90, 2, 7]]
        self.assertEqual(active_commands(rows, drags), {1: dict(count=1, ms=4), 2: dict(count=2, ms=10)})

    def test_active_time_and_exclusive_release(self):
        # Ignore warmup, the pause and releases. No interval spans two gestures.
        rows = [[-10], [0, 1], [25, 27], [100], [750], [1000, 1003], [1060, 1064], [1300]]
        stats = frame_stats(rows, [dict(start=0, end=100), dict(start=1000, end=1300)])
        self.assertEqual(stats['frames'], 4)
        self.assertEqual(stats['fps'], 10)
        self.assertEqual(stats['intervals'], 2)
        self.assertEqual(stats['intervalsMs']['p95'], 60)
        self.assertEqual(stats['gapsOver50Ms'], 1)
        self.assertEqual(stats['queueDoneMs']['median'], 2.5)

    def test_stall_included_without_making_up_intervals(self):
        stats = frame_stats([[110]], [dict(start=0, end=100), dict(start=100, end=200)])
        self.assertEqual(stats['fps'], 5)
        self.assertEqual(stats['drags'][0]['fps'], 0)
        self.assertIsNone(stats['intervalsMs'])
        self.assertIsNone(stats['queueDoneMs'])


class ScreenTests(unittest.TestCase):
    def test_navigation_bar_is_not_desktop(self):
        from PIL import Image, ImageDraw

        image = Image.new('RGB', (960, 540), 'black')
        draw = ImageDraw.Draw(image)
        draw.ellipse((721, 481, 734, 494), fill='white')
        self.assertFalse(is_home(image))

    def test_tutorial_before_illustrations_load(self):
        from PIL import Image, ImageDraw

        image = Image.new('RGB', (960, 540), (243, 240, 244))
        draw = ImageDraw.Draw(image)
        draw.rectangle((624, 430, 690, 457), fill=(222, 224, 255))
        self.assertFalse(has_tutorial(image))
        draw.rectangle((380, 236, 560, 246), fill='black')
        self.assertTrue(has_tutorial(image))
