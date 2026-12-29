#!/usr/bin/env python3
"""Offline checks for the evaluation tooling: synthetic DBs and a mock server, no model."""
import http.server
import json
from pathlib import Path
import sqlite3
import subprocess
import sys
import tempfile
import threading

HERE = Path(__file__).resolve().parents[1] / 'eval'
sys.path.insert(0, str(HERE))
from eval_common import Calls, category_scores, open_db, ungrounded, v2_request  # noqa: E402
from grouping_rules import RULES  # noqa: E402

# --- grounding heuristic ---
assert ungrounded('Engine 1 on scene at 16 Shepherd Ave.', ['Engine 1 on scene', 'smoke detector, 16 Shepherd Ave']) == []
assert ungrounded('Engine 1 on scene at 18 Shepherd Ave.', ['Engine 1 on scene', '16 Shepherd Ave']) == ['18']
assert ungrounded('Car 12 at the Dollar Tree.', ['Car 12 out at Burger King']) == ['Dollar', 'Tree']
assert ungrounded('Dispatch advises Patient has chest pain.', ['Fire alarm to Rescue 3, chest pain']) == []
assert ungrounded('Traffic stop at 42 Kelly Road.', ['42, Kelly Road, Mass']) == []
assert ungrounded(None, ['x']) == []
print('PASS: summary grounding heuristic')

# --- grouping rules, mirroring OpenScanner's IncidentGrouping ---
def grouped(first, second, minutes):
    """The incident of each of two calls; each is (channel, service, callType, address, lat, text)."""
    rows = {i: {'id': i, 'alphaTag': c[0], 'transcription': c[5], 'timestamp': f'2026-04-09T12:{m:02}:00Z'}
            for i, c, m in (('a', first, 0), ('b', second, minutes))}
    insights = {}
    for i, c in (('a', first), ('b', second)):
        insights[i] = {'isIncident': 1, 'service': c[1], 'callType': c[2], 'address': c[3], 'lat': c[4], 'lon': c[4] and -71.17}
        RULES['new'](rows, rows[i], insights)
    return insights['a'].get('incidentId'), insights['b'].get('incidentId')


ems = ('Lawrence EMS', 'fire', 'medical', '393 Chestnut Street', 42.71, 'Difficulty breathing')
squad = ('Lawrence Fire', 'fire', 'medical', '393 Chestnut St, Lawrence', None, 'Squad 1 respond')
assert grouped(ems, squad, 2) == ('a', 'a') and grouped(squad, ems, 2) == ('a', 'a')
assert grouped((*ems[:4], None, ems[5]), squad, 2) == ('a', 'a')   # neither located: the first starts the incident
assert grouped(ems, squad, 16) == ('a', None)                      # another channel has 15 minutes...
assert grouped(('Lawrence Fire', *ems[1:]), squad, 50) == ('a', 'a')  # ...the same one an hour
assert grouped(ems, (*squad[:2], 'alarm', *squad[3:]), 2) == ('a', None)
assert grouped(ems, (*squad[:3], '391 Chestnut Street', *squad[4:]), 2) == ('a', None)
assert grouped(ems, (*squad[:4], 42.83, squad[5]), 2) == ('a', 'b')   # coordinates decide between towns
for address, text, same in [('19 Stickney Road', 'For a male who fell', True), ('19 Stickney Road', 'Out with a plate', False),
                            ('93 South', 'For a male who fell', False)]:
    fire = ('Plaistow Fire', 'fire', 'medical', address, None, 'Respond for a fall')
    assert grouped(fire, ('Plaistow PD', 'police', 'other', address, None, text), 1) == (('a', 'a') if same else (None, None)), (address, text)
print('PASS: grouping rules match one address across channels')

henry = ('Salem Fire', 'fire', 'medical', '11 Henry Street', 42.7916, 'Rescue 1, Medic 1, 11 Henry Street')
def command(text, channel='Salem Fire', address=None):
    return channel, 'fire', 'other', address, None, text
assert grouped(henry, command("Fire alarm to Henry Street Command. We're at the 20-minute mark."), 24) == ('a', 'a')
assert grouped(henry, command('Henry Street Command', 'Derry FD'), 24) == ('a', None)
assert grouped(henry, command('North Henry Street Command'), 24) == ('a', None)
assert grouped(henry, command("40 Henry Street, I'll have Henry Street Command", address='40 Henry Street'), 24) == ('a', None)
print('PASS: a street command joins the incident on its street')

# --- per-category scores ---
scores = category_scores([('medical', 'medical'), ('medical', 'other'), (None, 'other'), ([None, 'medical'], None), ('any', 'fire')])
assert scores['medical'] == dict(labeled=2, found=1, returned=1, wrong=0)
assert scores['other'] == dict(labeled=0, found=0, returned=2, wrong=2)
assert scores['chatter'] == dict(labeled=1, found=0, returned=1, wrong=0) and 'fire' not in scores
print('PASS: per-category scores')

work = tempfile.TemporaryDirectory()
root = Path(work.name)


def make_db(path, modern):
    db = sqlite3.connect(path)
    extra = ', speakerChain TEXT' if modern else ''
    db.execute(f'CREATE TABLE transmissions (id TEXT PRIMARY KEY, timestamp DATETIME, frequency REAL, alphaTag TEXT, '
               f'description TEXT, transcription TEXT, sourceID INTEGER, targetID INTEGER{extra})')
    rows = [
        ('d1', '2026-11-28T14:01:00Z', 'Fire alarm to Engine 1, smoke detector at 16 Shepherd Ave.', 1),
        ('a1', '2026-11-28T14:01:20Z', 'Engine 1, copy.', 1201),
        ('f1', '2026-11-28T14:05:00Z', 'Engine 1 on scene, nothing showing.', 1201),
        ('n1', '2026-11-28T14:06:00Z', 'Fire alarm to Rescue 3, chest pain at 42 Main Street.', 1),
        ('c1', '2026-11-28T14:06:30Z', 'Rescue 3, copy.', 1303),
        ('old', '2026-11-28T13:00:00Z', 'Engine 2 in quarters.', 1202),  # outside the 15-minute window
    ]
    for call_id, ts, text, src in rows:
        values = (call_id, ts, 154.25, 'Salem Fire', 'Fire dispatch', text, src, 3)
        if modern:
            db.execute('INSERT INTO transmissions VALUES (?,?,?,?,?,?,?,?,?)', (*values, str(src)))
        else:
            db.execute('INSERT INTO transmissions VALUES (?,?,?,?,?,?,?,?)', values)
    if modern:
        db.execute('CREATE TABLE aliases (id INTEGER PRIMARY KEY, kind TEXT, value INTEGER, name TEXT, alphaTag TEXT, frequency REAL)')
        db.executemany('INSERT INTO aliases (kind, value, name, alphaTag, frequency) VALUES (?,?,?,?,?)',
                       [('SRC', 1201, 'Engine 1', 'Salem Fire', 154.25), ('SRC', 1, 'Dispatch', 'Salem Fire', 154.25),
                        ('TG', 3, 'Fire Dispatch', 'Salem Fire', 154.25)])
        db.execute('CREATE TABLE transmission_insights (transmissionId TEXT PRIMARY KEY, analyzedAt TEXT, isIncident INTEGER, '
                   'callType TEXT, service TEXT, summary TEXT, incidentStatus TEXT, address TEXT, placeName TEXT, '
                   'crossStreet TEXT, city TEXT, state TEXT, matchedAddress TEXT, lat REAL, lon REAL, incidentId TEXT, relatedCallId TEXT)')
        for call_id, incident, call_type, address, related in [
                ('d1', 1, 'alarm', '16 Shepherd Ave', None), ('a1', 0, None, None, None),
                ('f1', 1, 'alarm', '16 Shepherd Ave', 'd1'), ('n1', 1, 'medical', '42 Main Street', None),
                ('c1', 0, None, None, None)]:
            db.execute('INSERT INTO transmission_insights (transmissionId, analyzedAt, isIncident, callType, summary, address, '
                       'incidentId, relatedCallId) VALUES (?,?,?,?,?,?,?,?)',
                       (call_id, 'x', incident, call_type, f'{call_type} summary' if call_type else None, address,
                        'd1' if call_id in ('d1', 'f1') else call_id if incident else None, related))
    db.commit()
    db.close()


modern, legacy = root / 'modern.db', root / 'legacy.db'
make_db(modern, True)
make_db(legacy, False)

# --- request building ---
calls = Calls(open_db(modern))
assert [c['id'] for c in calls.earlier(calls.get('f1'))] == ['d1', 'a1']
body = v2_request(calls, 'f1', ['d1', 'a1'], 'fire')
assert body['transmission'] == {'text': 'Engine 1 on scene, nothing showing.', 'timestamp': '2026-11-28T14:05:00Z',
                                'sourceId': 1201, 'sourceAlias': 'Engine 1', 'talkgroupId': 3,
                                'talkgroupAlias': 'Fire Dispatch', 'speakerChain': '1201',
                                'speakers': [{'id': 1201, 'alias': 'Engine 1'}]}
assert [h['id'] for h in body['history']] == ['d1', 'a1']
assert body['history'][0]['callType'] == 'alarm' and body['history'][0]['sourceAlias'] == 'Dispatch'
assert 'callType' not in body['history'][1]
assert body['history'][0]['speakers'] == [{'id': 1, 'alias': 'Dispatch', 'console': True}]
old = Calls(open_db(legacy))
legacy_body = v2_request(old, 'f1', ['d1', 'a1'], 'fire')
assert 'speakerChain' not in legacy_body['transmission'] and 'sourceAlias' not in legacy_body['transmission']
print('PASS: v2 request building, aliases, window, and older database schemas')

# --- case builder ---
draft = root / 'draft.json'
out = subprocess.run([sys.executable, str(HERE / 'build_sequence_cases.py'), str(modern), str(draft),
                      '--count', '10', '--holdout', '1'], capture_output=True, text=True, check=True).stdout
cases = {c['current']: c for c in json.loads(draft.read_text())}
assert cases['f1']['kind'] == 'follow_up' and cases['f1']['relatedCallId'] == 'd1', cases['f1']
assert cases['f1']['locationSource'] == 'history' and cases['f1']['callType'] == 'alarm'
assert cases['c1']['callType'] is None and cases['c1']['kind'] == 'chatter_after_incident'
assert cases['n1']['locationSource'] == 'transmission' and cases['n1']['relatedCallId'] is None
assert all(not c['reviewed'] for c in cases.values()) and len(cases) == 4
assert sum(c['split'] == 'holdout' for c in cases.values()) == 1, 'a small set holds out at most a quarter'
assert 'old' not in cases and 'd1' not in cases  # no earlier call within the window
review = draft.with_suffix('.review.md').read_text()
assert 'Engine 1 on scene, nothing showing.' in review and 'Proposed' in out
assert 'on scene' not in draft.read_text(), 'labels file must not contain transcripts'
# Older schema without insights still proposes sequences, with null labels.
subprocess.run([sys.executable, str(HERE / 'build_sequence_cases.py'), str(legacy), str(root / 'legacy.json')],
               capture_output=True, text=True, check=True)
assert json.loads((root / 'legacy.json').read_text())
print('PASS: sequence case builder (kinds, labels from insights, split, transcript-free labels, old schema)')

# --- evaluator against a mock server ---
answers = {
    'Engine 1 on scene, nothing showing.': {'callType': 'alarm', 'service': 'fire', 'incidentStatus': 'on_scene',
        'summary': 'Engine 1 on scene at 16 Shepherd Ave; nothing showing.', 'relatedCallId': 'd1',
        'locationSource': 'history', 'location': {'address': '16 Shepherd Ave'}},
    'Fire alarm to Rescue 3, chest pain at 42 Main Street.': {'callType': 'medical', 'service': 'fire',
        'incidentStatus': None, 'summary': 'Chest pain at 44 Main Street.', 'relatedCallId': None,
        'locationSource': 'transmission', 'location': {'address': '42 Main Street'}},
    'Rescue 3, copy.': {},
}
slow = set()


class Mock(http.server.BaseHTTPRequestHandler):
    def log_message(self, *a): pass

    def do_POST(self):
        body = json.loads(self.rfile.read(int(self.headers['Content-Length'])))
        if body.get('transmission', {}).get('text') in slow:
            import time; time.sleep(2)
        if self.path == '/v2/transmission':
            result = answers[body['transmission']['text']]
        else:
            result = {k: v for k, v in answers.get(body['text'], {}).items() if k not in ('relatedCallId', 'locationSource')}
        self.send_response(200); self.send_header('Content-Type', 'application/json'); self.end_headers()
        self.wfile.write(json.dumps(result).encode())


server = http.server.ThreadingHTTPServer(('127.0.0.1', 0), Mock)
threading.Thread(target=server.serve_forever, daemon=True).start()
url = f'http://127.0.0.1:{server.server_port}'
labels = [dict(cases[i], reviewed=True) for i in ('f1', 'n1', 'c1')]
labels[0]['summaryMustMention'] = ['Shepherd']
labels_path = root / 'labels.json'
labels_path.write_text(json.dumps(labels))
evaluate = [sys.executable, str(HERE / 'evaluate_transmissions.py')]
run = subprocess.run([*evaluate, '--v2', '--cases', str(labels_path), str(modern), url, str(root / 'r.json')],
                     capture_output=True, text=True)
report = {r['current']: r for r in json.loads((root / 'r.json').read_text())}
assert run.returncode == 1, run.stdout + run.stderr  # n1's summary invents "44"
assert report['f1']['passed'] and report['c1']['passed'], report
assert not report['n1']['checks']['grounded'] and report['n1']['ungrounded'] == ['44']
assert report['n1']['checks']['callType'] and report['n1']['checks']['locationSource']
assert 'relatedCallId' in run.stdout and '2/3 manually labeled cases passed' in run.stdout, run.stdout
# A request that times out fails its case; the run continues and still writes every row.
slow.add('Rescue 3, copy.')
labels_path.write_text(json.dumps(labels))
timed = subprocess.run([*evaluate, '--v2', '--timeout', '0.5', '--cases', str(labels_path), str(modern), url,
                        str(root / 'rt.json')], capture_output=True, text=True)
timed_report = {r['current']: r for r in json.loads((root / 'rt.json').read_text())}
assert timed.returncode == 1 and len(timed_report) == 3, timed.stdout + timed.stderr
assert not timed_report['c1']['passed'] and 'request failed' in timed_report['c1']['result']['error']
assert timed_report['f1']['passed']
slow.clear()
# Lists, "any" and null in labels.
flexible = [dict(labels[0], callType=['alarm', 'fire'], relatedCallId=['d1', 'a1'], locationSource='any',
                 location={'address': '16 shepherd ave', 'placeName': None}),
            dict(labels[1], callType=['traffic_collision', None]),   # medical result: wrong type
            dict(labels[2], callType=[None, 'other'])]               # {} result: chatter accepted
labels_path.write_text(json.dumps(flexible))
flex = subprocess.run([*evaluate, '--v2', '--cases', str(labels_path), str(modern), url, str(root / 'rf.json')],
                      capture_output=True, text=True)
flex_report = {r['current']: r for r in json.loads((root / 'rf.json').read_text())}
assert flex_report['f1']['passed'] and 'locationSource' not in flex_report['f1']['checks'], flex_report['f1']
assert not flex_report['n1']['checks']['callType'] and flex_report['c1']['passed'], flex_report
# Transcript overrides replace stored text in the current call and its history.
over = Calls(open_db(modern), {'f1': 'Engine 1 arrived, nothing showing.', 'd1': 'Engine 1, alarm at 16 Shepherd Ave.'})
over_body = v2_request(over, 'f1', ['d1', 'a1'], 'fire')
assert over_body['transmission']['text'] == 'Engine 1 arrived, nothing showing.'
assert over_body['history'][0]['text'] == 'Engine 1, alarm at 16 Shepherd Ave.'
assert [c['id'] for c in over.earlier(over.get('f1'))] == ['d1', 'a1'] and over.earlier(over.get('f1'))[0]['transcription'].startswith('Engine 1, alarm')
# Unreviewed drafts are skipped by default.
labels_path.write_text(json.dumps([dict(labels[0], reviewed=False)]))
skipped = subprocess.run([*evaluate, '--v2', '--cases', str(labels_path), str(modern), url, str(root / 'r2.json')],
                         capture_output=True, text=True)
assert skipped.returncode != 0 and 'No cases to evaluate' in skipped.stderr, skipped
# v1 mode keeps its interface.
v1_cases = root / 'v1.json'
v1_cases.write_text(json.dumps([{'id': 'f1', 'callType': 'alarm', 'split': 'development'},
                                {'id': 'c1', 'callType': None, 'split': 'holdout'}]))
v1 = subprocess.run([*evaluate, '--cases', str(v1_cases), str(modern), url, str(root / 'r3.json')],
                    capture_output=True, text=True)
assert v1.returncode == 0 and '2/2 manually labeled cases passed' in v1.stdout, v1.stdout + v1.stderr
server.shutdown()
print('PASS: evaluator v1/v2 scoring, grounding failures, draft skipping, and exit codes')
