# Round 19 closeout: compile-time isolation of the linked ANGLE experiment

Baseline `6fb9d41b`; the already-qualified experimental transport
`abe37992`; attribution-only evidence `d2931da7`. The normal Worker
path's shared async refactor was not admitted by P03. This closeout
restores the normal synchronous implementation at **compile time**,
without changing Guest ABI, ANGLE patch/module, validation, transfer
boundaries, or the existing static transport's resource lifecycle.
No MMU resident upload optimization is included.

## Source and build boundary

The production `Podish.Browser/BrowserAngleGles.cs` is restored
byte-for-byte from `6fb9d41b`, including the original stack wire and
argument spans, synchronous Worker calls, and original resident/SAB
upload. The complete resumable implementation lives in
`Podish.Browser/StaticAngle/BrowserAngleGles.cs`. Exactly one of these
dispatchers is compiled; the alternate dispatcher is intentionally
duplicated for the experimental build only. Generated GLES
contracts, shared validation helpers, and Guest libraries are not
duplicated.

The static transport, display inode, fence completion and scheduler
configuration are experimental-only source/partial files. The small
remaining shared integration points in Browser registration/probe,
GuestMemory, ContainerRuntimeService and the scheduler's exception
drain are guarded by `PODISH_ANGLE_STATIC_TRANSPORT`. That symbol is
defined exclusively under the existing explicit
`PodishAngleStaticExports=true` build property. The ordinary
preprocessed source at all seven affected implementation files is
identical to baseline text. Static managed outputs/intermediates have
a separate `angle-static` directory component, including the
browser-wasm project references; ordinary builds never use that
component.

Normal frontend source files, including `podish-worker.mjs`,
`angle-webgpu-display.mjs`, `angle-webgpu-probe.mjs`,
`static-angle-dispatch.mjs` and `worker-client.js`, are restored
byte-for-byte. The Vite build mode `podish-static-angle` is selected
only by the explicit linked MSBuild property. The small build-only
overlay inserts the qualified host code and exact local hooks, and
rejects unexpected or repeated source contexts. Its generated five
files compare byte-for-byte to `abe37992`; there is no second copied
UI bundle or duplicate GLES manifest. The baseline already contained
the unused host-only static dispatch helper; normal runtime still
does not import its actor or accept an experimental selection.
Only the experimental linked publish forwards the explicit
`angleStatic=1` URL option.

The static Vite asset ledger records only emitted generated bundle
names. When a subsequent ordinary build runs, it removes those
specific generated assets and recopies the original raw public files;
there is no recursive removal of user/rootfs/module assets. A
publish mode guard rejects cross-mode reuse of a previously built
frontend (for example, a mismatched `--no-build`). Use separate clean
source roots/outputs for simultaneous modes; do not run two Vite
builds into the same project wwwroot concurrently.

## Direct ordinary-build equivalence proof

Both baseline and isolated ordinary candidate were published freshly
from the same absolute source path, one after the other, with the
same pinned .NET SDK, native CPU/SQLite archives, dependency home,
AArch64 1.5m preset, BootProfile and WasmBlockJit settings. The baseline
source/output was archived after the first build; the candidate
source snapshot was placed at the same path for the second build.
Neither comparison uses a rebuilt ANGLE module.

The normalized source check selects the false branch of only the new
experimental guards and keeps all other directives intact. It
compares seven affected files exactly against baseline, not just the
name of the selected dispatcher.

The managed PE check reads method definitions and metadata directly
with System.Reflection.Metadata, independently comparing **every**
IL body (IL bytes, exception regions, maxstack and local signature/
initialization) by MethodDef token. It compares all metadata streams
byte-for-byte, normalizing only the single ModuleVersionId GUID
value, not removing metadata tables or signatures. The same check is
run on the produced ordinary assemblies before trimming and on the
actual linked/trimmed assemblies consumed by the publication:

| Assembly | Untrimmed IL bodies | Linked IL bodies | Result |
| --- | ---: | ---: | --- |
| Podish.Browser | 511 | 464 | Identical |
| Fiberish.Core | 10,737 | 10,737 | Identical |
| Podish.Core | 3,304 | 3,304 | Identical |

All six comparisons pass; metadata streams `#~`, `#Strings`,
`#US`, `#Blob` and MVID-normalized `#GUID` are identical.
The emitted ordinary R2R Wasm executable code section also compares
byte-for-byte: 13,858,158 bytes, SHA-256
`1412abcf173381578e857abc46f4b8d42e5f54bfadb1afe795649297d9e64e8e`.
Type/import/function/global/export/element and the other non-data/
non-build-id sections are identical. The R2R data section differs
in 158 of 3,330,634 bytes, and its build_id differs; the three
WebCIL wrappers differ in 66–68 data bytes and build IDs. We do
not call the whole managed Wasm files byte-identical. The IL and
normalized metadata proof and executable Wasm code equality are
independent of the native Wasm hash.

All 20 uncompressed ordinary non-framework publish assets are
byte-identical (no extra or missing file). The default native Wasm
and native JS are identical to baseline and to the qualified Round 18
artifacts. The normal wire runs use the frozen 0045 module; the
P03 site adds only that frozen module/manifest to the clean publish.

The final build-only mode guard was added after the first ordinary
equivalence publish. Its syntax was corrected after an initial
static publish rejected an XML comment containing two consecutive
hyphens. A subsequent normal publish with that guard has the same
ordinary managed WebCIL files, native files and all public assets as
the P03-tested publication. The only differences among its 60
uncompressed output files are the R2R image fingerprint and the
bootstrap configuration referencing its new hash. The R2R executable
code section still has the exact code hash above; 113 data bytes
and its build ID differ. The bootstrap JS outside its embedded JSON
config is identical; only the R2R resource name/hash and overall
resource hash differ. No additional P03 trial was made.

## Ordinary real Guest and sole P03 admission run

The ordinary fresh publish passed the exact AArch64 ES3 wire,
independent-session/GLMap/close wire, 2160×2400, 4096² padded/tight
and exact-capacity fixtures, ES2/ES3 negative upload validation,
and all 28 ASTC LDR formats, PBO/4K/reference checks (7/7).
No linked option was used for these tests.

After the source/IL/R2R and wire equivalence gates, **one** new
ordinary P03 invocation with the original APK, base image, ANGLE
0045 module, runner and frozen auditor passed:

- Original runner exit 0, `PRODUCER_LIFECYCLE_AND_HOST_CHECKPOINTS_PASS`.
- Original strict auditor exit 0, `PASS_EVIDENCE_GATES`; no errors.
- Producer 60+1+60, consecutive and strictly monotonic.
- All three exact 960×540 canvas screenshots passed center and
  barcode pixel checks. The touch snapshot was fully framed.
- Real Canvas click delivered, no Guest control substitute.
- HOME launcher resumed; the captured original wallpaper is visibly
  present and non-black.

The whole-display queue submitted/completed 445/445. For the surface
history, the recorded desired/actual/ready rows were 30/61/59 for
phase1/touch/phase3; the original strict producer/lifecycle/host
checkpoint gate passed, but this is **not** continuous independent
app presentation or physical FPS evidence. The two Round 19
pre-isolation candidate failures and the same-condition old-baseline
failure from the attribution remain frozen and explicitly non-PASS.
The new PASS is one new ordinary-build trial after actual isolation,
not a reinterpretation or combination of those three failures.

## Experimental build isolation and verification

The separate fresh static source root uses the exact already-qualified
ANGLE archive and generated full export binding manifest. The special
build compiles the same resumable session and host transport
implementation (the two files compare byte-for-byte to `abe37992`);
the extracted static partial method bodies also compare to their
qualified counterparts. The published raw overlay Worker/display/
probe/actor and its UI assets are byte-identical to the prior actual
static publication. The linked native Wasm remains identical to the
Round 18/19 static native image.

The actual build verifies the separate managed object and output paths.
After static publication, on the private source output only, a cross-
mode normal publish guard invocation is refused, the matching static
guard succeeds, and an ordinary Vite rebuild removes the recorded
static bundle files. The resulting 20 raw public files are all
byte-identical to the ordinary publication, with no extra file.
The opposite linked publish guard now refuses that normal frontend;
the normal guard succeeds. The already-published static and normal
artifacts are not changed by this experiment.

### Artifact identity

The new evidence directory is
`podish-static-isolation-round20.FOo2s3`. Its comparator source,
per-method/metadata hash logs, final IL recheck logs, exact output
asset comparison JSON, Wasm section comparison JSON, build-mode
guard logs and every original wire/P03 log are retained independently
of older evidence.

| Artifact | SHA-256 |
| --- | --- |
| Pinned CPU archive | `61556427ca986f4ba091e203b9a7212106deac1bf59295d17753ce210cb6cbca` |
| Pinned static ANGLE archive | `eb2e873f0b6db1691a0b6591a6a43d5a01414b7f824f93c40c6918d43cf54244` |
| Original 0045 Worker ANGLE Wasm | `e2a18cc2bdd0478693dd003337fb64a64f42d3ed7b8728bad6f87fd1f19de7e6` |
| Ordinary native Wasm (baseline and both new ordinary publications) | `591f34fe5e68526c798a3a1551aed0615a7afe2b62c4334a7116cce24884f33e` |
| Ordinary native JS | `8140117127eea7574c4a627b9d99e8daf641ddfca2ce202070b8f2d654430462` |
| Same-path baseline managed Browser Wasm | `bf81f8b564b9dbd7bdc607bb42c491fbd63cefbd0727280b7274f6537e463bc2` |
| Same-path baseline Browser R2R Wasm | `be6889d09f64983843621c95aed74c137b10b9f6ccda7c9674cfeccc70cf6cb1` |
| New ordinary managed Browser Wasm | `471b547bab616f25e5a653cc2dbbea1405a405df6ab6c797d7bdef9c7cabc35b` |
| New ordinary Fiberish.Core Wasm | `f2043d092d0876c67c99b07daa4425425e3761e590c2b525b177f40a5be3bfcd` |
| New ordinary Podish.Core Wasm | `ce4026f154a94e64cadf79a031c60f816a0f2cc36f6194db7dd356e7ab0fcd9f` |
| P03-tested ordinary Browser R2R Wasm | `097e8782414c61975ecb200e1edd4af25339269d51cf7452e8097de22dec0338` |
| Final ordinary guard-publish Browser R2R Wasm | `99c1d1363183a8600c89c486ea084f32d49798ddaa266f02e003ce2ae22eea9c` |
| Linked native Wasm | `76ca50089f88f91d6be678c4bcc831109cbf8d7551e84d9b088c3dd004ccbb13` |
| Linked native JS | `f7581a570168e56049b546c1a69e2bccd8ce31a51a237c97e51f21a5d24de6ea` |
| Linked managed Browser Wasm | `48ccdb4fa4fe1831b465eeeed60dd22aa4682ea02c8f566de0d6107945bd4787` |
| Linked Browser R2R Wasm | `18e858e2d462b23181bcff96eae0786571c461a2dfa1fd50a2d0a4a2606e6b08` |
| Linked Fiberish.Core Wasm | `decabb8156c10ce20605193f7892f7ebb0dc5f3f542e9abf6acb19f5fdaf3948` |
| Linked Podish.Core Wasm | `fe5d004ac5dad0f1ba59b31e2e8442ab716b6b6f1476201cb8852030293774da` |

The same PE method/metadata equivalence check was rerun successfully
on all six final ordinary untrimmed/linked assemblies after the
build-only guard publication. The original P03-tested artifact and
the final guard publication are both retained; their two different
R2R fingerprints are not conflated.

## Final regression ledger

| Gate | Result |
| --- | --- |
| Normal preprocessed source / same-path untrimmed and linked PE IL+metadata | 7 exact files; 6/6 assemblies identical except MVID, repeated 6/6 after guard |
| Ordinary R2R executable code and raw frontend assets | Exact code section; 20/20 assets |
| Actual ordinary original wire / session map-close / large texture / ASTC | 7/7 PASS |
| Sole new ordinary strict P03 | PASS, original runner and auditor both exit 0 |
| Actual linked ES3, ES2/ES3 validation, 2160×2400, 4096² tight/exact cap and padded | PASS |
| Linked ASTC all 28 formats, NPOT/layered/mutable, large/PBO/reference | PASS |
| Linked independent sessions, GLMap, dup/close, rejected readback, real fence forced-stop and injected host-pump failure drain | PASS |
| Actual static suite total | 10/10 PASS, explicitly selected linked host |
| 11 original standalone WebGPU suites (including inspector) | 11/11 PASS |
| All six .NET test projects | 6108 passed, 1 historical skip |
| Round 8 positive/zero futex wake regression | 4/4 PASS |
| Browser ES3 .NET harness | PASS |
| Frontend Node, including two overlay/asset-scope tests | 24/24 PASS |
| Python ABI and other suites / generated contract / manifest / touch queue | 230/230 / PASS / PASS / PASS |
| Build-mode guard with matching and mismatched generated frontend | Both matching modes pass; both mismatches rejected |
| Historical Native P02 / full static Android P03 / other games | Not rerun; no new claim |

The initial overlay smoke exposed that one insertion anchor still
matched an already-overlaid source; the anchor was made unique and
the second-application refusal is tested. The initial experimental
publishing XML-comment error is retained in a separate log. The
final worker-host snippet's EOF formatting was normalized without
changing any of the five generated static JS files; exact generated
source comparison and overlay tests were rerun.

No binary, fixture, ANGLE patch, original module, user image, P03
gate or auditor is changed. This is the isolation closeout for the
static experiment, not the start of the one-copy resident-lease
stage. The actual linked transport remains explicit opt-in.
