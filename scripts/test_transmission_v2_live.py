#!/usr/bin/env python3
"""Exercise /v2/transmission with the real model: python3 scripts/test_transmission_v2_live.py [base URL]."""
import json
import sys
import urllib.request

base = sys.argv[1] if len(sys.argv) > 1 else 'http://127.0.0.1:8099'


def call(text, timestamp, alias, radio, **extra):
    return {'text': text, 'timestamp': timestamp, 'sourceId': radio, 'sourceAlias': alias, 'talkgroupId': 3, **extra}


def extract(current, history, service='fire'):
    body = {'transmission': current, 'history': history, 'service': service}
    request = urllib.request.Request(base.rstrip('/') + '/v2/transmission', data=json.dumps(body).encode(),
                                     headers={'Content-Type': 'application/json'})
    with urllib.request.urlopen(request, timeout=300) as response:
        result = json.load(response)
    print(current['text'], json.dumps(result), flush=True)
    return result


dispatch = call('Fire alarm to Engine 1, activated smoke detector at 16 Shepherd Ave.', '2026-11-28T14:01:00Z',
                'Dispatch', 1, id='log_dispatch', callType='alarm')
chatter = call('Engine 1, copy.', '2026-11-28T14:01:20Z', 'Engine 1', 1201, id='log_ack')

result = extract(call('Engine 1 on scene, nothing showing.', '2026-11-28T14:05:00Z', 'Engine 1', 1201),
                 [dispatch, chatter])
assert result['callType'] == 'alarm' and result['incidentStatus'] == 'on_scene', result
assert result['relatedCallId'] == 'log_dispatch' and result['locationSource'] == 'history', result
assert result['location']['houseNumber'] == '16' and 'Shepherd' in result['location']['street']
assert 'Shepherd' in result['summary']

assert extract(call('Copy.', '2026-11-28T14:05:10Z', 'Dispatch', 1), [dispatch]) == {}

result = extract(call('Fire alarm to Rescue 3, patient having chest pain at 42 Main Street.',
                      '2026-11-28T14:06:00Z', 'Dispatch', 1), [dispatch])
assert result['callType'] == 'medical' and result['locationSource'] == 'transmission', result
assert result['location']['houseNumber'] == '42' and result['relatedCallId'] is None, result

result = extract(call('Ladder 2, out of quarters, en route to the hospital for a lift assist.',
                      '2026-11-28T14:07:00Z', 'Ladder 2', 1302), [dispatch])
assert result == {} or (result['relatedCallId'] is None and result['locationSource'] != 'history'), result
# Not modeled on the prompt's example: a police domestic, a different unit, an unrelated call in between.
domestic = call('Car 12, respond to 88 Lawrence Road for a domestic, caller reports yelling.', '2026-11-28T15:00:00Z',
                'Dispatch', 1, id='log_domestic', callType='domestic_disturbance')
other = call('Car 7, traffic stop, Route 28 and Main Street, Mass plate 4-Adam-Paul.', '2026-11-28T15:02:00Z',
             'Car 7', 1107, id='log_stop', callType='traffic_stop')
result = extract(call('12 out at the house, two parties separated.', '2026-11-28T15:06:00Z', 'Car 12', 1112),
                 [domestic, other], 'police')
assert result['callType'] == 'domestic_disturbance' and result['relatedCallId'] == 'log_domestic', result
assert result['locationSource'] == 'history' and result['location']['houseNumber'] == '88', result
# A busy police channel: a stop, then unrelated chatter and a new call. None may link to the stop.
stop = call('Car 22, traffic stop, parking lot of the Home Depot, New Hampshire plate Adam, Tom, 4-4-1.',
            '2026-11-28T16:00:00Z', 'Car 22', 1222, id='log_busy_stop', callType='traffic_stop',
            summary='Traffic stop at the Home Depot.')
later = [stop]
for text, minute in [('Cell 318.', 5), ("Copy, that's all we needed.", 6), ('1-7-5, you can clear. Copy.', 7)]:
    current = call(text, f'2026-11-28T16:0{minute}:00Z', 'Dispatch', 1)
    result = extract(current, later, 'police')
    assert result == {} or (result['relatedCallId'] is None and 'Home Depot' not in result['summary']), result
    later.append(current | {'id': f'log_busy_{minute}'})
result = extract(call('Can you head over to the Motel 6 for a man banging on doors on the second floor? Copy.',
                      '2026-11-28T16:08:00Z', 'Dispatch', 1), later, 'police')
assert result.get('relatedCallId') is None and 'Home Depot' not in result.get('summary', ''), result
assert result.get('callType') in ('disturbance', 'suspicious_activity', 'other'), result
print('PASS: real-model follow-up inheritance, chatter with history, spoken location precedence, unrelated history')
