"""No device or credentials: synthetic pairing input and stock UI boundaries."""
from contextlib import ExitStack
from copy import deepcopy
import json
import os
import subprocess
from pathlib import Path
from types import SimpleNamespace
import tempfile
import unittest
from unittest.mock import Mock, patch

import adb_lab
from adb_lab_playback import Playback
from tv_combined import CombinedCapture, projection_button, projection_window
from tv_device import pair_file


class PairTests(unittest.TestCase):
    def setUp(self):
        root=tempfile.TemporaryDirectory();self.addCleanup(root.cleanup)
        self.path=Path(root.name)/'pair.json'
        self.values=dict(pair_endpoint='192.168.9.23:45811',code='001234',connect_endpoint='192.168.9.23:45612')

    def write(self,raw):
        self.path.write_text(raw);self.path.chmod(0o600)

    def test_wrapper_noninteractive_fixed_scope(self):
        wrapper=Path(__file__).with_name('r24-tv-agent')
        fake=self.path.parent/'heavy-run';fake.write_text('#!/bin/bash\n[[ ! -t 0 ]] || exit 1\nprintf "%s\\n" "$@"\n');fake.chmod(0o700)
        def invoke(*args):
            return subprocess.run([wrapper,*args],stdin=subprocess.DEVNULL,capture_output=True,text=True,
                                  env={'PATH':str(fake.parent)+':/usr/bin:/bin'})
        self.assertNotEqual(invoke('--pair-file',self.path).returncode,0)
        result=invoke('--pair-file',self.path,'--agent-consent');self.assertEqual(result.returncode,0)
        args=result.stdout.splitlines()
        self.assertEqual(args[:4],['--unit-slice','heavy-builds.slice','--max-runtime','3600'])
        self.assertEqual(args[-5:],['--existing-wholphin','update','--pair-file',str(self.path),'--agent-consent'])
        for flag in ('--device','--r24','--profile','representative','--no-capture'):self.assertIn(flag,args)
        keep=invoke('--existing-wholphin=keep','--pair-file',self.path,'--agent-consent')
        args[-4]='keep';self.assertEqual(keep.stdout.splitlines(),args)
        full=invoke('--existing-wholphin=keep','--profile=full','--pair-file',self.path,'--agent-consent')
        self.assertEqual(full.returncode,0)
        full_args=full.stdout.splitlines()
        self.assertEqual(full_args[:4],['--unit-slice','heavy-builds.slice','--max-runtime','14400'])
        self.assertIn('full',full_args)
        self.assertNotEqual(invoke('--existing-wholphin=other','--pair-file',self.path,'--agent-consent').returncode,0)
        self.assertNotEqual(invoke('--profile=other','--pair-file',self.path,'--agent-consent').returncode,0)

    def test_discovery_confined_to_expected_address_and_matching_service_pair(self):
        def row(service,port):return f'=;en1;IPv4;adb-test;_adb-tls-{service}._tcp;local;box.local;192.168.9.23;{port};""\n'
        pair=row('pairing',45811);connect=row('connect',45612)
        for second,ok in ((connect,True),(connect.replace('9.23','9.24'),False),(connect.replace('en1','eth0'),False),
                          (connect.replace('box.local','other.local'),False),(connect+row('connect',48888),False),
                          (row('connect',5555),False),(row('connect',45811),False),(pair,False),('',False)):
            self.write(json.dumps(dict(host='192.168.9.23',code='001234')))
            with patch('subprocess.run',side_effect=[Mock(stdout=s.encode()) for s in (pair,second)]) as run:
                if ok:self.assertEqual(pair_file(self.path),tuple(self.values.values()))
                else:
                    with self.assertRaises((RuntimeError,ValueError)):pair_file(self.path)
                self.assertNotIn('001234',str(run.call_args_list));self.assertFalse(self.path.exists())
        for host,code in (('8.8.8.8','001234'),('192.168.9.23','12345')):
            self.write(json.dumps(dict(host=host,code=code)))
            with patch('subprocess.run') as run,self.assertRaises((RuntimeError,ValueError)):pair_file(self.path)
            run.assert_not_called()

    def test_standing_connect_only_discovery(self):
        host='192.168.9.23';address=self.values['connect_endpoint']
        row=f'=;en1;IPv4;adb-test;_adb-tls-connect._tcp;local;box.local;{host};45612;""\n'
        noise=row.replace('IPv4','IPv6')+row.replace(host,'192.168.9.230')+row.replace('connect','pairing')
        for records,ok in ((row+noise,True),(row+row,True),(noise,False),('',False),
                           (row+row.replace('45612','45613'),False),(row.replace('45612','5555'),False)):
            self.write(json.dumps(dict(standing=True,host=host)))
            with self.subTest(records=records),patch('subprocess.run',return_value=Mock(stdout=records.encode())) as run:
                if ok:self.assertEqual(pair_file(self.path),(None,None,address))
                else:
                    with self.assertRaises((RuntimeError,ValueError)):pair_file(self.path)
                self.assertFalse(self.path.exists());self.assertEqual(run.call_count,1)
                self.assertEqual(run.call_args.args[0],['avahi-browse','-rtp','_adb-tls-connect._tcp'])

    def test_standing_requires_exact_shape_and_explicit_true(self):
        address=self.values['connect_endpoint'];valid=dict(standing=True,connect_endpoint=address)
        with patch('subprocess.run') as run:
            self.write(json.dumps(valid));self.assertEqual(pair_file(self.path),(None,None,address));self.assertFalse(self.path.exists())
            for invalid in (dict(valid,standing=1),dict(valid,standing='true'),dict(valid,standing=False),
                            dict(valid,code='001234'),dict(valid,host='192.168.9.23'),dict(valid,connect_endpoint=123),
                            dict(valid,connect_endpoint='192.168.9.23:5555'),dict(host='8.8.8.8',standing=True)):
                self.write(json.dumps(invalid))
                with self.assertRaises((ValueError,adb_lab.LabError)) as error:pair_file(self.path)
                self.assertFalse(self.path.exists());self.assertNotIn('192.168',str(error.exception))
            run.assert_not_called()

    def test_single_use_private_file(self):
        self.write(json.dumps(self.values))
        self.assertEqual(pair_file(self.path),tuple(self.values.values()))
        self.assertFalse(self.path.exists())
        with self.assertRaises(ValueError):pair_file(self.path)

    def test_unsafe_files_refused_without_following_links(self):
        self.write(json.dumps(self.values))
        for mode in (0o604,0o640,0o644,0o666):
            self.path.chmod(mode)
            with self.assertRaises(ValueError):pair_file(self.path)
        self.path.chmod(0o600)
        link=self.path.with_suffix('.link');link.symlink_to(self.path)
        with self.assertRaises(ValueError):pair_file(link)
        link.unlink();os.link(self.path,link)
        with self.assertRaises(ValueError):pair_file(self.path)
        self.assertTrue(self.path.is_file())

    def test_invalid_values_consumed_without_echo(self):
        bad=[dict(self.values,code=123456),dict(self.values,code='0012345'),dict(self.values,extra='other'),
             dict(self.values,connect_endpoint=self.values['pair_endpoint']),dict(self.values,connect_endpoint='192.168.9.22:45612'),
             dict(self.values,pair_endpoint='192.168.9.23:5555'),dict(self.values,pair_endpoint='192.168.9.999:45811')]
        for raw in [json.dumps(row) for row in bad]+['001234,',json.dumps(self.values)[:-1]+',"code":"001234"}', ' '*1025]:
            self.write(raw)
            with self.assertRaises((ValueError,adb_lab.LabError)) as error:pair_file(self.path)
            self.assertFalse(self.path.exists())
            for private in ('192.168','001234','45811','45612'):self.assertNotIn(private,str(error.exception))

    def test_outer_relay_args_are_neutral(self):
        lab=adb_lab.AdbLab();lab.tmp=self.path.parent;lab.ns=[]
        with ExitStack() as stack,patch('adb_lab._spawn') as spawn,patch('adb_lab._wait'):
            lab._relay(stack,'192.168.9.23',45811,15039)
            for invocation in spawn.call_args_list:
                self.assertNotIn('192.168.9.23',str(invocation.args[1]))
                self.assertNotIn('45811',str(invocation.args[1]))

    def test_only_dormant_kernel_fallback_accepted(self):
        lo=dict(ifname='lo',link_type='loopback',flags=['UP'])
        tun=dict(ifname='tunl0',link_type='ipip',operstate='DOWN',flags=['NOARP'],addr_info=[],address='0.0.0.0')
        self.assertTrue(adb_lab.loopback_only([lo]));self.assertTrue(adb_lab.loopback_only([lo,tun]))
        for key,value in [('ifname','eth0'),('link_type','veth'),('operstate','UP'),('flags',['UP']),('addr_info',[{}]),('address','10.0.0.1')]:
            self.assertFalse(adb_lab.loopback_only([lo,dict(tun,**{key:value})]))


class ProjectionTests(unittest.TestCase):
    def setUp(self):
        self.label='CF Lab 123456abcd'
        component='com.android.systemui/com.android.systemui.mediaprojection.permission.MediaProjectionPermissionActivity'
        self.window=f'mCurrentFocus=Window{{def u0 {component}}}\nmFocusedApp=ActivityRecord{{abc u0 {component} t123}}'
        def node(key,text='',bounds=None):
            return {'package':'com.android.systemui','class':'android.widget.Button' if bounds else 'android.widget.TextView',
                    'resource-id':key,'text':text,'enabled':'true','clickable':'true' if bounds else 'false','bounds':bounds or ''}
        prefix='com.android.systemui:id/'
        self.nodes=[node(prefix+'screen_share_permission_dialog'),node(prefix+'screen_share_dialog_title',f'Share your screen with {self.label}?'),
                    node(prefix+'text_warning',f'When you’re sharing your entire screen, anything on your screen is visible to {self.label}. So be careful with things like passwords, payment details, messages, photos, and audio and video.'),
                    node('','Share entire screen'),node('android:id/button2','CANCEL','[10,20][50,60]'),node('android:id/button1','SHARE SCREEN','[60,20][100,60]')]
        self.port=p=Playback(Mock(),Path('/tmp'),guest=False,family=True)
        p.active=p.projection_helper=p.family_capture_helper=p.helper_installed=True
        p._call=Mock(return_value=self.window.encode());self.tv=SimpleNamespace(transport=p,agent_consent=True,capture_helper_label=self.label,emulator=None)
        self.h=Mock();self.ui=self.h.DeviceScreen.return_value;self.ui.tv=self.tv;self.ui.tree.return_value=self.nodes

    def test_private_tv_window_still_requires_exact_activity(self):
        window=('mCurrentFocus=Window{8198817 u0 com.android.systemui}\n'
                'mFocusedApp=ActivityRecord{31128789 u0 com.android.systemui/.mediaprojection.permission.MediaProjectionPermissionActivity t6}')
        self.assertEqual(projection_window(window)[0],'Window{8198817 u0 com.android.systemui}')
        with self.assertRaises(ValueError):projection_window(window.replace('MediaProjectionPermissionActivity','OtherActivity'))

    def test_exact_stock_start_now(self):
        title,warning,cancel,share=self.nodes[1:3]+self.nodes[-2:]
        title.update({'resource-id':'android:id/alertTitle','text':f'Start recording or casting with {self.label}?'})
        warning.update({'resource-id':'android:id/message','text':f'{self.label} will have access to all of the information that is visible on your screen or played from your device while recording or casting. This includes information such as passwords, payment details, photos, messages, and audio.'})
        share['text']='START NOW'
        self.assertEqual(projection_button([title,warning,cancel,share],self.label),('80','40'))
        title['text']=title['text'].replace('abcd','…')
        with self.assertRaises(ValueError):projection_button([title,warning,cancel,share],self.label)

    def test_android_14_google_tv_start_now(self):
        title,warning,cancel,share=self.nodes[1:3]+self.nodes[-2:]
        title.update({'resource-id':'android:id/alertTitle','text':f'Start recording or casting with {self.label}?'})
        message=f'{self.label} will have access to all of the information that is visible on your screen or played from your device while recording or casting. This includes information such as passwords, payment details, photos, messages, and audio that you play.'
        warning.update({'resource-id':'android:id/message','text':message})
        cancel.update({'resource-id':'android:id/button3','text':'Cancel'})
        share.update(text='Start now',focused='true')
        nodes=[title,warning,cancel,share]
        self.assertEqual(projection_button(nodes,self.label),('80','40'))
        with self.assertRaises(ValueError):projection_button(nodes+[{**cancel,'resource-id':'android:id/button2'}],self.label)
        for text in (message[:-1],message.replace('you play','you record')):
            warning['text']=text
            with self.assertRaises(ValueError):projection_button(nodes,self.label)

    def test_wrong_duplicate_truncated_or_overlapping_ui(self):
        for index,key,value in [(0,'package','other'),(1,'text','Share your screen with CF Lab 123456…?'),
                                (2,'text','visible to '+self.label+'.'),(3,'text','Share one app'),(4,'text','OTHER'),
                                (4,'resource-id','android:id/button3'),(4,'bounds','[0,0][100,100]'),(5,'enabled','false'),
                                (5,'bounds','[0,0][0,0]'),(5,'clickable','false')]:
            nodes=deepcopy(self.nodes);nodes[index][key]=value
            with self.assertRaises(ValueError):projection_button(nodes,self.label)
        for n in self.nodes:
            with self.assertRaises(ValueError):projection_button(self.nodes+[n],self.label)
        with self.assertRaises(ValueError):projection_button(self.nodes,'CF Lab 0123456789')
        for bad in ('',self.window+'\n'+self.window,self.window.replace('systemui','other',1),self.window.replace('u0','u10')):
            with self.assertRaises(ValueError):projection_window(bad)

    def test_one_guarded_tap_per_request_and_no_generic_tap(self):
        p=self.port
        with self.assertRaises(adb_lab.LabError):p.run('shell','input','tap','80','40')
        CombinedCapture.start_consent(None,self.h,self.tv,p.projection)
        self.assertEqual(self.ui.tree.call_count,2)
        self.assertEqual(p._call.call_args.args[0],('shell','input','tap','80','40'))
        with self.assertRaises(adb_lab.LabError):p.approve_projection(self.ui,self.label)

    def test_waits_only_for_initial_systemui_appearance(self):
        self.ui.tree.side_effect=[[{'package':'org.cleanyfin.fixture'}],self.nodes,self.nodes]
        with patch('adb_lab_playback.time.sleep') as wait:
            CombinedCapture.start_consent(None,self.h,self.tv,self.port.projection)
        wait.assert_called_once_with(0.25)
        self.assertEqual(self.port._call.call_args.args[0],('shell','input','tap','80','40'))

    def test_malformed_systemui_or_lost_dialog_never_retried(self):
        for trees in ([self.nodes[:-1]],[self.nodes,[{'package':'other'}]]):
            self.ui.tree.side_effect=trees
            with patch('adb_lab_playback.time.sleep') as wait,self.assertRaises(ValueError):
                CombinedCapture.start_consent(None,self.h,self.tv,self.port.projection)
            wait.assert_not_called()
            self.assertEqual(self.port._call.call_args.args[0],('shell','am','force-stop','org.cleanyfin.fixture'))
        self.assertFalse(any('input' in call.args[0] for call in self.port._call.call_args_list))

    def test_initial_dialog_timeout_stops_without_tap(self):
        self.ui.tree.return_value=[{'package':'other'}]
        with patch('adb_lab_playback.time.monotonic',side_effect=[0,8]),patch('adb_lab_playback.time.sleep') as wait:
            with self.assertRaises(adb_lab.LabError):CombinedCapture.start_consent(None,self.h,self.tv,self.port.projection)
        wait.assert_not_called()
        self.assertEqual(self.port._call.call_args.args[0],('shell','am','force-stop','org.cleanyfin.fixture'))
        self.assertFalse(any('input' in call.args[0] for call in self.port._call.call_args_list))

    def test_focus_change_stops_helper_without_touching_foreign_ui(self):
        p=self.port
        p._call.side_effect=[b'',self.window.encode(),self.window.replace('def','bcd').encode(),b'']
        with self.assertRaises(adb_lab.LabError):CombinedCapture.start_consent(None,self.h,self.tv,p.projection)
        self.assertEqual(p._call.call_args.args[0],('shell','am','force-stop','org.cleanyfin.fixture'))
        self.assertFalse(any('input' in call.args[0] for call in p._call.call_args_list))
