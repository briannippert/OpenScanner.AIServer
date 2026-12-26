"""OpenScanner's incident grouping, mirrored for evaluate_grouping.py.

Mirrors IncidentAnalysisService.AnalyzeAsync, IncidentGrouping and IncidentEvents in OpenScanner.
Each rule takes the calls, the new call's row and the insights so far (by transmission id, the
new call's included) and sets incidentId.
"""
from datetime import timedelta
import math
import re

from eval_common import parse_time

RADIUS_METERS = 100
NEARBY = timedelta(minutes=15)
SAME_ADDRESS = timedelta(minutes=60)


def distance(a, b):
    la1, lo1, la2, lo2 = map(math.radians, (a['lat'], a['lon'], b['lat'], b['lon']))
    h = math.sin((la2 - la1) / 2) ** 2 + math.cos(la1) * math.cos(la2) * math.sin((lo2 - lo1) / 2) ** 2
    return 2 * 6371000 * math.asin(math.sqrt(h))


_SUFFIX = {'street': 'st', 'road': 'rd', 'avenue': 'ave', 'drive': 'dr', 'lane': 'ln', 'court': 'ct', 'circle': 'cir',
           'boulevard': 'blvd', 'place': 'pl', 'terrace': 'ter', 'north': 'n', 'south': 's', 'east': 'e', 'west': 'w'}


def address_key(address):
    """ "16 Shepherd Avenue, Salem, NH" -> "16 shepherd ave"; None without a house number."""
    words = re.findall(r'[a-z0-9]+', (address or '').split(',')[0].lower().replace("'", ''))
    return ' '.join(_SUFFIX.get(w, w) for w in words) if len(words) > 1 and words[0].isdigit() else None


def names_street(key):
    """Whether a key says where a call is on any channel. "93 South" is the highway: calls there can be miles apart."""
    return any(w not in ('n', 's', 'e', 'w', 'northbound', 'southbound', 'eastbound', 'westbound') for w in key.split()[1:])


def names_command(text, address):
    """Whether a call names the command on an address's street: "Henry Street Command" for 11 Henry Street."""
    words = [[_SUFFIX.get(w, w) for w in re.findall(r'[a-z0-9]+', (t or '').lower().replace("'", ''))]
             for t in (text, (address or '').split(',')[0])]
    said, street = words
    while street and street[0][0].isdigit():
        street = street[1:]
    n = len(street)
    return n > 1 and any(said[i:i + n] == street and said[i + n] == 'command' and (i == 0 or said[i - 1] not in ('n', 's', 'e', 'w'))
                         for i in range(len(said) - n))


def gives_other_number(call, mine, other):
    a = address_key(mine.get('address'))
    b = address_key(other.get('matchedAddress')) or address_key(other.get('address'))
    if not a or not b:
        return False
    (number, street), (other_number, other_street) = a.split(' ', 1), b.split(' ', 1)
    return street == other_street and number != other_number and number in re.findall(r'[a-z0-9]+', call['transcription'].lower())


EVENTS = {
    'medical': r"medical|medic|emd|sick|unconscious|unresponsive|breathing|chest pain|cardiac|cpr|overdose|seizure|stroke|"
               r"fall|fell|fallen|injur\w*|bleeding|cutting|suicid\w*|patient|mental|detox|scratched|bitten|lift assist",
    'crash': r"accidents?|crash|collision|mva|mvc|rollover|airbags?|pedestrians?|into a (?:pole|tree|house|building)",
    'fire': r"smoke|burning|flames|explosion|transformer|wires?|on fire|(?:house|structure|brush|vehicle|working) fire|"
            r"gas|odor|alarms? (?:sounding|activation|going off)",
    'violence': r"domestic|assault\w*|fight\w*|disagreement|argument|stabb\w*|shot|shooting|attack\w*|weapon|knife",
}
EVENTS = {k: re.compile(rf'\b(?:{v})\b', re.I) for k, v in EVENTS.items()}
TYPE_EVENTS = {'medical': 'medical', 'rescue': 'medical', 'public_assistance': 'medical', 'welfare_check': 'medical',
               'traffic_collision': 'crash', 'fire': 'fire', 'alarm': 'fire', 'hazard': 'fire',
               'assault': 'violence', 'domestic_disturbance': 'violence', 'disturbance': 'violence'}
# One service speaking of the other at the scene.
POLICE_NAMES_FIRE = re.compile(r"\b(?:(?:with|assist(?:ing)?|for) (?:the )?fire|fire (?:is|department|still|medical|requesting|en route|responding)|"
                               r"ambulance|rescue|ems)\b", re.I)
FIRE_NAMES_POLICE = re.compile(r"\b(?:pd|police|officers?)\b", re.I)


def events(text, call_type):
    found = {name for name, pattern in EVENTS.items() if pattern.search(text or '')}
    if call_type in TYPE_EVENTS:
        found.add(TYPE_EVENTS[call_type])
    return found


def same_event(a_text, a, b_text, b):
    """Whether a police call and a fire call at one place describe the same event."""
    if a['service'] == 'fire':
        a_text, a, b_text, b = b_text, b, a_text, a
    mine, theirs = events(a_text, a['callType']), events(b_text, b['callType'])
    # People hurt in a crash or a fight bring both services under different names.
    return bool(mine & theirs or 'medical' in theirs and mine & {'violence', 'crash'}
                or 'medical' in mine and 'crash' in theirs
                or POLICE_NAMES_FIRE.search(a_text or '') or FIRE_NAMES_POLICE.search(b_text or ''))


def compatible(a, b):
    """Two calls of one service at one address: the same type, or one that only says "other"."""
    return a['callType'] == b['callType'] or 'other' in (a['callType'], b['callType'])


def _stored(calls, insights, call_id):
    if call_id not in insights:
        insights[call_id] = calls.insight(call_id) or {'isIncident': 0}
    return insights[call_id]


def _candidates(calls, call, insights, window, ungrouped=False):
    """Earlier and later incident calls; with ungrouped, also those with an address that are in no incident yet."""
    at = parse_time(call['timestamp'])
    for call_id, other in insights.items():
        if call_id == call['id'] or not other.get('isIncident') or \
                not (other.get('incidentId') or ungrouped and other.get('address')):
            continue
        row = calls.get(call_id)
        gap = abs(at - parse_time(row['timestamp']))
        if gap <= window:
            yield gap, row, other


def current(calls, call, insights):
    mine = insights[call['id']]
    if not mine.get('isIncident'):
        return
    if mine.get('relatedCallId'):
        mine['incidentId'] = _stored(calls, insights, mine['relatedCallId']).get('incidentId')
    if mine.get('incidentId') is None and mine.get('lat') is not None:
        near = [(gap, o['incidentId']) for gap, _, o in _candidates(calls, call, insights, NEARBY)
                if o.get('service') == mine['service'] and o.get('lat') is not None and distance(mine, o) <= RADIUS_METERS]
        mine['incidentId'] = min(near)[1] if near else call['id']


def new(calls, call, insights):
    mine = insights[call['id']]
    at = parse_time(call['timestamp'])
    commands = [(gap, row['id'], other) for gap, row, other in _candidates(calls, call, insights, SAME_ADDRESS, ungrouped=True)
                if row['alphaTag'] == call['alphaTag'] and parse_time(row['timestamp']) <= at
                and any(names_command(call['transcription'], other.get(k)) for k in ('matchedAddress', 'address'))
                and not gives_other_number(call, mine, other)]
    if commands:
        _, row_id, other = min(commands, key=lambda c: c[0])
        other['incidentId'] = other.get('incidentId') or row_id
        mine.update(isIncident=1, incidentId=other['incidentId'])
        return
    if not mine.get('isIncident'):
        return
    if mine.get('relatedCallId'):
        related = _stored(calls, insights, mine['relatedCallId'])
        if related.get('isIncident'):
            related['incidentId'] = related.get('incidentId') or mine['relatedCallId']
            mine['incidentId'] = related['incidentId']
            return
    key = address_key(mine.get('matchedAddress')) or address_key(mine.get('address'))
    best = None
    for gap, row, other in _candidates(calls, call, insights, SAME_ADDRESS, ungrouped=True):
        located = mine.get('lat') is not None and other.get('lat') is not None
        near = located and distance(mine, other) <= RADIUS_METERS
        theirs = address_key(other.get('matchedAddress')) or address_key(other.get('address'))
        same = key is not None and key == theirs
        # Several towns have a Main Street: coordinates decide when both have them. Without, one house number
        # and street said on two channels within minutes is one place. Towns are often misheard, so not compared.
        soon = gap <= NEARBY and (near if located else same and names_street(key))
        if other.get('service') == mine['service']:
            fits = near and gap <= NEARBY or same and compatible(mine, other) and \
                (near if located else row['alphaTag'] == call['alphaTag'] or soon)
        else:
            fits = soon and {mine['service'], other.get('service')} == {'police', 'fire'} and \
                same_event(call['transcription'], mine, row['transcription'], other)
        if fits and (best is None or gap < best[0]):
            best = gap, row, other
    if best:
        # A matched call that had no incident, having no location, starts this one.
        _, row, other = best
        other['incidentId'] = other.get('incidentId') or row['id']
        mine['incidentId'] = other['incidentId']
    elif mine.get('lat') is not None:
        mine['incidentId'] = call['id']


RULES = {'current': current, 'new': new}
