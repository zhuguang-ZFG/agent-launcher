namespace AgentLauncher.Core;

// Linux-side ownership protocol. Popen returns only after exec has installed the attempt environment;
// the same file lock serializes that boundary with a durable stop tombstone. No local IO lives here.
public static class RemoteTaskStop
{
    public const string Marker="agent-launcher-stop-v1";
    public static string Gone(Guid id)=>Marker+":GONE:"+id.ToString("N");
    public static string Drained(Guid id)=>"agent-launcher-completion-v1:DRAINED:"+id.ToString("N");
    private static string Prelude(Guid id)=>$$"""
import os,sys,time,fcntl,signal,subprocess,select,json,ctypes,glob
if not hasattr(os,'pidfd_open') or not hasattr(signal,'pidfd_send_signal'):
    raise RuntimeError('Safe task stop requires Linux Python 3 with pidfd support; update Python/kernel before launching')
probe=os.pidfd_open(os.getpid()); os.close(probe)
base=os.path.join(os.path.expanduser('~'),'.local','state','agent-launcher','attempts','{{id:N}}')
os.makedirs(base,mode=0o700,exist_ok=True)
lock=open(os.path.join(base,'lock'),'a+')
fcntl.flock(lock,fcntl.LOCK_EX)
token=b'{{RemoteReattach.AttemptToken(id)}}'
def identity(pid):
    fields=open('/proc/'+str(pid)+'/stat').read().rsplit(') ',1)[1].split()
    return (int(fields[1]),fields[19])
boot=open('/proc/sys/kernel/random/boot_id').read().strip()
def publish(name,value):
    path=os.path.join(base,name); temporary=path+'.tmp-'+str(os.getpid())
    with open(temporary,'w') as target:
        json.dump(value,target); target.flush(); os.fsync(target.fileno())
    os.replace(temporary,path)
    directory=os.open(base,os.O_RDONLY); os.fsync(directory); os.close(directory)
""";

    public static string WrapLaunch(Guid id,string shell,Guid? attachmentId=null)
    {
        var role=attachmentId?.ToString("N")??"primary";
        var script=Prelude(id)+"\n"+$$"""
if os.path.exists(os.path.join(base,'stop')): sys.exit(125)
role='{{role}}'
if os.path.exists(os.path.join(base,role+'.owner.json')): sys.exit(125)
if role!='primary':
    with open(os.path.join(base,'primary.owner.json')) as record: primary=json.load(record)
    if primary.get('attempt')!='{{id:N}}' or primary.get('boot')!=boot:
        raise RuntimeError('Original remote supervisor identity is unavailable')
    fd=os.pidfd_open(primary['pid'])
    try:
        if os.path.exists(os.path.join(base,'primary.drained.json')) or select.select([fd],[],[],0)[0] or identity(primary['pid'])[1]!=primary['birth']:
            raise RuntimeError('Original remote task has ended; attachment refused')
    finally: os.close(fd)
# A subreaper adopts orphaned descendants, including daemonized or clean-environment tools.
# ECHILD from this supervisor is the drain proof; environment scanning alone is insufficient.
if ctypes.CDLL(None,use_errno=True).prctl(36,1,0,0,0)!=0:
    raise RuntimeError('Safe task stop requires Linux child subreaper support')
stopping=False
def request_stop(signum,frame):
    global stopping
    stopping=True
signal.signal(signal.SIGUSR1,request_stop)
signal.signal(signal.SIGHUP,signal.SIG_IGN)
# Keep supervision through an interactive Ctrl+C; exec resets caught handlers in the Agent child.
signal.signal(signal.SIGINT,lambda signum,frame: None)
signal.signal(signal.SIGQUIT,lambda signum,frame: None)
owner={'attempt':'{{id:N}}','pid':os.getpid(),'birth':identity(os.getpid())[1],'boot':boot}
publish(role+'.owner.json',owner)
env=os.environ.copy()
key,value=token.decode().split('=',1)
if role=='primary': env[key]=value
else: env.pop(key,None) # AttachShell must not match its own newly created environment.
try: child=subprocess.Popen(['sh','-c',sys.argv[1]],env=env)
except Exception:
    publish(role+'.drained.json',owner)
    raise
fcntl.flock(lock,fcntl.LOCK_UN); lock.close()
def terminate_descendants():
    snapshot={}
    for name in os.listdir('/proc'):
        if not name.isdigit(): continue
        try: snapshot[int(name)]=identity(int(name))
        except (FileNotFoundError,ProcessLookupError): pass
    owned={os.getpid()}
    while True:
        added={pid for pid,(parent,birth) in snapshot.items() if parent in owned}-owned
        if not added: break
        owned.update(added)
    for pid in owned-{os.getpid()}:
        try:
            fd=os.pidfd_open(pid)
            try:
                if not select.select([fd],[],[],0)[0] and identity(pid)[1]==snapshot[pid][1]:
                    signal.pidfd_send_signal(fd,signal.SIGKILL)
            finally: os.close(fd)
        except (FileNotFoundError,ProcessLookupError): pass
code=0
while True:
    if stopping: terminate_descendants()
    try:
        while True:
            pid,status=os.waitpid(-1,os.WNOHANG)
            if pid==0: break
            if pid==child.pid: code=os.waitstatus_to_exitcode(status)
    except ChildProcessError:
        publish(role+'.drained.json',owner)
        sys.exit(128-code if code<0 else code)
    time.sleep(0.05)
""";
        return "python3 -c "+RemoteWorkspaceMappingHelper.QuoteShellArgument(script)+" "+RemoteWorkspaceMappingHelper.QuoteShellArgument(shell);
    }

    public static string StopShell(Guid id)
    {
        var script=Prelude(id)+"\n"+$$"""
publish('stop',{'attempt':'{{id:N}}'})
owners=[]
for path in glob.glob(os.path.join(base,'*.owner.json')):
    with open(path) as record: owner=json.load(record)
    if owner.get('attempt')!='{{id:N}}': raise RuntimeError('Remote supervisor identity mismatch')
    if owner.get('boot')!=boot: raise RuntimeError('Remote host boot identity changed; refusing to signal a possibly reused PID')
    drained=path[:-len('.owner.json')]+'.drained.json'
    owners.append((owner,drained))
    if os.path.exists(drained):
        with open(drained) as record:
            if json.load(record)==owner: continue
        raise RuntimeError('Remote drain evidence identity mismatch')
    try:
        fd=os.pidfd_open(owner['pid'])
        try:
            if select.select([fd],[],[],0)[0] or identity(owner['pid'])[1]!=owner['birth']:
                raise RuntimeError('Remote supervisor is gone without drain evidence; descendants remain unknown')
            signal.pidfd_send_signal(fd,signal.SIGUSR1)
        finally: os.close(fd)
    except (FileNotFoundError,ProcessLookupError):
        # It may have published evidence immediately before exiting; the loop below will verify it.
        pass
deadline=time.monotonic()+8
while time.monotonic()<deadline:
    complete=True
    for owner,drained in owners:
        if not os.path.exists(drained): complete=False; continue
        with open(drained) as record:
            if json.load(record)!=owner: raise RuntimeError('Remote drain evidence identity mismatch')
    if complete:
        print('{{Gone(id)}}',flush=True); sys.exit(0)
    time.sleep(0.1)
raise RuntimeError('Remote supervisor has not proved all descendants drained; stop remains pending')
""";
        return "python3 -c "+RemoteWorkspaceMappingHelper.QuoteShellArgument(script);
    }

    public static bool ConfirmsGone(Guid id,int exitCode,bool timedOut,string output)
        =>!timedOut&&exitCode==0&&output.Split('\n').Count(line=>line.Trim()==Gone(id))==1;

    public static string CompletionShell(Guid id)
    {
        var script=Prelude(id)+"\n"+$$"""
paths=glob.glob(os.path.join(base,'*.owner.json'))
if os.path.join(base,'primary.owner.json') not in paths:
    raise RuntimeError('Original remote supervisor evidence is missing')
for path in paths:
    with open(path) as record: owner=json.load(record)
    if owner.get('attempt')!='{{id:N}}' or owner.get('boot')!=boot:
        raise RuntimeError('Remote completion identity mismatch')
    with open(path[:-len('.owner.json')]+'.drained.json') as record: drained=json.load(record)
    if drained!=owner: raise RuntimeError('Remote descendants have no exact drain evidence')
print('{{Drained(id)}}',flush=True)
""";
        return "python3 -c "+RemoteWorkspaceMappingHelper.QuoteShellArgument(script);
    }
    public static bool ConfirmsCompletion(Guid id,int exitCode,bool timedOut,string output)
        =>!timedOut&&exitCode==0&&output.Split('\n').Count(line=>line.Trim()==Drained(id))==1;
}
