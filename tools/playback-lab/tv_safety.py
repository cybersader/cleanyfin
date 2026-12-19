"""Household release concerns side effects, not whether the renderer passed R24."""
from contextlib import ExitStack
import json
import re
import time
from tv_update import Build, MPV_LOG_LEVEL, check_keep, check_upgrade


def remove_scratch(work):
    """Only a direct, owned mkdtemp child, with no mounts at or under it."""
    import os
    from pathlib import Path
    import shutil
    import tempfile
    if (work.parent.resolve()!=Path(tempfile.gettempdir()).resolve() or work.is_symlink() or
            not re.fullmatch(r'cleanyfin-tv-[a-z0-9_]{8}',work.name) or work.stat().st_uid!=os.getuid()):return False
    root=work.resolve()
    for line in Path('/proc/self/mountinfo').read_text().splitlines():
        mount=Path(re.sub(r'\\([0-7]{3})',lambda m:chr(int(m[1],8)),line.split()[4]))
        if mount.is_relative_to(root):return False
    shutil.rmtree(work)
    return not work.exists()


class PlannedSafetyStop(Exception):pass


def rehearse(h,tv,obs):
    """Make and interrupt a real, short recording of the synthetic lab UI; no movie."""
    if tv.emulator is None or not tv.transport.guest or tv.found.get('emulator') is not True:
        raise ValueError('safety rehearsal requires a private emulator')
    info=obs['idleCapture']={}
    class SimulatedStop(Exception):pass
    try:
        with ExitStack() as take:
            video,_=tv.capture.begin(h,tv,take,'safety-idle',8,info,sound=True,display=True)
            if video is None:raise ValueError('no owned safety recording was created')
            time.sleep(2)
            raise SimulatedStop()
    except SimulatedStop:
        obs['interruptedRecordingRemoved']=bool(info.get('videoRemoved') is True and video.is_file() and video.stat().st_size>0)
        video.unlink(missing_ok=True)
        raise PlannedSafetyStop() from None  # unwind the complete family transaction, not just the recording


def safety_proof(row,digest,*,mode='update'):
    """Only an isolated safety receipt. Measurement reports neither arm nor veto a box."""
    def yes(obj,*keys):return all(obj.get(k) is True for k in keys)
    def hashes(obj,keys):return isinstance(obj,dict) and set(obj)==set(keys) and all(isinstance(v,str) and re.fullmatch('[a-f0-9]{64}',v) for v in obj.values())
    if not (row.get('mode')=='family-safety-only' and (row.get('safetyHarnessSha256') or row.get('captureHarnessSha256'))==digest and not row.get('blocker')
            and row.get('device',{}).get('emulator') is True and row.get('unexpectedResidue')==[] and row.get('ownedContainersRemaining')==0
            and yes(row,'dryRun','restored','scratchRemoved','privateAdbExited','privateNamespaceExited','emulatorExited','defaultSinkUnchanged','defaultSourceUnchanged','ownedHostAudioAbsent')):return False
    f=row.get('familyUpdate',{});r=row.get('internalRestore',{});o=row.get('observations',{});before=f.get('beforeUI');settings=f.get('labSettingsBefore')
    try:
        if mode not in ('keep','update') or f.get('operation','update')!=mode:return False
        phase='afterKeep' if mode=='keep' else 'afterUpdate'
        old=Build(**f['beforeBuild']);new=Build(**f[phase+'Build'])
        if mode=='keep':
            if old.split_abi is not None:return False  # guest must rehearse the pinned monolithic APK
            check_keep(old,'x86_64')
            if not (old==new and yes(f,'keptInPlace') and 'inPlaceUpdateReported' not in f and row.get('manifestDiff')==[]
                    and row['device'].get('abi')=='x86_64' and row.get('apkSha256')==old.sha256):return False
        else:
            if not yes(f,'inPlaceUpdateReported') or 'keptInPlace' in f:return False
            check_upgrade(old,new,authorized=True)
    except (KeyError,ValueError,TypeError):return False
    return bool(yes(f,'authenticatedSyntheticSession','syntheticBaselineSeeded','liveLabProfileVerified','restoreAttempted','exactLabDeleteActivated','labAbsentAfter','visibleStateRestored')
        and hashes(before,('servers','active','user')) and before['servers']==f.get(phase,{}).get('servers')==f.get('afterRestore',{}).get('servers')
        and f[phase+'Build']==f.get('afterRestoreBuild') and isinstance(settings,dict) and type(settings.get('verboseLogging')) is bool
        and hashes({k:v for k,v in settings.items() if k!='verboseLogging'},('backend','options'))
        and settings==f.get('labSettingsAfter') and f['labSettingsAfter']['verboseLogging'] is settings['verboseLogging']
        and yes(f,'verboseLoggingRestored') and yes(o.get('verifiedSettings',{}),'verboseLogging')
        and o['verifiedSettings'].get('backend')=='MPV' and isinstance(o['verifiedSettings'].get('mpvOptions'),list)
        and MPV_LOG_LEVEL in o['verifiedSettings']['mpvOptions']
        and yes(o,'interruptedRecordingRemoved','familyTransactionUnwound') and yes(o.get('idleCapture',{}),'freshProjectionCallback','videoRemoved')
        and r.get('wholphinAbsentBefore') is False and yes(r,'combinedCleanupVerified','screenrecordAbsentBefore','helperAbsentBefore','stop','revoke-audio','remove','helperAbsentAfter','screenrecordRemoved'))


def prior_safety(runs,digest,*,agent_consent=False,mode='update'):
    for path in sorted(runs.glob('tv-*/summary.json'),reverse=True):
        try:
            row=json.loads(path.read_bytes())
            if agent_consent and row.get('observations',{}).get('idleCapture',{}).get('verifiedAgentTap') is not True:continue
            if safety_proof(row,digest,mode=mode):return path.parent.name
        except (ValueError,TypeError,OSError,AttributeError):continue
    raise ValueError(f'No current {mode}, consent and full restoration rehearsal; no device contacted')
