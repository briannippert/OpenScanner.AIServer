#!/usr/bin/env python3
"""Integration checks for the per-city street and business gazetteer, using local providers."""
import http.server
import json
import os
from pathlib import Path
import socket
import subprocess
import tempfile
import threading
import time
import urllib.error
import urllib.parse
import urllib.request

ROOT = Path(__file__).resolve().parents[1]
FIELDS = ['placeName', 'address', 'houseNumber', 'street', 'unit', 'city', 'state', 'postalCode', 'country', 'crossStreet']
calls = {'streets': 0, 'buildings': 0, 'select': 0}
overpass_calls = {}
busy = {'Derry': 2}  # 502s to send before answering, as the real server does when overloaded
CHANNELS = [{'city': 'Salem ', 'state': 'NH'}, {'city': 'Salem', 'state': 'NH'}, {'city': 'Derry / Nowhere', 'state': 'New Hampshire'},
            {'city': 'Coast', 'state': 'NH'}, {'city': None, 'state': None}]
select_answer = 0

def way(way_id, name, nodes):
    return {'type': 'way', 'id': way_id, 'tags': {'highway': 'residential', 'name': name},
            'nodes': [n for n, _, _ in nodes], 'geometry': [{'lat': lat, 'lon': lon} for _, lat, lon in nodes]}

def place(node_id, name, lat, lon, **tags):
    return {'type': 'node', 'id': node_id, 'lat': lat, 'lon': lon, 'tags': {'name': name, 'shop': 'yes', **tags}}

SALEM = [
    way(1, 'Shepard Avenue', [(1, 42.7700, -71.2000), (2, 42.7705, -71.1990), (3, 42.7710, -71.1980)]),
    way(2, 'Cole Street', [(3, 42.7710, -71.1980), (4, 42.7720, -71.1980)]),
    way(3, 'Main Street', [(10, 42.7800, -71.2100), (11, 42.7800, -71.2090), (12, 42.7800, -71.2080)]),
    way(4, 'North Broadway', [(12, 42.7800, -71.2080), (13, 42.7810, -71.2080)]),
    way(5, 'Pelham Road', [(20, 42.7600, -71.2200), (21, 42.7600, -71.2190)]),
    way(6, 'Garabedian Drive', [(30, 42.7500, -71.2300), (31, 42.7500, -71.2290), (32, 42.7500, -71.2280)]),
    # Two streets that meet twice, a kilometre apart: no single corner.
    way(7, 'Loop Road', [(40, 42.7400, -71.2400), (42, 42.7450, -71.2390), (41, 42.7500, -71.2400)]),
    way(8, 'Far Street', [(40, 42.7400, -71.2400), (41, 42.7500, -71.2400)]),
    way(9, 'Kelly Road', [(50, 42.7300, -71.2500), (51, 42.7300, -71.2490)]),
    way(10, 'Kelby Road', [(52, 42.7350, -71.2500), (53, 42.7350, -71.2490)]),
    way(12, 'South Broadway', [(12, 42.7800, -71.2080), (14, 42.7790, -71.2080)]),
    way(13, 'Woodmeadow Drive', [(60, 42.7200, -71.2600), (61, 42.7200, -71.2590)]),
    # A footpath-style way without geometry must be ignored rather than break the load.
    {'type': 'way', 'id': 11, 'tags': {'highway': 'residential', 'name': 'Broken Way'}},
    place(100, 'Market Basket', 42.7801, -71.2095, **{'addr:housenumber': '1', 'addr:street': 'Main Street', 'addr:postcode': '03079'}),
    place(101, "Dunkin'", 42.7701, -71.1999),
    place(102, "Dunkin'", 42.7811, -71.2081),
    {'type': 'way', 'id': 103, 'center': {'lat': 42.7601, 'lon': -71.2195},
     'tags': {'name': 'Salem Fire Department', 'amenity': 'fire_station'}},
]
CENSUS_STREETS = {'Shepard Avenue', 'Pelham Road', 'Kelly Road', 'Kelby Road', 'Photon Street', 'Woodmeadow Drive'}

# A region: the towns within 20 miles of Exeter, less Portsmouth. Faraway is out of range.
COAST = {'Exeter': (42.98, -70.95), 'Rye': (43.01, -70.77), 'East Rye': (43.02, -70.80), 'Portsmouth': (43.07, -70.76), 'Faraway': (43.60, -70.95)}
COAST_STREETS = {'Exeter': ['Main Street', 'Water Street'], 'Rye': ['Main Street', 'Ocean Boulevard'], 'East Rye': ['Main Street', 'Pelham Road']}
CENSUS_STREETS |= {'Main Street', 'Ocean Boulevard'}

# What the extraction model "hears" for each transmission.
EXTRACTIONS = {
    'repair': dict(address='16 Shepherd Ave', houseNumber='16', street='Shepherd Ave'),
    'phonetic': dict(address='22 Pelum Road', houseNumber='22', street='Pelum Road'),
    'split': dict(address='43 Wood Meadow Drive', houseNumber='43', street='Wood Meadow Drive'),
    'ambiguous': dict(address='30 Kely Road', houseNumber='30', street='Kely Road'),
    'suffix': dict(address='Garabedian', street='Garabedian'),
    'corner': dict(address='Main and Broadway', street='Main', crossStreet='Broadway'),
    'twice': dict(address='Loop Road and Far Street', street='Loop Road', crossStreet='Far Street'),
    'Market Basket': dict(placeName='Market Basket'),
    'Dunkin': dict(placeName='Dunkin'),
    'Market Baskett': dict(placeName='Market Baskett'),
    'Rye, 10 Main Street': dict(address='10 Main Street', houseNumber='10', street='Main Street'),
    'East Rye, 10 Main Street': dict(address='10 Main Street', houseNumber='10', street='Main Street'),
    '10 Main Street by Exeter Road': dict(address='10 Main Street', houseNumber='10', street='Main Street'),
    'Rye Engine 2 to East Rye, 10 Main Street': dict(address='10 Main Street', houseNumber='10', street='Main Street'),
    '10 Main Street to Rye Hospital': dict(address='10 Main Street', houseNumber='10', street='Main Street'),
    '10 Ocean Boulevard': dict(address='10 Ocean Boulevard', houseNumber='10', street='Ocean Boulevard'),
    'fallback': dict(address='40 Photon St', houseNumber='40', street='Photon St'),
}

# Calls that used to be pinned in another state, with the answers Census really gives. The first two
# read out a plate; the others have a city or state that the model made up or misheard.
def numbered(line, **more):
    house, street = line.split(' ', 1)
    return dict(address=line, houseNumber=house, street=street) | more
PLATE_CALL = '205, go ahead. 28 Hillcrest, New Jersey, Robert, 69, Robert, Sam, Frank. Copy.'
BOSTON_PLATE = '120 Range, Massachusetts, 5, Boston, Young, Zebra, 5-3.'
EXTRACTIONS |= {
    PLATE_CALL: numbered('28 Hillcrest', state='New Jersey'),
    PLATE_CALL + ' ': numbered('28 Hillcrest', address='28 Hillcrest, New Jersey, 08079', state='New Jersey', postalCode='08079'),
    BOSTON_PLATE: numbered('120 Range', city='Boston', state='Massachusetts'),
    'Show me off at 122 Ridge Road.': numbered('122 Ridge Road', state='Emetica'),
    'Palo Alto, 67 Main Street.': numbered('67 Main Street', city='Palo Alto'),
    'Seattle, 488 Pine Street, Unit 3.': numbered('488 Pine Street', city='Seattle'),
    '52 Ash Street, Boston.': numbered('52 Ash Street', city='Boston'),
    'Mutual aid to Methuen, 17 Quincy Street.': numbered('17 Quincy Street', city='Methuen'),
    '17 Quincy Street in Methuen, Mass, 2 vehicles.': numbered('17 Quincy Street', city='Methuen', state='Mass'),
    'Tree down in Temple at 149 Colburn Road.': numbered('149 Colburn Road', state='Temple'),
    '12 Pelham Road, Parkside West, for a fall.': numbered('12 Pelham Road', address='12 Pelham Road, Parkside West', city='Parkside West'),
    'Windham, 12 Pelham Road.': numbered('12 Pelham Road', city='Windham'),
    'Unchecked, 12 Pelham Road.': numbered('12 Pelham Road', city='Unchecked'),
    'Out of Mass, 9 Elm Street.': numbered('9 Elm Street', state='Mass'),
}
CENSUS_ANSWERS = {
    '28 Hillcrest, Salem, NH': ('28 HILLCREST RD, SALEM, NH, 03079', 42.77, -71.20),
    '28 Hillcrest, Salem, New Jersey': ('28 HILLCREST TER, SALEM, NJ, 08079', 39.57, -75.46),
    '120 Range, Salem, NH': ('120 RANGE RD, SALEM, NH, 03079', 42.78, -71.25),
    '120 Range, Boston, Massachusetts': ('120 ORANGE ST, BOSTON, MA, 02131', 42.28, -71.12),
    '122 Ridge Road, Salem, NH': ('122 RIDGE RD, SALEM, SC, 29676', 34.89, -82.97),
    '67 Main Street, Palo Alto, NH': ('67 MAIN ST, PALO, IA, 52324', 42.06, -91.79),
    '488 Pine Street, Seattle, NH': ('488 PINE ST, SEATTLE, WA, 98101', 47.61, -122.33),
    '52 Ash Street, Boston, NH': ('52 ASH ST, BOSTON, MA, 02111', 42.35, -71.06),
    '17 Quincy Street, Methuen, NH': ('17 QUINCY ST, METHUEN, MA, 01844', 42.73, -71.18),
    '17 Quincy Street, Methuen, Mass': ('17 QUINCY ST, METHUEN, MA, 01844', 42.73, -71.18),
    '149 Colburn Road, Temple, NH': ('149 COLBURN RD, TEMPLE, NH, 03084', 42.80, -71.55),
    '9 Elm Street, Salem, Mass': ('9 ELM ST, SALEM, MA, 01970', 42.52, -70.89),
}
NOT_FOUND = ('Parkside West', 'Windham', 'Unchecked')  # Census knows no street in these
TOWNS = {'Windham': 'US', 'Palo Alto': 'US', 'Seattle': 'US', 'Boston': 'US', 'Parkside West': 'GB'}
census_queries = []

class Backend(http.server.BaseHTTPRequestHandler):
    def log_message(self, *args): pass

    def reply(self, payload):
        self.send_response(200); self.send_header('Content-Type', 'application/json'); self.end_headers()
        self.wfile.write(json.dumps(payload).encode())

    def do_GET(self):
        parsed = urllib.parse.urlparse(self.path)
        query = urllib.parse.parse_qs(parsed.query)
        if parsed.path == '/api/channels':
            self.reply(CHANNELS)
        elif parsed.path == '/buildings':
            if 'osm_tag' in query:
                assert query['osm_tag'] == ['place:city', 'place:town', 'place:village'], query
                name = query['q'][0]
                calls['towns'] = calls.get('towns', 0) + 1
                if name == 'Unchecked': self.send_error(503); return
                self.reply({'features': [{'properties': {'name': name, 'countrycode': TOWNS[name]}}] if name in TOWNS else []})
                return
            calls['buildings'] += 1
            self.reply({'features': []})
        elif parsed.path == '/streets':
            calls['streets'] += 1
            city = query['q'][0].split(', ')[1]
            self.reply({'features': [{'properties': {'name': 'Photon Street', 'city': city, 'state': 'New Hampshire',
                'countrycode': 'US', 'type': 'street', 'extent': [-71.2008, 42.7725, -71.194, 42.7684]},
                'geometry': {'type': 'Point', 'coordinates': [-71.1974, 42.77045]}}]})
        elif parsed.path == '/geocoder':
            census_queries.append(query['address'][0])
            if answer := CENSUS_ANSWERS.get(query['address'][0]):
                self.reply({'result': {'addressMatches': [{'matchedAddress': answer[0], 'coordinates': {'x': answer[2], 'y': answer[1]}}]}})
                return
            first, city = [p.strip() for p in query['address'][0].split(',')][:2]
            street = first.split(' ', 1)[1]
            matches = [{'matchedAddress': f'{first}, {city.upper()}, NH, 03079', 'coordinates': {'x': -71.1987, 'y': 42.7713}}] \
                if street in CENSUS_STREETS and city not in NOT_FOUND else []
            self.reply({'result': {'addressMatches': matches}})
        else:
            raise AssertionError(self.path)

    def do_POST(self):
        if self.headers.get('Transfer-Encoding') == 'chunked':
            raw = b''
            while True:
                size = int(self.rfile.readline().strip(), 16)
                if not size: self.rfile.readline(); break
                raw += self.rfile.read(size); self.rfile.read(2)
        else:
            raw = self.rfile.read(int(self.headers['Content-Length']))
        if self.path == '/overpass':
            query = urllib.parse.parse_qs(raw.decode())['data'][0]
            assert '"ISO3166-2"="US-NH"' in query, query
            if 'out geom;' not in query:
                calls['regions'] = calls.get('regions', 0) + 1
                names = ['Exeter'] if '"name"~"^Exeter$"' in query else COAST
                assert names != COAST or '(around:32187,42.98,-70.95)' in query, query
                self.reply({'elements': [{'type': 'relation', 'id': 1, 'tags': {'name': n},
                    'center': dict(zip(('lat', 'lon'), COAST[n]))} for n in names]})
                return
            if town := next((c for c in COAST if f'"name"~"^{c}$",i' in query), None):
                overpass_calls[town] = overpass_calls.get(town, 0) + 1
                self.reply({'elements': [way(i, s, [(i * 10, 43 + i / 1000, -70.9), (i * 10 + 1, 43 + i / 1000, -70.899)])
                    for i, s in enumerate(COAST_STREETS[town], 1)]})
                return
            city = next((c for c in ('Salem', 'Nowhere', 'Broken', 'Derry') if f'"name"~"^{c}$",i' in query), None)
            if city is None: self.reply({'elements': []}); return
            overpass_calls[city] = overpass_calls.get(city, 0) + 1
            if city == 'Broken': self.send_error(504); return
            if busy.get(city): busy[city] -= 1; self.send_error(502); return
            self.reply({'elements': SALEM if city in ('Salem', 'Derry') else []})
            return
        assert self.path == '/api/chat'
        request = json.loads(raw)
        if 'selectedMatchIndex' in request['format']['properties']:
            calls['select'] += 1
            content = {'selectedMatchIndex': select_answer}
        else:
            content = dict.fromkeys(FIELDS) | EXTRACTIONS[request['messages'][1]['content']]
        self.reply({'done': True, 'message': {'content': json.dumps(content)}})

backend = http.server.ThreadingHTTPServer(('127.0.0.1', 0), Backend)
threading.Thread(target=backend.serve_forever, daemon=True).start()
with socket.socket() as probe:
    probe.bind(('127.0.0.1', 0)); port = probe.getsockname()[1]
base = f'http://127.0.0.1:{port}'
upstream = f'http://127.0.0.1:{backend.server_port}'

def get(path):
    with urllib.request.urlopen(base + path, timeout=30) as response: return json.load(response)

def address(text, city=None):
    body = {'text': text} | ({'defaultCity': city} if city else {})
    req = urllib.request.Request(base + '/address', data=json.dumps(body).encode(), headers={'Content-Type': 'application/json'})
    with urllib.request.urlopen(req, timeout=60) as response: return json.load(response)

def wait_for(condition, what):
    for _ in range(300):
        if condition(): return
        time.sleep(.1)
    raise RuntimeError('Timed out waiting for ' + what)

with tempfile.TemporaryDirectory() as cache, tempfile.TemporaryFile(mode='w+') as log:
    env = dict(os.environ, Address__OllamaUrl=upstream, Geocoding__Endpoint=upstream + '/geocoder',
        Geocoding__PlaceEndpoint=upstream + '/buildings', Geocoding__StreetEndpoint=upstream + '/streets',
        Geocoding__TimeoutSeconds='20', Geocoding__DefaultCity='Salem', Geocoding__DefaultState='NH',
        Geocoding__Gazetteer__Enabled='true', Geocoding__Gazetteer__Endpoint=upstream + '/overpass',
        Geocoding__Gazetteer__CacheDir=cache, Geocoding__Gazetteer__RetrySeconds='1', OpenScanner__Url=upstream + '/',
        Geocoding__Regions__0__Name='Coast', Geocoding__Regions__0__Center='Exeter', Geocoding__Regions__0__State='NH',
        Geocoding__Regions__1__Name='Listed', Geocoding__Regions__1__State='NH', Geocoding__Regions__1__Towns__0='Rye',
        Geocoding__Regions__0__Miles='20', Geocoding__Regions__0__Exclude__0='Portsmouth',
        Whisper__WhisperServerBinary='/nonexistent/test-whisper', DOTNET_ENVIRONMENT='Production')

    def start():
        app = subprocess.Popen(['dotnet', 'bin/Debug/net10.0/OpenScanner.AIServer.dll', '--urls', base],
            cwd=ROOT, env=env, stdout=log, stderr=log)
        for _ in range(100):
            try: urllib.request.urlopen(base + '/models'); return app
            except urllib.error.URLError: time.sleep(.1)
        app.kill(); log.seek(0); raise RuntimeError(log.read())

    app = start()
    try:
        # The default city is downloaded at startup, without any request asking for it.
        wait_for(lambda: get('/health')['gazetteer'], 'the default city to load')
        loaded = get('/health')['gazetteer']
        assert [(c['city'], c['state'], c['streets'], c['places']) for c in loaded] == [('Salem', 'NH', 12, 4)], loaded
        assert overpass_calls == {'Salem': 1}
        saved = json.loads((Path(cache) / 'nh-salem.json').read_text())
        assert len(saved['Streets']) == 12 and saved['Version'] == 1

        # A misheard street is repaired from the list and the house number verified by Census.
        result = address('repair')
        assert result['geocode']['street'] == 'Shepard Avenue' and result['geocode']['houseNumber'] == '16', result
        assert result['street'] == 'Shepherd Ave', result
        # Spelled too differently for edit distance alone, but pronounced the same.
        result = address('phonetic')
        assert result['geocode']['street'] == 'Pelham Road', result
        # One word heard as two.
        result = address('split')
        assert result['geocode']['street'] == 'Woodmeadow Drive', result
        # Two streets fit equally well: no guess.
        assert address('ambiguous')['geocode'] is None

        # A street named without its road type gets the pin of the only street it can be.
        result = address('suffix')
        assert result['geocode']['precision'] == 'street' and result['geocode']['street'] == 'Garabedian Drive', result
        assert result['geocode']['provider'] == 'OpenStreetMap gazetteer', result
        assert (result['geocode']['latitude'], result['geocode']['longitude']) == (42.75, -71.229), result

        # Two streets: the corner where they meet. "Broadway" is both North and South
        # Broadway here, which is still one corner because they meet Main Street together.
        result = address('corner')
        assert result['geocode']['precision'] == 'intersection', result
        assert result['geocode']['matchedAddress'] == 'Main Street & North Broadway, Salem, NH', result
        assert (result['geocode']['latitude'], result['geocode']['longitude']) == (42.78, -71.208), result
        assert result['street'] == 'Main' and result['crossStreet'] == 'Broadway', result
        # Streets meeting in two distant places fall back to the street itself.
        result = address('twice')
        assert result['geocode']['precision'] == 'street' and result['geocode']['street'] == 'Loop Road', result

        # An exact, unique business name needs neither Photon nor the model.
        result = address('Market Basket')
        assert result['geocode']['name'] == 'Market Basket' and result['geocode']['precision'] == 'place', result
        assert result['address'] == '1 Main Street, Salem, NH, 03079' and result['geocode']['latitude'] == 42.7801, result
        assert calls['select'] == 0
        # Two branches: the model chooses using the transmission.
        select_answer = 1
        result = address('Dunkin')
        assert result['geocode']['latitude'] == 42.7811 and calls['select'] == 1, result
        # A close name is offered to the model rather than accepted outright.
        select_answer = None
        assert address('Market Baskett')['geocode'] is None and calls['select'] == 2
        assert calls['streets'] == 0, calls

        # A plate's state (or phonetic city) is not the location: the channel's own town is searched.
        matched = lambda text: (address(text)['geocode'] or {}).get('matchedAddress')
        for text in (PLATE_CALL, PLATE_CALL + ' '):
            result = address(text)
            assert result['geocode']['matchedAddress'] == '28 HILLCREST RD, SALEM, NH, 03079', result
            assert result['state'] is None and result['postalCode'] is None and result['address'] == '28 Hillcrest', result
        result = address(BOSTON_PLATE)
        assert result['geocode']['matchedAddress'] == '120 RANGE RD, SALEM, NH, 03079' and result['city'] is None, result
        # Census answers from other states are not pinned; what was heard is still returned.
        for text in ('Show me off at 122 Ridge Road.', 'Palo Alto, 67 Main Street.', 'Seattle, 488 Pine Street, Unit 3.', '52 Ash Street, Boston.'):
            result = address(text)
            assert result['geocode'] is None and result['houseNumber'], result
        assert '122 Ridge Road, Salem, NH' in census_queries, census_queries
        # An apartment complex taken for the city: no such town, so the channel's own is searched.
        for _ in range(2):
            result = address('12 Pelham Road, Parkside West, for a fall.')
            assert result['geocode'] and result['geocode']['matchedAddress'] == '12 Pelham Road, SALEM, NH, 03079', result
            assert result['city'] is None and result['address'] == '12 Pelham Road', result
        # A real town where the address is not found, or one that could not be checked, is never swapped for the channel's.
        for city in ('Windham', 'Unchecked'):
            result = address(f'{city}, 12 Pelham Road.')
            assert result['geocode'] is None and result['city'] == city, result
        # A town just across the border is fine, whether or not the call names its state.
        assert matched('Mutual aid to Methuen, 17 Quincy Street.') == '17 QUINCY ST, METHUEN, MA, 01844'
        assert matched('17 Quincy Street in Methuen, Mass, 2 vehicles.') == '17 QUINCY ST, METHUEN, MA, 01844'
        # A town given as the state is still the town.
        assert matched('Tree down in Temple at 149 Colburn Road.') == '149 COLBURN RD, TEMPLE, NH, 03084'
        # Another state without a town is never combined with the channel's town.
        assert address('Out of Mass, 9 Elm Street.')['geocode'] is None
        assert not any('Elm' in q for q in census_queries), census_queries

        # Cities OpenStreetMap cannot supply, or that fail to download, keep using live search.
        for city in ('Nowhere', 'Broken'):
            before = calls['streets']
            result = address('fallback', city)
            assert result['geocode']['street'] == 'Photon Street' and calls['streets'] > before, result
            wait_for(lambda: overpass_calls.get(city) == 1, 'the download attempt for ' + city)
            address('fallback', city)
            time.sleep(1.5)
            assert overpass_calls[city] == 1, overpass_calls
        assert [c['city'] for c in get('/health')['gazetteer']] == ['Salem']

        # Refresh from OpenScanner: its channels' towns, once each, splitting "Derry / Nowhere".
        def refresh():
            try:
                with urllib.request.urlopen(urllib.request.Request(base + '/admin/api/gazetteer/refresh', method='POST'), timeout=30) as r:
                    return r.status, json.load(r)
            except urllib.error.HTTPError as error: return error.code, json.load(error)
        towns = lambda: {t['city']: t for t in get('/admin/api/gazetteer')['towns']}
        assert towns() == {}
        status, body = refresh()
        assert status == 202 and [t['city'] for t in body['towns']] == ['Derry', 'Nowhere', 'Salem'], body
        assert refresh()[0] == 409
        wait_for(lambda: not get('/admin/api/gazetteer')['running'], 'the refresh to finish')
        assert {c: t['status'] for c, t in towns().items()} == {'Coast': 'ready', 'Listed': 'ready', 'Derry': 'ready', 'Nowhere': 'notFound',
            'Salem': 'ready', 'Exeter': 'ready', 'Rye': 'ready', 'East Rye': 'ready'}, towns()
        assert '3 towns within 20 miles of Exeter' in towns()['Coast']['message'], towns()['Coast']
        # Derry was retried past two 502s; Salem's list is recent, so it was not downloaded again.
        assert overpass_calls['Derry'] == 3 and overpass_calls['Salem'] == 1, overpass_calls
        # A second refresh reuses the region's towns instead of searching again.
        assert calls['regions'] == 2 and refresh()[0] == 202
        wait_for(lambda: not get('/admin/api/gazetteer')['running'], 'the second refresh')
        assert calls['regions'] == 2 and overpass_calls['Rye'] == 1, (calls, overpass_calls)

        # On a region's channel, the call's town is the one it names...
        def located(text):
            result = address(text, 'Coast')
            return result['city'], result['geocode'] and result['geocode']['matchedAddress']
        assert located('Rye, 10 Main Street') == ('Rye', '10 Main Street, RYE, NH, 03079'), located('Rye, 10 Main Street')
        assert located('East Rye, 10 Main Street') == ('East Rye', '10 Main Street, EAST RYE, NH, 03079')
        # ...or the only one with its street. Main Street is in all three, and Exeter Road names no town: no guess.
        assert located('10 Ocean Boulevard') == ('Rye', '10 Ocean Boulevard, RYE, NH, 03079')
        assert located('10 Main Street by Exeter Road') == (None, None)
        # A unit's town gives way to the call's, and a hospital's town is where the patient goes.
        assert located('Rye Engine 2 to East Rye, 10 Main Street')[0] == 'East Rye'
        assert located('10 Main Street to Rye Hospital') == (None, None)
        assert 'Coast' not in overpass_calls
    except BaseException:
        log.seek(0); print(log.read()[-4000:])
        raise
    finally:
        app.terminate(); app.wait(timeout=20)

    # After a restart the city comes from disk, not from another download.
    app = start()
    try:
        wait_for(lambda: get('/health')['gazetteer'], 'the saved city to load')
        assert address('corner')['geocode']['precision'] == 'intersection'
        assert overpass_calls['Salem'] == 1, overpass_calls
        # The scanned towns are loaded again without any call asking for them.
        wait_for(lambda: {c['city'] for c in get('/health')['gazetteer']} == {'Derry', 'Salem', 'Exeter', 'Rye', 'East Rye'}, 'the scanned towns to load')
        assert overpass_calls['Derry'] == 3, overpass_calls
    finally:
        app.terminate(); app.wait(timeout=20)
print('ok')
