# Cleanyfin subtitle profanity filters

The standard `subtitle-only` mode scans a local `.srt` or `.vtt` file for flagged cues and pads the full cue by 150 ms on each side by default. It needs only Python's standard library and does not decode audio. The `.mcf` (MovieContentFilter 1.1.0) and `.edl` (Kodi/MPlayer) outputs contain filter metadata without subtitle dialogue. Import them into `/cleanyfin/review` to check and refine each suggestion before accepting it.

## Run from the repository root

```bash
python3 tools/word-tightener/tighten.py \
  --subtitles movie.en.srt \
  --mode subtitle-only \
  --action mute \
  --out-mcf movie.mcf \
  --out-edl movie.edl
```

## Experimental Whisper mode requires separate approval

The [public R16 decision](../../docs/src/content/docs/project/decisions.md) provisionally allows only a local, unstored review preview of up to 15 seconds. Broader audio decoding needs testing and explicit owner confirmation before use. The `--mode whisper` experiment falls outside that permission. The CLI does not enforce this policy for you.

In this mode FFmpeg writes a temporary WAV for each flagged cue with 2.5 seconds of context on either side by default. `faster-whisper` estimates word timestamps from that audio. Matched words receive 45 ms of padding by default. If no word matches, the tool falls back to the padded subtitle cue. Temporary files are removed on normal cleanup. Never send audio or subtitle text to a Hub.

## Tests

Run from the repository root:

```bash
python3 -m unittest discover -s tools/word-tightener -v
```
