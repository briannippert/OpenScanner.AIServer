#!/usr/bin/env python3
"""Propose stretches of radio traffic for evaluate_grouping.py from an OpenScanner DB.

Usage: python3 eval/build_grouping_cases.py DATABASE DRAFT.json [--count 40] [--holdout 10]

A stretch is the consecutive calls of one town's police and fire channels around a call worth
checking: police and fire at one place, an incident of mixed call types, two incidents at one
point, linked calls without a location, or ordinary busy traffic. Writes DRAFT.json, with every
call's "events" label empty, and DRAFT.review.md with the transcripts. Label each call with a
short event name shared by the calls about that event, or null for chatter and calls that cannot
be placed, then set "reviewed": true. Keep both files local: the review file holds transcripts.
"""
import argparse
from collections import defaultdict
import hashlib
import json
from pathlib import Path
import sys

sys.path.insert(0, str(Path(__file__).resolve().parent))
from eval_common import Calls, open_db, parse_time, town  # noqa: E402

parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
parser.add_argument('database')
parser.add_argument('draft')
parser.add_argument('--count', type=int, default=40)
parser.add_argument('--holdout', type=int, default=10)
parser.add_argument('--calls', type=int, default=12, help='calls per stretch (default 12)')
args = parser.parse_args()

calls = Calls(open_db(args.database))
rows = [dict(r) for r in calls.db.execute(
    'SELECT t.id, t.timestamp, t.alphaTag, t.transcription, i.isIncident, i.callType, i.service, i.address, i.lat, i.lon, '
    'i.incidentId, i.relatedCallId FROM transmissions t LEFT JOIN transmission_insights i ON i.transmissionId = t.id '
    "WHERE t.transcription IS NOT NULL AND TRIM(t.transcription) != '' ORDER BY t.timestamp")]
by_town, groups, located = defaultdict(list), defaultdict(list), []
for row in rows:
    row['at'] = parse_time(row['timestamp'])
    if len(row['transcription'].split()) < 2 or row['at'] is None:
        continue
    row['town'] = town(row['alphaTag'])
    row['position'] = len(by_town[row['town']])
    by_town[row['town']].append(row)
    if row['incidentId']:
        groups[row['incidentId']].append(row)
    if row['isIncident'] and row['lat'] is not None:
        located.append(row)

pools = defaultdict(list)
for i, a in enumerate(located):
    for b in located[i + 1:]:
        if (b['at'] - a['at']).total_seconds() > 3600:
            break
        if abs(a['lat'] - b['lat']) > 0.0009 or abs(a['lon'] - b['lon']) > 0.0012:
            continue
        if {a['service'], b['service']} == {'police', 'fire'}:
            if a['town'] == b['town']:
                pools['police_and_fire'].append(a)
        elif a['service'] == b['service'] and a['incidentId'] != b['incidentId']:
            pools['same_point'].append(b)
for members in groups.values():
    if len({m['callType'] for m in members} - {'other'}) > 1:
        pools['mixed_types'].append(members[len(members) // 2])
pools['linked_no_location'] = [r for r in rows if r.get('town') and r['relatedCallId'] and not r['incidentId']]
pools['busy'] = [r for r in rows if r.get('town') and r['isIncident']]


def stable(value):
    return hashlib.sha256(value.encode()).hexdigest()


order = ['police_and_fire', 'mixed_types', 'linked_no_location', 'same_point', 'busy']
for kind in order:
    pools[kind].sort(key=lambda r: stable(r['id']))
picked, used = [], set()
while len(picked) < args.count and any(pools.values()):
    for kind in order:
        while pools[kind] and len(picked) < args.count:
            seed = pools[kind].pop(0)
            traffic, at = by_town[seed['town']], seed['position']
            window = traffic[max(0, at - args.calls // 3):][:args.calls]
            # A quiet channel: keep only the calls near the one that was picked.
            window = [r for r in window if abs((r['at'] - seed['at']).total_seconds()) <= 2700]
            if len(window) < 5 or used & {r['id'] for r in window}:
                continue
            used |= {r['id'] for r in window}
            picked.append((kind, window))
            break

holdout = {w[0]['id'] for _, w in sorted(picked, key=lambda p: stable('holdout' + p[1][0]['id']))[:args.holdout]}
cases, review = [], ['# Grouping review (contains transcripts; keep local)\n']
for number, (kind, window) in enumerate(picked, 1):
    split = 'holdout' if window[0]['id'] in holdout else 'development'
    cases.append({'name': f'{number:02d}', 'kind': kind, 'split': split, 'reviewed': False,
                  'calls': [r['id'] for r in window], 'events': [None] * len(window)})
    review.append(f'## {number:02d} {window[0]["town"]} ({kind}, {split})\n')
    for index, r in enumerate(window):
        review.append(f'{index}. {r["timestamp"][5:19]} {r["alphaTag"]} [{r["callType"] or "-"}]: ' + ' '.join(r['transcription'].split()))
    review.append('')
Path(args.draft).write_text(json.dumps(cases, indent=1) + '\n')
review_path = Path(args.draft).with_suffix('.review.md')
review_path.write_text('\n'.join(review) + '\n')
print(f'{len(cases)} stretches, {sum(len(c["calls"]) for c in cases)} calls. Labels: {args.draft}  Transcripts: {review_path}')
