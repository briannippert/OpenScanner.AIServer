"""Shared helpers for the transmission evaluation scripts.

Reads an OpenScanner database read-only. Older backups may lack newer columns
(speakerChain, incidentId, relatedCallId) or the insights/aliases tables, so every
query checks what exists first.
"""
from datetime import datetime, timedelta, timezone
from pathlib import Path
import re
import sqlite3

# Matches IncidentGrouping.Window in OpenScanner and the v2 limits in the server.
WINDOW = timedelta(minutes=15)
MAX_HISTORY = 10
MAX_TEXT = 2000
MAX_HISTORY_TEXT = 6000

FIRE_WORDS = re.compile(r'\b(fire|fd|ems|rescue|engine|ladder|medic|ambulance)\b', re.I)
POLICE_WORDS = re.compile(r'\b(pd|police|law|sheriff|trooper|patrol)\b', re.I)


def open_db(path):
    db = sqlite3.connect(Path(path).resolve().as_uri() + '?mode=ro', uri=True)
    db.row_factory = sqlite3.Row
    return db


def columns(db, table):
    return {row[1] for row in db.execute(f'PRAGMA table_info({table})')}


def parse_time(value):
    if not value:
        return None
    try:
        parsed = datetime.fromisoformat(str(value).replace('Z', '+00:00'))
    except ValueError:
        return None
    return parsed if parsed.tzinfo else parsed.replace(tzinfo=timezone.utc)


def iso(value):
    parsed = parse_time(value)
    return parsed.astimezone(timezone.utc).isoformat().replace('+00:00', 'Z') if parsed else None


def service_hint(alpha_tag, description):
    """Same rule as OpenScanner's IncidentAnalysisService.ServiceHint."""
    text = f'{alpha_tag or ""} {description or ""}'
    fire, police = bool(FIRE_WORDS.search(text)), bool(POLICE_WORDS.search(text))
    if fire == police:
        return None
    return 'fire' if fire else 'police'


def town(alpha_tag):
    """The channel name without its agency words: "Salem Police" and "Salem Fire" are both "salem"."""
    words = re.sub(r'\b(police|fire|pd|fd|ops|dispatch|operations|ems)\b', ' ', (alpha_tag or '').lower())
    return ' '.join(words.split())


class Calls:
    """Read-only access to transmissions, their stored insights and radio aliases."""

    def __init__(self, db, transcripts=None):
        self.db = db
        # Optional {transmission id: text} replacing stored transcripts, e.g. a re-transcription.
        self.transcripts = transcripts or {}
        self.tx_cols = columns(db, 'transmissions')
        self.insight_cols = columns(db, 'transmission_insights')
        self.has_aliases = bool(columns(db, 'aliases'))
        # {transmission id: insight} from a replay, used instead of the stored insight.
        self.replayed = {}
        self._consoles = {}

    def _select(self):
        wanted = ['id', 'timestamp', 'frequency', 'alphaTag', 'description', 'transcription',
                  'sourceID', 'targetID', 'speakerChain']
        return ', '.join(c if c in self.tx_cols else f'NULL AS {c}' for c in wanted)

    def get(self, call_id):
        row = self.db.execute(f'SELECT {self._select()} FROM transmissions WHERE id=?', (call_id,)).fetchone()
        if row is None:
            raise ValueError('Missing transmission: ' + call_id)
        return self._override(dict(row))

    def _override(self, row):
        if row['id'] in self.transcripts:
            row['transcription'] = self.transcripts[row['id']]
        return row

    def insight(self, call_id):
        if call_id in self.replayed:
            return dict(self.replayed[call_id])
        if not self.insight_cols:
            return {}
        row = self.db.execute('SELECT * FROM transmission_insights WHERE transmissionId=?', (call_id,)).fetchone()
        return dict(row) if row else {}

    def earlier(self, call, limit=MAX_HISTORY, window=WINDOW):
        """Earlier transcribed calls on the same channel within the window, oldest first."""
        at = parse_time(call['timestamp'])
        if at is None:
            return []
        # A text range on the (alphaTag, timestamp) index, one second wider than the window
        # because stored timestamps vary in fractional digits; the exact window is applied below.
        low = (at - window - timedelta(seconds=1)).astimezone(timezone.utc).strftime('%Y-%m-%dT%H:%M:%S')
        high = (at + timedelta(seconds=1)).astimezone(timezone.utc).strftime('%Y-%m-%dT%H:%M:%S')
        channel = 'alphaTag = ?' if call['alphaTag'] is not None else 'alphaTag IS ?'
        rows = self.db.execute(
            f'SELECT {self._select()} FROM transmissions WHERE {channel} AND timestamp >= ? AND timestamp <= ? '
            "AND ABS(frequency - ?) < 0.0005 AND id != ? AND transcription IS NOT NULL AND TRIM(transcription) != '' "
            'ORDER BY timestamp DESC',
            (call['alphaTag'], low, high, call['frequency'] or 0, call['id'])).fetchall()
        result = []
        for row in rows:
            t = parse_time(row['timestamp'])
            if t is not None and at - window <= t < at:
                result.append(self._override(dict(row)))
            if len(result) == limit:
                break
        return list(reversed(result))

    def aliases(self, call):
        if not self.has_aliases:
            return {}
        rows = self.db.execute('SELECT kind, value, name FROM aliases WHERE alphaTag IS ? AND ABS(frequency - ?) < 0.0005',
                               (call['alphaTag'], call['frequency'] or 0))
        return {(r['kind'], r['value']): r['name'] for r in rows}


CONSOLE_ALIAS = re.compile(r'\b(dispatch(er)?|console|fire\s*alarm|communications|comm\s*center|ecc|repeater)\b', re.I)


def speakers(call, names):
    """The call's radios in key-up order with their SRC aliases, as OpenScanner sends them."""
    ids = [int(p) for p in re.split(r'\s*(?:→|->|>|,)\s*', call['speakerChain'] or '') if p.strip().isdigit()]
    if not ids and call['sourceID'] is not None:
        ids = [call['sourceID']]
    result = []
    for radio in ids[:32]:
        alias = names.get(('SRC', radio))
        item = {'id': radio}
        if alias:
            item['alias'] = alias
            if CONSOLE_ALIAS.search(alias):
                item['console'] = True
        result.append(item)
    return result or None


def heard(call):
    return {int(p) for p in re.split(r'\s*(?:→|->|>|,)\s*', call['speakerChain'] or '') if p.strip().isdigit()} | (
        {call['sourceID']} if call['sourceID'] is not None else set())


def unit_history(calls, call):
    """
    The ids of the history OpenScanner sends (UnitRadios.SelectHistory): up to six calls of the last
    hour in which a field radio of this call was heard, then the newest calls of the window.
    """
    at = parse_time(call['timestamp'])
    key = call['alphaTag'], at.strftime('%Y-%m-%dT%H')
    if key not in calls._consoles:
        partners = {}
        for row in calls.earlier(call, 2000, timedelta(hours=24)):
            ids = heard(row)
            for radio in ids:
                partners.setdefault(radio, set()).update(ids - {radio})
        calls._consoles[key] = {r for r, p in partners.items() if len(partners) >= 4 and len(p) >= 0.45 * len(partners)}
    consoles = calls._consoles[key]
    units = heard(call) - consoles
    newest = list(reversed(calls.earlier(call, 200, timedelta(minutes=60))))
    shared = [r['id'] for r in newest if units & heard(r)]
    recent = [r['id'] for r in newest if at - parse_time(r['timestamp']) <= WINDOW]
    picked = shared[:6]
    for call_id in recent + shared:
        if len(picked) < MAX_HISTORY and call_id not in picked:
            picked.append(call_id)
    return [r['id'] for r in reversed(newest) if r['id'] in picked]


def _identity(call, names):
    return {k: v for k, v in {
        'text': (call['transcription'] or '').strip()[:MAX_TEXT],
        'timestamp': iso(call['timestamp']),
        'sourceId': call['sourceID'],
        'sourceAlias': names.get(('SRC', call['sourceID'])),
        'talkgroupId': call['targetID'],
        'talkgroupAlias': names.get(('TG', call['targetID'])),
        'speakerChain': call['speakerChain'],
        'speakers': speakers(call, names),
    }.items() if v is not None}


def v2_request(calls, current_id, history_ids, service, default_city=None, default_state=None):
    """Builds a /v2/transmission body the way OpenScanner is expected to."""
    current = calls.get(current_id)
    names = calls.aliases(current)
    history, total = [], 0
    # Keep the newest calls when the combined history text would exceed the server limit.
    for call_id in reversed(history_ids):
        call = calls.get(call_id)
        item = _identity(call, names) | {'id': call_id}
        if not item.get('text'):
            continue
        if total + len(item['text']) > MAX_HISTORY_TEXT or len(history) == MAX_HISTORY:
            break
        total += len(item['text'])
        insight = calls.insight(call_id)
        if insight.get('callType'):
            item['callType'] = insight['callType']
        if insight.get('summary'):
            item['summary'] = insight['summary'][:500]
        history.append(item)
    body = {'transmission': _identity(current, names), 'history': list(reversed(history)), 'service': service}
    if default_city:
        body['defaultCity'] = default_city
    if default_state:
        body['defaultState'] = default_state
    return body


# Words a summary may use without the transmission saying them: generic dispatch vocabulary
# and the "Fire alarm" -> Dispatch rewrite the server applies.
GENERIC = {'dispatch', 'dispatcher', 'patient', 'traffic', 'stop', 'unit', 'units', 'caller', 'incident',
           'call', 'update', 'report', 'reports', 'alarm', 'fire', 'medical', 'police', 'companies'}
_SENTENCE_START = re.compile(r'(?:^|[.!?;:]\s+)([A-Z][a-z]+)')


def ungrounded(summary, sources):
    """
    Numbers and proper-noun-like words in the summary that appear in none of the source
    texts (the transmission, the related call, and radio alias names). A heuristic, not a
    proof: it catches invented addresses, unit numbers and names, not paraphrase errors.
    """
    if not summary:
        return []
    haystack = ' '.join(s for s in sources if s).lower()
    starts = {m.group(1) for m in _SENTENCE_START.finditer(summary)}
    missing = []
    for number in re.findall(r'\d+', summary):
        if not re.search(r'(?<!\d)' + number + r'(?!\d)', haystack):
            missing.append(number)
    for word in re.findall(r'\b[A-Z][A-Za-z]+\b', summary):
        if word in starts or word.lower() in GENERIC:
            continue
        if not re.search(r'\b' + re.escape(word.lower()) + r'\b', haystack):
            missing.append(word)
    return sorted(set(missing))


def category_scores(pairs):
    """
    Per-category counts from (expected, actual) call types; None is routine chatter. expected may
    be a list of accepted types. "labeled" counts calls with that one accepted type and "found" how
    many of them got it; "returned" counts calls given the type and "wrong" those where it was not
    accepted. Ambiguous labels therefore never count as a miss.
    """
    scores = {}

    def entry(kind):
        return scores.setdefault(kind or 'chatter', dict(labeled=0, found=0, returned=0, wrong=0))
    for expected, actual in pairs:
        if expected == 'any':
            continue
        accepted = expected if isinstance(expected, list) else [expected]
        if len(accepted) == 1:
            entry(accepted[0])['labeled'] += 1
            entry(accepted[0])['found'] += actual == accepted[0]
        entry(actual)['returned'] += 1
        entry(actual)['wrong'] += actual not in accepted
    return scores


def print_category_scores(pairs):
    scores = category_scores(pairs)
    print(f'{"category":<22}{"found/labeled":>15}{"wrong/returned":>16}')
    for kind, s in sorted(scores.items(), key=lambda kv: (-kv[1]['labeled'], kv[0])):
        print(f'{kind:<22}{str(s["found"]) + "/" + str(s["labeled"]):>15}{str(s["wrong"]) + "/" + str(s["returned"]):>16}')
