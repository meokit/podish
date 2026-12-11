# Tailnet verification evidence (archived)

Selected, machine-cleaning-proof evidence for the conclusions in
[`docs/browser-tailscale-derp-design.md`](../browser-tailscale-derp-design.md)
§17–§19. Only the files needed to re-check a claim are kept (~0.6 MB); the
originals stay under `artifacts/evidence/` (not committed).

**Sanitization**: this directory contains no credentials, no node or control
private keys, no Tailscale auth-key material and no fixture certificate keys.
Every file is a screenshot, a small result JSON, or an extracted log excerpt.
The scan command is recorded at the bottom; it deliberately excludes this
README because the pattern text itself would match.

## Index

| # | Conclusion | File(s) | sha256 | Source run / date / command |
|---|---|---|---|---|
| 1 | WebView renders example.com text after an in-boot retry | `webview-example-retry.png` | `511050b2fc879c057b56e8ba58b81c1299c87d18a2133b4a50e2fce4ebc1a1a9` | `g-native-0005-diag`, 2026-12-11 00:27–00:32; `chrome-webview-exit-node.py --mode enabled --with-webview --exit-stable-id 1 --peer-url http://100.64.0.9:8080/webview?from=webview --http-ip-url http://172.66.147.243/ --query "imageCache=off&fuseProfile=1&strictIdentityCaps=1"` |
| 2 | WebView renders the complete apple.com navigation bar | `webview-apple-navigation.png` | `1e16490b22765423784df7042ce53d551744954b9fe13dff7b17796bafadd16c` | `h-native-0005-apple`, 2026-12-11 00:53–00:58; same harness with `--site2 https://www.apple.com/` |
| 3 | The `i` run's apple retry is only an address bar and a white page (supports the corrected attribution) | `webview-apple-white-page-retry.png` | `199c8a7d32fd2ca8bf5796fd69a54a21b81c48d4f621d43634ba6a9395a5b02a` | `i-native-0005-http80`, 2026-12-11 01:53–01:58 (shot `retry2-55s.png`); same harness, `site2=apple` |
| 4 | Controlled `:80` page with a unique marker, plus the server-side record of the WebView User-Agent | `webview-http80-marker.png`, `http80-server-request.txt` | `0ae158b5344334233904c11d6495950e034fa12962cad16b067b77d8d9ced457`, `695e753d729e50b8f98e932bf43b93783ec1c994e329b62b01a63e354ac86ddf` | `i-native-0005-http80`, 2026-12-11 01:35; harness `--http-ip-url http://100.64.0.9:80/iphttp-control?from=webview`; excerpt from `artifacts/evidence/webview-tailnet-v5/tsnet-peer-4.log` |
| 5 | No exit node: public example.com fails with `ERR_NAME_NOT_RESOLVED` while the tailnet peer still works | `webview-no-exit-example-error.png` | `089587b8f2f14690743312309de457e171b1a725309485e293febd2415236ffc` | `b-native-0005-no-exit`, 2026-12-10 23:04–23:10; harness `--mode disabled` (no exit selected) |
| 6 | Software display fails before `/init` without the HWC; the same store plus one layer presents a real first frame | `software-display-missing-hwc-result.json`, `software-display-first-frame.png`, `software-display-first-frame-result.json` | `431fa9b83423c642c60901b927f0f8818f690ff8f8052a9c8a1f4f20256bf01e`, `6d23db8ec05cc3cb46bd4d786e73ffdb64b9fc1661035eae89662c5120a1efa0`, `90d391fcbfd64de52bfe529b9f60254cf26f1e1faa99f53b9a06ef80c5f0ad9d` | `p0-verify`, 2026-12-11 07:25/07:30; `tests/browser/android-software-display.py --expect error|frame` (Release publish `artifacts/publish-verify2`) |
| 7 | Terminal packet is delivered exactly once through the explicit handover path, including a 7 s storage close | `terminal-delivery-stop-close-delay.json`, `terminal-delivery-stop-close-delay.command.txt`, `terminal-delivery-forced-pending.json` | `228f184f83c2d036ce9f3bff632b224c6646cf3ff8c41a6c4c4acb9004f6cb09`, `8b9f03cc51ca85d7f039e021fcc3899c6057775ba6b3819250b2436d511d4e4b`, `38b2dc91b64681c7974a96428356b173d3d9dc42e7df7fead77647b74c8927de` | `p0-verify/terminal-delay` (2026-12-11 09:30, `--close-delay 7000 --page-kill-ms 15000`) and `p0-verify/terminal-pending` (2026-12-11 08:45, `--force-pending-terminal`), qualification publish `artifacts/publish-qual-terminal2/3` |
| 8 | Release exports no qualification entries and the default Rust library has no tailnet relay symbols | `release-exports-ok.txt`, `qualification-symbols.txt` | `e34d3fb4d07a899c4517d329697fa8f1bd0b93650f7ddaa9effa511e26f5a541`, `e05bc9b707fd2c9728bb10b22e3640453ac1bd305be3afd095e3e2fd176b80ff` | Release publish `artifacts/publish-verify2` (2026-12-11 07:4x, `shared_toolchain.py publish` runs `check_release_exports.py`); `Fiberish.Netstack/scripts/check_qualification_symbols.py` re-run 2026-12-11 10:3x |
| 9 | Tailnet DNS: `100.100.100.100` is installed; a tailnet name resolves with and without an exit; a public name resolves only with an exit | `tailnet-dns-enabled.txt`, `tailnet-dns-disabled.txt` | `f1980c591c44bd215255f9c01d73fac3cbcc68a362ef6d66c57a8efab8447fd4`, `1a000bfd84338e2c2a24e058431ba8fd3ca83b2e69b12792e16c13a34e074ca9` | `webview-dns/enabled` (2026-12-11 05:15, exit selected) and `webview-dns/disabled` (2026-12-11 05:06, no exit); excerpts from the harness logs |

Shot files are the raw canvas captures. Result JSONs are the harness records
(`result.json`), including `terminals`, `stopTimerFired`, `terminalHoldLogged`,
`contentReady`, and the failure text.

## Re-check commands

```sh
# WebView screenshots and result JSONs (the source runs)
python3 tests/tailnet/chrome-webview-exit-node.py --mode enabled --with-webview \
  --exit-stable-id 1 --site2 https://www.apple.com/ \
  --peer-url "http://100.64.0.9:8080/webview?from=webview" \
  --http-ip-url "http://100.64.0.9:80/iphttp-control?from=webview" \
  --query "imageCache=off&fuseProfile=1&strictIdentityCaps=1" --timeout 1500

# Software display (Release publish)
python3 tests/browser/android-software-display.py --expect error --timeout 180 \
  --wwwroot artifacts/publish-verify2/wwwroot --image-store artifacts/fixtures/browser-image-v3 \
  --out <dir>
python3 tests/browser/android-software-display.py --expect frame --timeout 900 \
  --wwwroot artifacts/publish-verify2/wwwroot \
  --image-store artifacts/fixtures-hwc/served-hwc --out <dir>

# Terminal delivery (qualification publish)
python3 tests/browser/android-software-display.py --expect frame --exercise-terminal \
  --close-delay 7000 --page-kill-ms 15000 --timeout 900 \
  --wwwroot artifacts/publish-qual-terminal3/wwwroot \
  --image-store artifacts/fixtures-hwc/served-hwc --out <dir>

# Release/qualification symbol checks
python3 Podish.Browser/scripts/check_release_exports.py artifacts/publish-verify2/wwwroot
python3 Fiberish.Netstack/scripts/check_qualification_symbols.py
```

## Sanitization scan

```sh
LC_ALL=C grep -RInE --exclude=README.md \
  'preauth|private_key|BEGIN [A-Z ]*PRIVATE KEY|tskey-' \
  docs/tailnet-verification-evidence ; echo "matches=$?"
```

The scan is expected to print nothing for the evidence files (exit status
1 = no match); the README is excluded because the pattern text itself would
match.

## Not archived / missing

- Full logs (`console.log`, `worker-logs.txt`, `tsnet-peer-4.log`, the
  `webview-tailnet-v5` harness logs) are too large; only the lines quoted in
  the index entries are archived. The original paths are named in each row.
- The `i` run's apple **first** attempt screenshot (only the `Apple` heading
  and a back arrow, not the full navigation) is not archived; its description
  lives in the design doc §17.13 and the raw shot remains in
  `artifacts/evidence/` until that tree is pruned.
- Diagnostic layer tars, prepared fixtures and the publish trees are build
  products, not evidence; they are not archived.
- The forced-pending terminal run used the earlier qualification publish
  (`publish-qual-terminal2`); the current tree's `SetForcePendingTerminalForTest`
  path is the same code branch covered by the close-delay run and unit tests.
