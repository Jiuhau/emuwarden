"""和中控台真对接：从中控台仓库导出一个提交到临时目录，用它的命令行装包、更新失败退回、移除、重装、连数据删。

用法（在仓库根目录）：python smoke/console.py <安装包 zip> <中控台仓库> [--commit 提交号]
不写提交号就用 main 现在的最新提交。只用提交过的内容，别人工作树里没提交的改动不带进来。
会启动一个隔离的 EmuWarden 实例和假 adb。雷电、MuMu 各用一份假目录，见 src/Isolation.cs。
"""
import argparse,json,os,shutil,subprocess,sys,tempfile,time,urllib.request,zipfile,hashlib
from pathlib import Path
from smoke import free_ports
parser=argparse.ArgumentParser(description='和中控台对接'); parser.add_argument('package',type=Path); parser.add_argument('console',type=Path)
parser.add_argument('--commit',default='main'); options=parser.parse_args()
zip1=options.package.resolve(); W=Path(__file__).resolve().parents[1]
def git(*a): return subprocess.run(['git','-C',str(options.console),*a],capture_output=True,check=True).stdout.decode('utf-8').strip()
commit=git('rev-parse','--verify',options.commit+'^{commit}'); print('中控台用的提交：',git('log','-1','--format=%H %s',commit),flush=True)
box=Path(os.path.realpath(tempfile.mkdtemp(prefix='emuwarden-smoke-console-')))
t0=time.time()
def step(n,ok,d=''):
    print(f"[{'PASS' if ok else 'FAIL'}] {time.time()-t0:4.0f}s {n}",'' if ok else d,flush=True)
    if not ok: raise SystemExit(1)
try:
    app=box/'consoleapp'; git('archive','--format=zip','-o',str(box/'console.zip'),commit); zipfile.ZipFile(box/'console.zip').extractall(app)
    local=box/'user/AppData/Local'; root=local/'Programs/EmuWarden'; data=local/'EmuWarden'; cdata=box/'console'
    for d in (root,data,cdata,box/'user/AppData/Roaming',local/'AgentConsole'): d.mkdir(parents=True)
    ld=box/'fake/ld'; shutil.copytree(W/'smoke/FakeEmulator/bin/Release/net8.0',ld)
    for n in ('ldconsole','adb','emutest-server','emutest-player'): shutil.copy2(ld/'FakeEmulator.exe',ld/f'{n}.exe')
    mumu=box/'fake/mumu'; shutil.copytree(W/'smoke/FakeEmulator/bin/Release/net8.0',mumu/'nx_main'); shutil.copy2(mumu/'nx_main/FakeEmulator.exe',mumu/'nx_main/mumu-cli.exe')
    ports=free_ports(3)
    (root/'paths.json').write_text(json.dumps({'Instance':'c2c-'+box.name[-6:],'Sandbox':str(box),'TestEmulatorProcess':'emutest-player.exe','LdPlayerDir':str(ld),'MuMuDir':str(mumu),'DataDir':str(data)}),'utf-8')
    (data/'config.json').write_text(json.dumps({'GatewayPort':ports[0],'UpstreamPort':ports[1],'WebPort':ports[2]}),'utf-8')
    env={k:v for k,v in os.environ.items() if not k.upper().startswith(('AGENT','CLAUDE','CODEX','EMUWARDEN','HERDR','KIMI','ANDROID','PYTHON'))}
    env.update(EMUWARDEN_SANDBOX=str(box),USERPROFILE=str(box/'user'),LOCALAPPDATA=str(local),APPDATA=str(box/'user/AppData/Roaming'),AGENT_CONSOLE_DATA_DIR=str(cdata))
    cli=[sys.executable,str(app/'console_cli.py')]
    (local/'AgentConsole/location.json').write_text(json.dumps({'cli':cli}),'utf-8')
    def run(*a):
        r=subprocess.run([*cli,*a,'--json'],env=env,capture_output=True,timeout=200)
        try: v=json.loads(r.stdout)
        except ValueError: v={'raw':(r.stdout+r.stderr).decode('utf-8','replace')}
        return r.returncode,v
    def log():
        f=next(cdata.rglob('logs/emulators.log'),None); return f.read_text('utf-8','replace')[-2500:] if f else ''
    def health(folder):
        m=json.loads((folder/'plugin.json').read_text('utf-8')); q=urllib.request.Request(m['api']['url']+'/health',headers={'Authorization':'Bearer '+(folder/'web-api-token').read_text()})
        return json.load(urllib.request.build_opener(urllib.request.ProxyHandler({})).open(q,timeout=5))
    code,v=run('plugin','install',str(zip1)); step('中控台装包',code==0 and v['ok'],(v,log())); print('   ',v['message'],v['next'])
    folder=cdata/'plugins/emulators'; step('接口应答的就是装的那版',health(folder)['version']==v['version'],health(folder))
    code,l=run('plugin','list'); row=l['plugins'][0]; step('列出：在用、是中控台装的',row['state']=='ok' and row['managed'],row)
    r=subprocess.run(['cmd','/d','/c',str(root/'doctor.cmd'),'--json'],env=env,capture_output=True); d=json.loads(r.stdout)
    page=next(c for c in d['checks'] if c['id']=='page'); step('体检认出页面同一版',page['state']=='ok',page)
    code,v2=run('plugin','install',str(zip1)); step('同一个包再装：没动',code==0 and not v2['changed'],v2)
    # 下一版：版本号更大，换掉一个脚本
    z2=box/'v2.zip'; new='9.9.9.9'
    with zipfile.ZipFile(zip1) as a, zipfile.ZipFile(z2,'w',zipfile.ZIP_STORED) as b:
        m=json.loads(a.read('manifest.json')); m['version']=new; repl={}
        repl['plugin.json']=a.read('plugin.json').decode().replace(v['version'],new).encode()
        repl['app/mcp/witness.py']=a.read('app/mcp/witness.py')+b'\n'
        for k,x in repl.items(): m['files'][k]=hashlib.sha256(x).hexdigest()
        repl['manifest.json']=json.dumps(m).encode()
        for i in a.infolist(): b.writestr(i,repl.get(i.filename) or a.read(i))
    code,v3=run('plugin','install',str(z2))    # exe 自报旧版本号，等就绪认出不对：正好验整条退回
    if '恢复也没做完' in v3['message']:
        print(log()); sys.path.insert(0,str(W/'setup')); import procs
        for x in procs.processes():
            if str(box).lower() in f'{x.path} {x.command}'.lower(): print('  占用：',x.pid,x.parent,x.path,x.command[:200])
    step('起来的程序版本不对：没装成',code==1 and not v3['ok'],v3); print('   ',v3['message'])
    code,l=run('plugin','list'); row=l['plugins'][0]
    rec=json.loads((root/'install.json').read_text('utf-8'))
    step('页面和程序都退回原来那版，还在跑',row['version']==rec['version']==v['version'] and health(folder)['version']==v['version'],(row,rec['version'],log()))
    code,v4=run('plugin','remove','emulators'); step('移除，默认留数据',code==0 and v4['ok'] and not (root/'EmuWarden.exe').exists() and (data/'config.json').exists() and (root/'paths.json').exists(),(v4,log())); print('   ',v4['message'],v4['next'])
    left=[str(p.relative_to(cdata)) for p in cdata.rglob('*') if p.is_file() and 'kept' in p.parts]; print('    中控台留下的：',left)
    step('中控台没把说明和令牌当用户数据留下',not left,left)
    (local/'EmuWarden/location.json').exists() and step('便条删了',False)
    code,v5=run('plugin','install',str(zip1)); step('再装回来，接着用原来的设置',code==0 and health(folder)['ok'] and json.loads((folder/'plugin.json').read_text('utf-8'))['api']['url'].endswith(str(ports[2])),(v5,log()))
    code,v6=run('plugin','remove','emulators','--remove-data'); step('连数据一起删',code==0 and not root.exists() and not data.exists(),(v6,[str(p) for f in (root,data) if f.exists() for p in f.rglob('*')],log())); print('   ',v6['next'])
finally:
    q=str(box).replace("'","''")
    subprocess.run(['powershell','-NoProfile','-Command',f"Get-Process | Where-Object {{ $_.Path -and $_.Path.StartsWith('{q}','OrdinalIgnoreCase') }} | Stop-Process -Force"],capture_output=True)
    time.sleep(.5); shutil.rmtree(box,ignore_errors=True); print('临时目录',('还在' if box.exists() else '已删'))
