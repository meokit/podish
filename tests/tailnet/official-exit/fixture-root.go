// This file is included only in a disposable copy of the pinned tailscaled
// module for the local fixture. No forwarding or protocol changes.
// Production tailscaled continues to use its normal system trust store.
package main

import (
	"crypto/x509"
	"log"
	"os"
)

func init() {
	name := os.Getenv("PODISH_FIXTURE_CERT")
	if name == "" {
		log.Fatal("PODISH_FIXTURE_CERT is required for this local diagnostic build")
	}
	pem, err := os.ReadFile(name)
	if err != nil {
		log.Fatal("read fixture certificate")
	}
	pool := x509.NewCertPool()
	if !pool.AppendCertsFromPEM(pem) {
		log.Fatal("invalid fixture certificate")
	}
	// With GODEBUG=x509usefallbackroots=1 this process uses exactly this
	// provided trust anchor and still performs normal x509 verification.
	x509.SetFallbackRoots(pool)
}
