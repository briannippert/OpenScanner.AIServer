#!/usr/bin/env python3
"""Fire radio terms that are not incidents, against a mock Ollama: run dotnet build first.

The mock model answers every call with `answer` and records the transmission text it was given.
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

ROOT = Path(__file__).resolve().parents[1]
work = tempfile.TemporaryDirectory()
answer = {}
seen = []


class Ollama(http.server.BaseHTTPRequestHandler):
    def log_message(self, *a):
        pass

    def do_POST(self):
        if self.headers.get('Transfer-Encoding') == 'chunked':
            raw = b''
            while size := int(self.rfile.readline().strip(), 16):
                raw += self.rfile.read(size)
                self.rfile.read(2)
            self.rfile.readline()
        else:
            raw = self.rfile.read(int(self.headers['Content-Length']))
        data = json.loads(raw)
        text = data['messages'][-1]['content']
        required = data['format']['required']
        seen.append(json.loads(text)['current']['text'] if 'relatedCallIndex' in required
                    else text.split('Transmission text:\n', 1)[-1])
        result = dict.fromkeys(required) | {k: v for k, v in answer.items() if k in required}
        self.send_response(200)
        self.send_header('Content-Type', 'application/json')
        self.end_headers()
        self.wfile.write(json.dumps({'done': True, 'message': {'content': json.dumps(result)}}).encode())


ollama = http.server.ThreadingHTTPServer(('127.0.0.1', 0), Ollama)
threading.Thread(target=ollama.serve_forever, daemon=True).start()
with socket.socket() as probe:
    probe.bind(('127.0.0.1', 0))
    port = probe.getsockname()[1]
base = f'http://127.0.0.1:{port}'
environment = os.environ | {
    'ASPNETCORE_URLS': base, 'OPENSCANNER_AI_HOME': work.name, 'Whisper__ModelsDir': work.name,
    'Address__OllamaUrl': f'http://127.0.0.1:{ollama.server_port}/', 'Geocoding__Gazetteer__Enabled': 'false',
    'Geocoding__Endpoint': 'http://127.0.0.1:9/', 'Geocoding__PlaceEndpoint': 'http://127.0.0.1:9/'}
server = subprocess.Popen(['dotnet', str(ROOT / 'bin/Debug/net10.0/OpenScanner.AIServer.dll')], cwd=ROOT,
                          env=environment, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)


def post(route, body):
    request = urllib.request.Request(base + route, data=json.dumps(body).encode(),
                                     headers={'Content-Type': 'application/json'})
    with urllib.request.urlopen(request, timeout=30) as response:
        return json.load(response)


def classify(text, model_says, history=None, related=None):
    """The callType returned when the model answers model_says, or None for chatter."""
    answer.clear()
    answer.update(callType=model_says, service='fire', summary='Update.', relatedCallIndex=related)
    if history is None:
        return post('/transmission', {'text': text, 'service': 'fire'}).get('callType')
    return post('/v2/transmission', {'service': 'fire', 'history': history, 'transmission': {
        'text': text, 'timestamp': '2026-12-19T15:10:00Z', 'sourceId': 70, 'sourceAlias': 'Engine 1'}}).get('callType')


def model_text(text):
    """What the model is given for a transmission."""
    classify(text, 'other')
    return seen[-1]


try:
    for _ in range(100):
        try:
            urllib.request.urlopen(base + '/health', timeout=1)
            break
        except urllib.error.HTTPError:
            break
        except OSError:
            time.sleep(0.1)

    # The dispatch center's name, however it is said or misheard.
    for said, given in [
        ('Fire alarm on for Atkinson Fire.', 'Dispatch on for Atkinson Fire.'),
        ("Fire Alarm, I'm calling Medic 1 again.", "Dispatch, I'm calling Medic 1 again."),
        ('Rescue 1, Fire alarm. Fire alarm answering, Rescue 1, go to the scene.',
         'Rescue 1, Dispatch. Dispatch answering, Rescue 1, go to the scene.'),
        ('Fire alarm. A-2 is clear, Parkland.', 'Dispatch. A-2 is clear, Parkland.'),
        ('Command a fire alarm. Under control.', 'Command a Dispatch. Under control.'),
        ('Commander Fire Alarm, notify state police.', 'Commander Dispatch, notify state police.'),
        # Response levels.
        ('Ambulance 2 on a still alarm, 12 Main Street, for a sick person.',
         'Ambulance 2 on an assignment, 12 Main Street, for a sick person.'),
        ('Fire alarm on with the box alarm for Atkinson Fire.', 'Dispatch on with the assignment for Atkinson Fire.'),
        ('Ambulance 2, on a fire alarm. Possible fall.', 'Ambulance 2, on an assignment. Possible fall.'),
    ]:
        assert model_text(said) == given, seen[-1]
    print('PASS: the dispatch center\'s name and response levels are rewritten before the model sees them')

    # Real alarms are left as spoken.
    for said in ['Respond to 18 Sample Ave for fire alarm activation.', 'Engine 1, respond to a fire alarm at 12 Main Street.',
                 'Residential fire alarm, 27 Sample Lane.', 'Investigating trouble with her fire alarm.',
                 'Callers reporting fire alarms sounding in the building.', 'Radio box alarm, 5 Sample Way.',
                 'Sample Road for Fire Alarm Sounding.', 'To check the fire alarm system.']:
        assert model_text(said) == said, seen[-1]
        assert classify(said, 'alarm') == 'alarm', said
    print('PASS: activated fire alarms are unchanged and stay alarm')

    # A model that calls everything an alarm or a fire is not believed without support.
    for said in ["Fire Alarm, I'm calling the property owner.", 'Fire alarm. All units are on scene.', 'Keys are on the way.']:
        assert classify(said, 'alarm') == 'other', said
    for said in ['Rye Fire Department, respond with an ambulance.', 'Fremont Utility 1 responding.', 'Fire Zone 1, all devices.']:
        assert classify(said, 'fire') != 'fire', said
    for said in ['Reported structure fire at 123 Main Street.', 'Smoke showing from everywhere.', 'A house on fire.',
                 'Pole on fire, Sample Road.', 'Automobile fire before exit 3.', 'Fire in the trailer.', 'Water on the fire.',
                 'Flames and sparks from the power line.', 'A pile of logs burning.', 'Fire on 79 Sample Road.']:
        assert classify(said, 'fire') == 'fire', said
    assert classify('A Christmas tree catching on fire.', 'alarm') == 'fire'
    assert classify('Fire alarm, patient with chest pain.', 'medical') == 'medical'
    print('PASS: alarm and fire need support in the words; reported fires are kept')

    count = len(seen)
    for said in ['Fire. Fire. Fire. Fire.', 'Fire alarm.', 'Fire alarm, fire alarm answering.']:
        assert classify(said, 'fire') is None and classify(said, 'fire', []) is None, said
    assert len(seen) == count, 'a bare hail does not need the model'
    print('PASS: a bare or repeated "fire" is chatter')

    count = len(seen)
    for said in ['Rescue 1, Fire Alarm. Fire alarm answering, Rescue 1.', "Fire Alarm, I'm calling Medic 1.", '207, go ahead.',
                 'Car 12, 10-4.', 'Engine 2, radio check. Loud and clear.', 'Thank you. Good night.']:
        assert classify(said, 'alarm') is None and classify(said, 'alarm', []) is None, said
    assert len(seen) == count, 'hails and acknowledgments do not need the model'
    for said in ['Engine 1 responding.', 'Engine 1 on scene.', 'Car 12, 10-23.', 'Car 12, 5-5-5-8.', 'Engine 2, Main Street.',
                 'Rescue 1, 10.9.', 'Rescue 1, not breathing.', 'Engine 2, 426-9072.']:
        assert classify(said, 'other') is not None, said
    print('PASS: hails and acknowledgments are chatter; statuses, plates and mileage reach the model')

    for said in ['Rescue 1, off at Holy Family, 5.4.', 'Transporting one to Parkland, starting mileage zero.',
                 'Medic 2 is off at the hospital.', 'Rescue 4 is clear with a patient refusal.']:
        for model_says in ['ignore', 'other', 'rescue', 'alarm']:
            assert classify(said, model_says) == 'medical', (said, model_says)
            assert classify(said, model_says, []) == 'medical', (said, model_says)
    assert classify('Alarm reset, one patient refusal.', 'alarm') == 'alarm'
    assert classify('Two-car MVA, transporting one to Parkland.', 'traffic_collision') == 'traffic_collision'
    answer.update(callType='ignore')
    assert post('/transmission', {'text': 'Off at the hospital.', 'service': 'police'}) == {}
    assert classify('Engine 2 back in quarters.', 'ignore') is None
    print('PASS: hospital runs on a fire channel are medical, even when the model ignores them')

    # A follow-up keeps the type of the call it continues.
    earlier = {'id': 'h1', 'text': 'Engine 1, smoke detector activation, 16 Shepherd Ave.', 'timestamp': '2026-12-19T15:04:00Z',
               'sourceId': 70, 'sourceAlias': 'Engine 1', 'callType': 'alarm'}
    assert classify('Keys are on the way.', 'alarm', [earlier], 0) == 'alarm'
    assert classify('Engine 1 on scene.', 'fire', [earlier | {'callType': 'fire'}], 0) == 'fire'
    assert classify('Transporting one to Parkland.', 'alarm', [earlier | {'callType': 'medical'}], 0) == 'medical'
    print('PASS: linked follow-ups inherit the type of their incident')
finally:
    server.terminate()
    server.wait(timeout=10)
