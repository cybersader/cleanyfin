"""Opt-in preservation rehearsal, stock Wholphin controls only; no app-private storage."""
from collections import Counter
import re
import time

from tv_device import APP
from tv_update import Profile


class NavigationTimeout(RuntimeError):
    """A stock UI focus/label deadline, not an identity or mutation failure."""


def labels(nodes):
    return [n.get('text') for n in nodes if n.get('package')==APP and n.get('text')]


def identify_profile(names,page):
    # The avatar can contribute one visible initial in addition to the full
    # user/server labels. Verify both names independently on the user picker.
    if page.count('Select User')!=1:raise ValueError('ambiguous signed-in profile')
    i=page.index('Select User')+1;server=page[i] if i<len(page) else None
    if not server or server not in names:raise ValueError('ambiguous signed-in profile')
    others=set(names)-{server};candidates=[]
    for user in others:
        if user not in page[i+1:]:continue
        extras=others-{user}
        if not extras or all(len(v)==1 and v.casefold() in (user[:1].casefold(),server[:1].casefold()) for v in extras):candidates.append(user)
    if len(candidates)!=1:raise ValueError('ambiguous signed-in profile')
    return server,candidates[0]


def exact_user_card(nodes,server,user):
    app=[n for n in nodes if n.get('package')==APP];page=labels(app)
    if page.count('Select User')!=1:raise ValueError('ambiguous signed-in profile')
    i=page.index('Select User')
    if i+1>=len(page) or page[i+1]!=server or page[i+2:].count(user)!=1 or user in ('Add User','Switch servers'):raise ValueError('ambiguous signed-in profile')
    caption=next(n for n in app if n.get('text')==user);rect=lambda n:tuple(map(int,re.findall(r'-?\d+',n.get('bounds',''))));c=rect(caption);hits=[]
    for n in app:
        r=rect(n)
        if n.get('focusable')!='true' or n.get('clickable')!='true' or len(r)!=4 or len(c)!=4:continue
        l,t,w,b=r;inside=caption in tuple(n.iter());badge=labels(n.iter())
        if not inside and not (l<=(c[0]+c[2])/2<=w and b<=c[1]<b+(b-t)/2 and
                               (not badge or all(x.casefold()==user[:1].casefold() for x in badge))):continue
        hits.append(n)
    if len(hits)!=1:raise ValueError('ambiguous signed-in profile')
    return hits[0]


def focus_step(ui,nodes,target):
    focus=next((n for n in nodes if n.get('package')==APP and n.get('focused')=='true'),None)
    if focus is target:return True
    if focus is None:raise ValueError('picker has no focused card')
    rect=lambda n:list(map(int,re.findall(r'-?\d+',n.get('bounds',''))))
    x,y,r,b=rect(target);l,t,w,h=rect(focus);cx=(x+r)//2;cy=(y+b)//2
    if l<=cx<=w and t<=cy<=h:raise ValueError('ambiguous picker focus')
    ui.key('DPAD_UP' if cy<t else 'DPAD_DOWN' if cy>h else 'DPAD_LEFT' if cx<l else 'DPAD_RIGHT');return False


def picker_cards(nodes):
    # Require one complete non-scrolling stock server picker. Never infer that
    # Add Server is the last card or claim hidden servers were enumerated.
    app=[n for n in nodes if n.get('package')==APP]
    if labels(app).count('Select Server')!=1 or any(n.get('scrollable')=='true' for n in app):raise ValueError('server picker not wholly visible')
    cards={};added=0
    for n in app:
        if n.get('focusable')!='true':continue
        values=labels(n.iter());desc=[c.get('content-desc') for c in n.iter()]
        if 'Add Server' in values+desc:added+=1;continue
        if not values and n.get('clickable')!='true':continue
        titles=[x for x in values if not x.startswith(('http://','https://'))]
        if len(titles)>1:titles=[x for x in titles if len(x)>1]
        if len(titles)==1 and len(titles[0])==1:
            # Wholphin's focusable tile contains only the avatar. Its full name is
            # a separate visible caption beneath the tile in the same column.
            rect=lambda e:tuple(map(int,re.findall(r'-?\d+',e.get('bounds',''))))
            box=rect(n);captions=[]
            if len(box)==4:
                l,t,r,b=box
                for e in app:
                    v=e.get('text','');xy=rect(e)
                    if len(xy)==4 and v and v[:1].casefold()==titles[0].casefold() and l<=(xy[0]+xy[2])/2<=r and b<=xy[1]<b+(b-t)/2:captions.append(v)
            if len(captions)!=1:raise ValueError('ambiguous server card')
            titles=captions
        if len(titles)!=1 or titles[0] in cards:raise ValueError('ambiguous server card')
        cards[titles[0]]=n
    if added!=1 or not 1<=len(cards)<=12:raise ValueError('server picker not wholly visible')
    return cards


def exact_delete_popup(popup,before,lab):
    # v1.1.2 Dialogs.kt renders the switch icon as Text; the pinned release's
    # fa_arrow_left_arrow_right is U+F0EC. No other icon or text is exempted.
    if not re.fullmatch('Cleanyfin Lab [a-f0-9]{10}',lab):return False
    actions=Counter([lab,'Switch servers','Delete'])
    return any(popup==base+actions+icon for base in (Counter(),before) for icon in (Counter(),Counter(['\uf0ec'])))


class FamilyUI:
    def __init__(self,screen):self.ui=screen;self.tv=screen.tv;self.lab_name=None;self.lab_user=None

    def restart(self):
        self.tv.adb('shell','am','force-stop',APP);self.tv.adb('shell','am','start','-W','-n',APP+'/.MainActivity',timeout=20)
        # A cold start may briefly show only a splash screen. Focus-only moves
        # cannot sign in or choose a user, and are bounded by elapsed time.
        end=time.monotonic()+35
        while time.monotonic()<end:
            if self.lab_user:
                page=labels(self.ui.tree())
                if 'Select Server' in page:self.select_known_profile(self.lab_name,self.lab_user);return
                if 'Select User' in page:self.select_user(self.lab_name,self.lab_user);return
            if self.ui.home_drawer():return
        raise ValueError('authenticated Home not verified')

    def reopen_lab_home(self):
        # The previous take already stopped Wholphin. Do not select any profile here.
        self.tv.adb('shell','am','start','-W','-n',APP+'/.MainActivity',timeout=20)
        self.ui.wait_label('Home')

    def focus_profile(self,*,restart=True):
        if restart:self.restart()
        s=self.ui
        for _ in range(18):
            ns=s.tree();focus=next((n for n in ns if n.get('package')==APP and n.get('focused')=='true'),None)
            names=labels(focus.iter()) if focus is not None else []
            # Do not activate arbitrary media cards with two visible labels. Only a row in the
            # expanded navigation drawer above its Home item can be the application's profile.
            home=next((n for n in ns if n.get('package')==APP and n.get('text')=='Home'),None)
            rect=lambda n:[int(i) for i in re.findall(r'-?\d+',n.get('bounds',''))] if n is not None else []
            f,b=rect(focus),rect(home)
            if getattr(self.tv,'emulator',None) is not None and self.tv.found.get('emulator'):
                trace=self.tv.family.receipt.setdefault('syntheticDrawerShapes',[])
                if len(trace)<30:
                    # Structural facts plus fixed seeded labels only, never arbitrary text.
                    known={'one','Synthetic Household','Home','Settings','Search','Favorites'}
                    entry={'focusRect':f,'homeTextRect':b,'subtreeLabels':len(names),'seedLabels':sorted(set(names)&known)}
                    if not trace or trace[-1]!=entry:trace.append(entry)
            search=next((n for n in ns if n.get('package')==APP and n.get('text')=='Search'),None)
            top=rect(search)
            if (2<=len(names)<=3 and len(set(names))>=2 and len(f)==len(b)==len(top)==4 and
                f[0]<=b[0]<f[2] and f[3]<=top[1]<b[1]):
                s.key('DPAD_CENTER');s.wait_label('Select User');page=labels(s.tree())
                return identify_profile(names,page)
            # Compose exposes stock drawer labels while focus is still on a film tile.
            # Enter the drawer horizontally before walking up; neither move activates anything.
            inside=len(f)==len(b)==len(top)==4 and f[0]<=b[0]<b[2]<=f[2] and f[0]<=top[0]<top[2]<=f[2]
            s.key('DPAD_UP' if inside else 'DPAD_LEFT')
        raise ValueError('cannot read back an authenticated active profile')

    def servers_page(self):
        self.ui.activate('Switch servers');self.ui.wait_label('Select Server')

    def server_entries(self,select=None,delete=False):
        s=self.ui
        for _ in range(16):
            nodes=s.tree()
            if getattr(self.tv,'emulator',None) is not None and self.tv.found.get('emulator'):
                known={'Add Server','Select Server','Synthetic Household','S'}
                self.tv.family.receipt['syntheticPickerCaptions']=[{'rect':n.get('bounds'),'label':n.get('text')} for n in nodes if n.get('package')==APP and n.get('text') in known][:20]
                self.tv.family.receipt['syntheticPickerShapes']=[{'rect':n.get('bounds'),'click':n.get('clickable'),
                    'longClick':n.get('long-clickable'),'scroll':n.get('scrollable'),
                    'labelCount':len(labels(n.iter())),'seedLabels':sorted(set(labels(n.iter()))&known)} for n in nodes
                    if n.get('package')==APP and (n.get('focusable')=='true' or n.get('scrollable')=='true')][:22]
            cards=picker_cards(nodes)
            if select is None:return tuple(sorted(cards))
            if select not in cards:raise ValueError('expected server is not listed')
            if not focus_step(s,nodes,cards[select]):continue
            if not delete:s.key('DPAD_CENTER');return
            if not self.lab_name or select!=self.lab_name:raise ValueError('refusing to remove a non-lab server')
            before=Counter(labels(nodes));self.tv.adb('shell','input','keyevent','--longpress','DPAD_CENTER');s.wait_label('Delete')
            for _ in range(5):
                menu=s.tree();popup=Counter(labels(menu))
                if not exact_delete_popup(popup,before,select):raise ValueError('cannot identify exact server popup')
                focus=[n for n in menu if n.get('package')==APP and n.get('focused')=='true']
                if len(focus)!=1:raise ValueError('ambiguous server popup focus')
                if labels(focus[0].iter())==['Delete'] and focus[0].get('enabled')=='true':
                    s.key('DPAD_CENTER');self.tv.family.receipt['exactLabDeleteActivated']=True;return
                s.key('DPAD_DOWN')
            raise ValueError('cannot verify focused Delete action')
        raise ValueError('server list cannot be completely enumerated')

    def select_known_profile(self,server,user):
        # Opening Switch servers deliberately leaves the signed-in Home. Relaunching
        # from this picker stays on Select Server. Re-enter only the independently
        # identified original server and already-signed-in user; never authenticate.
        self.ui.wait_label('Select Server')
        self.server_entries(server);self.ui.wait_label('Select User');self.select_user(server,user)

    def select_user(self,server,user):
        for _ in range(16):
            nodes=self.ui.tree();target=exact_user_card(nodes,server,user)
            if focus_step(self.ui,nodes,target):self.ui.key('DPAD_CENTER');break
        else:raise ValueError('ambiguous signed-in profile')
        end=time.monotonic()+28
        while time.monotonic()<end:
            if self.ui.home_drawer():return
        raise ValueError('authenticated Home not verified')

    def verify_lab_home(self,user):
        if not self.lab_name or not user:raise ValueError('synthetic session lacks its verified user label')
        self.lab_user=user
        # A Jellyfin session can exist before the app has saved its local user.
        # Observe this live activity first; force-stop would interrupt that transaction.
        end=time.monotonic()+35
        while time.monotonic()<end:
            nodes=self.ui.tree();page=labels(nodes)
            if 'Home' in page:break
            if 'Select User' in page and user in page and not any(n.get('class')=='android.widget.EditText' for n in nodes) and not any('Quick Connect' in v for v in page):
                self.select_user(self.lab_name,user);break
            time.sleep(.25)
        else:raise ValueError('lab login did not reach local Home or its exact user picker')
        if self.focus_profile(restart=False)!=(self.lab_name,user):raise ValueError('active profile is not the signed-in lab session')
        self.select_user(self.lab_name,user)
        self.tv.family.receipt['liveLabProfileVerified']=True

    def lab_advanced(self):
        # A restart can land on a different Home. Never infer the active profile
        # from a previous session, even when restoring the app-wide switch.
        if not self.lab_user or not self.lab_name or self.tv.family.receipt.get('liveLabProfileVerified') is not True:
            raise ValueError('lab profile not verified')
        for attempt in range(2):
            # focus_profile cold-restarts and re-identifies the profile every time.
            # Retry only navigation, never a toggle, save, or server deletion.
            if self.focus_profile()!=(self.lab_name,self.lab_user):raise ValueError('not in owned lab profile')
            self.select_user(self.lab_name,self.lab_user)
            try:
                self.ui.enter_advanced()
                return
            except NavigationTimeout:
                if attempt:raise

    def focus_verbose(self,cap=42):
        for i in range(cap+1):
            nodes=self.ui.tree();focus=[n for n in nodes if n.get('focused')=='true']
            if len(focus)!=1 or focus[0].get('package')!=APP:raise ValueError('ambiguous settings focus')
            row=focus[0]
            if 'Verbose logging' in labels(row.iter()):
                # 1.1.2 exposes both the focused row and its nested switch as
                # checkable. The row stays unchecked even when logging is ON.
                switches=[n for n in row.iter() if n is not row and n.get('checkable')=='true']
                if (labels(nodes).count('Verbose logging')!=1 or len(switches)!=1 or switches[0].get('package')!=APP
                        or any(n.get(k)!='true' for n in (row,switches[0]) for k in ('enabled','clickable','checkable'))
                        or switches[0].get('checked') not in ('true','false')):
                    raise ValueError('ambiguous Verbose logging switch')
                return switches[0].get('checked')=='true'
            if i<cap:self.ui.key('DPAD_DOWN')
        raise ValueError('Verbose logging switch not focused')

    def read_verbose(self):
        self.lab_advanced();return self.focus_verbose()

    def set_verbose(self,current,target):
        if type(target) is not bool or self.focus_verbose(cap=0) is not current:
            raise ValueError('Verbose logging changed before toggle')
        if current is not target:
            self.ui.key('DPAD_CENTER')
            if self.focus_verbose(cap=0) is not target:raise ValueError('Verbose logging change not confirmed')
        if self.read_verbose() is not target:raise ValueError('Verbose logging not verified after restart')
        return target

    def read_backend(self):
        self.lab_advanced();return self.ui.focus_backend()

    def change_backend(self,expected,target):
        # read_backend left this row focused. Recheck it in place before activating it,
        # then restart once to verify the persisted value, not just the dialog choice.
        if {expected,target}!={'MPV','ExoPlayer'} or self.ui.focus_backend(cap=0)!=expected:raise ValueError('cannot verify backend before change')
        self.ui.key('DPAD_CENTER');self.ui.wait_label('Prefer MPV');self.ui.dpad(target,cap=5)
        if self.read_backend()!=target:raise ValueError('backend change not verified')

    def read_settings(self,*,at_backend=False,from_verbose=False):
        if from_verbose:backend=self.ui.focus_backend(step='DPAD_UP')
        else:backend=self.ui.focus_backend(cap=0) if at_backend else self.read_backend()
        if backend!='MPV':raise ValueError('lab options not accessible')
        self.ui.dpad('Edit mpv.conf');self.ui.wait_label('Save')
        return backend,self.ui.editor_options()

    def snapshot(self):
        try:
            phase='active profile';active,user=self.focus_profile()
            phase='server selection';self.servers_page()
            phase='server inventory';servers=self.server_entries()
            phase='return from server inventory';self.select_known_profile(active,user)
            phase='visible state'
            return Profile(servers,active,user).validate()
        except Exception as exc:
            # No screen text, names or personal settings in exceptions or receipts.
            codes={'authenticated Home not verified','ambiguous signed-in profile','cannot read back an authenticated active profile',
                   'server picker not wholly visible','ambiguous server card','expected server is not listed','server list has no focused card',
                   'cannot identify exact server popup','duplicate server labels','server list cannot be completely enumerated'}
            detail=str(exc) if str(exc) in codes else type(exc).__name__
            raise ValueError('Stock UI did not verify '+phase+' ('+detail+')') from None

    def inventory(self):
        # After the update never select a family server or profile to manufacture proof.
        self.tv.adb('shell','am','force-stop',APP)
        self.tv.adb('shell','am','start','-W','-n',APP+'/.MainActivity',timeout=20)
        end=time.monotonic()+30
        while time.monotonic()<end:
            page=labels(self.ui.tree())
            if 'Select Server' in page:return self.server_entries()
            if 'Select User' in page:self.servers_page();return self.server_entries()
            if 'Home' in page:self.focus_profile(restart=False);self.servers_page();return self.server_entries()
            self.ui.key('DPAD_LEFT')  # focus only
        raise ValueError('stock server inventory unavailable')

    def prepare_lab(self,name,original):
        if not re.fullmatch('Cleanyfin Lab [a-f0-9]{10}',name) or name in original.servers:raise ValueError('lab server name is not unique')
        if self.inventory()!=original.servers:raise ValueError('server list changed before lab setup')
        self.lab_name=name

    def restore(self,original,baseline,original_backend,verbose_before=None):
        receipt=self.tv.family.receipt
        try:
            try:
                if baseline is not None:
                    _,options=self.read_settings()
                    if options!=baseline.options:
                        self.ui.save_mpv(baseline.options,current=options)
                        if self.read_settings()!=('MPV',baseline.options):raise ValueError('changed player options not restored')
            finally:
                if original_backend is not None:
                    backend=self.read_backend()
                    if backend!=original_backend:self.change_backend(backend,original_backend)
        finally:
            # Also unwind an interrupted toggle, before leaving the lab. Do not
            # navigate into the server picker with unverified app-wide logging.
            if verbose_before is not None:
                try:
                    restored=self.set_verbose(self.read_verbose(),verbose_before)
                    receipt['verboseLoggingRestored']=True
                except BaseException:
                    self.tv.adb('shell','am','force-stop',APP)
                    raise
            servers=self.inventory()
            if set(servers)==set(original.servers)|{self.lab_name}:
                self.server_entries(self.lab_name,delete=True);self.ui.wait_label('Select Server')
            if self.server_entries()!=original.servers:raise ValueError('unexpected server inventory after lab cleanup')
            receipt['labAbsentAfter']=True
        if baseline is not None and verbose_before is not None:
            receipt['labSettingsAfter']=dict(baseline.proof(self.tv.family.salt),verboseLogging=restored)
