package main

import (
	"context"
	"crypto/tls"
	"crypto/x509"
	"fmt"
	"io"
	"log"
	"net"
	"net/http"
	"os"
	"path/filepath"
	"strings"
	"time"

	"tailscale.com/tsnet"
)

// fixtureState locates the disposable Headscale fixture directory. It mirrors
// tests/tailnet/fixture_state.py: an explicit override, then PODISH_ARTIFACTS,
// then the repository's gitignored artifacts/ directory found by walking up
// from the working directory. Nothing is stored under /tmp, which a reboot and
// macOS pruning both clear.
func fixtureState() string {
	if dir := os.Getenv("PODISH_TAILNET_DIR"); dir != "" {
		return dir
	}
	cwd, err := os.Getwd()
	if err != nil {
		log.Fatal("working directory: ", err)
	}
	for dir := cwd; ; {
		if _, err := os.Stat(filepath.Join(dir, "tests", "tailnet", "fixture_state.py")); err == nil {
			artifacts := os.Getenv("PODISH_ARTIFACTS")
			if artifacts == "" {
				artifacts = filepath.Join(dir, "artifacts")
			}
			return filepath.Join(artifacts, "tailnet")
		}
		parent := filepath.Dir(dir)
		if parent == dir {
			log.Fatal("cannot locate the fixture state; set PODISH_TAILNET_DIR")
		}
		dir = parent
	}
}

func main() {
	dir := fixtureState()
	// Trust only the local fixture cert in this process, no system trust changes.
	pem, err := os.ReadFile(filepath.Join(dir, "cert.pem"))
	if err != nil {
		log.Fatal("read fixture certificate")
	}
	roots := x509.NewCertPool()
	if !roots.AppendCertsFromPEM(pem) {
		log.Fatal("fixture certificate")
	}
	x509.SetFallbackRoots(roots)
	auth, err := os.ReadFile(filepath.Join(dir, "preauth-key"))
	if err != nil {
		log.Fatal("read fixture credential")
	}
	authKey := strings.TrimSpace(string(auth))
	for i := range auth {
		auth[i] = 0
	}
	s := &tsnet.Server{Dir: filepath.Join(dir, "official-peer", "tsnet-state"),
		Hostname: "podish-official-echo", ControlURL: "https://127.0.0.1:18443", AuthKey: authKey,
		Logf: func(f string, a ...any) {
			line := fmt.Sprintf(f, a...)
			if strings.Contains(line, authKey) {
				return
			}
			if strings.Contains(line, "derp") || strings.Contains(line, "error") || strings.Contains(line, "control:") {
				log.Print(line)
			}
		}}
	defer s.Close()
	ctx, cancel := context.WithTimeout(context.Background(), 30*time.Second)
	defer cancel()
	state, err := s.Up(ctx)
	if err != nil {
		log.Fatal("tsnet up: ", err)
	}
	log.Printf("OFFICIAL_READY IPs=%v node=%v", state.TailscaleIPs, state.Self.PublicKey)
	// Two listeners inside the same tsnet node serve HTTP. The guest's WebView
	// opens them and this process logs the request line and User-Agent, which is
	// server-side proof that the request left the guest over the tailnet,
	// independent of any screenshot or Chromium log. The :80 one exists so a cleartext control
	// request can be matched to the exact page it produced (unique marker) and to
	// a server-side record of the User-Agent, without any redirect hop: one page,
	// one marker, one log line. The listener port is part of the log so the two
	// endpoints cannot be confused after the fact.
	handler := func(port string) http.Handler {
		mux := http.NewServeMux()
		mux.HandleFunc("/", func(w http.ResponseWriter, r *http.Request) {
			if r.TLS != nil {
				log.Printf("HTTPS_RX port=%s tls=0x%04x proto=%s method=%s uri=%q host=%q ua=%q remote=%v",
					port, r.TLS.Version, r.Proto, r.Method, r.RequestURI, r.Host, r.UserAgent(), r.RemoteAddr)
			} else {
				log.Printf("HTTP_RX port=%s method=%s uri=%q host=%q ua=%q remote=%v",
					port, r.Method, r.RequestURI, r.Host, r.UserAgent(), r.RemoteAddr)
			}
			marker := "PODISH_HTTP" + port + "_MARKER"
			if r.TLS != nil {
				marker = "PODISH_HTTPS" + port + "_MARKER"
			}
			w.Header().Set("Content-Type", "text/html; charset=utf-8")
			w.Header().Set("Cache-Control", "no-store")
			n, writeErr := io.WriteString(w, "<!doctype html><meta charset=utf-8>"+
				"<title>podish tailnet fixture</title>"+
				"<h1>podish tailnet fixture</h1><p>request received</p>"+
				"<p id=marker>"+marker+"</p>\n")
			if r.TLS != nil {
				// The handler accepted the bytes; this is not proof that
				// the response has reached or rendered on the guest.
				log.Printf("HTTPS_TX port=%s bytes=%d err=%v remote=%v", port, n, writeErr, r.RemoteAddr)
			}
		})
		return mux
	}
	for _, port := range []string{"8080", "80"} {
		ln, err := s.Listen("tcp", ":"+port)
		if err != nil {
			log.Fatalf("http listen :%s: %v", port, err)
		}
		defer ln.Close()
		srv := &http.Server{Handler: handler(port),
			ErrorLog: log.New(os.Stderr, "http: ", 0)}
		log.Printf("OFFICIAL_HTTP_READY port=%s IPs=%v", port, state.TailscaleIPs)
		go func(port string, ln net.Listener, srv *http.Server) {
			if err := srv.Serve(ln); err != nil {
				log.Printf("http serve :%s stopped: %v", port, err)
			}
		}(port, ln, srv)
	}
	// Optional HTTPS endpoint on the disposable, isolated tailnet. The
	// leaf and CA come from https_fixture.py; the guest verifies TLS
	// using that test CA only. Neither the server key nor CA key is served.
	cert, key := os.Getenv("PODISH_HTTPS_FIXTURE_CERT"), os.Getenv("PODISH_HTTPS_FIXTURE_KEY")
	if (cert == "") != (key == "") {
		log.Fatal("HTTPS fixture requires both a certificate and a key")
	}
	if cert != "" {
		pair, err := tls.LoadX509KeyPair(cert, key)
		if err != nil {
			log.Fatal("HTTPS fixture certificate/key not usable: ", err)
		}
		ln, err := s.Listen("tcp", ":443")
		if err != nil {
			log.Fatal("HTTPS fixture listen: ", err)
		}
		defer ln.Close()
		srv := &http.Server{Handler: handler("443"),
			TLSConfig: &tls.Config{Certificates: []tls.Certificate{pair}, MinVersion: tls.VersionTLS12},
			ErrorLog:  log.New(os.Stderr, "https: ", 0)}
		log.Printf("OFFICIAL_HTTPS_READY port=443 IPs=%v", state.TailscaleIPs)
		go func() {
			if err := srv.ServeTLS(ln, "", ""); err != nil && err != http.ErrServerClosed {
				log.Printf("https serve :443 stopped: %v", err)
			}
		}()
	}
	ln, err := s.Listen("tcp", ":9000")
	if err != nil {
		log.Fatal("listen: ", err)
	}
	defer ln.Close()
	for {
		c, err := ln.Accept()
		if err != nil {
			log.Fatal(err)
		}
		go func(c net.Conn) {
			defer c.Close()
			started := time.Now()
			_ = c.SetDeadline(time.Now().Add(30 * time.Second))
			buf := make([]byte, 4096)
			n, err := c.Read(buf)
			if n > 0 {
				log.Printf("ECHO_RX remote=%v bytes=%d payload=%q", c.RemoteAddr(), n, buf[:n])
				total, wr := c.Write(buf[:n])
				log.Printf("ECHO_TX bytes=%d elapsed=%s err=%v", total, time.Since(started), wr)
			}
			if err != nil && err != io.EOF {
				log.Printf("read error: %v", err)
			}
		}(c)
	}
}
