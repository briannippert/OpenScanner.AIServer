#!/usr/bin/env python3
"""Transcript correction (Correction:*) against a mock whisper-server and mock Ollama: run dotnet build first.

The mock whisper-server returns the transcript in MOCK_TRANSCRIPT_FILE. The mock Ollama
returns whatever corrections the test puts in `reply`, and records each request it gets.
"""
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
import uuid

ROOT = Path(__file__).resolve().parents[1]
work = tempfile.TemporaryDirectory()
fixture = Path(work.name)
models = fixture / 'models'
models.mkdir()
(models / 'ggml-alpha.bin').write_bytes(b'fixture')
transcript_file = fixture / 'transcript.txt'
bin_dir = fixture / 'bin'
bin_dir.mkdir()
(bin_dir / 'whisper-server').write_text('''#!/usr/bin/env python3
import http.server, json, os, sys
port = int(sys.argv[sys.argv.index('--port') + 1])
class Handler(http.server.BaseHTTPRequestHandler):
    def log_message(self, *a): pass
    def do_GET(self):
        self.send_response(200); self.end_headers(); self.wfile.write(b'{"status":"ok"}')
    def do_POST(self):
        self.rfile.read(int(self.headers['Content-Length']))
        text = open(os.environ['MOCK_TRANSCRIPT_FILE']).read()
        self.send_response(200); self.send_header('Content-Type', 'application/json'); self.end_headers()
        self.wfile.write(json.dumps({'text': text}).encode())
http.server.HTTPServer(('127.0.0.1', port), Handler).serve_forever()
''')
(bin_dir / 'whisper-server').chmod(0o755)

reply = {'status': 200, 'corrections': []}
requests = []


class Ollama(http.server.BaseHTTPRequestHandler):
    def log_message(self, *a):
        pass

    def do_POST(self):
        if self.headers.get('Transfer-Encoding') == 'chunked':  # how .NET sends JSON bodies
            raw = b''
            while size := int(self.rfile.readline().strip(), 16):
                raw += self.rfile.read(size)
                self.rfile.read(2)
            self.rfile.readline()
        else:
            raw = self.rfile.read(int(self.headers['Content-Length']))
        data = json.loads(raw)
        requests.append(data)
        if reply['status'] != 200:
            self.send_response(reply['status'])
            self.end_headers()
            return
        content = json.dumps({'corrections': [{'from': f, 'to': t} for f, t in reply['corrections']]})
        body = json.dumps({'done': True, 'done_reason': 'stop', 'message': {'role': 'assistant', 'content': content}})
        self.send_response(200)
        self.send_header('Content-Type', 'application/json')
        self.end_headers()
        self.wfile.write(body.encode())


ollama = http.server.ThreadingHTTPServer(('127.0.0.1', 0), Ollama)
threading.Thread(target=ollama.serve_forever, daemon=True).start()


def free_port():
    with socket.socket() as probe:
        probe.bind(('127.0.0.1', 0))
        return probe.getsockname()[1]


home = fixture / 'home'
(home / 'config').mkdir(parents=True)
# The street guard has no gazetteer here (disabled), so Melville Circle comes from a local place.
(home / 'config' / 'appsettings.json').write_text(json.dumps({
    'Correction': {'KnownFixes': [{'From': 'File One', 'To': 'Fire Alarm'}], 'TimeZone': 'America/New_York'},
    'Geocoding': {'Places': [{'Name': 'Melville School', 'Address': '1 Melville Circle', 'Street': 'Melville Circle',
                              'City': 'Salem', 'State': 'NH'}]},
}))
app_url = f'http://127.0.0.1:{free_port()}'
env = dict(os.environ, ASPNETCORE_ENVIRONMENT='Production', DOTNET_ENVIRONMENT='Production',
           OPENSCANNER_AI_HOME=str(home), Address__OllamaUrl=f'http://127.0.0.1:{ollama.server_port}',
           Whisper__WhisperServerBinary=str(bin_dir / 'whisper-server'), Whisper__ModelsDir=str(models),
           Whisper__DefaultModel='alpha', Whisper__UseGpu='false', Whisper__BasePort=str(free_port()),
           Geocoding__Gazetteer__Enabled='false', MOCK_TRANSCRIPT_FILE=str(transcript_file))


def transcribe(text, corrections, **fields):
    transcript_file.write_text(text)
    reply['corrections'] = corrections
    boundary = uuid.uuid4().hex
    parts = ''.join(f'--{boundary}\r\nContent-Disposition: form-data; name="{k}"\r\n\r\n{v}\r\n' for k, v in fields.items())
    body = (parts + f'--{boundary}\r\nContent-Disposition: form-data; name="file"; filename="a.wav"\r\n'
            f'Content-Type: audio/wav\r\n\r\nRIFF\r\n--{boundary}--\r\n').encode()
    request = urllib.request.Request(app_url + '/transcribe', data=body, method='POST',
                                     headers={'Content-Type': f'multipart/form-data; boundary={boundary}'})
    try:
        with urllib.request.urlopen(request, timeout=30) as response:
            return response.status, json.loads(response.read())
    except urllib.error.HTTPError as error:
        return error.code, json.loads(error.read() or b'null')


def check(condition, message):
    if not condition:
        raise AssertionError(message)


with tempfile.TemporaryFile(mode='w+') as log:
    app = subprocess.Popen(['dotnet', 'bin/Debug/net10.0/OpenScanner.AIServer.dll', '--urls', app_url],
                           cwd=ROOT, env=env, stdout=log, stderr=log)
    try:
        deadline = time.time() + 30
        while True:
            try:
                with urllib.request.urlopen(app_url + '/health', timeout=2) as r:
                    if json.loads(r.read())['loadedModels'] == ['alpha']:
                        break
            except (urllib.error.URLError, ConnectionError):
                pass
            check(time.time() < deadline, 'server did not start')
            time.sleep(0.2)

        heard = 'File One. Film 221, go ahead. 71 Na Melville Circle. Tension Engine 1, conscious breathing, Medic 1.'
        status, value = transcribe(heard, [
            ('Film 221', 'Salem 221'),                       # applied
            ('Tension Engine 1', 'Attention Engine 1'),      # applied
            ('Na Melville Circle', 'Melville Circle'),        # applied: a listed street
            ('Medic 1', 'Attention Engine 1'),               # rejected: does not sound alike
            ('Salem 221', 'Salem 222'),                      # rejected: changes numbers (and is not in the text yet)
            ('conscious breathing', 'conscious and breathing'),  # rejected: grammar only
            ('go ahead', 'go North Tuckett Road'),           # rejected: unlisted street
            ('not there', 'anything'),                       # rejected: not in the transcript
        ])
        check(status == 200, value)
        check(value['rawText'] == heard, value)
        check(value['text'] == 'Fire Alarm. Salem 221, go ahead. 71 Melville Circle. Attention Engine 1, '
                              'conscious breathing, Medic 1.', value['text'])
        check(value['corrections'] == [
            {'from': 'File One', 'to': 'Fire Alarm', 'source': 'list'},
            {'from': 'Film 221', 'to': 'Salem 221', 'source': 'model'},
            {'from': 'Tension Engine 1', 'to': 'Attention Engine 1', 'source': 'model'},
            {'from': 'Na Melville Circle', 'to': 'Melville Circle', 'source': 'model'},
        ], value['corrections'])
        check('correctionError' not in value, value)
        sent = requests[-1]
        system = sent['messages'][0]['content']
        check(sent['options']['num_ctx'] == 8192 and sent['format']['required'] == ['corrections'], sent['options'])
        check('"File One" -> "Fire Alarm"' in system and 'Melville Circle' in system, 'prompt lacks fixes or streets')
        check(sent['messages'][1]['content'].endswith('Medic 1.'), 'the model was not sent the list-fixed transcript')
        print('PASS: known fixes, then guarded LLM corrections; rawText and sources in the response')

        status, value = transcribe('Station three District. Ten kitchen five.',
                                   [('Station three District', 'Station District'), ('Ten kitchen five', 'Ten-four five')])
        check(value['corrections'] == [], value)
        status, value = transcribe('Medic 1, Charlie Level.', [('Medic 1', 'Medic 2'), ('Charlie Level', 'Charlie response')])
        check(value['corrections'] == [], value)
        print('PASS: corrections may not change numbers written as words or replace correctly heard radio vocabulary')

        status, value = transcribe('profile one and File one', [])
        check(value['text'] == 'profile one and Fire Alarm', value)
        print('PASS: known fixes match whole words, ignoring case')

        # Spoken times: 15:44Z is 10:44 in New York (Correction:TimeZone below).
        at = '2026-12-16T15:44:24Z'
        cases = [
            ('Rescue 4, Searles Road, alpha level, timeout 10-44.', 'Rescue 4, Searles Road, alpha level, timeout 10:44.'),
            ('Engine 3 in service, 10-43.', 'Engine 3 in service, 10:43.'),          # at the end, a minute early
            ('The time is 1042. Copy.', 'The time is 10:42. Copy.'),                # keyword, mid-transmission
            ('Rescue 4 to Parkland, 10-44. Available, 10-44.', 'Rescue 4 to Parkland, 10:44. Available, 10:44.'),
            ('Medic 1 is 10-8, en route, 10-44 over.', 'Medic 1 is 10-8, en route, 10:44 over.'),
            ('Engine 1, 10-12 South Village Drive.', None),          # an address, not at the end
            ('Copy, 10-4.', None),                                   # a ten-code
            ('Engine 1 clear, 10-50.', None),                        # six minutes later: not the time
            ('Car 2, 10-38.', None),                                 # earlier than the window
            ('Mileage 13.44.', None),                                # a decimal
            ('Respond to 329-10-44.', None),                         # part of a dashed number
        ]
        for heard, expected in cases:
            status, value = transcribe(heard, [], recordedAt=at)
            check(status == 200, value)
            check(value['text'] == (expected or heard), (heard, value))
            if expected:
                check(all(c['source'] == 'time' for c in value['corrections']), value)
        status, value = transcribe('Kilian, 223.', [], recordedAt='2026-12-16T07:24:00Z')
        check(value['text'] == 'Kilian, 223.', value)
        status, value = transcribe('Your time is 223.', [], recordedAt='2026-12-16T07:24:00Z')
        check(value['text'] == 'Your time is 2:23.', value)
        status, value = transcribe('Timeout 23-59.', [], recordedAt='2026-12-17T05:00:30Z')  # 00:00 local
        check(value['text'] == 'Timeout 23:59.', value)
        status, value = transcribe('timeout 10-44', [], recordedAt='yesterday-ish')
        check(status == 400, value)
        print('PASS: a spoken time matching the recording clock is written H:MM; ten-codes and addresses are not')

        count = len(requests)
        status, value = transcribe('Film 221', [('Film 221', 'Salem 221')], correct='false')
        check(status == 200 and value == {'text': 'Film 221'} and len(requests) == count, value)
        status, value = transcribe('Film 221', [], correct='maybe')
        check(status == 400, value)
        print('PASS: correct=false returns the plain {text} response without calling the LLM')

        status, value = transcribe('Film 221 Tension Engine 1 Matic 1 a b c d e f g h',
                                   [(w, w + 'x') for w in 'abcdefghi'])
        check(value['text'] == value['rawText'] and value['corrections'] == [], value)
        print('PASS: a model that wants to change everything is ignored')

        reply['status'] = 500
        status, value = transcribe('File One, Film 221', [('Film 221', 'Salem 221')], includeMetadata='false')
        reply['status'] = 200
        check(status == 200 and value['text'] == 'Fire Alarm, Film 221', value)
        check(value['correctionError'] == 'Correction model unavailable.', value)
        print('PASS: an LLM failure keeps the transcript, with only the known fixes applied')
    except Exception:
        log.seek(0)
        print(log.read()[-4000:])
        raise
    finally:
        app.terminate()
        app.wait(timeout=10)
        ollama.shutdown()
