#!/usr/bin/env python3
"""The settings web UI's API and Parakeet routing, against mock model servers: run dotnet build first.

Runs the server as an install would (OPENSCANNER_AI_HOME set), so settings are written to
<home>/config/appsettings.json, with mock whisper-server and parakeet-server binaries that
record which form fields each inference request carried.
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
models = fixture / 'models'
models.mkdir()
for model in ('alpha', 'parakeet-tdt-test'):
    (models / f'ggml-{model}.bin').write_bytes(b'fixture')
home = fixture / 'home'
(home / 'config').mkdir(parents=True)
config_file = home / 'config' / 'appsettings.json'
config_file.write_text(json.dumps({'Whisper': {'DefaultModel': 'alpha'}}))
fields_dir = fixture / 'fields'
fields_dir.mkdir()

bin_dir = fixture / 'bin'
bin_dir.mkdir()
mock_source = '''#!/usr/bin/env python3
import http.server, json, os, re, sys
from pathlib import Path
args = sys.argv
model = Path(args[args.index('--model') + 1]).name.removeprefix('ggml-').removesuffix('.bin')
port = int(args[args.index('--port') + 1])
engine = Path(args[0]).name
class Handler(http.server.BaseHTTPRequestHandler):
    def log_message(self, *a): pass
    def do_GET(self):
        self.send_response(200); self.end_headers(); self.wfile.write(b'{"status":"ok"}')
    def do_POST(self):
        body = self.rfile.read(int(self.headers['Content-Length']))
        # .NET writes name=prompt unquoted, other clients name="file".
        names = sorted(set(m.decode() for m in re.findall(rb'form-data; name="?([^";\\r]+)', body)))
        (Path(os.environ['MOCK_FIELDS_DIR']) / model).write_text(json.dumps({'engine': engine, 'fields': names}))
        self.send_response(200); self.send_header('Content-Type', 'application/json'); self.end_headers()
        self.wfile.write(json.dumps({'text': model}).encode())
http.server.HTTPServer(('127.0.0.1', port), Handler).serve_forever()
'''
for name in ('whisper-server', 'parakeet-server'):
    (bin_dir / name).write_text(mock_source)
    (bin_dir / name).chmod(0o755)


def free_port():
    with socket.socket() as probe:
        probe.bind(('127.0.0.1', 0))
        return probe.getsockname()[1]


app_url = f'http://127.0.0.1:{free_port()}'
env = dict(os.environ, ASPNETCORE_ENVIRONMENT='Production', DOTNET_ENVIRONMENT='Production',
           OPENSCANNER_AI_HOME=str(home),
           # ParakeetServerBinary is left unset: it defaults to parakeet-server beside whisper-server.
           Whisper__WhisperServerBinary=str(bin_dir / 'whisper-server'), Whisper__ModelsDir=str(models),
           Whisper__UseGpu='false', Whisper__BasePort=str(free_port()),
           # Transcript correction calls Ollama; it has its own test (test_correction.py).
           Correction__Enabled='false', Geocoding__Gazetteer__Enabled='false', MOCK_FIELDS_DIR=str(fields_dir))


def call(method, path, body=None, headers=None, raw=None):
    data = raw if raw is not None else (json.dumps(body).encode() if body is not None else None)
    hdrs = {'Content-Type': 'application/json'} if body is not None else {}
    hdrs.update(headers or {})
    request = urllib.request.Request(app_url + path, data=data, method=method, headers=hdrs)
    try:
        with urllib.request.urlopen(request, timeout=30) as response:
            status, text = response.status, response.read()
    except urllib.error.HTTPError as error:
        status, text = error.code, error.read()
    try:
        return status, json.loads(text) if text else None
    except json.JSONDecodeError:
        return status, text.decode()  # e.g. the UI's HTML


def transcribe(model):
    boundary = uuid.uuid4().hex
    body = (f'--{boundary}\r\nContent-Disposition: form-data; name="model"\r\n\r\n{model}\r\n'
            f'--{boundary}\r\nContent-Disposition: form-data; name="file"; filename="a.wav"\r\n'
            f'Content-Type: audio/wav\r\n\r\nRIFF\r\n--{boundary}--\r\n').encode()
    return call('POST', '/transcribe', raw=body, headers={'Content-Type': f'multipart/form-data; boundary={boundary}'})


def wait_for(predicate, what, timeout=15):
    deadline = time.time() + timeout
    while time.time() < deadline:
        try:
            if predicate():
                return
        except (urllib.error.URLError, ConnectionError):
            pass  # still starting
        time.sleep(0.2)
    raise AssertionError('timed out waiting for ' + what)


def check(condition, message):
    if not condition:
        raise AssertionError(message)


with tempfile.TemporaryFile(mode='w+') as log:
    app = subprocess.Popen(['dotnet', 'bin/Debug/net10.0/OpenScanner.AIServer.dll', '--urls', app_url],
                           cwd=ROOT, env=env, stdout=log, stderr=log)
    try:
        wait_for(lambda: call('GET', '/health')[0] == 200, 'server start', timeout=30)

        # /models reports each model's engine; Parakeet requests carry only the audio.
        status, value = call('GET', '/models')
        engines = {m['id']: m['engine'] for m in value['models']}
        check(engines == {'alpha': 'whisper', 'parakeet-tdt-test': 'parakeet'}, value)
        check(call('GET', '/health')[1]['parakeetBinaryFound'] is True, 'parakeet-server beside whisper-server not found')
        for model, engine in (('parakeet-tdt-test', 'parakeet-server'), ('alpha', 'whisper-server')):
            check(transcribe(model) == (200, {'text': model}), f'transcribe {model}')
            sent = json.loads((fields_dir / model).read_text())
            check(sent['engine'] == engine, f'{model} ran in {sent["engine"]}')
            check(('prompt' in sent['fields']) == (engine == 'whisper-server'), f'{model} fields: {sent["fields"]}')
        print('PASS: Parakeet models run in parakeet-server without a prompt; /models reports engines')

        # Settings: env overrides are locked, installer-owned values are read-only.
        status, value = call('GET', '/admin/api/settings')
        by_key = {s['key']: s for s in value['settings']}
        check(value['file'] == str(config_file), value['file'])
        check(by_key['Whisper:UseGpu']['lockedBy'] and not by_key['Whisper:UseGpu']['editable'], by_key['Whisper:UseGpu'])
        check(not by_key['Whisper:ParakeetServerBinary']['editable'], 'binary path must be read-only')
        check(by_key['Whisper:DefaultModel']['editable'] and by_key['Whisper:DefaultModel']['value'] == 'alpha',
              by_key['Whisper:DefaultModel'])
        print('PASS: settings list effective values, env locks and read-only paths')

        status, value = call('PUT', '/admin/api/settings', {'values': {
            'Whisper:DefaultModel': 'missing', 'Whisper:UseGpu': True, 'Whisper:WhisperServerBinary': '/bin/sh',
            'Whisper:Threads': -1, 'Nope': 1, 'Address:OllamaUrl': 'file:///etc', 'Geocoding:Places': [{'Name': 'x'}],
            'Geocoding:Regions': [{'Name': 'Seacoast', 'Center': 'Exeter', 'State': 'NH', 'Miles': 500}]}})
        check(status == 400 and set(value['errors']) == {
            'Whisper:DefaultModel', 'Whisper:UseGpu', 'Whisper:WhisperServerBinary', 'Whisper:Threads', 'Nope',
            'Address:OllamaUrl', 'Geocoding:Places', 'Geocoding:Regions'}, (status, value))
        check(json.loads(config_file.read_text()) == {'Whisper': {'DefaultModel': 'alpha'}}, 'an invalid PUT wrote the file')
        print('PASS: invalid, unknown, locked and installer-only settings are rejected without writing')

        status, _ = call('PUT', '/admin/api/settings', {'values': {}}, headers={'Origin': 'http://evil.example'})
        check(status == 403, f'cross-origin PUT: {status}')
        status, _ = call('PUT', '/admin/api/settings', raw=b'values=1',
                         headers={'Content-Type': 'application/x-www-form-urlencoded'})
        check(status == 415, f'form PUT: {status}')
        print('PASS: cross-origin and form submissions to the admin API are refused')

        # A valid change is written, backed up, and restarts the pool on the new default.
        status, value = call('PUT', '/admin/api/settings', {'values': {
            'Whisper:DefaultModel': 'parakeet-tdt-test', 'Geocoding:DefaultState': 'ma',
            'Geocoding:Places': [{'Name': 'Depot', 'Address': '1 Main St', 'City': 'Salem', 'State': 'nh'}]}})
        check(status == 200, (status, value))
        written = json.loads(config_file.read_text())
        check(written['Whisper']['DefaultModel'] == 'parakeet-tdt-test', written)
        check(written['Geocoding']['DefaultState'] == 'MA' and written['Geocoding']['Places'][0]['State'] == 'NH', written)
        check(json.loads((home / 'config' / 'appsettings.json.prev').read_text()) == {'Whisper': {'DefaultModel': 'alpha'}},
              'previous settings were not kept')
        wait_for(lambda: call('GET', '/health')[1]['loadedModels'] == ['parakeet-tdt-test'], 'pool restart on new default')
        print('PASS: a valid change is saved with a backup and reloads the default model without a restart')

        status, value = call('PUT', '/admin/api/settings', {'values': {'Geocoding:DefaultState': None}})
        check(status == 200 and 'DefaultState' not in json.loads(config_file.read_text())['Geocoding'], 'null did not remove the override')
        print('PASS: null removes a local override')

        # The history limits of /v2/transmission are settings, and /health reports them.
        check(call('GET', '/health')[1]['maxHistoryCalls'] == 10, 'default history calls')
        status, _ = call('PUT', '/admin/api/settings', {'values': {'Address:MaxHistoryCalls': 2, 'Address:MaxHistoryCharacters': 1500}})
        check(status == 200, status)
        wait_for(lambda: call('GET', '/health')[1]['maxHistoryCalls'] == 2, 'history limit applied')
        check(call('GET', '/health')[1]['maxHistoryCharacters'] == 1500, 'history text limit')
        history = [{'id': f'h{n}', 'text': 'Engine 1 responding.'} for n in range(3)]
        status, value = call('POST', '/v2/transmission', {'transmission': {'text': 'Engine 1 on scene.'}, 'history': history})
        check(status == 400 and 'at most 2 calls' in value['error'], (status, value))
        status, value = call('POST', '/v2/transmission', {'transmission': {'text': 'On scene.'}, 'history': [{'id': 'h', 'text': 'x' * 1501}]})
        check(status == 400 and '1500 characters' in value['error'], (status, value))
        print('PASS: history limits are settings, reported by /health and enforced')

        # The longest allowed list, with entries of the longest allowed length, is saved whole.
        fixes = [{'From': f'heard {n} '.ljust(100, 'x'), 'To': 'y' * 100} for n in range(501)]
        status, value = call('PUT', '/admin/api/settings', {'values': {'Correction:KnownFixes': fixes}})
        check(status == 400 and 'At most 500 fixes' in str(value), (status, value))
        status, value = call('PUT', '/admin/api/settings', {'values': {'Correction:KnownFixes': fixes[:500]}})
        check(status == 200, (status, value))
        check(json.loads(config_file.read_text())['Correction']['KnownFixes'] == fixes[:500], 'fixes not saved as sent')
        call('PUT', '/admin/api/settings', {'values': {'Correction:KnownFixes': None}})
        print('PASS: up to 500 known fixes are accepted')

        check(call('DELETE', '/admin/api/models/parakeet-tdt-test')[0] == 400, 'deleted the default model')
        check(call('POST', '/admin/api/models/download', {'id': '../etc/passwd'})[0] == 400, 'download outside the catalog')
        catalog = {m['id']: m for m in call('GET', '/admin/api/models')[1]['catalog']}
        check(catalog.get('parakeet-tdt-0.6b-v2-q8_0', {}).get('source') == 'convert', 'Parakeet v2 is not offered as a build')
        check(call('POST', '/admin/api/ollama/pull', {'id': 'x; rm -rf /'})[0] == 400, 'invalid Ollama name accepted')
        status, value = call('GET', '/admin/api/logs?level=Information')
        check(any('Settings changed' in e['message'] for e in value['entries']), 'settings change not in the log view')
        status, _ = call('GET', '/admin/')
        check(status == 200, f'/admin/: {status}')
        print('PASS: model management guards, log view and UI page')
    except Exception:
        log.seek(0)
        print(log.read()[-4000:])
        raise
    finally:
        app.terminate()
        app.wait(timeout=10)
        work.cleanup()
