import collections
import datetime
import hashlib
import json
import os
import pathlib
import re
import secrets
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.parse
import urllib.request

ROOT = pathlib.Path(os.environ.get('WISE_DUBS_ROOT', os.getcwd()))
OUTPUT = pathlib.Path(os.environ.get('WISE_DUBS_DAST_OUTPUT', ROOT / 'artifacts/ek3/dast'))
DOCKER = ['docker']
PROJECT = 'wisedubs-ek3-dast'
ZAP_NAME = PROJECT + '-zap'
APP_IMAGE = os.environ.get('WISE_DUBS_IMAGE', 'wisedubs-ek3:runtime-refresh')
ZAP_IMAGE = 'ghcr.io/zaproxy/zaproxy:stable@sha256:d0fa70b1d435b883ed66ab97f8b50a5406dc75e9fbaeef80a8884293c8f9437c'
POSTGRES_IMAGE = 'postgres:17.11-bookworm@sha256:639ab7ceb90e13123085b741fb31ef493fba25463002f6da665352e7b534b652'
COMMIT = subprocess.check_output(['git', 'rev-parse', 'HEAD'], cwd=ROOT, text=True).strip()
SOURCE_STATE = subprocess.check_output(['git', 'diff', 'HEAD', '--', 'Dockerfile', 'src', 'tests', 'compose.yaml', 'compose.test.yaml'], cwd=ROOT, text=True)
SOURCE_STATE_SHA256 = hashlib.sha256(SOURCE_STATE.encode()).hexdigest()
SENSITIVE = []
OPENER = urllib.request.build_opener(urllib.request.ProxyHandler({}))
ENV = os.environ.copy()
TEMP = pathlib.Path(tempfile.mkdtemp(prefix='wisedubs-ek3-dast-'))
STEPS = []


def now():
    return datetime.datetime.now(datetime.timezone.utc).isoformat()


def clean(value):
    for secret in SENSITIVE:
        value = value.replace(secret, '[REDACTED]')
    value = re.sub(r'(?i)Bearer\s+[A-Za-z0-9._~+/-]+=*', 'Bearer [REDACTED]', value)
    return value


def save(name, value):
    path = OUTPUT / name
    path.write_text(clean(value if isinstance(value, str) else json.dumps(value, indent=2)), encoding='utf-8')


def run(args, check=True):
    result = subprocess.run(args, env=ENV, capture_output=True, text=True)
    if check and result.returncode:
        raise RuntimeError(clean('Command failed: ' + result.stderr[-400:]))
    return result


def docker(*args, check=True):
    return run(DOCKER + list(args), check=check)


def compose(*args, check=True):
    return docker('compose', '--project-name', PROJECT, '--project-directory', str(TEMP), '-f', str(TEMP / 'compose.yaml'), *args, check=check)


def request(base, path, method='GET', data=None, token=None):
    headers = {'Content-Type': 'application/json'}
    if token:
        headers['Authorization'] = 'Bearer ' + token
    payload = None if data is None else json.dumps(data).encode()
    req = urllib.request.Request(base + path, data=payload, headers=headers, method=method)
    try:
        with OPENER.open(req, timeout=30) as response:
            return response.status, response.read().decode()
    except urllib.error.HTTPError as error:
        return error.code, error.read().decode()


def api(component, kind, action, **params):
    data = urllib.parse.urlencode(params).encode() if params else None
    req = urllib.request.Request(f'http://127.0.0.1:18084/JSON/{component}/{kind}/{action}/', data=data, headers={'Host': 'localhost:8080'})
    try:
        with OPENER.open(req, timeout=30) as response:
            return json.load(response)
    except urllib.error.HTTPError as error:
        details = clean(error.read().decode())[:100]
        raise RuntimeError(f'ZAP API {component}/{kind}/{action}: HTTP {error.code} {details}')


def endpoint_requests(ids):
    return ['/health', '/api/listings', '/api/listings/' + ids['listing'],
            '/api/reservations/' + ids['reservation'], '/api/rooms',
            '/api/rooms/' + ids['room'] + '/availability', '/api/bookings/' + ids['booking'],
            '/api/me/bookings']


def seed():
    password = secrets.token_urlsafe(24)
    SENSITIVE.append(password)
    base = 'http://127.0.0.1:18083'
    tokens = {}
    for key in ['owner', 'recipient', 'admin']:
        email = f'dast-{key}@example.test'
        status, _ = request(base, '/api/auth/register', 'POST', {'email': email, 'displayName': 'DAST ' + key, 'password': password})
        if status != 201:
            raise RuntimeError('Test registration failed: ' + str(status))
        status, body = request(base, '/api/auth/login', 'POST', {'email': email, 'password': password})
        if status != 200:
            raise RuntimeError('Test login failed: ' + str(status))
        tokens[key] = json.loads(body)['accessToken']
        SENSITIVE.append(tokens[key])
    db_id = compose('ps', '-q', 'db').stdout.strip()
    docker('exec', db_id, 'psql', '-U', 'wisedubs', '-d', 'wisedubs', '-c', "UPDATE accounts SET role = 'Administrator' WHERE email_norm = 'dast-admin@example.test';")
    def create(path, data, who, expected):
        status, body = request(base, path, 'POST', data, tokens[who])
        if status != expected:
            raise RuntimeError('Test seeding failed at ' + path + ': ' + str(status))
        return json.loads(body)
    room = create('/api/rooms', {'displayName': 'DAST room', 'building': 'Test dorm'}, 'admin', 201)
    listing = create('/api/listings', {'title': 'DAST lamp', 'description': 'Disposable test object', 'authorContact': 'fictional-author', 'meetingPlace': 'Test lobby'}, 'owner', 201)
    reserved = create('/api/listings/' + listing['id'] + '/reservations', {'contact': 'fictional-recipient'}, 'recipient', 200)
    start = datetime.datetime.now(datetime.timezone.utc) + datetime.timedelta(days=2)
    booking = create('/api/bookings', {'roomId': room['id'], 'startsAt': start.isoformat(), 'durationMinutes': 60, 'purpose': 'Disposable test booking'}, 'owner', 201)
    return tokens['owner'], {'room': room['id'], 'listing': listing['id'], 'reservation': reserved['reservation']['id'], 'booking': booking['id']}


def wait_ready():
    deadline = time.monotonic() + 180
    while time.monotonic() < deadline:
        try:
            return api('core', 'view', 'version')['version']
        except Exception:
            time.sleep(1)
    raise TimeoutError('ZAP startup did not complete')


def send(path):
    raw = 'GET http://app:8080' + path + ' HTTP/1.1\r\nHost: app:8080\r\nAccept: application/json\r\nConnection: close\r\n\r\n'
    result = api('core', 'action', 'sendRequest', request=raw, followRedirects='false')
    def find(value):
        if isinstance(value, dict):
            if 'responseHeader' in value:
                return value
            for entry in value.values():
                found = find(entry)
                if found is not None:
                    return found
        if isinstance(value, list):
            for entry in value:
                found = find(entry)
                if found is not None:
                    return found
        return None
    message = find(result)
    if message is None:
        raise RuntimeError('ZAP requestor did not return an HTTP message')
    status = int(re.search(r'HTTP/\S+\s+(\d+)', message['responseHeader']).group(1))
    return {'path': path, 'status': status, 'message': message}


def wait_passive():
    deadline = time.monotonic() + 120
    while time.monotonic() < deadline:
        remaining = int(api('pscan', 'view', 'recordsToScan')['recordsToScan'])
        if remaining == 0:
            return
        time.sleep(1)
    raise TimeoutError('Passive scan queue did not drain')


def scan(mode, token, paths, context_id):
    started = now()
    api('core', 'action', 'newSession', name=mode, overwrite='true')
    context_id = api('context', 'action', 'newContext', contextName='WiseDubs')['contextId']
    api('context', 'action', 'includeInContext', contextName='WiseDubs', regex=r'http://app:8080(?:/?|/(?:health|api/(?:listings|reservations|rooms|bookings|me/bookings)(?:/.*)?))')
    api('context', 'action', 'excludeFromContext', contextName='WiseDubs', regex=r'http://app:8080/api/auth/.*')
    api('context', 'action', 'setContextInScope', contextName='WiseDubs', booleanInScope='true')
    if mode == 'auth':
        api('replacer', 'action', 'addRule', description='Runtime test bearer', enabled='true', matchType='REQ_HEADER', matchRegex='false', matchString='Authorization', replacement='Bearer ' + token, initiators='', url=r'http://app:8080/.*')
    imported = api('openapi', 'action', 'importFile', file='/home/zap/openapi.json', target='http://app:8080', contextId=context_id)
    save(mode + '-import.json', imported)
    messages = [send(path) for path in paths]
    expected = 200 if mode == 'auth' else 401
    for result in messages:
        wanted = 200 if result['path'] == '/health' else expected
        if result['status'] != wanted:
            save(mode + '-requestor.json', messages)
            raise RuntimeError('ZAP requestor mismatch in ' + mode + ': ' + result['path'] + ' status=' + str(result['status']))
    save(mode + '-requestor.json', messages)
    wait_passive()
    scanners = api('ascan', 'view', 'scanners')['scanners']
    selected = [str(item['id']) for item in scanners if str(item['id']) in ['40012', '40018']]
    if len(selected) != 2:
        raise RuntimeError('Required bounded active scan rules are unavailable')
    api('ascan', 'action', 'disableAllScanners', scanPolicyName='Default Policy')
    api('ascan', 'action', 'enableScanners', ids=','.join(selected), scanPolicyName='Default Policy')
    for scanner in selected:
        api('ascan', 'action', 'setScannerAttackStrength', id=scanner, attackStrength='LOW', scanPolicyName='Default Policy')
    api('ascan', 'action', 'setOptionThreadPerHost', Integer=1)
    api('ascan', 'action', 'setOptionMaxRuleDurationInMins', Integer=1)
    api('ascan', 'action', 'setOptionMaxScanDurationInMins', Integer=1)
    before_log = docker('logs', ZAP_NAME).stdout
    previous_plugins = len(re.findall(r'completed host/plugin .*? with (\d+) message\(s\) sent', before_log))
    scan_id = api('ascan', 'action', 'scan', url='http://app:8080', recurse='true', inScopeOnly='true', scanPolicyName='Default Policy', contextId=context_id)['scan']
    statuses = []
    deadline = time.monotonic() + 240
    while time.monotonic() < deadline:
        status = int(api('ascan', 'view', 'status', scanId=scan_id)['status'])
        if not statuses or statuses[-1]['percent'] != status:
            statuses.append({'time': now(), 'percent': status})
        if status == 100:
            break
        time.sleep(1)
    else:
        api('ascan', 'action', 'stop', scanId=scan_id)
        raise TimeoutError('Bounded active scan did not finish')
    wait_passive()
    active_log = docker('logs', ZAP_NAME).stdout
    plugin_messages = [int(value) for value in re.findall(r'completed host/plugin .*? with (\d+) message\(s\) sent', active_log)][previous_plugins:]
    active_messages = sum(plugin_messages)
    save(mode + '-active-jobs.json', {'scan': api('ascan', 'view', 'scans'), 'plugin_message_counts': plugin_messages, 'messages_sent': active_messages})
    if mode == 'auth' and active_messages == 0:
        raise RuntimeError('Active job sent no payloads; active coverage is not established')
    final_check = send('/api/listings')
    if final_check['status'] != expected:
        raise RuntimeError('ZAP final authentication check failed')
    save(mode + '-final-requestor.json', final_check)
    wait_passive()
    alerts = api('core', 'view', 'alerts', baseurl='http://app:8080', start=0, count=10000)
    save(mode + '-alerts.json', alerts)
    for extension in ['json', 'html']:
        with OPENER.open(urllib.request.Request('http://127.0.0.1:18084/OTHER/core/other/' + extension + 'report/', headers={'Host': 'localhost:8080'}), timeout=30) as response:
            save(mode + '-report.' + extension, response.read().decode())
    counts = collections.Counter(alert['risk'] for alert in alerts['alerts'])
    completed = {'mode': mode, 'started_utc': started, 'finished_utc': now(), 'scanner_completed': True,
                 'requestor_status_expected': expected, 'requestor_count': len(messages),
                 'active_scan_id': scan_id, 'active_scan_status': statuses, 'active_rules': selected, 'active_payload_messages': active_messages, 'active_payloads_exercised': active_messages > 0,
                 'passive_queue_remaining': 0, 'alerts_by_risk': dict(counts), 'alert_instances': len(alerts['alerts']),
                 'import_result': imported, 'final_requestor_status': final_check['status']}
    save(mode + '-run.json', completed)
    STEPS.append(completed)
    print(json.dumps({'mode': mode, 'completed': True, 'requestor': expected, 'active': 100, 'payloads': active_messages, 'alerts': dict(counts)}), flush=True)


def main():
    OUTPUT.mkdir(parents=True, exist_ok=True)
    if any(path.is_file() for path in OUTPUT.iterdir()):
        previous = OUTPUT / ('attempt-' + str(int(time.time())))
        previous.mkdir()
        for path in OUTPUT.iterdir():
            if path.is_file():
                path.rename(previous / path.name)
    db_password = secrets.token_urlsafe(32)
    SENSITIVE.append(db_password)
    ENV['DAST_DB_PASSWORD'] = db_password
    (TEMP / 'compose.yaml').write_text(f'''name: {PROJECT}
services:
  app:
    image: {APP_IMAGE}
    environment:
      DB_PASSWORD: "${{DAST_DB_PASSWORD:?Set a disposable database password}}"
    ports:
      - "127.0.0.1:18083:8080"
    depends_on:
      db:
        condition: service_healthy
  db:
    image: {POSTGRES_IMAGE}
    environment:
      POSTGRES_DB: wisedubs
      POSTGRES_USER: wisedubs
      POSTGRES_PASSWORD: "${{DAST_DB_PASSWORD:?Set a disposable database password}}"
    volumes:
      - dast-db:/var/lib/postgresql/data
    healthcheck:
      test: ["CMD", "pg_isready", "-U", "wisedubs", "-d", "wisedubs"]
      interval: 2s
      timeout: 3s
      retries: 30
volumes:
  dast-db:
''')
    save('compose.yaml', (TEMP / 'compose.yaml').read_text())
    compose('up', '-d', '--wait', '--wait-timeout', '120')
    deadline = time.monotonic() + 90
    while time.monotonic() < deadline:
        try:
            if request('http://127.0.0.1:18083', '/health')[0] == 200:
                break
        except Exception:
            pass
        time.sleep(1)
    else:
        raise TimeoutError('Isolated API startup did not complete')
    token, ids = seed()
    paths = endpoint_requests(ids)
    schema = {'openapi': '3.0.3', 'info': {'title': 'WiseDubs bounded DAST read surface', 'version': COMMIT},
              'servers': [{'url': 'http://app:8080'}], 'paths': {path: {'get': {'operationId': 'read' + str(index), 'responses': {'200': {'description': 'Authorized read'}, '401': {'description': 'Guest rejected'}}}} for index, path in enumerate(paths)}}
    schema['paths']['/api/listings']['post'] = {
        'operationId': 'createDastListing',
        'requestBody': {'required': True, 'content': {'application/json': {'schema': {
            'type': 'object', 'required': ['title', 'description', 'authorContact', 'meetingPlace'],
            'properties': {key: {'type': 'string', 'default': value, 'example': value} for key, value in {
                'title': 'DAST scan object', 'description': 'Disposable scanner text',
                'authorContact': 'fictional-contact', 'meetingPlace': 'Test lobby'}.items()}}}}},
        'responses': {'201': {'description': 'Created disposable listing'}, '401': {'description': 'Guest rejected'}}}
    (TEMP / 'openapi.json').write_text(json.dumps(schema, indent=2))
    save('openapi.json', schema)
    docker('create', '--name', ZAP_NAME, '--network', PROJECT + '_default', '-p', '127.0.0.1:18084:8080', '--memory', '1536m', '-e', 'JAVA_OPTS=-Xmx512m', ZAP_IMAGE,
           'zap.sh', '-daemon', '-host', '0.0.0.0', '-port', '8080', '-config', 'api.disablekey=true',
           '-config', 'api.addrs.addr.name=.*', '-config', 'api.addrs.addr.regex=true', '-config', 'autoupdate.checkOnStart=false')
    docker('cp', str(TEMP / 'openapi.json'), ZAP_NAME + ':/home/zap/openapi.json')
    docker('start', ZAP_NAME)
    version = wait_ready()
    metadata = {'commit': COMMIT, 'product_diff_sha256': SOURCE_STATE_SHA256, 'source_state': 'working tree with recorded product diff', 'started_utc': now(), 'project': PROJECT, 'api_port': 18083, 'zap_api_port': 18084,
                'app_image': APP_IMAGE, 'app_image_id': docker('image', 'inspect', APP_IMAGE, '--format', '{{.Id}}').stdout.strip(),
                'zap_image': ZAP_IMAGE, 'zap_image_id': docker('image', 'inspect', ZAP_IMAGE, '--format', '{{.Id}}').stdout.strip(),
                'zap_version': version, 'seed_ids': ids, 'scope': paths,
                'excluded': ['/api/auth/*', 'non-GET application operations except POST /api/listings', 'UI', 'external hosts'],
                'limits': {'active_rules': ['40012', '40018'], 'threads_per_host': 1, 'rule_minutes': 1, 'scan_minutes': 1},
                'limitations': ['Read routes and POST /api/listings text fields only; not complete method coverage',
                                'No active scanning of registration, login, logout or session fields',
                                'Business ownership, concurrency and role changes are primarily verified by integration tests',
                                'No release verdict is inferred from alerts or successful execution'],
                'redaction': 'Exact runtime database password, test password and three session tokens removed; Bearer values replaced in reports/logs'}
    save('metadata.json', metadata)
    scan('anon', None, paths, None)
    scan('auth', token, paths, None)
    metadata['finished_utc'] = now()
    metadata['runs'] = STEPS
    save('metadata.json', metadata)


if __name__ == '__main__':
    try:
        main()
    except Exception as error:
        OUTPUT.mkdir(parents=True, exist_ok=True)
        save('failure.json', {'time': now(), 'type': type(error).__name__, 'message': clean(str(error)), 'completed_runs': STEPS})
        print(json.dumps({'completed': False, 'type': type(error).__name__, 'message': clean(str(error))}), flush=True)
        sys.exit(1)
    finally:
        logs = docker('logs', ZAP_NAME, check=False)
        save('zap.log', logs.stdout + '\n' + logs.stderr)
        docker('rm', '-f', ZAP_NAME, check=False)
        compose('down', '-v', '--remove-orphans', check=False)
        if OUTPUT.exists():
            hashes = [{'file': p.name, 'sha256': hashlib.sha256(p.read_bytes()).hexdigest()} for p in sorted(OUTPUT.iterdir()) if p.is_file() and p.name != 'sha256.json']
            save('sha256.json', hashes)
