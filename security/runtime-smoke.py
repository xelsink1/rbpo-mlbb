import argparse
import datetime
import json
import os
import secrets
import subprocess
import time
import tempfile
import urllib.error
import urllib.request
from pathlib import Path

parser = argparse.ArgumentParser()
parser.add_argument('--image', default='wisedubs-ek3:7bd1abe')
args = parser.parse_args()
repo = Path(os.environ.get('WISE_DUBS_ROOT', Path(__file__).resolve().parents[1])).resolve()
run_id = datetime.datetime.now(datetime.timezone.utc).strftime('%Y%m%dT%H%M%SZ') + '-' + secrets.token_hex(3)
output = repo / 'artifacts' / ('runtime-' + run_id)
output.mkdir(parents=True, exist_ok=False)
started = datetime.datetime.now(datetime.timezone.utc).isoformat()
temporary = tempfile.TemporaryDirectory(prefix='wisedubs-runtime-')
override = Path(temporary.name) / 'override.yaml'
override.write_text('services:\n  api:\n    image: ' + json.dumps(args.image) + '\n')
empty_environment = Path(temporary.name) / 'empty.env'
empty_environment.write_text('')
env = dict(os.environ, POSTGRES_PASSWORD=secrets.token_hex(24), API_PORT='18082')
compose = ['docker', 'compose', '--progress', 'quiet', '--env-file', str(empty_environment),
           '-p', 'wisedubs-runtime-' + run_id.lower(), '-f', str(repo / 'compose.yaml'), '-f', str(override)]
checks = []
opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))

def run(command):
    result = subprocess.run(compose + command, env=env, text=True, capture_output=True)
    if result.returncode:
        raise RuntimeError('Container operation failed: ' + command[0])
    return result.stdout.strip()

def request(method, path, body=None, token=None, raw=None):
    headers = {}
    if token:
        headers['Authorization'] = 'Bearer ' + token
    data = None
    if body is not None or raw is not None:
        headers['Content-Type'] = 'application/json'
        data = raw.encode() if raw is not None else json.dumps(body).encode()
    req = urllib.request.Request('http://127.0.0.1:18082' + path, data=data, headers=headers, method=method)
    try:
        with opener.open(req, timeout=8) as response:
            code, content = response.status, response.read()
    except urllib.error.HTTPError as error:
        code, content = error.code, error.read()
    return code, json.loads(content) if content else None

def expect(label, response, code):
    checks.append({'check': label, 'status': response[0]})
    assert response[0] == code, label + ': status ' + str(response[0])
    return response[1]

def sql(command):
    return run(['exec', '-T', 'db', 'psql', '-U', 'wisedubs', '-d', 'wisedubs', '-At', '-c', command])

password = 'audit-' + secrets.token_hex(16)
def account(name):
    email = name + '@example.test'
    result = expect('register_' + name, request('POST', '/api/auth/register',
        {'email': email, 'displayName': name, 'password': password}), 201)
    login = expect('login_' + name, request('POST', '/api/auth/login',
        {'email': email, 'password': password}), 200)
    return result['id'], login['accessToken']

try:
    run(['up', '-d', '--no-build', '--wait', '--wait-timeout', '120'])
    for attempt in range(40):
        try:
            response = request('GET', '/health')
            if response[0] == 200:
                break
        except (OSError, TimeoutError):
            pass
        time.sleep(0.25)
    expect('health', response, 200)
    expect('guest_listings', request('GET', '/api/listings'), 401)
    author_id, author = account('audit-author')
    recipient_id, recipient = account('audit-recipient')
    admin_id, admin = account('audit-admin')
    sql("UPDATE accounts SET role='Administrator' WHERE id='" + admin_id + "'")
    listing = expect('create_listing', request('POST', '/api/listings', {
        'title': 'Audit lamp', 'description': 'Synthetic audit data',
        'authorContact': 'author contact', 'meetingPlace': 'test lobby'}, author), 201)
    reserved = expect('reserve_listing', request('POST', '/api/listings/' + listing['id'] + '/reservations',
        {'contact': 'recipient contact'}, recipient), 200)
    public = expect('admin_listing_view', request('GET', '/api/listings/' + listing['id'], token=admin), 200)
    assert 'reservation' not in public
    expect('cancel_first_reservation', request('DELETE', '/api/reservations/' + reserved['reservation']['id'], token=recipient), 204)
    second = expect('reserve_again', request('POST', '/api/listings/' + listing['id'] + '/reservations',
        {'contact': 'new recipient contact'}, recipient), 200)
    expect('old_reservation_cannot_cancel_new', request('DELETE', '/api/reservations/' + reserved['reservation']['id'], token=recipient), 404)
    current = expect('new_reservation_survives', request('GET', '/api/listings/' + listing['id'], token=author), 200)
    assert current['reservation']['id'] == second['reservation']['id']
    room = expect('admin_create_room', request('POST', '/api/rooms', {'displayName': 'Audit room', 'building': 'Test'}, admin), 201)
    start = datetime.datetime.now(datetime.timezone.utc) + datetime.timedelta(hours=1)
    booking = expect('create_booking', request('POST', '/api/bookings', {'roomId': room['id'],
        'startsAt': start.isoformat(), 'durationMinutes': 30, 'purpose': 'private audit purpose'}, author), 201)
    expect('foreign_booking_denied', request('GET', '/api/bookings/' + booking['id'], token=recipient), 404)
    schedule = expect('public_availability', request('GET', '/api/rooms/' + room['id'] + '/availability', token=recipient), 200)
    assert 'private audit purpose' not in json.dumps(schedule)
    expect('move_booking', request('PATCH', '/api/bookings/' + booking['id'], {'startsAt':
        (start + datetime.timedelta(hours=1)).isoformat(), 'durationMinutes': 20, 'purpose': 'moved'}, author), 200)
    expect('cancel_booking', request('DELETE', '/api/bookings/' + booking['id'], token=author), 204)
    history = expect('own_history', request('GET', '/api/me/bookings', token=author), 200)
    assert any(item['id'] == booking['id'] and item['cancelledAt'] is not None for item in history)
    sql("UPDATE accounts SET role='User' WHERE id='" + admin_id + "'")
    expect('revoked_admin_role', request('POST', '/api/rooms', {'displayName': 'Denied', 'building': 'Test'}, admin), 403)
    expect('logout', request('POST', '/api/auth/logout', token=author), 204)
    expect('revoked_session', request('GET', '/api/listings', token=author), 401)
    api_id = run(['ps', '-q', 'api'])
    db_id = run(['ps', '-q', 'db'])
    docker = ['docker']
    ports = json.loads(subprocess.check_output(docker + ['inspect', api_id, '--format', '{{json .NetworkSettings.Ports}}'], text=True))
    assert ports['8080/tcp'][0]['HostIp'] == '127.0.0.1'
    bindings = json.loads(subprocess.check_output(docker + ['inspect', db_id, '--format', '{{json .HostConfig.PortBindings}}'], text=True))
    assert not bindings
    checks.append({'check': 'ports', 'api_host': '127.0.0.1', 'database_published': False})
    run(['stop', 'db'])
    expect('database_stop', request('GET', '/health'), 503)
    run(['start', 'db'])
    for attempt in range(40):
        response = request('GET', '/health')
        if response[0] == 200:
            break
        time.sleep(0.25)
    expect('database_recovery', response, 200)
    expect('session_persisted_after_database_restart', request('GET', '/api/auth/me', token=recipient), 200)
    saved = expect('reservation_persisted_after_database_restart', request('GET', '/api/listings/' + listing['id'], token=recipient), 200)
    assert saved['reservation']['id'] == second['reservation']['id']
    run(['restart', 'api'])
    for attempt in range(40):
        try:
            response = request('GET', '/health')
            if response[0] == 200:
                break
        except (OSError, TimeoutError):
            pass
        time.sleep(0.25)
    expect('api_restart', response, 200)
    expect('session_persisted_after_api_restart', request('GET', '/api/auth/me', token=recipient), 200)
    expect('logout_persisted_after_restart', request('GET', '/api/auth/me', token=author), 401)
    image = subprocess.check_output(['docker', 'image', 'inspect', args.image, '--format', '{{.Id}}'], text=True).strip()
    report = {'completed': True, 'started_utc': started,
        'finished_utc': datetime.datetime.now(datetime.timezone.utc).isoformat(),
        'image': args.image, 'image_id': image,
        'scope': 'explicit functional and lifecycle checks listed below',
        'checks_count': len(checks), 'checks': checks}
    (output / 'smoke.json').write_text(json.dumps(report, indent=2) + '\n')
    print(json.dumps({'completed': True, 'checks': len(checks),
        'report': str((output / 'smoke.json').relative_to(repo))}))
except Exception as error:
    (output / 'failure.json').write_text(json.dumps({'completed': False, 'started_utc': started,
        'finished_utc': datetime.datetime.now(datetime.timezone.utc).isoformat(),
        'error': str(error), 'checks': checks}, indent=2) + '\n')
    raise
finally:
    try:
        run(['down', '-v'])
    finally:
        temporary.cleanup()
