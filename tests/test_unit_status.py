#!/usr/bin/env python3
"""POST /v2/unit-status: unit statuses read from radio wording, without a model: run dotnet build first."""
import json
import os
from pathlib import Path
import socket
import subprocess
import tempfile
import time
import urllib.error
import urllib.request

ROOT = Path(__file__).resolve().parents[1]
work = tempfile.TemporaryDirectory()
with socket.socket() as s:
    s.bind(('127.0.0.1', 0))
    port = s.getsockname()[1]
base = f'http://127.0.0.1:{port}'
env = dict(os.environ, OPENSCANNER_AI_HOME=work.name, Whisper__WhisperServerBinary='/nonexistent',
           Geocoding__Gazetteer__Enabled='false', ASPNETCORE_URLS=base)
server = subprocess.Popen(['dotnet', str(ROOT / 'bin/Debug/net10.0/OpenScanner.AIServer.dll'), '--contentRoot', str(ROOT)],
                          env=env, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)


def post(body):
    request = urllib.request.Request(base + '/v2/unit-status', json.dumps(body).encode(), {'Content-Type': 'application/json'})
    try:
        with urllib.request.urlopen(request, timeout=10) as response:
            return response.status, json.load(response)
    except urllib.error.HTTPError as error:
        return error.code, json.load(error)


# text, speaker, expected {unit: status}; None is every unit on the incident.
CASES = [
    ("Tower one, all systems normal, you're available, 20:07.", None, {'Tower 1': 'available'}),
    ("Rescue 4, Fire Alarm. We're on scene. Two car. Minor damage.", None, {'Rescue 4': 'on_scene'}),
    ('Engine 2, Tower Ladder 1, respond 55 Butler Street for the alarm.', None, {'Engine 2': 'dispatched', 'Tower 1': 'dispatched'}),
    ("Engine 1, Rescue 4, Medic 1, you're responding 34 Lawrence Road.", None,
     {'Engine 1': 'en_route', 'Rescue 4': 'en_route', 'Medic 1': 'en_route'}),
    ("Rescue 2 out of Station 3, you're responding 14 Concord Coach Drive.", None, {'Rescue 2': 'en_route'}),
    ('Patient refusal, all companies available.', None, {None: 'available'}),
    ('Off at Holy Family, 5.4.', 'Rescue 1', {'Rescue 1': 'at_hospital'}),
    ('Transporting one to Parkland, medic available.', 'Rescue 1', {'Rescue 1': 'transporting'}),
    ("We're available, patient refusal.", 'Rescue 1', {'Rescue 1': 'available'}),
    ('Rescue 1 available. Rescue 5 will be transporting to Parkland.', None, {'Rescue 1': 'available', 'Rescue 5': 'transporting'}),
    # Nobody's status, or not known whose.
    ("We're available, patient refusal.", None, {}),
    ('Rescue 1, you have PD on scene.', None, {}),
    ('Rescue 2, are you available?', None, {}),
    ('Engine 1, let me know when you are on scene.', None, {}),
    ("Rescue 1, you're clear to approach.", None, {}),
    ('Loud and clear, Engine 2.', 'Engine 2', {}),
    ('Everybody else is in service.', 'Engine 1', {}),
    ('Engine 2, message received.', None, {}),
    # Another town's unit is not the channel's own.
    ("Windham Engine 3, you're available.", None, {'Windham Engine 3': 'available'}),
    ("Salem Engine 3, you're available.", None, {'Engine 3': 'available'}),
]
try:
    for _ in range(100):
        try:
            urllib.request.urlopen(base + '/health', timeout=2)
            break
        except urllib.error.HTTPError:
            break
        except OSError:
            time.sleep(0.2)
    status, body = post({'calls': [{'text': t, 'speaker': s} for t, s, _ in CASES],
                         'defaultCity': 'Salem', 'defaultState': 'NH', 'towns': ['Windham', 'Salem']})
    assert status == 200, body
    failed = [(text, expected, got) for (text, _, expected), statuses in zip(CASES, body['statuses'])
              if (got := {s['unit']: s['status'] for s in statuses}) != expected]
    assert not failed, '\n'.join(map(str, failed))
    # One channel for many towns: a unit without its town could be anyone's.
    status, body = post({'calls': [{'text': "Engine 3, you're available."}, {'text': "Auburn Engine 3, you're available."}],
                         'defaultCity': 'Chester / Auburn', 'defaultState': 'NH'})
    assert status == 200 and body['statuses'] == [[], [{'unit': 'Auburn Engine 3', 'status': 'available'}]], body
    assert post({'calls': []})[0] == 400
    assert post({'calls': [{'text': None}]})[0] == 400
    assert post({'calls': [{'text': 'x' * 2001}]})[0] == 400
    print(f'unit status: {len(CASES)} cases passed')
finally:
    server.terminate()
    server.wait(10)
    work.cleanup()
