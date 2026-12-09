# BoringTun ↔ wireguard-go interop (macOS arm64)

This uses upstream wireguard-go's in-memory bind/TUN test fixtures and real
cryptographic engine. It opens no network socket or OS TUN device and uses
fresh ephemeral test keys; no tailnet or privileged setup is required.

From the repository root:

```sh
cargo +stable build --release --locked --manifest-path Fiberish.Netstack/Cargo.toml
LIB="$PWD/Fiberish.Netstack/target/release"
cd tests/native/wireguard-cross
CGO_LDFLAGS="-L$LIB -lfiberish_netstack -Wl,-rpath,$LIB" go build -o /tmp/podish-wg-cross .
DYLD_LIBRARY_PATH="$LIB" /tmp/podish-wg-cross
```
