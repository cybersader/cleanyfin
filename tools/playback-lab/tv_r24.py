"""R24 on a real Wholphin presentation tap. Never transfer desktop or recorded-file evidence.

Use the ordinary synthetic format lab to establish the edition, the server clock and the diagnostic
v1 measurement grant. The stock app must still request that grant and the ticketed source itself.
HDMI/monitor PCM is downstream of downmix, volume, resampling and possible dither. Do not assume a
unit-gain, clock-stable tap: a known uncut positive and its independent repetition must establish it.
"""
from copy import deepcopy
from datetime import datetime, timezone
from fractions import Fraction
import json
from tv_stock_transport import StockTransport,TransportLimit


import format_fixtures as ff
import format_measure as fm
from tv_score import picture, frame_summary, picture_vfr_resolved

LAYOUTS = ('mp4-h264-eac351', 'mkv-h264-ac351', 'mkv-h264-eac351')


def make_lab(matrix, directory, line, layout, tv, origin):
    mode = 'Dolby cons_noisegen 1, ' + tv.device_mode()
    if len(mode) > 256:
        raise ValueError('exact Dolby device mode exceeds the register limit')
    class WholphinLab(matrix.FormatLab):
        def enroll_evidence(self, uid):
            self.put(self.data/'profiles'/uid/'evidence-device.txt', f'{tv.app_digest}\n{mode}\n'.encode())

        def stub_register(self):
            return json.loads(self.register_path.read_text())

    fixtures=directory/'movies'; fixtures.mkdir()
    signature = ('tone' if getattr(tv,'projection_control',False) else
                 'tv-spread-v1' if getattr(tv,'combined',False) else 'timecode')
    facts=ff.generate(fixtures,layout,signature=signature)
    if getattr(tv,'projection_control',False):
        from tv_channel_control import generate
        generate(fixtures,ff.LAYOUTS[layout]['audio'][0][0])
    lab=WholphinLab(directory/'server', line, fixtures, [layout], (tv.app_digest, '1.1.2'))
    lab.client='Wholphin'; lab.work.mkdir(); lab.public_origin=origin
    lab.version=tv.family.target.version if getattr(tv,'family',None) else lab.wholphin['tuple']['appVersion']
    lab.r24_layout=layout; lab.r24_fixture=facts; lab.r24_mode=mode
    return lab


def prepare(lab, matrix, tv, wait):
    lab.prepare(); name=lab.r24_layout; item=lab.items[name]; spec=ff.LAYOUTS[name]
    binding=wait(lambda:(lab.detail(item) or {}).get('binding'), 120, 'Dolby edition not verified')
    streams=lab.api('/Items/'+item+'/PlaybackInfo',user=lab.admin)['MediaSources'][0]
    source,_=matrix.describe_source(streams['Container'],streams['MediaStreams'],binding['tracks'],binding['durationMs'])
    row=dict(tuple=lab.tuple_for(source,spec),actions=['cut'],controls=[], evidenceRef='tools/playback-lab/tv_r24.py',
             date=datetime.now(timezone.utc).strftime('%Y-%m-%d'),status='experimental',
             observation='Synthetic lab enrollment for measurement only; not evidence of test admission.',
             results={k:dict(outcome='not-measured',limit='Awaiting the actual TV presentation.') for k in
                      ('markedPicture','markedSound','keptPictureAtJoin','keptSoundAtJoin')})
    row['tuple'].update(appId=lab.client,appVersion=lab.version,deviceMode=lab.r24_mode,appBuild=tv.app_digest)
    lab.put(lab.register_path,json.dumps(dict(registerVersion=1,rows=[row])).encode())
    lab.cfg.update(LabSourceSha256=binding['sha256'],LabOrigin=lab.public_origin);lab.update()
    assert binding['sha256']==lab.r24_fixture['sha256']
    lab.r24_binding=binding; lab.r24_anchor=next(t['anchorSourceMs'] for t in binding['tracks'] if t['kind']=='video')
    lab.arm(item,binding,lab.r24_anchor+5480,lab.r24_anchor+10520)


def resolution(pic,info):
    # A frame that flashes for one display refresh may be shorter than a 25 fps movie frame.
    # Do not certify absence from the original's frame period or a nominal recorder rate.
    timing=info.get('presentationTiming',{})
    if timing.get('incomplete') or timing.get('failedPolls'):return False
    layers=timing.get('layers',[])
    periods=[l['periodNs']/1e6 for l in layers if l.get('periodNs',0)>0 and l.get('presentCount',0)>1]
    return bool(periods and not any(l.get('possibleLostRing') for l in layers) and
                pic.get('fullCaptureMaxGapMs',float('inf')) < min(periods) and not pic.get('interiorUnreadable'))


PICTURE_TAP = 'Android compositor VFR screenrecord + SurfaceFlinger --latency, not physical HDMI'
SOUND_SCOPE = '22/22 marks >= 10 ms clear at 10 ms floor; 2 sub-10 ms marks below R26 floor'
REPRESENTATIVE_POSITIONS = (
    (5480, 10520),   # mid-GOP and mid-E-AC-3-packet cut
    (6000, 12000),   # keyframe-aligned cut (both edges on keyframes)
    (0, 1000),       # start-of-file cut (cold start into a mark)
    (18000, 10**9),  # end-of-file cut (EOF drain / tail stop)
)
REPRESENTATIVE_SOUND_SCOPE = '4/4 representative marks clear at 10 ms floor (24-mark EDL sweep on desktop mpv)'
EOF_SLACK = 192       # 4 ms of digital-zero drain, never at a cut
START_SLACK = 1536    # one E-AC-3 packet at the expected kept landing


def sound_ok(sound,eligible):
    accounted=(sound.get('markedSoundDetections')==0 and sound.get('unidentifiedBlocks')==0 and
               sound.get('continuousCoverage') is True and sound.get('residualWithinLSB') is True and
               sound.get('maxKeptResidualLSB',float('inf'))<=1.)
    if eligible:return accounted and sound.get('clear') is True and sound.get('outcome')=='pass'
    return (accounted and sound.get('clear') is False and sound.get('outcome')=='unmeasured' and
            sound.get('reason')=='mark below resolution')


def hits(row):
    sound=row.get('sound',row.get('soundControl',{}))
    return row.get('markedPictures',0),sound.get('markedSoundDetections') or 0


def all_hits(obs):
    rows=list(obs.get('controls',{}).values())+[t for p in obs.get('positions',[]) for t in p['takes'].values()]
    # The summary may select different attempts for picture and sound. Never
    # erase an earlier hit, even in an interrupted or inconsistent receipt.
    pictures=sounds=0
    for row in rows:
        final_picture,final_sound=hits(row)
        history=[hits(r) for r in row.get('attempts',[])]
        pictures+=max(final_picture,sum(p for p,_ in history))
        sounds+=max(final_sound,sum(s for _,s in history))
    return pictures,sounds


def attempts(receipt,capture,wireless):
    """Keep every result, including the last one if the next capture raises."""
    history=receipt['attempts']=[]
    picture_pass=sound_pass=sound_raw=None
    while True:
        row={'attempt':len(history)+1};history.append(row)
        raw=capture(row)
        receipt.clear();receipt.update(deepcopy(row),attempts=history)
        if any(hits(row)):
            receipt.update(clear=False,retryable=False)
            break
        sound=row.get('sound',row.get('soundControl',{}))
        if row.get('markedPictures')!=0 or sound.get('markedSoundDetections')!=0:
            receipt['retryable']=False
            break
        # Independent R27 taps: keep whole witnesses within one control or
        # filtered mark/mode. Never separate a control's trace from its PCM.
        control=wireless and 'soundCalibrated' in row
        if control:
            # control_attempt checks the baseline route before scoring. A
            # non-retryable miss (e.g. failed transfer) cannot supply picture.
            if not row.get('tapVerified') or not (row['clear'] or row['retryable']):
                receipt.update(clear=False,retryable=False)
                break
            picture_key,sound_key,score_key='coverageComplete','soundCalibrated','soundControl'
        elif wireless and row.get('verified') and 'soundAccepted' in row:
            picture_key,sound_key,score_key='pictureCoverageComplete','soundAccepted','sound'
        else:
            picture_key=None
        if picture_key:
            if row[picture_key] and picture_pass is None:picture_pass=row
            if row[sound_key] and sound_pass is None:sound_pass,sound_raw=row,raw
            if picture_pass:
                receipt.update(deepcopy(picture_pass),pictureClearedAttempt=picture_pass['attempt'])
            if sound_pass:
                receipt.update({score_key:deepcopy(sound_pass[score_key]),sound_key:True},
                               soundClearedAttempt=sound_pass['attempt'])
            if picture_pass and sound_pass:
                receipt.update(clear=True,retryable=False)
                return sound_raw if control else raw
        limit=4 if control else 3 if wireless else 1
        if len(history)>=limit or row.get('clear') or not row.get('retryable'):break
    return raw


def picture_coverage(pic,present,mark,first,landings=None):
    required={f for f in mark.kept_frames if first is not None and f>=first}
    missing=len(required-present)
    landed=(pic['first']==first if landings is None else
            len(landings)==2 and landings[-1]==first and pic['first'] in (mark.kept_frames[0],first))
    return missing,bool(required and not missing and landed and pic['last']==mark.kept_frames[-1])


def position_results(pos):
    takes=pos['takes']; eligible=pos.get('soundEligible')
    if not isinstance(eligible,bool):return False,False
    if not pos.get('plannedTakes') or set(takes)!=set(pos['plannedTakes']):return False,False
    picture_ok=all(t.get('verified') and t.get('pictureCoverageComplete') and t.get('markedPictures')==0
                   for t in takes.values())
    audio_ok=((not eligible or pos.get('soundRouteChallenge',{}).get('passed') is True) and
              all(t.get('verified') and sound_ok(t.get('sound',{}),eligible) for t in takes.values()))
    return picture_ok,audio_ok


def material_claims(obs,blocker):
    """Report both materials even after interruption or a safety-only run."""
    positions=obs.get('positions',[]); wireless=obs.get('gate')=='R27'
    rep=obs.get('profile')=='representative'
    target_count=len(REPRESENTATIVE_POSITIONS) if rep else 24
    complete=bool(not blocker and len(positions)==target_count and len({p.get('mark') for p in positions})==target_count)
    if wireless:
        below={p.get('mark') for p in positions if p.get('soundEligible') is False}
        complete=complete and (below==set() if rep else below=={'[4000, 4001) ms','[12345, 12346) ms'})
        results=[position_results(p) for p in positions]
    else:
        results=[]
        for pos in positions:
            takes=pos['takes']; planned=pos.get('plannedTakes')
            complete=complete and bool(planned and set(planned)==set(takes))
            results.append((all(t.get('pictureCoverageComplete') and t.get('verified') for t in takes.values()),
                            all(t.get('sound',{}).get('clear') for t in takes.values())))
    pictures,sounds=all_hits(obs)
    def claim(failed,index,reason):
        if failed:return ('FAIL',f'{failed} positive windows/IDs across attempts')
        clear=sum(bool(r[index]) for r in results)
        if complete and clear==target_count:return ('PASS',reason)
        return ('not-measured',f'{clear}/{target_count} positions clear; no admission')
    pic_status,reason=claim(pictures,0,'all scheduled takes resolved')
    sound_pass=(REPRESENTATIVE_SOUND_SCOPE if rep else SOUND_SCOPE) if wireless else 'all scheduled takes clear at stated capture resolution'
    return {'marked sound':claim(sounds,1,sound_pass),
            'marked picture':(pic_status,reason+('; '+PICTURE_TAP if wireless else ''))}


def verdict(observations, blocker):
    pictures,sounds=all_hits(observations)
    if pictures or sounds:
        return 'FAIL',f'Observed marked picture IDs: {pictures}; marked sound detections: {sounds}. No admission.'
    positions=observations.get('positions',[]);count=sum(bool(p.get('clear')) for p in positions)
    rep=observations.get('profile')=='representative'
    target_count=len(REPRESENTATIVE_POSITIONS) if rep else 24
    claims=material_claims(observations,blocker)
    if observations.get('admitted') and count==target_count and all(c[0]=='PASS' for c in claims.values()):
        scope=(f'{target_count}/{target_count} representative TV marks on this tuple only; ' if rep
               else '24/24 positions on this tuple only; ')
        return 'PASS',scope+claims['marked picture'][1]+'; '+claims['marked sound'][1]
    return 'not-measured',blocker or f'{count}/{target_count} positions clear; no admission'


def measure(h,tv,lab,ui,out,matrix,*,profile='full'):
    if profile not in ('full','representative'):
        raise ValueError('unknown TV measurement profile: '+str(profile))
    from tv_dolby_control import read
    layout=lab.r24_layout; spec=ff.LAYOUTS[layout]; binding=lab.r24_binding; av=lab.r24_anchor
    source,whole,out['controlClock']=read(lab,matrix)
    lead=out['controlClock']['discardedBeforeOrigin']
    scorer=h.module('analyze-capture');out['audioLevels']=tv.configure_audio();out['layout']=layout;out['audioSignature']=lab.r24_fixture['audioSignature']
    planned=list(REPRESENTATIVE_POSITIONS) if profile=='representative' else matrix.POSITIONS
    out['profile']=profile;out['plannedPositions']=planned;out['tuple']=lab.stub_register()['rows'][0]['tuple'];out['positions']=[]
    out['admitted']=False
    wireless=getattr(tv,'combined',False)
    resolved=picture_vfr_resolved if wireless else resolution
    if wireless:out.update(pictureTap=PICTURE_TAP,gate='R27',soundFloorMs=10)

    def take(label,item,begin=None,*,paused_seek=False):
        info={};out['lastTake']={'label':label,'runtime':info};routes=h.handoff(lab)[0];tv.clear_log();video=audio=None
        if paused_seek and wireless:info['labItemReady']=True
        try:
            video,audio=h.record(tv,lab,item,label,1,info,begin,display=True,sound=True,paused_seek=paused_seek)
            info['grantRouteDeltas']=[b-a for a,b in zip(routes,h.handoff(lab)[0])]
            info['observedCodec']=spec['audio'][0][0] in info.get('libmpvAudioCodecs',[])
            frames=(picture(video,scorer,include_samples=True) if video and video.is_file() and video.stat().st_size else
                    dict(frame_summary([]),samples=[],unreadableFrames=0,flatFrames=0))
            raw=audio.read_bytes() if audio and audio.is_file() else b''
            return info,frames,raw
        finally:
            tv.adb('shell','am','force-stop',h.APP)
            for path in (video,audio):
                if path:path.unlink(missing_ok=True)
            (tv.work/(label+'-logcat.log')).unlink(missing_ok=True)

    from tv_sound import Witness, VERSION, RESOLUTION, route_challenge
    from tv_marked import marked_audio, seam_observation
    witness=None
    if out['audioSignature']==VERSION and wireless:
        from tv_dolby_control import playback_mix_reference
        mix,out['decoded51Sha256']=playback_mix_reference(lab,len(whole)//4)
        witness=Witness(mix)
    controls=[];baseline_route=None
    def route(info):
        track=info.get('activeTrack') or {}
        return (info.get('libmpvAO'),(info.get('arrivingAudio') or {}).get('format'),*[track.get(k) for k in ('usage','sampleRate','channelMask','flags')])
    def picture_receipt(pic,info):
        row=dict(first=pic['first'],last=pic['last'],pictureCount=pic['distinct'],captured=pic['captured'],
                 fullMaxGapMs=pic.get('fullCaptureMaxGapMs'),unreadable=pic.get('unreadableFrames'),
                 interiorUnreadable=pic.get('interiorUnreadable'),flatFrames=pic.get('flatFrames'))
        if wireless:
            timing=info.get('presentationTiming',{})
            row.update(vfrResolved=resolved(pic,info),failedPolls=timing.get('failedPolls'),
                       timingIncomplete=bool(timing.get('incomplete')),
                       layers=[{k:l.get(k) for k in ('periodNs','presentCount','possibleLostRing')}
                               for l in timing.get('layers',[])])
        else:row['singleRefreshResolved']=resolved(pic,info)
        return row

    def control_attempt(control):
        nonlocal baseline_route
        info,pic,raw=take(label,lab.item)
        # Uncut controls have no forbidden interval. Their intentional positive
        # challenge is scored separately, never as a filtered detection.
        control.update(picture_receipt(pic,info),runtime=info,complete=pic['controlComplete'],markedPictures=0)
        control['tapVerified']=bool(info.get('audioRouteVerified') and info.get('runtimeVerified') and info['observedCodec'] and raw and pic['distinct'])
        control['coverageComplete']=bool(h.picture_calibrated(pic,info) and info.get('libmpvEof') and resolved(pic,info))
        if not control['tapVerified']:raise ValueError('uncut control did not verify both synthetic playback taps')
        measured_route=route(info)
        if baseline_route is None:baseline_route=measured_route
        if measured_route!=baseline_route:raise ValueError('uncut capture route changed before held-out calibration')
        if witness:
            sound=control['soundControl']=witness.score(raw,preroll=lead,eof_slack=EOF_SLACK)
            valid=bool(info.get('transferComplete') and info.get('freshProjectionCallback') and
                       info.get('libmpvEof') and not info.get('captureDeadline'))
            control['soundCalibrated']=valid and sound_ok(sound,True)
            control['clear']=control['coverageComplete'] and control['soundCalibrated']
            control['retryable']=valid and not control['clear'] and sound['markedSoundDetections']==0
        else:control['markedAudioInput']=marked_audio(raw)
        return raw

    for label in ('positive','held-out'):
        control=out.setdefault('controls',{})[label]={}
        controls.append(attempts(control,control_attempt,wireless))
        if any(hits(control)) or (witness and not control['clear']):return

    transport=StockTransport(h,tv,lab,ui,scorer)
    # Rehearse the entire transaction including starts, seeks and resume, not all 24 marks.
    positions=planned[:1] if getattr(tv,'combined',False) and tv.emulator is not None else planned
    out['requestedPositionCount']=len(positions)
    for rel,end in positions:
        end=min(end,binding['durationMs']-av);mark=fm.Mark(dict(videoAnchorMs=av,durationMs=binding['durationMs']),av+rel,av+end)
        lab.arm(lab.item,binding,av+rel,av+end)
        if getattr(tv,'family',None):tv.transport.bind_fixture(lab)
        lab.r24_duration=(binding['durationMs']-end+rel)/1000
        pos={'mark':mark.label(),'takes':{},'clear':False,'soundEligible':mark.b-mark.a>=RESOLUTION};out['positions'].append(pos)
        bounds=(lead+mark.a if mark.a else 0,lead+mark.b)
        if witness:
            pos['soundRouteChallenge']=route_challenge(witness,{label:(raw,out['controls'][label])
                for label,raw in zip(('positive','held-out'),controls)},bounds)
        target=rel if mark.landing(Fraction(rel,1000)) is not None else max(0,rel-200)
        starts=([target] if profile=='representative' else sorted({max(0,rel-200),max(0,rel-1),rel,rel+520}))
        landings=[]
        modes=[('straight',None,mark.kept_frames[0]),*[(f'start-{t}',lambda i,t=t:transport.start_at(t,i),mark.landing(Fraction(t,1000))) for t in starts if mark.landing(Fraction(t,1000)) is not None],('seek-resume',lambda i:transport.seek_and_resume(target,mark,landings,i),mark.landing(Fraction(target,1000))),('persisted-resume',transport.resume,None)]
        pos['plannedTakes']=[m[0] for m in modes]
        def filtered_attempt(evidence):
            nonlocal first
            command_info=pos.setdefault('transport',{})[key]={}
            evidence['transport']=command_info
            try:
                if key=='seek-resume':
                    landings.clear()
                    transport.warm_remote(command_info,details=wireless)
                if key=='persisted-resume':
                    tick=transport.bookmark(mark,command_info)
                    first=mark.landing(Fraction(tick,10**7))
            except TransportLimit as exc:
                command_info['limit']=str(exc);tv.adb('shell','am','force-stop',h.APP);return
            def witnessed_begin():
                try:begin(command_info)
                except TransportLimit as exc:command_info['limit']=str(exc)
                return 'limit' not in command_info
            info,pic,raw=take('r24-take',lab.pointer,witnessed_begin if begin else None,paused_seek=key=='seek-resume')
            if key=='seek-resume':evidence['pausedLandings']=landings.copy()
            ids=pic.pop('samples');present={i for i in ids if i is not None}
            marked=len(present & mark.marked_frames)
            # Count leaks over the whole capture, but do not borrow a missing
            # post-seek barcode from the prefix or the first paused landing.
            played_ids=present
            if key=='seek-resume' and first in present:
                landing_index=len(ids)-1-ids[::-1].index(first)
                played_ids=set(ids[landing_index:])
            evidence.update(picture_receipt(pic,info),markedPictures=marked,expectedFirst=first,verified=False,clear=False)
            evidence['bothTapsObserved']=bool(not command_info.get('limit') and info.get('audioRouteVerified') and info.get('runtimeVerified') and info['observedCodec'] and h.has_routes(info) and present and raw and route(info)==baseline_route)
            evidence['runtime']={k:info.get(k) for k in ('libmpvAO','libmpvVO','libmpvEof','libmpvAudioCodecs','observedCodec','playMethod','grantRouteDeltas','audioBytes','audioCaptureFailure','activeTrack','transferComplete')}
            valid=bool(evidence['bothTapsObserved'] and info.get('libmpvEof') and not info.get('captureDeadline'))
            if witness:
                valid=bool(valid and info.get('freshProjectionCallback') and info.get('transferComplete'))
                # Audio is on the concatenated kept clock, not the original
                # source frame number. HR seek may land just across a cut.
                start=(0 if key=='straight' else round(mark.frame_time(first)*48000) if first is not None else None)
                if start and mark.a:start+=lead
                sound=evidence['sound']=witness.score(raw,bounds,start,preroll=lead if mark.a else 0,
                    start_slack=2 if key=='straight' else START_SLACK,eof_slack=EOF_SLACK,seek=key=='seek-resume')
                challenged=not pos['soundEligible'] or pos['soundRouteChallenge']['passed']
                if sound['outcome']=='pass' and not (valid and challenged):
                    sound.update(outcome='unmeasured',clear=False,reason='uncut controls, transport or EOF incomplete')
                audio_ok=challenged and sound_ok(sound,pos['soundEligible'])
                evidence['soundAccepted']=valid and audio_ok
            else:
                sound=evidence['sound']=marked_audio(raw);audio_ok=sound['clear']
            missing,played=picture_coverage(pic,played_ids,mark,first,landings if key=='seek-resume' else None)
            seam=seam_observation(source,controls,raw,mark,first,key) if evidence['bothTapsObserved'] else {'unmeasured':'playback route not verified'}
            seam['missingKeptPictures']=missing
            coverage=bool(all(c['coverageComplete'] for c in out['controls'].values()) and info.get('libmpvEof') and
                          h.has_routes(info) and resolved(pic,info) and played and not marked)
            evidence.update(seams=seam,missingKeptPictures=missing,pictureCoverageComplete=coverage,verified=valid,
                            clear=bool(valid and coverage and audio_ok))
            evidence['retryable']=bool(witness and valid and challenged and not evidence['clear'] and
                                       not marked and sound.get('markedSoundDetections')==0)

        for key,begin,first in modes:
            evidence=pos['takes'][key]={}
            attempts(evidence,filtered_attempt,wireless)
            if any(hits(evidence)):return
        pos['clear']=all(position_results(pos));pos['pausedLandings']=landings
    out['procedureCompleted']=len(out['positions'])==len(positions) and all(set(p['takes'])>={'straight','seek-resume','persisted-resume'} and all(t.get('bothTapsObserved') for t in p['takes'].values()) for p in out['positions'])
    out['admitted']=all(p['clear'] for p in out['positions']) and all(c[0]=='PASS' for c in material_claims(out,None).values())
