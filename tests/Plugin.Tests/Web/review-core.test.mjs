// Pure review-core edge-finder helpers and UI copy checks: node --test tests/Plugin.Tests/Web/review-core.test.mjs
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { test } from 'node:test';
import {
  EDGE_PICTURE_CATEGORIES,
  edgeFinderAnchorMs,
  edgeFinderConfirmMessage,
  formatEdgeFinderOutcome,
  formatEdgeFinderRefusal,
  isEdgePictureCategory,
} from '../../../plugin/Marking/Web/review-core.js';

test('edgeFinderAnchorMs prefers saved capture press over mark bounds or playback position', () => {
  const captures = [{ ref: 'cap:1', atMs: 42_500 }];
  assert.equal(edgeFinderAnchorMs({ captureRef: 'cap:1', captures, inMs: 40_000, outMs: 45_000, currentMs: 10_000 }), 42_500);
  assert.equal(edgeFinderAnchorMs({ mark: { provenance: { from: ['cap:1'] } }, captures, inMs: 10_000, outMs: 20_000 }), 42_500);
  assert.equal(edgeFinderAnchorMs({ inMs: 10_000, outMs: 20_000, currentMs: 5_000 }), 15_000);
  assert.equal(edgeFinderAnchorMs({ currentMs: 7_200 }), 7_200);
  assert.equal(edgeFinderAnchorMs({}), null);
});

test('edgeFinderConfirmMessage states still cap and host plainly without middle dots', () => {
  const msg = edgeFinderConfirmMessage({ maxStills: 24, host: 'api.example.com' });
  assert.equal(msg, 'This sends up to 24 stills from this movie to api.example.com. Send them?');
  assert.doesNotMatch(msg, /[·•∙]/);
});

test('formatEdgeFinderOutcome describes cuts-only, model hits, continuation, uncertainty, and misses plainly', () => {
  const fmt = (ms) => `${(ms / 1000).toFixed(1)}s`;
  const cutsNoModel = formatEdgeFinderOutcome({ basis: 'cuts', found: true, startMs: 10_000, endMs: 18_000 }, 'violence', fmt);
  assert.match(cutsNoModel, /No picture model is set up/);

  const cutsProfanity = formatEdgeFinderOutcome({ basis: 'cuts', found: true, startMs: 10_000, endMs: 18_000 }, 'profanity', fmt);
  assert.match(cutsProfanity, /do not check profanity/);
  for (const text of [cutsNoModel, cutsProfanity]) assert.match(text, /only the shot around your press.*may be longer/);
  assert.match(formatEdgeFinderOutcome({ basis: 'cuts', found: true, startMs: 1, endMs: 2, mayContinueAfter: true }, 'violence', fmt), /end is only where the search stopped/);

  const modelHit = formatEdgeFinderOutcome({
    basis: 'model', found: true, startMs: 10_000, endMs: 30_000, sentStills: 5,
    mayContinueBefore: false, mayContinueAfter: true, uncertain: true,
  }, 'violence', fmt);
  assert.match(modelHit, /10\.0s to 30\.0s/);
  assert.match(modelHit, /5 stills/);
  assert.match(modelHit, /continue past this range/);
  assert.match(modelHit, /could not judge/);

  assert.match(formatEdgeFinderOutcome({ basis: 'model', found: true, startMs: 1, endMs: 2, sentStills: 5, estimatedEnd: true }, 'nudity', fmt), /The end is an estimate/);
  const modelMiss = formatEdgeFinderOutcome({ basis: 'model', found: false, sentStills: 3, uncertain: false }, 'nudity', fmt);
  assert.match(modelMiss, /No matching shots were found/);
  assert.match(modelMiss, /Start and end were not changed/);

  for (const text of [cutsNoModel, cutsProfanity, modelHit, modelMiss]) {
    assert.doesNotMatch(text, /[·•∙]/);
  }
});

test('picture category list matches the six supported categories and refusals stay plain', () => {
  assert.deepEqual(EDGE_PICTURE_CATEGORIES, ['nudity', 'sex_scene', 'violence', 'gore', 'disturbing', 'substance_use']);
  assert.equal(isEdgePictureCategory('nudity'), true);
  assert.equal(isEdgePictureCategory('profanity'), false);
  assert.match(formatEdgeFinderRefusal('OutsideModelNotAllowed', 403), /outside your home network/);
  assert.match(formatEdgeFinderRefusal('InsecureOutsideKey', 422), /HTTPS/);
  assert.doesNotMatch(formatEdgeFinderRefusal('AuditUnavailable', 503), /[·•∙]/);

  const reviewHtml = readFileSync(new URL('../../../plugin/Marking/Web/review.html', import.meta.url), 'utf8');
  assert.match(reviewHtml, /id="findEdgesBtn"/);
  assert.match(reviewHtml, /id="edgeSettingsPanel"/);
  assert.doesNotMatch(reviewHtml, /[·•∙]/);
});
