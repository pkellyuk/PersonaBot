#!/usr/bin/env python3
"""Self-contained Linux cold-device/profile smoke; no network, provider or SDK required."""
import argparse, hashlib, json, os, pathlib, platform, sqlite3, subprocess, tempfile, zipfile

parser = argparse.ArgumentParser()
parser.add_argument('--archive', required=True); parser.add_argument('--sha256', required=True); parser.add_argument('--results', required=True)
args = parser.parse_args()
assert platform.system() == 'Linux'
output = pathlib.Path(args.results).resolve(); output.mkdir(parents=True, exist_ok=True)
archive = pathlib.Path(args.archive).resolve()
assert hashlib.sha256(archive.read_bytes()).hexdigest() == args.sha256.lower()
checks = []; invocations = 0
summary = {'schemaVersion':1,'status':'running','kernel':platform.release(),'checks':checks,
           'scope':'Cold Linux device commands and pinned configuration reads only; no TLS/network/live peer certification','packageSha256':args.sha256}
try:
    with tempfile.TemporaryDirectory(prefix='automaton-linux-devices-cold-') as fixture:
        root=pathlib.Path(fixture); payload=root/'package';payload.mkdir();home=root/'profile'
        with zipfile.ZipFile(archive) as package:
            for entry in package.infolist(): assert (payload/entry.filename).resolve().is_relative_to(payload)
            package.extractall(payload)
        manifest=json.loads((payload/'cli-package.json').read_text(encoding='utf-8-sig'))
        assert manifest['runtime']=='linux-x64' and manifest['selfContained']
        for asset in manifest['assets']:
            file=payload/asset['path'];assert file.resolve().is_relative_to(payload)
            assert file.stat().st_size==asset['bytes'] and hashlib.sha256(file.read_bytes()).hexdigest().upper()==asset['sha256'].upper()
        for name in ['automaton','Automaton.Cli']:(payload/name).chmod(0o755)
        assert (payload/'THIRD-PARTY-NOTICES.md').is_file()
        checks.append('package hashes and third-party notice')
        summary['packageVersion']=manifest['version']
        env=os.environ.copy();env.update(AUTOMATON_CLI_HOME=str(home),AUTOMATON_CONNECTION_MODE='',AUTOMATON_MASTER_HOST='',AUTOMATON_MASTER_PORT='',DOTNET_ROOT=str(root/'absent-runtime'),DOTNET_MULTILEVEL_LOOKUP='0')
        def run(*words, code=0, custom=None):
            global invocations
            invocations+=1
            result=subprocess.run([str(payload/'automaton'),*words],env=custom or env,cwd=root,stdin=subprocess.DEVNULL,capture_output=True,text=True,timeout=30)
            assert result.returncode==code,(words,result.returncode,result.stdout[-1000:],result.stderr[-1000:])
            assert not result.stderr
            return result.stdout
        early=env.copy();early['AUTOMATON_CLI_HOME']='relative-invalid'
        assert 'devices connect' in run('devices','--help',custom=early) and not home.exists()
        checks.append('device help is harmless')
        status=json.loads(run('devices','status','--format','json'))
        assert status['data']['mode']=='None' and not status['data']['configured'] and not (home/'configcli.db').exists()
        checks.append('cold status creates no database')
        for words in [('devices','list'),('devices','connect','fixture-peer','--check')]:run(*words,'--format','json',code=5)
        assert not (home/'configcli.db').exists();checks.append('disabled network commands create no database')
        bad=env.copy();bad['AUTOMATON_CONNECTION_MODE']='invalid'
        run('devices','status','--format','json',code=2,custom=bad);checks.append('invalid role override refused')
        db=sqlite3.connect(home/'configcli.db')
        try:
            db.execute('CREATE TABLE Config(Key TEXT PRIMARY KEY,Value TEXT,UpdatedAt TEXT)');db.execute('CREATE TABLE Settings(Key TEXT PRIMARY KEY,Value TEXT,UpdatedAt TEXT)')
            db.execute('INSERT INTO Config VALUES(?,?,?)',('connection_config',json.dumps({'mode':'Slave','auth':{'sharedKey':'synthetic-secret'},'slave':{'server':'must-not-contact.invalid','port':8443}}),'fixture'))
            pin_key='cli_relay_certificate_pin:wss://must-not-contact.invalid:8443'
            db.execute('INSERT INTO Settings VALUES(?,?,?)',(pin_key,'0'*64,'fixture'));db.commit()
            before=hashlib.sha256((home/'configcli.db').read_bytes()).hexdigest()
            shown=run('devices','status','--format','json')
            assert 'synthetic-secret' not in shown and 'must-not-contact.invalid' not in shown and '0'*64 not in shown
            assert json.loads(shown)['data']['trust']=='endpoint SHA-256 pin'
            assert hashlib.sha256((home/'configcli.db').read_bytes()).hexdigest()==before
            checks.append('minimal legacy schema read-only pinned status and redaction')
            for invalid in ['malformed-pin',sqlite3.Binary(b'not-text')]:
                db.execute('UPDATE Settings SET Value=? WHERE Key=?',(invalid,pin_key));db.commit()
                run('devices','status','--format','json',code=2)
            checks.append('malformed and non-text pins refuse without fallback')
            disabled=env.copy();disabled['AUTOMATON_CONNECTION_MODE']='None'
            state=json.loads(run('devices','status','--format','json',custom=disabled))
            assert state['data']['mode']=='None' and state['data']['overridden']
            run('devices','list','--format','json',code=5,custom=disabled)
            assert not (home/'config.db').exists();checks.append('effective disabled override and desktop isolation')
        finally:db.close()
        assert home.stat().st_mode & 0o777 == 0o700;checks.append('new profile remains owner-only')
    summary['status']='passed';summary['fixtureRemoved']=True
except BaseException as failure:
    summary['status']='failed';summary['error']=str(failure);raise
finally:
    summary['invocations']=invocations
    (output/'linux-device-smoke.json').write_text(json.dumps(summary,indent=2))
    print(json.dumps(summary,indent=2))
