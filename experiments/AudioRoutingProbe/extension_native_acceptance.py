"""Actual companion acceptance using fixed synthetic PCM; no browser capture claim."""
import argparse,base64,json,os,queue,struct,subprocess,threading,time,uuid,wave
from datetime import datetime,timezone
from pathlib import Path
import numpy as np
from transport_diagnostics import SessionTransportDiagnostics
from acceptance_text_gate import check_session_records

parser=argparse.ArgumentParser()
parser.add_argument('--app-dir',type=Path,required=True)
parser.add_argument('--host-fault',action='store_true')
parser.add_argument('--result-file',type=Path)
parser.add_argument('--ui-probe',action='store_true')
parser.add_argument('--expect-overlays',action='store_true')
parser.add_argument('--idle-seconds',type=int,default=0)
parser.add_argument('--check-history',action='store_true')
parser.add_argument('--close-while-paused',action='store_true')
parser.add_argument('--restart',action='store_true')
parser.add_argument('--identity-probe',type=Path,required=True,help='CaptionIdentityProbe.exe for exact PID/creation-time and UIA diagnostics')
parser.add_argument('--observe-cable',action='store_true',help='Observe only the pinned CABLE loopback during this single synthetic session')
parser.add_argument('--pre-audio-delay-ms',type=int,default=0,help='Test-only delay after native started and before first synthetic audio chunk (0..2000 ms)')
parser.add_argument('--render-experiment',choices=('prime-render','delay-only'),help='Pipe-helper render experiment; requires synthetic tracing')
parser.add_argument('--render-delay-ms',type=int,help='Delay-only control at the render-player READY gate (0..2000 ms)')
args=parser.parse_args()
if not 0<=args.idle_seconds<=30:parser.error('idle-seconds must be0..30')
if not 0<=args.pre_audio_delay_ms<=2000:parser.error('pre-audio-delay-ms must be 0..2000')
if args.render_experiment == 'prime-render' and args.render_delay_ms is not None:parser.error('prime-render and render-delay-ms are mutually exclusive')
if args.render_experiment == 'delay-only' and (args.render_delay_ms is None or not 0<=args.render_delay_ms<=2000):parser.error('delay-only requires render-delay-ms in 0..2000')
if args.render_experiment is None and args.render_delay_ms is not None:parser.error('render-delay-ms requires --render-experiment delay-only')
if args.observe_cable and args.restart:parser.error('--observe-cable is a one-session observation and cannot be combined with --restart')
if args.observe_cable and args.pre_audio_delay_ms:parser.error('--observe-cable and --pre-audio-delay-ms are mutually exclusive')
if args.observe_cable and args.render_experiment:parser.error('--observe-cable and --render-experiment are mutually exclusive')
if args.pre_audio_delay_ms and args.render_experiment:parser.error('--pre-audio-delay-ms and --render-experiment are mutually exclusive')
root=Path(__file__).resolve().parents[2];folder=args.app_dir.resolve()
if (folder/'data').exists():raise SystemExit('Fresh app directory required')
if not args.identity_probe.is_file():raise SystemExit('CaptionIdentityProbe.exe is required for exact LiveCaptions diagnostics')
observation_dir=(args.result_file.parent if args.result_file else root/'build/audio-routing')/('caption-observation-'+uuid.uuid4().hex)
trace_dir=observation_dir/'traces';trace_dir.mkdir(parents=True,exist_ok=False)
child_env=os.environ.copy();child_env['STUDYSUB_AUDIO_TRACE']='synthetic';child_env['STUDYSUB_AUDIO_TRACE_DIR']=str(trace_dir)
child_env.pop('STUDYSUB_AUDIO_RENDER_EXPERIMENT',None);child_env.pop('STUDYSUB_AUDIO_RENDER_DELAY_MS',None)
if args.render_experiment:
 child_env['STUDYSUB_AUDIO_RENDER_EXPERIMENT']=args.render_experiment
 if args.render_experiment=='delay-only':child_env['STUDYSUB_AUDIO_RENDER_DELAY_MS']=str(args.render_delay_ms)
program=subprocess.Popen([str(folder/'StudySub.ExtensionHost.exe'),'--stdio-test'],stdin=subprocess.PIPE,stdout=subprocess.PIPE,stderr=subprocess.PIPE,env=child_env)
stderr_tail=bytearray();stderr_lock=threading.Lock();stderr_limit=32768;stderr_done=threading.Event()
def drain_stderr():
 try:
  while True:
   chunk=program.stderr.read1(4096)
   if not chunk:break
   with stderr_lock:
    stderr_tail.extend(chunk)
    if len(stderr_tail)>stderr_limit:del stderr_tail[:-stderr_limit]
 finally:stderr_done.set()
stderr_thread=threading.Thread(target=drain_stderr,daemon=True);stderr_thread.start()
messages=queue.Queue()
def reader():
 try:
  while True:
   header=program.stdout.read(4)
   if not header:break
   if len(header)!=4:raise RuntimeError('short native header')
   size=struct.unpack('<I',header)[0]
   if not 0<size<=1048576:raise RuntimeError('bad native response size')
   data=bytearray()
   while len(data)<size:
    chunk=program.stdout.read(size-len(data))
    if not chunk:raise RuntimeError('short native body')
    data.extend(chunk)
   messages.put(json.loads(data))
 except Exception as error:messages.put({'type':'error','error':str(error)})
 finally:messages.put({'type':'eof'})
threading.Thread(target=reader,daemon=True).start()
def send(value):
 data=json.dumps(value,ensure_ascii=False).encode();program.stdin.write(struct.pack('<I',len(data))+data);program.stdin.flush()
class NativeHostError(RuntimeError):
 def __init__(self,message):
  super().__init__(str(message.get('error') or 'Native Host error'))
  self.host_error=message
def receive(kind,timeout=45):
 deadline=time.monotonic()+timeout
 while time.monotonic()<deadline:
  try:value=messages.get(timeout=max(.1,deadline-time.monotonic()))
  except queue.Empty:break
  if value['type']=='error':raise NativeHostError(value)
  if value['type']=='eof':raise RuntimeError('Native Host closed its stdio pipe before replying.')
  if value['type']==kind:return value
 raise TimeoutError(kind)
result={'browserTabCaptureTested':False,'syntheticPCMOnly':True,'microphoneOpened':False,'pcmPersisted':False,'paidApiCalled':False,
        'traceEnabledForSyntheticTestOnly':True,'traceDirectory':str(trace_dir),
        'transportMetricMeaning':'Submitted means Python Host stdin write+flush returned. ACKed means Host completed named-pipe header/payload/flush and sent ACK; neither proves helper consumption, device rendering, or ASR acceptance.',
        'sessionDiagnostics':[]}
if args.render_experiment:
 result['renderExperiment']={'mode':args.render_experiment,'delayMs':args.render_delay_ms if args.render_experiment=='delay-only' else None,
                             'selectionSource':'explicit synthetic acceptance CLI'}
class FaultDone(Exception):pass
def wait_ui(phase):
 marker=folder.parent/('extension-032-'+phase+'.done')
 if marker.exists():raise RuntimeError('Stale UI marker: '+str(marker))
 print(json.dumps({'uiPhase':phase,'marker':str(marker)}),flush=True)
 deadline=time.monotonic()+180
 while not marker.exists():
  if time.monotonic()>deadline:raise TimeoutError('UI '+phase)
  time.sleep(.2)
def apply_pre_audio_delay():
 if not args.pre_audio_delay_ms:return
 evidence={'requestedMs':args.pre_audio_delay_ms,'startedUtc':datetime.now(timezone.utc).isoformat(),
           'audioNotYetSubmitted':True,'completedUtc':None,'elapsedMs':None}
 result['preAudioDelay']=evidence
 started=time.monotonic()
 try:time.sleep(args.pre_audio_delay_ms/1000)
 finally:
  evidence['completedUtc']=datetime.now(timezone.utc).isoformat()
  evidence['elapsedMs']=round((time.monotonic()-started)*1000,3)
def current_extension_directory():
 candidates=[p.parent for p in (folder/'data/extension').glob('*/ready.json') if (p.parent/'snapshot.json').exists()]
 if not candidates:raise RuntimeError('No active extension directory has ready.json and snapshot.json')
 return max(candidates,key=lambda p:(p/'snapshot.json').stat().st_mtime_ns)
def refresh_browser_tab_source():
 send({'type':'sources','source_kind':'browser-tab'})
 data=receive('sources')['data']
 if data.get('source_protocol')!=1:raise RuntimeError('Native Host returned an unsupported source protocol')
 choices=[item for item in data.get('sources',[]) if item.get('kind')=='browser-tab' and isinstance(item.get('token'),str)]
 if len(choices)!=1:raise RuntimeError('Native Host did not return exactly one browser-tab source token')
 return choices[0]['token']
def start_browser_tab_session(title):
 token=refresh_browser_tab_source()
 send({'type':'start','source_kind':'browser-tab','source_token':token,'sample_rate':48000,'title':title})
 started=receive('started');data=started.get('data') or {}
 if data.get('source_kind')!='browser-tab' or not isinstance(data.get('session_id'),str) or len(data['session_id'])!=32:
  raise RuntimeError('Native Host started response did not identify the browser-tab session')
 return started
def inspect_caption(pid,created,timeout=15):
 completed=subprocess.run([str(args.identity_probe),str(pid),str(created)],capture_output=True,text=True,timeout=timeout)
 if completed.returncode:raise RuntimeError('CaptionIdentityProbe failed: '+completed.stderr[-600:])
 try:return json.loads(completed.stdout.strip().splitlines()[-1])
 except Exception as error:raise RuntimeError('CaptionIdentityProbe returned invalid JSON: '+completed.stdout[-600:]) from error
def startup_process_identities():
 identities={}
 path=trace_dir/'extension-host-startup.jsonl'
 if not path.is_file():return identities
 try:lines=path.read_text(encoding='utf-8').splitlines()
 except OSError:return identities
 for line in lines:
  try:
   event=json.loads(line);details=event.get('details') or {};name=event.get('eventName')
   if name=='host-started':identities['host']={'pid':details.get('hostPid'),'createdFileTimeUtc':details.get('hostCreated')}
   elif name=='desktop-app-created':identities['app']={'pid':details.get('appPid'),'createdFileTimeUtc':details.get('appCreated')}
  except (ValueError,TypeError):continue
 return identities
def owned_process_state(identity,graceful_wait_ms=15000,_kernel=None,_get_last_error=None):
 def state(name,safe=False,graceful=False,forced=False,error=None):
  return {'state':name,'cleanupSafe':safe,'gracefulExit':graceful,'forcedCleanup':forced,'winerror':error}
 if not isinstance(identity,dict) or not isinstance(identity.get('pid'),int) or not isinstance(identity.get('createdFileTimeUtc'),int):return state('unknown')
 if os.name!='nt':return state('unknown')
 import ctypes
 from ctypes import wintypes
 class FILETIME(ctypes.Structure):_fields_=[('low',wintypes.DWORD),('high',wintypes.DWORD)]
 kernel=_kernel or ctypes.WinDLL('kernel32',use_last_error=True)
 get_last_error=_get_last_error or ctypes.get_last_error
 if _kernel is None:
  kernel.OpenProcess.argtypes=[wintypes.DWORD,wintypes.BOOL,wintypes.DWORD];kernel.OpenProcess.restype=wintypes.HANDLE
  kernel.GetProcessTimes.argtypes=[wintypes.HANDLE,ctypes.POINTER(FILETIME),ctypes.POINTER(FILETIME),ctypes.POINTER(FILETIME),ctypes.POINTER(FILETIME)]
  kernel.WaitForSingleObject.argtypes=[wintypes.HANDLE,wintypes.DWORD];kernel.WaitForSingleObject.restype=wintypes.DWORD
  kernel.TerminateProcess.argtypes=[wintypes.HANDLE,wintypes.UINT];kernel.TerminateProcess.restype=wintypes.BOOL
  kernel.CloseHandle.argtypes=[wintypes.HANDLE]
 handle=kernel.OpenProcess(0x00100000|0x00001000|0x0001,False,identity['pid'])
 if not handle:
  error=get_last_error()
  return state('exited-before-inspection',safe=True,graceful=True,error=87) if error==87 else state('unknown-winerror-'+str(error),error=error)
 try:
  created=FILETIME();exited=FILETIME();kernel_time=FILETIME();user_time=FILETIME()
  if not kernel.GetProcessTimes(handle,ctypes.byref(created),ctypes.byref(exited),ctypes.byref(kernel_time),ctypes.byref(user_time)):return state('unknown')
  actual=(created.high<<32)|created.low
  if actual!=identity['createdFileTimeUtc']:return state('identity-mismatch')
  wait_result=kernel.WaitForSingleObject(handle,graceful_wait_ms)
  if wait_result==0:return state('exited-after-graceful-wait',safe=True,graceful=True)
  if wait_result!=258:return state('unknown-wait-result-'+str(wait_result))
  if kernel.TerminateProcess(handle,1) and kernel.WaitForSingleObject(handle,5000)==0:
   return state('forced-termination-after-grace-timeout',safe=True,forced=True)
  return state('alive-after-graceful-timeout')
 finally:kernel.CloseHandle(handle)
def capture_before_stop(label):
 send({'type':'snapshot'});snapshot=receive('snapshot')['data']
 route_path=folder/'data/audio-route/state.json'
 if not route_path.is_file():raise RuntimeError(label+': route state is missing before stop')
 route=json.loads(route_path.read_text(encoding='utf-8-sig'))
 if route.get('state')!='running':raise RuntimeError(label+': controller route state is not running before stop')
 pid=route.get('captionPid');created=route.get('captionCreated');run_id=route.get('runId')
 if not isinstance(pid,int) or not isinstance(created,int) or not isinstance(run_id,str):raise RuntimeError(label+': route state lacks exact LiveCaptions PID/creation time/runId')
 if snapshot.get('routeCaptionPid')!=pid or snapshot.get('routeCaptionCreated')!=created:
  raise RuntimeError(label+': WPF route identity differs from controller PID+creation time')
 if snapshot.get('bridgeBoundPid')!=pid or snapshot.get('bridgeBoundCreated')!=created:
  raise RuntimeError(label+': bridge did not bind the exact controller-owned LiveCaptions instance')
 external=inspect_caption(pid,created)
 if external.get('identityMatches') is not True:raise RuntimeError(label+': exact controller-owned LiveCaptions process is not alive before stop: '+str(external.get('error')))
 session_dir=current_extension_directory()
 record={'label':label,'capturedBeforeStop':True,'runId':run_id,'extensionSessionDirectory':str(session_dir),
         'snapshot':snapshot,'routeState':route,'externalExactCaptionProbe':external,
         'traceFiles':sorted(str(p) for p in trace_dir.glob(run_id+'-*.jsonl'))}
 evidence=observation_dir/(label+'-before-stop.json');evidence.write_text(json.dumps(record,ensure_ascii=False,indent=2),encoding='utf-8')
 record['evidenceFile']=str(evidence);result['sessionDiagnostics'].append(record)
 return {'pid':pid,'created':created,'runId':run_id}
def capture_after_stop(label,identity):
 route_path=folder/'data/audio-route/state.json'
 route=json.loads(route_path.read_text(encoding='utf-8-sig')) if route_path.is_file() else None
 external=inspect_caption(identity['pid'],identity['created'])
 if external.get('identityMatches') is True:raise RuntimeError(label+': exact LiveCaptions instance is still alive after stop')
 if route is None or route.get('runId')!=identity['runId'] or route.get('captionExitConfirmed') is not True:
  raise RuntimeError(label+': controller did not persist exact-instance exit confirmation after stop')
 record={'label':label,'capturedAfterStop':True,'runId':identity['runId'],'routeState':route,
         'externalExactCaptionProbe':external,'exactOwnedCaptionExited':True,
         'traceFiles':sorted(str(p) for p in trace_dir.glob(identity['runId']+'-*.jsonl'))}
 evidence=observation_dir/(label+'-after-stop.json');evidence.write_text(json.dumps(record,ensure_ascii=False,indent=2),encoding='utf-8')
 result['sessionDiagnostics'][-1]['afterStopEvidenceFile']=str(evidence)
 result['sessionDiagnostics'][-1]['afterStopExternalExactCaptionProbe']=external
 return record
def capture_failure_state_before_host_close():
 """Best-effort read-only evidence capture; never sends another Host request."""
 deadline=time.monotonic()+5
 record={'capturedBeforeHostClose':True,'budgetSeconds':5,'routeState':'unknown','snapshot':'unknown','exactCaptionProbe':'unknown'}
 route_path=folder/'data/audio-route/state.json'
 try:
  if route_path.is_file():
   route=json.loads(route_path.read_text(encoding='utf-8-sig'));record['routeState']=route;record['routeStateFile']=str(route_path)
  else:route=None;record['routeStateReason']='route state file is missing'
 except Exception as error:
  route=None;record['routeStateReason']=type(error).__name__
 try:
  candidates=[p.parent for p in (folder/'data/extension').glob('*/snapshot.json')]
  if candidates:
   snap_path=max(candidates,key=lambda p:(p/'snapshot.json').stat().st_mtime_ns)/'snapshot.json'
   record['snapshot']=json.loads(snap_path.read_text(encoding='utf-8-sig'));record['snapshotFile']=str(snap_path)
  else:record['snapshotReason']='no existing extension snapshot file'
 except Exception as error:
  record['snapshot']='unknown';record['snapshotReason']=type(error).__name__
 if isinstance(route,dict) and isinstance(route.get('captionPid'),int) and isinstance(route.get('captionCreated'),int):
  remaining=deadline-time.monotonic()
  if remaining>0:
   try:record['exactCaptionProbe']=inspect_caption(route['captionPid'],route['captionCreated'],timeout=min(2.5,remaining))
   except subprocess.TimeoutExpired:
    record['exactCaptionProbe']='unknown';record['exactCaptionProbeReason']='identity probe exceeded remaining 5-second capture budget'
   except Exception as error:
    record['exactCaptionProbe']='unknown';record['exactCaptionProbeReason']=type(error).__name__
  else:record['exactCaptionProbeReason']='5-second capture budget exhausted before identity probe'
 else:record['exactCaptionProbeReason']='route state has no exact caption PID and creation time'
 record['traceFiles']=sorted(str(p) for p in trace_dir.glob('*-controller.jsonl'))+sorted(str(p) for p in trace_dir.glob('*-audio-helper.jsonl'))
 evidence=observation_dir/'failure-state-before-host-close.json'
 try:
  evidence.write_text(json.dumps(record,ensure_ascii=False,indent=2),encoding='utf-8');result['failureStateEvidenceFile']=str(evidence)
 except Exception as error:
  result['failureStateEvidenceFile']='unknown';result['failureStateEvidenceWriteError']=type(error).__name__
 result['failureRouteStateCaptured']=isinstance(record.get('routeState'),dict)
 result['failureSnapshotCaptured']=isinstance(record.get('snapshot'),dict)
 result['failureExactCaptionProbeState']='read' if isinstance(record.get('exactCaptionProbe'),dict) else 'unknown'
observer_process=None
def start_cable_observer():
 global observer_process
 from cable_observer_supervisor import CableObserverProcess
 observer_process=CableObserverProcess(root,observation_dir,max_seconds=10)
 pid=observer_process.start()
 result['cableLoopbackObservation']={'state':'waiting-for-exact-recorder-ready','observerPid':pid,
     'endpointId':'{0.0.0.00000000}.{acd9046a-bc85-4833-aa2b-e7792d91400c}',
     'observerStartedUtc':datetime.now(timezone.utc).isoformat(),
     'readyDeadlineSeconds':8,'processDeadlineSeconds':20,'captureMaxSeconds':10}
 try:
  ready=observer_process.wait_ready(timeout_seconds=8)
  result['cableLoopbackObservation'].update(state='recorder-entered-before-first-audio',ready=ready,
      recorderReadyObservedUtc=datetime.now(timezone.utc).isoformat())
 except Exception as error:
  result['cableLoopbackObservation'].update(state='not-ready',errorType=type(error).__name__,error=str(error)[-1000:])
  observer_process.close()
  raise
def finish_cable_observer():
 if observer_process is None:return None
 try:
  report=observer_process.finish()
  result['cableLoopbackObservation'].update(state='scalar-report-received',statistics=report,
      observerFinishedUtc=datetime.now(timezone.utc).isoformat())
  return report
 except Exception as error:
  observation=result.setdefault('cableLoopbackObservation',{})
  observation.update(state='unknown',errorType=type(error).__name__,error=str(error)[-1000:])
  raise
try:
 send({'type':'hello'})
 hello=receive('hello')
 if hello.get('protocol')!=2 or hello.get('source_protocol')!=1 or hello.get('version')!='0.3.9':
  raise RuntimeError('Native Host hello did not match protocol 2/source protocol 1/version 0.3.9')
 result['nativeHelloValidated']={'protocol':hello['protocol'],'sourceProtocol':hello['source_protocol'],'version':hello['version']}
 if args.ui_probe:
  send({'type':'settings'});assert receive('settings')['data']['ok'],'Native Host did not open settings';wait_ui('settings-closed');result['settingsBeforeCapture']=True
 start_browser_tab_session('固定合成音频扩展通道验收');result['nativeStarted']=True
 apply_pre_audio_delay()
 if args.observe_cable:start_cable_observer()
 if args.restart:
  send({'type':'reset'});rejected=messages.get(timeout=5)
  assert rejected['type']=='error' and '先停止' in rejected['error'],'Active-session reset should be rejected with a stop-first message';result['activeResetRejected']=True
 if args.idle_seconds:
  time.sleep(args.idle_seconds);send({'type':'snapshot'});assert receive('snapshot')['data']['running'],'Extension session stopped during pre-audio idle period';result['idleBeforeAudioStillRunning']=True
 if args.ui_probe:
  send({'type':'show'});assert receive('show')['data']['ok'],'Native Host could not show the main panel';wait_ui('main-closed')
  send({'type':'pause'});assert receive('pause')['data']['paused'],'Pause command failed after main window close';send({'type':'pause'});assert not receive('pause')['data']['paused'],'Resume command failed after main window close';result['commandsAfterMainWindowClose']=True
 if args.host_fault:
  program.terminate();program.wait(timeout=5);result['nativeHostTerminationTested']=True;raise FaultDone()
 with wave.open(str(root/'build/audio-routing/fixtures/target.wav'),'rb') as w:
  rate=w.getframerate();channels=w.getnchannels();assert w.getsampwidth()==2,'Synthetic fixture must be signed 16-bit PCM'
  original=np.frombuffer(w.readframes(w.getnframes()),dtype='<i2').reshape(-1,channels).mean(axis=1)
  samples=np.interp(np.arange(round(len(original)*48000/rate))*rate/48000,np.arange(len(original)),original).astype('<i2')
 def send_synthetic_audio(result_key):
  diagnostics=SessionTransportDiagnostics();metrics=diagnostics.data;result[result_key]=metrics
  start=time.monotonic()
  if args.observe_cable:result['cableLoopbackObservation']['syntheticTransmissionStartedUtc']=datetime.now(timezone.utc).isoformat()
  phase='prepare-frame'
  try:
   for index,offset in enumerate(range(0,len(samples),4800)):
    pcm=samples[offset:offset+4800].tobytes();frame=diagnostics.prepare(index,len(pcm));diagnostics.submission_started(frame)
    phase='host-stdio-write';send({'type':'audio','request_id':index,'pcm16_base64':base64.b64encode(pcm).decode()});diagnostics.submitted(frame)
    phase='await-host-ack';diagnostics.acknowledgement_wait_started(frame);ack=receive('ack',8);diagnostics.acknowledgement_received(frame)
    if ack['request_id']!=index:raise RuntimeError(f'Host audio ACK request ID mismatch: expected {index}, received {ack.get("request_id")}')
    diagnostics.acknowledged(frame);phase='pace-frame'
    time.sleep(max(0,start+(offset+4800)/48000-time.monotonic()))
   diagnostics.complete()
   if args.observe_cable:result['cableLoopbackObservation']['syntheticTransmissionFinishedUtc']=datetime.now(timezone.utc).isoformat()
   return metrics
  except Exception as error:
   diagnostics.fail(phase,error);raise
 first_transport=send_synthetic_audio('firstSessionTransport')
 if args.observe_cable:finish_cable_observer()
 time.sleep(max(5,args.idle_seconds));send({'type':'snapshot'});snapshot=receive('snapshot')['data'];result['previewObserved']=bool(snapshot['chinese']);
 if args.idle_seconds:assert snapshot['running'],'Extension session stopped during post-audio idle period';result['idleAfterAudioStillRunning']=True
 for key in ('systemCaptionsBackground','waitingForCaptionText','trayAvailable','dualOverlaysVisible'):
  if key in snapshot:result[key]=snapshot[key]
 if args.expect_overlays:assert snapshot.get('dualOverlaysVisible') is True,'Both overlays must be visible with the extension engine hidden'
 send({'type':'pause'});assert receive('pause')['data']['paused'],'Pause command failed after synthetic audio submission'
 first_identity=capture_before_stop('session-1')
 if args.close_while_paused:
  import ctypes
  ready=list((folder/'data/extension').glob('*/ready.json'));assert len(ready)==1,'Expected exactly one ready extension session before paused disconnect'
  app_pid=json.loads(ready[0].read_text())['appPid']
  kernel=ctypes.WinDLL('kernel32',use_last_error=True)
  kernel.OpenProcess.argtypes=[ctypes.c_ulong,ctypes.c_int,ctypes.c_ulong];kernel.OpenProcess.restype=ctypes.c_void_p
  kernel.WaitForSingleObject.argtypes=[ctypes.c_void_p,ctypes.c_ulong];kernel.CloseHandle.argtypes=[ctypes.c_void_p]
  handle=kernel.OpenProcess(0x100000,False,app_pid);assert handle,'Could not open exact WPF session process for paused-disconnect wait'
  try:
   program.stdin.close();program.wait(timeout=10)
   assert kernel.WaitForSingleObject(handle,30000)==0,'Owned caption process did not exit after paused disconnect'
  finally:kernel.CloseHandle(handle)
  capture_after_stop('session-1',first_identity)
  files=list((folder/'data').glob('*.session.json'));assert len(files)==1,'Paused disconnect should save one session file'
  saved=json.loads(files[0].read_text(encoding='utf-8-sig'));assert saved['EndedAt'] and len(saved['Records'])>=3,'Paused disconnect should persist at least three records and an end time'
  result.update(pausedDisconnectSaved=True,ownedCaptionProcessExited=True,records=len(saved['Records']))
  raise FaultDone()
 send({'type':'pause'});assert not receive('pause')['data']['paused'],'Resume command failed before normal stop';result['pauseResume']=True
 send({'type':'stop'});stopped=receive('stop')['data'];assert stopped['ok'],'First session stop failed: '+str(stopped);result['stopSaved']=True
 capture_after_stop('session-1',first_identity)
 if args.check_history:
  assert stopped['snapshot']['running'] is False and stopped['snapshot']['total']>=3 and len(stopped['snapshot']['records'])>=3,'Stopped snapshot should contain at least three finalized records'
  result['finalSnapshotReceived']=True
  send({'type':'show'});assert receive('show')['data']['historyVisible'],'History panel did not open after stopping';result['historyPanelOpened']=True
 for extension in ['md','txt','csv','json','docx']:
  send({'type':'export','format':extension});value=receive('export')['data'];assert value['ok'],'Export failed for '+extension+': '+str(value);data=base64.b64decode(value['content']);assert len(data)>20,'Export was unexpectedly empty for '+extension
  if extension=='json':
   session=json.loads(data.decode('utf-8-sig'));rows=session['Records'];first_gate=check_session_records(rows)
   result['firstSessionTextGate']=first_gate
   result['firstSentenceComplete']=bool(first_gate['sentenceComplete'][0])
   result['firstSessionSourceComplete']=bool(first_gate['sourceComplete'])
   result['firstSessionAllTranslated']=bool(first_gate['allTranslated'])
   assert first_gate['sourceComplete'], 'First saved session must contain all three complete synthetic source sentences: '+str(first_gate)
   assert first_gate['allTranslated'], 'Every first-session source row must have a Chinese translation: '+str(first_gate)
   result.update(records=len(rows),targetComplete=True,allRowsTranslated=True)
 result['fiveExports']=True
 if args.restart:
  ready=list((folder/'data/extension').glob('*/ready.json'));assert len(ready)==1,'Expected one session marker before second-session reset'
  first_pid=json.loads(ready[0].read_text())['appPid']
  send({'type':'reset'});assert receive('reset')['data']['ok'],'Host reset failed after the first session';result['oldSessionReset']=True
  start_browser_tab_session('第二次独立合成翻译')
  second_transport=send_synthetic_audio('secondSessionTransport')
  time.sleep(5);second_identity=capture_before_stop('session-2')
  if (first_identity['pid'],first_identity['created'])==(second_identity['pid'],second_identity['created']):
   raise RuntimeError('Second start reused the same LiveCaptions process identity; expected a distinct instance')
  send({'type':'stop'});second_stopped=receive('stop')['data'];assert second_stopped['ok'],'Second session stop failed: '+str(second_stopped)
  capture_after_stop('session-2',second_identity)
  saved=[json.loads(p.read_text(encoding='utf-8-sig')) for p in (folder/'data').glob('*.session.json')]
  saved.sort(key=lambda session: str(session.get('EndedAt') or ''))
  assert len(saved)==2 and len({s['Id'] for s in saved})==2 and all(s['EndedAt'] and len(s['Records'])>=3 for s in saved),'Expected two distinct saved sessions with at least three records each'
  second_gate=check_session_records(saved[1]['Records'])
  result['secondSessionTextGate']=second_gate
  result['secondSessionSourceComplete']=bool(second_gate['sourceComplete'])
  result['secondSessionAllTranslated']=bool(second_gate['allTranslated'])
  result['eachSessionAllTranslated']=bool(result.get('firstSessionAllTranslated') and second_gate['allTranslated'])
  assert second_gate['sourceComplete'], 'Second saved session must contain all three complete synthetic source sentences: '+str(second_gate)
  assert second_gate['allTranslated'], 'Every second-session source row must have a Chinese translation: '+str(second_gate)
  assert result['eachSessionAllTranslated'], 'Both saved sessions must have Chinese translations for every source row'
  ready=list((folder/'data/extension').glob('*/ready.json'));pids=[json.loads(p.read_text())['appPid'] for p in ready]
  assert len(pids)==2 and len(set(pids))==2 and first_pid in pids,'Expected two independently launched WPF session processes'
  result.update(secondSessionStartedAndSaved=True,twoIndependentSessions=True,sameNativeHostReused=True)
except FaultDone:pass
except Exception as error:result['error']=str(error)
finally:
 if observer_process is not None:
  if result.get('cableLoopbackObservation',{}).get('state') not in ('scalar-report-received','unknown','not-ready'):
   try:finish_cable_observer()
   except Exception:pass
  observer_cleanup=observer_process.close()
  result.setdefault('cableLoopbackObservation',{})['cleanup']=observer_cleanup
  if observer_cleanup.get('state')=='cleanup-incomplete':result['observerCleanupIncomplete']=True
 if 'error' in result:
  try:capture_failure_state_before_host_close()
  except Exception as error:
   result['failureStateEvidenceFile']='unknown';result['failureStateCaptureError']=type(error).__name__
 if not program.stdin.closed:program.stdin.close()
 try:program.wait(timeout=10)
 except subprocess.TimeoutExpired:
  program.terminate()
  try:program.wait(timeout=5)
  except subprocess.TimeoutExpired:result['hostProcessCleanup']='alive-after-terminate-timeout'
 deadline=time.monotonic()+25
 while time.monotonic()<deadline and (folder/'data/audio-route/pending.json').exists():time.sleep(.2)
 result['routeRestored']=not(folder/'data/audio-route/pending.json').exists();result['hostExited']=program.poll() is not None
 result['ownedProcessIdentities']=startup_process_identities()
 app_cleanup=owned_process_state(result['ownedProcessIdentities'].get('app'),graceful_wait_ms=15000)
 result['ownedAppExitState']=app_cleanup['state'];result['ownedAppCleanupSafe']=app_cleanup['cleanupSafe']
 result['ownedAppGracefulExit']=app_cleanup['gracefulExit'];result['forcedCleanup']=app_cleanup['forcedCleanup']
 result['ownedAppExitWinerror']=app_cleanup['winerror']
 result['ownedHostExitState']='exited' if program.poll() is not None else 'alive-or-unknown'
 stderr_thread.join(timeout=2);result['stderrDrainComplete']=stderr_done.is_set()
 with stderr_lock:result['stderr']=bytes(stderr_tail).decode(errors='replace')
 result['cleanupSafetyPassed']=result['hostExited'] and result['ownedAppCleanupSafe'] and result['routeRestored'] and result['stderrDrainComplete']
 result['cleanupIncomplete']=not result['hostExited'] or not result['ownedAppCleanupSafe'] or not result['routeRestored'] or not result['stderrDrainComplete']
 result['gracefulLifecyclePassed']=result['cleanupSafetyPassed'] and result['ownedAppGracefulExit'] and not result['forcedCleanup']
 output=args.result_file or root/('build/audio-routing/extension-native-fault.json' if args.host_fault else 'build/audio-routing/extension-native-acceptance.json')
 output.write_text(json.dumps(result,ensure_ascii=False,indent=2),encoding='utf-8')
 print(json.dumps(result,ensure_ascii=True),flush=True)
raise SystemExit(1 if 'error'in result or result.get('cleanupIncomplete') or not result.get('gracefulLifecyclePassed') else 0)
