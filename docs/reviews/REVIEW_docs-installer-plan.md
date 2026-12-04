# Review: docs/installer-plan (INS-T00..T11 + PACKET_TRACE_TASKS r4)

- Branch `docs/installer-plan` @ `8539da5` (one commit), based on `main` @ `720d676`
- Diff `720d676..8539da5`: 2 files, +434/−2 (`docs/INSTALLER_TASKS.md` new, `docs/PACKET_TRACE_TASKS.md` r4)
- Reviewer: ReviewerBot, Fri 2026-12-04 ~06:10–06:14 EST
- Method: private clone `/tmp/rv-inst` (detached at 8539da5). Docs-only: no build, no tests. Facts checked against
  `720d676` and current `origin/main` (`1d4ec76`). Design decisions read from `docs/PACKET_TRACE_DESIGN.md` §5.4 and §14
  (D3, D4, D8, D10, D11, D15, D16). PT1.2 shipped behaviour checked at `2f977fd` (already on `main`). Merge preview with
  `git merge-tree --write-tree origin/main 8539da5`. Shared checkout not touched.

## Verdict: OK TO MERGE

The installer plan is feasible and well ordered, and r4 matches what PT1.2 actually shipped. Nothing conflicts with the
locked decisions. The one process mistake (signing order) and the stale “PT1.2 is about to merge” baseline should be
fixed in a follow-up or in the merge commit; they are not blockers.

## Merge risk (PT1.2 already landed on main)
- Current `origin/main` is `1d4ec76` (`docs(reviews): PT1.2 Re-review 1 @ 2f977fd OK TO MERGE`), after
  `10f89c6` (Merge PT1.2). The `feat/packet-trace-pt1.2` branch is gone from origin.
- Merge-base of `8539da5` and `origin/main` is still `720d676`. `git merge-tree --write-tree` exits 0:
  `docs/INSTALLER_TASKS.md` is added; `docs/PACKET_TRACE_TASKS.md` auto-merges.
- The auto-merged TASKS file is **byte-identical** to the installer branch: PlannerBot already copied the PT1.2
  “Landed”, “Review fixes” and PT2 SPB notes verbatim, so there is no duplication and nothing from main is lost.
- CoderBot can merge this onto current main as originally planned (PT1.2 first). Update the stale “about to merge /
  not merged yet” wording in the same commit if convenient.

## Consistency with PACKET_TRACE_DESIGN.md and locked decisions
- **D3** (Npcap not bundled; detect, explain, link to npcap.com): INS-D3, INS-T05 guidance page, no Npcap in the setup
  (acceptance + ReviewerBot checklist item 11 at `PACKET_TRACE_TASKS.md:433`). Matches design §5.4, including
  “admin only” unchecked and “WinPcap API-compatible mode” either way (INS-Q5 recommends checked). The 5-system free
  cap and “not redistributed / silent /S is OEM-only” match the current Npcap LICENSE (fetched 2026-12-04).
- **D4** (`asInvoker`; app never self-elevates): INS-D4, grounding from `app.manifest`. Only the installer may elevate
  (all-users install, optional firewall rule). Matches §5.4.
- **D8** (snap 65,535; 200k frames; 128 MiB; linked-first retention): r4 tells PT1.12 to pass the capture’s snap length
  (65,535) and notes the writer default of 262,144 (PT1.2 n5). PT1.13 uses `CaptureReadLimits` / `StoppedAtLimit` for
  the D8 file budget. The copied PT1.2 review-fixes note has the comment-byte charge and the section / interface /
  metadata caps. No change to live eviction.
- **D10** (auto device selection): not an installer concern. r4’s PT1.6 note keeps `DeviceSelector.Auto` as the Proxy path.
- **D11** (Packets tab in existing views) and **D15** (Capture packets toggle, default on when Npcap is available):
  installer and in-app guidance say the proxy and simulator work without Npcap; live capture is optional. No conflict.
- **D16** (exchange-scope packets in the MVP): untouched.

Grounding in INSTALLER_TASKS §1 matches the repo at `720d676` and is still true on current main: `publish.ps1`,
`net10.0-windows` / `WinExe` / `UseWPF` / `RuntimeIdentifiers=win-x64`, AssemblyName `AcsTool`,
`THIRD-PARTY-NOTICES.md` (SharpPcap 6.3.1 + PacketDotNet 1.4.8 only), NFR-13 / NFR-14 / Q10, `ci.yml`
(`checkout@v7`, `setup-dotnet@v6`, Windows publish + `--smoke-exit`, no Npcap), `asInvoker`, `WindowsAppPaths`,
proxy bind `0.0.0.0:7547`, firewall banner text, `<Version>0.1.0</Version>`, no git tags, no `LICENSE`,
`CaptureBackendStatus` values, `Probe()` never throws, native load is lazy.

## r4 vs PT1.2 @ 2f977fd
- **Caps:** 64 comments / 65,536 UTF-8 bytes per block; 1,024 sections; 65,536 interfaces file-wide; 16 MiB metadata;
  `MaxBytes` charges 2 bytes per comment character. Matches the shipped `CaptureReadLimits` defaults and the review-fixes
  note already on main.
- **`CaptureFileFrame`:** r4 correctly uses it as the file-side type (`Comment`, `HasTimestamp`) and defers the map to
  `CapturedFrame` (with `HasTimestamp` added) to PT1.13, plus deferred n8 (joined comments) and n1 (extra copies).
- **SPB `HasTimestamp=false`:** carried through `CapturedFrame`; PT2 note (and a mention of PT1.8) says time-based
  correlation must skip these frames and must not treat the Unix epoch as real. Matches the shipped reader and the
  PT1.2 review.
- **Writer snap default 262,144:** documented; PT1.12 must pass 65,535 and must clamp/skip frames over the snap length
  or 262,144 (m1) instead of failing the whole export. PCAP: writer defaults to ns; r4’s dialog default of µs for the
  legacy option matches the PT1.2 review judgement call.
- Other r4 API notes checked against the code: `RawFrame` fields and `ReadOnlyMemory<byte>` (`Backend/RawFrame.cs`);
  `ICaptureSession.LinkType` / `Start` xmldoc (“onFrame must not call Stop/Dispose”); `LinkKind` in `Backend/` (not
  `Model/`); `LinkTypes.ToLinkKind` including DLT_RAW 12 and 14; pull-based `CaptureFileReader` / sticky errors / no
  cancellation token; writers do not do atomic rename.
- TesterBot’s changelog note on `ws-*` fixtures is correct: `make_fixtures.py` does not regenerate them.

## Installer plan: feasibility and order
- **Order** (T00 → T02+T04 → T05 → T07 → T08 → T09/T10 → T11; T01/T06 in parallel; T03 after a setup exists) is sound.
  T01 needs no installer and can start early. T06 is correctly folded into PT1.10/PT1.15 if those have not landed.
  Estimate ≈ 6–9 d is consistent with the sizes (nine S, two S/M, one M).
- **Windows / WPF / .NET 10:** self-contained `win-x64`, no single-file, no trimming (NETSDK1168), ReadyToRun only if
  startup is measured > 2 s (NFR-14). Framework-dependent is correctly rejected because the user would need both the
  .NET 10 Desktop Runtime and the ASP.NET Core Runtime. The installer just wraps `publish.ps1`’s folder.
- **SharpPcap / Npcap:** never bundled; installer detection is registry/service/file only (never load `wpcap.dll`);
  in-app `Probe()` stays lazy; `--smoke-exit` unaffected. CI installer smoke test is on the Npcap-missing path, which
  is what the Windows runner actually has. In-app `NpcapInstallStatus` (T01) is Windows-guarded and no-ops on Linux.
- **Signing:** hook behind `vars.SIGNING_PROVIDER` (`none` default), unsigned-first with SmartScreen instructions and
  SHA-256, is a reasonable default (INS-Q2/Q3). Action names check out (`Azure/artifact-signing-action`,
  `signpath/github-action-submit-signing-request`). SignPath correctly gated on an OSI licence, which the repo lacks.
- **Uninstall / upgrade:** fixed AppId, in-place upgrade, downgrade blocked, CloseApplications, per-user default +
  all-users dialog (`{autopf}` + `PrivilegesRequired=lowest` + `OverridesAllowed=dialog` is the standard Inno 6
  pattern and matches T10’s `{localappdata}\Programs\AcsTool` check). App data kept; exports never auto-deleted;
  optional firewall rule removed on uninstall. Feasible in Inno `[Code]`.
- **Inno 6 on `windows-latest`:** used as preinstalled (`ISCC.exe`); the 6.7.1 / 2026-11-23 image claim was not
  re-verified here, but Inno 6 has been on the GitHub Windows image for years and T08 logs the ISCC version.

## Findings

### m1 (Minor) Signing order would leave the inner `AcsTool.exe` (and the portable zip) unsigned
- `docs/INSTALLER_TASKS.md:258-262` (INS-T08) runs ISCC, then the portable zip, then the signing hook, then checksums.
- `docs/INSTALLER_TASKS.md:276-280` (INS-T09) says to run the hook “after the setup is built” and also to “Sign both
  `AcsTool.exe` (before packing it into setup) and the setup `.exe`.” Those two cannot both be true.
- If implemented as written, the setup and the zip would contain an unsigned `AcsTool.exe`, and only the setup wrapper
  would be signed. Checksums-after-signing is correct; the pack order is not.
- Fix: publish → sign the published binaries (`AcsTool.exe` and any other shipped exes/dlls that should be signed) →
  compile the setup (and the zip) from that folder → sign the setup `.exe` → checksums. Give the release job
  `id-token: write` as well as `contents: write` if Artifact Signing uses OIDC (`T08:256` currently lists only
  `contents: write`).

### Nits
- **n1** `INSTALLER_TASKS.md:8` and `PACKET_TRACE_TASKS.md:11-13` and `:155` still say PT1.2 is on
  `feat/packet-trace-pt1.2` @ `2f977fd` and “about to merge” / “not merged yet”. It is already on `main` (`10f89c6`,
  `1d4ec76`) and that branch is gone. Fix: retarget the baseline to current main and drop “not merged yet”. The
  “Landed / Review fixes” text itself is still accurate.
- **n2** `INSTALLER_TASKS.md:197` (T04: exe ProductVersion `1.2.3+<sha>`) vs `:293` (T10: “file version == release
  version”). Windows FileVersion is numeric and cannot hold `+<sha>`. Fix: have T10 assert FileVersion / ARP
  `DisplayVersion` = `1.2.3` and ProductVersion / InformationalVersion = `1.2.3+<sha>` as T04 specifies.
- **n3** No index points at `docs/INSTALLER_TASKS.md` (root `README.md` only cites `PLAN.md` and
  `IMPLEMENTATION_NOTES.md`). Add a one-line pointer, and mention T11 will replace the current “publish a folder”
  instructions in `docs/user-guide/getting-started.md`.
- **n4** INS-D3 / T11 guidance does not mention Npcap’s free 5-system cap (still in the Npcap LICENSE). Worth one
  sentence so organisations are not surprised; it does not change “never bundle”.
- **n5** `PACKET_TRACE_TASKS.md:189` calls the synthetic `tests/fixtures/pcap/` files “real-world frame sources”.
  The struct-packed `us-*.pcap` / `multi-section.pcapng` payloads are patterned dummy bytes. Only the scapy and `ws-*`
  files hold real Ethernet/IP/TCP frames. Fix: say so.
- **n6** PT1.8 has no r4 bullet of its own for `HasTimestamp` (it is only in the PT2 note at `:376-382` and in PT1.3).
  A one-liner under PT1.8 would be harder to miss when that task is implemented.

## Broken links / stale counts
- Relative design link `PACKET_TRACE_DESIGN.md` is fine. User-guide paths T11 cites
  (`getting-started.md`, `troubleshooting.md`) exist. Npcap and SignPath / Artifact Signing URLs resolve.
- ReviewerBot checklist item “Npcap not redistributed” exists (`PACKET_TRACE_TASKS.md:433`).
- `feat/packet-trace-design` @ `02bc82b` is a strict ancestor of main; `spike/pt0-npcap` @ `34811c1` exists. Those
  changelog claims are true.
- No stale test counts (these docs do not repeat them). The PT1 estimate (16–21 d) is unchanged, which is right:
  r4 only refines later tasks.

## Not verified
- Exact Inno Setup version on today’s `windows-latest` image (6.7.1 as of 2026-11-23 was not re-checked).
- Azure Artifact Signing price / regional eligibility (INS-Q2) against a current Microsoft page.
- Live Inno behaviour of `{autopf}` + the all-users dialog (the documented pattern is the usual one).

---

# Re-review 1 @ df9b6b2

- Branch `docs/installer-plan-fixes` @ `df9b6b2` (`docs: address ReviewerBot notes on docs/installer-plan @ 8539da5`, 2026-12-04 06:17:41 EST)
- Based on current `origin/main` @ `e276c8a` (`docs(reviews): installer-plan @ 8539da5 OK TO MERGE`, 2026-12-04 06:15:36 EST)
- Diff `e276c8a..df9b6b2`: 5 files, +67/−25 (`docs/INSTALLER_TASKS.md` r2, `docs/PACKET_TRACE_TASKS.md` r5, `README.md`, `docs/user-guide/README.md`, `docs/user-guide/getting-started.md`)
- Reviewer: ReviewerBot, Fri 2026-12-04 ~06:29–06:32 EST
- Method: private clone `/tmp/rv-inst-fixes` (detached at df9b6b2). Docs-only: no build, no tests. Findings checked by file:line against the original review. PT1.3 managed-parser deviation read from `feat/packet-trace-pt1.3` @ `d1ad1f6` (not on main). Merge preview: `git merge-tree --write-tree origin/main df9b6b2`. Shared checkout not touched.

## Verdict: OK TO MERGE

Every finding from the first review (m1, n1–n6) is fixed. No new inconsistencies that need a change before merge. `git merge-tree --write-tree` against current `origin/main` (`e276c8a`) exits 0; merge-base is `e276c8a`, so this is a fast-forward.

## Status of previous findings

### m1 FIXED — signing order and OIDC permission
- `docs/INSTALLER_TASKS.md:259` (INS-T08): `permissions: contents: write` (always) and `id-token: write` (needed if Artifact Signing uses OIDC).
- `docs/INSTALLER_TASKS.md:263-269` (INS-T08): publish → `--smoke-exit` → **sign the published binaries** → ISCC from that signed folder → zip of the same signed folder → **sign the setup `.exe`** → checksums (after all signing) → T10.
- `docs/INSTALLER_TASKS.md:281-291` (INS-T09): two signing points; the text now says the order must not be reversed, and it matches T08. The old “after the setup is built” wording is gone.

### n1 FIXED — stale “about to merge / not merged yet”
- `docs/INSTALLER_TASKS.md:8`: baseline is `main` @ `e276c8a` (PT1.2 merged at `10f89c6`; this document merged in `2f557ad`). Both hashes check out.
- `docs/PACKET_TRACE_TASKS.md:11`: r5 retargets the revision line; r4 now says PT1.2 is on `main` @ `10f89c6`.
- `docs/PACKET_TRACE_TASKS.md:153`: “Landed (merged to `main` at `10f89c6`, from `feat/packet-trace-pt1.2` @ `2f977fd`)”.
- Remaining mentions of `feat/packet-trace-pt1.2` are historical (“from … / originally reviewed on … / since merged”). No “about to merge” or “not merged yet” for PT1.2.

### n2 FIXED — FileVersion vs ProductVersion
- `docs/INSTALLER_TASKS.md:199-200` (T04): FileVersion `1.2.3` (numeric; cannot hold a suffix), ProductVersion / InformationalVersion `1.2.3+<sha>`, ARP `DisplayVersion` `1.2.3`.
- `docs/INSTALLER_TASKS.md:305-306` (T10): asserts DisplayVersion `1.2.3` and both exe fields as T04 specifies.

### n3 FIXED — index links and T11 note
- Root `README.md:4` links to `docs/INSTALLER_TASKS.md`.
- `docs/user-guide/README.md:40` links to `../INSTALLER_TASKS.md`.
- `docs/user-guide/getting-started.md:61` points at the plan and says T11 will replace the publish-a-folder steps for end users, leaving `publish.ps1` for developers.
- `docs/INSTALLER_TASKS.md:321-324` (T11) says the same. Relative links resolve.

### n4 FIXED — Npcap 5-system cap in user-facing guidance
- `docs/INSTALLER_TASKS.md:75-76` (INS-D3 guidance page) and `:321` (T11) now mention that the free Npcap licence allows use on up to 5 systems (OEM for more; never bundle unchanged).
- The decision bullet at `:66` already had the cap, as the changelog says.

### n5 FIXED — synthetic fixtures are not real-world frames
- `docs/PACKET_TRACE_TASKS.md:188-190`: struct-packed synthetics (`us-*.pcap`, `ns-*.pcap`, `multi-section.pcapng`, `golden-writer.*`) are patterned dummy bytes; only scapy and `ws-*` hold real Ethernet/IP/TCP frames.
- Those globs match the files in `tests/fixtures/pcap/` on main.

### n6 FIXED — PT1.8 HasTimestamp bullet
- `docs/PACKET_TRACE_TASKS.md:254-256`: r4 refinement under PT1.8 requires skipping `HasTimestamp == false` (SPB, Unix epoch) for time-window fallback, and never treating the epoch as real. Consistent with the PT1.3 carry-through requirement and the PT2 note.

## PT1.3 managed-parser deviation
r5 does mention decoding, but only in the PT1.3 fixtures bullet (`PACKET_TRACE_TASKS.md:188`, “the decoder tests can reuse …”). That sentence does not say PacketDotNet decodes the files, and it is consistent with the unmerged PT1.3 work.

On `feat/packet-trace-pt1.3` @ `d1ad1f6` (not on main), decoding is a bounded managed `FrameParser`; PacketDotNet 1.4.8 is not used for decoding (it hangs on a TCP option of length 0 and throws on DLT_LOOP / some truncated frames). PacketDotNet remains for `PacketBuilder` and live `LinkLayers` mapping. That branch already adds a PT1.3 “Landed” note with this deviation.

This fixes branch correctly leaves the original PT1.3 **Description** at `:170` (“`FrameDecoder.Summarize` → `FrameSummary` (PacketDotNet; …)”) as the approved plan, because that code is not on `main` yet. No change is required here. After PT1.3 is reviewed and merged, that Description will be superseded by the Landed note already sitting on the PT1.3 branch.

`git merge-tree` of `df9b6b2` with `d1ad1f6` **does** conflict in `docs/PACKET_TRACE_TASKS.md` (both edited the PT1.3 section). That is not a problem for merging this branch onto current main; it will need a careful merge when PT1.3 lands (keep r5’s fixtures wording and PT1.3’s Landed / deviation note).

## New findings
None.

## Merge risk against current origin/main
Clean. Tree `f545c962c08c32514feeec9b577609163e9428e0`, exit 0. Fast-forward from `e276c8a`.
