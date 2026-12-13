"""Chrome CPU sampling for Android Browser benchmarks."""

import json
import time


class WorkerCpuProfiler:
    """The CDP session is scoped to this browser's own emulator Worker."""

    def __init__(self, browser, page, url, script='podish-worker.mjs'):
        self.page = page
        self.cdp = browser.new_browser_cdp_session() if browser else page.context.new_cdp_session(page)
        self.responses, self.seq, self.session_id = {}, 0, None
        self.cdp.on('Target.receivedMessageFromTarget', self.on_message)
        deadline = time.monotonic() + 10
        while True:
            targets = self.cdp.send('Target.getTargets')['targetInfos']
            worker = next(
                (
                    t
                    for t in targets
                    if t['type'] == 'worker' and t['url'].startswith(url.rstrip('/') + '/' + script)
                ),
                None,
            )
            if worker:
                break
            if time.monotonic() >= deadline:
                raise TimeoutError(f'No Worker target for {script}')
            page.wait_for_timeout(20)
        self.session_id = self.cdp.send(
            'Target.attachToTarget', {'targetId': worker['targetId'], 'flatten': False}
        )['sessionId']
        self.send('Profiler.enable')
        self.send('Profiler.setSamplingInterval', {'interval': 1000})
        self.send('Profiler.start')

    def on_message(self, event):
        if event['sessionId'] == self.session_id:
            response = json.loads(event['message'])
            if 'id' in response:
                self.responses[response['id']] = response

    def send(self, method, params=None):
        self.seq += 1
        seq = self.seq
        self.cdp.send(
            'Target.sendMessageToTarget',
            {
                'sessionId': self.session_id,
                'message': json.dumps({'id': seq, 'method': method, 'params': params or {}}),
            },
        )
        deadline = time.monotonic() + 15
        while seq not in self.responses:
            if time.monotonic() >= deadline:
                raise TimeoutError(method)
            self.page.wait_for_timeout(10)
        response = self.responses.pop(seq)
        if 'error' in response:
            raise RuntimeError(response['error'])
        return response.get('result', {})

    def stop(self):
        try:
            return self.send('Profiler.stop')['profile']
        finally:
            if self.session_id:
                self.cdp.send('Target.detachFromTarget', {'sessionId': self.session_id})
            self.cdp.detach()
