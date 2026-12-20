#!/usr/bin/env python3
"""Self-update from the web UI, against a mock GitHub: run dotnet build first.

Stands in for systemd: like the unit install.sh writes, it runs scripts/update_on_start.sh and
then the installed server, again every time the server exits. "Releases" are tarballs whose server
is a script that starts this checkout's build, or that exits at once for a broken release.
"""
import hashlib
import http.server
import io
import json
import os
from pathlib import Path
import platform
import shutil
import socket
import subprocess
import tarfile
import tempfile
import threading
import time
import urllib.error
import urllib.request

ROOT = Path(__file__).resolve().parents[1]
ASSET = f"openscanner-ai-linux-{'arm64' if platform.machine() in ('aarch64', 'arm64') else 'x64'}.tar.gz"
GOOD = f'#!/bin/sh\nexec dotnet {ROOT}/bin/Debug/net10.0/OpenScanner.AIServer.dll "$@"\n'
BROKEN = '#!/bin/sh\nexit 1\n'
work = tempfile.TemporaryDirectory()
fixture = Path(work.name)
home = fixture / 'home'


def check(condition, message):
    if not condition:
        raise AssertionError(message)


def files(version, server, whisper='v1'):
    return {'VERSION': version + '\n', 'server/OpenScanner.AIServer': server, 'whisper/VERSION': whisper + '\n'}


def write_app(path, *args):
    for name, text in files(*args).items():
        (path / name).parent.mkdir(parents=True, exist_ok=True)
        (path / name).write_text(text)
    (path / 'server/OpenScanner.AIServer').chmod(0o755)


# ---- mock GitHub ----

release = {}


def publish(version, server=GOOD, whisper='v1', checksum=None):
    buffer = io.BytesIO()
    with tarfile.open(fileobj=buffer, mode='w:gz') as tar:
        for name, text in files(version, server, whisper).items():
            info = tarfile.TarInfo('openscanner-ai/' + name)
            info.size, info.mode = len(text), 0o755
            tar.addfile(info, io.BytesIO(text.encode()))
    data = buffer.getvalue()
    release.update({'/' + ASSET: data, '/SHA256SUMS': f'{checksum or hashlib.sha256(data).hexdigest()}  {ASSET}\n'.encode(),
                    '/latest': json.dumps({'tag_name': 'v' + version, 'html_url': 'https://example.com/notes', 'assets': [
                        {'name': n, 'browser_download_url': f'{github}/{n}'} for n in (ASSET, 'SHA256SUMS')]}).encode()})


class GitHub(http.server.BaseHTTPRequestHandler):
    def log_message(self, *args): pass

    def do_GET(self):
        body = release.get(self.path)
        self.send_response(200 if body else 404)
        self.send_header('Content-Length', str(len(body or b'')))
        self.end_headers()
        self.wfile.write(body or b'')


server = http.server.ThreadingHTTPServer(('127.0.0.1', 0), GitHub)
github = f'http://127.0.0.1:{server.server_port}'
threading.Thread(target=server.serve_forever, daemon=True).start()

# ---- the swap script on its own: every state, including interrupted swaps ----


def on_start(state, **dirs):
    """Runs update_on_start.sh on a home holding the given releases; returns what is where after."""
    root = fixture / 'swap'
    shutil.rmtree(root, ignore_errors=True)
    places = {'app': root / 'app', 'prev': root / 'app.prev', 'new': root / 'update/staging/openscanner-ai',
              'failed': root / 'app.failed'}
    (root / 'update').mkdir(parents=True)
    for place, version in dirs.items():
        write_app(places[place], version, GOOD)
    if state:
        (root / 'update/state').write_text(state + '\n')
    result = subprocess.run(['bash', str(ROOT / 'scripts/update_on_start.sh'), str(root)], capture_output=True, text=True)
    check(result.returncode == 0, result)
    after = {p: (path / 'VERSION').read_text().strip() for p, path in places.items() if path.exists()}
    state_file = root / 'update/state'
    return after, state_file.read_text().strip() if state_file.exists() else None


for description, got, want in [
    ('nothing to do', on_start(None, app='1', prev='0'), ({'app': '1', 'prev': '0'}, None)),
    ('swap', on_start('ready', app='1', prev='0', new='2'), ({'app': '2', 'prev': '1'}, 'trying-1')),
    ('cut off between the moves', on_start('ready', prev='1', new='2'), ({'app': '2', 'prev': '1'}, 'trying-1')),
    ('cut off after the moves', on_start('ready', app='2', prev='1'), ({'app': '2', 'prev': '1'}, 'trying-1')),
    ('second try', on_start('trying-1', app='2', prev='1'), ({'app': '2', 'prev': '1'}, 'trying-2')),
    ('roll back', on_start('trying-2', app='2', prev='1'), ({'app': '1', 'failed': '2'}, None)),
    ('rollback cut off between the moves', on_start('trying-2', prev='1', failed='2'), ({'app': '1', 'failed': '2'}, None)),
    ('rollback cut off after the moves', on_start('trying-2', app='1', failed='2'), ({'app': '1', 'failed': '2'}, None)),
    ('missing app', on_start(None, prev='1'), ({'app': '1'}, None)),
]:
    check(got == want, f'{description}: {got}, expected {want}')
print('PASS: update_on_start.sh swaps, retries, rolls back and recovers from interrupted swaps')

# ---- the server ----

with socket.socket() as probe:
    probe.bind(('127.0.0.1', 0))
    app_url = f'http://127.0.0.1:{probe.getsockname()[1]}'
write_app(home / 'app', '0.0.1', GOOD)
(home / 'whisper').mkdir()
(home / 'whisper/VERSION').write_text('v1\n')  # a whisper-server built on this machine
env = dict(os.environ, ASPNETCORE_ENVIRONMENT='Production', DOTNET_ENVIRONMENT='Production',
           OPENSCANNER_AI_HOME=str(home), OPENSCANNER_AI_SELF_UPDATE='1', Update__LatestReleaseUrl=github + '/latest',
           Whisper__WhisperServerBinary=str(home / 'whisper/bin/whisper-server'), Whisper__ModelsDir=str(fixture),
           Correction__Enabled='false', Geocoding__Gazetteer__Enabled='false')
stopping = False
process = None
log = open(fixture / 'server.log', 'w+')


def supervise():
    global process
    while not stopping:
        subprocess.run(['bash', str(ROOT / 'scripts/update_on_start.sh'), str(home)], stdout=log, stderr=log)
        process = subprocess.Popen([str(home / 'app/server/OpenScanner.AIServer'), '--urls', app_url],
                                   cwd=ROOT, env=env, stdout=log, stderr=log)
        process.wait()


def call(method, path, headers=None):
    request = urllib.request.Request(app_url + '/admin/api' + path, method=method, headers=headers or {})
    try:
        with urllib.request.urlopen(request, timeout=30) as response:
            return response.status, json.loads(response.read())
    except urllib.error.HTTPError as error:
        return error.code, json.loads(error.read())


def wait_for(predicate, what, timeout=60):
    deadline = time.time() + timeout
    while time.time() < deadline:
        try:
            status = call('GET', '/update')[1]
            if predicate(status):
                return status
        except (urllib.error.URLError, ConnectionError):
            pass  # restarting
        time.sleep(0.2)
    raise AssertionError('timed out waiting for ' + what)


def installed(name='app'):
    return (home / name / 'VERSION').read_text().strip()


publish('0.0.2')
supervisor = threading.Thread(target=supervise, daemon=True)
supervisor.start()
try:
    first = wait_for(lambda s: True, 'server start')
    check(first['unsupported'] is None and first['currentVersion'], first)
    status = call('POST', '/update/check')[1]
    check(status['latestTag'] == 'v0.0.2' and not status['updateAvailable'] and status['state'] == 'idle', status)
    publish('99.0.0', checksum='0' * 64)
    status = call('POST', '/update/check')[1]
    check(status['updateAvailable'] and status['state'] == 'available' and status['lastCheckedUtc'], status)
    check(call('POST', '/update/start', {'Origin': 'http://evil.example'})[0] == 403, 'cross-origin update')
    print('PASS: only a newer release is offered, and only to the UI\'s own origin')

    check(call('POST', '/update/start')[0] == 202, 'start')
    status = wait_for(lambda s: s['state'] == 'failed', 'checksum failure')
    check('Checksum mismatch' in status['error'], status)
    publish('99.0.0', whisper='v2')
    check(call('POST', '/update/start')[0] == 202, 'retry')
    status = wait_for(lambda s: s['state'] == 'failed', 'whisper version failure')
    check('Re-run the installer' in status['error'], status)
    check(installed() == '0.0.1' and status['instance'] == first['instance'] and not (home / 'update/staging').exists(),
          'a refused release changed the install')
    print('PASS: a bad checksum or an outdated local whisper-server build leaves the install alone')

    publish('99.0.0')
    check(call('POST', '/update/start')[0] == 202, 'start')
    check(call('POST', '/update/start')[0] == 409, 'two updates at once')
    second = wait_for(lambda s: s['instance'] != first['instance'], 'restart into the new release')
    check(installed() == '99.0.0' and installed('app.prev') == '0.0.1', 'the new release was not swapped in')
    check(second['error'] is None and (home / 'update/state').read_text().strip() == 'trying-1', second)
    deadline = time.time() + 30
    while (home / 'update/state').exists():
        check(time.time() < deadline, 'the new release was never confirmed')
        time.sleep(0.5)
    print('PASS: an update restarts into the new release, which confirms itself')

    publish('99.0.1', server=BROKEN)
    check(call('POST', '/update/start')[0] == 202, 'start')
    third = wait_for(lambda s: s['instance'] != second['instance'] and s['state'] == 'failed', 'rollback')
    check('99.0.1' in third['error'] and 'previous release was restored' in third['error'], third)
    check(installed() == '99.0.0' and installed('app.failed') == '99.0.1', 'not rolled back')
    print('PASS: a release that does not start is rolled back and reported')
except Exception:
    log.seek(0)
    print(log.read()[-4000:])
    raise
finally:
    stopping = True
    process.terminate()
    supervisor.join(timeout=40)
    log.close()
    work.cleanup()
