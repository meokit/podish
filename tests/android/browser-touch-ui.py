#!/usr/bin/env python3
"""Send a click/drag/release to the real Browser guest evdev fixture."""
import argparse
from playwright.sync_api import sync_playwright, expect

p = argparse.ArgumentParser()
p.add_argument('--url', required=True)
p.add_argument('--image', default='/touch/image.json')
p.add_argument('--chrome', default='/Applications/Google Chrome.app/Contents/MacOS/Google Chrome')
a = p.parse_args()

def drag(page, canvas):
    c = canvas.bounding_box()
    assert c
    page.mouse.move(c['x'] + c['width'] * .25, c['y'] + c['height'] * .25)
    page.mouse.down()
    page.wait_for_timeout(100)
    page.mouse.move(c['x'] + c['width'] * .75, c['y'] + c['height'] * .75, steps=4)
    page.wait_for_timeout(100)
    page.mouse.up()


with sync_playwright() as pw:
    browser = pw.chromium.launch(headless=True, executable_path=a.chrome)
    context = browser.new_context(viewport={'width': 1440, 'height': 900})
    page = context.new_page()
    page.on('pageerror', lambda e: print('PAGE ERROR', e, flush=True))
    page.goto(a.url.rstrip('/') + '/?devices=android')
    page.get_by_role('button', name='Create your first device').click()
    page.get_by_label('Prepared image path').fill(a.image)
    page.get_by_role('button', name='Save device', exact=True).click()
    page.get_by_role('button', name='Start device', exact=True).click()
    expect(page.locator('.android-status')).to_have_text('First frame received', timeout=120000)
    drag(page, page.locator('canvas'))
    expect(page.locator('.android-status')).to_have_text('Session exited', timeout=30000)
    expect(page.locator('.android-session-detail')).to_contain_text('code 0')
    print('PASS: product GUI delivered guest touchscreen press, drag and release', flush=True)
    page.close()

    legacy = context.new_page()
    legacy.on('pageerror', lambda e: print('LEGACY PAGE ERROR', e, flush=True))
    legacy.goto(a.url.rstrip('/') + '/?android=' + a.image)
    legacy.wait_for_function("""() => {
        const c = document.querySelector('canvas[aria-label="Android desktop"]');
        if (!c) return false;
        const g = c.getContext('2d');
        return g && g.getImageData(100,160,1,1).data[0] === 233;
    }""", timeout=120000)
    drag(legacy, legacy.locator('canvas[aria-label="Android desktop"]'))
    expect(legacy.locator('.xterm-rows')).to_contain_text('process exited: 0', timeout=30000)
    print('PASS: legacy GUI delivered guest touchscreen press, drag and release', flush=True)
    browser.close()
