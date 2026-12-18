"""Synthetic only: detector preconditions, independent seam measurements and capture authority."""
import tempfile
import unittest
from pathlib import Path
from unittest.mock import Mock
from types import SimpleNamespace
import numpy as np
from adb_lab import LabError
from adb_lab_playback import Playback
from tv_marked import marked_audio,seam_observation
from tv_combined import CombinedCapture
from tv_internal import Paths

class CombinedTests(unittest.TestCase):
    def test_profile_once_but_each_take_requires_its_own_consent_and_empty_path(self):
        with tempfile.TemporaryDirectory() as work:
            cap=CombinedCapture(Paths('a'*24));cap.verify_missing=Mock();cap.start_consent=Mock()
            tv=Mock(work=Path(work),agent_consent=True);ui=tv.family.ui
            ui.lab_name='Lab';ui.lab_user='one';ui.focus_profile.return_value=('Lab','one')
            tv.transport.projection.return_value=b'ready 123 48000 2 2 0 0 0'
            h=Mock();h.eventually.side_effect=lambda fn,*args:fn()
            def begin(**info):
                cap.begin(h,tv,Mock(),'take',25,info,sound=True,display=True)
                self.assertTrue(info['freshProjectionCallback'])
            begin();begin();begin(labItemReady=True)
            ui.focus_profile.assert_called_once_with();ui.select_user.assert_called_once_with('Lab','one')
            ui.servers_page.assert_not_called();ui.select_known_profile.assert_not_called();ui.reopen_lab_home.assert_called_once_with()
            self.assertEqual(cap.verify_missing.call_count,3);cap.verify_missing.assert_called_with(tv,cap.paths.video)
            self.assertEqual(cap.start_consent.call_count,3);self.assertEqual(tv.transport.projection.call_count,3)
            ui.lab_user='different'
            with self.assertRaises(ValueError):begin(labItemReady=True)
            self.assertEqual(cap.start_consent.call_count,3)

    def test_wrong_profile_never_arms_or_caches_capture(self):
        cap=CombinedCapture(Paths('a'*24));cap.start_consent=Mock()
        tv=Mock();ui=tv.family.ui;ui.lab_name='Lab';ui.lab_user='one';ui.focus_profile.return_value=('Household','one')
        for _ in range(2):
            with self.assertRaises(ValueError):cap.begin(Mock(),tv,Mock(),'take',25,{},sound=True,display=True)
        self.assertEqual(ui.focus_profile.call_count,2);ui.select_user.assert_not_called();cap.start_consent.assert_not_called()

    def test_actual_detector_refuses_without_packets(self):
        for raw,reason in ((b'','empty audio'),(b'\1'*8192,'no AO packet trace')):
            row=marked_audio(raw);self.assertFalse(row['clear']);self.assertEqual(row['reason'],reason)
            self.assertNotIn('markedSoundDetections',row)

    def test_two_uncut_controls_before_local_seam_level_evidence(self):
        x=np.random.default_rng(73).integers(-10000,10000,(24000,2),dtype='int16');raw=x.tobytes();mark=SimpleNamespace(a=6500,b=14500)
        cut=np.vstack([x[:mark.a],np.zeros((130,2),'int16'),x[mark.b:]]).tobytes();controls=[bytes(4096)+raw,raw+bytes(4096)]
        obs=seam_observation(raw,controls,cut,mark,0,'straight');self.assertEqual(obs['cutLandmarkGapFrames'],130)
        self.assertEqual(obs['cutWindow']['longestQuietFrames'],130);self.assertIn('unmeasured',obs['sync'])
        self.assertNotIn('cutWindow',seam_observation(raw,[raw,b''],cut,mark,0,'straight'))
        self.assertNotIn('cutWindow',seam_observation(raw,controls,cut,mark,0,'seek-resume'))

    def test_helper_is_fresh_no_replace_and_never_bypasses_stock_consent(self):
        import hashlib
        with tempfile.TemporaryDirectory() as tmp:
            p=Playback(Mock(),Path(tmp),guest=False,family=True);p.qualify('armeabi-v7a');apk=Path(tmp)/'input/input.apk';apk.parent.mkdir();apk.write_bytes(b'synthetic');sha=hashlib.sha256(apk.read_bytes()).hexdigest()
            p._call=Mock(return_value=b'package:android\npackage:org.cleanyfin.fixture');
            with self.assertRaises(LabError):p.install_capture_helper(apk,sha)
            self.assertEqual(p._call.call_count,1)
            p._call=Mock(side_effect=[b'package:android',b'Success']);p.install_capture_helper(apk,sha)
            self.assertEqual(p._call.call_args.args[0],('install','--no-streaming','/payload.apk'))
            p._call=Mock()
            for op in ('allow','default','policy'):
                with self.assertRaises(LabError):p.projection(op)
            p._call.assert_not_called();p.projection('start');self.assertEqual(p._call.call_args.args[0][-2:],('-a','stereo'))
            with self.assertRaises(LabError):p.run('uninstall','com.github.damontecres.wholphin')
