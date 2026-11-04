#!/usr/bin/env python3
"""Native Linux package acceptance. Standard library only; disposable profiles and loopback provider."""
import argparse, base64, contextlib, fcntl, hashlib, http.server, json, os, pathlib, platform, shutil, signal, sqlite3, subprocess, tempfile, threading, time, zipfile

P = argparse.ArgumentParser()
P.add_argument('--archive', required=True)
P.add_argument('--sha256', required=True)
P.add_argument('--results', required=True)
P.add_argument('--fixtures', required=True)
args = P.parse_args()
assert platform.system() == 'Linux', 'This acceptance runner requires a Linux kernel'
results = pathlib.Path(args.results).resolve(); results.mkdir(parents=True, exist_ok=True)
archive = pathlib.Path(args.archive).resolve()
assert hashlib.sha256(archive.read_bytes()).hexdigest() == args.sha256.lower(), 'Archive checksum mismatch'
root = pathlib.Path(tempfile.mkdtemp(prefix='automaton-linux-acceptance-'))
payload = root / 'package'; payload.mkdir()
with zipfile.ZipFile(archive) as package:
    for entry in package.infolist():
        assert (payload / entry.filename).resolve().is_relative_to(payload), 'Archive path escapes fixture'
    package.extractall(payload)
manifest = json.loads((payload / 'cli-package.json').read_text(encoding='utf-8-sig'))
assert manifest['runtime'] == 'linux-x64' and manifest['selfContained']
for asset in manifest['assets']:
    file = payload / asset['path']
    assert file.resolve().is_relative_to(payload), 'Manifest path escapes fixture'
    assert file.stat().st_size == asset['bytes'] and hashlib.sha256(file.read_bytes()).hexdigest().upper() == asset['sha256'].upper(), 'Payload integrity failure'
for name in ['automaton', 'Automaton.Cli']: (payload / name).chmod(0o755)
exe = str(payload / manifest['entryPoint'])
profile = root / 'profile'; workspace = root / 'workspace α 😀'; workspace.mkdir()
env = os.environ.copy(); env.update(AUTOMATON_CLI_HOME=str(profile), DOTNET_ROOT=str(root/'no-dotnet'), DOTNET_MULTILEVEL_LOOKUP='0')
checks = []; invocations = 0; started = time.monotonic()
public_root = None

def check(name, condition=True):
    assert condition, name
    checks.append(name)
    (results/'progress.json').write_text(json.dumps({'status':'running','checks':checks,'invocations':invocations,'elapsedSeconds':round(time.monotonic()-started,2)},ensure_ascii=False,indent=2))

def run(*words, code=0, custom_env=None, timeout=180):
    global invocations
    invocations += 1
    proc = subprocess.Popen([exe, *words], cwd=workspace, env=custom_env or env, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True, start_new_session=True)
    try: out, err = proc.communicate(timeout=timeout)
    except BaseException:
        with contextlib.suppress(ProcessLookupError): os.killpg(proc.pid, signal.SIGKILL)
        proc.communicate(); raise
    assert proc.returncode == code, f'{words[:3]}: expected {code}, got {proc.returncode}: {out[-1600:]} {err[-1600:]}'
    return out, err

def obj(*words, code=0, custom_env=None):
    out, err = run(*words, '--format', 'json', code=code, custom_env=custom_env)
    return json.loads(out)

class Provider(http.server.BaseHTTPRequestHandler):
    def log_message(self, *_): pass
    def do_POST(self):
        assert self.path == '/v1/chat/completions'
        request = json.loads(self.rfile.read(int(self.headers['Content-Length'])))
        self.server.requests.append(request)
        mode = self.server.mode
        if mode in ['script', 'question', 'loop'] and len(self.server.requests) == 1:
            script = {'script':'Console.WriteLine("linux-worker"); return 6 * 7;', 'timeoutMs':60000}
            if mode == 'question': script['script']='await Context.AskQuestionCallback!(new QuestionRequest { Question = "Choose" }); return 1;'
            if mode == 'loop': script={'script':'File.WriteAllText('+json.dumps(str(workspace/'worker.pid'))+', Environment.ProcessId.ToString()); while(true) {}', 'noTimeout':True}
            delta={'tool_calls':[{'index':0,'id':'linux-fixture-call','type':'function','function':{'name':'csharp_script','arguments':json.dumps(script)}}]}
            finish='tool_calls'
        elif mode == 'deny':
            delta={'tool_calls':[{'index':0,'id':'denied-call','type':'function','function':{'name':'shell','arguments':json.dumps({'command':'touch denied-marker'})}}]};finish='tool_calls'
        else: delta={'content':'Linux fixture reply α😀'};finish='stop'
        body=('data: '+json.dumps({'choices':[{'delta':delta,'finish_reason':finish}]},ensure_ascii=False)+'\n\ndata: [DONE]\n\n').encode()
        self.send_response(200);self.send_header('Content-Type','text/event-stream');self.send_header('Content-Length',str(len(body)));self.send_header('Connection','close');self.end_headers()
        split=max(1,body.find('α'.encode())+1)
        try: self.wfile.write(body[:split]);self.wfile.flush();time.sleep(.01);self.wfile.write(body[split:])
        except (BrokenPipeError,ConnectionResetError): pass

server=http.server.ThreadingHTTPServer(('127.0.0.1',0),Provider);server.mode='text';server.requests=[]
thread=threading.Thread(target=server.serve_forever,daemon=True);thread.start()
def scenario(name): server.mode=name;server.requests=[]
summary={'schemaVersion':1,'kernel':platform.release(),'machine':platform.machine(),'dotnetInstalled':shutil.which('dotnet') is not None,'packageVersion':manifest['version'],'packageSha256':args.sha256,'scope':'Linux package processes; isolated profiles; loopback fake provider; no real peer/model','checks':checks,'status':'running'}
try:
    early=env.copy();early['AUTOMATON_CLI_HOME']='relative-invalid'
    for words in [('--version',),('--help',),('completion','bash'),('config','--help'),('models','--help'),('devices','--help')]:
        out,err=run(*words,custom_env=early);check('early '+' '.join(words),bool(out) and not err and not profile.exists())
    # Keep the input pipe open: cancellation must not wait for stdin EOF.
    waiting=subprocess.Popen([exe,'run','--stdin','--timeout','60','--format','json'],cwd=workspace,env=env,stdin=subprocess.PIPE,stdout=subprocess.PIPE,stderr=subprocess.PIPE,text=True,start_new_session=True)
    try:
        time.sleep(5);assert waiting.poll() is None,'Stdin fixture exited before signal'
        waiting.send_signal(signal.SIGTERM)
        waiting.wait(timeout=15)
        out,err=waiting.communicate(timeout=5)
        assert waiting.returncode==130,f'SIGTERM stdin: expected graceful exit 130, got {waiting.returncode}'
        result=json.loads(out)
        check('SIGTERM interrupts stalled stdin without creating a profile',waiting.returncode==130 and result['status']=='cancelled' and result['exitCode']==130 and not profile.exists())
    finally:
        if waiting.poll() is None:
            with contextlib.suppress(ProcessLookupError):os.killpg(waiting.pid,signal.SIGKILL)
            waiting.communicate()
    check('cold inspection creates no database',obj('config','show')['data']['configured'] is False and not (profile/'configcli.db').exists())
    check('cold model listing creates no database',obj('models','list')['data']['providers']==[] and not (profile/'configcli.db').exists())
    check('cold device status creates no database',obj('devices','status')['data']['mode']=='None' and not (profile/'configcli.db').exists())
    obj('devices','list',code=5);obj('devices','connect','fixture-peer','--check',code=5)
    check('disabled device inspection creates no database',not (profile/'configcli.db').exists())
    definition=root/'providers.json';definition.write_text(json.dumps({'providers':{'fixture':{'type':'openai-compatible','baseUrl':f'http://127.0.0.1:{server.server_port}/v1','defaultModel':'initial-model','apiKey':'synthetic-private-key'}}}))
    obj('config','import-providers','--file',str(definition),'--provider','fixture')
    obj('config','set','llm.provider','fixture');obj('config','set','llm.model','linux-model');obj('config','set','theme','Grape')
    obj('models','set','--provider','fixture','--model','linux-model')
    listed=obj('models','list')['data']['providers']
    check('configured model selection and listing',any(item['id']=='fixture' and item['model']=='linux-model' and item['active'] for item in listed) and not server.requests)
    before_probe=hashlib.sha256((profile/'configcli.db').read_bytes()).hexdigest();scenario('text')
    probe=obj('models','test','--provider','fixture','--model','probe-override')
    check('bounded model probe without settings or chat writes',probe['data']['status']=='passed' and len(server.requests)==1 and server.requests[0]['model']=='probe-override' and server.requests[0]['max_tokens']==128 and not server.requests[0].get('tools') and 'Linux fixture reply' not in json.dumps(probe) and hashlib.sha256((profile/'configcli.db').read_bytes()).hexdigest()==before_probe)
    scenario('deny');obj('models','test',code=1)
    check('model probe refuses tool replies without execution',len(server.requests)==1 and not (workspace/'denied-marker').exists())
    scenario('text')
    instructions=root/'instructions.txt';instructions.write_text('Linux instructions α😀 [PROJECTCONTEXT]')
    obj('config','set','systemPrompt','--value-file',str(instructions))
    shown=obj('config','show');check('configuration redaction and model resolver', 'synthetic-private-key' not in json.dumps(shown) and shown['data']['resolvedDefault']=={'provider':'fixture','model':'linux-model'} and not server.requests)
    # Use a separate public ancestor: the main harness root is already private.
    public_root=pathlib.Path(tempfile.mkdtemp(prefix='automaton-linux-public-profile-'));public_root.chmod(0o755)
    def selected(directory):
        value=env.copy();value['AUTOMATON_CLI_HOME']=str(directory);return value
    fresh=public_root/'fresh'
    obj('config','set','theme','Grape',custom_env=selected(fresh))
    check('new Unix profile is owner-only beneath public parent',fresh.stat().st_mode & 0o777 == 0o700)
    legacy=public_root/'legacy';shutil.copytree(profile,legacy);legacy.chmod(0o775)
    before=hashlib.sha256((legacy/'configcli.db').read_bytes()).hexdigest()
    out,err=run('config','set','theme','Forest',code=2,custom_env=selected(legacy))
    check('public legacy profile refuses writes without chmod or database mutation','private' in (out+err).lower() and legacy.stat().st_mode & 0o777 == 0o775 and hashlib.sha256((legacy/'configcli.db').read_bytes()).hexdigest()==before)
    shown=obj('config','show',custom_env=selected(legacy))
    check('legacy read-only inspection remains redacted','synthetic-private-key' not in json.dumps(shown))
    out,_=run('doctor','--format','json',code=5,custom_env=selected(legacy))
    check('doctor reports unsafe legacy permissions','private' in out.lower())
    migration=root/'legacy backup';destination=public_root/'migrated'
    obj('profile','backup',str(migration),custom_env=selected(legacy))
    obj('profile','restore',str(migration),'--to',str(destination),custom_env=selected(legacy))
    obj('config','set','theme','Forest',custom_env=selected(destination))
    check('legacy cold backup migrates into private writable profile',destination.stat().st_mode & 0o777 == 0o700 and legacy.stat().st_mode & 0o777 == 0o775)
    profile.chmod(0o775);obj('config','set','theme','Grape')
    check('private ancestor protects existing child without chmod',profile.stat().st_mode & 0o777 == 0o775)
    linked=root/'linked-public';linked.symlink_to(legacy,target_is_directory=True)
    run('config','set','theme','Forest',code=2,custom_env=selected(linked))
    check('physical profile target checked across private lexical ancestor')
    linked_db=root/'linked-database';linked_db.mkdir(mode=0o700);(linked_db/'configcli.db').symlink_to(legacy/'configcli.db')
    run('config','set','theme','Forest',code=2,custom_env=selected(linked_db))
    check('database link into public directory refused',hashlib.sha256((legacy/'configcli.db').read_bytes()).hexdigest()==before)
    project=obj('project','add',str(workspace),'--name','Linux α😀')['data']['id'];check('project registration',bool(project))
    first=obj('run','Hello α😀','--cwd',str(workspace));chat=first['runId']
    check('native HTTP SSE Unicode chat',first['answer']=='Linux fixture reply α😀' and len(server.requests)==1 and server.requests[0]['model']=='linux-model')
    check('assistant instructions delivered',any('Linux instructions α😀' in str(message.get('content')) for message in server.requests[0]['messages']))
    scenario('text');out,_=run('run','Follow-up','--resume',chat,'--format','jsonl')
    events=[json.loads(line) for line in out.splitlines()];check('JSONL resume exactly one result',len([e for e in events if e['type']=='result'])==1 and events[-1]['exitCode']==0)
    notes=workspace/'notes α😀.md';notes.write_text('Attached α😀 text')
    fixtures=pathlib.Path(args.fixtures)
    for name in ['quadrants.png','quadrants.bmp','quadrants.gif','quadrants.webp','quadrants.tiff','multipage.tiff']:
        picture=workspace/name;shutil.copy2(fixtures/name,picture);scenario('text')
        result=obj('run','--cwd',str(workspace),'--attach',str(notes),'--attach',str(picture))
        user=next(m for m in server.requests[0]['messages'] if m['role']=='user')
        parts=user['content'];image=next(p for p in parts if p['type']=='image_url')['image_url']['url']
        check('native image '+name,result['exitCode']==0 and image.startswith('data:image/') and 'Attached α😀 text' in next(p for p in parts if p['type']=='text')['text'] and image not in json.dumps(result))
    for name in ['too-many-frames.gif','too-many-pages.tiff']:
        scenario('text');bad=workspace/name;shutil.copy2(fixtures/name,bad)
        obj('run','--cwd',str(workspace),'--attach',str(bad),code=2);check('decoded budget '+name,not server.requests)
    scenario('deny');obj('run','Denied','--cwd',str(workspace),code=3);check('unapproved shell denied',not (workspace/'denied-marker').exists())
    scenario('script');result=obj('run','Run arithmetic','--cwd',str(workspace),'--allow-tool','csharp_script','--timeout','120')
    check('self-contained C# worker',len(server.requests)==2 and any('42' in str(m.get('content')) for m in server.requests[-1]['messages'] if m['role']=='tool'))
    scenario('question');obj('run','Ask a question','--cwd',str(workspace),'--allow-tool','csharp_script','--timeout','120',code=4);check('worker question remains input required',len(server.requests)==1)
    for interrupt,output_format in [(signal.SIGINT,'json'),(signal.SIGTERM,'jsonl')]:
        scenario('loop');marker=workspace/'worker.pid';marker.unlink(missing_ok=True)
        proc=subprocess.Popen([exe,'run','Cancel worker','--cwd',str(workspace),'--allow-tool','csharp_script','--timeout','120','--format',output_format],cwd=workspace,env=env,stdin=subprocess.DEVNULL,stdout=subprocess.PIPE,stderr=subprocess.PIPE,text=True,start_new_session=True)
        worker=None;label=interrupt.name
        try:
            deadline=time.monotonic()+100
            while worker is None and proc.poll() is None and time.monotonic()<deadline:
                try:
                    candidate=int(marker.read_text())
                    if candidate>0:worker=candidate
                except (FileNotFoundError,ValueError):pass # WriteAllText may still be filling the marker.
                if worker is None:time.sleep(.05)
            assert worker is not None,label+': worker did not start before cancellation acceptance deadline'
            proc.send_signal(interrupt)
            out,err=proc.communicate(timeout=15)
            events=[json.loads(line) for line in out.splitlines()]
            terminal=[event for event in events if event['type']=='result']
            check(label+' cancels complete worker turn with one terminal result',proc.returncode==130 and len(terminal)==1 and events[-1]==terminal[0] and terminal[0]['status']=='cancelled' and terminal[0]['exitCode']==130)
            deadline=time.monotonic()+5
            while pathlib.Path(f'/proc/{worker}').exists() and time.monotonic()<deadline:time.sleep(.05)
            check(label+' cancelled worker reaped',not pathlib.Path(f'/proc/{worker}').exists())
            saved=obj('chat','show',terminal[0]['runId'])
            state=saved['data']['state']
            users=[message for message in state['messages'] if message['role']=='user' and message.get('content')=='Cancel worker']
            check(label+' cancelled chat retains one input and its folder',len(users)==1 and state['directory']==str(workspace))
            obj('config','set','theme','Grape');check(label+' releases profile for next writer')
        finally:
            if proc.poll() is None:
                with contextlib.suppress(ProcessLookupError):os.killpg(proc.pid,signal.SIGKILL)
                proc.communicate()
            if worker and pathlib.Path(f'/proc/{worker}/cmdline').exists():
                command=pathlib.Path(f'/proc/{worker}/cmdline').read_bytes()
                if str(payload).encode() in command and b'--cli-script-worker-v1' in command:
                    with contextlib.suppress(ProcessLookupError):os.kill(worker,signal.SIGKILL)
    scenario('text');backup=root/'snapshot # α';restored=root/'restored profile'
    obj('profile','backup',str(backup));obj('profile','verify',str(backup));obj('profile','restore',str(backup),'--to',str(restored))
    restored_env=env.copy();restored_env['AUTOMATON_CLI_HOME']=str(restored)
    reopened=obj('chat','show',chat,custom_env=restored_env);check('cold profile round-trip',bool(reopened['data']) and not server.requests)
    obj('profile','restore',str(backup),'--to',str(restored),code=2);check('existing destination refused')
    with open(profile/'.cli-writer.lock','a+b') as lease:
        fcntl.flock(lease,fcntl.LOCK_EX|fcntl.LOCK_NB)
        obj('config','set','theme','Forest',code=75)
    check('Unix writer lease respected')
    corrupt=root/'corrupt snapshot';shutil.copytree(backup,corrupt)
    with open(corrupt/'configcli.db','ab') as file:file.write(b'corrupt')
    obj('profile','verify',str(corrupt),code=1);check('corrupt snapshot refused')
    check('desktop database untouched',not (profile/'config.db').exists())
    summary['status']='passed'
except BaseException as failure:
    summary['status']='failed';summary['error']=str(failure);raise
finally:
    server.shutdown();server.server_close();thread.join(timeout=5)
    summary['invocations']=invocations;summary['fixtureRoot']=str(root)
    summary['elapsedSeconds']=round(time.monotonic()-started,2)
    summary['distribution']=platform.freedesktop_os_release().get('PRETTY_NAME','unknown')
    (results/'linux-package-acceptance.json').write_text(json.dumps(summary,ensure_ascii=False,indent=2))
    print(json.dumps(summary,ensure_ascii=False,indent=2))
    if public_root is not None:shutil.rmtree(public_root)
    if summary['status']=='passed':shutil.rmtree(root)
