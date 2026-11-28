#!/usr/bin/env python3
"""Evaluate /v2/incident/summary on incidents taken from reviewed sequence labels.

Usage: python3 scripts/evaluate_incidents.py DATABASE BASE_URL REPORT.json --sequences LABELS.json
           [--transcripts TEXTS.json]

An incident is a labeled follow-up plus the history calls its relatedCallId label names;
chains that share a call are merged. Its expected facts are the follow-ups'
summaryMustMention / summaryMustNotMention lists. Requests carry what OpenScanner stores for
each call: transcript, time, radio aliases, and the stored callType, summary, incidentStatus
and address. The DB is opened read-only; the report contains transcripts, so keep it local.
"""
import argparse
import json
from pathlib import Path
import statistics
import sys
import time
import urllib.error
import urllib.request

sys.path.insert(0, str(Path(__file__).resolve().parent))
from eval_common import Calls, iso, open_db, service_hint  # noqa: E402


def incidents_from_sequences(labels):
    """Merge each labeled follow-up with the calls it continues into incident cases."""
    groups = []
    for case in labels:
        if not case.get('reviewed'):
            continue
        call_type, related = case.get('callType'), case.get('relatedCallId')
        if call_type in (None, [None]) or related in (None, 'any'):
            continue
        ids = {case['current']} | ({related} if isinstance(related, str) else set(related))
        ids &= set(case['history']) | {case['current']}
        group = {'calls': ids, 'mention': set(case.get('summaryMustMention', [])),
                 'notMention': set(case.get('summaryMustNotMention', [])), 'holdout': case.get('split') == 'holdout',
                 'service': case.get('service'), 'notes': [case.get('note', '')],
                 'callTypes': set(call_type if isinstance(call_type, list) else [call_type]) - {None, 'any'}}
        for other in [g for g in groups if g['calls'] & ids]:
            groups.remove(other)
            group['calls'] |= other['calls']
            group['mention'] |= other['mention']
            group['notMention'] |= other['notMention']
            group['holdout'] |= other['holdout']
            group['callTypes'] |= other['callTypes']
            group['notes'] += other['notes']
        groups.append(group)
    return [{'calls': sorted(g['calls']), 'split': 'holdout' if g['holdout'] else 'development', 'service': g['service'],
             'callTypes': sorted(g['callTypes']), 'summaryMustMention': sorted(g['mention']), 'summaryMustNotMention': sorted(g['notMention']),
             'notes': [n for n in g['notes'] if n]} for g in groups]


def request_body(calls, case):
    items = []
    for call_id in case['calls']:
        call = calls.get(call_id)
        names = calls.aliases(call)
        insight = calls.insight(call_id)
        item = {'id': call_id, 'text': (call['transcription'] or '').strip()[:2000], 'timestamp': iso(call['timestamp']),
                'sourceId': call['sourceID'], 'sourceAlias': names.get(('SRC', call['sourceID'])),
                'talkgroupId': call['targetID'], 'talkgroupAlias': names.get(('TG', call['targetID']))}
        for key in ('callType', 'incidentStatus', 'address'):
            if insight.get(key):
                item[key] = insight[key]
        if insight.get('summary'):
            item['summary'] = insight['summary'][:500]
        items.append({k: v for k, v in item.items() if v is not None})
    service = case.get('service') or service_hint(calls.get(case['calls'][0])['alphaTag'], None)
    return {'calls': items, 'service': service}


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument('database')
    parser.add_argument('base')
    parser.add_argument('report')
    parser.add_argument('--sequences', required=True, help='reviewed /v2/transmission sequence labels')
    parser.add_argument('--transcripts', help='JSON {transmission id: text} replacing stored transcripts')
    parser.add_argument('--timeout', type=float, default=300)
    args = parser.parse_args()

    calls = Calls(open_db(args.database), json.loads(Path(args.transcripts).read_text()) if args.transcripts else None)
    cases = incidents_from_sequences(json.loads(Path(args.sequences).read_text()))
    if not cases:
        sys.exit('No reviewed follow-up with a relatedCallId label to build incidents from.')
    rows = []
    for case in cases:
        body = request_body(calls, case)
        started = time.monotonic()
        req = urllib.request.Request(args.base.rstrip('/') + '/v2/incident/summary', data=json.dumps(body).encode(),
                                     headers={'Content-Type': 'application/json'})
        try:
            with urllib.request.urlopen(req, timeout=args.timeout) as response:
                result = json.load(response)
        except urllib.error.HTTPError as error:
            result = {'httpStatus': error.code, 'error': error.read().decode()}
        except (TimeoutError, urllib.error.URLError) as error:
            result = {'httpStatus': None, 'error': f'request failed: {error}'}
        seconds = time.monotonic() - started
        text = f"{result.get('headline', '')} {result.get('summary', '')}".lower()
        expected_status = next((c['incidentStatus'] for c in reversed(body['calls']) if c.get('incidentStatus')), None)
        checks = {'ok': 'httpStatus' not in result}
        if checks['ok']:
            checks['mentions'] = (all(m.lower() in text for m in case['summaryMustMention']) and
                                  not any(m.lower() in text for m in case['summaryMustNotMention']))
            checks['status'] = result['status'] == expected_status
            if case['callTypes']:
                checks['callType'] = result['callType'] in case['callTypes']
            checks['timelineIds'] = all(t['callId'] in case['calls'] for t in result['timeline'])
        rows.append(case | {'request': body, 'result': result, 'checks': checks, 'passed': all(checks.values()),
                            'seconds': seconds})
        Path(args.report).write_text(json.dumps(rows, indent=2) + '\n')
        print('PASS' if rows[-1]['passed'] else 'FAIL', len(case['calls']), 'calls |', result.get('headline') or result.get('error'),
              '| omitted', result.get('omitted'), flush=True)

    done = [r for r in rows if r['checks']['ok']]
    print(f'\n{sum(r["passed"] for r in rows)}/{len(rows)} incidents passed ({sum(len(r["calls"]) for r in rows)} calls)')
    for metric in ('ok', 'callType', 'mentions', 'status', 'timelineIds'):
        scored = [r['checks'][metric] for r in rows if metric in r['checks']]
        print(f'  {metric:<12} {sum(scored)}/{len(scored)}')
    if done:
        print(f'  nothing omitted: {sum(r["result"]["omitted"] == 0 for r in done)}/{len(done)}, '
              f'omitted per incident: {statistics.mean(r["result"]["omitted"] for r in done):.2f}')
        print(f'  timeline entries per call: {statistics.mean(len(r["result"]["timeline"]) / len(r["calls"]) for r in done):.2f}')
    seconds = sorted(r['seconds'] for r in rows)
    print(f'latency: p50 {statistics.median(seconds):.1f}s, max {seconds[-1]:.1f}s')
    sys.exit(0 if all(r['passed'] for r in rows) else 1)


if __name__ == '__main__':
    main()
