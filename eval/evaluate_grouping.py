#!/usr/bin/env python3
"""Replay stretches of radio traffic and score which calls end up in one incident.

Usage:
  python3 eval/evaluate_grouping.py DATABASE CASES.json --stored
      Score the incidents already stored in the database.
  python3 eval/evaluate_grouping.py DATABASE CASES.json --from-db
      Group the stored answers again with each set of rules. Uses no model, so it is safe to run
      while the machine is serving live calls; --base is not, since they share one model.
  python3 eval/evaluate_grouping.py DATABASE CASES.json --base URL --report REPORT.json
      Send every call to /v2/transmission in order, then group the answers.
  python3 eval/evaluate_grouping.py DATABASE CASES.json --from-report REPORT.json
      Group the answers of an earlier replay again, without the model.

--rules current is the grouping OpenScanner had before incidents without a location; "new" is the
grouping it has now (IncidentAnalysisService and IncidentGrouping; keep grouping_rules.py in step).
Two calls labeled with the same event should share an incident; two labeled with different events
should not. Calls labeled null (chatter) or "?" (unclear) are not scored. The report holds
transcripts, so keep it local.
"""
import argparse
from datetime import timedelta
from itertools import combinations
import json
from pathlib import Path
import statistics
import sys
import time
import urllib.error
import urllib.request

sys.path.insert(0, str(Path(__file__).resolve().parent))
from eval_common import Calls, open_db, parse_time, service_hint, town, unit_history, v2_request  # noqa: E402
from grouping_rules import RULES  # noqa: E402


def score(cases, incident_of):
    """Wrong merges and splits over the labeled call pairs of each case."""
    total = {'same': 0, 'split': 0, 'different': 0, 'merged': 0}
    wrong = []
    for case in cases:
        labeled = [(i, e) for i, e in zip(case['calls'], case['events']) if e not in (None, '?')]
        for (a, ea), (b, eb) in combinations(labeled, 2):
            ia, ib = incident_of.get(a), incident_of.get(b)
            together = ia is not None and ia == ib
            total['same' if ea == eb else 'different'] += 1
            if ea == eb and not together:
                total['split'] += 1
            elif ea != eb and together:
                total['merged'] += 1
                wrong.append((case['name'], case['calls'].index(a), case['calls'].index(b)))
    return total, wrong


def show(cases, incident_of, details):
    for split in ('development', 'holdout'):
        subset = [c for c in cases if c['split'] == split]
        if not subset:
            continue
        t, wrong = score(subset, incident_of)
        found = t['same'] - t['split']
        print(f'{split:<12} same event kept together {found}/{t["same"]}   different events merged {t["merged"]}/{t["different"]}')
        if details and wrong and split == 'development':
            print('  merged: ' + ', '.join(f'{n}:{a}+{b}' for n, a, b in wrong))


def lead_in(calls, case):
    """The town's calls in the hour before a stretch, whose incidents its calls may join."""
    first = calls.get(case['calls'][0])
    at = parse_time(first['timestamp'])
    rows = calls.db.execute('SELECT id, alphaTag FROM transmissions WHERE timestamp >= ? AND timestamp < ? ORDER BY timestamp',
                            ((at - timedelta(minutes=60)).strftime('%Y-%m-%dT%H:%M:%S'), first['timestamp']))
    return [r['id'] for r in rows if town(r['alphaTag']) == town(first['alphaTag'])]


def replay(calls, cases, base, report, timeout):
    results = {}
    for case in cases:
        for call_id in case['calls']:
            call = calls.get(call_id)
            if len((call['transcription'] or '').split()) < 2:
                continue
            service = service_hint(call['alphaTag'], call['description'])
            body = v2_request(calls, call_id, unit_history(calls, call), service)
            # Calls replayed earlier in the stretch use their new answer, not the stored one.
            request = urllib.request.Request(base.rstrip('/') + '/v2/transmission', data=json.dumps(body).encode(),
                                             headers={'Content-Type': 'application/json'})
            started = time.monotonic()
            try:
                with urllib.request.urlopen(request, timeout=timeout) as response:
                    result = json.load(response)
            except (urllib.error.HTTPError, urllib.error.URLError, TimeoutError) as error:
                result = {'error': str(error)}
            results[call_id] = {'result': result, 'seconds': time.monotonic() - started}
            calls.replayed[call_id] = insight_of(result, service)
            RULES['new'](calls, call, calls.replayed)
        Path(report).write_text(json.dumps(results, indent=1) + '\n')
        print(f'replayed {case["name"]}', flush=True)
    return results


def insight_of(result, service):
    """What OpenScanner stores for an answer; {} is routine chatter."""
    if not result or 'error' in result:
        return {'isIncident': 0}
    location = result.get('location') or {}
    geocode = location.get('geocode') or {}
    return {'isIncident': 1, 'callType': result.get('callType'), 'service': result.get('service') or service,
            'summary': result.get('summary'), 'incidentStatus': result.get('incidentStatus'),
            'address': location.get('address'), 'placeName': location.get('placeName'),
            'matchedAddress': geocode.get('matchedAddress'),
            'lat': geocode.get('latitude'), 'lon': geocode.get('longitude'),
            'relatedCallId': result.get('relatedCallId'), 'incidentId': None}


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument('database')
    parser.add_argument('cases')
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument('--stored', action='store_true')
    mode.add_argument('--from-db', action='store_true')
    mode.add_argument('--base')
    mode.add_argument('--from-report')
    parser.add_argument('--report')
    parser.add_argument('--rules', choices=sorted(RULES), help='default: both')
    parser.add_argument('--include-drafts', action='store_true', help='also score cases not yet marked reviewed')
    parser.add_argument('--details', action='store_true', help='list the wrongly merged development pairs')
    parser.add_argument('--timeout', type=float, default=300)
    args = parser.parse_args()
    if args.base and not args.report:
        parser.error('--base needs --report')
    cases = [c for c in json.loads(Path(args.cases).read_text()) if args.include_drafts or c.get('reviewed')]
    if not cases:
        sys.exit('No reviewed cases; pass --include-drafts to score drafts.')
    calls = Calls(open_db(args.database))
    if args.stored:
        show(cases, {i: calls.insight(i).get('incidentId') for c in cases for i in c['calls']}, args.details)
        return
    if args.from_db:
        for name in [args.rules] if args.rules else sorted(RULES):
            insights = {}
            for case in cases:
                for call_id in lead_in(calls, case) + case['calls']:
                    insights[call_id] = {**(calls.insight(call_id) or {'isIncident': 0}), 'incidentId': None}
                    RULES[name](calls, calls.get(call_id), insights)
            print(f'\n{name} rules, stored answers')
            show(cases, {i: v.get('incidentId') for i, v in insights.items()}, args.details)
        return
    results = (replay(calls, cases, args.base, args.report, args.timeout) if args.base
               else json.loads(Path(args.from_report).read_text()))
    for name in [args.rules] if args.rules else sorted(RULES):
        insights = {}
        for case in cases:
            for call_id in case['calls']:
                if call_id in results:
                    call = calls.get(call_id)
                    insights[call_id] = insight_of(results[call_id]['result'], service_hint(call['alphaTag'], call['description']))
                    RULES[name](calls, call, insights)
        print(f'\n{name} rules')
        show(cases, {i: v.get('incidentId') for i, v in insights.items()}, args.details)
    seconds = sorted(r['seconds'] for r in results.values())
    failed = sum('error' in r['result'] for r in results.values())
    print(f'\n{len(seconds)} calls, {failed} failed, p50 {statistics.median(seconds):.1f}s, '
          f'p95 {seconds[int(0.95 * (len(seconds) - 1))]:.1f}s')


if __name__ == '__main__':
    main()
