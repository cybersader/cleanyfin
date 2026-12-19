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
            def record(tv,lab,item,label,speed,info,begin,**kwargs):
                if item!=lab.item:self.assertEqual(targets[-1],item)
                if kwargs['paused_seek']:
                    self.assertIs(begin(),False)
                    self.assertEqual(stock.return_value.seek_and_resume.call_args.args[-1]['limit'],'paused seek failed')
                info.update(audioRouteVerified=True,runtimeVerified=True,libmpvAudioCodecs=['eac3'])
                video=tv.work/'test.mp4';audio=tv.work/'test.pcm';video.write_bytes(b'x');audio.write_bytes(b'x')
                return video,audio
            h.record.side_effect=record;matrix=Mock(POSITIONS=[(5480,10520),(1000,1960)])
            with patch('tv_dolby_control.read',return_value=(b'',b'',{'discardedBeforeOrigin':0})), \
                 patch('tv_r24.picture',side_effect=lambda *a,**k:dict(distinct=1,controlComplete=False,captured=1,samples=[0],first=0,last=0)), \
                 patch('tv_r24.StockTransport') as stock:
                from tv_stock_transport import TransportLimit
                stock.return_value.bookmark.return_value=10000000
                stock.return_value.seek_and_resume.side_effect=TransportLimit('paused seek failed')
                measure(h,tv,lab,Mock(),{},matrix)
                self.assertEqual(stock.return_value.seek_and_resume.call_count,2)
                self.assertEqual(tv.adb.call_count,h.record.call_count)
                for call in tv.adb.call_args_list:self.assertEqual(call.args,('shell','am','force-stop',h.APP))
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


class WirelessGate(unittest.TestCase):
    def test_transport_limit_unwinds_capture_without_polling_or_postroll(self):
        from types import SimpleNamespace
        from unittest.mock import Mock,patch
        from test_tv_safety import h
        tv=Mock();closed=Mock();info={}
        def capture(stack,*args,**kwargs):
            stack.callback(closed)
            return None,None
        tv.begin_capture.side_effect=capture
        tv.alive.side_effect=AssertionError('must not wait for EOF while paused')
        with patch.object(h.time,'sleep') as sleep:
            h.record(tv,SimpleNamespace(pointer='p',r24_duration=15),'p','take',1,info,
                     begin=lambda:False,display=False,paused_seek=True)
        self.assertEqual(info['endSignal'],'transport limit');self.assertNotIn('captureDeadline',info)
        sleep.assert_not_called();closed.assert_called_once();tv.alive.assert_not_called()

    def test_independent_verified_materials_keep_whole_attempts_and_stop_at_two(self):
        from copy import deepcopy
        from tv_r24 import attempts
        for picture_first in (True,False):
            original=[];result={}
            def capture(row):
                n=row['attempt'];picture=(n==1)==picture_first
                row.update(verified=True,markedPictures=0,pictureCoverageComplete=picture,
                           missingKeptPictures=int(not picture),soundAccepted=not picture,
                           sound=dict(markedSoundDetections=0,unidentifiedBlocks=int(picture),
                                      traceDeltaZlibLR=[n],clear=not picture),
                           runtime={'take':n},seams={'take':n},clear=False,retryable=True)
                original.append(deepcopy(row))
            attempts(result,capture,True)
            self.assertTrue(result['clear']);self.assertFalse(result['retryable'])
            self.assertEqual(len(original),2);self.assertEqual(result['attempts'],original)
            p,s=(1,2) if picture_first else (2,1)
            self.assertEqual((result['pictureClearedAttempt'],result['soundClearedAttempt']),(p,s))
            self.assertEqual(result['sound'],original[s-1]['sound']);self.assertTrue(result['verified'])
            self.assertTrue(result['pictureCoverageComplete']);self.assertEqual(result['missingKeptPictures'],0)
            result['sound']['traceDeltaZlibLR'].append(99)
            self.assertEqual(result['attempts'],original)

    def test_unverified_attempt_cannot_supply_a_missing_material(self):
        from tv_r24 import attempts
        result={}
        def capture(row):
            n=row['attempt']
            row.update(verified=n!=1,markedPictures=0,pictureCoverageComplete=n==1,
                       soundAccepted=n>1,sound=dict(markedSoundDetections=0),clear=False,retryable=True)
        attempts(result,capture,True)
        self.assertEqual(len(result['attempts']),3);self.assertFalse(result['clear'])
        self.assertNotIn('pictureClearedAttempt',result);self.assertEqual(result['soundClearedAttempt'],2)

    def test_marked_retry_vetoes_either_earlier_clear_immediately(self):
        from tv_r24 import attempts,all_hits
        for picture_first in (True,False):
            for leak in ('picture','sound'):
                result={}
                def capture(row):
                    second=row['attempt']==2
                    row.update(verified=True,markedPictures=int(second and leak=='picture'),
                               pictureCoverageComplete=picture_first!=second,soundAccepted=picture_first==second,
                               sound=dict(markedSoundDetections=int(second and leak=='sound')),
                               clear=False,retryable=True)
                attempts(result,capture,True)
                self.assertEqual(len(result['attempts']),2);self.assertFalse(result['clear'])
                self.assertNotIn('pictureClearedAttempt',result);self.assertNotIn('soundClearedAttempt',result)
                obs={'positions':[{'takes':{'straight':result}}]}
                self.assertEqual(all_hits(obs),(1,0) if leak=='picture' else (0,1))
                self.assertEqual(verdict(obs,None)[0],'FAIL')

    def test_controls_keep_whole_attempts_and_return_the_calibrated_pcm(self):
        from copy import deepcopy
        from tv_r24 import attempts
        for p,s in ((1,2),(4,1),(1,1)):
            original=[];result={}
            def capture(row):
                n=row['attempt']
                row.update(tapVerified=True,markedPictures=0,coverageComplete=n==p,complete=n==p,
                           pictureCount=500 if n==p else 499,vfrResolved=n==p,soundCalibrated=n==s,
                           soundControl=dict(markedSoundDetections=0,traceDeltaZlibLR=[n]),
                           clear=p==s==n,retryable=not p==s==n)
                original.append(deepcopy(row))
                return bytes([n])
            self.assertEqual(attempts(result,capture,True),bytes([s]))
            self.assertTrue(result['clear']);self.assertFalse(result['retryable'])
            self.assertEqual(len(original),max(p,s));self.assertEqual(result['attempts'],original)
            self.assertEqual((result['pictureClearedAttempt'],result['soundClearedAttempt']),(p,s))
            for key in ('coverageComplete','complete','pictureCount','vfrResolved'):
                self.assertEqual(result[key],original[p-1][key])
            self.assertTrue(result['soundCalibrated']);self.assertEqual(result['soundControl'],original[s-1]['soundControl'])
            result['soundControl']['traceDeltaZlibLR'].append(99)
            self.assertEqual(result['attempts'],original)

    def test_control_retries_are_bounded_and_never_clear_over_a_hit(self):
        from tv_r24 import attempts
        for wireless,hit,expected in ((True,False,4),(True,True,2),(False,False,1)):
            result={}
            def capture(row):
                detected=hit and row['attempt']==2
                row.update(tapVerified=True,markedPictures=0,coverageComplete=row['attempt']==1,
                           soundCalibrated=detected,soundControl=dict(markedSoundDetections=int(detected)),
                           clear=False,retryable=True)
            attempts(result,capture,wireless)
            self.assertEqual(len(result['attempts']),expected);self.assertFalse(result['clear'])
            if hit:self.assertEqual(verdict({'controls':{'positive':result}},None)[0],'FAIL')
            if not wireless:self.assertNotIn('pictureClearedAttempt',result)

    def test_seek_requires_only_the_landed_segment(self):
        from fractions import Fraction
        from format_measure import Mark
        from tv_r24 import picture_coverage
        from tv_score import frame_summary
        mark=Mark(dict(videoAnchorMs=0,durationMs=20000),5480,10520)
        landing=mark.landing(Fraction(5480,1000));self.assertEqual(landing,263)
        ids=[0,1,268,*range(263,500)];pic=frame_summary(ids)
        def check(frames,landings):return picture_coverage(pic,set(frames),mark,landing,landings)
        self.assertEqual(check(ids,[268,263]),(0,True))
        self.assertEqual(check(set(ids)-{300},[268,263]),(1,False))
        self.assertEqual(check(ids,[268]),(0,False))
        self.assertEqual(check(ids,[268,264]),(0,False))
        pic['last']=498;self.assertEqual(check(ids,[268,263]),(0,False))

    def test_bounded_retries_keep_every_attempt_and_never_retry_a_hit(self):
        from tv_r24 import attempts,material_claims
        for key in ('sound','soundControl'):
            for leak in ('none','picture','sound','exhausted','no-counter'):
                def capture(row):
                    i=row['attempt'];bad=i<3 or leak=='exhausted'
                    sound=dict(markedSoundDetections=int(i==2 and leak=='sound'),
                               unidentifiedBlocks=int(i==1),maxKeptResidualLSB=2 if i==2 else .7)
                    if leak=='no-counter':sound['markedSoundDetections']=None
                    row.update(markedPictures=int(i==2 and leak=='picture'),clear=not bad,
                               retryable=bad,missingKeptPictures=int(i==2),**{key:sound})
                result={};attempts(result,capture,True)
                self.assertEqual(len(result['attempts']),{'picture':2,'sound':2,'no-counter':1}.get(leak,3))
                self.assertEqual(result['clear'],leak=='none')
                self.assertEqual(result['attempts'][0][key]['unidentifiedBlocks'],1)
                if leak in ('picture','sound'):
                    # Even a forged last result cannot erase a prior detection.
                    result['markedPictures']=0;result[key]=dict(markedSoundDetections=0)
                    obs={'positions':[{'takes':{'straight':result}}]}
                    self.assertEqual(verdict(obs,'stopped')[0],'FAIL')
                    self.assertEqual(material_claims(obs,None)['marked '+leak][0],'FAIL')
            leak='none';result={};attempts(result,capture,False);self.assertEqual(len(result['attempts']),1)

    def test_interruption_does_not_hide_a_retry_hit(self):
        from tv_r24 import attempts
        receipt={}
        def capture(row):
            row.update(markedPictures=0,sound=dict(markedSoundDetections=0),retryable=True,clear=False)
            if row['attempt']==2:
                row['markedPictures']=1
                raise RuntimeError('interrupted while scoring audio')
        with self.assertRaises(RuntimeError):attempts(receipt,capture,True)
        self.assertEqual(len(receipt['attempts']),2)
        obs={'positions':[{'takes':{'straight':receipt}}]}
        self.assertEqual(verdict(obs,'interrupted')[0],'FAIL')

    def test_control_route_change_or_unverified_tap_stops_before_combining(self):
        for fault,message in (('route','route changed'),('tap','did not verify')):
            obs={};counts={}
            with self.assertRaisesRegex(ValueError,message):self._wireless_sweep(obs,counts,fault)
            self.assertEqual(counts,{'positive':2});self.assertFalse(obs['positions'])
            control=obs['controls']['positive'];self.assertFalse(control['clear'])
            self.assertEqual(len(control['attempts']),2);self.assertNotIn('soundClearedAttempt',control)
            self.assertEqual(control['attempts'][1]['tapVerified'],fault!='tap')

    def _wireless_sweep(self,obs,counts,fault=None,*,profile='full'):
        from fractions import Fraction
        from pathlib import Path
        from tempfile import TemporaryDirectory
        from unittest.mock import Mock,patch
        from format_measure import Mark
        from test_tv_safety import h
        from tv_score import frame_summary
        from tv_sound import VERSION
        from tv_r24 import measure
        matrix=h.module('format-matrix')
        with TemporaryDirectory() as work:
            lab=Mock(item='source',pointer='filtered',r24_layout='mp4-h264-eac351',r24_anchor=0,
                     r24_binding={'durationMs':20000},r24_fixture={'audioSignature':VERSION})
            lab.stub_register.return_value={'rows':[{'tuple':{}}]}
            tv=Mock(work=Path(work),combined=True,emulator=None);host=Mock()
            host.picture_calibrated=h.picture_calibrated;host.handoff.return_value=([0,0,0],)
            def arm(item,binding,a,b):lab.mark=Mark(dict(videoAnchorMs=0,durationMs=20000),a,b)
            lab.arm.side_effect=arm
            def start(ms,info):lab.first=lab.mark.landing(Fraction(ms,1000))
            def seek(target,mark,landings,info):
                start(target,info);lab.other=mark.landing(Fraction(target+200,1000)) or mark.landing(Fraction(target-200,1000))
                landings.extend([lab.other,lab.first])
            def record(tv,lab,item,label,speed,info,begin,**opts):
                if opts['paused_seek']:
                    self.assertEqual(stock.return_value.warm_remote.call_count,
                                     stock.return_value.seek_and_resume.call_count+1)
                control=item==lab.item
                if not control:
                    lab.first=lab.mark.kept_frames[0]
                    if begin:begin()
                frames=list(range(500)) if control else [n for n in lab.mark.kept_frames if n>=lab.first]
                if opts['paused_seek']:frames=[lab.mark.kept_frames[0],lab.other]+frames
                counts[label]=counts.get(label,0)+1
                if label=='positive' and counts[label]==2 or label=='held-out' and counts[label]<4:frames.pop(33)
                if not control and counts[label]==1:frames.pop()
                lab.ids=frames;lab.label=label
                info.update(audioRouteVerified=True,runtimeVerified=True,libmpvAudioCodecs=['eac3'],
                            transferComplete=True,freshProjectionCallback=True,libmpvEof=True,
                            speed=1,fixtureDurationS=20,presentationTiming=dict(failedPolls=0,
                            layers=[dict(periodNs=16683333,presentCount=len(frames),possibleLostRing=False)]))
                if label=='positive' and counts[label]==2:
                    if fault=='route':info['libmpvAO']='changed'
                    if fault=='tap':info['audioRouteVerified']=False
                video=tv.work/'test.mp4';audio=tv.work/'test.pcm';video.write_bytes(b'x')
                audio.write_bytes(counts[label].to_bytes(4,'little'))
                return video,audio
            host.record.side_effect=record
            def picture(*args,**kw):
                return dict(frame_summary(lab.ids),samples=lab.ids,witnessSpanS=19.96,fullCaptureMaxGapMs=900)
            def score(raw,mark=None,start=0,**opts):
                self.assertEqual(opts['eof_slack'],192)
                if opts.get('seek'):
                    self.assertEqual(start,round(lab.mark.frame_time(lab.first)*48000))
                    self.assertEqual(opts['start_slack'],1536)
                short=mark and mark[1]-mark[0]<480
                glitch=(lab.label=='positive' and counts['positive']==1 or
                        lab.label=='held-out' and counts['held-out']>1 or
                        lab.label=='r24-take' and counts['r24-take']==2)
                return dict(markedSoundDetections=0,unidentifiedBlocks=int(glitch),continuousCoverage=not glitch,
                            traceDeltaZlibLR=[raw.hex()],maxKeptResidualLSB=1.,residualWithinLSB=True,clear=not (short or glitch),
                            outcome='unmeasured' if short or glitch else 'pass',reason='mark below resolution' if short else '')
            def challenge(witness,controls,mark):
                for label,n in (('positive',2),('held-out',1)):
                    raw,control=controls[label]
                    self.assertEqual(raw,n.to_bytes(4,'little'))
                    self.assertEqual(control['soundControl']['traceDeltaZlibLR'],[raw.hex()])
                return {'passed':mark[1]-mark[0]>=480}
            with patch('tv_dolby_control.read',return_value=(b'',b'',{'discardedBeforeOrigin':0})), \
                 patch('tv_dolby_control.playback_mix_reference',return_value=(None,'hash')), \
                 patch('tv_sound.Witness') as witness, patch('tv_r24.StockTransport') as stock, \
                 patch('tv_sound.route_challenge',side_effect=challenge), \
                 patch('tv_r24.picture',side_effect=picture),patch('tv_marked.seam_observation',return_value={}):
                stock.return_value.bookmark.return_value=10000000
                stock.return_value.resume.side_effect=lambda info:start(1000,info)
                stock.return_value.start_at.side_effect=start;stock.return_value.seek_and_resume.side_effect=seek
                witness.return_value.score.side_effect=score
                measure(host,tv,lab,Mock(),obs,matrix,profile=profile)

    def test_full_wireless_sweep_with_real_matrix_and_mock_taps(self):
        from unittest.mock import patch
        from tv_r24 import material_claims,SOUND_SCOPE
        obs={};counts={};self._wireless_sweep(obs,counts)
        self.assertEqual((counts['positive'],counts['held-out']),(2,4))
        for label,p,s in (('positive',1,2),('held-out',4,1)):
            control=obs['controls'][label]
            self.assertEqual((control['pictureClearedAttempt'],control['soundClearedAttempt']),(p,s))
            self.assertTrue(control['clear'] and control['coverageComplete'] and control['soundCalibrated'])
            self.assertEqual(len(control['attempts']),max(p,s))
            self.assertFalse(any(row['clear'] for row in control['attempts']))
        straight=obs['positions'][0]['takes']['straight']
        self.assertEqual(len(straight['attempts']),2)
        self.assertEqual((straight['pictureClearedAttempt'],straight['soundClearedAttempt']),(2,1))
        self.assertEqual(straight['attempts'][1]['sound']['unidentifiedBlocks'],1)
        self.assertEqual(straight['sound']['unidentifiedBlocks'],0)
        self.assertTrue(obs['admitted']);self.assertEqual(verdict(obs,None)[0],'PASS')
        self.assertIn(SOUND_SCOPE,verdict(obs,None)[1]);self.assertIn('not physical HDMI',verdict(obs,None)[1])
        self.assertEqual(material_claims(obs,None)['marked sound'],('PASS',SOUND_SCOPE))
        short=[p for p in obs['positions'] if not p['soundEligible']];self.assertEqual(len(short),2)
        s=short[0]['takes']['straight']['sound'];self.assertFalse(s['clear'])
        for name,value in (('unidentifiedBlocks',1),('continuousCoverage',False),('maxKeptResidualLSB',1.01),('clear',True)):
            with patch.dict(s,{name:value}):self.assertEqual(verdict(obs,None)[0],'not-measured')
        long=obs['positions'][0]
        with patch.dict(long['soundRouteChallenge'],passed=False):self.assertEqual(verdict(obs,None)[0],'not-measured')
        with patch.dict(long['takes']['straight']['sound'],clear=False,outcome='unmeasured'):
            self.assertEqual(verdict(obs,None)[0],'not-measured')
        with patch.dict(s,markedSoundDetections=1):self.assertEqual(verdict(obs,None)[0],'FAIL')

    def test_representative_wireless_profile_runs_four_marks_four_modes_strict_zero_leak(self):
        from unittest.mock import patch
        from tv_r24 import REPRESENTATIVE_POSITIONS, REPRESENTATIVE_SOUND_SCOPE, material_claims
        obs={};counts={};self._wireless_sweep(obs,counts,profile='representative')
        self.assertEqual(obs['profile'],'representative')
        self.assertEqual(len(obs['positions']),len(REPRESENTATIVE_POSITIONS))
        self.assertEqual([len(p['plannedTakes']) for p in obs['positions']],[4,4,4,4])
        self.assertTrue(obs['admitted']);self.assertEqual(verdict(obs,None)[0],'PASS')
        self.assertIn('4/4 representative TV marks',verdict(obs,None)[1])
        self.assertEqual(material_claims(obs,None)['marked sound'],('PASS',REPRESENTATIVE_SOUND_SCOPE))
        take=obs['positions'][0]['takes']['straight']
        with patch.dict(take,markedPictures=1):self.assertEqual(verdict(obs,None)[0],'FAIL')
        with patch.dict(take['sound'],markedSoundDetections=1):self.assertEqual(verdict(obs,None)[0],'FAIL')
        with patch.dict(obs,positions=obs['positions'][:3]):self.assertEqual(verdict(obs,None)[0],'not-measured')
