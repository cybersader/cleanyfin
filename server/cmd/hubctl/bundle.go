package main

import (
	"context"
	"flag"
	"fmt"
	"io"
	"os"
	"strings"

	"github.com/cybersader/cleanyfin/server/internal/store"
)

const maxBundleBytes = 64 << 20

func exportBundle(args []string, stdout, stderr io.Writer) int {
	fs := flag.NewFlagSet("export-bundle", flag.ContinueOnError)
	fs.SetOutput(stderr)
	dbPath := fs.String("db", "", "hub or mirror SQLite database path (required)")
	curator := fs.String("curator", "", "curator handle or ed25519 key id (required)")
	keyPath := fs.String("key", "", "curator PKCS#8 PEM private key file (required)")
	outPath := fs.String("out", "", "output JSON bundle file path, or '-' for stdout (required)")
	if err := fs.Parse(args); err != nil {
		return 2
	}
	if strings.TrimSpace(*dbPath) == "" || strings.TrimSpace(*curator) == "" || strings.TrimSpace(*keyPath) == "" || strings.TrimSpace(*outPath) == "" || fs.NArg() != 0 {
		fmt.Fprintln(stderr, "export-bundle: -db FILE, -curator HANDLE|KEYID, -key FILE, and -out FILE are required")
		return 2
	}

	if _, err := os.Stat(*dbPath); err != nil {
		fmt.Fprintln(stderr, "export-bundle: db:", err)
		return 1
	}
	priv, err := loadKey(*keyPath)
	if err != nil {
		fmt.Fprintln(stderr, "export-bundle:", err)
		return 1
	}

	st, err := store.Open(*dbPath)
	if err != nil {
		fmt.Fprintln(stderr, "export-bundle: open db:", err)
		return 1
	}
	defer st.Close()

	bundle, err := st.ExportCuratorBundle(context.Background(), *curator, priv)
	if err != nil {
		fmt.Fprintln(stderr, "export-bundle:", err)
		return 1
	}
	raw, err := store.MarshalCuratorBundle(bundle)
	if err != nil {
		fmt.Fprintln(stderr, "export-bundle: encode:", err)
		return 1
	}

	if *outPath == "-" {
		if _, err := stdout.Write(raw); err != nil {
			fmt.Fprintln(stderr, "export-bundle: write stdout:", err)
			return 1
		}
		return 0
	}

	if err := os.WriteFile(*outPath, raw, 0o644); err != nil {
		fmt.Fprintln(stderr, "export-bundle: write file:", err)
		return 1
	}
	fmt.Fprintf(stdout, "exported %s for @%s (%s): %d segments, %d calibrations, sha256=%s -> %s\n",
		bundle.Scheme, bundle.Payload.Curator.Handle, bundle.Payload.Curator.KeyID,
		len(bundle.Payload.Segments), len(bundle.Payload.Calibrations), bundle.PayloadSHA256, *outPath)
	return 0
}

func verifyBundle(args []string, stdin io.Reader, stdout, stderr io.Writer) int {
	fs := flag.NewFlagSet("verify-bundle", flag.ContinueOnError)
	fs.SetOutput(stderr)
	inPath := fs.String("in", "", "curator bundle JSON file path, or '-' for stdin (required)")
	if err := fs.Parse(args); err != nil {
		return 2
	}
	if strings.TrimSpace(*inPath) == "" || fs.NArg() != 0 {
		fmt.Fprintln(stderr, "verify-bundle: -in FILE is required")
		return 2
	}

	var r io.Reader
	if *inPath == "-" {
		r = stdin
	} else {
		f, err := os.Open(*inPath)
		if err != nil {
			fmt.Fprintln(stderr, "verify-bundle:", err)
			return 1
		}
		defer f.Close()
		r = f
	}
	raw, err := io.ReadAll(io.LimitReader(r, maxBundleBytes+1))
	if err != nil {
		fmt.Fprintln(stderr, "verify-bundle: read:", err)
		return 1
	}
	if len(raw) > maxBundleBytes {
		fmt.Fprintf(stderr, "verify-bundle: bundle exceeds %d byte limit\n", maxBundleBytes)
		return 1
	}

	bundle, err := store.VerifyCuratorBundle(raw)
	if err != nil {
		fmt.Fprintln(stderr, "verify-bundle:", err)
		return 1
	}
	fmt.Fprintf(stdout, "verified %s: @%s (%s), %d segments, %d calibrations, sha256=%s\n",
		bundle.Scheme, bundle.Payload.Curator.Handle, bundle.Payload.Curator.KeyID,
		len(bundle.Payload.Segments), len(bundle.Payload.Calibrations), bundle.PayloadSHA256)
	return 0
}
