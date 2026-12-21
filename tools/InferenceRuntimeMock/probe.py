import argparse,importlib.util,json,pathlib,socket,subprocess,sys,tempfile,threading,time,urllib.request,urllib.error
parser=argparse.ArgumentParser()
parser.add_argument('--relay-source',required=True,type=pathlib.Path)
parser.add_argument('--app',required=True,type=pathlib.Path)
parser.add_argument('--mock',required=True,type=pathlib.Path)
opts=parser.parse_args()
source=opts.relay_source.resolve()
spec=importlib.util.spec_from_file_location('inference_relay',source)
mod=importlib.util.module_from_spec(spec);sys.modules[spec.name]=mod;spec.loader.exec_module(mod)
keys=[str(i)*64 for i in (1,2,3,4)]
server=mod.RelayServer(('127.0.0.1',0),'/inference',mod.Auth(','.join(keys)))
threading.Thread(target=server.serve_forever,daemon=True).start()
base='http://127.0.0.1:%d/inference'%server.server_address[1]
def port():
    with socket.socket() as s:s.bind(('127.0.0.1',0));return s.getsockname()[1]
with tempfile.TemporaryDirectory(prefix='llatia-inference-probe-') as d:
    directory=pathlib.Path(d)
    model=directory/'Qwen4-test.gguf';model.write_bytes(b'fake runtime probe only')
    registration=directory/'pc1.json';registration.write_text(json.dumps({'node':'pc1','relay':base,'workerKey':keys[0]}))
    config=directory/'node.json'
    config.write_text(json.dumps({'runtimePath':str(opts.mock.resolve()),
        'modelPath':str(model),'registrationPath':str(registration),'modelId':'Qwen4-test','apiPort':port(),'runtimePort':port(),'cpuExperts':False}))
    log=directory/'node.log'
    with log.open('w+') as output:
        proc=subprocess.Popen([str(opts.app.resolve()),'--config',str(config)],
                              stdout=output,stderr=subprocess.STDOUT,creationflags=subprocess.CREATE_NO_WINDOW)
        try:
            deadline=time.monotonic()+20
            while server.pool.health()['onlineWorkers']!=1 and proc.poll() is None and time.monotonic()<deadline:time.sleep(.2)
            assert server.pool.health()['onlineWorkers']==1,('worker offline',proc.poll(),log.read_text())
            def request(text,stream=False):
                data=json.dumps({'model':'qwen4','messages':[{'role':'user','content':text}],'stream':stream}).encode()
                with urllib.request.urlopen(urllib.request.Request(base+'/v1/chat/completions',data=data,
                        headers={'Authorization':'Bearer '+keys[3],'Content-Type':'application/json'}),timeout=30) as reply:return reply.read().decode()
            plain=json.loads(request('test'))
            assert plain['choices'][0]['message']['content']=='mock-ok',plain
            streamed=request('test',True)
            assert 'mock-ok' in streamed and 'data: [DONE]' in streamed,streamed
            failed=request('fail',True)
            assert '"error"' in failed and '[DONE]' not in failed,failed
            print('PASS: independent LLATIA host, actual loopback API and worker, relay non-stream + SSE, upstream error does not become success.')
        finally:
            if proc.poll() is None:
                subprocess.run(['taskkill','/PID',str(proc.pid),'/T','/F'],capture_output=True)
                proc.wait(timeout=10)
            output.flush()
            print(log.read_text()[-1200:])
server.shutdown();server.server_close()
