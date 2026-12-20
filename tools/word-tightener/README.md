# Cleanyfin Word-Level Profanity Tightener

Tightens whole-cue subtitle profanity windows (typically 2-4 seconds) down to exact spoken-word boundaries (~300-450 ms) by running `faster-whisper` (`large-v3-turbo`, `word_timestamps=True`) **only on `+/-2.5s` audio slices around flagged subtitle cues** instead of transcribing a full 2-hour film.

Outputs metadata-only upstream MovieContentFilter 1.1.0 `.mcf` and Kodi/MPlayer `.edl` files (timestamps + taxonomy only, never subtitle dialogue text — R01) that import straight into `/cleanyfin/review` (**Import or export .mcf / .edl**).

## Usage

Subtitle-only (zero Python dependencies beyond stdlib):

```bash
python3 tools/word-tightener/tighten.py \
  --subtitles movie.en.srt \
  --mode subtitle-only \
  --action mute \
  --out-mcf movie.mcf \
  --out-edl movie.edl
```

Word-level audio tightening (requires `ffmpeg` + `faster-whisper`):

```bash
ionice -c 3 nice -n 15 python3 tools/word-tightener/tighten.py \
  --media movie.mkv \
  --subtitles movie.en.srt \
  --mode whisper \
  --model large-v3-turbo \
  --action mute \
  --out-mcf movie.mcf \
  --out-edl movie.edl
```

Run tests:

```bash
python3 -m unittest discover -s tools/word-tightener -v
```
