import unittest
from tv_r24 import resolution, verdict


class ExternalDolbyTap(unittest.TestCase):
    def test_measure_rebinds_after_reconcile_before_any_filtered_take(self):
        from pathlib import Path
        from tempfile import TemporaryDirectory
        from unittest.mock import Mock,patch
        from tv_r24 import measure
        with TemporaryDirectory() as work:
            lab=Mock(item='source',pointer='initial',r24_layout='mp4-h264-eac351',r24_anchor=0,
                     r24_binding={'durationMs':20000},r24_fixture={'audioSignature':'test'})
            lab.stub_register.return_value={'rows':[{'tuple':{}}]}
            tv=Mock(work=Path(work),combined=True,emulator=None);h=Mock();h.handoff.return_value=([0,0,0],)
            targets=[]
            def arm(item,binding,start,end):lab.pointer=f'pointer-{start}'
            lab.arm.side_effect=arm;tv.transport.bind_fixture.side_effect=lambda lab:targets.append(lab.pointer)
            def record(tv,lab,item,label,speed,info,*args,**kwargs):
                if item!=lab.item:self.assertEqual(targets[-1],item)
                info.update(audioRouteVerified=True,runtimeVerified=True,libmpvAudioCodecs=['eac3'])
                video=tv.work/'test.mp4';audio=tv.work/'test.pcm';video.write_bytes(b'x');audio.write_bytes(b'x')
                return video,audio
            h.record.side_effect=record;matrix=Mock(POSITIONS=[(5480,10520),(1000,1960)])
            with patch('tv_dolby_control.read',return_value=(b'',b'',{'discardedBeforeOrigin':0})), \
                 patch('tv_r24.picture',side_effect=lambda *a,**k:dict(distinct=1,controlComplete=False,captured=1,samples=[0],first=0,last=0)), \
                 patch('tv_r24.StockTransport') as stock:
                stock.return_value.bookmark.return_value=10000000
                measure(h,tv,lab,Mock(),{},matrix)
            self.assertEqual(targets,['pointer-5480','pointer-1000'])

    def test_positive_before_an_interruption_is_a_failure_not_an_unmeasured_negative(self):
        partial={'positions':[{'clear':False,'takes':{'cut':{'markedPictures':1}}}]}
        self.assertEqual(verdict(partial,'audio capture failed')[0],'FAIL')
        self.assertEqual(verdict({},'no calibrated capture')[0],'not-measured')
        self.assertEqual(verdict({'admitted':True,'positions':[]},None)[0],'not-measured')

    def test_sampling_must_resolve_one_display_refresh_not_just_one_movie_frame(self):
        info={'presentationTiming':{'layers':[{'periodNs':16666667,'presentCount':100}]}}
        self.assertTrue(resolution({'fullCaptureMaxGapMs':16.1},info))
        self.assertFalse(resolution({'fullCaptureMaxGapMs':17.1},info))
        self.assertFalse(resolution({'fullCaptureMaxGapMs':8,'interiorUnreadable':1},info))
        self.assertFalse(resolution({'fullCaptureMaxGapMs':8},{}))
