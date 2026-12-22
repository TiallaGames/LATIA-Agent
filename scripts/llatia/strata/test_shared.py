import concurrent.futures
import http.client
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import time
import unittest

from shared import background_options

HERE = Path(__file__).parent
COORDINATOR=Path(os.environ.get('LATIA_TEST_SHARED_ENTRY',str(HERE/'shared.py')))
FAKE = '''import http.server,json,os,sys,time,threading
from pathlib import Path
c=json.loads(Path(sys.argv[sys.argv.index('--config')+1]).read_text())
log=Path(c['test_log'])
attempts={}
with log.open('a') as f:f.write(str(os.getpid())+'\\n')
class H(http.server.BaseHTTPRequestHandler):
 def log_message(self,*a):pass
 def do_GET(self):self.answer({'ok':True})
 def do_POST(self):
  body=json.loads(self.rfile.read(int(self.headers['Content-Length'])))
  with log.with_suffix('.calls').open('a') as f:f.write(str(body.get('value'))+'\\n')
  if body.get('response_format',{}).get('type')=='json_schema':
   marker=body.get('value','schema');attempts[marker]=attempts.get(marker,0)+1
   content={'JSON':{'status':'ready','count':3}} if attempts[marker]==1 or body.get('always_invalid') else {'status':'ready','count':3}
   self.answer({'id':'schema-test','model':'strata','created':1,'choices':[{'message':{'role':'assistant','content':json.dumps(content)},'finish_reason':'stop'}],'usage':{'completion_tokens':12}});return
  time.sleep(body.get('delay',.05))
  self.answer({'pid':os.getpid(),'console':bool(__import__('ctypes').windll.kernel32.GetConsoleWindow()) if os.name=='nt' else False,'value':body.get('value'),'choices':[{'message':{'content':'READY'}}]})
 def answer(self,value):
  data=json.dumps(value).encode();self.send_response(200);self.send_header('Content-Length',str(len(data)));self.end_headers();self.wfile.write(data)
http.server.ThreadingHTTPServer(('127.0.0.1',c['port']),H).serve_forever()
'''


class SharedModelTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.root = Path(self.temp.name)
        self.launcher = self.root / 'fake.py'; self.launcher.write_text(FAKE)
        self.log = self.root / 'starts.txt'
        self.children = []
        self.env = dict(os.environ, LOCALAPPDATA=str(self.root), STRATA_API_KEY='test-client')

    def start(self,host_job=False,owned_stdin=False):
        from shared import port
        p = port()
        cfg = self.root / (str(p) + '.json')
        cfg.write_text(json.dumps({'port':p,'args':['--native',str(self.root/'model.gguf'),'--max-context','32768'],'test_log':str(self.log)}))
        command=[sys.executable,str(COORDINATOR),str(self.launcher),'serve','--config',str(cfg)]
        if owned_stdin:command.append('--client-stdin')
        if host_job:
            helper=self.root/'host_job.py'
            helper.write_text('''import ctypes,os,subprocess,sys,time
from pathlib import Path
from ctypes import wintypes as w
api=ctypes.WinDLL('kernel32',use_last_error=True)
api.CreateJobObjectW.restype=w.HANDLE
api.GetCurrentProcess.restype=w.HANDLE
api.SetInformationJobObject.argtypes=[w.HANDLE,ctypes.c_int,ctypes.c_void_p,w.DWORD]
api.AssignProcessToJobObject.argtypes=[w.HANDLE,w.HANDLE]
job=api.CreateJobObjectW(None,None)
limits=ctypes.create_string_buffer(144)
w.DWORD.from_buffer(limits,16).value=0x2000|0x800
assert api.SetInformationJobObject(job,9,limits,ctypes.sizeof(limits))
assert api.AssignProcessToJobObject(job,api.GetCurrentProcess())
Path(sys.argv[sys.argv.index('--config')+1]+'.host-pid').write_text(str(os.getpid()))
child=subprocess.Popen([sys.executable,*sys.argv[1:]],stdin=sys.stdin,creationflags=getattr(subprocess,"CREATE_NO_WINDOW",0))
while child.poll() is None:time.sleep(.05)
sys.exit(child.returncode)
''')
            command=[sys.executable,str(helper),*command[1:]]
        child = subprocess.Popen(command,env=self.env,stdin=subprocess.PIPE if owned_stdin else subprocess.DEVNULL,stdout=subprocess.DEVNULL,stderr=subprocess.PIPE,**background_options())
        self.children.append(child)
        for _ in range(200):
            if child.poll() is not None:
                self.fail(child.stderr.read().decode())
            try:
                if self.call(p,'/health')['ready']:return p
            except Exception:pass
            time.sleep(.05)
        self.fail('Shared bridge did not start')

    def call(self, p, route, body=None, key='test-client'):
        connection=http.client.HTTPConnection('127.0.0.1',p,timeout=10)
        try:
            connection.request('GET' if body is None else 'POST',route,None if body is None else json.dumps(body),{'Authorization':'Bearer '+key,'Content-Type':'application/json'})
            response=connection.getresponse();data=response.read()
            if response.status!=200:raise RuntimeError(str(response.status))
            return json.loads(data)
        finally:connection.close()

    def tearDown(self):
        for child in self.children:
            if child.poll() is None:child.kill()
            child.wait();child.stderr.close()
            if child.stdin:child.stdin.close()
        for endpoint in self.root.rglob('endpoint.json'):
            pid=json.loads(endpoint.read_text())['pid']
            if os.name=='nt':subprocess.run(['taskkill','/pid',str(pid),'/T','/F'],stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL,**background_options())
            else:os.kill(pid,15)
        time.sleep(.2)
        self.temp.cleanup()

    def test_simultaneous_clients_share_model_and_survive_release(self):
        with concurrent.futures.ThreadPoolExecutor(2) as pool:
            ports=list(pool.map(lambda _:self.start(),range(2)))
        self.assertEqual(len(self.log.read_text().splitlines()),1)
        with concurrent.futures.ThreadPoolExecutor(8) as pool:
            started=time.monotonic()
            results=list(pool.map(lambda i:self.call(ports[i%2],'/v1/chat/completions',{'value':i,'delay':.1}),range(8)))
        self.assertGreaterEqual(time.monotonic()-started,.72)
        self.assertEqual({r['value'] for r in results},set(range(8)))
        self.assertEqual(len({r['pid'] for r in results}),1)
        self.assertFalse(any(r['console'] for r in results), 'The nested model process opened a console')
        # Startup races may append children in a different order than map's
        # returned ports. Terminate the bridge serving the first actual port.
        target=next(c for c in self.children if str(ports[0])+'.json' in ' '.join(c.args))
        target.kill();target.wait()
        self.assertTrue(self.call(ports[1],'/health')['ready'])
        self.assertEqual(self.call(ports[1],'/v1/chat/completions',{'value':'after-close'})['value'],'after-close')
        third=self.start()
        self.assertEqual(self.call(third,'/v1/chat/completions',{})['pid'],results[0]['pid'])
        with self.assertRaises(RuntimeError):self.call(third,'/health',key='wrong')
        with self.assertRaises(RuntimeError):self.call(third,'/v1/vram',{'reserve_mib':1})
        with self.assertRaises(RuntimeError):self.call(third,'/v1/unload',{})

    @unittest.skipUnless(os.name=='nt','Windows Job lifetime')
    def test_host_first_owner_survives_whole_host_job_exit(self):
        endpoint=self.start(host_job=True)
        host=self.children[-1]
        native=self.call(endpoint,'/v1/chat/completions',{})['pid']
        node=self.start()
        self.assertEqual(self.call(node,'/v1/chat/completions',{})['pid'],native)
        cfg=Path(host.args[host.args.index('--config')+1])
        host_pid=int(Path(str(cfg)+'.host-pid').read_text())
        subprocess.run(['taskkill','/pid',str(host_pid),'/F'],check=True,stdout=subprocess.DEVNULL,**background_options())
        host.wait(timeout=5)
        self.assertEqual(self.call(node,'/v1/chat/completions',{'value':'after-host-exit'})['pid'],native)
        self.assertEqual(len(self.log.read_text().splitlines()),1)

    @unittest.skipUnless(os.name=='nt','Windows Job lifetime')
    def test_normal_host_close_only_releases_its_client(self):
        endpoint=self.start(host_job=True,owned_stdin=True)
        host=self.children[-1]
        native=self.call(endpoint,'/v1/chat/completions',{})['pid']
        node=self.start()
        host.stdin.close();host.wait(timeout=5)
        self.assertEqual(host.returncode,0)
        self.assertEqual(self.call(node,'/v1/chat/completions',{'value':'after-graceful-close'})['pid'],native)
        self.assertEqual(len(self.log.read_text().splitlines()),1)

    def test_cancelled_waiter_does_not_run_or_block_other_clients(self):
        first,second=self.start(),self.start()
        with concurrent.futures.ThreadPoolExecutor() as pool:
            active=pool.submit(self.call,first,'/v1/chat/completions',{'value':'active','delay':1})
            time.sleep(.2)
            cancelled=http.client.HTTPConnection('127.0.0.1',second,timeout=5)
            cancelled.request('POST','/v1/chat/completions',json.dumps({'value':'cancelled'}),{'Authorization':'Bearer test-client','Content-Type':'application/json'})
            time.sleep(.2);cancelled.close()
            self.assertEqual(active.result()['value'],'active')
        self.assertEqual(self.call(second,'/v1/chat/completions',{'value':'next'})['value'],'next')
        self.assertNotIn('cancelled',self.log.with_suffix('.calls').read_text().splitlines())

    def test_chunked_agent_request_body(self):
        endpoint=self.start()
        conn=http.client.HTTPConnection('127.0.0.1',endpoint,timeout=10)
        conn.request('POST','/v1/chat/completions',iter([b'{"value":',b'"chunked"}']),{'Authorization':'Bearer test-client','Content-Type':'application/json'},encode_chunked=True)
        result=conn.getresponse()
        self.assertEqual(result.status,200)
        self.assertEqual(json.loads(result.read())['value'],'chunked')
        conn.close()

    def test_strict_schema_retries_once_and_streams_only_valid_output(self):
        endpoint=self.start()
        payload={'value':'strict','stream':True,'messages':[{'role':'user','content':'Return status'}],
                 'response_format':{'type':'json_schema','json_schema':{'name':'status','strict':True,'schema':{
                     'type':'object','properties':{'status':{'const':'ready'},'count':{'const':3}},'required':['status','count'],'additionalProperties':False}}}}
        conn=http.client.HTTPConnection('127.0.0.1',endpoint,timeout=10)
        conn.request('POST','/v1/chat/completions',json.dumps(payload),{'Authorization':'Bearer test-client','Content-Type':'application/json'})
        response=conn.getresponse();wire=response.read().decode();conn.close()
        self.assertEqual(response.status,200)
        frames=[json.loads(line[6:]) for line in wire.splitlines() if line.startswith('data: ') and line!='data: [DONE]']
        self.assertEqual(json.loads(frames[0]['choices'][0]['delta']['content']),{'status':'ready','count':3})
        self.assertEqual(frames[-1]['choices'][0]['finish_reason'],'stop')
        self.assertEqual(frames[-1]['usage']['completion_tokens'],12)
        self.assertEqual(self.log.with_suffix('.calls').read_text().splitlines().count('strict'),2)
        payload.update(value='invalid',always_invalid=True,stream=False)
        with self.assertRaisesRegex(RuntimeError,'502'):self.call(endpoint,'/v1/chat/completions',payload)
        self.assertEqual(self.log.with_suffix('.calls').read_text().splitlines().count('invalid'),2)
        payload['response_format']['json_schema']['schema']={'$ref':'https://example.invalid/schema'}
        with self.assertRaisesRegex(RuntimeError,'400'):self.call(endpoint,'/v1/chat/completions',payload)

    def test_cancel_at_queue_handoff_releases_head_ticket(self):
        import collections
        from types import SimpleNamespace
        from unittest.mock import Mock, patch
        from shared import acquire_slot
        previous, ticket = object(), object()
        server = SimpleNamespace(queue=collections.deque([previous]), active=0, condition=Mock())
        server.condition.wait.side_effect = lambda _: server.queue.popleft()
        connection = Mock(); connection.recv.return_value = b''
        with patch('shared.select.select', return_value=([connection], [], [])):
            self.assertFalse(acquire_slot(server, ticket, connection))
        self.assertEqual(list(server.queue), [])
        self.assertEqual(server.active, 0)
        server.condition.notify_all.assert_called_once()

    def test_existing_bridge_recovers_after_owner_crash(self):
        endpoint = self.start()
        first = self.call(endpoint, '/v1/chat/completions', {})['pid']
        owner = json.loads(next(self.root.rglob('endpoint.json')).read_text())['pid']
        if os.name == 'nt':
            subprocess.run(['taskkill','/pid',str(owner),'/F'],check=True,stdout=subprocess.DEVNULL,**background_options())
        else:
            os.kill(owner, 9)
        recovered = None
        deadline = time.monotonic() + 40
        while time.monotonic() < deadline:
            self.assertIsNone(self.children[0].poll(), 'A missed heartbeat killed the client bridge')
            try:
                recovered = self.call(endpoint, '/v1/chat/completions', {})['pid']
                break
            except Exception:
                time.sleep(.3)
        self.assertIsNotNone(recovered)
        self.assertNotEqual(first, recovered)
        self.assertEqual(len(self.log.read_text().splitlines()), 2)

    @unittest.skipUnless(os.name == 'nt', 'Windows console behavior')
    def test_background_python_has_no_console(self):
        from shared import background_options
        options = background_options()
        self.assertTrue(options['creationflags'] & subprocess.CREATE_NO_WINDOW)
        self.assertFalse(options['creationflags'] & subprocess.DETACHED_PROCESS)
        result = subprocess.run([sys.executable, '-c',
            'import ctypes; print(bool(ctypes.windll.kernel32.GetConsoleWindow()))'],
            capture_output=True, text=True, check=True, **options)
        self.assertEqual(result.stdout.strip(), 'False')
        probe = self.root / 'nested_probe.py'
        probe.write_text("import subprocess,sys; result=subprocess.run([sys.executable, '-c', 'import ctypes; print(bool(ctypes.windll.kernel32.GetConsoleWindow()))'],check=True,capture_output=True,text=True); print(result.stdout.strip())")
        nested = subprocess.run([sys.executable, str(COORDINATOR), '--runtime', str(probe)],
                                capture_output=True, text=True, check=True, **options)
        self.assertEqual(nested.stdout.strip(), 'False')


    def test_owner_crash_recovery_does_not_leave_old_native_process(self):
        first=self.start()
        original=self.call(first,'/v1/chat/completions',{})['pid']
        endpoint=next(self.root.rglob('endpoint.json'))
        pid=json.loads(endpoint.read_text())['pid']
        if os.name=='nt':subprocess.run(['taskkill','/pid',str(pid),'/F'],check=True,stdout=subprocess.DEVNULL,**background_options())
        else:os.kill(pid,9)
        time.sleep(.5)
        if os.name=='nt':
            listed=subprocess.check_output(['tasklist','/FI','PID eq '+str(original),'/FO','CSV','/NH'],**background_options()).decode(errors='replace')
            self.assertNotIn('"'+str(original)+'"',listed)
        second=self.start()
        self.assertNotEqual(self.call(second,'/v1/chat/completions',{})['pid'],original)
        self.assertEqual(len(self.log.read_text().splitlines()),2)


if __name__=='__main__':unittest.main()
