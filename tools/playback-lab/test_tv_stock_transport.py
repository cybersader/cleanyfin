"""Synthetic regressions for the stock v1.1.2 transport, not playback evidence."""
from pathlib import Path
import tempfile
from types import SimpleNamespace
import unittest
from unittest.mock import Mock
from fractions import Fraction
from adb_lab import LabError
from adb_lab_playback import ACT,APP,Playback
from tv_stock_transport import StockTransport,TransportLimit


def once(fn,limit,reason):
    v=fn()
    if not v:raise RuntimeError(reason)
    return v


class StockTests(unittest.TestCase):
    def setUp(self):
        self.lab=SimpleNamespace(tv_device='known',viewer='u',client='Wholphin',version='1.1.2',pointer='p',admin='admin',one='lab',r24_duration=15,api=Mock())
        self.h=Mock(APP=APP);self.h.eventually=once;self.tv=Mock();self.ui=Mock();self.s=StockTransport(self.h,self.tv,self.lab,self.ui,None)
        self.session={'DeviceId':'known','UserId':'u','Client':'Wholphin','ApplicationVersion':'1.1.2','NowPlayingItem':{'Id':'p'},'SupportsRemoteControl':True,'PlayState':{'CanSeek':True}}

    def test_ambiguous_sessions_wrong_users_and_unready_remote_seek(self):
        for rows in ([],[self.session,self.session],[dict(self.session,UserId='other')],[dict(self.session,Client='other')],[dict(self.session,SupportsRemoteControl=False)],[dict(self.session,PlayState={})]):
            self.lab.api.return_value=rows
            with self.assertRaises(TransportLimit):self.s.session({},item='p',seek=True)
        self.lab.api.return_value=[self.session];self.assertEqual(self.s.session({},item='p',seek=True),self.session)

    def test_warm_remote_waits_for_exact_idle_socket_before_playback(self):
        self.h.APP=APP
        idle=dict(self.session,NowPlayingItem=None,PlayState=None)
        polls=iter([[],[idle,idle],[dict(idle,DeviceId='other')],[dict(idle,UserId='other')],
                    [dict(idle,Client='other')],[dict(idle,ApplicationVersion='other')],
                    [dict(idle,SupportsRemoteControl=False)],[idle]])
        playing=dict(self.session,Id='exact')
        def api(path,method='GET',*,user):
            if method=='POST':return
            if self.h.play.called:return [playing]
            self.tv.adb.assert_called_once_with('shell','am','start','-W','-n',APP+'/.MainActivity')
            return next(polls)
        def eventually(fn,limit,reason):
            for _ in range(limit):
                value=fn()
                if value:return value
            raise RuntimeError(reason)
        self.h.eventually=eventually;self.lab.api.side_effect=api
        info={};landings=[];self.h.shown_frame.side_effect=[0,105,105,100]
        self.s.warm_remote(info)
        self.assertEqual(list(polls),[]);self.h.play.assert_not_called()
        self.s.seek_and_resume(4000,SimpleNamespace(landing=lambda t:int(t*25)),landings,info)
        self.h.play.assert_called_once_with(self.tv,self.lab,'p')
        self.assertEqual(info['warmRemote']['session'],dict(matches=1,supportsRemoteControl=True,canSeek=False))
        self.assertTrue(info['remoteReadyBeforePause']);self.assertEqual(landings,[105,100])
        self.ui.action.assert_called_with('play')

    def test_warm_timeout_never_launches_playback(self):
        self.h.APP=APP;self.lab.api.return_value=[dict(self.session,SupportsRemoteControl=False)]
        with self.assertRaises(TransportLimit):self.s.warm_remote({})
        self.h.play.assert_not_called()

    def test_pause_before_delayed_remote_control_then_verify_both_seeks(self):
        # One simulated poll per second. The socket only appears after the
        # original 12 s deadline and the entire unpaused clip would be over.
        def eventually(fn,limit,reason):
            for _ in range(limit):
                value=fn()
                if value:return value
            raise RuntimeError(reason)
        self.h.eventually=eventually
        polls=[];posts=[]
        def api(path,method='GET',*,user):
            self.assertEqual(user,'admin')
            if method=='POST':posts.append(path);return
            self.assertEqual(path,'/Sessions')
            if polls:
                self.ui.action.assert_called_once_with('pause')
                self.ui.paused.assert_called()
            polls.append(path)
            return [dict(self.session,Id='exact',SupportsRemoteControl=len(polls)>18)]
        self.lab.api.side_effect=api
        mark=SimpleNamespace(landing=lambda t:int(t*25));landings=[];info={}
        self.h.shown_frame.side_effect=[2,3,105,105,100]
        self.s.seek_and_resume(4000,mark,landings,info)
        self.assertIs(info['remoteReadyBeforePause'],False)
        self.h.play.assert_called_once_with(self.tv,self.lab,'p')
        self.assertIs(info['session']['supportsRemoteControl'],True)
        self.assertEqual(posts,['/Sessions/exact/Playing/Seek?seekPositionTicks='+str(t) for t in (42000000,40000000)])
        self.assertEqual(landings,[105,100]);self.ui.action.assert_called_with('play')

    def test_combined_warm_item_rechecks_stock_start_after_consent(self):
        from xml.etree.ElementTree import Element,SubElement
        from unittest.mock import call
        def screen(label,title='Playback sample'):
            focus=Element('node',package=APP,focused='true')
            return [Element('node',package=APP,text=title),focus,SubElement(focus,'node',package=APP,text=label)]
        self.lab.pointer='a'*32;self.lab.viewer='b'*32;self.lab.server_ref='c'*32
        idle=dict(self.session,UserId=self.lab.viewer,NowPlayingItem=None,PlayState=None)
        playing=dict(self.session,UserId=self.lab.viewer,Id='exact',NowPlayingItem={'Id':self.lab.pointer})
        item=dict(Id=self.lab.pointer,Name='Playback sample')
        self.lab.api.side_effect=[item,[idle],item,[playing],[playing],None,None]
        self.ui.tree.side_effect=[screen('Resume 1:02'),screen('Restart'),screen('Restart')]
        self.h.shown_frame.side_effect=[0,105,105,100]
        info={};landings=[];self.s.warm_remote(info,details=True)
        self.assertEqual(self.tv.adb.call_args.args[4:7],(ACT,'-a','android.intent.action.VIEW'))
        self.ui.key.assert_called_once_with('DPAD_RIGHT')
        self.s.seek_and_resume(4000,SimpleNamespace(landing=lambda t:int(t*25)),landings,info)
        self.assertEqual(self.ui.key.call_args_list,[call('DPAD_RIGHT'),call('DPAD_CENTER')])
        self.h.play.assert_not_called();self.assertEqual(landings,[105,100])
        self.assertEqual(info['stockStart'],'Restart')
        for changed in (screen('Play','Other item'),screen('Play trailer'),screen('Delete')):
            self.ui.key.reset_mock();self.lab.api.side_effect=[item];self.ui.tree.side_effect=[changed]
            with self.assertRaises(TransportLimit):self.s.seek_and_resume(4000,None,[],info)
            self.ui.key.assert_not_called()

    def test_no_seek_if_pause_lost_or_origin_already_at_target(self):
        self.lab.api.return_value=[dict(self.session,Id='exact')]
        for paused,error in [(False,'pause lost'),(True,'distinct readable origin')]:
            self.ui.paused.side_effect=[True,paused];self.h.shown_frame.return_value=105
            with self.assertRaisesRegex(TransportLimit,error):
                self.s.seek_and_resume(4000,SimpleNamespace(landing=lambda t:int(t*25)),[],{})
            self.assertFalse(any('POST' in c.args for c in self.lab.api.call_args_list))
            self.ui.action.assert_called_with('pause')

    def test_bounded_millisecond_extra_on_exact_playback_intent_only(self):
        with tempfile.TemporaryDirectory() as w:
            port=Playback(Mock(),Path(w),guest=False,family=True);port.qualify('armeabi-v7a');port._call=Mock(return_value=b'')
            uuid='aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa';args=['shell','am','start','-n',ACT,'-a',APP+'.PLAYBACK','--es','itemId',uuid,'--es','userId',uuid,'--es','serverId',uuid,'--el','position','5480']
            with self.assertRaises(LabError):port.run(*args)
            lab=SimpleNamespace(items={'test':'a'*32},r24_layout='test',item='a'*32,pointer='b'*32,viewer=uuid,server_ref=uuid,
                                r24_fixture={'sha256':'1'*64},r24_binding={'sha256':'2'*64,'itemId':uuid})
            with self.assertRaises(LabError):port.bind_fixture(lab)
            lab.r24_binding['sha256']='1'*64;port.bind_fixture(lab)
            port.run(*args);port._call.assert_called_once();port._call.reset_mock()
            for index in (9,12,15):
                changed=args[:];changed[index]=uuid.replace('a','c')
                with self.assertRaises(LabError):port.run(*changed)
                changed[6]='android.intent.action.VIEW'
                with self.assertRaises(LabError):port.run(*changed[:-3])
            for i,bad in [(16,'--es'),(17,'offset'),(18,'20001'),(18,'-1'),(18,'5480; echo'),(6,'android.intent.action.VIEW'),(9,'not-a-uuid')]:
                changed=args[:];changed[i]=bad
                with self.assertRaises(LabError):port.run(*changed)
            port._call.assert_not_called()

    def test_bookmark_must_change_and_match_a_real_stopped_frame(self):
        self.h.shown_frame.return_value=100;self.h.now.return_value=None;self.h.APP=APP
        mark=SimpleNamespace(kept_frames=[100],frame_time=lambda f:Fraction(4))
        for new in (0,39000000,80000000,40000000):
            self.lab.api.side_effect=[{'UserData':{'PlaybackPositionTicks':39000000}},[self.session],[self.session],{'UserData':{'PlaybackPositionTicks':new}}]
            info={}
            if new==40000000:self.assertEqual(self.s.bookmark(mark,info),new)
            else:
                with self.assertRaises(TransportLimit):self.s.bookmark(mark,info)
            self.assertEqual(info['pausedFrameBeforeStop'],100);self.assertFalse(any('POST' in c.args for c in self.lab.api.call_args_list))
