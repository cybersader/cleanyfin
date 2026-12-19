"""Wholphin in-place keep and upgrade checks. Never clear, downgrade, uninstall, or back up app data.

The Android package executable and its signing certificate are public program code. User
settings may only come from Wholphin's visible controls, never its private files or database.
"""
from dataclasses import dataclass, replace
import hashlib
import json
from pathlib import Path
import re
import secrets
import zipfile

from tv_device import APP, ASSETS

OLD_SHA='ad5b37285b6ba12c1abdc713e35a492d4a505e0a6ec5112519b6c2f33b06ae14'
OFFICIAL_CERT='e54fda99b452214b3522deb5de14e2dddc06da8de5db1fa7591dce2d80af96a8'
TARGET='1.1.2-0-gc530f5c5'


@dataclass(frozen=True)
class Build:
    package: str
    version: str
    code: int
    certificate: str
    sha256: str = ''
    split_abi: str | None = None  # set only after verifying the complete package set

    @classmethod
    def inspect(cls,apk,tools,run):
        # apksigner's successful exit verifies the signed bytes, not just the manifest.
        certs=re.findall(rb'^Signer #[0-9]+ certificate SHA-256 digest: ([a-f0-9]{64})$',
                         run(tools/'apksigner','verify','--print-certs',apk),re.M)
        pkg=re.search(rb"^package: name='([^']+)' versionCode='([0-9]+)'(?: versionName='([^']*)')?",
                      run(tools/'aapt2','dump','badging',apk),re.M)
        if len(certs)!=1 or not pkg:raise ValueError('cannot establish a unique signed APK identity')
        return cls(pkg[1].decode(),(pkg[3] or b'').decode(),int(pkg[2]),certs[0].decode(),hashlib.sha256(apk.read_bytes()).hexdigest())


# Only reviewed GitHub release assets with the matching private rehearsal. A new
# release must be pinned and rehearsed, not inferred from a version comparison.
KEEP_RELEASES = {(TARGET,63): {abi:asset[1] for abi,asset in ASSETS.items()}}


def check_keep(build,abi):
    if build.package!=APP or build.certificate!=OFFICIAL_CERT:raise ValueError('package or signer mismatch; refusing keep')
    expected=KEEP_RELEASES.get((build.version,build.code),{}).get(abi)
    if build.split_abi is not None:
        if ((build.version,build.code)!=(TARGET,63) or not expected or build.split_abi!=abi
                or not re.fullmatch('[a-f0-9]{64}',build.sha256)):
            raise ValueError('unverified split release or ABI; refusing keep')
    elif not expected or build.sha256!=expected:
        raise ValueError(f'Wholphin {build.version} (code {build.code}) is not a pinned release for {abi}; no changes or downgrade')


def check_upgrade(before,target,*,authorized):
    if not authorized:raise ValueError('family Wholphin requires the explicit update flag')
    if before.split_abi is not None or target.split_abi is not None:raise ValueError('update requires monolithic APKs')
    if before.package!=APP or target.package!=APP:raise ValueError('package mismatch')
    if before.certificate!=target.certificate or target.certificate!=OFFICIAL_CERT:raise ValueError('signer mismatch; no reinstall fallback')
    if before.version not in ('1.0.9','1.0.9-0-g2d87d526') or before.code!=60:raise ValueError(f'Wholphin {before.version} is not the approved 1.0.9 update source; no downgrade')
    if target.version!=TARGET or target.code!=63 or target.code<=before.code:raise ValueError('not the approved strict version increase')


def check_update_target(found,*,rehearsal):
    # The family exception is narrower than the ordinary disposable Google TV path.
    # A similar box or a changed userspace needs a new verification, not a best guess.
    if rehearsal:
        if found.get('emulator') is True and found.get('abi')=='x86_64':return
    elif (found.get('emulator') is False and found.get('device')=='jarvis2' and found.get('sdk')=='34'
          and found.get('abiList')==['armeabi-v7a','armeabi'] and found.get('abi')=='armeabi-v7a'):return
    raise ValueError('family upgrade is restricted to the verified onn. userspace or its private rehearsal')


PUBLIC = re.compile(r'/data/app/(?:(?!\.{1,2}/)[\w~+=.-]+/)*'+re.escape(APP)+
                    r'-[\w~+=.-]+/(?:base|split_[A-Za-z0-9_.-]+)\.apk',re.ASCII)


def public_apks(data):
    """Validate the entire pm inventory before allowing even the first pull."""
    paths=[]
    for line in data.decode().splitlines():
        if not line.startswith('package:') or not PUBLIC.fullmatch(line[8:]):
            raise ValueError('unexpected public APK path')
        paths.append(Path(line[8:]))
    if (len({p.parent for p in paths})!=1 or len(set(paths))!=len(paths)
            or not any(p.name=='base.apk' for p in paths)):
        raise ValueError('installed public APK set not uniquely verified')
    return sorted(paths)  # base first, then splits in stable filename order


def installed_build(tv,work,tools,run):
    # Never read from /data/data, /data/user, shared preferences, profiles or a backup.
    paths=public_apks(tv.adb('shell','pm','path',APP,timeout=12))
    manifest=[];has_mpv=False
    for path in paths:
        local=work/('installed-public-code-'+secrets.token_hex(8)+'.apk')
        try:
            tv.adb('pull',str(path),local,timeout=60)
            part=Build.inspect(local,tools,run)
            if len(paths)==1:return part
            abi=tv.found['abi']
            if path.name=='base.apk':
                base=part
                if (base.version,base.code)!=(TARGET,63):raise ValueError('unexpected split release')
            if part.package!=APP or part.certificate!=OFFICIAL_CERT or part.code!=base.code:
                raise ValueError('split package, signer or version code mismatch')
            with zipfile.ZipFile(local) as archive:
                if f'lib/{abi}/libmpv.so' in archive.namelist():has_mpv=True
            manifest.append((path.name,part.sha256))
        finally:local.unlink(missing_ok=True)
    if not has_mpv:raise ValueError('split release lacks libmpv for device ABI')
    digest=hashlib.sha256(json.dumps(manifest,separators=(',',':')).encode()).hexdigest()
    return replace(base,sha256=digest,split_abi=abi)


class Redacted:
    def proof(self,salt):
        return {k:hashlib.sha256(salt+json.dumps(v,ensure_ascii=False).encode()).hexdigest() for k,v in vars(self).items()}


@dataclass(frozen=True,repr=False)
class Profile(Redacted):
    servers: tuple[str,...]
    active: str
    user: str

    def validate(self):
        if not self.servers or len(self.servers)>12 or len(set(self.servers))!=len(self.servers) or self.active not in self.servers or not self.user:
            raise ValueError('incomplete or ambiguous signed-in server/user readback')
        return self


# Wholphin 1.1.2's libmpv rejects colon-separated msg-level lists. Permit
# commas only in this exact line, not arbitrary text from the stock editor.
MPV_LOG_LEVEL='msg-level=all=warn,cplayer=v,ad=v'


def safe_editor_line(text):
    return text==MPV_LOG_LEVEL or bool(re.fullmatch(r'[a-zA-Z0-9:/._=-]+',text))


@dataclass(frozen=True,repr=False)
class PlayerSettings(Redacted):
    backend: str
    options: str

    def validate(self):
        if self.backend not in ('MPV','ExoPlayer') or not isinstance(self.options,str):raise ValueError('player settings unreadable')
        if self.options and (len(self.options)>2048 or not all(safe_editor_line(l) for l in self.options.split('\n'))):
            raise ValueError('stock editor cannot safely restore these mpv options; nothing changed')
        return self


def private_labels(original,root):
    """Owner-local labels only. Never put this file or its contents in a Git receipt."""
    import os
    import tempfile
    root.mkdir(mode=0o700,parents=True,exist_ok=True)
    if root.is_symlink() or root.stat().st_uid!=os.getuid() or root.stat().st_mode & 0o077:
        raise ValueError('private owner label directory is not owner-only')
    fd,path=tempfile.mkstemp(prefix='tv-before-',suffix='.json',dir=root)
    with os.fdopen(fd,'w') as f:json.dump({'serverLabel':original.active,'userLabel':original.user},f,ensure_ascii=False)
    return path


class Update:
    """A separate transaction from disposable installs: the interface contains no clear/uninstall."""
    def __init__(self,tv,ui,work,tools,run,receipt):
        self.tv,self.ui,self.work,self.tools,self.run,self.receipt=tv,ui,work,tools,run,receipt
        self.original=None;self.target=None;self.salt=secrets.token_bytes(32);self.lab_added=False
        self.verbose_before=None

    def begin(self,apk,manifest,*,authorized,mode='update'):
        if not authorized or mode not in ('update','keep'):raise ValueError('family operation not requested')
        self.receipt['operation']=mode
        version=manifest['wholphinVersion']
        if mode=='keep' and not any(version==v for v,_ in KEEP_RELEASES):
            raise ValueError(f'Wholphin {version} is not pinned for keep; no changes or downgrade')
        old=installed_build(self.tv,self.work,self.tools,self.run)
        if manifest['wholphinVersion']!=old.version or manifest['packages'].get(APP)!=str(old.code):raise ValueError('installed binary disagrees with Android package manifest')
        if mode=='keep':
            check_keep(old,self.tv.found['abi'])
            self.target=old
        else:
            self.target=Build.inspect(apk,self.tools,self.run)
            check_upgrade(old,self.target,authorized=authorized)
        self.original=self.ui.snapshot().validate();self.receipt.update(beforeBuild=vars(old),beforeUI=self.original.proof(self.salt))
        if getattr(self.tv,'emulator',False) is None:
            private_labels(self.original,Path.home()/'.local/state/cleanyfin/family-proof')
        if mode=='keep':
            self.receipt['keptInPlace']=True
            self.check('afterKeep')
            return
        # -r preserves app data. Never authorize -d, -g, uninstall, clear or a fresh install.
        if self.tv.adb('install','-r','--no-streaming',apk,timeout=240).strip().splitlines()[-1:]!=[b'Success']:
            raise ValueError('in-place update not confirmed; will not reinstall')
        self.receipt['inPlaceUpdateReported']=True
        self.receipt['expectedDifference']='family may need to re-select server/profile or sign in'
        self.check('afterUpdate')

    def check(self,phase):
        if installed_build(self.tv,self.work,self.tools,self.run)!=self.target:raise ValueError('installed build differs from verified target')
        self.receipt[phase+'Build']=vars(self.target)
        if self.ui.inventory()!=self.original.servers:raise ValueError('original server inventory not retained')
        self.receipt[phase]={'servers':self.original.proof(self.salt)['servers'],'profileAuthentication':'not tested'}

    def start_settings(self):
        # Called only after the lab server has independently witnessed its signed-in session.
        if not self.lab_added or self.receipt.get('liveLabProfileVerified') is not True or hasattr(self,'lab_backend'):
            raise ValueError('expected a new verified lab session')
        backend=self.ui.read_backend();self.lab_backend=backend
        if backend=='ExoPlayer':self.ui.change_backend(backend,'MPV')
        observed,options=self.ui.read_settings(at_backend=True)
        if observed!='MPV':raise ValueError('lab MPV backend not verified')
        self.lab_settings=PlayerSettings(backend,options).validate()
        self.tv.transport.bind_original_options(self.lab_settings)
        self.receipt['labSettingsBefore']=self.lab_settings.proof(self.salt)
        # Leave the verified editor open for setup's compare-before-write.

    def enable_logging(self,options):
        if not self.lab_added or self.receipt.get('liveLabProfileVerified') is not True or not hasattr(self,'lab_settings') or self.verbose_before is not None:
            raise ValueError('expected verified lab settings before logging')
        before=self.ui.read_verbose()
        if type(before) is not bool:raise ValueError('unreadable Verbose logging switch')
        # Arm rollback before the first possible press, including lost replies.
        self.verbose_before=before
        self.receipt['labSettingsBefore']['verboseLogging']=before
        self.ui.set_verbose(before,True)
        # The restart left Verbose logging focused, below Playback Backend.
        if self.ui.read_settings(from_verbose=True)!=('MPV',options):
            raise ValueError('MPV settings not verified after restart')

    def finish(self):
        if not (self.receipt.get('inPlaceUpdateReported') or self.receipt.get('keptInPlace')):return
        if self.lab_added:self.ui.restore(self.original,getattr(self,'lab_settings',None),getattr(self,'lab_backend',None),self.verbose_before)
        self.check('afterRestore');self.receipt['visibleStateRestored']=True
