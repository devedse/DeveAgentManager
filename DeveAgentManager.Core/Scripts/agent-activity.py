# Read-only lifecycle evidence for the exact Codex process/session in a pane. The full conversation
# and process environment never leave the Runner. Bounded reads keep polling large sessions cheap.
def codex_tail(path, session_id):
    with path.open('rb') as stream:
        header=json.loads(stream.readline(65536))
        if header.get('type')!='session_meta' or header.get('payload',{}).get('id')!=session_id: return []
        stream.seek(0,2)
        offset=max(0,stream.tell()-262144)
        stream.seek(offset)
        tail=stream.read(262144)
    # A writer may still be appending its final line.
    lines=tail.split(b'\n')[:-1]
    if offset: lines=lines[1:] # Discard the first partial record, within the same read budget.
    return lines

def read_codex_turn(path, session_id, lines=None):
    for raw in reversed(codex_tail(path,session_id) if lines is None else lines):
        try:
            line=json.loads(raw)
            payload=line.get('payload',{})
            if line.get('type')!='event_msg' or not isinstance(payload,dict): continue
            state={'task_started':'Started','task_complete':'Completed','turn_aborted':'Aborted'}.get(payload.get('type'))
            if state is None: continue
            turn=payload.get('turn_id')
            if not isinstance(turn,str) or not turn or len(turn)>128: return None
            at=datetime.datetime.fromisoformat(line['timestamp'].replace('Z','+00:00'))
            if at.tzinfo is None or at>datetime.datetime.now(datetime.timezone.utc)+datetime.timedelta(seconds=5): return None
            return dict(SessionId=session_id,TurnId=turn,State=state,At=at.astimezone(datetime.timezone.utc).isoformat().replace('+00:00','Z'))
        except (ValueError,KeyError,TypeError): continue
    return None

def codex_session(config, identity):
    """The lines, home folder and start time of the Codex process that runs this exact session in the pane."""
    session_id=config.get('SessionId','')
    if not isinstance(session_id,str) or not re.fullmatch(r'[0-9a-fA-F-]{36}',session_id): return None
    pid=identity.split('|')[1]
    if (pathlib.Path('/proc')/pid/'stat').read_text().rsplit(')',1)[1].split()[19]!=identity.split('|')[2]: return None
    pending=[pid]
    visited=set()
    while pending and len(visited)<32:
        current=pending.pop()
        if current in visited: continue
        visited.add(current)
        process=pathlib.Path('/proc')/current
        try:
            args=[x.decode() for x in process.joinpath('cmdline').read_bytes().split(b'\0') if x]
            if 'resume' in args and session_id in args and any(pathlib.Path(x).name in ('codex','codex.exe','codex.js') for x in args):
                env=dict(x.split(b'=',1) for x in process.joinpath('environ').read_bytes().split(b'\0') if b'=' in x)
                home=pathlib.Path(env.get(b'CODEX_HOME',env.get(b'HOME',b'')+b'/.codex').decode())
                candidates=list(home.glob('sessions/*/*/*/rollout-*-'+session_id+'.jsonl'))
                if len(candidates)!=1: return None
                ticks=int(process.joinpath('stat').read_text().rsplit(')',1)[1].split()[19])
                uptime=float(pathlib.Path('/proc/uptime').read_text().split()[0])
                started=datetime.datetime.now(datetime.timezone.utc)-datetime.timedelta(seconds=uptime-ticks/os.sysconf('SC_CLK_TCK'))
                return dict(Path=candidates[0],Lines=codex_tail(candidates[0],session_id),Home=home,Started=started)
            pending.extend(process.joinpath('task',current,'children').read_text().split())
        except (OSError,ValueError,UnicodeError,IndexError): continue
    return None

def native_activity(config, identity, session=None):
    if not config or config.get('Harness')!='codex': return None
    session=session or codex_session(config,identity)
    if not session: return None
    turn=read_codex_turn(session['Path'],config['SessionId'],session['Lines'])
    # Resume can leave an unfinished start from a previous CLI process in the file.
    # Only starts belonging to this process can establish current work.
    if turn and turn['State']=='Started' and datetime.datetime.fromisoformat(turn['At'].replace('Z','+00:00'))<session['Started']-datetime.timedelta(seconds=1): return None
    return turn

# How much of the harness's subscription is used (docs/login-usage.md): numbers and the login's id, nothing else.
def usage_window(minutes, used, resets):
    """Only numbers the Manager can read: one odd value must not cost the whole agent check."""
    window=dict(Minutes=int(minutes),Used=float(used),ResetsAt=int(resets) if resets else None)
    if not (0<window['Minutes']<=60000 and 0<=window['Used']<=1000 and 0<(window['ResetsAt'] or 1)<100000000000): raise ValueError('impossible usage')
    return window

def codex_usage(session):
    auth=session['Home']/'auth.json'
    # accounts/<login>/codex/auth.json
    account=pathlib.Path(os.readlink(auth)).parent.parent.name if auth.is_symlink() else None
    if not account: return None
    for raw in reversed(session['Lines']):
        if b'"rate_limits"' not in raw: continue
        try:
            line=json.loads(raw)
            limits=line['payload'].get('rate_limits')
            if line['payload'].get('type')!='token_count' or not limits or limits.get('limit_id') not in (None,'codex'): continue
            at=datetime.datetime.fromisoformat(line['timestamp'].replace('Z','+00:00'))
            # Before this process started, another login may have been in use.
            if at<session['Started']: return None
            windows=[usage_window(w['window_minutes'],w['used_percent'],w.get('resets_at'))
                for w in (limits.get('primary'),limits.get('secondary')) if w and w.get('window_minutes')]
            return dict(Account=account,Stamp=line['timestamp'],AgeSeconds=(datetime.datetime.now(datetime.timezone.utc)-at).total_seconds(),Windows=windows)
        except (ValueError,KeyError,TypeError,AttributeError): continue
    return None

def claude_usage(identity):
    pid=identity.split('|')[1]
    env=dict(x.split(b'=',1) for x in (pathlib.Path('/proc')/pid/'environ').read_bytes().split(b'\0') if b'=' in x)
    file=env.get(b'DAM_USAGE_FILE')
    if not file: return None
    with open(file.decode(),'rb') as stream: usage=json.loads(stream.read(4096))
    if usage.get('Account')!=env.get(b'DAM_USAGE_ACCOUNT',b'').decode(): return None
    age=datetime.datetime.now(datetime.timezone.utc).timestamp()-float(usage['At'])
    if not abs(age)<100000000000: raise ValueError('impossible time')
    return dict(Account=usage['Account'],Stamp=str(usage['At']),AgeSeconds=age,Windows=[usage_window(w['Minutes'],w['Used'],w['ResetsAt']) for w in usage['Windows'][:4]])

def observe(config, identity):
    """The state's NativeTurn and Usage; either is left out when it can't be read."""
    result=dict(NativeTurn=None,Usage=None)
    if not config or config.get('Harness') not in ('codex','claude'): return result
    failures=(OSError,ValueError,KeyError,TypeError,AttributeError,IndexError,OverflowError)
    session=None
    if config['Harness']=='codex':
        try: session=codex_session(config,identity)
        except failures: return result
        if not session: return result
        try: result['NativeTurn']=native_activity(config,identity,session)
        except failures: pass
    try: result['Usage']=codex_usage(session) if session else claude_usage(identity)
    except failures: pass
    return result
