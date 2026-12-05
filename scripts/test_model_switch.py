#!/usr/bin/env python3
"""Switching Whisper models on a GPU that fits one model: run dotnet build first.

The mock whisper-server refuses to start, like a CUDA out-of-memory crash, while an
instance of a different model is still alive. Switching models must therefore evict the
old model, and wait for it to exit, before starting the new one.
"""
import json
import os
from pathlib import Path
import socket
import subprocess
import tempfile
import time
import urllib.error
import urllib.request
import uuid

ROOT = Path(__file__).resolve().parents[1]
work = tempfile.TemporaryDirectory()
fixture = Path(work.name)
locks = fixture / 'gpu'
locks.mkdir()
for model in ('alpha', 'beta'):
    (fixture / f'ggml-{model}.bin').write_bytes(b'fixture')

mock = fixture / 'whisper-server'
mock.write_text('''#!/usr/bin/env python3
import http.server, json, os, signal, sys, time
from pathlib import Path
args = sys.argv
model = Path(args[args.index('--model') + 1]).name.removeprefix('ggml-').removesuffix('.bin')
port = int(args[args.index('--port') + 1])
locks = Path(os.environ['MOCK_GPU_DIR'])
for lock in locks.iterdir():
    other_model, pid = lock.name.rsplit('.', 1)
    try:
        os.kill(int(pid), 0)
    except OSError:
        continue
    if other_model != model:
        print('cudaMalloc failed: out of memory', file=sys.stderr, flush=True)
        sys.exit(134)
mine = locks / f'{model}.{os.getpid()}'
mine.touch()
def stop(*_):
    time.sleep(0.5)  # GPU memory is released a moment after the signal, not instantly
    mine.unlink(missing_ok=True)
    os._exit(0)
signal.signal(signal.SIGTERM, stop)
class Handler(http.server.BaseHTTPRequestHandler):
    def log_message(self, *a): pass
    def do_GET(self):
        self.send_response(200); self.end_headers(); self.wfile.write(b'{"status":"ok"}')
    def do_POST(self):
        self.rfile.read(int(self.headers['Content-Length']))
        self.send_response(200); self.send_header('Content-Type', 'application/json'); self.end_headers()
        self.wfile.write(json.dumps({'text': model}).encode())
http.server.HTTPServer(('127.0.0.1', port), Handler).serve_forever()
''')
mock.chmod(0o755)


def free_port():
    with socket.socket() as probe:
        probe.bind(('127.0.0.1', 0))
        return probe.getsockname()[1]


app_url = f'http://127.0.0.1:{free_port()}'
env = dict(os.environ, ASPNETCORE_ENVIRONMENT='Production', DOTNET_ENVIRONMENT='Production',
           Whisper__WhisperServerBinary=str(mock), Whisper__ModelsDir=str(fixture), Whisper__DefaultModel='alpha',
           Whisper__InstancesPerModel='2', Whisper__MaxResidentModels='1', Whisper__UseGpu='false',
           Whisper__BasePort=str(free_port()), Geocoding__Gazetteer__Enabled='false', Correction__Enabled='false', MOCK_GPU_DIR=str(locks))


def transcribe(model):
    boundary = uuid.uuid4().hex
    body = (f'--{boundary}\r\nContent-Disposition: form-data; name="model"\r\n\r\n{model}\r\n'
            f'--{boundary}\r\nContent-Disposition: form-data; name="file"; filename="a.wav"\r\n'
            f'Content-Type: audio/wav\r\n\r\nRIFF\r\n--{boundary}--\r\n').encode()
    request = urllib.request.Request(app_url + '/transcribe', data=body,
                                     headers={'Content-Type': f'multipart/form-data; boundary={boundary}'})
    try:
        with urllib.request.urlopen(request, timeout=60) as response:
            return response.status, json.load(response)
    except urllib.error.HTTPError as error:
        return error.code, json.load(error)


def alive():
    result = []
    for lock in locks.iterdir():
        model, pid = lock.name.rsplit('.', 1)
        try:
            os.kill(int(pid), 0)
            result.append(model)
        except OSError:
            pass
    return sorted(result)


with tempfile.TemporaryFile(mode='w+') as log:
    app = subprocess.Popen(['dotnet', 'bin/Debug/net10.0/OpenScanner.AIServer.dll', '--urls', app_url],
                           cwd=ROOT, env=env, stdout=log, stderr=log)
    try:
        for _ in range(100):
            try:
                urllib.request.urlopen(app_url + '/models', timeout=2)
                break
            except (urllib.error.URLError, ConnectionError):
                time.sleep(0.1)
        for model in ['alpha', 'beta', 'alpha', 'beta']:
            status, value = transcribe(model)
            if (status, value) != (200, {'text': model}):
                log.seek(0)
                raise AssertionError(f'switch to {model}: {status} {value}\n{log.read()[-3000:]}')
            assert alive() == [model, model], (model, alive())
        print('PASS: switching models evicts the old model before starting the new one')
    finally:
        app.terminate()
        app.wait(timeout=10)
        work.cleanup()
