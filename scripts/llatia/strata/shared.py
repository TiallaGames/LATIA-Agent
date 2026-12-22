"""Per-user Strata owner and authenticated, lease-scoped client bridges."""
import atexit
import collections
import hashlib
import http.client
import http.server
import json
import os
from pathlib import Path
import secrets
import signal
import select
import socket
import subprocess
import sys
import threading
import time
from strata_structured import SchemaError, prepare as prepare_schema, validate as validate_schema, generation_payload, stream_frames


def port():
    with socket.socket() as s:
        s.bind(('127.0.0.1', 0))
        return s.getsockname()[1]


def request(endpoint, key, route, payload=None):
    conn = http.client.HTTPConnection('127.0.0.1', endpoint, timeout=3)
    try:
        conn.request('GET' if payload is None else 'POST', route,
                     None if payload is None else json.dumps(payload),
                     {'Authorization': 'Bearer ' + key, 'Content-Type': 'application/json'})
        response = conn.getresponse()
        body = response.read()
        if response.status != 200:
            raise RuntimeError('Shared Strata unavailable')
        return json.loads(body)
    finally:
        conn.close()


def background_options(breakaway=False):
    if os.name != 'nt':
        return {}
    startup = subprocess.STARTUPINFO()
    startup.dwFlags |= subprocess.STARTF_USESHOWWINDOW
    startup.wShowWindow = subprocess.SW_HIDE
    # DETACHED_PROCESS makes Windows ignore CREATE_NO_WINDOW. The short-lived
    # bootstrap already isolates process-tree lifetime, so detachment is unneeded.
    return {'creationflags': subprocess.CREATE_NO_WINDOW | subprocess.CREATE_NEW_PROCESS_GROUP
            | (0x01000000 if breakaway else 0),
            'startupinfo': startup}


def background_runtime(launcher, arguments):
    # Keep third-party hardware probes and native children headless as well.
    # This is scoped to this dedicated server process, never the desktop app.
    import runpy
    if os.name == 'nt':
        original = subprocess.Popen
        class BackgroundPopen(original):
            def __init__(self, *args, **kwargs):
                flags = kwargs.get('creationflags', 0)
                kwargs['creationflags'] = (flags & ~(0x8 | 0x10)) | subprocess.CREATE_NO_WINDOW
                startup = kwargs.get('startupinfo') or subprocess.STARTUPINFO()
                startup.dwFlags |= subprocess.STARTF_USESHOWWINDOW
                startup.wShowWindow = subprocess.SW_HIDE
                kwargs['startupinfo'] = startup
                super().__init__(*args, **kwargs)
        subprocess.Popen = BackgroundPopen
    sys.argv = [launcher, *arguments]
    sys.path.insert(0, str(Path(launcher).resolve().parent))
    runpy.run_path(launcher, run_name='__main__')


def private_write(file, value):
    temporary = file.with_suffix('.tmp')
    with open(temporary, 'w', encoding='utf-8', opener=lambda p, f: os.open(p, f, 0o600)) as out:
        json.dump(value, out)
    os.replace(temporary, file)


class Server(http.server.ThreadingHTTPServer):
    daemon_threads = True
    allow_reuse_address = True
    request_queue_size = 128


def acquire_slot(server, ticket, connection):
    server.queue.append(ticket)
    admitted = False
    try:
        while server.queue[0] is not ticket:
            server.condition.wait(.2)
            if select.select([connection], [], [], 0)[0] and not connection.recv(1, socket.MSG_PEEK):
                return False
        server.active += 1
        admitted = True
        return True
    finally:
        if not admitted:
            server.queue.remove(ticket)
            server.condition.notify_all()


class Handler(http.server.BaseHTTPRequestHandler):
    protocol_version = 'HTTP/1.1'

    def log_message(self, *_):
        pass

    def reply(self, status, value):
        data = json.dumps(value).encode()
        self.send_response(status)
        self.send_header('Content-Type', 'application/json')
        self.send_header('Content-Length', str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def do_GET(self):
        self.handle_request()

    def do_POST(self):
        self.handle_request()

    def structured(self, payload):
        try:
            validator = prepare_schema(payload)
        except (SchemaError, ValueError):
            self.reply(400, {'error': {'type':'invalid_request_error','message':'Invalid or unsupported JSON Schema'}})
            return
        except RuntimeError:
            self.reply(503, {'error': {'type':'server_error','message':'Strict JSON Schema validator is not installed'}})
            return
        disconnected = threading.Event()
        finished = threading.Event()
        active = [None]
        def monitor():
            while not finished.wait(.1):
                try:
                    if select.select([self.connection], [], [], 0)[0] and not self.connection.recv(1, socket.MSG_PEEK):
                        disconnected.set()
                        connection = active[0]
                        if connection and connection.sock:
                            connection.sock.shutdown(socket.SHUT_RDWR)
                        return
                except OSError:
                    disconnected.set()
                    return
        threading.Thread(target=monitor, daemon=True).start()
        result = None
        try:
            for attempt in range(2):
                if disconnected.is_set():
                    return
                connection = http.client.HTTPConnection('127.0.0.1', self.server.upstream, timeout=900)
                active[0] = connection
                try:
                    request_body = json.dumps(generation_payload(payload, retry=attempt > 0)).encode()
                    connection.request('POST', self.path, request_body, {'Authorization':'Bearer '+self.server.upstream_key,'Content-Type':'application/json'})
                    response = connection.getresponse()
                    raw = response.read(32 * 1024 * 1024 + 1)
                    if len(raw) > 32 * 1024 * 1024:
                        raise SchemaError('Structured response too large')
                    if response.status != 200:
                        if response.status not in (500, 502):
                            self.reply(response.status, {'error': {'type':'server_error','message':'Upstream structured request rejected'}})
                            return
                        raise SchemaError('Upstream structured generation failed')
                    result = validate_schema(json.loads(raw), validator)
                    break
                except (SchemaError, ValueError):
                    result = None
                finally:
                    connection.close()
                    active[0] = None
            if disconnected.is_set():
                return
            if result is None:
                self.reply(502, {'error': {'type':'structured_output_error','message':'Model output failed strict JSON Schema validation after two attempts'}})
            elif payload.get('stream'):
                self.send_response(200)
                self.send_header('Content-Type', 'text/event-stream')
                self.send_header('Cache-Control', 'no-cache')
                self.send_header('Connection', 'close')
                self.end_headers()
                self.close_connection = True
                for frame in stream_frames(result):
                    self.wfile.write(('data: '+json.dumps(frame)+'\n\n').encode())
                self.wfile.write(b'data: [DONE]\n\n')
                self.wfile.flush()
            else:
                self.reply(200, result)
        finally:
            finished.set()

    def handle_request(self):
        server = self.server
        if self.headers.get('Authorization') != 'Bearer ' + server.key or self.headers.get('Origin'):
            self.reply(401, {'error': 'Unauthorized'})
            return
        try:
            if self.headers.get('Transfer-Encoding', '').lower() == 'chunked':
                chunks = []
                total = 0
                while True:
                    length = int(self.rfile.readline(128).split(b';')[0], 16)
                    if length == 0:
                        while self.rfile.readline(8192) not in (b'\r\n', b'\n', b''):
                            pass
                        break
                    total += length
                    if total > 32 * 1024 * 1024:
                        self.reply(413, {'error': 'Request too large'})
                        return
                    chunks.append(self.rfile.read(length))
                    if self.rfile.read(2) != b'\r\n':
                        raise ValueError('Malformed chunk')
                body = b''.join(chunks)
                size = len(body)
            else:
                size = int(self.headers.get('Content-Length', '0'))
                body = None
            if not 0 <= size <= 32 * 1024 * 1024:
                self.reply(413, {'error': 'Request too large'})
                return
            if body is None:
                body = self.rfile.read(size)
            if server.owner and self.path.startswith('/_lease/'):
                lease = json.loads(body)['lease']
                if not isinstance(lease, str) or len(lease) != 64:
                    raise ValueError('Invalid lease')
                with server.condition:
                    if self.path == '/_lease/release':
                        server.leases.pop(lease, None)
                    else:
                        server.leases[lease] = time.monotonic()
                self.reply(200, {'ready': server.ready, 'pid': os.getpid(), 'context': server.context})
                return
            if self.path == '/health':
                self.reply(200 if server.ready else 503, {'ready': server.ready, 'shared': True})
                return
            if self.path.split('?')[0].rstrip('/') in ('/v1/vram', '/v1/load', '/v1/unload'):
                self.reply(409, {'error': 'Shared owner manages GPU reserve and model lifetime'})
                return
            if not server.ready:
                self.reply(503, {'error': 'Shared model is reconnecting'})
                return
            if not self.path.startswith('/v1/'):
                self.reply(404, {'error': 'Unknown route'})
                return
            if not server.owner and self.command == 'POST' and self.path.split('?')[0] == '/v1/chat/completions':
                payload = json.loads(body)
                if isinstance(payload.get('response_format'), dict) and payload['response_format'].get('type') == 'json_schema':
                    self.structured(payload)
                    return
            # One native slot, FIFO admission across all clients. Voice never
            # uses this queue. A disconnected waiter relinquishes its ticket.
            ticket = object()
            queued = server.owner and self.command == 'POST' and not self.path.endswith('/count_tokens')
            if queued:
                with server.condition:
                    if len(server.queue) >= 64:
                        self.reply(429, {'error': 'Inference queue full'})
                        return
                    if not acquire_slot(server, ticket, self.connection):
                        return
            connection = http.client.HTTPConnection('127.0.0.1', server.upstream, timeout=900)
            finished = threading.Event()
            def watch_disconnect():
                while not finished.wait(.1):
                    try:
                        if select.select([self.connection], [], [], 0)[0] and not self.connection.recv(1, socket.MSG_PEEK):
                            if connection.sock:
                                connection.sock.shutdown(socket.SHUT_RDWR)
                            return
                    except OSError:
                        return
            threading.Thread(target=watch_disconnect, daemon=True).start()
            try:
                connection.request(self.command, self.path, body if size else None,
                                   {'Authorization': 'Bearer ' + server.upstream_key, 'Content-Type': self.headers.get('Content-Type', 'application/json')})
                response = connection.getresponse()
                self.send_response(response.status)
                self.send_header('Content-Type', response.getheader('Content-Type', 'application/json'))
                self.send_header('Connection', 'close')
                self.end_headers()
                self.close_connection = True
                while True:
                    chunk = response.read1(16384)
                    if not chunk:
                        break
                    self.wfile.write(chunk)
                    self.wfile.flush()
            finally:
                finished.set()
                connection.close()
                if queued:
                    with server.condition:
                        server.active -= 1
                        server.queue.remove(ticket)
                        server.condition.notify_all()
        except (BrokenPipeError, ConnectionResetError, ConnectionAbortedError):
            pass
        except Exception as error:
            print("Shared Strata transport error: " + type(error).__name__, file=sys.stderr, flush=True)
            self.close_connection = True


def lifetime_job():
    if os.name != 'nt':
        return None
    import ctypes
    from ctypes import wintypes as w
    class Basic(ctypes.Structure):
        _fields_ = [('times', ctypes.c_int64 * 2), ('flags', w.DWORD), ('min', ctypes.c_size_t), ('max', ctypes.c_size_t), ('active', w.DWORD), ('affinity', ctypes.c_size_t), ('priority', w.DWORD), ('scheduling', w.DWORD)]
    class Extended(ctypes.Structure):
        _fields_ = [('basic', Basic), ('io', ctypes.c_uint64 * 6), ('limits', ctypes.c_size_t * 4)]
    api = ctypes.WinDLL('kernel32', use_last_error=True)
    api.CreateJobObjectW.restype = w.HANDLE
    api.SetInformationJobObject.argtypes = [w.HANDLE, ctypes.c_int, ctypes.c_void_p, w.DWORD]
    api.AssignProcessToJobObject.argtypes = [w.HANDLE, w.HANDLE]
    job = api.CreateJobObjectW(None, None)
    info = Extended()
    info.basic.flags = 0x2000
    if not job or not api.SetInformationJobObject(job, 9, ctypes.byref(info), ctypes.sizeof(info)):
        raise OSError('Cannot establish shared model lifetime')
    # Attach the owner itself before spawning: all native descendants inherit
    # the job; an unexpected owner death closes the last handle and kills them.
    api.GetCurrentProcess.restype = w.HANDLE
    if not api.AssignProcessToJobObject(job, api.GetCurrentProcess()):
        raise OSError('Cannot attach shared model lifetime')
    return job


def own(root, launcher, source):
    lock = open(root / 'owner.lock', 'a+b')
    try:
        if os.name == 'nt':
            import msvcrt
            lock.seek(0)
            if not lock.read(1):
                lock.write(b'0'); lock.flush()
            lock.seek(0)
            msvcrt.locking(lock.fileno(), msvcrt.LK_NBLCK, 1)
        else:
            import fcntl
            fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
    except OSError:
        return
    adopted = None
    if (root / 'adopt.json').is_file():
        candidate = json.loads((root / 'adopt.json').read_text())
        try:
            request(candidate['port'], candidate['key'], '/health')
            adopted = candidate
        except Exception:
            (root / 'adopt.json').unlink(missing_ok=True)
    job = lifetime_job() if adopted is None else None
    config = json.loads(Path(source).read_text(encoding='utf-8-sig'))
    args = config['args']
    i = args.index('--max-context')
    if config.get('arch') == 'qwen4exp_q4_lite':
        args[i + 1] = str(max(262144, int(args[i + 1])))
    i = args.index('--vram-reserve-mib') if '--vram-reserve-mib' in args else -1
    if i < 0:
        args.extend(['--vram-reserve-mib', '6144'])
    else:
        args[i + 1] = str(max(6144, int(args[i + 1])))
    config.update(host='127.0.0.1', port=port(), parallel=1)
    private_write(root / 'owner.json', config)
    upstream_key = secrets.token_hex(32)
    env = dict(os.environ, STRATA_API_KEY=upstream_key)
    command = [sys.executable, __file__, '--runtime', launcher, 'serve', '--config', str(root / 'owner.json'), '--host', '127.0.0.1', '--port', str(config['port']), '--parallel', '1', '--shutdown-timeout', '2']
    child = None if adopted else subprocess.Popen(command, env=env, **background_options(), start_new_session=os.name != 'nt', stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    death_pipe = None
    if child and os.name != 'nt':
        reader, death_pipe = os.pipe()
        # EOF is a kernel-owned parent-death signal, independent of PID reuse.
        # Inherit the flock until cleanup finishes so a new owner cannot race
        # a dying native process for GPU memory.
        subprocess.Popen([sys.executable, __file__, '--watch', str(reader), str(child.pid)],
                         pass_fds=(reader, lock.fileno()), start_new_session=True,
                         stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        os.close(reader)
    server = Server(('127.0.0.1', 0), Handler)
    server.owner = True; server.key = secrets.token_hex(32); server.ready = False
    server.upstream = config['port']; server.upstream_key = upstream_key
    if adopted:
        server.upstream = adopted['port']; server.upstream_key = adopted['key']
    server.condition = threading.Condition(); server.queue = collections.deque(); server.active = 0; server.leases = {}
    server.context = int(args[args.index('--max-context') + 1])
    if adopted:
        server.context = adopted['context']
    private_write(root / 'endpoint.json', {'port': server.server_port, 'key': server.key, 'pid': os.getpid()})
    threading.Thread(target=server.serve_forever, daemon=True).start()
    started = last = time.monotonic()
    try:
        while child is None or child.poll() is None:
            now = time.monotonic()
            if not server.ready:
                try:
                    request(server.upstream, server.upstream_key, '/health'); server.ready = True
                except Exception:
                    if now - started > 600:
                        break
            elif adopted:
                try:
                    request(server.upstream, server.upstream_key, '/health')
                except Exception:
                    break
            with server.condition:
                server.leases = {k: v for k, v in server.leases.items() if now - v < 30}
                if server.leases or server.active or server.queue:
                    last = now
                if now - last > 60:
                    break
            time.sleep(.5)
    finally:
        server.shutdown(); server.server_close()
        if child:
            child.terminate()
            try:
                child.wait(10)
            except subprocess.TimeoutExpired:
                child.kill(); child.wait()
        if death_pipe is not None:
            os.close(death_pipe)
        (root / 'endpoint.json').unlink(missing_ok=True)
        (root / 'owner.json').unlink(missing_ok=True)
        lock.close()


def bridge(launcher, arguments):
    source = Path(arguments[arguments.index('--config') + 1])
    config = json.loads(source.read_text(encoding='utf-8-sig'))
    args = config['args']
    native = args[args.index('--native') + 1] if '--native' in args else args[args.index('--pack') + 1]
    identity = hashlib.sha256(os.path.normcase(os.path.abspath(native)).encode()).hexdigest()[:24]
    root = Path(os.environ.get('LOCALAPPDATA', str(Path.home() / '.local/share'))) / 'TIALLA/LATIA-Agent/strata/shared' / identity
    root.mkdir(parents=True, exist_ok=True, mode=0o700)
    # The short-lived bootstrap exits before this bridge can become ready.
    # Thus terminating a client's process tree cannot reach the model owner.
    subprocess.run([sys.executable, __file__, '--bootstrap', str(root), launcher, str(source)], **background_options(), check=True)
    lease = secrets.token_hex(32)
    endpoint = None
    deadline = time.monotonic() + 610
    while time.monotonic() < deadline:
        try:
            endpoint = json.loads((root / 'endpoint.json').read_text())
            state = request(endpoint['port'], endpoint['key'], '/_lease/touch', {'lease': lease})
            if state['ready']:
                if state['context'] < int(args[args.index('--max-context') + 1]):
                    raise ValueError('Shared model context is smaller than requested')
                break
        except (OSError, RuntimeError, json.JSONDecodeError):
            pass
        time.sleep(.25)
    else:
        raise RuntimeError('Shared model startup timed out')
    server = Server(('127.0.0.1', config['port']), Handler)
    server.owner = False; server.key = os.environ['STRATA_API_KEY']; server.ready = True
    server.upstream = endpoint['port']; server.upstream_key = endpoint['key']
    stopped=threading.Event()
    def heartbeat():
        last_bootstrap = time.monotonic()
        while not stopped.wait(5):
            try:
                candidate = json.loads((root / 'endpoint.json').read_text())
                state = request(candidate['port'], candidate['key'], '/_lease/touch', {'lease': lease})
                if state['context'] < int(args[args.index('--max-context') + 1]):
                    raise ValueError('Shared model context is smaller than requested')
                server.upstream, server.upstream_key = candidate['port'], candidate['key']
                server.ready = bool(state['ready'])
            except (OSError, RuntimeError, ValueError, http.client.HTTPException):
                if stopped.is_set():return
                # A transient missed heartbeat must not kill a client's endpoint.
                # Never replay an interrupted generation; subsequent requests can
                # resume once the singleton owner is healthy again.
                server.ready = False
                if time.monotonic() - last_bootstrap >= 10:
                    subprocess.run([sys.executable, __file__, '--bootstrap', str(root), launcher, str(source)],
                                   **background_options(), check=False)
                    last_bootstrap = time.monotonic()
    threading.Thread(target=heartbeat, daemon=True).start()
    def release():
        try:
            request(server.upstream, server.upstream_key, '/_lease/release', {'lease': lease})
        except (OSError, RuntimeError, http.client.HTTPException):
            pass
    atexit.register(release)
    if '--client-stdin' in arguments:
        def follow_parent():
            sys.stdin.buffer.read()
            server.shutdown()
        threading.Thread(target=follow_parent,daemon=True).start()
    try:
        server.serve_forever()
    finally:
        stopped.set()
        server.server_close()
        release()
        atexit.unregister(release)


if __name__ == '__main__':
    if sys.argv[1] == '--runtime':
        background_runtime(sys.argv[2], sys.argv[3:])
    elif sys.argv[1] == '--watch':
        while os.read(int(sys.argv[2]), 1):
            pass
        group = int(sys.argv[3])
        try:
            os.killpg(group, signal.SIGTERM)
            time.sleep(.5)
            os.killpg(group, signal.SIGKILL)
        except ProcessLookupError:
            pass
    elif sys.argv[1] == '--bootstrap':
        subprocess.Popen([sys.executable, __file__, '--owner', *sys.argv[2:]], **background_options(breakaway=True), start_new_session=os.name != 'nt', stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    elif sys.argv[1] == '--owner':
        own(Path(sys.argv[2]), sys.argv[3], sys.argv[4])
    else:
        bridge(sys.argv[1], sys.argv[2:])
