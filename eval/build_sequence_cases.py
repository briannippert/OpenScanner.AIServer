#!/usr/bin/env python3
"""Propose /v2/transmission evaluation sequences from an OpenScanner support DB.

Usage: python3 eval/build_sequence_cases.py DATABASE DRAFT.json [--count 55] [--holdout 15]

Writes two files and never modifies the DB:
  DRAFT.json         labels pre-filled from the stored insights, every case "reviewed": false.
                     It holds transmission ids and labels only, so it can be committed once reviewed.
  DRAFT.review.md    the transcripts of each sequence, for the reviewer. It contains call audio
                     text, so keep it with the support investigation and do not commit it.

Review each case against the transcripts, correct the labels, set "reviewed": true, and
append the reviewed cases to eval/cases/transmission_sequence_cases.json.
"""
import argparse
import hashlib
import json
from pathlib import Path
import sys

sys.path.insert(0, str(Path(__file__).resolve().parent))
from eval_common import Calls, open_db, service_hint  # noqa: E402

parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
parser.add_argument('database')
parser.add_argument('draft')
parser.add_argument('--count', type=int, default=55, help='sequences to propose (default 55)')
parser.add_argument('--holdout', type=int, default=15, help='how many of them are held out (default 15)')
parser.add_argument('--since', help='only calls at or after this ISO date, e.g. 2026-11-01')
parser.add_argument('--all', action='store_true', help='also consider calls OpenScanner has not analyzed')
args = parser.parse_args()

calls = Calls(open_db(args.database))
if not {'transcription', 'alphaTag', 'frequency'} <= calls.tx_cols:
    sys.exit('This database has no transcribed transmissions.')

# By default only calls OpenScanner already analyzed: their stored results pre-fill the labels.
analyzed = bool(calls.insight_cols) and not args.all
query = ('SELECT t.id FROM transmissions t ' +
         ('JOIN transmission_insights i ON i.transmissionId = t.id ' if analyzed else '') +
         "WHERE t.transcription IS NOT NULL AND TRIM(t.transcription) != '' " +
         ('AND t.timestamp >= ? ' if args.since else '') + 'ORDER BY t.timestamp')
rows = calls.db.execute(query, (args.since,) if args.since else ()).fetchall()


def kind(current, history, insight):
    """Which kind of sequence this is, so the sample covers each kind."""
    earlier = [calls.insight(h['id']) for h in history]
    incident = insight.get('incidentId')
    if insight.get('relatedCallId') or (incident and any(e.get('incidentId') == incident for e in earlier)):
        return 'follow_up'
    if insight and not insight.get('isIncident') and any(e.get('isIncident') for e in earlier):
        return 'chatter_after_incident'
    if insight.get('isIncident') and any(e.get('isIncident') for e in earlier):
        return 'new_incident_busy_channel'
    if insight.get('isIncident') and not insight.get('address') and not insight.get('placeName'):
        return 'no_location'
    return 'other'


candidates = {}
for (call_id,) in rows:
    current = calls.get(call_id)
    if len((current['transcription'] or '').split()) < 2:
        continue
    history = calls.earlier(current)
    if not history:
        continue
    insight = calls.insight(call_id)
    candidates.setdefault(kind(current, history, insight), []).append((current, history, insight))

if not candidates:
    sys.exit('No transcribed call has an earlier call on the same channel within 15 minutes.')


def stable(call_id):
    return hashlib.sha256(call_id.encode()).hexdigest()


# Round-robin across kinds, in a stable pseudo-random order, so reruns propose the same cases.
order = ['follow_up', 'new_incident_busy_channel', 'chatter_after_incident', 'no_location', 'other']
pools = {k: sorted(v, key=lambda c: stable(c[0]['id'])) for k, v in candidates.items()}
picked = []
while len(picked) < args.count and any(pools.values()):
    for k in order:
        if pools.get(k) and len(picked) < args.count:
            picked.append((k, *pools[k].pop(0)))

# Never hold out more than a quarter of a small set, so most of it stays available for tuning.
held = min(args.holdout, len(picked) // 4)
holdout = {c[1]['id'] for c in sorted(picked, key=lambda c: stable('holdout' + c[1]['id']))[:held]}
cases, review = [], ['# Sequence review (contains transcripts; keep local)\n']
for number, (category, current, history, insight) in enumerate(picked, 1):
    related = insight.get('relatedCallId')
    if not related and insight.get('incidentId'):
        related = next((h['id'] for h in reversed(history)
                        if calls.insight(h['id']).get('incidentId') == insight['incidentId']), None)
    location = {k: insight[k] for k in ('address', 'placeName', 'crossStreet') if insight.get(k)}
    spoken = any(v.lower() in (current['transcription'] or '').lower() for v in location.values())
    cases.append({
        'current': current['id'],
        'history': [h['id'] for h in history],
        'split': 'holdout' if current['id'] in holdout else 'development',
        'kind': category,
        'service': service_hint(current['alphaTag'], current['description']),
        'callType': insight.get('callType') if insight.get('isIncident') else None,
        'relatedCallId': related,
        'locationSource': ('transmission' if spoken else 'history' if related else None) if location else None,
        'location': location,
        'summaryMustMention': [],
        'summaryMustNotMention': [],
        'reviewed': False,
    })
    review.append(f'## {number}. {current["id"]} ({category}, {cases[-1]["split"]})\n')
    for h in history:
        stored = calls.insight(h['id'])
        tag = f' [{stored.get("callType")}]' if stored.get('callType') else ''
        review.append(f'- `{h["id"]}` {h["timestamp"]} src {h["sourceID"]}{tag}: {h["transcription"].strip()}')
    review.append(f'- **current** {current["timestamp"]} src {current["sourceID"]}: {current["transcription"].strip()}')
    review.append(f'- stored result: {json.dumps({k: insight.get(k) for k in ("callType", "summary", "address", "placeName")})}\n')

Path(args.draft).write_text(json.dumps(cases, indent=2) + '\n')
review_path = Path(args.draft).with_suffix('.review.md')
review_path.write_text('\n'.join(review) + '\n')
counts = {k: sum(1 for c in cases if c['kind'] == k) for k in order}
print(f'Proposed {len(cases)} sequences ({len(holdout)} held out): ' +
      ', '.join(f'{k} {n}' for k, n in counts.items() if n))
print(f'Labels: {args.draft}\nTranscripts for review (keep local): {review_path}')
