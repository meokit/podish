import unittest

from android_settings import active_commands, frame_stats, has_tutorial, is_home


class FrameStatsTests(unittest.TestCase):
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
