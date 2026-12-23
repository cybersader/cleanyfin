// Command hubctl creates hub signing keys and sends signed requests, so an
// operator can moderate a cleanyfin hub without writing signing code.
//
//	hubctl keygen -out moderator.pem
//	    Writes a new Ed25519 key (PKCS#8 PEM, mode 0600, never overwriting) and
//	    prints its public key and key id. Put the public key in
//	    CLEANYFIN_MODERATOR_KEYS to make it a moderator.
//	hubctl pubkey -key moderator.pem
//	    Prints the public key and key id of an existing key. Keys made with
//	    `openssl genpkey -algorithm ed25519` work too.
//	hubctl send -key moderator.pem [-hub URL] METHOD PATH [BODY | @file | -]
//	    Signs and sends one request (cleanyfin-request-v1). PATH is the hub
//	    route, e.g. /api/v1/segments/<id>/status. The hub URL defaults to
//	    $CLEANYFIN_HUB or http://localhost:8080. Exits 1 on a non-2xx reply.
//
// Example: approve a segment.
//
//	hubctl send -key moderator.pem POST /api/v1/segments/<id>/status '{"status":"approved"}'
package main

import (
	"bytes"
	"crypto/ed25519"
	"crypto/rand"
	"crypto/x509"
	"encoding/pem"
	"errors"
	"flag"
	"fmt"
	"io"
	"net/http"
	"os"
	"strings"
	"time"

	"github.com/cybersader/cleanyfin/server/internal/signing"
)

const maxBody = 256 << 10

func main() { os.Exit(run(os.Args[1:], os.Stdin, os.Stdout, os.Stderr, os.Getenv)) }

func run(args []string, stdin io.Reader, stdout, stderr io.Writer, getenv func(string) string) int {
	if len(args) == 0 {
		usage(stderr)
		return 2
	}
	switch args[0] {
	case "keygen":
		return keygen(args[1:], stdout, stderr)
	case "pubkey":
		return pubkey(args[1:], stdout, stderr)
	case "send":
		return send(args[1:], stdin, stdout, stderr, getenv)
	case "backup":
		return backup(args[1:], stdout, stderr)
	case "sync-mirror":
		return syncMirror(args[1:], stdout, stderr, getenv)
	case "export-bundle":
		return exportBundle(args[1:], stdout, stderr)
	case "verify-bundle":
		return verifyBundle(args[1:], stdin, stdout, stderr)
	default:
		usage(stderr)
		return 2
	}
}

func usage(w io.Writer) {
	fmt.Fprintln(w, `usage:
  hubctl keygen -out FILE
  hubctl pubkey -key FILE
  hubctl send -key FILE [-hub URL] METHOD PATH [BODY | @file | -]
  hubctl backup -db FILE -out FILE
  hubctl sync-mirror -source URL -db FILE [-limit N] [-max-pages N]
  hubctl export-bundle -db FILE -curator HANDLE|KEYID -key FILE -out FILE
  hubctl verify-bundle -in FILE`)
}

func keygen(args []string, stdout, stderr io.Writer) int {
	fs := flag.NewFlagSet("keygen", flag.ContinueOnError)
	fs.SetOutput(stderr)
	out := fs.String("out", "", "file to write the new private key to (required, never overwritten)")
	if err := fs.Parse(args); err != nil {
		return 2
	}
	if *out == "" || fs.NArg() != 0 {
		fmt.Fprintln(stderr, "keygen: -out FILE is required")
		return 2
	}
	pub, priv, err := ed25519.GenerateKey(rand.Reader)
	if err != nil {
		fmt.Fprintln(stderr, "keygen:", err)
		return 1
	}
	der, err := x509.MarshalPKCS8PrivateKey(priv)
	if err != nil {
		fmt.Fprintln(stderr, "keygen:", err)
		return 1
	}
	f, err := os.OpenFile(*out, os.O_WRONLY|os.O_CREATE|os.O_EXCL, 0o600)
	if err != nil {
		fmt.Fprintln(stderr, "keygen:", err)
		return 1
	}
	if err := pem.Encode(f, &pem.Block{Type: "PRIVATE KEY", Bytes: der}); err != nil {
		f.Close()
		fmt.Fprintln(stderr, "keygen:", err)
		return 1
	}
	if err := f.Close(); err != nil {
		fmt.Fprintln(stderr, "keygen:", err)
		return 1
	}
	printKey(stdout, pub)
	return 0
}

func pubkey(args []string, stdout, stderr io.Writer) int {
	fs := flag.NewFlagSet("pubkey", flag.ContinueOnError)
	fs.SetOutput(stderr)
	keyPath := fs.String("key", "", "private key file (required)")
	if err := fs.Parse(args); err != nil {
		return 2
	}
	priv, err := loadKey(*keyPath)
	if err != nil {
		fmt.Fprintln(stderr, "pubkey:", err)
		return 1
	}
	printKey(stdout, priv.Public().(ed25519.PublicKey))
	return 0
}

func printKey(w io.Writer, pub ed25519.PublicKey) {
	fmt.Fprintf(w, "public key: %s\nkey id:     %s\n", signing.EncodePublicKey(pub), signing.KeyID(pub))
}

func loadKey(path string) (ed25519.PrivateKey, error) {
	if path == "" {
		return nil, errors.New("-key FILE is required")
	}
	data, err := os.ReadFile(path)
	if err != nil {
		return nil, err
	}
	block, _ := pem.Decode(data)
	if block == nil || block.Type != "PRIVATE KEY" {
		return nil, fmt.Errorf("%s: not a PKCS#8 PEM private key", path)
	}
	k, err := x509.ParsePKCS8PrivateKey(block.Bytes)
	if err != nil {
		return nil, fmt.Errorf("%s: %w", path, err)
	}
	priv, ok := k.(ed25519.PrivateKey)
	if !ok {
		return nil, fmt.Errorf("%s: not an Ed25519 key", path)
	}
	return priv, nil
}

func send(args []string, stdin io.Reader, stdout, stderr io.Writer, getenv func(string) string) int {
	fs := flag.NewFlagSet("send", flag.ContinueOnError)
	fs.SetOutput(stderr)
	keyPath := fs.String("key", "", "private key file (required)")
	defaultHub := getenv("CLEANYFIN_HUB")
	if defaultHub == "" {
		defaultHub = "http://localhost:8080"
	}
	hub := fs.String("hub", defaultHub, "hub base URL")
	timeout := fs.Duration("timeout", 15*time.Second, "request timeout")
	if err := fs.Parse(args); err != nil {
		return 2
	}
	if fs.NArg() < 2 || fs.NArg() > 3 {
		usage(stderr)
		return 2
	}
	method, path := strings.ToUpper(fs.Arg(0)), fs.Arg(1)
	route, _, query := strings.Cut(path, "?")
	if !strings.HasPrefix(path, "/") || strings.Contains(path, "#") || (query && method != http.MethodGet) {
		fmt.Fprintln(stderr, "send: PATH must be a hub route like /api/v1/segments, with queries allowed only for GET")
		return 2
	}
	priv, err := loadKey(*keyPath)
	if err != nil {
		fmt.Fprintln(stderr, "send:", err)
		return 1
	}
	var body []byte
	if fs.NArg() == 3 {
		if body, err = readBody(fs.Arg(2), stdin); err != nil {
			fmt.Fprintln(stderr, "send:", err)
			return 1
		}
	}
	req, err := http.NewRequest(method, strings.TrimRight(*hub, "/")+path, bytes.NewReader(body))
	if err != nil {
		fmt.Fprintln(stderr, "send:", err)
		return 1
	}
	if len(body) > 0 {
		req.Header.Set("Content-Type", "application/json")
	}
	signing.Sign(req.Header, priv, method, route, body, time.Now(), signing.NewNonce())
	resp, err := (&http.Client{Timeout: *timeout}).Do(req)
	if err != nil {
		fmt.Fprintln(stderr, "send:", err)
		return 1
	}
	defer resp.Body.Close()
	fmt.Fprintln(stderr, "HTTP", resp.Status)
	if _, err := io.Copy(stdout, io.LimitReader(resp.Body, 16<<20)); err != nil {
		fmt.Fprintln(stderr, "send:", err)
		return 1
	}
	if resp.StatusCode < 200 || resp.StatusCode > 299 {
		return 1
	}
	return 0
}

// readBody resolves the BODY argument: "-" reads stdin, "@file" reads a file,
// anything else is the body itself.
func readBody(arg string, stdin io.Reader) ([]byte, error) {
	var r io.Reader
	switch {
	case arg == "-":
		r = stdin
	case strings.HasPrefix(arg, "@"):
		f, err := os.Open(arg[1:])
		if err != nil {
			return nil, err
		}
		defer f.Close()
		r = f
	default:
		return []byte(arg), nil
	}
	b, err := io.ReadAll(io.LimitReader(r, maxBody+1))
	if err != nil {
		return nil, err
	}
	if len(b) > maxBody {
		return nil, fmt.Errorf("body is larger than %d bytes", maxBody)
	}
	return b, nil
}
