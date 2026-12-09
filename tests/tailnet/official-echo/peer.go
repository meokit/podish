package main

import (
	"context"
	"crypto/x509"
	"fmt"
	"io"
	"log"
	"net"
	"os"
	"strings"
	"time"

	"tailscale.com/tsnet"
)

func main() {
	// Trust only the local fixture cert in this process, no system trust changes.
	pem, err := os.ReadFile("/tmp/podish-tailnet/cert.pem")
	if err != nil {
		log.Fatal("read fixture certificate")
	}
	roots := x509.NewCertPool()
	if !roots.AppendCertsFromPEM(pem) {
		log.Fatal("fixture certificate")
	}
	x509.SetFallbackRoots(roots)
	auth, err := os.ReadFile("/tmp/podish-tailnet/preauth-key")
	if err != nil {
		log.Fatal("read fixture credential")
	}
	authKey := strings.TrimSpace(string(auth))
	for i := range auth {
		auth[i] = 0
	}
	s := &tsnet.Server{Dir: "/tmp/podish-tailnet/official-peer/tsnet-state",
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
