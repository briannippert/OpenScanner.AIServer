#!/usr/bin/env python3
"""Evaluate a labeled sample from a support DB, without modifying the DB.

Usage:
  python3 eval/evaluate_transmissions.py DATABASE BASE_URL REPORT.json
      Single transmissions through /transmission (eval/cases/transmission_support_cases.json).
  python3 eval/evaluate_transmissions.py --v2 DATABASE BASE_URL REPORT.json
      Call sequences through /v2/transmission (eval/cases/transmission_sequence_cases.json).

The report contains transmission text; keep it local to the support investigation.
Labels are manually reviewed expectations, not database ground truth.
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
from eval_common import Calls, open_db, print_category_scores, service_hint, ungrounded, v2_request  # noqa: E402

ROOT = Path(__file__).resolve().parents[1]
parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
parser.add_argument('database')
parser.add_argument('base')
parser.add_argument('report')
parser.add_argument('--v2', action='store_true', help='evaluate call sequences through /v2/transmission')
parser.add_argument('--cases', help='labels file (default: the eval/cases/ file for the chosen mode)')
parser.add_argument('--include-drafts', action='store_true', help='also score cases not yet marked reviewed')
parser.add_argument('--transcripts', help='JSON {transmission id: text} replacing stored transcripts')
parser.add_argument('--timeout', type=float, default=300, help='seconds per request (default 300)')
parser.add_argument('--default-city')
parser.add_argument('--default-state')
args = parser.parse_args()

calls = Calls(open_db(args.database), json.loads(Path(args.transcripts).read_text()) if args.transcripts else None)


def post(route, body):
    request = urllib.request.Request(args.base.rstrip('/') + route, data=json.dumps(body).encode(),
                                     headers={'Content-Type': 'application/json'})
    started = time.monotonic()
    try:
        with urllib.request.urlopen(request, timeout=args.timeout) as response:
            return json.load(response), time.monotonic() - started
    except urllib.error.HTTPError as error:
        return {'httpStatus': error.code, 'error': error.read().decode()}, time.monotonic() - started
    except (TimeoutError, urllib.error.URLError) as error:
        # A slow configuration fails the case instead of ending the whole run.
        return {'httpStatus': None, 'error': f'request failed: {error}'}, time.monotonic() - started


def shape_ok(result, extra=()):
    """Structural check against the documented response (full JSON Schemas are in schemas/)."""
    if result == {}:
        return True
    keys = {'callType', 'service', 'summary', 'incidentStatus', 'location', *extra}
    return (set(result) == keys and isinstance(result.get('summary'), str) and result['summary'].strip() != ''
            and isinstance(result.get('location'), dict))


def summarize(results, metrics):
    print()
    for split in ['development', 'holdout']:
        subset = [r for r in results if r.get('split') == split]
        if not subset:
            continue
        print(f'{split}: {sum(r["passed"] for r in subset)}/{len(subset)} cases passed')
        for metric in metrics:
            scored = [r['checks'][metric] for r in subset if metric in r['checks']]
            if scored:
                print(f'  {metric:<16} {sum(scored)}/{len(scored)}')
    latencies = sorted(r['seconds'] for r in results)
    if latencies:
        p95 = latencies[min(len(latencies) - 1, int(round(0.95 * (len(latencies) - 1))))]
        print(f'latency: p50 {statistics.median(latencies):.1f}s, p95 {p95:.1f}s')


def load_cases(default_name):
    path = Path(args.cases) if args.cases else ROOT / 'eval' / 'cases' / default_name
    cases = json.loads(path.read_text())
    if args.v2 and not args.include_drafts:
        drafts = sum(1 for c in cases if not c.get('reviewed'))
        cases = [c for c in cases if c.get('reviewed')]
        if drafts:
            print(f'Skipping {drafts} unreviewed case(s); pass --include-drafts to score them.')
    if not cases:
        sys.exit(f'No cases to evaluate in {path}. Build them with eval/build_sequence_cases.py.')
    return cases


results = []
if not args.v2:
    for case in load_cases('transmission_support_cases.json'):
        call = calls.get(case['id'])
        text = call['transcription']
        # The original sample's channels: Salem Fire, otherwise police.
        service = case.get('service') or ('fire' if call['alphaTag'] == 'Salem Fire' else 'police')
        result, seconds = post('/transmission', {'text': text, 'service': service})
        checks = {'chatter': (result == {}) == (case['callType'] is None), 'shape': shape_ok(result)}
        if case['callType'] is not None:
            checks['callType'] = result.get('callType') == case['callType'] and result.get('service') == service
            checks['grounded'] = not ungrounded(result.get('summary'), [text])
        if 'location' in case:
            checks['location'] = all(result.get('location', {}).get(k) == v for k, v in case['location'].items())
        # Grounding is reported, not required, for the original classification sample.
        passed = all(v for k, v in checks.items() if k != 'grounded')
        results.append(case | {'text': text, 'result': result, 'checks': checks, 'passed': passed, 'seconds': seconds})
        Path(args.report).write_text(json.dumps(results, indent=2) + '\n')
        print('PASS' if passed else 'FAIL', case['id'], 'expected', case['callType'],
              'actual', result.get('callType'), flush=True)
    summarize(results, ['chatter', 'callType', 'location', 'grounded', 'shape'])
else:
    for case in load_cases('transmission_sequence_cases.json'):
        current = calls.get(case['current'])
        service = case.get('service') or service_hint(current['alphaTag'], current['description'])
        body = v2_request(calls, case['current'], case['history'], service, args.default_city, args.default_state)
        result, seconds = post('/v2/transmission', body)
        expected = case.get('callType')
        # Labels may be one value, a list of accepted values (None in it accepts chatter), or "any".
        chatter_ok = expected is None or expected == 'any' or (isinstance(expected, list) and None in expected)
        incident_ok = expected is not None and expected != [None]
        failed_request = 'httpStatus' in result
        is_incident = bool(result) and not failed_request
        checks = {'chatter': not failed_request and (chatter_ok if result == {} else incident_ok),
                  'shape': shape_ok(result, ('relatedCallId', 'locationSource'))}
        missing = []
        if is_incident and incident_ok:
            for metric, label in (('callType', expected), ('relatedCallId', case.get('relatedCallId')),
                                  ('locationSource', case.get('locationSource'))):
                if label != 'any':
                    checks[metric] = result.get(metric) in label if isinstance(label, list) else result.get(metric) == label
            if case.get('location'):
                checks['location'] = all(result['location'].get(k) is None if v is None else
                                         (result['location'].get(k) or '').lower() == v.lower()
                                         for k, v in case['location'].items())
            summary = (result.get('summary') or '')
            if case.get('summaryMustMention') or case.get('summaryMustNotMention'):
                checks['mentions'] = (all(m.lower() in summary.lower() for m in case.get('summaryMustMention', [])) and
                                      not any(m.lower() in summary.lower() for m in case.get('summaryMustNotMention', [])))
        elif not chatter_ok:
            checks['callType'] = False
        if is_incident:
            # Every reported incident is checked, including chatter the model wrongly turned into one.
            related = next((h for h in body['history'] if h['id'] == result.get('relatedCallId')), None)
            sources = [body['transmission']['text'], related and related['text'],
                       *(h.get('sourceAlias') for h in body['history']), body['transmission'].get('sourceAlias')]
            missing = ungrounded(result.get('summary'), sources)
            checks['grounded'] = not missing
        passed = all(checks.values())
        results.append(case | {'request': body, 'result': result, 'checks': checks, 'passed': passed,
                               'seconds': seconds, 'ungrounded': missing})
        Path(args.report).write_text(json.dumps(results, indent=2) + '\n')
        failed = [k for k, v in checks.items() if not v]
        print('PASS' if passed else 'FAIL', case['current'], case.get('kind', ''),
              '' if passed else 'failed: ' + ', '.join(failed), flush=True)
    summarize(results, ['chatter', 'callType', 'relatedCallId', 'locationSource', 'location',
                        'grounded', 'mentions', 'shape'])

# Requests that failed have no answer to score.
for split in ['development', 'holdout']:
    answered = [(r['callType'], r['result'].get('callType')) for r in results
                if r.get('split') == split and 'httpStatus' not in r['result']]
    if answered:
        print(f'\n{split} by category:')
        print_category_scores(answered)
passed = sum(r['passed'] for r in results)
print(f'{passed}/{len(results)} manually labeled cases passed')
sys.exit(0 if passed == len(results) else 1)
