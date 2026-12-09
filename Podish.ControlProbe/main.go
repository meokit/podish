//go:build js && wasm

// An explicit local-only control-plane diagnostic, not a product network pump.
// Reuse Tailscale's official Noise and transport framing rather than implementing crypto.
package main

import (
	"bytes"
	"context"
	"encoding/base64"
	"encoding/binary"
	"encoding/json"
	"fmt"
	"io"
	"net"
	"net/http"
	"net/url"
	"sort"
	"strings"
	"syscall/js"
	"time"

	"github.com/coder/websocket"
	"golang.org/x/net/http2"
	"tailscale.com/control/controlbase"
	"tailscale.com/control/ts2021"
	"tailscale.com/net/wsconn"
	"tailscale.com/tailcfg"
	"tailscale.com/types/key"
)

const maxBody = 8 << 20
const localURL = "https://localhost:18443"

type nodeSummary struct {
	NodeKey   string   `json:"NodeKey"`
	StableID  string   `json:"StableID"`
	Name      string   `json:"Name"`
	Addresses []string `json:"Addresses"`
}

type relaySummary struct {
	RegionID   int    `json:"RegionID"`
	RegionCode string `json:"RegionCode"`
	RegionName string `json:"RegionName"`
	URL        string `json:"URL"`
}

type mapSummary struct {
	Node    nodeSummary    `json:"Node"`
	DERPMap []relaySummary `json:"DERPMap"`
	Peers   []nodeSummary  `json:"Peers"`
}

type registration struct {
	Status            int    `json:"httpStatus"`
	MachineAuthorized bool   `json:"machineAuthorized"`
	AuthURLPresent    bool   `json:"authURLPresent"`
	AuthURL           string `json:"authURL,omitempty"`
	Error             string `json:"error,omitempty"`
}

type nodeResult struct {
	Hostname      string       `json:"hostname"`
	MachinePublic string       `json:"machinePublic"`
	NodePublic    string       `json:"nodePublic"`
	ControlPublic string       `json:"controlPublic"`
	NoiseVersion  int          `json:"noiseVersion"`
	WebSocket     string       `json:"websocketProtocol"`
	Register      registration `json:"register"`
	Netmap        *mapSummary  `json:"netmap,omitempty"`
}

type client struct {
	conn    *ts2021.Conn
	h2      *http2.ClientConn
	machine key.MachinePrivate
	node    key.NodePrivate
	disco   key.DiscoPrivate
	host    *tailcfg.Hostinfo
	result  nodeResult
}

func (c *client) close() {
	if c.h2 != nil {
		_ = c.h2.Close()
	}
	if c.conn != nil {
		_ = c.conn.Close()
	}
}

// Only this controlled fixture is accepted. No SaaS, external auth or key discovery.
func connect(ctx context.Context, server key.MachinePublic, hostname string) (*client, error) {
	c := &client{machine: key.NewMachine(), node: key.NewNode(), disco: key.NewDisco(),
		host: &tailcfg.Hostinfo{Hostname: hostname, OS: "js", IPNVersion: "1.92.5"}}
	c.result.Hostname = hostname
	c.result.MachinePublic = c.machine.Public().String()
	c.result.NodePublic = c.node.Public().String()
	c.result.ControlPublic = server.String()

	// Mirrors control/controlhttp/client_js.go, but explicitly specifies the
	// non-standard TLS port in the websocket URL. Only the browser sets Upgrade.
	init, finish, err := controlbase.ClientDeferred(c.machine, server, uint16(tailcfg.CurrentCapabilityVersion))
	if err != nil {
		return nil, fmt.Errorf("Noise initiation: %T", err)
	}
	u := url.URL{Scheme: "wss", Host: "localhost:18443", Path: "/ts2021",
		RawQuery: url.Values{"X-Tailscale-Handshake": {base64.StdEncoding.EncodeToString(init)}}.Encode()}
	ws, _, err := websocket.Dial(ctx, u.String(), &websocket.DialOptions{
		Subprotocols: []string{"tailscale-control-protocol"},
	})
	if err != nil {
		// Do not echo a URL carrying handshake bytes, or secret request data.
		return nil, fmt.Errorf("WebSocket dial: %T", err)
	}
	c.result.WebSocket = ws.Subprotocol()
	if c.result.WebSocket != "tailscale-control-protocol" {
		ws.CloseNow()
		return nil, fmt.Errorf("control WebSocket subprotocol rejected")
	}
	raw := wsconn.NetConn(ctx, ws, websocket.MessageBinary, u.String())
	noise, err := finish(ctx, raw)
	if err != nil {
		raw.Close()
		return nil, fmt.Errorf("Noise handshake: %T", err)
	}
	if noise.Peer() != server {
		noise.Close()
		return nil, fmt.Errorf("Noise peer mismatch")
	}
	c.result.NoiseVersion = noise.ProtocolVersion()
	c.conn = ts2021.NewConn(noise, func() {})
	// The HTTP/2 transport's underlying net.Conn is Noise (not a new HTTP/TLS
	// socket). NewConn also consumes the optional TS2021 early-payload prefix.
	tr := &http2.Transport{AllowHTTP: true}
	c.h2, err = tr.NewClientConn(c.conn)
	if err != nil {
		c.close()
		return nil, fmt.Errorf("Noise HTTP/2: %T", err)
	}
	return c, nil
}

func (c *client) post(ctx context.Context, path string, value any) (*http.Response, error) {
	body, err := json.Marshal(value)
	if err != nil {
		return nil, fmt.Errorf("encode request: %T", err)
	}
	req, err := http.NewRequestWithContext(ctx, http.MethodPost, localURL+path, bytes.NewReader(body))
	if err != nil {
		return nil, fmt.Errorf("create request: %T", err)
	}
	req.Header.Set("Content-Type", "application/json")
	res, err := c.h2.RoundTrip(req)
	if err != nil {
		return nil, fmt.Errorf("HTTP/2 request: %T", err)
	}
	return res, nil
}

func safeError(s, auth string) string {
	if auth != "" {
		s = strings.ReplaceAll(s, auth, "[redacted]")
	}
	s = strings.TrimSpace(s)
	if len(s) > 250 {
		s = s[:250]
	}
	return s
}

func (c *client) register(ctx context.Context, auth string) error {
	req := tailcfg.RegisterRequest{Version: tailcfg.CurrentCapabilityVersion, NodeKey: c.node.Public(), Hostinfo: c.host}
	if auth != "" {
		req.Auth = &tailcfg.RegisterResponseAuth{AuthKey: auth}
	}
	res, err := c.post(ctx, "/machine/register", req)
	if err != nil {
		return err
	}
	defer res.Body.Close()
	c.result.Register.Status = res.StatusCode
	body, err := io.ReadAll(io.LimitReader(res.Body, maxBody+1))
	if err != nil || len(body) > maxBody {
		return fmt.Errorf("register response read/size")
	}
	if res.StatusCode != http.StatusOK {
		c.result.Register.Error = safeError(string(body), auth)
		return nil
	}
	var r tailcfg.RegisterResponse
	if err := json.Unmarshal(body, &r); err != nil {
		return fmt.Errorf("register response JSON: %T", err)
	}
	c.result.Register.MachineAuthorized = r.MachineAuthorized
	c.result.Register.Error = safeError(r.Error, auth)
	c.result.Register.AuthURLPresent = r.AuthURL != ""
	if r.AuthURL != "" {
		// AuthURL includes a transient registration ID. Do not log it.
		if u, err := url.Parse(r.AuthURL); err == nil {
			c.result.Register.AuthURL = u.Scheme + "://" + u.Host + "/[redacted]"
		}
	}
	return nil
}

func nodeInfo(n *tailcfg.Node) nodeSummary {
	s := nodeSummary{NodeKey: n.Key.String(), StableID: string(n.StableID), Name: n.Name, Addresses: []string{}}
	for _, a := range n.Addresses {
		s.Addresses = append(s.Addresses, a.String())
	}
	return s
}

func summarize(m *tailcfg.MapResponse) *mapSummary {
	s := &mapSummary{Node: nodeInfo(m.Node), DERPMap: []relaySummary{}, Peers: []nodeSummary{}}
	if m.DERPMap != nil {
		for _, region := range m.DERPMap.Regions {
			for _, n := range region.Nodes {
				port := n.DERPPort
				if port == 0 {
					port = 443
				}
				if !n.STUNOnly {
					s.DERPMap = append(s.DERPMap, relaySummary{region.RegionID, region.RegionCode, region.RegionName,
						(&url.URL{Scheme: "wss", Host: net.JoinHostPort(n.HostName, fmt.Sprint(port)), Path: "/derp"}).String()})
				}
			}
		}
	}
	sort.Slice(s.DERPMap, func(i, j int) bool { return s.DERPMap[i].RegionID < s.DERPMap[j].RegionID })
	for _, peer := range m.Peers {
		s.Peers = append(s.Peers, nodeInfo(peer))
	}
	return s
}

func (c *client) mapOnce(ctx context.Context) error {
	// Request the initial full map stream, then close the HTTP response. No
	// route, endpoint, DNS or PingRequest action is applied by this probe.
	res, err := c.post(ctx, "/machine/map", tailcfg.MapRequest{
		Version: tailcfg.CurrentCapabilityVersion, NodeKey: c.node.Public(),
		DiscoKey: c.disco.Public(), Stream: true, Hostinfo: c.host,
	})
	if err != nil {
		return err
	}
	defer res.Body.Close()
	if res.StatusCode != http.StatusOK {
		return fmt.Errorf("map HTTP %d", res.StatusCode)
	}
	for i := 0; i < 8; i++ {
		var length [4]byte
		if _, err := io.ReadFull(res.Body, length[:]); err != nil {
			return fmt.Errorf("map header: %T", err)
		}
		n := binary.LittleEndian.Uint32(length[:])
		if n == 0 || n > maxBody {
			return fmt.Errorf("map size %d", n)
		}
		body := make([]byte, n)
		if _, err := io.ReadFull(res.Body, body); err != nil {
			return fmt.Errorf("map body: %T", err)
		}
		var m tailcfg.MapResponse
		if err := json.Unmarshal(body, &m); err != nil {
			return fmt.Errorf("map JSON: %T", err)
		}
		if !m.KeepAlive && m.Node != nil && m.DERPMap != nil {
			if m.Node.Key != c.node.Public() {
				return fmt.Errorf("map node key mismatch")
			}
			c.result.Netmap = summarize(&m)
			return nil
		}
	}
	return fmt.Errorf("no initial full map")
}

type suiteResult struct {
	Status  string      `json:"status"`
	Stage   string      `json:"stage,omitempty"`
	Error   string      `json:"error,omitempty"`
	A       *nodeResult `json:"nodeA,omitempty"`
	B       *nodeResult `json:"nodeB,omitempty"`
	Invalid *nodeResult `json:"invalidAuth,omitempty"`
	Pending *nodeResult `json:"unauthorized,omitempty"`
}

func run(public, auth string) (r suiteResult) {
	r.Status = "FAIL"
	fail := func(stage string, err error) suiteResult {
		r.Stage = stage
		r.Error = safeError(err.Error(), auth)
		return r
	}
	var server key.MachinePublic
	if err := server.UnmarshalText([]byte(public)); err != nil || server.IsZero() || auth == "" {
		return fail("configuration", fmt.Errorf("invalid public key or missing fixture credential"))
	}
	ctx, cancel := context.WithTimeout(context.Background(), 70*time.Second)
	defer cancel()
	newClient := func(host string) (*client, error) { return connect(ctx, server, host) }

	a, err := newClient("podish-browser-a")
	if err != nil {
		return fail("node A noise", err)
	}
	defer a.close()
	r.A = &a.result
	if err := a.register(ctx, auth); err != nil {
		return fail("node A register", err)
	}
	if !a.result.Register.MachineAuthorized || a.result.Register.Error != "" || a.result.Register.AuthURLPresent {
		return fail("node A authorized", fmt.Errorf("registration not authorized"))
	}
	if err := a.mapOnce(ctx); err != nil {
		return fail("node A initial map", err)
	}

	b, err := newClient("podish-browser-b")
	if err != nil {
		return fail("node B noise", err)
	}
	defer b.close()
	r.B = &b.result
	if err := b.register(ctx, auth); err != nil {
		return fail("node B register", err)
	}
	if !b.result.Register.MachineAuthorized || b.result.Register.Error != "" || b.result.Register.AuthURLPresent {
		return fail("node B authorized", fmt.Errorf("registration not authorized"))
	}
	if err := b.mapOnce(ctx); err != nil {
		return fail("node B map", err)
	}
	if err := a.mapOnce(ctx); err != nil {
		return fail("node A refreshed map", err)
	}

	invalid, err := newClient("podish-invalid-auth")
	if err != nil {
		return fail("invalid-auth noise", err)
	}
	defer invalid.close()
	r.Invalid = &invalid.result
	if err := invalid.register(ctx, "invalid-podish-fixture-key"); err != nil {
		return fail("invalid-auth register", err)
	}

	pending, err := newClient("podish-pending-auth")
	if err != nil {
		return fail("pending-auth noise", err)
	}
	defer pending.close()
	r.Pending = &pending.result
	if err := pending.register(ctx, ""); err != nil {
		return fail("pending-auth register", err)
	}
	r.Status = "PASS"
	return r
}

func main() {
	// Explicitly invoked only by the local test page. Promise allows browser
	// event loop to deliver WebSocket events while Go awaits Noise and H2.
	js.Global().Set("podishControlProbe", js.FuncOf(func(_ js.Value, args []js.Value) any {
		if len(args) != 2 {
			return js.Global().Get("Promise").Call("resolve", `{"status":"FAIL","error":"invalid arguments"}`)
		}
		public, auth := args[0].String(), args[1].String()
		executor := js.FuncOf(func(_ js.Value, args []js.Value) any {
			resolve := args[0]
			go func() {
				r := run(public, auth)
				encoded, err := json.Marshal(r)
				if err != nil {
					resolve.Invoke(`{"status":"FAIL","error":"result serialization"}`)
					return
				}
				resolve.Invoke(string(encoded))
			}()
			return nil
		})
		promise := js.Global().Get("Promise").New(executor)
		executor.Release()
		return promise
	}))
	select {}
}
