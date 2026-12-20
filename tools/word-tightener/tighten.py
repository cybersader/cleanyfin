#!/usr/bin/env python3
"""Targeted word-level profanity tightener for Cleanyfin.

Reads a movie's subtitle file (.srt/.vtt) or embedded text subtitle stream, finds profanity cues
with a Scunthorpe-safe severity lexicon, and optionally runs faster-whisper (large-v3-turbo with
word_timestamps=True) ONLY on +/-2.5s audio slices around flagged cues to tighten 3-second subtitle
windows down to exact spoken-word bounds (~45 ms pad).

Outputs metadata-only MovieContentFilter 1.1.0 (.mcf) and/or Kodi/MPlayer (.edl) files ready to import into
/cleanyfin/review or play directly in Kodi/MPlayer. Never persists subtitle dialogue text in outputs.
"""

from __future__ import annotations

import argparse
from dataclasses import dataclass
import json
from pathlib import Path
import re
import subprocess
import sys
import tempfile
from typing import Callable, Iterable, Sequence

TIMING_RE = re.compile(
    r"^\s*(?:(?P<h>\d{1,3}):)?(?P<m>\d{2}):(?P<s>\d{2})[.,](?P<ms>\d{1,3})"
    r"\s*-->\s*"
    r"(?:(?P<eh>\d{1,3}):)?(?P<em>\d{2}):(?P<es>\d{2})[.,](?P<ems>\d{1,3})(?:\s.*)?$"
)
MARKUP_RE = re.compile(r"<[^>]+>|\{\\[^}]*\}")
WS_RE = re.compile(r"\s+")


def _word(label: str, severity: int, inner: str) -> tuple[str, int, re.Pattern[str]]:
    # Keep asterisk-bounded markdown (*fun*, 5*5) and substrings (classic, assassin, cockpit) clean.
    return (
        label,
        severity,
        re.compile(rf"(?<![\w*])(?:{inner})(?![\w*])", re.IGNORECASE),
    )


RULES: tuple[tuple[str, int, re.Pattern[str]], ...] = (
    # Severity 3: extreme (atomic trailing groups prevent quadratic ReDoS backtracking)
    _word("motherfucker", 3, r"m(?:o|u|a)(?:th|t)?(?:er|a)[\s-]*f(?:uck(?:er|ers|ing|in'?|ed|s|a|as)?|(?>\*+)(?:er|ers|ing|in'?|ed|s|a|as)?)|mfer(?:s)?|m(?:o|u|a)?(?:th|t)?(?:er|a)?\*+f(?>\*+[\w*]*)|m\*+f(?>\*+[\w*]*)"),
    _word("fuck", 3, r"fuck(?:ing|in'?|ed|er|ers|s|a|as|az|head|heads|wad|wads|wit|wits|face|tard|off)?|fuk(?:ing|in'?|ed|er|ers|s|ka|kas)?|clusterfuck(?:s)?|f[\*\-]+c?k(?:ing|in'?|ed|er|ers|s|a|as|az)?|f[\*\-]{2,5}(?:ing|in'?|ed|er|ers|a|as|s)?"),
    _word("cunt", 3, r"cunt(?:s|y)?|c[\*\-]+t(?:s)?"),
    _word("slur", 3, r"nigg(?:er|ers|a|as|az)|n\*+(?>g+[\w*]*)|faggot(?:s)?|fag(?:s)?|kike(?:s)?|chink(?:s)?|spic(?:s)?|trann(?:y|ies)"),
    # Severity 2: strong
    _word("bullshit", 2, r"bulls(?:hit(?:ting|tin'?|ted|ter|ters|s)?|(?>[\*\-]+)t(?:ting|tin'?|ted|s)?)|horseshit|apeshit|batshit|dipshit(?:s)?|shithead(?:s)?|shitload(?:s)?|shitshow(?:s)?|shithole(?:s)?"),
    _word("shit", 2, r"shit(?:ty|tier|tiest|ting|tin'?|ted|s)?|shyt|s(?:h)?[\*\-]+t(?:ty|ting|tin'?|s)?"),
    _word("son of a bitch", 2, r"son\s+of\s+a\s+bitch(?:es)?"),
    _word("bitch", 2, r"bitch(?:es|ing|ed|y|ier|iest)?|biatch(?:es)?|b(?:i)?[\*\-]+(?:ch|ches|ching|chy|h)"),
    _word("asshole", 2, r"asshole(?:s)?|arsehole(?:s)?|a[\*\-]+h(?:ole|oles)"),
    _word("cocksucker", 2, r"cocksuck(?:er|ers|ing)"),
    _word("dickhead", 2, r"dickhead(?:s)?|dickwad(?:s)?|d[\*\-]+k(?:head|heads)"),
    _word("pussy", 2, r"puss(?:y|ies)|p[\*\-]+s?y"),
    _word("wanker", 2, r"wanker(?:s)?"),
    _word("bastard", 2, r"bastard(?:s)?|b[\*\-]+stard(?:s)?"),
    _word("goddamn", 2, r"god[\s-]*damn(?:ed|it)?|goddammit|g[\*\-]+d+a[\*\-]+n(?:ed)?"),
    _word("whore", 2, r"whore(?:s|house|houses)?|manwhore(?:s)?"),
    _word("slut", 2, r"slut(?:s|ty)?"),
    _word("douchebag", 2, r"douchebag(?:s)?|douche(?:s)?"),
    _word("prick", 2, r"prick(?:s)?"),
    _word("piss off", 2, r"piss(?:ed|ing)?\s+off"),
    # Severity 1: mild
    _word("damn", 1, r"damn(?:ed|it|ing|s)?|dammit|d[\*\-]+n(?:s|ed|ing)?"),
    _word("hell", 1, r"hell"),
    _word("ass", 1, r"ass(?:es)?|badass(?:es)?|jackass(?:es)?|smartass(?:es)?|dumbass(?:es)?|half-?ass(?:ed)?"),
    _word("crap", 1, r"crap(?:py|pier|piest|s)?"),
    _word("piss", 1, r"piss(?:ed|ing|es)?"),
    _word("dick", 1, r"dick(?:s)?|d[\*\-]+k(?:s)?"),
    _word("cock", 1, r"cock(?:s)?"),
)


@dataclass(frozen=True)
class SubtitleCue:
    index: int
    start_ms: int
    end_ms: int
    text: str


@dataclass(frozen=True)
class WordToken:
    word: str
    start_ms: int
    end_ms: int


@dataclass(frozen=True)
class TightenedSpan:
    start_ms: int
    end_ms: int
    severity: int
    action: str
    category: str
    source: str  # "word-aligned" or "subtitle-fallback"
    matched_terms: tuple[str, ...]


def clean_subtitle_text(raw: str) -> str:
    text = MARKUP_RE.sub(" ", raw)
    for src, dst in (
        ("&nbsp;", " "), ("&apos;", "'"), ("&#39;", "'"), ("&#x27;", "'"),
        ("&quot;", '"'), ("&lt;", "<"), ("&gt;", ">"), ("&amp;", "&"),
        ("\u2019", "'"), ("\u2018", "'"),
    ):
        text = text.replace(src, dst)
    return WS_RE.sub(" ", text).strip()


def _parse_ts(h: str | None, m: str, s: str, ms: str) -> int:
    hours = int(h) if h else 0
    return ((hours * 3600) + int(m) * 60 + int(s)) * 1000 + int(ms.ljust(3, "0"))


def parse_subtitles(content: str) -> list[SubtitleCue]:
    text = content.lstrip("\ufeff").replace("\r\n", "\n").replace("\r", "\n")
    lines = text.split("\n")
    cues: list[SubtitleCue] = []
    i = 0
    while i < len(lines):
        line = lines[i].strip()
        if not line or line.upper().startswith("WEBVTT"):
            i += 1
            continue
        if line.startswith(("NOTE", "STYLE", "REGION")):
            i += 1
            while i < len(lines) and lines[i].strip():
                i += 1
            continue
        m = TIMING_RE.match(line)
        if not m:
            i += 1
            continue
        start_ms = _parse_ts(m.group("h"), m.group("m"), m.group("s"), m.group("ms"))
        end_ms = _parse_ts(m.group("eh"), m.group("em"), m.group("es"), m.group("ems"))
        i += 1
        parts: list[str] = []
        while i < len(lines) and lines[i].strip():
            parts.append(lines[i].strip())
            i += 1
        if end_ms > start_ms:
            cleaned = clean_subtitle_text(" ".join(parts))
            if cleaned:
                cues.append(SubtitleCue(len(cues) + 1, start_ms, end_ms, cleaned))
    return cues


def match_profanity(text: str, min_severity: int = 2) -> tuple[int, tuple[str, ...]]:
    floor = max(1, min(3, min_severity))
    best = 0
    terms: list[str] = []
    for label, sev, pattern in RULES:
        if sev < floor:
            continue
        if pattern.search(text):
            if sev > best:
                best = sev
            if label not in terms:
                terms.append(label)
    return best, tuple(terms)


def sanitize_span(start_ms: int, end_ms: int, pad_ms: int, min_duration_ms: int = 150, duration_ms: int | None = None) -> tuple[int, int]:
    """Sanitize clipped/zero-duration spans (start == end) and apply symmetric padding."""
    raw_end = max(end_ms, start_ms + min_duration_ms)
    s = max(0, start_ms - pad_ms)
    e = raw_end + pad_ms
    if duration_ms is not None and duration_ms > 0:
        e = min(duration_ms, e)
    if e <= s:
        e = s + 1
    return s, e


def merge_nearby_spans(spans: Sequence[TightenedSpan], merge_gap_ms: int = 200) -> list[TightenedSpan]:
    if not spans:
        return []
    ordered = sorted(spans, key=lambda x: (x.start_ms, x.end_ms))
    merged: list[TightenedSpan] = [ordered[0]]
    for cur in ordered[1:]:
        prev = merged[-1]
        if cur.start_ms <= prev.end_ms + merge_gap_ms and cur.action == prev.action and cur.category == prev.category:
            terms = tuple(dict.fromkeys((*prev.matched_terms, *cur.matched_terms)))
            source = "word-aligned" if (prev.source == "word-aligned" and cur.source == "word-aligned") else "subtitle-fallback"
            merged[-1] = TightenedSpan(
                start_ms=prev.start_ms,
                end_ms=max(prev.end_ms, cur.end_ms),
                severity=max(prev.severity, cur.severity),
                action=prev.action,
                category=prev.category,
                source=source,
                matched_terms=terms,
            )
        else:
            merged.append(cur)
    return merged


def match_word_tokens(
    words: Sequence[WordToken],
    min_severity: int = 2,
    pad_ms: int = 45,
    min_duration_ms: int = 150,
    duration_ms: int | None = None,
    action: str = "mute",
) -> list[TightenedSpan]:
    """Find profanity words (including multi-word phrases up to 4 tokens) in Whisper word timestamps."""
    hits: list[TightenedSpan] = []
    n = len(words)
    i = 0
    while i < n:
        matched_span: TightenedSpan | None = None
        # Try longest multi-word phrase first (up to 4 tokens, e.g. "son of a bitch"), then single token.
        for width in range(min(4, n - i), 0, -1):
            window = words[i : i + width]
            joined = " ".join(w.word.strip() for w in window)
            if width > 1:
                # Only accept multi-word match when it introduces a multi-word phrase not matched by either sub-window.
                sev_all, terms_all = match_profanity(joined, min_severity)
                if sev_all == 0:
                    continue
                _, terms_head = match_profanity(" ".join(w.word.strip() for w in window[:-1]), min_severity)
                _, terms_tail = match_profanity(" ".join(w.word.strip() for w in window[1:]), min_severity)
                if not (set(terms_all) - set(terms_head) - set(terms_tail)):
                    continue
                s, e = sanitize_span(window[0].start_ms, window[-1].end_ms, pad_ms, min_duration_ms, duration_ms)
                matched_span = TightenedSpan(s, e, sev_all, action, "profanity", "word-aligned", terms_all)
                i += width
                break
            else:
                sev, terms = match_profanity(joined, min_severity)
                if sev > 0:
                    s, e = sanitize_span(window[0].start_ms, window[0].end_ms, pad_ms, min_duration_ms, duration_ms)
                    matched_span = TightenedSpan(s, e, sev, action, "profanity", "word-aligned", terms)
                    i += 1
                    break
        if matched_span is not None:
            hits.append(matched_span)
        else:
            i += 1
    return hits


def tighten_flagged_cues(
    cues: Sequence[SubtitleCue],
    transcribe_slice: Callable[[int, int], Sequence[WordToken]] | None,
    *,
    min_severity: int = 2,
    action: str = "mute",
    slice_margin_ms: int = 2500,
    word_pad_ms: int = 45,
    cue_pad_ms: int = 150,
    merge_gap_ms: int = 200,
    duration_ms: int | None = None,
) -> list[TightenedSpan]:
    """Scan cues; for each flagged cue, optionally run word-level ASR on a +/-2.5s audio slice."""
    raw_spans: list[TightenedSpan] = []
    for cue in cues:
        sev, terms = match_profanity(cue.text, min_severity)
        if sev == 0:
            continue
        aligned: list[TightenedSpan] = []
        if transcribe_slice is not None:
            slice_start = max(0, cue.start_ms - slice_margin_ms)
            slice_end = cue.end_ms + slice_margin_ms
            if duration_ms is not None and duration_ms > 0:
                slice_end = min(duration_ms, slice_end)
            tokens = transcribe_slice(slice_start, slice_end)
            aligned = match_word_tokens(
                tokens,
                min_severity=min_severity,
                pad_ms=word_pad_ms,
                duration_ms=duration_ms,
                action=action,
            )
        if aligned:
            raw_spans.extend(aligned)
        else:
            s, e = sanitize_span(cue.start_ms, cue.end_ms, cue_pad_ms, 150, duration_ms)
            raw_spans.append(TightenedSpan(s, e, sev, action, "profanity", "subtitle-fallback", terms))
    return merge_nearby_spans(raw_spans, merge_gap_ms=merge_gap_ms)


def format_vtt_ts(ms: int) -> str:
    total_s, rem = divmod(max(0, ms), 1000)
    h, rem_s = divmod(total_s, 3600)
    m, s = divmod(rem_s, 60)
    return f"{h:02d}:{m:02d}:{s:02d}.{rem:03d}"


def _mcf_category(category: str) -> str:
    return {
        "profanity": "language",
        "sexual_dialogue": "sex",
        "sex_scene": "sex",
        "nudity": "nudity",
        "violence": "violence",
        "gore": "gore",
        "disturbing": "horror",
        "substance_use": "drugs",
        "crude": "crude",
    }.get(category, "other")


def _mcf_severity(severity: int) -> str:
    if severity <= 1:
        return "low"
    if severity == 2:
        return "medium"
    return "high"


def export_mcf(spans: Sequence[TightenedSpan], title: str | None = None, duration_ms: int | None = None) -> str:
    _ = title  # Upstream MCF 1.1.0 NOTE header holds strictly START/END bounds.
    max_end = max([duration_ms or 0, *(sp.end_ms for sp in spans)], default=0)
    lines = [
        "WEBVTT MovieContentFilter 1.1.0",
        "",
        "NOTE",
        f"START {format_vtt_ts(0)}",
        f"END {format_vtt_ts(max_end)}",
        "",
    ]
    for sp in spans:
        if sp.action == "mark":
            continue
        channel = "audio" if sp.action == "mute" else "both"
        lines.append(f"{format_vtt_ts(sp.start_ms)} --> {format_vtt_ts(sp.end_ms)}")
        lines.append(f"{_mcf_category(sp.category)}={_mcf_severity(sp.severity)}={channel}")
        lines.append("")
    return "\n".join(lines) + "\n"


def export_edl(spans: Sequence[TightenedSpan]) -> str:
    code_map = {"mute": 1, "mark": 2}
    lines = [
        f"{sp.start_ms / 1000.0:.3f}\t{sp.end_ms / 1000.0:.3f}\t{code_map.get(sp.action, 0)}"
        for sp in spans
    ]
    return "\n".join(lines) + ("\n" if lines else "")


def extract_embedded_subtitle(media_path: Path, stream_index: int = 0) -> str:
    cmd = [
        "ffmpeg", "-v", "error", "-i", str(media_path),
        "-map", f"0:s:{stream_index}", "-f", "webvtt", "-",
    ]
    res = subprocess.run(cmd, check=True, capture_output=True, encoding="utf-8", errors="replace")
    return res.stdout


def extract_audio_slice_wav(media_path: Path, start_ms: int, end_ms: int, out_wav: Path, audio_stream: int = 0) -> None:
    dur_s = max(0.2, (end_ms - start_ms) / 1000.0)
    cmd = [
        "ffmpeg", "-v", "error", "-y",
        "-ss", f"{start_ms / 1000.0:.3f}",
        "-i", str(media_path),
        "-t", f"{dur_s:.3f}",
        "-map", f"0:a:{audio_stream}",
        "-ac", "1", "-ar", "16000", "-c:a", "pcm_s16le",
        str(out_wav),
    ]
    subprocess.run(cmd, check=True, capture_output=True)


def build_whisper_transcriber(
    media_path: Path,
    *,
    model_name: str = "large-v3-turbo",
    device: str = "auto",
    compute_type: str = "int8_float16",
    language: str = "en",
    audio_stream: int = 0,
) -> Callable[[int, int], list[WordToken]]:
    from faster_whisper import WhisperModel  # type: ignore

    if device == "cpu" and compute_type == "int8_float16":
        compute_type = "int8"
    model = WhisperModel(model_name, device=device, compute_type=compute_type)

    def _transcribe(slice_start_ms: int, slice_end_ms: int) -> list[WordToken]:
        with tempfile.TemporaryDirectory(prefix="cleanyfin-slice-") as td:
            wav = Path(td) / "slice.wav"
            extract_audio_slice_wav(media_path, slice_start_ms, slice_end_ms, wav, audio_stream=audio_stream)
            segments, _ = model.transcribe(
                str(wav),
                language=language,
                word_timestamps=True,
                vad_filter=True,
            )
            tokens: list[WordToken] = []
            for seg in segments:
                for w in getattr(seg, "words", None) or []:
                    w_start = slice_start_ms + int(round(w.start * 1000))
                    w_end = slice_start_ms + int(round(w.end * 1000))
                    tokens.append(WordToken(w.word, w_start, w_end))
            return tokens

    return _transcribe


def main(argv: Sequence[str] | None = None) -> int:
    ap = argparse.ArgumentParser(description="Tighten profanity subtitle cues into metadata-only .mcf / .edl filter files.")
    ap.add_argument("--subtitles", type=Path, help="Path to .srt or .vtt subtitle file (omit to extract from --media)")
    ap.add_argument("--media", type=Path, help="Path to movie/episode file (needed for --mode whisper or embedded subtitles)")
    ap.add_argument("--sub-stream", type=int, default=0, help="0-based subtitle stream index when extracting from --media")
    ap.add_argument("--audio-stream", type=int, default=0, help="0-based audio stream index for Whisper slices")
    ap.add_argument("--mode", choices=("whisper", "subtitle-only"), default="subtitle-only")
    ap.add_argument("--model", default="large-v3-turbo", help="faster-whisper model name")
    ap.add_argument("--device", default="auto", help="faster-whisper device (auto, cuda, cpu)")
    ap.add_argument("--compute-type", default="int8_float16", help="faster-whisper compute type")
    ap.add_argument("--min-severity", type=int, choices=(1, 2, 3), default=2)
    ap.add_argument("--action", choices=("mute", "skip", "mark"), default="mute")
    ap.add_argument("--word-pad-ms", type=int, default=45)
    ap.add_argument("--cue-pad-ms", type=int, default=150)
    ap.add_argument("--slice-margin-ms", type=int, default=2500)
    ap.add_argument("--merge-gap-ms", type=int, default=200)
    ap.add_argument("--title", default=None, help="Optional title label for .mcf header note")
    ap.add_argument("--out-mcf", type=Path, help="Output .mcf path")
    ap.add_argument("--out-edl", type=Path, help="Output .edl path")
    ap.add_argument("--out-json", type=Path, help="Output JSON summary path (timestamps and stats only, no dialogue)")
    args = ap.parse_args(argv)

    if args.subtitles is not None:
        sub_text = args.subtitles.read_text(encoding="utf-8", errors="replace")
    elif args.media is not None:
        sub_text = extract_embedded_subtitle(args.media, args.sub_stream)
    else:
        ap.error("Provide --subtitles or --media.")

    cues = parse_subtitles(sub_text)
    transcriber = None
    if args.mode == "whisper":
        if args.media is None:
            ap.error("--mode whisper requires --media.")
        transcriber = build_whisper_transcriber(
            args.media,
            model_name=args.model,
            device=args.device,
            compute_type=args.compute_type,
            audio_stream=args.audio_stream,
        )

    spans = tighten_flagged_cues(
        cues,
        transcriber,
        min_severity=args.min_severity,
        action=args.action,
        slice_margin_ms=args.slice_margin_ms,
        word_pad_ms=args.word_pad_ms,
        cue_pad_ms=args.cue_pad_ms,
        merge_gap_ms=args.merge_gap_ms,
    )

    if args.out_mcf:
        args.out_mcf.write_text(export_mcf(spans, title=args.title), encoding="utf-8")
    if args.out_edl:
        args.out_edl.write_text(export_edl(spans), encoding="utf-8")
    if args.out_json:
        payload = {
            "cueCount": len(cues),
            "spanCount": len(spans),
            "wordAlignedCount": sum(1 for s in spans if s.source == "word-aligned"),
            "fallbackCount": sum(1 for s in spans if s.source != "word-aligned"),
            "spans": [
                {
                    "startMs": s.start_ms,
                    "endMs": s.end_ms,
                    "severity": s.severity,
                    "action": s.action,
                    "category": s.category,
                    "source": s.source,
                }
                for s in spans
            ],
        }
        args.out_json.write_text(json.dumps(payload, indent=2) + "\n", encoding="utf-8")

    aligned_n = sum(1 for s in spans if s.source == "word-aligned")
    print(f"Scanned {len(cues)} cues -> {len(spans)} spans ({aligned_n} word-aligned, {len(spans) - aligned_n} subtitle-fallback)")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
