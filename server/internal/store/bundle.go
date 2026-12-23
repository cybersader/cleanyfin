package store

import (
	"bytes"
	"context"
	"crypto/ed25519"
	"crypto/sha256"
	"encoding/base64"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"sort"
	"strings"

	"github.com/cybersader/cleanyfin/server/internal/signing"
)

// CuratorBundleScheme identifies the deterministic signed Git curator bundle format.
const CuratorBundleScheme = "cleanyfin-curator-bundle-v1"

// Sentinel errors for curator bundle export and verification.
var (
	ErrInvalidBundle     = errors.New("store: invalid curator bundle")
	ErrBundleKeyMismatch = errors.New("store: signing key does not match curator keyId")
)

// CuratorBundle is a deterministic, Git-diff-friendly, Ed25519-signed export
// of a single curator's profile, approved endorsed segments, and approved
// release calibrations. It contains no export timestamp so re-exporting
// unchanged curator data produces byte-for-byte identical output.
type CuratorBundle struct {
	Scheme        string               `json:"scheme"`
	Payload       CuratorBundlePayload `json:"payload"`
	PayloadSHA256 string               `json:"payloadSha256"`
	Signature     string               `json:"signature"`
}

// CuratorBundlePayload is the canonical signed content of a CuratorBundle.
type CuratorBundlePayload struct {
	Curator      BundleCuratorProfile `json:"curator"`
	Segments     []BundleSegment      `json:"segments"`
	Calibrations []BundleCalibration  `json:"calibrations"`
}

// BundleCuratorProfile identifies the curator and carries their Ed25519 public key.
type BundleCuratorProfile struct {
	Handle      string `json:"handle"`
	KeyID       string `json:"keyId"`
	PublicKey   string `json:"publicKey"`
	DisplayName string `json:"displayName"`
	Bio         string `json:"bio"`
}

// BundleSegment is one approved segment endorsed by the curator.
type BundleSegment struct {
	ID              string `json:"id"`
	Fingerprint     string `json:"fingerprint"`
	StartMs         int64  `json:"startMs"`
	EndMs           int64  `json:"endMs"`
	Category        string `json:"category"`
	Severity        int    `json:"severity"`
	Action          string `json:"action"`
	Locked          bool   `json:"locked"`
	VideoDurationMs int64  `json:"videoDurationMs"`
}

// BundleCalibration is one approved R04 release calibration associated with the curator.
type BundleCalibration struct {
	ID                string `json:"id"`
	SourceFingerprint string `json:"sourceFingerprint"`
	TargetFingerprint string `json:"targetFingerprint"`
	OffsetMs          int64  `json:"offsetMs"`
	SourceDurationMs  int64  `json:"sourceDurationMs"`
	TargetDurationMs  int64  `json:"targetDurationMs"`
	AnchorCount       int    `json:"anchorCount"`
}

// BundleSigningMessage returns the domain-separated message signed by the
// curator's Ed25519 private key.
func BundleSigningMessage(payloadSHA256 string) []byte {
	return []byte(CuratorBundleScheme + "\n" + payloadSHA256)
}

// CanonicalPayloadBytes returns the deterministic compact JSON representation
// of a bundle payload whose SHA-256 digest is signed.
func CanonicalPayloadBytes(p CuratorBundlePayload) ([]byte, error) {
	if p.Segments == nil {
		p.Segments = make([]BundleSegment, 0)
	}
	if p.Calibrations == nil {
		p.Calibrations = make([]BundleCalibration, 0)
	}
	return json.Marshal(p)
}

// MarshalCuratorBundle formats a curator bundle as deterministic, Git-diff-friendly
// indented JSON ending with a single trailing newline.
func MarshalCuratorBundle(b CuratorBundle) ([]byte, error) {
	if b.Payload.Segments == nil {
		b.Payload.Segments = make([]BundleSegment, 0)
	}
	if b.Payload.Calibrations == nil {
		b.Payload.Calibrations = make([]BundleCalibration, 0)
	}
	out, err := json.MarshalIndent(b, "", "  ")
	if err != nil {
		return nil, err
	}
	return append(out, '\n'), nil
}

// ExportCuratorBundle exports an active curator's profile, approved endorsed
// segments, and relevant approved calibrations into a deterministically ordered
// bundle signed by priv. priv must match the curator's registered keyId.
func (s *Store) ExportCuratorBundle(ctx context.Context, handleOrID string, priv ed25519.PrivateKey) (CuratorBundle, error) {
	if len(priv) != ed25519.PrivateKeySize {
		return CuratorBundle{}, fmt.Errorf("%w: invalid Ed25519 private key", ErrInvalidBundle)
	}
	pub := priv.Public().(ed25519.PublicKey)
	keyID := signing.KeyID(pub)

	profile, err := s.GetCurator(ctx, strings.TrimSpace(handleOrID))
	if err != nil {
		return CuratorBundle{}, err
	}
	if profile.CuratorID != keyID {
		return CuratorBundle{}, fmt.Errorf("%w: curator %q has keyId %s, signing key is %s",
			ErrBundleKeyMismatch, profile.Handle, profile.CuratorID, keyID)
	}

	segRows, err := s.readDB.QueryContext(ctx, `
		SELECT seg.id, seg.fingerprint, seg.start_ms, seg.end_ms, seg.category, seg.severity, seg.action, ce.locked, seg.duration_ms
		FROM curator_endorsement ce
		JOIN segment seg ON seg.id = ce.segment_id
		WHERE ce.curator_id = ? AND seg.status = 'approved'
		ORDER BY seg.fingerprint ASC, seg.start_ms ASC, seg.end_ms ASC, seg.category ASC, seg.action ASC, seg.id ASC`,
		profile.CuratorID)
	if err != nil {
		return CuratorBundle{}, err
	}
	defer segRows.Close()

	segs := make([]BundleSegment, 0)
	for segRows.Next() {
		var bs BundleSegment
		var locked int
		if err := segRows.Scan(&bs.ID, &bs.Fingerprint, &bs.StartMs, &bs.EndMs, &bs.Category, &bs.Severity, &bs.Action, &locked, &bs.VideoDurationMs); err != nil {
			return CuratorBundle{}, err
		}
		bs.Locked = locked != 0
		segs = append(segs, bs)
	}
	if err := segRows.Err(); err != nil {
		return CuratorBundle{}, err
	}

	calRows, err := s.readDB.QueryContext(ctx, `
		SELECT id, source_fingerprint, target_fingerprint, offset_ms, source_duration_ms, target_duration_ms, anchor_count
		FROM calibration
		WHERE status = 'approved'
		  AND (submitter_id = ?
		       OR target_fingerprint IN (
		           SELECT DISTINCT seg.fingerprint
		           FROM curator_endorsement ce
		           JOIN segment seg ON seg.id = ce.segment_id
		           WHERE ce.curator_id = ? AND seg.status = 'approved'
		       ))
		ORDER BY source_fingerprint ASC, target_fingerprint ASC, offset_ms ASC, id ASC`,
		profile.CuratorID, profile.CuratorID)
	if err != nil {
		return CuratorBundle{}, err
	}
	defer calRows.Close()

	cals := make([]BundleCalibration, 0)
	for calRows.Next() {
		var bc BundleCalibration
		if err := calRows.Scan(&bc.ID, &bc.SourceFingerprint, &bc.TargetFingerprint, &bc.OffsetMs, &bc.SourceDurationMs, &bc.TargetDurationMs, &bc.AnchorCount); err != nil {
			return CuratorBundle{}, err
		}
		cals = append(cals, bc)
	}
	if err := calRows.Err(); err != nil {
		return CuratorBundle{}, err
	}

	sortBundleSegments(segs)
	sortBundleCalibrations(cals)

	payload := CuratorBundlePayload{
		Curator: BundleCuratorProfile{
			Handle:      profile.Handle,
			KeyID:       profile.CuratorID,
			PublicKey:   signing.EncodePublicKey(pub),
			DisplayName: profile.DisplayName,
			Bio:         profile.Description,
		},
		Segments:     segs,
		Calibrations: cals,
	}
	canonical, err := CanonicalPayloadBytes(payload)
	if err != nil {
		return CuratorBundle{}, err
	}
	sum := sha256.Sum256(canonical)
	digest := hex.EncodeToString(sum[:])
	sig := ed25519.Sign(priv, BundleSigningMessage(digest))

	bundle := CuratorBundle{
		Scheme:        CuratorBundleScheme,
		Payload:       payload,
		PayloadSHA256: digest,
		Signature:     base64.StdEncoding.EncodeToString(sig),
	}
	return bundle, nil
}

// VerifyCuratorBundle strictly decodes and cryptographically verifies a signed
// curator bundle. It fails closed on unknown or duplicate JSON fields, trailing
// bytes, malformed metadata, unsorted or duplicate items, keyId/publicKey
// mismatches, payload digest mismatches, or invalid Ed25519 signatures.
func VerifyCuratorBundle(raw []byte) (CuratorBundle, error) {
	if err := rejectDuplicateJSONKeys(raw); err != nil {
		return CuratorBundle{}, fmt.Errorf("%w: %v", ErrInvalidBundle, err)
	}

	dec := json.NewDecoder(bytes.NewReader(raw))
	dec.DisallowUnknownFields()
	var bundle CuratorBundle
	if err := dec.Decode(&bundle); err != nil {
		return CuratorBundle{}, fmt.Errorf("%w: decode: %v", ErrInvalidBundle, err)
	}
	var trailing any
	if err := dec.Decode(&trailing); !errors.Is(err, io.EOF) {
		return CuratorBundle{}, fmt.Errorf("%w: unexpected trailing data", ErrInvalidBundle)
	}

	if bundle.Scheme != CuratorBundleScheme {
		return CuratorBundle{}, fmt.Errorf("%w: unsupported scheme %q", ErrInvalidBundle, bundle.Scheme)
	}
	if bundle.Payload.Segments == nil {
		return CuratorBundle{}, fmt.Errorf("%w: missing segments array", ErrInvalidBundle)
	}
	if bundle.Payload.Calibrations == nil {
		return CuratorBundle{}, fmt.Errorf("%w: missing calibrations array", ErrInvalidBundle)
	}

	cur := bundle.Payload.Curator
	pub, err := signing.ParsePublicKey(cur.PublicKey)
	if err != nil {
		return CuratorBundle{}, fmt.Errorf("%w: invalid curator publicKey", ErrInvalidBundle)
	}
	derivedKeyID := signing.KeyID(pub)
	if !signing.ValidKeyID(cur.KeyID) || cur.KeyID != derivedKeyID {
		return CuratorBundle{}, fmt.Errorf("%w: keyId %q does not match publicKey (%s)", ErrBundleKeyMismatch, cur.KeyID, derivedKeyID)
	}
	if err := ValidateCuratorProfile(CuratorProfile{
		CuratorID:   cur.KeyID,
		Handle:      cur.Handle,
		DisplayName: cur.DisplayName,
		Description: cur.Bio,
	}); err != nil {
		return CuratorBundle{}, fmt.Errorf("%w: %v", ErrInvalidBundle, err)
	}

	seenSegs := make(map[string]struct{}, len(bundle.Payload.Segments))
	for i, seg := range bundle.Payload.Segments {
		if err := validateBundleSegment(seg); err != nil {
			return CuratorBundle{}, fmt.Errorf("%w: segment[%d]: %v", ErrInvalidBundle, i, err)
		}
		if _, dup := seenSegs[seg.ID]; dup {
			return CuratorBundle{}, fmt.Errorf("%w: duplicate segment id %q", ErrInvalidBundle, seg.ID)
		}
		seenSegs[seg.ID] = struct{}{}
		if i > 0 && !bundleSegmentLess(bundle.Payload.Segments[i-1], seg) {
			return CuratorBundle{}, fmt.Errorf("%w: segments are not in canonical sorted order at index %d", ErrInvalidBundle, i)
		}
	}

	seenCals := make(map[string]struct{}, len(bundle.Payload.Calibrations))
	for i, cal := range bundle.Payload.Calibrations {
		if err := validateBundleCalibration(cal); err != nil {
			return CuratorBundle{}, fmt.Errorf("%w: calibration[%d]: %v", ErrInvalidBundle, i, err)
		}
		if _, dup := seenCals[cal.ID]; dup {
			return CuratorBundle{}, fmt.Errorf("%w: duplicate calibration id %q", ErrInvalidBundle, cal.ID)
		}
		seenCals[cal.ID] = struct{}{}
		if i > 0 && !bundleCalibrationLess(bundle.Payload.Calibrations[i-1], cal) {
			return CuratorBundle{}, fmt.Errorf("%w: calibrations are not in canonical sorted order at index %d", ErrInvalidBundle, i)
		}
	}

	if !isLowerHex64(bundle.PayloadSHA256) {
		return CuratorBundle{}, fmt.Errorf("%w: malformed payloadSha256", ErrInvalidBundle)
	}
	canonical, err := CanonicalPayloadBytes(bundle.Payload)
	if err != nil {
		return CuratorBundle{}, fmt.Errorf("%w: canonicalize payload: %v", ErrInvalidBundle, err)
	}
	sum := sha256.Sum256(canonical)
	computed := hex.EncodeToString(sum[:])
	if computed != bundle.PayloadSHA256 {
		return CuratorBundle{}, fmt.Errorf("%w: payloadSha256 mismatch (got %s, computed %s)", ErrInvalidBundle, bundle.PayloadSHA256, computed)
	}

	sig, err := base64.StdEncoding.Strict().DecodeString(bundle.Signature)
	if err != nil || len(sig) != ed25519.SignatureSize {
		return CuratorBundle{}, fmt.Errorf("%w: malformed Ed25519 signature", ErrInvalidBundle)
	}
	if !ed25519.Verify(pub, BundleSigningMessage(computed), sig) {
		return CuratorBundle{}, fmt.Errorf("%w: Ed25519 signature verification failed", ErrInvalidBundle)
	}

	// Enforce exact canonical byte equality so Unicode case-folding quirks in
	// encoding/json (for example "ſegments" vs "segments") or alternate encodings
	// can never smuggle unverified fields past verification.
	reencoded, err := MarshalCuratorBundle(bundle)
	if err != nil {
		return CuratorBundle{}, fmt.Errorf("%w: re-encode: %v", ErrInvalidBundle, err)
	}
	if !bytes.Equal(raw, reencoded) {
		return CuratorBundle{}, fmt.Errorf("%w: bundle is not in canonical JSON encoding", ErrInvalidBundle)
	}

	return bundle, nil
}

func validateBundleSegment(seg BundleSegment) error {
	if !ValidSegmentID(seg.ID) {
		return fmt.Errorf("bad id %q", seg.ID)
	}
	if !ValidFingerprint(seg.Fingerprint) {
		return fmt.Errorf("bad fingerprint %q", seg.Fingerprint)
	}
	if seg.VideoDurationMs <= 0 || seg.VideoDurationMs > MaxDurationMs {
		return fmt.Errorf("videoDurationMs %d out of range", seg.VideoDurationMs)
	}
	if seg.StartMs < 0 || seg.EndMs <= seg.StartMs || seg.EndMs > seg.VideoDurationMs {
		return fmt.Errorf("interval [%d,%d) invalid for duration %d", seg.StartMs, seg.EndMs, seg.VideoDurationMs)
	}
	span := seg.EndMs - seg.StartMs
	if span > MaxSpanMs || span*100 > seg.VideoDurationMs*MaxSpanPercent {
		return fmt.Errorf("span %d ms exceeds limit for duration %d ms", span, seg.VideoDurationMs)
	}
	if !ValidCategory(seg.Category) {
		return fmt.Errorf("unknown category %q", seg.Category)
	}
	if seg.Severity < 0 || seg.Severity > 3 {
		return fmt.Errorf("severity %d out of range", seg.Severity)
	}
	if !ValidAction(seg.Action) {
		return fmt.Errorf("unknown action %q", seg.Action)
	}
	return nil
}

func validateBundleCalibration(cal BundleCalibration) error {
	if !ValidSegmentID(cal.ID) {
		return fmt.Errorf("bad calibration id %q", cal.ID)
	}
	return ValidateCalibration(Calibration{
		ID:                cal.ID,
		SourceFingerprint: cal.SourceFingerprint,
		TargetFingerprint: cal.TargetFingerprint,
		OffsetMs:          cal.OffsetMs,
		SourceDurationMs:  cal.SourceDurationMs,
		TargetDurationMs:  cal.TargetDurationMs,
		AnchorCount:       cal.AnchorCount,
	})
}

func bundleSegmentLess(a, b BundleSegment) bool {
	if a.Fingerprint != b.Fingerprint {
		return a.Fingerprint < b.Fingerprint
	}
	if a.StartMs != b.StartMs {
		return a.StartMs < b.StartMs
	}
	if a.EndMs != b.EndMs {
		return a.EndMs < b.EndMs
	}
	if a.Category != b.Category {
		return a.Category < b.Category
	}
	if a.Action != b.Action {
		return a.Action < b.Action
	}
	return a.ID < b.ID
}

func sortBundleSegments(segs []BundleSegment) {
	sort.Slice(segs, func(i, j int) bool {
		return bundleSegmentLess(segs[i], segs[j])
	})
}

func bundleCalibrationLess(a, b BundleCalibration) bool {
	if a.SourceFingerprint != b.SourceFingerprint {
		return a.SourceFingerprint < b.SourceFingerprint
	}
	if a.TargetFingerprint != b.TargetFingerprint {
		return a.TargetFingerprint < b.TargetFingerprint
	}
	if a.OffsetMs != b.OffsetMs {
		return a.OffsetMs < b.OffsetMs
	}
	return a.ID < b.ID
}

func sortBundleCalibrations(cals []BundleCalibration) {
	sort.Slice(cals, func(i, j int) bool {
		return bundleCalibrationLess(cals[i], cals[j])
	})
}

func isLowerHex64(s string) bool {
	if len(s) != 64 {
		return false
	}
	for i := 0; i < len(s); i++ {
		c := s[i]
		if !(c >= '0' && c <= '9' || c >= 'a' && c <= 'f') {
			return false
		}
	}
	return true
}

// rejectDuplicateJSONKeys walks the JSON token stream and rejects any object
// containing duplicate keys (case-insensitively) to prevent key smuggling.
func rejectDuplicateJSONKeys(raw []byte) error {
	dec := json.NewDecoder(bytes.NewReader(raw))
	if err := checkJSONValue(dec, 0); err != nil {
		return err
	}
	if _, err := dec.Token(); !errors.Is(err, io.EOF) {
		return errors.New("unexpected trailing tokens")
	}
	return nil
}

func checkJSONValue(dec *json.Decoder, depth int) error {
	if depth > 32 {
		return errors.New("JSON nesting too deep")
	}
	tok, err := dec.Token()
	if err != nil {
		return err
	}
	delim, ok := tok.(json.Delim)
	if !ok {
		return nil
	}
	switch delim {
	case '{':
		seen := make(map[string]struct{})
		for dec.More() {
			keyTok, err := dec.Token()
			if err != nil {
				return err
			}
			key, ok := keyTok.(string)
			if !ok {
				return errors.New("expected string object key")
			}
			lower := strings.ToLower(key)
			if _, dup := seen[lower]; dup {
				return fmt.Errorf("duplicate JSON key %q", key)
			}
			seen[lower] = struct{}{}
			if err := checkJSONValue(dec, depth+1); err != nil {
				return err
			}
		}
		endTok, err := dec.Token()
		if err != nil {
			return err
		}
		if endTok != json.Delim('}') {
			return errors.New("expected closing '}'")
		}
	case '[':
		for dec.More() {
			if err := checkJSONValue(dec, depth+1); err != nil {
				return err
			}
		}
		endTok, err := dec.Token()
		if err != nil {
			return err
		}
		if endTok != json.Delim(']') {
			return errors.New("expected closing ']'")
		}
	default:
		return fmt.Errorf("unexpected delimiter %v", delim)
	}
	return nil
}
