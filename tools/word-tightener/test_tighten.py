#!/usr/bin/env python3
"""Offline unit tests for Cleanyfin's targeted +/-2.5s word-level profanity tightener."""

from __future__ import annotations

import json
from pathlib import Path
import tempfile
import unittest

import tighten as t


class WordTightenerTests(unittest.TestCase):
    def test_parses_srt_and_vtt_and_avoids_scunthorpe_false_positives(self):
        vtt = """WEBVTT

NOTE skip me

00:00:05.000 --> 00:00:08.500 align:start
<i>A classic assassin</i> sat in the cockpit near Scunthorpe with *fun* and 5*5 = 25.

00:01:00.000 --> 00:01:03.500
What the f***ing hell is that s**t?
"""
        cues = t.parse_subtitles(vtt)
        self.assertEqual(len(cues), 2)
        self.assertEqual(t.match_profanity(cues[0].text, min_severity=1), (0, ()))
        sev, terms = t.match_profanity(cues[1].text, min_severity=2)
        self.assertEqual(sev, 3)
        self.assertIn("fuck", terms)
        self.assertIn("shit", terms)

    def test_targeted_whisper_slices_tighten_cue_to_exact_word_bounds_with_pad(self):
        cues = [
            t.SubtitleCue(1, 10_000, 13_000, "Everything is totally fine here."),
            t.SubtitleCue(2, 60_000, 63_500, "Get the fuck out of here right now!"),
            t.SubtitleCue(3, 120_000, 122_000, "Quiet whisper bullshit during an explosion."),
        ]
        slices_requested: list[tuple[int, int]] = []

        def fake_transcribe(start_ms: int, end_ms: int) -> list[t.WordToken]:
            slices_requested.append((start_ms, end_ms))
            if start_ms < 70_000:
                return [
                    t.WordToken("Get", 60_200, 60_400),
                    t.WordToken("the", 60_410, 60_520),
                    t.WordToken("f***", 60_550, 60_890),
                    t.WordToken("out", 60_920, 61_150),
                ]
            # Explosion drowned out dialogue -> empty tokens triggers safe subtitle fallback
            return []

        spans = t.tighten_flagged_cues(
            cues,
            fake_transcribe,
            min_severity=2,
            action="mute",
            slice_margin_ms=2500,
            word_pad_ms=45,
            cue_pad_ms=150,
        )

        # Clean cue 1 was NEVER sliced for ASR!
        self.assertEqual(slices_requested, [(57_500, 66_000), (117_500, 124_500)])
        self.assertEqual(len(spans), 2)

        # Cue 2 tightened from 3500ms down to 430ms (340ms word + 2*45ms pad)!
        self.assertEqual(spans[0].source, "word-aligned")
        self.assertEqual((spans[0].start_ms, spans[0].end_ms), (60_505, 60_935))
        self.assertEqual(spans[0].severity, 3)
        self.assertEqual(spans[0].action, "mute")

        # Cue 3 fell back safely to padded subtitle cue without dropping profanity.
        self.assertEqual(spans[1].source, "subtitle-fallback")
        self.assertEqual((spans[1].start_ms, spans[1].end_ms), (119_850, 122_150))

    def test_sanitizes_zero_duration_words_and_merges_nearby_hits(self):
        tokens = [
            t.WordToken("son", 5_000, 5_100),
            t.WordToken("of", 5_110, 5_180),
            t.WordToken("a", 5_190, 5_240),
            t.WordToken("bitch", 5_250, 5_250),  # zero-duration clipped syllable
            t.WordToken("shit", 5_520, 5_520),   # within merge gap
        ]
        hits = t.match_word_tokens(tokens, min_severity=2, pad_ms=45, min_duration_ms=150)
        self.assertEqual(len(hits), 2)
        self.assertGreaterEqual(hits[1].end_ms - hits[1].start_ms, 240)  # 150ms min + 2*45ms pad
        merged = t.merge_nearby_spans(hits, merge_gap_ms=200)
        self.assertEqual(len(merged), 1)
        self.assertEqual(merged[0].start_ms, 4_955)
        self.assertEqual(merged[0].end_ms, 5_715)

    def test_cli_subtitle_only_outputs_metadata_only_mcf_edl_and_json(self):
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            srt = root / "movie.srt"
            srt.write_text("1\n00:00:10,000 --> 00:00:12,000\nThis is complete bullshit!\n", encoding="utf-8")
            mcf = root / "movie.mcf"
            edl = root / "movie.edl"
            out_json = root / "movie.json"

            rc = t.main([
                "--subtitles", str(srt),
                "--mode", "subtitle-only",
                "--action", "mute",
                "--title", "Example Movie",
                "--out-mcf", str(mcf),
                "--out-edl", str(edl),
                "--out-json", str(out_json),
            ])
            self.assertEqual(rc, 0)
            mcf_text = mcf.read_text(encoding="utf-8")
            self.assertTrue(mcf_text.startswith("WEBVTT MovieContentFilter 1.1.0\n\nNOTE\nSTART 00:00:00.000\nEND 00:00:12.150\n\n"))
            self.assertIn("00:00:09.850 --> 00:00:12.150\nlanguage=medium=audio\n", mcf_text)
            # Metadata-only (R01): dialogue text never appears in exported files!
            self.assertNotIn("bullshit", mcf_text.lower())

            edl_text = edl.read_text(encoding="utf-8").strip()
            self.assertEqual(edl_text, "9.850\t12.150\t1")

            summary = json.loads(out_json.read_text(encoding="utf-8"))
            self.assertEqual(summary["spanCount"], 1)


if __name__ == "__main__":
    unittest.main()
