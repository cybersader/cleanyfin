"""Synthetic transaction and failure cases; no ADB process or real app data."""
from dataclasses import replace
from pathlib import Path
import tempfile
import unittest
from unittest.mock import Mock,patch

from tv_update import APP,Build,Update,Profile,PlayerSettings,OFFICIAL_CERT,TARGET,check_upgrade,installed_build

OLD=Build(APP,'1.0.9-0-g2d87d526',60,OFFICIAL_CERT)
NEW=Build(APP,TARGET,63,OFFICIAL_CERT)
BASE=Profile(('A','B'),'B','synthetic')


class VerboseLogging(unittest.TestCase):
    def setUp(self):
        from tv_family_ui import FamilyUI
        self.on=False;self.screen=Mock();self.ui=FamilyUI(self.screen)
        self.ui.lab_name='Cleanyfin Lab 0123456789';self.ui.lab_user='one'
        self.ui.focus_profile=Mock(return_value=(self.ui.lab_name,self.ui.lab_user));self.ui.select_user=Mock()
        self.ui.inventory=Mock(return_value=BASE.servers);self.ui.server_entries=Mock(return_value=BASE.servers)
        self.ui.read_backend=Mock(return_value='MPV')
        self.ui.read_settings=Mock(side_effect=[('MPV','speed=1'),('MPV','hwdec=no'),('MPV','speed=1')])
        self.tx=Update(self.screen.tv,self.ui,None,None,None,{'keptInPlace':True,'liveLabProfileVerified':True})
        self.screen.tv.family=self.tx;self.tx.original=BASE;self.tx.lab_added=True;self.tx.check=Mock()
        self.screen.tree.side_effect=self.switch
        self.screen.key.side_effect=self.toggle

    def switch(self):
        import xml.etree.ElementTree as ET
        # The release's focusable parent is always unchecked, even when ON.
        attrs=dict(package=APP,enabled='true',clickable='true',checkable='true')
        row=ET.Element('node',dict(attrs,focused='true',checked='false'))
        ET.SubElement(row,'node',dict(package=APP,text='Verbose logging'))
        ET.SubElement(row,'node',dict(attrs,checked=str(self.on).lower()))
        return list(row.iter())

    def toggle(self,key):
        self.assertEqual(key,'DPAD_CENTER');self.on=not self.on

    def assert_round_trip(self,original):
        self.on=original
        self.tx.start_settings();self.tx.enable_logging('hwdec=no');self.assertTrue(self.on)
        self.tx.finish();self.assertIs(self.on,original)
        self.assertEqual(self.screen.key.call_count,0 if original else 2)
        self.assertEqual(self.ui.focus_profile.call_count,4)  # before + after restart, twice
        proof=self.tx.receipt;self.assertIs(proof['labSettingsBefore']['verboseLogging'],original)
        self.assertEqual(proof['labSettingsBefore'],proof['labSettingsAfter'])
        self.assertTrue(proof['verboseLoggingRestored']);self.assertNotIn('speed=1',str(proof))

    def test_off_enabled_then_restored(self):self.assert_round_trip(False)

    def test_on_left_alone(self):self.assert_round_trip(True)

    def test_missing_ambiguous_or_disabled_switch_never_pressed(self):
        self.tx.start_settings();self.screen.tree.side_effect=None
        for change in ('absent','duplicate','disabled','invalid','multiple-focus','duplicate-label'):
            with self.subTest(change=change):
                row,label,switch=self.switch()
                if change=='absent':row.remove(switch)
                if change=='duplicate':row.append(switch)
                if change=='disabled':switch.set('enabled','false')
                if change=='invalid':switch.set('checked','unknown')
                if change=='multiple-focus':switch.set('focused','true')
                if change=='duplicate-label':row.append(label)
                self.screen.tree.return_value=list(row.iter())
                with self.assertRaises(ValueError):self.tx.enable_logging('hwdec=no')
                self.assertIsNone(self.tx.verbose_before);self.screen.key.assert_not_called()

    def test_no_verified_lab_or_restart_in_household_refuses_before_settings(self):
        del self.tx.receipt['liveLabProfileVerified']
        with self.assertRaises(ValueError):self.tx.start_settings()
        self.ui.read_backend.assert_not_called()
        self.tx.receipt['liveLabProfileVerified']=True;self.tx.start_settings()
        self.ui.focus_profile.return_value=(BASE.active,BASE.user)
        with self.assertRaises(ValueError):self.tx.enable_logging('hwdec=no')
        self.screen.enter_advanced.assert_not_called();self.screen.key.assert_not_called()

    def test_compare_before_toggle_refuses_drift(self):
        self.tx.start_settings();off=self.switch();self.on=True;self.screen.tree.side_effect=[off,self.switch()]
        with self.assertRaisesRegex(ValueError,'before toggle'):self.tx.enable_logging('hwdec=no')
        self.screen.key.assert_not_called()

    def test_lost_toggle_reply_still_unwinds(self):
        self.tx.start_settings()
        def lost(key):self.toggle(key);raise RuntimeError('lost reply')
        self.screen.key.side_effect=lost
        with self.assertRaises(RuntimeError):self.tx.enable_logging('hwdec=no')
        self.assertTrue(self.on);self.screen.key.side_effect=self.toggle
        self.ui.read_settings.side_effect=[('MPV','speed=1')]
        self.tx.finish();self.assertFalse(self.on);self.assertTrue(self.tx.receipt['verboseLoggingRestored'])

    def test_setup_rejects_logging_lost_across_restart(self):
        self.tx.start_settings();self.ui.read_verbose=Mock(return_value=False)
        with self.assertRaisesRegex(ValueError,'after restart'):self.tx.enable_logging('hwdec=no')
        self.ui.read_settings.assert_called_once_with(at_backend=True)

    def test_setup_rejects_mpv_drift_after_restart_and_rolls_back(self):
        self.ui.read_settings.side_effect=[('MPV',''),('MPV','wrong=1'),('MPV','')]
        self.tx.start_settings()
        with self.assertRaisesRegex(ValueError,'after restart'):self.tx.enable_logging('hwdec=no')
        self.ui.read_settings.assert_called_with(from_verbose=True)
        self.tx.finish();self.assertFalse(self.on);self.assertTrue(self.tx.receipt['verboseLoggingRestored'])

    def assert_logging_restored_after_error(self,stage):
        self.tx.start_settings();self.tx.enable_logging('hwdec=no')
        stage.side_effect=RuntimeError('player failure')
        with self.assertRaises(RuntimeError):self.tx.finish()
        self.assertFalse(self.on);self.assertTrue(self.tx.receipt['verboseLoggingRestored'])
        self.assertNotIn('labSettingsAfter',self.tx.receipt);self.tx.check.assert_not_called()

    def test_mpv_failure_cannot_skip_logging_restore(self):self.assert_logging_restored_after_error(self.ui.read_settings)

    def test_backend_failure_cannot_skip_logging_restore(self):self.assert_logging_restored_after_error(self.ui.read_backend)

    def test_restore_retries_navigation_not_player_or_logging_writes(self):
        from tv_family_ui import NavigationTimeout
        self.tx.start_settings();self.tx.enable_logging('hwdec=no')
        del self.ui.read_settings,self.ui.read_backend  # exercise real restoration reads
        self.screen.focus_backend.return_value='MPV'
        self.screen.editor_options.side_effect=['hwdec=no','speed=1']
        self.ui.focus_profile.reset_mock();self.ui.select_user.reset_mock()
        self.ui.inventory.return_value=BASE.servers+(self.ui.lab_name,)
        # Initial option read, saved option readback, backend check, logging
        # read and logging readback each start from a newly verified profile.
        self.screen.enter_advanced.side_effect=[NavigationTimeout(),None]*5
        self.tx.finish()
        self.assertEqual(self.ui.focus_profile.call_count,10)
        self.assertEqual(self.ui.select_user.call_count,10)
        self.screen.save_mpv.assert_called_once_with('speed=1',current='hwdec=no')
        self.assertFalse(self.on);self.assertEqual(self.screen.key.call_count,2)
        self.ui.server_entries.assert_any_call(self.ui.lab_name,delete=True)
        self.assertEqual(self.tx.receipt['labSettingsBefore'],self.tx.receipt['labSettingsAfter'])
        self.assertTrue(self.tx.receipt['visibleStateRestored'])

    def test_restore_navigation_retry_is_bounded_and_rechecks_profile(self):
        from tv_family_ui import NavigationTimeout
        self.tx.start_settings();self.tx.enable_logging('hwdec=no')
        self.ui.read_settings.side_effect=None;self.ui.read_settings.return_value=('MPV','speed=1')
        self.screen.enter_advanced.side_effect=NavigationTimeout()
        for wrong_profile in (False,True):
            with self.subTest(wrong_profile=wrong_profile):
                self.screen.enter_advanced.reset_mock();self.ui.focus_profile.reset_mock()
                lab=(self.ui.lab_name,self.ui.lab_user)
                self.ui.focus_profile.side_effect=[lab,(BASE.active,BASE.user) if wrong_profile else lab]
                with self.assertRaises(ValueError if wrong_profile else NavigationTimeout):self.tx.finish()
                self.assertEqual(self.ui.focus_profile.call_count,2)
                self.assertEqual(self.screen.enter_advanced.call_count,1 if wrong_profile else 2)
                self.assertTrue(self.on);self.ui.inventory.assert_not_called()
                self.assertNotIn('labSettingsAfter',self.tx.receipt)

    def test_restore_must_persist_or_stop_before_leaving_lab(self):
        self.tx.start_settings();self.tx.enable_logging('hwdec=no')
        self.ui.read_verbose=Mock(return_value=True)  # both before toggle and after restart
        with self.assertRaisesRegex(ValueError,'after restart'):self.tx.finish()
        self.screen.tv.adb.assert_called_once_with('shell','am','force-stop',APP)
        self.ui.inventory.assert_not_called();self.assertNotIn('verboseLoggingRestored',self.tx.receipt)
        self.assertNotIn('labSettingsAfter',self.tx.receipt);self.tx.check.assert_not_called()


class SplitRelease(unittest.TestCase):
    directory='/data/app/~~abc==/'+APP+'-ab==/'
    names=('base.apk','split_config.armeabi_v7a.apk','split_config.en.apk','split_config.xhdpi.apk')

    def setUp(self):
        import io,zipfile
        root=tempfile.TemporaryDirectory();self.addCleanup(root.cleanup);self.work=Path(root.name)
        self.files={};self.identities={};self.pulled=[];self.checked=[]
        self.paths=[self.directory+name for name in self.names]
        for name in self.names:
            data=io.BytesIO()
            with zipfile.ZipFile(data,'w') as z:
                z.writestr('AndroidManifest.xml',name)
                if name==self.names[1]:z.writestr('lib/armeabi-v7a/libmpv.so',b'synthetic')
            self.files[name]=data.getvalue();self.identities[name]=NEW
        self.tv=Mock(found={'abi':'armeabi-v7a'});self.tv.adb.side_effect=self.adb

    def adb(self,*args,timeout):
        if args==('shell','pm','path',APP):return ''.join('package:'+p+'\n' for p in self.paths).encode()
        op,src,local=args;self.assertEqual(op,'pull');self.assertIn(src,self.paths)
        self.pulled.append(Path(src).name);local.write_bytes(self.files[self.pulled[-1]])

    def run_tool(self,tool,*args):
        name=self.pulled[-1];build=self.identities[name]
        self.assertEqual(args[-1].read_bytes(),self.files[name]);self.checked.append((name,tool.name))
        if tool.name=='apksigner':
            self.assertEqual(args[:-1],('verify','--print-certs'))
            return f'Signer #1 certificate SHA-256 digest: {build.certificate}\n'.encode()
        self.assertEqual((tool.name,*args[:-1]),('aapt2','dump','badging'))
        version=f" versionName='{build.version}'" if name=='base.apk' else " split='config'"
        return f"package: name='{build.package}' versionCode='{build.code}'{version}\n".encode()

    def inspect(self):
        try:return installed_build(self.tv,self.work,Path('tools'),self.run_tool)
        finally:self.assertEqual(list(self.work.iterdir()),[])

    def test_complete_split_keep_rechecks_each_byte_without_install(self):
        import json
        from tv_update import check_keep
        ui=Mock();ui.snapshot.return_value=BASE;ui.inventory.return_value=BASE.servers
        receipt={};tx=Update(self.tv,ui,self.work,Path('tools'),self.run_tool,receipt)
        tx.begin(None,{'wholphinVersion':TARGET,'packages':{APP:'63'}},authorized=True,mode='keep')
        self.paths.reverse();tx.finish()
        self.assertEqual(self.checked,[(name,tool) for name in self.names for tool in ('apksigner','aapt2')]*3)
        self.assertEqual(receipt['beforeBuild'],receipt['afterKeepBuild'])
        self.assertEqual(receipt['beforeBuild'],receipt['afterRestoreBuild'])
        build=Build(**json.loads(json.dumps(receipt['beforeBuild'])))
        check_keep(build,'armeabi-v7a')
        with self.assertRaises(ValueError):check_keep(build,'x86_64')
        with self.assertRaises(ValueError):check_upgrade(OLD,build,authorized=True)
        with self.assertRaises(ValueError):check_upgrade(replace(OLD,split_abi='armeabi-v7a'),NEW,authorized=True)
        self.files[self.names[-1]]=self.files[self.names[-2]]
        with self.assertRaisesRegex(ValueError,'differs'):tx.finish()

    def test_split_identity_is_checked_on_every_part(self):
        for name in self.names:
            for bad in (replace(NEW,package='other'),replace(NEW,code=62),replace(NEW,certificate='0'*64)):
                with self.subTest(name=name,bad=bad),patch.dict(self.identities,{name:bad}),self.assertRaises(ValueError):self.inspect()
        self.identities['base.apk']=replace(NEW,version='other')
        with self.assertRaises(ValueError):self.inspect()

    def test_split_requires_native_library_for_exact_abi(self):
        self.tv.found['abi']='arm64-v8a'
        with self.assertRaisesRegex(ValueError,'libmpv'):self.inspect()

    def test_inventory_is_validated_before_pull(self):
        base,split,*_=self.paths
        for paths in ([],[split],[base,base],[base,split,split],[base,split.replace('~~abc','~~def')],
                      [base,split.replace('/data/app','/data/user')],[base,split.replace('~~abc==','..')],
                      [base,split.replace('split_config','unexpected')]):
            self.paths=paths
            with self.subTest(paths=paths),self.assertRaises(ValueError):self.inspect()
        self.assertFalse(self.pulled)

    def test_monolithic_digest_still_hashes_the_file(self):
        import hashlib
        self.paths=self.paths[:1]
        self.assertEqual(self.inspect(),replace(NEW,sha256=hashlib.sha256(self.files['base.apk']).hexdigest()))


class FamilyProtection(unittest.TestCase):
    def test_exact_update_scope_requires_flag_versions_and_matching_signer(self):
        check_upgrade(OLD,NEW,authorized=True)
        for before,new,flag in ((OLD,NEW,False),(NEW,OLD,True),(OLD,replace(NEW,code=59),True),
                                (replace(OLD,certificate='0'*64),NEW,True),(OLD,replace(NEW,package='elsewhere'),True),
                                (OLD,replace(NEW,version='1.2.0'),True)):
            with self.subTest(),self.assertRaises(ValueError):check_upgrade(before,new,authorized=flag)

    def test_keep_rechecks_signed_bytes_and_restores_without_install(self):
        from tv_device import ASSETS
        tv=Mock(found={'abi':'armeabi-v7a'});ui=Mock();ui.snapshot.return_value=BASE;ui.inventory.return_value=BASE.servers
        build=replace(NEW,sha256=ASSETS['armeabi-v7a'][1]);receipt={};tx=Update(tv,ui,None,None,None,receipt)
        manifest={'wholphinVersion':TARGET,'packages':{APP:'63'}}
        with patch('tv_update.installed_build',return_value=build) as inspect:
            tx.begin(None,manifest,authorized=True,mode='keep');tx.lab_added=True;tx.finish()
        tv.adb.assert_not_called();self.assertEqual(inspect.call_count,3);ui.restore.assert_called_once_with(BASE,None,None,None)
        self.assertTrue(receipt['keptInPlace']);self.assertNotIn('inPlaceUpdateReported',receipt)
        self.assertEqual(receipt['afterKeepBuild'],receipt['afterRestoreBuild']);self.assertTrue(receipt['visibleStateRestored'])

    def test_keep_refuses_unpinned_or_mismatched_before_ui(self):
        from tv_device import ASSETS
        approved=replace(NEW,sha256=ASSETS['armeabi-v7a'][1])
        for build in (replace(approved,certificate='0'*64),replace(approved,sha256=ASSETS['x86_64'][1]),
                      replace(approved,package='other'),replace(approved,code=64),NEW,OLD,
                      replace(approved,version='1.1.1'),replace(approved,version='2.0.0',code=94)):
            tv=Mock(found={'abi':'armeabi-v7a'});ui=Mock();tx=Update(tv,ui,None,None,None,{})
            with self.subTest(build=build),patch('tv_update.installed_build',return_value=build),self.assertRaises(ValueError) as exc:
                tx.begin(None,{'wholphinVersion':build.version,'packages':{APP:str(build.code)}},authorized=True,mode='keep')
            if build.version!=TARGET:self.assertIn(build.version,str(exc.exception))
            tx.finish();self.assertFalse(ui.mock_calls);tv.adb.assert_not_called()

    def test_family_flag_does_not_authorize_another_onn_or_a_real_rehearsal(self):
        from tv_update import check_update_target
        box=dict(emulator=False,device='jarvis2',sdk='34',abi='armeabi-v7a',abiList=['armeabi-v7a','armeabi'])
        guest=dict(emulator=True,abi='x86_64');check_update_target(box,rehearsal=False);check_update_target(guest,rehearsal=True)
        for target,rehearsal in ((box,True),(guest,False),(dict(box,device='other'),False),(dict(box,abi='arm64-v8a'),False)):
            with self.subTest(),self.assertRaises(ValueError):check_update_target(target,rehearsal=rehearsal)

    def test_incomplete_or_unrestorable_state_cannot_arm_update(self):
        for bad in (replace(BASE,servers=('A','A')),replace(BASE,active='missing'),replace(BASE,user=''),
                    PlayerSettings('unknown',''),PlayerSettings('MPV','unknown option with spaces')):
            with self.assertRaises(ValueError):bad.validate()
        self.assertNotEqual(BASE.proof(b'a'),BASE.proof(b'b'));self.assertNotIn('synthetic',str(BASE.proof(b'a')))

    def test_no_app_data_paths_may_be_pulled_as_package_code(self):
        tv=Mock();tv.adb.return_value=b'package:/data/user/0/private/base.apk\n'
        with tempfile.TemporaryDirectory() as root,self.assertRaises(ValueError):installed_build(tv,Path(root),None,None)
        self.assertEqual(tv.adb.call_count,1)

    def test_only_in_place_install_then_prove_state_before_lab_and_after_restore(self):
        tv=Mock();tv.adb.return_value=b'Performing Streamed Install\nSuccess\n';ui=Mock();ui.snapshot.return_value=BASE;ui.inventory.return_value=BASE.servers
        receipt={};tx=Update(tv,ui,None,None,None,receipt)
        manifest={'wholphinVersion':OLD.version,'packages':{APP:'60'}}
        with patch('tv_update.installed_build',side_effect=[OLD,NEW,NEW]),patch.object(Build,'inspect',return_value=NEW):
            tx.begin('test.apk',manifest,authorized=True);tx.lab_added=True;tx.finish()
        tv.adb.assert_called_once_with('install','-r','--no-streaming','test.apk',timeout=240)
        ui.restore.assert_called_once_with(BASE,None,None,None);self.assertTrue(receipt['visibleStateRestored'])
        self.assertEqual(receipt['beforeUI']['servers'],receipt['afterUpdate']['servers']);self.assertEqual(receipt['afterUpdate'],receipt['afterRestore'])
        ui.snapshot.assert_called_once();self.assertEqual(ui.inventory.call_count,2);self.assertIn('re-select',receipt['expectedDifference'])

    def test_missing_server_refuses_testing_without_wipe_fallback(self):
        tv=Mock();tv.adb.return_value=b'Success\n';ui=Mock();ui.snapshot.return_value=BASE;ui.inventory.return_value=('A',)
        receipt={};tx=Update(tv,ui,None,None,None,receipt)
        with patch('tv_update.installed_build',side_effect=[OLD,NEW]),patch.object(Build,'inspect',return_value=NEW),self.assertRaises(ValueError):
            tx.begin('test.apk',{'wholphinVersion':OLD.version,'packages':{APP:'60'}},authorized=True)
        self.assertFalse(tx.lab_added);self.assertNotIn('visibleStateRestored',receipt);self.assertEqual(tv.adb.call_count,1);ui.restore.assert_not_called()

    def test_unreadable_baseline_never_attempts_install(self):
        tv=Mock();ui=Mock();ui.snapshot.side_effect=ValueError('incomplete');tx=Update(tv,ui,None,None,None,{})
        with patch('tv_update.installed_build',return_value=OLD),patch.object(Build,'inspect',return_value=NEW),self.assertRaises(ValueError):
            tx.begin('test.apk',{'wholphinVersion':OLD.version,'packages':{APP:'60'}},authorized=True)
        tv.adb.assert_not_called()

    def test_profile_name_and_server_confirmed_independently_of_avatar_initial(self):
        from tv_family_ui import identify_profile
        for header in (['one','House'],['O','one','House'],['H','House','one']):
            self.assertEqual(identify_profile(header,['Select User','House','O','one','Add User']),('House','one'))
        for header,page in ((['one','House','unrelated'],['Select User','House','one']),(['O','House','one'],['Select User','Else','one']),
                            (['one','House'],['Select User','House','two'])):
            with self.assertRaises(ValueError):identify_profile(header,page)

    def test_original_profile_reentry_refuses_wrong_server_or_user(self):
        from tv_family_ui import FamilyUI
        for words,okay in ((['Select User','A','person'],True),(['Select User','B','person'],False),
                            (['Select User','A','person','person'],False),(['Select User','A','Add User'],False)):
            import xml.etree.ElementTree as ET
            nodes=[ET.Element('node',{'package':APP,'text':w,'bounds':'[0,105][60,120]'}) for w in words]
            card=ET.Element('node',{'package':APP,'focusable':'true','focused':'true','clickable':'true','bounds':'[0,0][100,100]'})
            ui=Mock();ui.tree.return_value=[*nodes,card];ui.home_drawer.return_value=True
            family=FamilyUI(ui);family.server_entries=Mock()
            if okay:family.select_known_profile('A','person');ui.key.assert_called_once_with('DPAD_CENTER')
            else:
                with self.assertRaises(ValueError):family.select_known_profile('A','person')
                self.assertNotIn(('DPAD_CENTER',),[c.args for c in ui.key.call_args_list])
            family.server_entries.assert_called_once_with('A')

    def test_complete_non_scrolling_picker_can_put_add_first(self):
        import xml.etree.ElementTree as ET
        from tv_family_ui import picker_cards
        def card(*values):
            n=ET.Element('node',{'package':APP,'focusable':'true','clickable':'true'})
            for v in values:ET.SubElement(n,'node',{'package':APP,'text':v})
            return n
        title=ET.Element('node',{'package':APP,'text':'Select Server'});a=card('Add Server');b=card('S','Server','http://local');c=card('Other')
        for items in ([a,b,c],[b,c,a]):self.assertEqual(set(picker_cards([title,*items])),{'Server','Other'})
        for items in ([b,c],[a,b,b],[a,b,card('unrelated','labels')],[a,b,ET.Element('node',{'package':APP,'scrollable':'true'})]):
            with self.assertRaises(ValueError):picker_cards([title,*items])

    def test_initial_only_server_card_needs_one_matching_visible_caption(self):
        import xml.etree.ElementTree as ET
        from tv_family_ui import picker_cards
        def node(**kw):return ET.Element('node',dict(package=APP,**kw))
        title=node(text='Select Server');card=node(focusable='true',bounds='[100,100][250,250]');card.append(node(text='S'))
        add=node(focusable='true',**{'content-desc':'Add Server'});caption=node(text='Server One',bounds='[114,257][235,276]')
        self.assertEqual(picker_cards([title,add,card,caption]),{'Server One':card})
        for more in ([],[caption,caption],[node(text='Server One',bounds='[300,257][420,276]')]):
            with self.assertRaises(ValueError):picker_cards([title,add,card,*more])

    def test_private_label_record_contains_no_settings_or_credentials(self):
        import json,stat
        from tv_update import private_labels
        with tempfile.TemporaryDirectory() as tmp:
            root=Path(tmp)/'records';path=Path(private_labels(BASE,root))
            self.assertEqual(json.loads(path.read_bytes()),{'serverLabel':'B','userLabel':'synthetic'})
            self.assertEqual(stat.S_IMODE(path.stat().st_mode),0o600);root.chmod(0o755)
            with self.assertRaises(ValueError):private_labels(BASE,root)

    def test_lab_baseline_from_active_test_profile_not_preupgrade_family_options(self):
        tx=Update(Mock(),Mock(),None,None,None,{'liveLabProfileVerified':True});tx.original=BASE;tx.lab_added=True
        tx.ui.read_backend.return_value='MPV';tx.ui.read_settings.return_value=('MPV','speed=1')
        tx.start_settings();self.assertEqual(tx.lab_settings.options,'speed=1');self.assertFalse(hasattr(tx.original,'options'))
        tx.tv.transport.bind_original_options.assert_called_once_with(tx.lab_settings)
        self.assertEqual(set(tx.receipt['labSettingsBefore']),{'options','backend'});self.assertNotIn('speed=1',str(tx.receipt))

    def test_change_rechecks_focused_backend_and_restarts_for_persistence(self):
        from tv_family_ui import FamilyUI
        family=FamilyUI(Mock());s=family.ui;family.lab_name='Lab';family.lab_user='one'
        family.tv.family.receipt={'liveLabProfileVerified':True}
        family.focus_profile=Mock(return_value=('Lab','one'));family.select_user=Mock()
        s.focus_backend.return_value='MPV'
        with self.assertRaises(ValueError):family.change_backend('ExoPlayer','MPV')
        s.key.assert_not_called();family.focus_profile.assert_not_called()
        s.focus_backend.side_effect=['ExoPlayer','ExoPlayer']
        with self.assertRaises(ValueError):family.change_backend('ExoPlayer','MPV')
        family.focus_profile.assert_called_once_with();s.enter_advanced.assert_called_once()

    def test_restore_reuses_editor_but_never_skips_persisted_readback(self):
        from tv_family_ui import FamilyUI
        family=FamilyUI(Mock());family.lab_name='Lab';family.lab_user='one'
        family.focus_profile=Mock(return_value=('Lab','one'));family.select_user=Mock()
        family.read_backend=Mock(return_value='MPV');family.change_backend=Mock()
        family.inventory=Mock(return_value=BASE.servers);family.server_entries=Mock(return_value=BASE.servers)
        family.tv.family.receipt={};family.tv.family.salt=b'salt'
        family.read_settings=Mock(side_effect=[('MPV','changed=1'),('MPV','stillChanged=1')])
        with self.assertRaisesRegex(ValueError,'not restored'):family.restore(BASE,PlayerSettings('ExoPlayer',''),'ExoPlayer')
        family.ui.save_mpv.assert_called_once_with('',current='changed=1')
        family.change_backend.assert_called_once_with('MPV','ExoPlayer')
        self.assertNotIn('labSettingsAfter',family.tv.family.receipt)

    def test_before_snapshot_reads_labels_only_not_family_settings(self):
        from tv_family_ui import FamilyUI
        family=FamilyUI(Mock());family.focus_profile=Mock(return_value=('B','synthetic'));family.servers_page=Mock()
        family.server_entries=Mock(return_value=('A','B'));family.select_known_profile=Mock();family.read_settings=Mock()
        self.assertEqual(family.snapshot(),BASE);family.read_settings.assert_not_called()

    def test_lab_server_reentry_never_selects_household_user_card(self):
        from tv_family_ui import FamilyUI
        family=FamilyUI(Mock());family.lab_name='Cleanyfin Lab 0000000000';family.focus_profile=Mock(return_value=('B','synthetic'))
        family.select_user=Mock();node=Mock();node.get=lambda k:dict(package=APP,text='Home').get(k);family.ui.tree.return_value=[node]
        with self.assertRaises(ValueError):family.verify_lab_home('synthetic')
        family.select_user.assert_not_called();family.focus_profile.assert_called_once_with(restart=False)

    def test_stock_delete_popup_accepts_only_release_icon_title_and_exact_actions(self):
        from collections import Counter
        from tv_family_ui import exact_delete_popup
        title='Cleanyfin Lab 0000000000';expected=Counter([title,'Delete','Switch servers']);before=Counter([title,'Select Server','Synthetic Household'])
        for bg in (before,Counter()):
            for icon in (Counter(),Counter([''])):self.assertTrue(exact_delete_popup(bg+expected+icon,before,title))
        for invalid in (['Delete','Switch servers'],['other','Switch servers','Delete'],[title,'Delete'],[title,'Switch servers','delete'],[title,'Switch servers','Delete','unknown']):
            self.assertFalse(exact_delete_popup(Counter(invalid),before,title))

    def test_visible_drawer_labels_do_not_mean_drawer_has_focus(self):
        import xml.etree.ElementTree as ET
        from tv_family_ui import FamilyUI
        def node(label,rect,**more):return ET.Element('node',dict(package=APP,text=label,bounds=rect,**more))
        def snapshot(focus,home,search):return [focus,node('Home',home),node('Search',search),node('Settings','[0,500][298,555]')]
        content=snapshot(node('Fixture','[117,403][420,573]',focused='true'),'[64,195][85,220]','[64,90][85,120]')
        drawer=snapshot(node('Home','[0,170][298,245]',focused='true'),'[75,195][133,220]','[75,115][133,140]')
        header=node('','[0,0][298,85]',focused='true');header.extend([node('Lab','[75,0][133,30]'),node('one','[75,30][133,60]')]);profile=snapshot(header,'[75,195][133,220]','[75,115][133,140]')
        picker=[node(s,'[0,0][10,10]') for s in ('Select User','Lab','one')];ui=Mock();ui.tv.emulator=None;ui.tree.side_effect=[content,drawer,profile,picker]
        self.assertEqual(FamilyUI(ui).focus_profile(restart=False),('Lab','one'))
        self.assertEqual([c.args for c in ui.key.call_args_list],[('DPAD_LEFT',),('DPAD_UP',),('DPAD_CENTER',)])
