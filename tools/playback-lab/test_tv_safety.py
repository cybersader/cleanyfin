"""Physical release interlock. No network, keys, physical target or Android guest."""
from contextlib import ExitStack, redirect_stderr
from copy import deepcopy
import importlib.util
import io
import json
from pathlib import Path
import sys
import tempfile
from types import SimpleNamespace
import unittest
from unittest.mock import Mock,patch

from adb_lab import AdbLab,LabError
from tv_internal import SAFETY_FILES, SCORING_FILES, harness_digest, safety_digest
from tv_safety import prior_safety,safety_proof
from tv_update import APP,OFFICIAL_CERT,TARGET

HERE=Path(__file__).resolve().parent
spec=importlib.util.spec_from_file_location('test_safety_harness',HERE/'tv-harness.py');h=importlib.util.module_from_spec(spec);spec.loader.exec_module(h)


def fixture():
    yes=lambda keys:dict.fromkeys(keys.split(),True)
    before={'code':60,'version':'1.0.9','certificate':OFFICIAL_CERT,'package':APP};after=dict(before,code=63,version=TARGET)
    hashes={'servers':'a'*64,'active':'b'*64,'user':'c'*64};settings={'backend':'d'*64,'options':'e'*64,'verboseLogging':False}
    return dict(mode='family-safety-only',captureHarnessSha256='1'*64,device={'emulator':True},unexpectedResidue=[],ownedContainersRemaining=0,
        **yes('dryRun restored scratchRemoved privateAdbExited privateNamespaceExited emulatorExited defaultSinkUnchanged defaultSourceUnchanged ownedHostAudioAbsent'),familyUpdate=dict(
        **yes('authenticatedSyntheticSession syntheticBaselineSeeded inPlaceUpdateReported liveLabProfileVerified restoreAttempted exactLabDeleteActivated labAbsentAfter visibleStateRestored verboseLoggingRestored'),
        beforeBuild=before,afterUpdateBuild=after,afterRestoreBuild=after,beforeUI=hashes,afterUpdate={'servers':hashes['servers']},afterRestore={'servers':hashes['servers']},labSettingsBefore=settings,labSettingsAfter=settings.copy()),
        observations=dict(verifiedSettings={'backend':'MPV','mpvOptions':h.MPV_OPTIONS.splitlines(),'verboseLogging':True},interruptedRecordingRemoved=True,familyTransactionUnwound=True,idleCapture=yes('freshProjectionCallback videoRemoved')),
        internalRestore=dict(wholphinAbsentBefore=False,**yes('combinedCleanupVerified screenrecordAbsentBefore helperAbsentBefore stop revoke-audio remove helperAbsentAfter screenrecordRemoved')))


class SafetyTests(unittest.TestCase):
    def test_truncated_tree_is_replaced_once_without_replaying_input(self):
        from xml.etree.ElementTree import ParseError
        for second in (b'<node/>',b'<node'):
            tv=Mock(ui_scale=(1,1));screen=h.Screen(tv)
            tv.transport.ui_path.side_effect=['first.xml','second.xml']
            tv.adb.side_effect=[None,b'<node',None,None,second,None]
            if second==b'<node':
                with self.assertRaises(ParseError):screen.tree()
            else:self.assertEqual(len(screen.tree()),1)
            self.assertEqual([c.args for c in tv.adb.call_args_list],
                [command for path in ('first.xml','second.xml') for command in (
                    ('shell','uiautomator','dump',path),('exec-out','cat',path),('shell','rm','-f',path))])

    def test_settings_walks_from_either_end_of_drawer_without_activating_other_rows(self):
        import xml.etree.ElementTree as ET
        rows=['profile','Search','Home','Movies','Settings','other']
        for start,steps in [(0,['DOWN']*4),(3,['DOWN']),(5,['UP']),(-1,['LEFT','DOWN','DOWN'])]:
            with self.subTest(start=start),patch.object(h.time,'sleep'):
                screen=h.Screen(Mock(ui_scale=(1,1)));screen.wait_label=Mock()
                index=start;keys=[]
                def tree():
                    root=ET.Element('node')
                    for i,name in enumerate(rows):
                        y=80*i
                        row=ET.SubElement(root,'node',package=APP,focused=str(i==index).lower(),bounds=f'[0,{y}][298,{y+75}]')
                        for text in (['Lab','one'] if i==0 else [name]):
                            ET.SubElement(row,'node',package=APP,text=text,bounds=f'[75,{y+25}][155,{y+50}]')
                    if index==-1:ET.SubElement(root,'node',package=APP,focused='true',bounds='[117,403][420,573]')
                    return list(root.iter())
                def key(value):
                    nonlocal index
                    self.assertLess(len(keys),len(steps)+1)
                    keys.append(value)
                    if value=='DPAD_CENTER':self.assertEqual(index,4)
                    elif value=='DPAD_LEFT':index=2
                    else:index+=1 if value=='DPAD_DOWN' else -1
                screen.tree=tree;screen.key=key;screen.enter_settings()
                self.assertEqual(keys,['DPAD_'+s for s in steps+['CENTER']])

    def test_seek_recorder_includes_paused_wait_but_other_takes_do_not(self):
        from tv_stock_transport import REMOTE_READY_SECONDS
        tv=Mock();tv.begin_capture.side_effect=RuntimeError('before capture')
        for seek in (True,False):
            info={}
            with self.assertRaisesRegex(RuntimeError,'before capture'):
                h.record(tv,SimpleNamespace(pointer='p',r24_duration=15),'p','take',1,info,paused_seek=seek)
            expected=15+h.MEDIA_MARGIN_SECONDS+(REMOTE_READY_SECONDS if seek else 0)
            self.assertEqual(tv.begin_capture.call_args.args[2],expected)
            self.assertEqual(info['wallCeilingS'],expected)

    def test_scoped_logging_is_the_only_new_comma_separated_editor_input(self):
        from adb_lab_playback import Playback
        from tv_update import PlayerSettings
        line='msg-level=all=warn,cplayer=v,ad=v'
        self.assertIn(line,h.MPV_OPTIONS.splitlines())
        transport=Playback(Mock(),HERE,guest=False,family=True);transport.qualify('armeabi-v7a')
        screen=h.Screen(Mock(ui_scale=(1,1)))
        screen.text(line);screen.tv.adb.assert_called_once_with('shell','input','text',line)
        self.assertTrue(transport.permitted_text(line));PlayerSettings('MPV',line).validate()
        for bad in (line+',ffmpeg=v','x=y,z','msg-level=all=warn,cplayer=v;id',line+' ','x=y z',line+'&&id'):
            with self.assertRaises(ValueError):screen.text(bad)
            with self.assertRaises(ValueError):PlayerSettings('MPV',bad).validate()
            self.assertFalse(transport.permitted_text(bad))
        self.assertFalse(transport.permitted_text('msg-level=all=v'))
        transport.bind_original_options(PlayerSettings('MPV','msg-level=all=v'))
        self.assertTrue(transport.permitted_text('msg-level=all=v'))

    def test_editor_compare_before_write_rejects_drift_even_for_empty_baseline(self):
        screen=h.Screen(Mock(ui_scale=(1,1)))
        screen.editor_options=Mock(return_value='changed=1')
        with self.assertRaises(ValueError):screen.save_mpv(h.MPV_OPTIONS,current='')
        screen.tv.adb.assert_not_called()

    def test_cleanup_refuses_foreign_or_mounted_children(self):
        from tv_safety import remove_scratch
        with tempfile.TemporaryDirectory() as parent,patch('tempfile.gettempdir',return_value=parent):
            root=Path(parent);work=root/'cleanyfin-tv-abc12345';work.mkdir()
            self.assertFalse(remove_scratch(root))
            with patch.object(Path,'read_text',return_value=f'1 2 0:4 / {work}/nested rw - tmpfs tmpfs rw\n'):
                self.assertFalse(remove_scratch(work))
            self.assertTrue(work.is_dir());self.assertTrue(remove_scratch(work))

    def test_agent_and_pair_file_cannot_select_other_device_paths(self):
        for options in (['--agent-consent'],['--pair-file','unused'],['--device','--agent-consent','--r24','--no-capture','--existing-wholphin','update','--frame-rate-match','leave'],
                        ['--device','--dry-run-emulator','--pair-file','unused','--r24','--no-capture','--existing-wholphin','update','--frame-rate-match','leave']):
            with patch.object(sys,'argv',['h',*options]),patch('adb_lab.AdbLab.__enter__') as enter,redirect_stderr(io.StringIO()):
                with self.assertRaises(SystemExit):h.main()
                enter.assert_not_called()

    def test_each_missing_fact_blocks(self):
        row=fixture();self.assertTrue(safety_proof(row,'1'*64));self.assertFalse(safety_proof(row,'2'*64))
        for parent in ('','familyUpdate','internalRestore','observations','observations.idleCapture'):
            fields=row
            for s in filter(None,parent.split('.')):fields=fields[s]
            for key in fields:
                with self.subTest(parent=parent,key=key):
                    bad=deepcopy(row);sub=bad
                    for s in filter(None,parent.split('.')):sub=sub[s]
                    del sub[key];self.assertFalse(safety_proof(bad,'1'*64))
        for parent,field,bad in [('afterUpdate','servers','9'*64),('labSettingsAfter','options','9'*64),('afterRestoreBuild','version','other'),('beforeBuild','certificate','unrecognized')]:
            row=fixture();row['familyUpdate'][parent]=dict(row['familyUpdate'][parent],**{field:bad});self.assertFalse(safety_proof(row,'1'*64))

    def test_release_requires_same_operation_and_unchanged_pinned_keep_build(self):
        from tv_device import ASSETS
        row=fixture();d=row['captureHarnessSha256'];self.assertFalse(safety_proof(row,d,mode='keep'))
        sha=ASSETS['x86_64'][1];row.update(apkSha256=sha,manifestDiff=[]);row['device']['abi']='x86_64'
        f=row['familyUpdate'];del f['inPlaceUpdateReported'];build=dict(f.pop('afterUpdateBuild'),sha256=sha)
        f.update(operation='keep',keptInPlace=True,afterKeep=f.pop('afterUpdate'),beforeBuild=build,afterKeepBuild=build,afterRestoreBuild=build)
        row['observations']['idleCapture']['verifiedAgentTap']=True
        self.assertFalse(safety_proof(row,d));self.assertTrue(safety_proof(row,d,mode='keep'))
        for mode,valid in [('keep',row),('update',fixture())]:
            for path in ('familyUpdate.verboseLoggingRestored','familyUpdate.labSettingsBefore.verboseLogging',
                         'familyUpdate.labSettingsAfter.verboseLogging','observations.verifiedSettings.verboseLogging'):
                with self.subTest(mode=mode,path=path):
                    bad=deepcopy(valid);obj=bad;*parents,key=path.split('.')
                    for k in parents:obj=obj[k]
                    previous=obj.pop(key);self.assertFalse(safety_proof(bad,d,mode=mode))
                    for value in (not previous,int(previous),None,'false'):
                        obj[key]=value;self.assertFalse(safety_proof(bad,d,mode=mode))
            bad=deepcopy(valid);bad['observations']['verifiedSettings']['mpvOptions']=['hwdec=no']
            self.assertFalse(safety_proof(bad,d,mode=mode))
        for change in ({'inPlaceUpdateReported':True},{'keptInPlace':False},{'operation':'update'},
                       {'beforeBuild':dict(build,sha256='0'*64)},{'afterRestoreBuild':dict(build,sha256='0'*64)}):
            self.assertFalse(safety_proof(dict(row,familyUpdate=dict(f,**change)),d,mode='keep'))
        self.assertFalse(safety_proof(dict(row,manifestDiff=['changed']),d,mode='keep'))
        split=dict(build,split_abi='x86_64')
        forged=dict(f,beforeBuild=split,afterKeepBuild=split,afterRestoreBuild=split)
        self.assertFalse(safety_proof(dict(row,familyUpdate=forged),d,mode='keep'))
        with tempfile.TemporaryDirectory() as w:
            runs=Path(w);s=runs/'tv-keep';s.mkdir();(s/'summary.json').write_text(json.dumps(row))
            self.assertEqual(prior_safety(runs,d,mode='keep',agent_consent=True),s.name)
            with self.assertRaises(ValueError):prior_safety(runs,d,mode='update')

    def test_measurement_limits_neither_arm_nor_veto(self):
        with tempfile.TemporaryDirectory() as w:
            runs=Path(w);m=runs/'tv-z';m.mkdir();d='1'*64
            measurement=dict(fixture(),mode='device-combined',blocker='bookmark seek not witnessed',observations={'procedureCompleted':False,'controls':{'held-out':{'coverageComplete':False}},'positions':[{'takes':{'start':{'bothTapsObserved':False,'sound':{'reason':'no AO packet trace'}}}}]})
            (m/'summary.json').write_text(json.dumps(measurement))
            with self.assertRaises(ValueError):prior_safety(runs,d)
            s=runs/'tv-a';s.mkdir();(s/'summary.json').write_text(json.dumps(fixture()));self.assertEqual(prior_safety(runs,d),'tv-a')
            with self.assertRaises(ValueError):prior_safety(runs,'2'*64)
            with self.assertRaises(ValueError):prior_safety(runs,d,agent_consent=True)
            rehearsed=fixture();rehearsed['observations']['idleCapture']['verifiedAgentTap']=True
            (s/'summary.json').write_text(json.dumps(rehearsed))
            self.assertEqual(prior_safety(runs,d,agent_consent=True),'tv-a')

    def test_standing_connect_and_teardown_preserve_pairing_and_restore_result(self):
        found=dict(emulator=False,device='jarvis2',sdk='34',abi='armeabi-v7a',abiList=['armeabi-v7a','armeabi'],build='test')
        opts=SimpleNamespace(no_capture=True,existing_wholphin='keep',dry_run_emulator=False,pair_file='test',agent_consent=True,expect_model=None)
        address='192.168.9.23:45612';transient=LabError('Connection not accepted. Use the separate debugging port.')
        for attempts,restored in (([None],True),([transient,None],False),([transient,transient],None),([LabError('Unpaired')],None)):
            summary={'safetyHarnessSha256':safety_digest(HERE),'captureHarnessSha256':harness_digest(HERE),'emulatorProof':{'familySafety':'private'},'restored':restored}
            with self.subTest(attempts=attempts),ExitStack() as mocks:
                def mock(name,**kw):return mocks.enter_context(patch(name,**kw))
                client=mock('adb_lab.AdbLab').return_value.__enter__.return_value
                client.connect.side_effect=attempts
                mock('tv_device.pair_file',return_value=(None,None,address))
                mock('tv_device.identity',return_value=(True,found,''))
                mock('tv_device.manifest',return_value=dict(packages={APP:'63'},settings={},musicVolume=1,wholphinVersion=TARGET))
                mock('tv_update.Update');mock('adb_lab_playback.Playback');closed=mock('tv_internal.closed_endpoint')
                delay=mock('time.sleep');stderr=mocks.enter_context(redirect_stderr(io.StringIO()))
                for name in ('release','finish_family','DeviceTV'):mocks.enter_context(patch.object(h,name))
                tv=h.DeviceTV.return_value;tv.found={};tv.ui_scale=(1,1);tv.initial_read.return_value=b''
                with ExitStack() as session:
                    if restored is None:
                        with self.assertRaises(LabError):h.device_session(opts,HERE,HERE,session,summary,[])
                    else:h.device_session(opts,HERE,HERE,session,summary,[])
                client.pair.assert_not_called();closed.assert_not_called()
                self.assertEqual(client.connect.call_count,len(attempts));client.connect.assert_called_with(address)
                if len(attempts)==2:delay.assert_called_once_with(2)
                else:delay.assert_not_called()
                self.assertNotIn('Forget this PC',stderr.getvalue());self.assertIs(summary['restored'],restored)
                if restored is not None:self.assertEqual(summary['debugEndpointAfterOff'],'standing-pairing-kept')

    def test_interlocks_precede_any_pairing_prompt_or_relay(self):
        args=['h','--device','--r24','--existing-wholphin','update','--no-capture','--frame-rate-match','leave']
        with tempfile.TemporaryDirectory() as w,patch.dict('os.environ',CLEANYFIN_NUGET_FEED=w),patch.object(sys,'argv',args),patch('tv_safety.prior_safety',side_effect=ValueError('no proof')),patch('adb_lab.AdbLab.__enter__') as opened,redirect_stderr(io.StringIO()):
            with self.assertRaises(SystemExit):h.main()
            opened.assert_not_called()
        opts=SimpleNamespace(no_capture=True,existing_wholphin='update',dry_run_emulator=False)
        with tempfile.TemporaryDirectory() as w,ExitStack() as stack,patch('tv_device.connection') as prompt,patch('adb_lab.AdbLab.__exit__',return_value=False),patch('adb_lab.AdbLab.__enter__') as enter:
            root=Path(w);lab=AdbLab(state=root);lab.public=b'test cleanyfin@lab';enter.return_value=lab
            (root/'witness').write_bytes(lab._receipt());lab._relay=Mock()
            for stale in (None,'2'*64):
                if stale:(root/'witness-tv').write_bytes(lab._receipt(harness=stale))
                with self.assertRaises(LabError):h.device_session(opts,root,root,stack,{'safetyHarnessSha256':safety_digest(HERE),'captureHarnessSha256':harness_digest(HERE),'emulatorProof':{'familySafety':'private'}},[])
            prompt.assert_not_called();lab._relay.assert_not_called()
            digest=safety_digest(HERE);(root/'witness-tv').write_bytes(lab._receipt(harness=digest));lab._witnessed(harness=digest)
            lab.public=b'changed cleanyfin@lab'
            with self.assertRaises(LabError):lab._witnessed(harness=digest)

    def test_safety_digest_ignores_scoring_edits_and_tracks_safety_edits(self):
        with tempfile.TemporaryDirectory() as w:
            root=Path(w)
            for name in SAFETY_FILES+SCORING_FILES:(root/name).write_bytes(name.encode())
            s0,h0=safety_digest(root),harness_digest(root)
            (root/'tv_r24.py').write_bytes(b'modified scoring')
            self.assertEqual(safety_digest(root),s0)
            self.assertNotEqual(harness_digest(root),h0)
            (root/'tv_safety.py').write_bytes(b'modified safety')
            self.assertNotEqual(safety_digest(root),s0)
