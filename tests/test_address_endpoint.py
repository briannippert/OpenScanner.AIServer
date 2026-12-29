#!/usr/bin/env python3
"""Exercise /address against mock Ollama; run dotnet build first."""
import http.server, threading, subprocess, os, time, urllib.request, urllib.error, json
import socket
import tempfile
from urllib.parse import urlparse, parse_qs
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
fields = ['placeName', 'address','houseNumber','street','unit','city','state','postalCode','country','crossStreet']
geocode_calls = []
place_calls = []
v2_requests = []
model_calls = []
class Backend(http.server.BaseHTTPRequestHandler):
    def do_GET(self):
        query = parse_qs(urlparse(self.path).query)
        if urlparse(self.path).path == '/streets':
            self.send_response(200); self.send_header('Content-Type', 'application/json'); self.end_headers()
            self.wfile.write(b'{"features": []}')
            return
        if urlparse(self.path).path == '/places':
            query_text = query['q'][0]
            assert query_text.endswith(', USA')
            place_calls.append(query_text)
            if query_text.startswith('offline'): self.send_error(503); return
            features = []
            for city, state in [('Concord', 'New Hampshire'), ('Salem', 'Massachusetts'), ('Salem', 'New Hampshire')]:
                features.append({'type': 'Feature', 'properties': {'name': 'Coffee Place', 'city': city,
                    'state': state, 'countrycode': 'US', 'street': 'Main Street', 'housenumber': '10', 'postcode': '03079'},
                    'geometry': {'type': 'Point', 'coordinates': [-71.2, 42.8]}})
            if query_text.startswith('missing'): features = []
            if query_text.startswith('wrong-town'): features = features[:2]
            self.send_response(200); self.send_header('Content-Type', 'application/json'); self.end_headers()
            self.wfile.write(json.dumps({'features': features}).encode())
            return
        assert urlparse(self.path).path == '/geocoder'
        assert query['benchmark'] == ['Public_AR_Current'] and query['format'] == ['json']
        address = query['address'][0]
        geocode_calls.append((address, time.monotonic()))
        address = address.removesuffix(', Salem, NH')
        if address == 'unavailable': self.send_error(503); return
        if address == 'timeout': time.sleep(3); return
        matches = [] if address == 'missing' else [
            {'matchedAddress': '123 MAIN ST, NORTH CITY, NH', 'coordinates': {'x': -77.1, 'y': 38.9}}]
        if address == 'ambiguous':
            matches.append({'matchedAddress': '123 MAIN ST, SOUTH CITY, NH', 'coordinates': {'x': -77.2, 'y': 38.8}})
        if address.startswith('16 Garabedian'):
            matches[0]['matchedAddress'] = '16 GARABEDIAN DR, SALEM, NH, 03079'
        if address.startswith('16 GarabedianWrong'):
            matches[0]['matchedAddress'] = '16 GARABEDIAN DR, SALEM, NH, 03079'
        if address.startswith(('8 Graymoor Woods', '9 Graymoor Woods', '8 N Graymoor Woods', '8 Elsewhere Woods')):
            matches[0]['matchedAddress'] = '8 BRAEMOOR WOODS RD, SALEM, NH, 03079'
        if address.startswith('18 Graymoor Woods'):
            matches = [
                {'matchedAddress': '18 BRAEMOOR WOODS RD, SALEM, NH, 03079', 'coordinates': {'x': -71.2, 'y': 42.7}},
                {'matchedAddress': '18 BRAEMOR WOODS RD, SALEM, NH, 03079', 'coordinates': {'x': -71.21, 'y': 42.71}}]
        if address.startswith('44 Millville Street'):
            matches[0]['matchedAddress'] = '44 MILLVILLE ST, SALEM, NH, 03079'
        if address.startswith('294 N Broadway'):
            matches[0]['matchedAddress'] = '294 N BROADWAY, SALEM, NH, 03079'
        if address == 'invalid': del matches[0]['coordinates']['x']
        if address == 'out-of-range': matches[0]['coordinates']['y'] = 100
        self.send_response(200); self.send_header('Content-Type', 'application/json'); self.end_headers()
        self.wfile.write(json.dumps({'result': {'addressMatches': matches}}).encode())
    def log_message(self, *args): pass
    def do_POST(self):
        if self.headers.get('Transfer-Encoding') == 'chunked':
            raw=b''
            while True:
                size=int(self.rfile.readline().strip(),16)
                if not size:
                    self.rfile.readline(); break
                raw+=self.rfile.read(size); self.rfile.read(2)
        else: raw=self.rfile.read(int(self.headers['Content-Length']))
        data=json.loads(raw)
        model_calls.append({k: data[k] for k in ('model', 'think')} | {'num_predict': data['options']['num_predict'],
                            'contextual': 'relatedCallIndex' in data['format']['required']})
        # Thinking is only ever enabled for /v2/transmission on the experiment server.
        assert self.path == '/api/chat' and data['stream'] is False
        assert data['think'] is False or (data['model'] == 'think-model' and 'relatedCallIndex' in data['format']['required'])
        if 'timeline' in data['format']['required']:
            assert data['options']['num_ctx'] == 8192 and data['think'] is False
            calls = json.loads(data['messages'][-1]['content'])['calls']
            first = calls[0]['text']
            draft = {'headline': 'Smoke detector alarm at 16 Shepherd Ave', 'callType': 'alarm',
                     'summary': 'Engine 1 found nothing showing. A patient was taken to Holy Family. The alarm was reset at 16 Shepherd Ave.',
                     'timeline': [{'callIndex': 0, 'unit': 'Engine 1', 'event': 'Dispatched to the smoke detector at 16 Shepherd Ave'},
                                  {'callIndex': 1, 'unit': 'Engine 1', 'event': 'On scene, nothing showing'},
                                  {'callIndex': 1, 'unit': 'Engine 1', 'event': 'Duplicate entry'},
                                  {'callIndex': 7, 'unit': None, 'event': 'Out of range'},
                                  {'callIndex': 2, 'unit': 'Tower 9', 'event': 'Reset at 99 Fake Street'}]}
            if first.startswith('bad headline'):
                draft['headline'] = 'Structure fire at 99 Elm Street'
            if first.startswith('echo'):
                draft.update(headline='At most 12 words naming the incident type and location',
                             summary='Engine 1 found nothing showing. The incident was resolved with everyone safe. Units confirmed the incident was cleared.')
            retried = 'An earlier draft was rejected' in data['messages'][0]['content']
            if first.startswith('retry'):
                draft['summary'] = 'The alarm was reset at 16 Shepherd Ave.' if retried else 'Holy Family took a patient.'
                if retried: assert 'Family' in data['messages'][0]['content'].split('An earlier draft')[1]
            if first.startswith('swayed'):
                draft.update(headline='Fire at 16 Shepherd Ave', callType='fire')
            if first.startswith('nobody'):
                draft.update(headline='Fall at 29 Hadley Road', callType='medical',
                             summary='Engine 1 went to 29 Hadley Road for a 67 year old female. No units responded, and no outcome was reported. '
                                     'No other units responded, and the alarm was reset.', timeline=[{'callIndex': 0, 'unit': None, 'event': 'No units responded'}])
            if first.startswith('corner'):
                draft.update(headline='Smoke detector at Brady Ave and Green Acre Drive', summary='The alarm was reset.')
            if first.startswith('nothing grounded'):
                draft.update(summary='Tower 9 rescued 4 people.', timeline=[])
            self.send_response(200); self.send_header('Content-Type', 'application/json'); self.end_headers()
            self.wfile.write(json.dumps({'done': True, 'message': {'content': json.dumps(draft)}}).encode())
            return
        contextual = 'relatedCallIndex' in data['format']['required']
        assert data['options']['num_ctx'] == 8192  # one size for every call, or Ollama reloads the model
        ranking = data['format']['required'] == ['selectedMatchIndex']
        transmission = 'callType' in data['format']['required']
        if not ranking and not transmission: assert data['format']['required']==fields
        text=data['messages'][-1]['content']
        if contextual:
            assert 'History context rules' in data['messages'][0]['content']
            message = json.loads(text)
            history, current = message['history'], message['current']
            v2_requests.append(message)
            text = current['text']
            result = dict.fromkeys(fields + ['callType', 'service', 'summary', 'incidentStatus',
                                              'relatedCallIndex', 'locationSource'])
            inherited = dict(address='123 Main St', houseNumber='123', street='Main St')
            if text == 'v2 copy': result['callType'] = 'ignore'
            if text == 'v2 on scene':
                result.update(callType='traffic_stop', summary='Car 12 on scene at the traffic stop at 123 Main St.',
                              incidentStatus='on_scene', relatedCallIndex=len(history) - 1, locationSource='history', **inherited)
            if text == 'v2 invented':
                result.update(callType='other', summary='Update.', relatedCallIndex=0, locationSource='history',
                              address='55 Nowhere Rd', houseNumber='55', street='Nowhere Rd')
            if text == 'v2 mislabeled':
                result.update(callType='other', summary='Update.', relatedCallIndex=0, locationSource='transmission', **inherited)
            if text == 'v2 unrelated':
                result.update(callType='other', summary='Update.', locationSource='transmission', **inherited)
            if text == 'v2 own 9 Pine St':
                result.update(callType='medical', summary='Medical at 9 Pine St.', relatedCallIndex=0,
                              locationSource='transmission', address='9 Pine St', houseNumber='9', street='Pine St')
            if text.startswith('v2 named'):
                result.update(callType='other', summary='Update.', relatedCallIndex=1)
            if text == 'v2 no history':
                assert history == [] and data['format']['properties']['relatedCallIndex'] == {'type': 'null'}
                result.update(callType='medical', summary='Patient having trouble breathing.')
            if text == 'v2 linked no location':
                result.update(callType='other', summary='Car 12 update.', relatedCallIndex=0)
            if text == 'v2 repeat, 123 Main St':
                result.update(callType='traffic_stop', summary='Repeat of the stop at 123 Main St.', relatedCallIndex=0,
                              locationSource='history', **inherited)
            if text == 'v2 echo':
                result.update(callType='traffic_stop', summary='Traffic stop at Taco Bell.', placeName='Taco Bell')
            if text == 'v2 repeat no location, 123 Main St':
                result.update(callType='traffic_stop', summary='Repeat of the stop.', relatedCallIndex=0)
            if text in ('Cell 213.', 'Unit 4-1-7 to the lot behind the bank. Copy.'):
                # A topic-only link to the earlier stop, describing that call instead of this one.
                result.update(callType='traffic_stop', summary='Traffic stop at 123 Main St.', relatedCallIndex=0,
                              locationSource='history', **inherited)
            if text in ('v2 unit unlinked', 'v2 unit unlinked, caller reporting', 'v2 unit unlinked at 9 Pine St'):
                # The model misses the link; the server links by the shared field radio.
                result.update(callType='other', summary='Unit update.')
            if text == 'v2 unit unlinked at 9 Pine St':
                result.update(address='9 Pine St', houseNumber='9', street='Pine St', locationSource='transmission')
            if text.lower().startswith('v2 topic'):
                # The model misses the link; only the words both calls say can make it.
                result.update(callType='other', summary='Update.')
                if 'Pine St' in text: result.update(address='9 Pine St', houseNumber='9', street='Pine St', locationSource='transmission')
            if text == 'v2 route link':
                # A link whose only shared evidence is a road number.
                result.update(callType='traffic_stop', summary='Stop on Route 28.', relatedCallIndex=0)
            if text == 'v2 radio id': result.update(callType='other', summary='Radio 864012 requests a tow.')
            if text == 'v2 bad index': result.update(callType='other', summary='Update.', relatedCallIndex=5)
            if text == 'v2 bad source': result.update(callType='other', summary='Update.', locationSource='elsewhere')
            self.send_response(200); self.send_header('Content-Type', 'application/json'); self.end_headers()
            self.wfile.write(json.dumps({'done': True, 'message': {'content': json.dumps(result)}}).encode())
            return
        if transmission:
            agency = text.splitlines()[0].split(':', 1)[1].strip()
            choices = data['format']['properties']['callType']['enum']
            services = data['format']['properties']['service']['enum']
            if agency == 'police':
                assert 'alarm' not in choices and 'fire' not in choices and 'security_alarm' in choices
                assert services == ['police', None]
            if agency == 'fire':
                assert 'security_alarm' not in choices and 'traffic_stop' not in choices and 'welfare_check' not in choices
                assert services == ['fire', None]
            text = text.split('Transmission text:\n', 1)[1]
            if text == 'unavailable': self.send_error(503); return
            if text == 'timeout': time.sleep(2); return
            result = dict.fromkeys(fields + ['callType', 'service', 'summary', 'incidentStatus'])
            if text == 'traffic stop':
                result.update(callType='traffic_stop', service='police', summary='Traffic stop at 123 Main St.',
                              address='123 Main St', houseNumber='123', street='Main St')
            if text == 'medical':
                result.update(callType='medical', summary='Patient having trouble breathing.')
            if text == 'default probe':
                result.update(callType='other', summary='Incident at 124 Main St.', address='124 Main St',
                              houseNumber='124', street='Main St')
            if text == 'explicit locality, 9 Pine St, Concord, NH':
                result.update(callType='medical', summary='Medical call at 9 Pine St, Concord, NH.', address='9 Pine St',
                              houseNumber='9', street='Pine St', city='Concord', state='NH')
            if text.startswith('business '): result.update(callType='other', summary='Incident at a business.', placeName=text.removeprefix('business '))
            if text == 'welfare policy': result.update(callType='welfare_check', service='fire', summary='Check on a person.')
            if text == 'alarm policy, 43 Woodmeadow Drive': result.update(callType='alarm', service='fire', summary='Residential motion alarm at 43 Woodmeadow Drive.', address='43 Woodmeadow Drive', houseNumber='43', street='Woodmeadow Drive')
            if text == 'fire policy': result.update(callType='fire', service='fire', summary='Reported fire.')
            if text == 'medical policy': result.update(callType='medical', service='fire', summary='Medical complaint.')
            if text == 'security policy': result.update(callType='security_alarm', service='police', summary='Security alarm.')
            if text == 'bad-category': result.update(callType='invented', summary='Test')
            if text == 'Unit 4-1-7 to the lot behind the bank. Copy.':
                result.update(callType='other', summary='Unit 417 sent to the lot behind the bank.', address='The lot behind the')
            if text in ('address junk 60', 'address junk ten code'):
                result.update(callType='other', summary='Update.', address='60' if text.endswith('60') else '10-1')
            if text == 'echo chatter':
                result.update(callType='traffic_stop', summary='Traffic stop at Taco Bell, California, 677-51-John-4', placeName='Taco Bell')
            if text == 'Rescue 2 at 9 Pine St for chest pain':
                result.update(callType='medical', summary='Chest pain at 9 Pine St.', address='9 Pine St', houseNumber='9',
                              street='Pine St', placeName='Rescue 2')
            if text == 'chest pain at 9 Pine St':
                result.update(callType='medical', summary='Chest pain at 9 Pine St.', address='9 Pine St', houseNumber='9',
                              street='Pine St', placeName='Chest pain')
            content = '{}' if text == 'invalid' else json.dumps(result)
            self.send_response(200); self.send_header('Content-Type', 'application/json'); self.end_headers()
            self.wfile.write(json.dumps({'done': True, 'message': {'content': content}}).encode())
            return
        if ranking:
            selection = json.loads(text)
            context = selection['context']
            if context == 'offline': self.send_error(503); return
            if context == 'slow': time.sleep(3); return
            if selection['address'].startswith('Coffee Place'):
                assert len(selection['candidates']) == 1
                assert 'New Hampshire' in selection['candidates'][0]['address']
            selected = 0 if context == 'correction ambiguous' else 1 if context in ('South City', 'auto ambiguous South City') else (99 if context == 'bad-index' else (0 if context == 'business Coffee Place' else None))
            self.send_response(200); self.send_header('Content-Type', 'application/json'); self.end_headers()
            self.wfile.write(json.dumps({'done': True, 'message': {'content': json.dumps({'selectedMatchIndex': selected})}}).encode())
            return
        if text=='unavailable': self.send_error(503); return
        if text=='timeout': time.sleep(2); return
        result=dict.fromkeys(fields)
        if text=='123 Main St': result.update(address=text, houseNumber='123', street='Main St')
        if text in ('guard invented place', 'Coffee Place at 44 Millville Street'):
            result.update(address='44 Millville Street', houseNumber='44', street='Millville Street',
                placeName='Dollar Tree' if text == 'guard invented place' else 'Coffee Place')
        if text == 'Car 12, traffic stop, 123 Main St.': result.update(address='123 Main St', houseNumber='123', street='Main St')
        if text == 'Unit 4-1-7 to the lot behind the bank. Copy.':
            result.update(address='the lot behind the', street=None)
        if text == 'address junk 60': result.update(address='60', houseNumber='60')
        if text == 'address junk ten code': result['address'] = '10-1'
        if text == 'partial street': result.update(address='16 Garabedian', houseNumber='16', street='Garabedian')
        if text == 'wrong partial street': result.update(address='16 GarabedianWrong', houseNumber='16', street='GarabedianWrong')
        if text == 'wrong explicit suffix': result.update(address='16 Garabedian Street', houseNumber='16', street='Garabedian Street')
        if text.startswith('correction '):
            source_house = '9' if text == 'correction number' else ('18' if text == 'correction ambiguous' else '8')
            source_street = {'correction suffix': 'Graymoor Woods Drive', 'correction direction': 'N Graymoor Woods',
                             'correction unrelated': 'Elsewhere Woods'}.get(text, 'Graymoor Woods')
            result.update(address=f'{source_house} {source_street}', houseNumber=source_house, street=source_street, unit='302')
        if text == 'guard place only': result['placeName'] = 'Dollar Tree'
        if text == 'guard wrong number': result.update(address='44 Mismatch Street', houseNumber='44', street='Mismatch Street')
        if text == 'guard wrong street': result.update(address='123 Mismatch Street', houseNumber='123', street='Mismatch Street')

        if text.startswith('auto '):
            query = text.split()[1]
            result.update(address=query, houseNumber='123', street='Main St')
        if text.startswith('business '): result.update(placeName=text.removeprefix('business '))
        if text == '117, copy, stop. Go ahead. 28, Dollar Tree, Mass, 4, Paul, Henry, Edward, 93. Copy.':
            result.update(placeName='Dollar Tree', street='Route 28')
        if text == 'auto long': result['address'] = 'x' * 501
        content='{}' if text=='invalid' else json.dumps(result)
        response={'done':True, 'done_reason':'length' if text=='truncated' else 'stop','message':{'content':content}}
        self.send_response(200); self.send_header('Content-Type','application/json'); self.end_headers()
        self.wfile.write(json.dumps(response).encode())
backend=http.server.ThreadingHTTPServer(('127.0.0.1',0),Backend)
threading.Thread(target=backend.serve_forever,daemon=True).start()
# Obtain an unused application port; the mock backend keeps its own bound port.
with socket.socket() as probe:
    probe.bind(('127.0.0.1', 0))
    app_port = probe.getsockname()[1]
base_url = f'http://127.0.0.1:{app_port}'
assets = tempfile.TemporaryDirectory()
fixture_dir = Path(assets.name)
transcript_file = fixture_dir / 'transcript.txt'
transcript_file.write_text('traffic stop')
(fixture_dir / 'ggml-test.bin').write_bytes(b'fixture')
whisper = fixture_dir / 'whisper-server'
whisper.write_text('''#!/usr/bin/env python3
import http.server, json, os, sys
from pathlib import Path
port = int(sys.argv[sys.argv.index('--port')+1])
class Handler(http.server.BaseHTTPRequestHandler):
    def log_message(self, *args): pass
    def do_GET(self):
        self.send_response(200); self.end_headers(); self.wfile.write(b'{"status":"ok"}')
    def do_POST(self):
        self.rfile.read(int(self.headers['Content-Length']))
        text = Path(os.environ['MOCK_TRANSCRIPT_FILE']).read_text()
        if text == '__CRASH__': os._exit(1)
        if text == '__HTTP500__':
            self.send_response(500); self.end_headers(); self.wfile.write(b'boom'); return
        self.send_response(200); self.send_header('Content-Type','application/json'); self.end_headers()
        self.wfile.write(json.dumps({'text':text}).encode())
http.server.HTTPServer(('127.0.0.1',port),Handler).serve_forever()
''')
whisper.chmod(0o755)
with socket.socket() as probe:
    probe.bind(('127.0.0.1',0)); whisper_port = probe.getsockname()[1]
env=dict(os.environ, Address__OllamaUrl=f'http://127.0.0.1:{backend.server_port}', Correction__Enabled='false',
         ASPNETCORE_ENVIRONMENT='Production', DOTNET_ENVIRONMENT='Production',
         Geocoding__Endpoint=f'http://127.0.0.1:{backend.server_port}/geocoder', Geocoding__TimeoutSeconds='2',
         Geocoding__PlaceEndpoint=f'http://127.0.0.1:{backend.server_port}/places',
         Geocoding__StreetEndpoint=f'http://127.0.0.1:{backend.server_port}/streets',
         Geocoding__Gazetteer__Enabled='false',
         Address__TimeoutSeconds='1', Whisper__WhisperServerBinary=str(whisper),
         Whisper__ModelsDir=str(fixture_dir), Whisper__DefaultModel='test', Whisper__BasePort=str(whisper_port),
         Whisper__UseGpu='false', MOCK_TRANSCRIPT_FILE=str(transcript_file))
with tempfile.TemporaryFile(mode='w+') as log:
    app=subprocess.Popen(['dotnet','bin/Debug/net10.0/OpenScanner.AIServer.dll','--urls',base_url],cwd=ROOT,env=env,stdout=log,stderr=log)
    try:
        for _ in range(100):
            try: urllib.request.urlopen(base_url + '/models'); break
            except (urllib.error.URLError, ConnectionError): time.sleep(.1)
        else:
            log.seek(0)
            raise RuntimeError('Server failed to start: ' + log.read())
        with urllib.request.urlopen(base_url + '/swagger/index.html') as response:
            assert 'Swagger UI' in response.read().decode()
        with urllib.request.urlopen(base_url + '/swagger/v1/swagger.json') as response:
            spec = json.load(response)
        assert set(spec['paths']) == {'/health', '/models', '/transcribe', '/address', '/geocode', '/transmission', '/v2/transmission', '/v2/incident/summary', '/v2/unit-status'}
        for path in ['/transmission', '/v2/transmission']:
            transmission_schema = spec['paths'][path]['post']['responses']['200']['content']['application/json']['schema']
            assert len(transmission_schema['oneOf']) == 2
            assert transmission_schema['oneOf'][1]['maxProperties'] == 0
        v2_ref = spec['paths']['/v2/transmission']['post']['responses']['200']['content']['application/json']['schema']['oneOf'][0]['$ref']
        assert {'relatedCallId', 'locationSource'} <= set(spec['components']['schemas'][v2_ref.split('/')[-1]]['properties'])
        upload = spec['paths']['/transcribe']['post']['requestBody']['content']['multipart/form-data']['schema']
        assert upload['required'] == ['file']
        assert upload['properties']['file']['format'] == 'binary'
        assert set(upload['properties']) == {'file', 'model', 'prompt', 'includeMetadata', 'recordedAt', 'service', 'defaultCity', 'defaultState'}
        assert upload['properties']['includeMetadata']['type'] == 'boolean'
        assert len(spec['paths']['/transcribe']['post']['responses']['200']['content']['application/json']['schema']['oneOf']) == 2
        address = spec['paths']['/address']['post']
        assert 'application/json' in address['requestBody']['content']
        assert set(address['responses']) >= {'200', '400', '502', '503', '504'}
        schema_ref = address['responses']['200']['content']['application/json']['schema']['$ref']
        assert set(spec['components']['schemas'][schema_ref.split('/')[-1]]['properties']) == set(fields) | {'geocode'}
        for path in ['/health', '/models', '/transcribe']:
            operation = next(iter(spec['paths'][path].values()))
            assert operation['responses']['200']['content']['application/json']['schema']
        print('PASS: Swagger UI and OpenAPI routes, upload fields, and response schemas in Production')
        def request(payload, route="/address"):
            req=urllib.request.Request(base_url + route,data=json.dumps(payload).encode(),headers={'Content-Type':'application/json'})
            try:
                with urllib.request.urlopen(req) as r: return r.status,json.load(r)
            except urllib.error.HTTPError as e: return e.code,json.load(e)
        for payload in [{},{'text':''},{'text':' '*4},{'text':'x'*2001}]: assert request(payload)[0]==400
        status,value=request({'text':'123 Main St'}); assert status==200 and value['houseNumber']=='123' and value['city'] is None
        assert value['geocode']['latitude'] == 38.9 and value['geocode']['longitude'] == -77.1
        count = len(geocode_calls)
        assert request({'text':'nothing here'})==(200,dict.fromkeys(fields + ['geocode']))
        assert len(geocode_calls) == count
        status, value = request({'text': 'auto long'})
        assert status == 200 and value['geocode'] is None and len(geocode_calls) == count
        for text,status in [('invalid',502),('truncated',502),('unavailable',503),('timeout',504)]:
            assert request({'text':text})[0]==status, text
        def transmission(text, service=None):
            return request({'text': text, 'service': service}, '/transmission')
        count = len(geocode_calls) + len(place_calls)
        for text in ['copy', "I'm out", 'roger']:
            assert transmission(text, 'police') == (200, {})
        assert len(geocode_calls) + len(place_calls) == count
        assert transmission('', 'fire')[0] == 400
        assert transmission('test', 'ems')[0] == 400
        assert transmission('welfare policy', 'fire')[1]['callType'] == 'public_assistance'
        assert transmission('welfare policy', 'police')[1]['callType'] == 'welfare_check'
        assert transmission('welfare policy')[1]['callType'] == 'public_assistance'
        result = transmission('alarm policy, 43 Woodmeadow Drive', 'police')[1]
        assert result['service'] == 'police' and result['callType'] == 'security_alarm'
        assert result['location']['houseNumber'] == '43'
        assert transmission('alarm policy, 43 Woodmeadow Drive', 'fire')[1]['callType'] == 'alarm'
        assert transmission('security policy', 'fire')[1]['callType'] == 'other'
        assert transmission('fire policy', 'police')[1]['callType'] == 'other'
        assert transmission('medical policy', 'police')[1]['callType'] == 'other'
        assert transmission('medical policy', 'fire')[1]['callType'] == 'medical'
        assert transmission('traffic stop', 'police')[1]['callType'] == 'traffic_stop'
        status, value = transmission('traffic stop', ' FIRE ')
        assert status == 200 and value['service'] == 'fire' and value['callType'] == 'other'
        assert value['location']['houseNumber'] == '123' and value['location']['geocode']['latitude'] == 38.9
        status, value = transmission('medical')
        assert status == 200 and value['callType'] == 'medical' and value['service'] is None
        assert all(v is None for v in value['location'].values())
        for text, expected in [('invalid', 502), ('bad-category', 502), ('unavailable', 503), ('timeout', 504)]:
            assert transmission(text)[0] == expected
        print('PASS: transmission metadata, service override, empty chatter, location enrichment, validation and failures')
        def v2(text, history=None, **extra):
            body = {'transmission': {'text': text, 'timestamp': '2026-11-28T14:05:00Z', 'sourceId': 1201,
                                     'sourceAlias': 'Car 12', 'talkgroupId': 3, 'talkgroupAlias': 'PD Main'},
                    'service': 'police', **extra}
            if history is not None: body['history'] = history
            return request(body, '/v2/transmission')
        stop = {'id': 'log_1', 'text': 'Car 12, traffic stop, 123 Main St.', 'timestamp': '2026-11-28T14:04:00Z',
                'sourceId': 1201, 'sourceAlias': 'Car 12', 'talkgroupId': 3, 'callType': 'traffic_stop',
                'summary': 'Traffic stop at 123 Main St.'}
        older = {'id': 'log_0', 'text': 'Dispatch, radio check.', 'timestamp': '2026-11-28T13:59:00Z', 'sourceId': 1}
        # v1 is unchanged by v2: same 4096-token context (asserted by the mock) and shape.
        assert set(transmission('traffic stop', 'police')[1]) == {'callType', 'service', 'summary', 'incidentStatus', 'location'}
        assert v2('v2 copy', [stop]) == (200, {})
        status, value = v2('v2 on scene', [stop, older])
        assert status == 200 and value['relatedCallId'] == 'log_1' and value['locationSource'] == 'history', value
        assert value['incidentStatus'] == 'on_scene' and value['service'] == 'police'
        assert value['location']['houseNumber'] == '123' and value['location']['geocode']['latitude'] == 38.9
        sent = v2_requests[-1]
        assert [h['text'] for h in sent['history']] == [older['text'], stop['text']], 'history sorted oldest first'
        assert sent['history'][1] == {'index': 1, 'secondsBeforeCurrent': 60, 'speaker': 'Car 12',
            'earlierCallType': 'traffic_stop', 'units': ['Car 12'],
            'sharesUnitWithCurrent': True, 'earlierSummary': 'Traffic stop at 123 Main St.', 'text': stop['text']}
        # Unnamed radios are never shown to the model as IDs, only as whether the calls share one.
        assert sent['history'][0] == {'index': 0, 'secondsBeforeCurrent': 360, 'differentUnits': True, 'text': older['text']}
        assert sent['current'] == {'speaker': 'Car 12', 'talkgroup': 'PD Main', 'units': ['Car 12'], 'text': 'v2 on scene'}
        assert sent['serviceContext'] == 'police'
        count = len(geocode_calls) + len(place_calls)
        # Another car's stop: no shared radio, so nothing links it.
        other_stop = dict(stop, sourceId=1301, sourceAlias='Car 13')
        status, value = v2('v2 unrelated', [other_stop])
        assert status == 200 and value['locationSource'] is None, value
        assert all(v is None for v in value['location'].values()), value
        assert len(geocode_calls) + len(place_calls) == count, 'dropped locations are not geocoded'
        # An invented inherited address is dropped; the linked call's real one is used instead.
        status, value = v2('v2 invented', [stop])
        assert value['locationSource'] == 'history' and value['location']['address'] == '123 Main St', value
        assert v2('v2 unrelated', [other_stop])[1]['relatedCallId'] is None
        status, value = v2('v2 mislabeled', [stop])
        assert value['locationSource'] == 'history' and value['location']['address'] == '123 Main St'
        status, value = v2('v2 own 9 Pine St', [stop])
        assert value['locationSource'] == 'transmission' and value['location']['address'] == '9 Pine St'
        # Another number on another street is another incident, even from the same radio...
        assert value['relatedCallId'] is None and value['summary'] == 'Medical at 9 Pine St.', value
        # ...also when only the client's stored address says where the earlier call was.
        follow = dict(stop, text='Car 12 on scene.', address='123 Main St', incidentId='log_0', incidentStatus='on_scene')
        assert v2('v2 own 9 Pine St', [follow])[1]['relatedCallId'] is None
        assert v2('v2 own 9 Pine St', [dict(follow, address=None)])[1]['relatedCallId'] == 'log_1'
        # One address heard two ways is still one address: the street or the number may differ.
        for heard in ['Car 12, stop, 9 Vine St.', 'Car 12, stop, 90 Pine St.', 'Car 12, stop, 14 Pined Road.', 'Car 12, stop, the 9-Burchell Court.']:
            assert v2('v2 own 9 Pine St', [dict(stop, text=heard)])[1]['relatedCallId'] == 'log_1', heard
        # A town or a word like "Road" in both calls is no evidence.
        def named(text, earlier, **extra):
            return request({'service': 'police', 'history': [
                dict(older, text='Radio check.'), dict(stop, text=earlier, sourceId=1, sourceAlias=None)], 'transmission': {
                'text': text, 'timestamp': '2026-11-28T14:05:00Z', 'sourceId': 1}, **extra}, '/v2/transmission')[1]
        assert named('v2 named, the Walmart lot', 'Checking the Walmart entrance.')['relatedCallId'] == 'log_1'
        assert named('v2 named, 8, Birch Court', 'Engine 2, the 8-Burchell Court.')['relatedCallId'] == 'log_1'
        assert named('v2 named, plate 555-0199', 'New Hampshire, 555-0199.')['relatedCallId'] == 'log_1'
        assert named('v2 named, West Road is clear', 'Two vehicles off West Road.')['relatedCallId'] == 'log_1'
        assert 'relatedCallId' not in named('v2 named, Hill Road', 'Checking Mill Road.')
        # A tower ladder answers by its short name, but another ladder is another truck.
        for dispatched in ('Engine 2, Tower Ladder 1, respond.', 'Tower, Ladder 1, respond.'):
            assert named('v2 named, Tower 1 can handle.', dispatched)['relatedCallId'] == 'log_1', dispatched
            assert v2_requests[-1]['history'][1]['text'].endswith('Tower 1, respond.'), v2_requests[-1]
        for dispatched in ('Tower Ladder 2, respond.', 'Ladder 1, respond.'):
            assert 'relatedCallId' not in named('v2 named, Tower 1 can handle.', dispatched), dispatched
        assert named('v2 named, for Rockingham', 'Calling Rockingham now.')['relatedCallId'] == 'log_1'
        # A detail that follows moments later is linked by one rare word or two uncommon ones...
        swerving = 'Vehicle swerving all over the roadway.'
        pressure = '28 Brook Street, second floor, for blood pressure.'
        assert named('v2 topic, the complaint is swerving.', swerving)['relatedCallId'] == 'log_1'
        assert named('v2 topic, that car swerved again.', swerving)['relatedCallId'] == 'log_1'
        assert named('v2 topic, says the blood pressure is high.', pressure)['relatedCallId'] == 'log_1'
        # ...but not by one familiar word, everyday words, or the name of the channel's town.
        assert named('v2 topic, there is blood.', pressure)['relatedCallId'] is None
        assert named('v2 topic, the vehicle on the street.', 'Black vehicle on the street.')['relatedCallId'] is None
        assert named('v2 topic, Tewksbury calling.', 'Go ahead, Tewksbury.')['relatedCallId'] == 'log_1'
        assert named('v2 topic, Tewksbury calling.', 'Go ahead, Tewksbury.', defaultCity='Tewksbury', defaultState='MA')['relatedCallId'] is None
        # A call that says where explains the one just before it that did not.
        def explains(**change):
            earlier = dict(stop, text=swerving, sourceId=1, sourceAlias=None, **change)
            return request({'service': 'police', 'history': [earlier], 'transmission': {
                'text': 'v2 topic, swerving at 9 Pine St', 'timestamp': '2026-11-28T14:05:00Z', 'sourceId': 1}}, '/v2/transmission')[1]
        assert explains()['earlierCallIds'] == ['log_1'] == explains(incidentId='log_1')['earlierCallIds']
        for change in ({'incidentId': 'log_0'}, {'address': '4 Oak St'}, {'callType': None}, {'timestamp': '2026-11-28T14:01:30Z'}):
            assert 'earlierCallIds' not in explains(**change), change
        assert 'earlierCallIds' not in named('v2 topic, the complaint is swerving.', swerving)
        # The same house number on a street that sounds the same is one address, whatever the model linked.
        def at_address(text, first, second, when='2026-11-28T14:04:00Z', type='medical'):
            return request({'service': 'fire', 'history': [
                dict(stop, id='log_a', text=first, sourceId=1, sourceAlias=None, timestamp=when, callType=type),
                dict(stop, id='log_b', text=second, sourceId=1, sourceAlias=None, timestamp='2026-11-28T14:04:30Z', callType='medical')],
                'transmission': {'text': text, 'timestamp': '2026-11-28T14:05:00Z', 'sourceId': 1}}, '/v2/transmission')[1].get('relatedCallId')
        lift, averill = 'Ambulance 5, 73 East Haverhill Street, second floor.', 'Ambulance 3, 14 Averill Street, outside.'
        for kind in ('v2 named', 'v2 topic'):
            assert at_address(f'{kind}, going to be 73 East Averill Street.', lift, averill) == 'log_a', kind
        assert at_address('v2 named, going to be 14 Averill Street.', lift, averill) == 'log_b'
        # Not another number or street, a call long ago, or one that was no incident.
        assert at_address('v2 topic, going to be 75 East Averill Street.', lift, averill) != 'log_a'
        assert at_address('v2 topic, going to be 73 Bodwell Street.', lift, averill) != 'log_a'
        assert at_address('v2 topic, going to be 73 East Averill Street.', lift, averill, when='2026-11-28T13:45:00Z') != 'log_a'
        assert at_address('v2 topic, going to be 73 East Averill Street.', lift, averill, type=None) != 'log_a'
        # An officer's number links for ten minutes, unless the officer cleared or it is a road.
        officer = '642, start towards the beach for a missing man.'
        def police(text, earlier=officer, service='police', at='2026-11-28T13:57:00Z', **change):
            status, value = request({'service': service, 'history': [dict(stop, text=earlier, sourceId=1, sourceAlias=None, timestamp=at, callType='other', **change)],
                'transmission': {'text': text, 'timestamp': '2026-11-28T14:05:00Z', 'sourceId': 1}}, '/v2/transmission')
            assert status == 200, value
            return value.get('relatedCallId')
        assert police('v2 topic. 642. He just swam in.') == 'log_1' == police('v2 topic. 6-4-2, he just swam in.')
        assert police('v2 topic. 643. He just swam in.') is None and police('v2 topic. 642. He just swam in.', '642, clear.') is None
        assert police('v2 topic. 642. He just swam in.', at='2026-11-28T13:54:00Z') is None
        assert police('v2 topic. 101, a car is stopped.', '101, a truck went off on 101.') is None
        assert police('v2 topic. 642. He just swam in.', service='fire') is None
        # Belonging to nothing, a hail or a license read out is no incident; a word about an event keeps it.
        for text in ('V2 TOPIC. Rockingham, Danville, 142.', 'V2 TOPIC. Active and negative, expires in 2028.'):
            assert request({'service': 'police', 'transmission': {'text': text}}, '/v2/transmission') == (200, {}), text
        for text in ('V2 TOPIC. Danville, Fire, 142.', 'V2 TOPIC. Danville, Oak Street.', 'V2 TOPIC. The dog ran away.'):
            assert request({'service': 'police', 'transmission': {'text': text}}, '/v2/transmission')[1]['callType'] == 'other', text
        # Nor when the call gives its own address, comes minutes later, or the earlier one was chatter.
        assert named('v2 topic, swerving at 9 Pine St', swerving)['relatedCallId'] is None
        for change in ({'timestamp': '2026-11-28T14:01:30Z'}, {'callType': None}):
            earlier = dict(stop, text=swerving, sourceId=1, sourceAlias=None, **change)
            status, value = request({'service': 'police', 'history': [earlier], 'transmission': {
                'text': 'v2 topic, the complaint is swerving.', 'timestamp': '2026-11-28T14:05:00Z', 'sourceId': 1}}, '/v2/transmission')
            assert status == 200 and value['relatedCallId'] is None, (change, value)
        assert 'relatedCallId' not in named('v2 named, for Rockingham', 'Calling Rockingham now.', defaultCity='Rockingham', defaultState='NH')
        status, value = v2('v2 no history', service=None)
        assert status == 200 and value['callType'] == 'medical' and value['relatedCallId'] is None
        # Linked but the model copied neither the address nor a specific type: the server
        # extracts the related call's own location and takes its stored call type.
        status, value = v2('v2 linked no location', [stop])
        assert status == 200 and value['relatedCallId'] == 'log_1' and value['locationSource'] == 'history', value
        assert value['callType'] == 'traffic_stop' and value['location']['geocode']['latitude'] == 38.9
        status, value = v2('v2 linked no location', [dict(stop, callType='medical')])
        assert value['callType'] == 'other', 'a stored type not allowed on the channel is not inherited'
        # A location spoken now is credited to this call, even when the related call said it too.
        status, value = v2('v2 repeat, 123 Main St', [stop])
        assert value['locationSource'] == 'transmission' and value['relatedCallId'] == 'log_1', value
        # The fallback extraction from the related call is credited to this call when it repeats the location.
        status, value = v2('v2 repeat no location, 123 Main St', [stop])
        assert value['locationSource'] == 'transmission' and value['location']['houseNumber'] == '123', value
        # A link with no shared unit, number, street, place or field radio is rejected and the call
        # is analyzed alone: chatter stays chatter, and an unrelated call keeps its own facts.
        def from_dispatch(text):
            return request({'service': 'police', 'history': [stop], 'transmission': {
                'text': text, 'timestamp': '2026-11-28T14:05:00Z', 'sourceId': 1, 'sourceAlias': 'Dispatch'}},
                '/v2/transmission')
        assert from_dispatch('Cell 213.') == (200, {})
        status, value = from_dispatch('Unit 4-1-7 to the lot behind the bank. Copy.')
        assert value['relatedCallId'] is None and value['callType'] == 'other' and value['summary'].startswith('Unit 417'), value
        assert value['location']['address'] is None, 'a cut-off phrase is not an address'
        # Bare numbers and ten-codes are not addresses.
        for text in ['address junk 60', 'address junk ten code']:
            status, value = transmission(text, 'police')
            assert status == 200 and value['location']['address'] is None, value
        # Copied prompt examples are treated as routine chatter.
        assert v2('v2 echo', [stop]) == (200, {})
        assert transmission('echo chatter', 'police') == (200, {})
        # A radio unit or an incident description is never a place name.
        for text in ['Rescue 2 at 9 Pine St for chest pain', 'chest pain at 9 Pine St']:
            status, value = transmission(text, 'fire')
            assert status == 200 and value['location']['placeName'] is None and value['location']['houseNumber'] == '9', value
        assert v2('v2 bad index', [stop])[0] == 502
        # Field radios come from the speaker chain: sourceId is the console that keyed last.
        def radio_call(text, chain, **extra):
            return {'text': text, 'timestamp': '2026-11-28T14:05:00Z', 'sourceId': 1, 'sourceAlias': 'Dispatch',
                    'speakerChain': chain, **extra}
        car12 = [{'id': 864012, 'alias': 'Car 12'}, {'id': 1, 'console': True}]
        dispatched = {'id': 'd1', 'text': 'Car 12, traffic stop, 123 Main St.', 'timestamp': '2026-11-28T14:01:00Z',
                      'sourceId': 1, 'sourceAlias': 'Dispatch', 'speakerChain': '864012 → 1', 'callType': 'traffic_stop',
                      'speakers': car12}
        def unit_v2(current, history):
            return request({'service': 'police', 'transmission': current, 'history': history}, '/v2/transmission')
        status, value = unit_v2(radio_call('v2 unit unlinked', None, speakers=car12), [dispatched])
        assert status == 200 and value['relatedCallId'] == 'd1' and value['callType'] == 'traffic_stop', value
        assert value['locationSource'] == 'history' and value['location']['houseNumber'] == '123', value
        assert v2_requests[-1]['history'][0]['sharesUnitWithCurrent'] is True
        assert v2_requests[-1]['current']['units'] == ['Car 12'], v2_requests[-1]['current']
        # From the chain alone, two calls cannot confirm an unnamed radio is a unit rather than a quiet console...
        unnamed = dict(dispatched, speakers=None)
        status, value = unit_v2(radio_call('v2 unit unlinked', '864012 → 1'), [unnamed])
        assert value['relatedCallId'] is None and 'units' not in v2_requests[-1]['current'], value
        assert '864012' not in json.dumps(v2_requests[-1]), v2_requests[-1]
        # Summaries stored before IDs were withheld are cleaned before the model can copy them.
        for stored, cleaned in [
                ('Radio 864012 requests a tow.', 'Unit requests a tow.'),
                ('Dispatch advises radio 864012 to call 208.', 'Dispatch advises a unit to call 208.'),
                ('197 (radio 864012) reports a stop.', '197 reports a stop.'),
                ('Unit 864012 at 123 Main St.', 'Unit at 123 Main St.'),
                ('Dispatch advises radio 7 is down.', 'Dispatch advises radio 7 is down.'),
                ('Plate 5484289 at 1234 Main St.', 'Plate 5484289 at 1234 Main St.')]:
            unit_v2(radio_call('v2 unit unlinked', '864012 → 1'),
                    [dict(unnamed, summary=stored, text=unnamed['text'] + ' Radio 7 is down.')])
            assert v2_requests[-1]['history'][0]['earlierSummary'] == cleaned, v2_requests[-1]['history'][0]
        # An ID the model writes anyway is removed from the summary.
        status, value = unit_v2(radio_call('v2 radio id', '864012 → 1'), [])
        assert status == 200 and value['summary'] == 'Unit requests a tow.', value
        # ...but a busier history can: the console answers several radios, the unit is rarely heard.
        chatter = [radio_call(f'Radio check {n}.', f'8640{n}0 → 1', id=f'r{n}', timestamp=f'2026-11-28T14:02:0{n}Z')
                   for n in range(1, 6)]
        status, value = unit_v2(radio_call('v2 unit unlinked', '864012 → 1'), [unnamed, *chatter])
        assert value['relatedCallId'] == 'd1', value
        # A different radio, a cleared unit, a new dispatch or another location is not auto-linked.
        for current, history in [
                (radio_call('v2 unit unlinked', None, speakers=[{'id': 864099, 'alias': 'Car 99'}]), [dispatched]),
                (radio_call('v2 unit unlinked', None, speakers=car12),
                 [dispatched, radio_call('Car 12 clear.', None, speakers=car12, id='d2', timestamp='2026-11-28T14:03:00Z')]),
                (radio_call('v2 unit unlinked, caller reporting', None, speakers=car12), [dispatched]),
                (radio_call('v2 unit unlinked at 9 Pine St', None, speakers=car12), [dispatched]),
                (radio_call('v2 unit unlinked', None, speakers=car12, timestamp='2026-11-28T15:30:00Z'), [dispatched])]:
            status, value = unit_v2(current, history)
            assert status == 200 and value['relatedCallId'] is None, (current['text'], value)
        # A model link between different field radios that share only a road number is rejected.
        stop28 = dict(dispatched, text='Stop on Route 28, plate 548-4289.')
        assert unit_v2(radio_call('v2 route link', '864099 → 1'), [stop28]) == (200, {}), 'rejected, then chatter alone'
        status, value = unit_v2(radio_call('v2 route link', None, speakers=car12), [stop28])
        assert value['relatedCallId'] == 'd1', 'a shared field radio supports the link'
        incident = [
            {'id': 'c0', 'text': 'Fire alarm to Engine 1, smoke detector at 16 Shepherd Ave.', 'timestamp': '2026-11-28T14:01:00Z',
             'sourceAlias': 'Dispatch', 'callType': 'alarm', 'incidentStatus': 'dispatched', 'address': '16 Shepherd Ave'},
            {'id': 'c1', 'text': 'Engine 1 on scene, nothing showing.', 'timestamp': '2026-11-28T14:05:00Z',
             'sourceAlias': 'Engine 1', 'incidentStatus': 'on_scene'},
            {'id': 'c2', 'text': 'Alarm reset, companies available.', 'timestamp': '2026-11-28T14:20:00Z',
             'sourceAlias': 'Engine 1', 'incidentStatus': 'cleared'}]
        def summarize(calls, **extra):
            return request({'calls': calls, 'service': 'fire', **extra}, '/v2/incident/summary')
        status, value = summarize(list(reversed(incident)))   # ordered by timestamp on the server
        assert status == 200, value
        assert value['headline'] == 'Smoke detector alarm at 16 Shepherd Ave' and value['callType'] == 'alarm'
        assert value['summary'] == 'Engine 1 found nothing showing. The alarm was reset at 16 Shepherd Ave.', value['summary']
        assert [(t['callId'], t['unit']) for t in value['timeline']] == [('c0', 'Engine 1'), ('c1', 'Engine 1')], value['timeline']
        assert value['timeline'][1]['time'] == '2026-11-28T14:05:00Z'
        assert value['status'] == 'cleared' and value['units'] == ['Engine 1'], value
        # One sentence, one duplicate and one ungrounded entry (the out-of-range one never reaches it).
        assert value['omitted'] == 3, value['omitted']
        bad = [dict(incident[0], text='bad headline. ' + incident[0]['text']), *incident[1:]]
        assert summarize(bad)[1]['headline'] == 'Alarm at 16 Shepherd Ave'
        assert summarize([dict(incident[0], text='nothing grounded.')])[0] == 502
        # Told what nobody said, the model gets one more try; the better draft is used.
        status, value = summarize([dict(incident[0], text='retry. ' + incident[0]['text']), *incident[1:]])
        assert value['summary'] == 'The alarm was reset at 16 Shepherd Ave.', value
        # Still nothing: the dispatch call's own summary.
        status, value = summarize([dict(incident[0], text='nothing grounded. ' + incident[0]['text'], summary='Smoke detector at 16 Shepherd Ave.')])
        assert status == 200 and value['summary'] == 'Smoke detector at 16 Shepherd Ave.', value
        # The calls' own types outvote one reading of the whole incident, and the headline follows.
        status, value = summarize([dict(incident[0], text='swayed. ' + incident[0]['text']), dict(incident[1], callType='alarm'), incident[2]])
        assert value['callType'] == 'alarm' and value['headline'] == 'Alarm at 16 Shepherd Ave', value
        # An alarm that becomes a fire is a fire once most calls say so.
        burning = [dict(incident[1], id=f'f{i}', text='Engine 1, heavy smoke, working fire.', callType='fire') for i in range(2)]
        assert summarize([dict(incident[0], text='swayed. ' + incident[0]['text']), *burning])[1]['callType'] == 'fire'
        # Nobody said that nobody came; the map spells the street; an age read digit by digit is one number.
        fall = dict(incident[0], text="nobody. Engine 1, 29 Hadley Road, a 67- that's 6-7 year old female fell.", callType='medical',
                    address='29 Hadley Road', matchedAddress='29 HAWLEY RD, WINDHAM, NH, 03087')
        status, value = summarize([fall, *incident[1:]])
        assert value['summary'] == 'Engine 1 went to 29 Hawley Rd for a 67 year old female. The alarm was reset.', value
        assert value['headline'] == 'Fall at 29 Hawley Rd' and value['timeline'] == [], value
        assert summarize([dict(fall, matchedAddress=None), *incident[1:]])[1]['headline'] == 'Fall at 29 Hadley Road'
        assert summarize([dict(fall, matchedAddress='29 MAIN ST, SALEM, NH'), *incident[1:]])[1]['headline'] == 'Fall at 29 Hadley Road', 'another street'
        # ...unless someone did say it.
        assert 'No units responded' in summarize([fall, dict(incident[1], text='No units available.'), incident[2]])[1]['summary']
        corner = dict(incident[0], text='corner. Smoke detector, Brady Ave and Green Acre Drive.', matchedAddress='31 CROSS ST, SALEM, NH')
        assert summarize([corner, *incident[1:]])[1]['headline'] == 'Smoke detector at 31 Cross St'
        assert summarize([dict(corner, matchedAddress='31 BRADY AVE, SALEM, NH'), *incident[1:]])[1]['headline'].endswith('Brady Ave and Green Acre Drive')
        # Echoed instructions and invented outcomes are dropped.
        echo = [dict(incident[0], text='echo, 12. ' + incident[0]['text']), *incident[1:]]
        status, value = summarize(echo)
        assert value['headline'] == 'Alarm at 16 Shepherd Ave', value
        assert value['headline'] != 'At most 12 words naming the incident type and location'
        assert value['summary'] == 'Engine 1 found nothing showing.', value['summary']
        for calls, extra in [([], {}), ([incident[0]] * 2, {}), ([dict(incident[0], id=None)], {}),
                             ([dict(incident[0], id=f'x{i}') for i in range(21)], {}),
                             ([dict(incident[0], id=f'x{i}', text='y' * 2000) for i in range(5)], {}),
                             ([dict(incident[0], incidentStatus='arrived')], {}),
                             ([dict(incident[0], timestamp='soon')], {}), ([incident[0]], {'service': 'ems'})]:
            assert summarize(calls, **extra)[0] == 400, (calls[:1], extra)
        assert v2('v2 bad source', [stop])[0] == 502
        for body in [{}, {'transmission': None}, {'transmission': {'text': ' '}}, {'transmission': {'text': 'x' * 2001}},
                     {'transmission': {'text': 'ok', 'timestamp': 'not a time'}},
                     {'transmission': {'text': 'ok', 'sourceAlias': 'a' * 101}},
                     {'transmission': {'text': 'ok'}, 'history': [stop] * 11},
                     {'transmission': {'text': 'ok'}, 'history': [dict(stop, text='x' * 2000)] * 4},
                     {'transmission': {'text': 'ok'}, 'history': [None]},
                     {'transmission': {'text': 'ok'}, 'history': [{'id': 'a', 'text': ''}]},
                     {'transmission': {'text': 'ok', 'timestamp': '2026-11-28T14:00:00Z'}, 'history': [stop]},
                     {'transmission': {'text': 'ok'}, 'history': [dict(stop, incidentStatus='arrived')]},
                     {'transmission': {'text': 'ok'}, 'history': [dict(stop, address='a' * 201)]},
                     {'transmission': {'text': 'ok'}, 'history': [dict(stop, incidentId='a' * 101)]},
                     {'transmission': {'text': 'ok'}, 'service': 'ems'},
                     {'transmission': {'text': 'ok'}, 'defaultCity': 'Salem, NH'},
                     {'transmission': {'text': 'ok', 'speakers': [{'alias': 'Car 12'}]}},
                     {'transmission': {'text': 'ok', 'speakers': [{'id': 1}] * 33}},
                     {'transmission': {'text': 'ok'}, 'history': [dict(stop, speakers=[{'id': 1, 'alias': 'a' * 101}])]}]:
            assert request(body, '/v2/transmission')[0] == 400, body
        print('PASS: /v2/transmission history linking, inherited-location checks, radio identities, ordering and validation')
        # Per-request defaults apply to lookups only and never leak into another request.
        for route, text in [('/transmission', 'traffic stop'), ('/address', '123 Main St')]:
            for city in (['Derry', 'Windham'] if route == '/transmission' else ['Hudson', 'Londonderry']):
                count = len(geocode_calls)
                status, value = request({'text': text, 'defaultCity': city, 'defaultState': 'NH'}, route)
                assert status == 200 and len(geocode_calls) == count + 1
                assert geocode_calls[-1][0].endswith(', ' + city + ', NH')
                assert (value['location'] if route == '/transmission' else value)['city'] is None
        assert request({'text': 'default probe'}, '/transmission')[0] == 200
        assert geocode_calls[-1][0] == '124 Main St, Salem, NH'
        status, value = request({'text': 'explicit locality, 9 Pine St, Concord, NH', 'defaultCity': 'Derry', 'defaultState': 'MA'}, '/transmission')
        assert status == 200 and geocode_calls[-1][0] == '9 Pine St, Concord, NH'
        assert value['location']['city'] == 'Concord'
        status, value = request({'text': 'business Coffee Place', 'defaultCity': 'Concord', 'defaultState': 'NH'}, '/transmission')
        assert status == 200 and value['location']['city'] == 'Concord'
        for route in ['/address', '/transmission']:
            assert request({'text': 'test', 'defaultCity': 'x'*101}, route)[0] == 400
            assert request({'text': 'test', 'defaultState': 'NH, MA'}, route)[0] == 400
        def transcribe(text, **options):
            transcript_file.write_text(text)
            boundary = 'openscanner-test-boundary'
            parts = []
            for name, value in options.items():
                parts.append(f'--{boundary}\r\nContent-Disposition: form-data; name="{name}"\r\n\r\n{value}\r\n')
            parts.append(f'--{boundary}\r\nContent-Disposition: form-data; name="file"; filename="sample.wav"\r\nContent-Type: audio/wav\r\n\r\nfixture\r\n--{boundary}--\r\n')
            req = urllib.request.Request(base_url+'/transcribe', data=''.join(parts).encode(),
                headers={'Content-Type': 'multipart/form-data; boundary='+boundary})
            try:
                with urllib.request.urlopen(req, timeout=15) as response: return response.status, json.load(response)
            except urllib.error.HTTPError as error: return error.code, json.load(error)
        assert transcribe('traffic stop') == (200, {'text':'traffic stop'})
        status, result = transcribe('traffic stop', includeMetadata='true', service='police', defaultCity='Pelham', defaultState='NH')
        assert status == 200 and result['metadata']['callType'] == 'traffic_stop' and result['metadataError'] is None
        assert geocode_calls[-1][0] == '123 Main St, Pelham, NH'
        assert result['metadata']['location']['city'] is None
        for text in ['copy', 'roger', '']:
            assert transcribe(text, includeMetadata='true')[1] == {'text':text, 'metadata':{}, 'metadataError':None}
        for text in ['unavailable', 'invalid', 'timeout', 'x'*2001]:
            status, result = transcribe(text, includeMetadata='true')
            assert status == 200 and result['text'] == text and result['metadata'] is None and result['metadataError']
        assert transcribe('copy', includeMetadata='maybe')[0] == 400
        assert transcribe('copy', service='ems')[0] == 400
        assert transcribe('copy', defaultCity='x'*101)[0] == 400
        # Failures must be distinguishable from silence, never a 200 with empty text.
        assert transcribe('copy', model='not-installed')[0] == 400
        assert transcribe('copy', model='../escape')[0] == 400
        status, result = transcribe('__HTTP500__')
        assert status == 502 and 'error' in result, (status, result)
        # A crashed whisper-server child is replaced on the next request.
        status, result = transcribe('__CRASH__')
        assert status == 502 and 'error' in result, (status, result)
        assert transcribe('traffic stop') == (200, {'text':'traffic stop'})
        # Blank service means "not supplied" on every endpoint.
        assert transcribe('copy', service='')[0] == 200
        assert request({'text': 'copy', 'service': ''}, '/transmission')[0] == 200
        print('PASS: whisper model/inference failures, crash recovery, and blank service handling')
        print('PASS: request locality precedence/isolation, optional audio metadata, text preservation, validation and failures')
        def geocode(address, context=None):
            return request({'address': address, 'context': context}, '/geocode')
        for address in [None, '', ' ', 'x'*501]: assert geocode(address)[0] == 400
        assert geocode('123 Main St', 'x'*2001)[0] == 400
        status, result = geocode('123 Main St & test')
        assert status == 200 and result['selectedMatch']['latitude'] == 38.9
        assert result['selectedMatch']['longitude'] == -77.1 and result['selectionStatus'] == 'single_match'
        count = len(geocode_calls)
        assert geocode(' 123 MAIN ST & TEST ')[1] == result and len(geocode_calls) == count
        status, result = geocode('missing')
        assert status == 200 and not result['found'] and result['matches'] == [] and result['selectedMatch'] is None
        count = len(geocode_calls)
        assert geocode('missing')[0] == 200 and len(geocode_calls) == count
        for text, status in [('invalid', 502), ('out-of-range', 502), ('unavailable', 503), ('timeout', 504)]:
            assert geocode(text)[0] == status, text
        # Same cached candidates, different contexts: selections must not leak between requests.
        status, result = geocode('ambiguous', 'South City')
        assert status == 200 and len(result['matches']) == 2 and result['selectedMatchIndex'] == 1
        assert result['selectedMatch']['longitude'] == -77.2 and result['selectionStatus'] == 'llm_selected'
        for context, expected in [(None, 'ambiguous'), ('bad-index', 'llm_unavailable'), ('offline', 'llm_unavailable'), ('slow', 'llm_unavailable')]:
            status, result = geocode('ambiguous', context)
            assert status == 200 and result['selectedMatch'] is None and result['selectionStatus'] == expected
            assert len(result['matches']) == 2
        # Automatic enrichment shares the same resolver and preserves extraction on failure.
        status, value = request({'text': 'auto ambiguous South City'})
        assert status == 200 and value['geocode']['longitude'] == -77.2
        assert value['address'] == 'ambiguous'
        for text in ['auto ambiguous', 'auto missing', 'auto invalid', 'auto unavailable', 'auto timeout']:
            status, value = request({'text': text})
            assert status == 200 and value['geocode'] is None and value['houseNumber'] == '123', text
        # A verified local entry resolves without using fuzzy place search.
        directory_place_count = len(place_calls)
        status, value = request({'text': '117, copy, stop. Go ahead. 28, Dollar Tree, Mass, 4, Paul, Henry, Edward, 93. Copy.'})
        assert status == 200 and value['placeName'] == 'Dollar Tree' and value['houseNumber'] == '294'
        assert value['street'] == 'N Broadway' and value['city'] == 'Salem' and value['state'] == 'NH'
        assert value['geocode'] is not None and len(place_calls) == directory_place_count
        status, value = request({'text': 'business Coffee Place'})
        assert status == 200 and value['geocode']['latitude'] == 42.8
        assert value['address'] == '10 Main Street, Salem, New Hampshire, 03079'
        assert value['houseNumber'] == '10' and 'OpenStreetMap' in value['geocode']['attribution']
        count = len(place_calls)
        assert request({'text': 'business Coffee Place'})[1] == value and len(place_calls) == count
        for name in ['missing', 'wrong-town', 'unrelated', 'offline']:
            status, value = request({'text': 'business ' + name})
            assert status == 200 and value['placeName'] == name and value['geocode'] is None, name
        count = len(place_calls) + len(geocode_calls)
        for text in ['217, same traffic. Copy.', '117, clear warning.', 'Copy, I will get my call.']:
            status, value = request({'text': text})
            assert status == 200 and all(v is None for v in value.values())
        assert len(place_calls) + len(geocode_calls) == count
        print('PASS: business directory, strict locality filtering, fuzzy match verification, caching, and no-location skips')
        print('PASS: automatic address geocoding, contextual selection, no-address skip, and failure fallback')
        assert all(b[1] - a[1] >= .95 for a, b in zip(geocode_calls, geocode_calls[1:]))
        print('PASS: geocoding validation, encoding, coordinates, caching, throttling, failures, and LLM selection/fallback')
        place_count = len(place_calls)
        for text in ['guard invented place', 'Coffee Place at 44 Millville Street']:
            status, result = request({'text': text})
            assert status == 200 and result['houseNumber'] == '44' and result['street'] == 'Millville Street'
            assert result['address'] == '44 Millville Street'
            assert result['geocode']['matchedAddress'] == '44 MILLVILLE ST, SALEM, NH, 03079'
        assert len(place_calls) == place_count
        count = len(geocode_calls)
        status, result = request({'text': 'guard place only'})
        assert status == 200 and result['placeName'] is None and result['geocode'] is None
        assert len(geocode_calls) == count and len(place_calls) == place_count
        for text in ['guard wrong number', 'guard wrong street']:
            status, result = request({'text': text})
            assert status == 200 and result['geocode'] is None
            assert result['address'].endswith('Mismatch Street')
        status, result = request({'text': 'partial street'})
        assert status == 200 and result['street'] == 'Garabedian'
        assert result['geocode']['matchedAddress'] == '16 GARABEDIAN DR, SALEM, NH, 03079'
        for text in ['wrong partial street', 'wrong explicit suffix']:
            status, result = request({'text': text})
            assert status == 200 and result['geocode'] is None
        status, result = request({'text': 'correction valid'})
        assert status == 200 and result['address'] == '8 Graymoor Woods' and result['unit'] == '302'
        assert result['geocode']['matchedAddress'] == '8 BRAEMOOR WOODS RD, SALEM, NH, 03079'
        for text in ['correction number', 'correction suffix', 'correction direction', 'correction unrelated', 'correction ambiguous']:
            status, result = request({'text': text})
            assert status == 200 and result['geocode'] is None, (text, result)
        for defaults in [{'defaultCity': 'Concord'}, {'defaultState': 'MA'}]:
            status, result = request({'text': 'correction valid'} | defaults)
            assert status == 200 and result['geocode'] is None, result
        print('PASS: combined street-name/suffix correction preserves number, locality, direction, explicit suffix and ambiguity checks')
        print('PASS: omitted street suffix accepted without changing a supplied suffix or street name')
        print('PASS: invented business rejection, explicit street precedence, and mismatched number/street rejection')
        print('PASS: 10 endpoint checks (validation, extraction, no address, invalid/truncated JSON, backend failure, timeout)')
        # Experiment settings: v2 can use its own model with thinking; v1 and location calls keep the default.
        with socket.socket() as probe:
            probe.bind(('127.0.0.1', 0)); think_port = probe.getsockname()[1]
        think_url = f'http://127.0.0.1:{think_port}'
        think_env = dict(env, Address__ContextModel='think-model', Address__ContextThink='true', Address__ThinkTokens='1000',
                         Whisper__BasePort=str(think_port + 1))
        thinker = subprocess.Popen(['dotnet', 'bin/Debug/net10.0/OpenScanner.AIServer.dll', '--urls', think_url],
                                   cwd=ROOT, env=think_env, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        try:
            for _ in range(100):
                try: urllib.request.urlopen(think_url + '/models'); break
                except (urllib.error.URLError, ConnectionError): time.sleep(.1)
            def post(route, payload):
                req = urllib.request.Request(think_url + route, data=json.dumps(payload).encode(), headers={'Content-Type': 'application/json'})
                with urllib.request.urlopen(req) as r: return json.load(r)
            del model_calls[:]
            post('/v2/transmission', {'transmission': {'text': 'v2 linked no location'}, 'service': 'police',
                                      'history': [{'id': 'log_1', 'text': 'Car 12, traffic stop, 123 Main St.', 'callType': 'traffic_stop'}]})
            post('/transmission', {'text': 'traffic stop', 'service': 'police'})
            contextual = [c for c in model_calls if c['contextual']]
            others = [c for c in model_calls if not c['contextual']]
            assert contextual == [{'model': 'think-model', 'think': True, 'num_predict': 1024 + 1000, 'contextual': True}], model_calls
            # The v2 location fallback and v1 both stay on the default model without thinking.
            assert len(others) == 2 and all(c['model'] == 'gemma4:e4b' and c['think'] is False for c in others), model_calls
        finally:
            thinker.terminate(); thinker.wait(timeout=10)
        print('PASS: v2 experiment model/thinking settings apply only to /v2/transmission extraction')
    finally: app.terminate(); app.wait(timeout=10); backend.shutdown(); backend.server_close(); assets.cleanup()
