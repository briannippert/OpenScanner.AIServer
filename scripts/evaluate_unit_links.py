#!/usr/bin/env python3
"""Measure how follow-up links line up with field-unit radios, from an OpenScanner server's API.

Usage:
  python3 scripts/evaluate_unit_links.py https://pi5 [--days 7] [--save calls.json] [--insecure]
  python3 scripts/evaluate_unit_links.py --load calls.json

Reads /api/transmissions (paged) and /api/aliases, never writes. For each channel it reports the
radios that act as dispatch consoles over the whole sample (heard alongside many different
radios, or aliased as dispatch), then for the stored analyses:

  linked             calls OpenScanner linked to an earlier call (relatedCallId)
    shared_radio     ... where both calls have a field radio in common
    disjoint_radio   ... where both have field radios and none is shared (often a wrong link)
  unlinked_shared    incident calls with no link although an analyzed incident call on the channel
                     in the previous 15 minutes had one of their field radios (often a missed link)

Run it before and after a server change, on data analyzed by each version. --save keeps the raw
calls, which contain transcripts: keep that file local.
"""
import argparse
import collections
from datetime import datetime, timedelta, timezone
import json
import re
import ssl
import sys
import urllib.parse
import urllib.request

CONSOLE_ALIAS = re.compile(r'\b(dispatch(er)?|console|fire\s*alarm|communications|comm\s*center|ecc|repeater)\b', re.I)
WINDOW = timedelta(minutes=15)

parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
parser.add_argument('base', nargs='?', help='OpenScanner base URL, e.g. https://pi5')
parser.add_argument('--days', type=float, default=7, help='how far back to read (default 7)')
parser.add_argument('--save', help='write the fetched calls and aliases to this JSON file')
parser.add_argument('--load', help='read calls and aliases saved with --save instead of fetching')
parser.add_argument('--insecure', action='store_true', help='accept a self-signed certificate')
parser.add_argument('--examples', type=int, default=0, help='print this many examples of each kind')
args = parser.parse_args()
if not args.base and not args.load:
    parser.error('give a base URL or --load')


def fetch(path):
    context = ssl._create_unverified_context() if args.insecure else None
    with urllib.request.urlopen(args.base.rstrip('/') + path, context=context, timeout=120) as response:
        return json.load(response)


def parse_time(value):
    parsed = datetime.fromisoformat(value.replace('Z', '+00:00'))
    return parsed if parsed.tzinfo else parsed.replace(tzinfo=timezone.utc)


if args.load:
    with open(args.load) as f:
        saved = json.load(f)
    calls, aliases = saved['calls'], saved['aliases']
else:
    since = datetime.now(timezone.utc) - timedelta(days=args.days)
    calls, cursor = [], None
    while True:
        page = fetch('/api/transmissions?limit=500' + ('&cursor=' + urllib.parse.quote(cursor) if cursor else ''))
        calls += page.get('items') or []
        cursor = page.get('nextCursor')
        if not cursor or not calls or parse_time(calls[-1]['timestamp']) < since:
            break
    calls = [c for c in calls if parse_time(c['timestamp']) >= since]
    aliases = fetch('/api/aliases')
    if args.save:
        with open(args.save, 'w') as f:
            json.dump({'calls': calls, 'aliases': aliases}, f)

names = {(a['alphaTag'], a['frequency'], a['value']): a['name'] for a in aliases if a.get('kind') == 'SRC'}


def heard(call):
    ids = [int(p) for p in re.split(r'\s*(?:→|->|>|,)\s*', call.get('speakerChain') or '') if p.strip().isdigit()]
    if call.get('sourceID') is not None:
        ids.append(call['sourceID'])
    return ids


channels = collections.defaultdict(list)
for call in calls:
    if (call.get('transcription') or '').strip():
        call['_t'] = parse_time(call['timestamp'])
        channels[(call['alphaTag'], call['frequency'])].append(call)

totals = collections.Counter()
examples = collections.defaultdict(list)
by_id = {c['id']: c for c in calls}
for (tag, freq), chan in sorted(channels.items(), key=lambda kv: str(kv[0])):
    chan.sort(key=lambda c: c['_t'])
    partners = collections.defaultdict(set)
    for call in chan:
        ids = set(heard(call))
        for i in ids:
            partners[i] |= ids - {i}
    distinct = len(partners) or 1
    consoles = {i for i in partners if len(partners[i]) >= 0.45 * distinct or
                CONSOLE_ALIAS.search(names.get((tag, freq, i)) or '')}

    def units(call):
        return set(heard(call)) - consoles

    counts = collections.Counter()
    for k, call in enumerate(chan):
        insight = call.get('insight')
        if not insight or not insight.get('isIncident'):
            continue
        counts['incidents'] += 1
        mine = units(call)
        related = by_id.get(insight.get('relatedCallId') or '')
        if insight.get('relatedCallId'):
            counts['linked'] += 1
            theirs = units(related) if related else set()
            if mine & theirs:
                counts['shared_radio'] += 1
            elif mine and theirs:
                counts['disjoint_radio'] += 1
                examples['disjoint_radio'].append((related, call))
            continue
        for earlier in reversed(chan[:k]):
            if call['_t'] - earlier['_t'] > WINDOW:
                break
            if earlier.get('insight') and mine & units(earlier):
                counts['unlinked_shared'] += 1
                examples['unlinked_shared'].append((earlier, call))
                break
    totals.update(counts)
    label = ', '.join(f'{i} ({names.get((tag, freq, i))})' if names.get((tag, freq, i)) else str(i) for i in sorted(consoles))
    print(f'{tag} {freq}: consoles [{label}] ' + ' '.join(f'{k}={v}' for k, v in counts.items()))

print('TOTAL ' + ' '.join(f'{k}={v}' for k, v in totals.items()))
for kind, pairs in examples.items():
    for earlier, call in pairs[:args.examples]:
        print(f'\n[{kind}]')
        for c in (earlier, call):
            print(f"  {c['timestamp'][:19]} [{c.get('speakerChain') or c.get('sourceID')}] "
                  f"{c['insight'].get('callType')}: {(c.get('transcription') or '')[:160]}")
sys.exit(0)
