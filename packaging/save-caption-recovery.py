"""Save a verified source recovery archive, excluding user data and signing keys."""
from __future__ import annotations
import hashlib,json,subprocess,zipfile
from datetime import datetime,timezone,timedelta
from pathlib import Path
ROOT=Path(__file__).resolve().parents[1]
EXT={'.py','.cs','.csproj','.xaml','.xml','.manifest','.ps1','.cmd','.iss','.url','.md','.toml','.json','.txt','.svg','.ico','.js','.html','.css','.ts','.yml','.yaml','.ini','.cfg'}
SKIP={'bin','obj','data','__pycache__','.pytest_cache','node_modules','signing'}
def main():
    paths=[]
    for directory in ['src','tests','desktop','experiments','packaging','docs','extension','extension-captions']:
        for p in (ROOT/directory).rglob('*'):
            if p.is_file() and not p.is_symlink() and p.suffix.lower() in EXT and not SKIP.intersection(p.relative_to(ROOT).parts): paths.append(p)
    paths += [ROOT/n for n in ['AGENTS.md','PROJECT_STATUS.md','ROADMAP.md','README.md','pyproject.toml','.gitignore'] if (ROOT/n).is_file()]
    for folder in ['build/speech-api-probe','build/audio-routing']:
        for p in (ROOT/folder).glob('*'):
            if p == ROOT/'build/audio-routing/probe-build-serial.log':
                continue  # Preserve the original locally; include only its verified compressed evidence below.
            if p.is_file() and p.suffix.lower() in {'.json','.log'}:
                paths.append(p)
    serial_log_zip=ROOT/'build/audio-routing/diagnostic-evidence/probe-build-serial.log.zip'
    serial_log_report=ROOT/'build/audio-routing/diagnostic-evidence/probe-build-serial.log.json'
    paths += [p for p in [serial_log_zip,serial_log_report] if p.is_file()]
    evidence=ROOT/'build/captions-validation/audio-source-isolation-20261022.json'
    if evidence.is_file():paths.append(evidence)
    paths=sorted(set(paths))
    if any(p.stat().st_size>5_000_000 for p in paths):raise RuntimeError('Unexpected large source/evidence; inspect before backup')
    stamp=datetime.now(timezone(timedelta(hours=8))).strftime('%Y%m%d-%H%M%S')
    target=ROOT/'archives/recovery-points'/f'audio-routing-source-{stamp}.zip'
    target.parent.mkdir(parents=True,exist_ok=True)
    manifest=[{'path':p.relative_to(ROOT).as_posix(),'sha256':hashlib.sha256(p.read_bytes()).hexdigest()} for p in paths]
    head=subprocess.check_output(['git','rev-parse','HEAD'],cwd=ROOT,text=True).strip()
    status=subprocess.check_output(['git','status','--short'],cwd=ROOT,text=True,encoding='utf-8')
    with zipfile.ZipFile(target,'x',zipfile.ZIP_DEFLATED) as z:
        for p in paths:z.write(p,p.relative_to(ROOT).as_posix())
        z.writestr('RECOVERY-MANIFEST.json',json.dumps({'createdUTC8':stamp,'head':head,'files':manifest},ensure_ascii=False,indent=2))
        z.writestr('GIT-STATUS.txt',status)
        z.writestr('RESTORE.txt','Extract into a NEW comparison folder first. Do not overwrite newer work. Runtime caches/git metadata/accepted dist remain in original workspace. Resume at docs/RESUME_AUDIO_ROUTING.md. User data/audio/models/signing keys excluded.\n')
    with zipfile.ZipFile(target) as z:
        if z.testzip() is not None:raise RuntimeError('Archive CRC failed')
        for item in manifest:
            if hashlib.sha256(z.read(item['path'])).hexdigest()!=item['sha256']:raise RuntimeError('Source hash mismatch')
    sha=hashlib.sha256(target.read_bytes()).hexdigest()
    target.with_suffix('.zip.sha256').write_text(sha+'  '+target.name+'\n',encoding='ascii')
    result={'archive':str(target),'sha256':sha,'sourceFiles':len(paths),'verified':'CRC and every source hash matched','resume':str(ROOT/'docs/RESUME_AUDIO_ROUTING.md')}
    (ROOT/'docs/RECOVERY_POINT_LATEST.json').write_text(json.dumps(result,ensure_ascii=False,indent=2),encoding='utf-8')
    print(json.dumps(result,ensure_ascii=True))
if __name__=='__main__':main()
