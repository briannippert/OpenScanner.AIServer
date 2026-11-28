#!/usr/bin/env python3
"""Measure whether channel vocabulary in the Whisper prompt improves transcripts.

Usage: python3 scripts/evaluate_vocabulary.py DATABASE AUDIO_DIR BASE_URL CASES.json REPORT.json
           [--split 2026-11-15] [--streets 25] [--gazetteer DIR]

CASES.json lists calls whose stored insight was geocoded to a numbered address:
  [{"id", "alphaTag", "audio", "street"}]   (street as the geocoder matched it, e.g. "LOWELL RD")
There are no human transcripts, so the geocoded street is the ground truth: a transcript is
counted correct when it contains the street's name words.

Vocabulary is built only from insights before --split, and test calls should all be later,
so a test call can never put its own street into its prompt. Each audio file is transcribed
once per prompt variant through BASE_URL/transcribe. The DB is opened read-only. The report
contains transcripts; keep it local.
"""
import argparse
import collections
import json
from pathlib import Path
import re
import sys
import urllib.request
import uuid

sys.path.insert(0, str(Path(__file__).resolve().parent))
from eval_common import open_db  # noqa: E402

# OpenScanner's built-in remote-transcription prompt (WhisperTranscriptionService.DefaultPrompt).
CLIENT_PROMPT = ("Dispatch, Unit 1, 10-4, copy, over. Priority traffic, code 3 response to street intersection. "
                 "Suspect description: white male, blue jeans. License plate, vehicle registration, bolo. "
                 "Structure fire, medical emergency, staging area. Status check, affirmative, negative, stand by. "
                 "Channel 2, tac channel, command post. Kilo, Tango, Zulu, X-ray. "
                 "10-20 location, 10-8 in service, 10-7 out of service.")

SUFFIXES = {'RD': 'Road', 'ST': 'Street', 'AVE': 'Avenue', 'AV': 'Avenue', 'DR': 'Drive', 'LN': 'Lane',
            'CIR': 'Circle', 'CT': 'Court', 'PKWY': 'Parkway', 'PL': 'Place', 'TER': 'Terrace', 'HWY': 'Highway',
            'BLVD': 'Boulevard', 'WAY': 'Way', 'SQ': 'Square', 'TRL': 'Trail', 'XING': 'Crossing', 'PT': 'Point',
            'HL': 'Hill', 'EXT': 'Extension', 'ROW': 'Row', 'RUN': 'Run', 'LNDG': 'Landing', 'VW': 'View'}
DIRECTIONS = {'N': 'North', 'S': 'South', 'E': 'East', 'W': 'West'}
SUFFIX_WORDS = {w.lower() for w in SUFFIXES.values()} | {s.lower() for s in SUFFIXES}
DIRECTION_WORDS = {w.lower() for w in DIRECTIONS.values()} | {d.lower() for d in DIRECTIONS}


def spoken(street):
    """'S BROADWAY' -> 'South Broadway', 'LOWELL RD' -> 'Lowell Road'."""
    words = street.replace('.', '').split()
    out = []
    for i, w in enumerate(words):
        up = w.upper()
        if i == 0 and up in DIRECTIONS and len(words) > 1:
            out.append(DIRECTIONS[up])
        elif i == len(words) - 1 and up in SUFFIXES and len(words) > 1:
            out.append(SUFFIXES[up])
        else:
            out.append(w.capitalize())
    return ' '.join(out)


def name_words(street):
    """The distinctive words of a street name: no direction prefix or road-type suffix."""
    words = [w.lower() for w in re.findall(r'[A-Za-z0-9]+', spoken(street))]
    while len(words) > 1 and words[-1] in SUFFIX_WORDS:
        words.pop()
    while len(words) > 1 and words[0] in DIRECTION_WORDS:
        words.pop(0)
    return words


def mentions(text, street):
    words = name_words(street)
    return bool(words) and re.search(r'\b' + r'[\W_]+'.join(map(re.escape, words)) + r'\b', text.lower()) is not None


def build_vocabulary(db, split, top, gazetteer_dir):
    """Per channel: its named radio aliases and the streets most often geocoded before the split."""
    pattern = re.compile(r'^\d+[A-Z]?\s+(.+?),', re.I)
    counts = collections.defaultdict(collections.Counter)
    rows = db.execute('SELECT t.alphaTag, i.matchedAddress FROM transmission_insights i '
                      'JOIN transmissions t ON t.id = i.transmissionId '
                      'WHERE i.matchedAddress IS NOT NULL AND t.timestamp < ?', (split,))
    for tag, matched in rows:
        m = pattern.match(matched)
        if m:
            counts[tag][m.group(1).upper()] += 1
    gazetteer = {}
    for path in Path(gazetteer_dir).glob('*.json') if gazetteer_dir else []:
        gazetteer |= {s['Name'].lower(): s['Name'] for s in json.loads(path.read_text()).get('Streets', [])}
    vocab = {}
    for tag, counter in counts.items():
        streets = []
        for street, _ in counter.most_common():
            # The gazetteer's spelling when it has exactly this street, direction and type included.
            name = gazetteer.get(spoken(street).lower(), spoken(street))
            if name not in streets:
                streets.append(name)
            if len(streets) == top:
                break
        units = sorted({r[0] for r in db.execute('SELECT DISTINCT name FROM aliases WHERE alphaTag = ?', (tag,))
                        if re.search(r'[A-Za-z]', r[0]) and r[0].lower() not in ('dispatch', 'everyone')})
        vocab[tag] = {'units': units, 'streets': streets}
    return vocab


def variants(tag, vocab):
    v = vocab.get(tag, {'units': [], 'streets': []})
    terms = ', '.join(v['units'] + v['streets'])
    service = 'Fire' if 'fire' in tag.lower() else 'Police'
    return {
        'client': CLIENT_PROMPT,
        'client+vocab': f'{CLIENT_PROMPT} {terms}.',
        # A short channel-specific prompt in place of the generic one, with APCO phonetics.
        'channel': (f'{tag} dispatch. {service} radio. {terms}. Copy, received, 10-4. '
                    'Adam, Boy, Charles, David, Edward, Frank, Mary, Nora, Ocean, Paul, Robert, Sam.'),
    }


def transcribe(base, audio, prompt):
    boundary = uuid.uuid4().hex
    body = (f'--{boundary}\r\nContent-Disposition: form-data; name="prompt"\r\n\r\n{prompt}\r\n'
            f'--{boundary}\r\nContent-Disposition: form-data; name="file"; filename="{audio.name}"\r\n'
            f'Content-Type: audio/mpeg\r\n\r\n').encode() + audio.read_bytes() + f'\r\n--{boundary}--\r\n'.encode()
    request = urllib.request.Request(base.rstrip('/') + '/transcribe', data=body,
                                     headers={'Content-Type': f'multipart/form-data; boundary={boundary}'})
    with urllib.request.urlopen(request, timeout=300) as response:
        return json.load(response)['text']


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    for name in ('database', 'audio_dir', 'base', 'cases', 'report'):
        parser.add_argument(name)
    parser.add_argument('--split', default='2026-11-15', help='vocabulary uses only insights before this date')
    parser.add_argument('--streets', type=int, default=25, help='streets per channel (default 25)')
    parser.add_argument('--gazetteer', help='directory of gazetteer city files, for street spelling')
    args = parser.parse_args()

    db = open_db(args.database)
    vocab = build_vocabulary(db, args.split, args.streets, args.gazetteer)
    cases = json.loads(Path(args.cases).read_text())
    if any(c.get('timestamp', '9') < args.split for c in cases):
        sys.exit('Every test call must be on or after --split, or its street could be in the vocabulary.')
    rows = []
    for case in cases:
        audio = Path(args.audio_dir) / case['audio']
        if not audio.exists():
            print('missing audio', audio, file=sys.stderr)
            continue
        names = variants(case['alphaTag'], vocab)
        texts = {name: transcribe(args.base, audio, prompt) for name, prompt in names.items()}
        street_vocab = vocab.get(case['alphaTag'], {}).get('streets', [])
        in_vocab = any(name_words(s.upper()) == name_words(case['street']) for s in street_vocab)
        row = {'id': case['id'], 'alphaTag': case['alphaTag'], 'street': case['street'], 'inVocabulary': in_vocab,
               'texts': texts, 'correct': {n: mentions(t, case['street']) for n, t in texts.items()},
               # A vocabulary street in the transcript that is not the call's street and that the
               # unprompted-by-vocabulary transcript did not contain: likely leaked from the prompt.
               'spurious': {n: sorted(s for s in street_vocab if mentions(t, s.upper())
                                      and not mentions(texts['client'], s.upper())
                                      and name_words(s.upper()) != name_words(case['street']))
                            for n, t in texts.items()}}
        rows.append(row)
        Path(args.report).write_text(json.dumps({'vocabulary': vocab, 'rows': rows}, indent=1) + '\n')
        print(case['id'], case['alphaTag'], case['street'], {n: int(v) for n, v in row['correct'].items()}, flush=True)

    print(f'\n{len(rows)} calls; street in channel vocabulary for {sum(r["inVocabulary"] for r in rows)}')
    print('| variant | street correct | when in vocabulary | when not | spurious vocabulary streets |')
    print('|---|---|---|---|---|')
    for name in rows[0]['texts'] if rows else []:
        inside = [r for r in rows if r['inVocabulary']]
        outside = [r for r in rows if not r['inVocabulary']]
        print(f'| {name} | {sum(r["correct"][name] for r in rows)}/{len(rows)} '
              f'| {sum(r["correct"][name] for r in inside)}/{len(inside)} '
              f'| {sum(r["correct"][name] for r in outside)}/{len(outside)} '
              f'| {sum(bool(r["spurious"][name]) for r in rows)} |')


if __name__ == '__main__':
    main()
