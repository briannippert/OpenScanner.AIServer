#!/usr/bin/env python3
"""The Queue page's data (/admin/api/queue) against mock model servers that block: run dotnet build first."""
from concurrent.futures import ThreadPoolExecutor
import http.server
import json
import os
from pathlib import Path
import socket
import subprocess
import tempfile
import threading
import time
import urllib.error
import urllib.request

ROOT = Path(__file__).resolve().parents[1]
work = tempfile.TemporaryDirectory()
fixture = Path(work.name)
(fixture / 'ggml-alpha.bin').write_bytes(b'fixture')
hold_file = fixture / 'hold'
whisper = fixture / 'whisper-server'
# Like whisper-server, one request at a time; each waits while the hold file exists.
whisper.write_text('''#!/usr/bin/env python3
import http.server, os, sys, threading, time
lock = threading.Lock()
class Handler(http.server.BaseHTTPRequestHandler):
    def log_message(self, *a): pass
    def do_GET(self):
        self.send_response(200); self.end_headers(); self.wfile.write(b'{"status":"ok"}')
    def do_POST(self):
        self.rfile.read(int(self.headers['Content-Length']))
        with lock:
            while os.path.exists(os.environ['MOCK_HOLD']): time.sleep(0.02)
        self.send_response(200); self.send_header('Content-Type', 'application/json'); self.end_headers()
        self.wfile.write(b'{"text":"SECRET transcript words"}')
http.server.ThreadingHTTPServer(('127.0.0.1', int(sys.argv[sys.argv.index('--port') + 1])), Handler).serve_forever()
''')
whisper.chmod(0o755)
release = threading.Event()
arrivals = []  # the model requests in the order they reached the model
FIELDS = ['placeName', 'address', 'houseNumber', 'street', 'unit', 'city', 'state', 'postalCode', 'country', 'crossStreet']


class Ollama(http.server.BaseHTTPRequestHandler):
    def log_message(self, *a):
        pass

    def do_POST(self):
        if self.headers.get('Transfer-Encoding') == 'chunked':
            body = b''
            while size := int(self.rfile.readline().strip(), 16):
                body += self.rfile.read(size + 2)[:-2]
            self.rfile.readline()
        else:
            body = self.rfile.read(int(self.headers['Content-Length']))
        arrivals.append('correction' if b'Transcript:' in body else 'other')
        release.wait(30)
        body = json.dumps({'done': True, 'done_reason': 'stop', 'message': {
            'role': 'assistant', 'content': json.dumps(dict.fromkeys(FIELDS))}}).encode()
        try:
            self.send_response(200)
            self.send_header('Content-Type', 'application/json')
            self.end_headers()
            self.wfile.write(body)
        except (BrokenPipeError, ConnectionResetError):
            pass


ollama = http.server.ThreadingHTTPServer(('127.0.0.1', 0), Ollama)
threading.Thread(target=ollama.serve_forever, daemon=True).start()


def free_port():
    with socket.socket() as probe:
        probe.bind(('127.0.0.1', 0))
        return probe.getsockname()[1]


url = f'http://127.0.0.1:{free_port()}'
env = dict(os.environ, ASPNETCORE_ENVIRONMENT='Production', DOTNET_ENVIRONMENT='Production',
           Whisper__WhisperServerBinary=str(whisper), Whisper__ModelsDir=str(fixture), Whisper__DefaultModel='alpha',
           Whisper__InstancesPerModel='1', Whisper__UseGpu='false', Whisper__BasePort=str(free_port()), MOCK_HOLD=str(hold_file),
           Address__OllamaUrl=f'http://127.0.0.1:{ollama.server_port}/', Correction__TimeoutSeconds='1',
           Geocoding__Gazetteer__Enabled='false')


def call(path, body=None, headers=None):
    request = urllib.request.Request(url + path, data=body, headers=headers or {})
    with urllib.request.urlopen(request, timeout=40) as response:
        return response.status, response.read().decode()


def queue():
    return json.loads(call('/admin/api/queue')[1])


def address(_=None):
    return call('/address', json.dumps({'text': 'SECRET words'}).encode(), {'Content-Type': 'application/json'})


def transcribe(correct):
    body = (f'--b\r\nContent-Disposition: form-data; name="correct"\r\n\r\n{correct}\r\n'
            '--b\r\nContent-Disposition: form-data; name="file"; filename="a.wav"\r\n\r\nRIFF\r\n--b--\r\n').encode()
    return call('/transcribe', body, {'Content-Type': 'multipart/form-data; boundary=b'})


def wait_for(predicate, what):
    deadline = time.time() + 30
    while time.time() < deadline:
        try:
            if predicate():
                return
        except (urllib.error.URLError, ConnectionError):
            pass
        time.sleep(0.05)
    raise AssertionError(f'timed out waiting for {what}: {queue()}')


with tempfile.TemporaryFile(mode='w+') as log, ThreadPoolExecutor(8) as threads:
    app = subprocess.Popen(['dotnet', 'bin/Debug/net10.0/OpenScanner.AIServer.dll', '--urls', url],
                           cwd=ROOT, env=env, stdout=log, stderr=log)
    try:
        wait_for(lambda: call('/health')[0] == 200, 'server start')
        assert queue() == {'transcription': [], 'llm': [], 'recent': []}, queue()

        # Three model requests: one runs, the others wait behind it.
        first = [threads.submit(address) for _ in range(3)]
        wait_for(lambda: [i['running'] for i in queue()['llm']] == [True, False, False], 'one running, two waiting')
        assert all(i['job'] == 'address' and i['model'] for i in queue()['llm']), queue()
        print('PASS: the running LLM request and those waiting behind it')

        # A correction's time limit passes while it waits for the model.
        status, text = transcribe('true')
        assert status == 200 and 'correctionError' in text, text
        gave_up = next(r for r in queue()['recent'] if r['job'] == 'correction')
        assert gave_up['outcome'] == 'gave_up' and gave_up['runMs'] == 0 and gave_up['waitMs'] >= 900, gave_up
        assert len(queue()['llm']) == 3, queue()
        print('PASS: a request that gives up before its turn leaves the queue and is reported')

        release.set()
        assert all(f.result()[0] == 200 for f in first)
        q = queue()
        assert q['llm'] == [] and sum(r['job'] == 'address' and r['outcome'] == 'ok' for r in q['recent']) == 3, q
        print('PASS: finished requests leave the queue')

        # One speech model instance works on one clip at a time, oldest first.
        hold_file.touch()
        clips = [threads.submit(transcribe, 'false') for _ in range(3)]
        wait_for(lambda: [i['running'] for i in queue()['transcription']] == [True, False, False], 'one clip running, two waiting')
        waiting = {i['id'] for i in queue()['transcription'][1:]}  # sent together, so any of them may run first
        hold_file.unlink()
        assert all(f.result()[0] == 200 for f in clips)
        q = queue()
        done = [r for r in q['recent'] if r['id'] in waiting]
        assert q['transcription'] == [] and len(done) == 2 and all(r['outcome'] == 'ok' and r['waitMs'] > 0 for r in done), q
        assert 'SECRET' not in json.dumps(q), q
        print('PASS: transcriptions queue per speech model instance, and no transcript text is shown')

        # A correction goes ahead of model requests that were already waiting: a transcript
        # waits for its correction, which is quick.
        release = threading.Event()
        arrivals.clear()
        first = threads.submit(address)
        wait_for(lambda: len(queue()['llm']) == 1, 'one request running')
        behind = [threads.submit(address) for _ in range(2)]
        wait_for(lambda: len(queue()['llm']) == 3, 'two requests waiting')
        corrected = threads.submit(transcribe, 'true')
        wait_for(lambda: any(i['job'] == 'correction' for i in queue()['llm']), 'the correction waiting')
        release.set()
        status, text = corrected.result()
        assert status == 200, text
        assert all(f.result()[0] == 200 for f in [first, *behind])
        assert arrivals == ['other', 'correction', 'other', 'other'], arrivals
        print('PASS: a correction goes ahead of waiting analysis requests')
    except Exception:
        log.seek(0)
        print(log.read()[-4000:])
        raise
    finally:
        release.set()
        hold_file.unlink(missing_ok=True)
        app.terminate()
        app.wait(timeout=10)
        work.cleanup()
