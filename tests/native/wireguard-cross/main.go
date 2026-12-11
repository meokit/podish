package main

/*
#include <stdint.h>
#include <stddef.h>
extern uintptr_t fiber_wg_peer_add(const uint8_t*, const uint8_t*, const uint8_t*, uint16_t, uint32_t);
extern void fiber_wg_peer_destroy(uintptr_t);
extern int32_t fiber_wg_encapsulate(uintptr_t,const uint8_t*,size_t,uint8_t*,size_t,size_t*);
extern int32_t fiber_wg_decapsulate(uintptr_t,const uint8_t*,size_t,uint8_t*,size_t,size_t*);
*/
import "C"
import (
	"bytes"
	"crypto/rand"
	"encoding/hex"
	"fmt"
	"net/netip"
	"time"
	"unsafe"

	"golang.org/x/crypto/curve25519"
	"golang.zx2c4.com/wireguard/conn"
	"golang.zx2c4.com/wireguard/conn/bindtest"
	"golang.zx2c4.com/wireguard/device"
	"golang.zx2c4.com/wireguard/tun/tuntest"
)

func must(b bool, msg string) {
	if !b {
		panic(msg)
	}
}
func ptr(b []byte) *C.uint8_t { return (*C.uint8_t)(unsafe.Pointer(&b[0])) }
func rust(h C.uintptr_t, in []byte, enc bool, expected int) []byte {
	out := make([]byte, 1312)
	var n C.size_t
	var rc C.int32_t
	if enc {
		rc = C.fiber_wg_encapsulate(h, ptr(in), C.size_t(len(in)), ptr(out), C.size_t(len(out)), &n)
	} else {
		rc = C.fiber_wg_decapsulate(h, ptr(in), C.size_t(len(in)), ptr(out), C.size_t(len(out)), &n)
	}
	must(int(rc) == expected, fmt.Sprintf("rust rc=%d expected=%d", rc, expected))
	return out[:int(n)]
}
func main() {
	var a, b [32]byte
	_, e := rand.Read(a[:])
	must(e == nil, "entropy A")
	_, e = rand.Read(b[:])
	must(e == nil, "entropy B")
	pa, e := curve25519.X25519(a[:], curve25519.Basepoint)
	must(e == nil, "public A")
	pb, e := curve25519.X25519(b[:], curve25519.Basepoint)
	must(e == nil, "public B")
	h := C.fiber_wg_peer_add(ptr(a[:]), ptr(pb), nil, 0, 1)
	must(h != 0, "rust peer create")
	defer C.fiber_wg_peer_destroy(h)
	// Both I/O endpoints are the upstream in-memory test fixtures. No socket or
	// OS network device is opened. The Go device still runs its real Noise engine.
	binds := bindtest.NewChannelBinds()
	t := tuntest.NewChannelTUN()
	dev := device.NewDevice(t.TUN(), binds[0], device.NewLogger(device.LogLevelSilent, ""))
	defer dev.Close()
	e = dev.IpcSet("private_key=" + hex.EncodeToString(b[:]) + "\npublic_key=" + hex.EncodeToString(pa) + "\nallowed_ip=10.0.0.1/32\nendpoint=127.0.0.1:1\n")
	must(e == nil, "Go configure")
	e = dev.Up()
	must(e == nil, "Go up")
	recvFns, _, e := binds[1].Open(0)
	must(e == nil, "test bind open")
	defer binds[1].Close()
	ep, e := binds[1].ParseEndpoint("127.0.0.1:2")
	must(e == nil, "test endpoint")
	ch := make(chan []byte, 8)
	for _, fn := range recvFns {
		go func(fn conn.ReceiveFunc) {
			for {
				buf := make([]byte, 2048)
				sizes := make([]int, 1)
				eps := make([]conn.Endpoint, 1)
				n, e := fn([][]byte{buf}, sizes, eps)
				if e != nil {
					return
				}
				if n == 1 {
					ch <- buf[:sizes[0]]
				}
			}
		}(fn)
	}
	send := func(w []byte) { must(binds[1].Send([][]byte{w}, ep) == nil, "send") }
	receive := func() []byte {
		select {
		case w := <-ch:
			return w
		case <-time.After(5 * time.Second):
			panic("wire reply timeout")
		}
	}
	ipA := netip.MustParseAddr("10.0.0.1")
	ipB := netip.MustParseAddr("10.0.0.2")
	req := tuntest.Ping(ipB, ipA)
	reply := tuntest.Ping(ipA, ipB)
	init := rust(h, req, true, 4)
	must(len(init) == 148, "init size")
	send(init)
	response := receive()
	must(len(response) == 92 && response[0] == 2, "response")
	confirmation := rust(h, response, false, 1)
	must(len(confirmation) == 32, "confirmation")
	send(confirmation)
	data := rust(h, req, true, 1)
	send(data)
	select {
	case got := <-t.Inbound:
		must(bytes.Equal(got, req), "Go inbound differs")
	case <-time.After(5 * time.Second):
		panic("Go inbound timeout")
	}
	select {
	case t.Outbound <- reply:
	case <-time.After(5 * time.Second):
		panic("Go outbound timeout")
	}
	wireBack := receive()
	must(wireBack[0] == 4, "Go data type")
	got := rust(h, wireBack, false, 2)
	must(bytes.Equal(got, reply), "Rust inbound differs")
	fmt.Printf("PASS cross-implementation Rust BoringTun <-> wireguard-go handshake=%d/%d/%d rustIP=%d rustWire=%d goIP=%d goWire=%d payloads=identical in-memory bind/TUN\n", len(init), len(response), len(confirmation), len(req), len(data), len(reply), len(wireBack))
}
