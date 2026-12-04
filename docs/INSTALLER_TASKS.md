# Windows x64 installer (INS) — task breakdown

| Field | Value |
|---|---|
| Document | `docs/INSTALLER_TASKS.md` |
| Author | PlannerBot (for CoderBot → ReviewerBot / TesterBot) |
| Date | 2026-12-04 |
| Baseline | `main` @ `e276c8a` (PT1.2 merged at `10f89c6`; this document merged in `2f557ad`). |
| Revision | **r2 (2026-12-04):** ReviewerBot follow-up on `docs/installer-plan` @ `8539da5` (m1, n1–n4). See Changelog. |
| Slot | **After the packet-trace feature is complete** (PT1 and whatever of PT2/PT3 is in scope then). Nothing here blocks packet-trace work; INS-T01 (Npcap status) can be done earlier if convenient. |
| Deliverable | `AcsTool-Setup-<version>-win-x64.exe` (Inno Setup) on **GitHub Releases**, plus a portable `.zip` of the same publish folder and a `SHA256SUMS.txt`. |
| Scope | Installer script, versioning from the git tag, publish settings, Npcap detection + guidance page (installer and in-app), optional firewall rule, signing hook behind a flag, GitHub Actions release workflow, installer smoke test in CI, docs. |
| Out of scope | Bundling or installing Npcap (licence, design D3), MSI/MSIX, auto-update, arm64, the Microsoft Store, M5 (TLS). |

Sizes: **S** ≤ ½ day · **M** 1–2 days · **L** 3–5 days (one developer). Task IDs use the prefix **INS-** so they cannot collide with
PLAN `Tn.x`, `M5-` or `PT` IDs. **(new)** marks new files. Decisions are **INS-D1…INS-D8** (§2); open questions for Fariborz are **INS-Q1…INS-Q6** (§6).

---

## 1. What exists today (grounding, checked at `720d676`; still true on `main` after PT1.2 @ `10f89c6`)

| Area | Fact | Consequence for the installer |
|---|---|---|
| Publish | `publish.ps1` runs `dotnet publish src/AcsTool.App/AcsTool.App.csproj -c Release -r win-x64 --self-contained true -o out/win-x64`. `AcsTool.App.csproj`: `net10.0-windows`, `WinExe`, `UseWPF`, `RuntimeIdentifiers=win-x64`, ships `THIRD-PARTY-NOTICES.md`. | The installer just wraps this folder (INS-T02, INS-T05). |
| Requirement | PLAN **NFR-13**: self-contained publish, "Needs no runtime install". | Keep self-contained (INS-D2). |
| CI | `.github/workflows/ci.yml`: Linux `build.sh`; Windows `build.ps1 -NoCoverage` + `publish.ps1` + `--smoke-exit`. The Windows runner has **no Npcap**. | Release workflow reuses the same scripts; the CI smoke test of the installer runs on the **Npcap missing** path (INS-T10). |
| Privileges | `app.manifest`: `requestedExecutionLevel level="asInvoker"`. Design D4: stay `asInvoker`. Proxy listener is **Kestrel** (PLAN §3.2), which needs no URL ACL or admin to bind a port. | The app never needs admin. Only the installer may elevate (INS-D4). |
| Data locations | `WindowsAppPaths` (`src/AcsTool.App/Services/PlatformServices.cs`): `%APPDATA%\AcsTool` (settings, profiles), `%LOCALAPPDATA%\AcsTool\logs`, `Documents\AcsTool\exports`. | Uninstall must not delete user data by default (INS-T07). |
| Firewall | Proxy default bind `0.0.0.0:7547` (`ProxySettings`). `MainViewModel` shows "Windows Firewall may prompt; allow Private networks so modems can reach the proxy." | Optional firewall rule as an installer task (INS-D6). |
| Version | `Directory.Build.props`: `<Version>0.1.0</Version>`. No git tags exist on origin yet. | Version comes from the tag in CI (INS-T04). |
| Npcap | SharpPcap 6.3.1 + PacketDotNet 1.4.8 (managed). `SharpPcapBackend.Probe()` never throws; statuses `Available`, `NotInstalled`, `AccessDenied`, `Error`. Native `wpcap` loads lazily, never at app start. | Installer detection must be **registry/file based**, never by loading `wpcap.dll` (INS-T05). |
| Licence | No `LICENSE` file in the repo (repo is public). `THIRD-PARTY-NOTICES.md` covers only SharpPcap/PacketDotNet. | Blocks SignPath (INS-Q3); notices follow-up for INS-T02. |

---

## 2. Decisions (recommendation + rationale)

Legend: **REC** = recommended default. Items needing Fariborz are repeated as open questions in §6 with a non-blocking default.

### INS-D1 Installer technology — **REC: Inno Setup 6**

| Option | For | Against |
|---|---|---|
| **Inno Setup 6** | Single setup `.exe`; Pascal-script `[Code]` can do registry/file/service checks (Npcap) and add a custom guidance page; built-in `[Tasks]`, `[Icons]`, `[UninstallRun]`, `[Registry]`; silent switches `/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /LOG=`; upgrade in place via fixed `AppId`; optional `PrivilegesRequired=lowest` with `PrivilegesRequiredOverridesAllowed=dialog`; **preinstalled on `windows-latest` runners** (`C:\Program Files (x86)\Inno Setup 6\ISCC.exe`, Inno Setup 6.7.1 in the 2026-11-23 Windows image). | Not MSI (no GPO/Intune transforms); script language is its own; Windows-only build. |
| WiX Toolset (MSI) | Standard MSI for enterprise deployment; per-machine/per-user. | More XML and more concepts; custom Npcap page needs custom UI authoring; WiX v6+ added an Open Source Maintenance Fee EULA (v7 requires explicit acceptance), an extra licensing question for no benefit here. |
| MSIX | Clean install/uninstall, Store-ready. | Must be **signed** to install (blocks the unsigned-first plan); runs in a package with its own data redirection, which changes where `%APPDATA%`/`Documents` paths land; driver-based capture through a packaged app is untested; auto-update story needs App Installer. |

**Rationale:** one downloadable `AcsTool-Setup-….exe` on GitHub Releases is exactly Inno's sweet spot; the Npcap guidance page is easy
in `[Code]`; CI needs no extra install step; no new licence obligations.

### INS-D2 Runtime deployment — **REC: self-contained win-x64 folder, no single-file, no trimming, no ReadyToRun**

| Option | For | Against |
|---|---|---|
| **Self-contained folder** (current `publish.ps1`, NFR-13) | Works on a clean Windows PC with no .NET installed; the .NET servicing updates for the bundled runtime ship with AcsTool releases, not with Windows Update. | ~150 MB uncompressed folder before compression (record the real number in INS-T03). |
| Framework-dependent | ~5–10 MB download. | User must install the **.NET 10 Desktop Runtime** *and* the **ASP.NET Core Runtime** (Kestrel is hosted in-process via `FrameworkReference Microsoft.AspNetCore.App`). The installer would need to detect both and guide or download them, which is a second prerequisite on top of Npcap. |
| Single-file (`PublishSingleFile`) | One file to copy (for the portable zip). | WPF apps extract/bundle native libs; slower first start; PLAN Q10 left it optional. With an installer it buys nothing: setup compresses the folder anyway. |
| Trimming (`PublishTrimmed`) | Smaller. | **WPF does not support trimming** (SDK error NETSDK1168). Never enable. |
| ReadyToRun (`PublishReadyToRun`) | Faster startup (NFR-14: < 2 s). | Larger output. Enable only if startup is measured > 2 s (INS-T03 records the measurement). |

**Rationale:** NFR-13 already says self-contained, and it avoids making users install two runtimes. The installer compresses with
LZMA2/solid, so the download is much smaller than the folder (exact size recorded in INS-T03).

### INS-D3 Npcap — **REC: never bundle; detect; show guidance; link to https://npcap.com; app runs fine without it**

- **Licence:** the free Npcap edition may be used on up to 5 systems but **not redistributed**; its silent `/S` install is OEM-only
  ([npcap.com](https://npcap.com/), [Npcap LICENSE](https://github.com/nmap/npcap/blob/master/LICENSE)). Design **D3** already says
  "not bundled; detect, explain, link to npcap.com".
- **Detection (installer, Pascal `[Code]`):**
  1. `RegKeyExists(HKLM64, 'SOFTWARE\Npcap')` (64-bit view; check `HKLM32` too), read `Version` if present.
  2. `RegKeyExists(HKLM64, 'SYSTEM\CurrentControlSet\Services\npcap')` (the driver service).
  3. `FileExists(ExpandConstant('{sys}\Npcap\wpcap.dll'))` (`C:\Windows\System32\Npcap\wpcap.dll`).
  Report *installed* if any of 1–3 is true; log which signals matched (`/LOG=`). Do **not** load `wpcap.dll` from setup.
- **Guidance page (only shown when not detected):** explains that packet capture is optional, that the rest of AcsTool (proxy,
  simulator) works without it, that Npcap is a separate free download from <https://npcap.com>, and that the **free Npcap
  licence allows use on up to 5 systems** (organisations that need more must buy Npcap OEM; this does not change "never bundle").
  Shows the **recommended Npcap installer options** from design §5.4: defaults, **"Restrict Npcap driver's access to Administrators only" unchecked**;
  "Install Npcap in WinPcap API-compatible Mode": design §5.4 says "either way"; the guidance suggests **checked** (INS-Q5); loopback capture is built in on current Npcap.
  Buttons/links: *Open npcap.com* and *Copy link*. The page never downloads or runs anything.
- **In-app runtime check:** reuse `ICaptureBackend.Probe()` (PT0.2/PT1.1) and the PT1.10 banner/chip `npcap-missing`. INS-T06 adds a
  shared, native-free `NpcapInstallStatus` (registry/service/file signals above) so the app can tell "not installed" apart from
  "installed but wpcap failed to load" (wrong architecture / damaged install, PT0.2 review n5, deferred to PT1.15).
- **Optional extra:** a Start-menu shortcut "Install Npcap (npcap.com)" that opens the URL. Default **off** (not a real installer).

### INS-D4 Elevation / admin — **REC: per-user install by default, per-machine optional**

- `PrivilegesRequired=lowest` + `PrivilegesRequiredOverridesAllowed=dialog` → setup asks "install for me only / for all users".
  Per-user goes to `%LOCALAPPDATA%\Programs\AcsTool`; per-machine to `C:\Program Files\AcsTool` (UAC).
- The app itself stays `asInvoker` (D4); Kestrel needs no admin. Admin is only needed for the **optional firewall rule** (INS-D6)
  and for all-users install.
- Silent CI smoke test uses `/CURRENTUSER` so it never needs elevation.

### INS-D5 Code signing — **REC: ship unsigned first; signing step in the workflow behind a flag; turn on when credentials exist**

| Option | Cost / constraints | SmartScreen |
|---|---|---|
| **None (unsigned)** | Free. | "Windows protected your PC" (unknown publisher); user clicks *More info → Run anyway*. Reputation is per file hash, so every release starts from zero. Enterprise policy can block it entirely. |
| **Azure Artifact Signing** (formerly Trusted Signing) | Basic **$9.99/month** (5,000 signatures). Public Trust for **individuals only in US/Canada**; organisations in US/CA/EU/UK and a few others. Keys in Microsoft's HSM. | OV-equivalent: warning until reputation builds; publisher reputation carries across releases. |
| OV certificate (CA) | Yearly fee (CA-dependent); since 2023 keys must be on a hardware token/HSM (cloud HSM services exist). | Same as Artifact Signing. |
| EV certificate | Premium ($400+/yr). | **No longer bypasses SmartScreen** (changed 2024); not worth the premium for this. |
| SignPath Foundation (free for OSS) | Needs an **OSI-approved licence** in the repo, maintained + released project; SignPath Foundation is named as publisher; verifies builds come from GitHub Actions. | OV-equivalent. |

**Rationale:** no signing credentials exist today and the repo has no licence file. Make the signing step optional:
`vars.SIGNING_PROVIDER` = `none` (default) | `artifact-signing` | `signtool` | `signpath`. Unsigned releases are fine for an internal
test tool as long as the release notes tell users how to get past SmartScreen and give the SHA-256.

### INS-D6 Firewall rule for the Kestrel listener — **REC: optional installer task, unchecked by default**

- Windows shows its own firewall prompt the first time the proxy listens on a non-loopback address; the app already hints at it.
- Offer a task *"Add a Windows Firewall rule for the proxy (TCP 7547 inbound, Private networks)"*, **unchecked**; runs
  `netsh advfirewall firewall add rule name="AcsTool proxy" dir=in action=allow protocol=TCP localport=7547 program="{app}\AcsTool.exe" profile=private`.
  Needs elevation: if setup runs per-user, Inno can re-run the step elevated, or the task is disabled with a note.
- Remove the rule on uninstall (`[UninstallRun]`). Port: 7547 is the default; a user who changes the port must adjust the rule (docs).

### INS-D7 Release workflow — **REC: new `.github/workflows/release.yml`, tag `v*` + manual dispatch**

Tag push `v*` → Windows job: tests → publish (version from tag) → build setup → smoke test → checksums → GitHub Release upload.
Details in INS-T08/INS-T09.

### INS-D8 Install/upgrade/uninstall behaviour — **REC**

- **Upgrade in place:** fixed `AppId` GUID; same folder; installer closes a running `AcsTool.exe` (`CloseApplications=yes`,
  Restart Manager) or asks the user to close it.
- **Shortcuts:** Start menu (always), desktop (task, unchecked), optional "Install Npcap (npcap.com)" link (off).
- **App data:** `%APPDATA%\AcsTool`, `%LOCALAPPDATA%\AcsTool\logs`, `Documents\AcsTool\exports` are **kept** on uninstall. Offer an
  uninstall checkbox "Also delete my AcsTool settings and logs" (unchecked) — never touch `Documents\AcsTool\exports` automatically.
- **Downgrade:** block installing an older version over a newer one with a message (compare versions in `[Code]`).

---

## 3. Task list and order

Order: **INS-T00** (decisions) → **INS-T02** (publish profile) + **INS-T04** (version from tag) → **INS-T05** (Inno script with
Npcap page) → **INS-T07** (uninstall/upgrade/shortcuts/firewall) → **INS-T08** (release workflow) → **INS-T09** (signing hook)
and **INS-T10** (installer smoke test) → **INS-T11** (docs). **INS-T01** (shared Npcap install status) → **INS-T06** (in-app Npcap
guidance parity) can run in parallel; INS-T01 needs no installer. **INS-T03** (measurements) runs once INS-T05 builds a setup.

Estimate: **≈ 6–9 d** total (most tasks S).

---

## 4. Tasks

### INS-T00 Lock decisions and licence check — S
- **Goal:** Record INS-D1…D8 as accepted defaults; check the repo licence situation before any signing or distribution choice.
- **Files:** this document (status column in §2/§6), `LICENSE` (only if Fariborz chooses one — not added by bots).
- **Acceptance:** Each decision has a status; INS-Q1…Q6 listed with defaults; the missing `LICENSE` is reported to DevOrchestrator.
- **Tests:** none (docs).
- **Deps:** none.
- **Size:** S.

### INS-T01 `NpcapInstallStatus` — native-free Npcap installation detection (shared) — S
- **Goal:** One place that answers "is Npcap installed?" from registry/service/file signals without loading native code, usable by
  the app and mirrored by the installer script.
- **Description:** `NpcapInstallStatus` (Windows only; `OperatingSystem.IsWindows()` guard) with signals:
  `HKLM\SOFTWARE\Npcap` (64-bit and 32-bit views, `Version` value), `HKLM\SYSTEM\CurrentControlSet\Services\npcap`,
  `%SystemRoot%\System32\Npcap\wpcap.dll` (+ `SysWOW64\Npcap\wpcap.dll` informational). Result record:
  `Installed` (any signal), `RegistryKeyFound`, `ServiceFound`, `DllFound`, `Version?`. Behind an interface
  `INpcapInstallDetector` with a fake for tests. Never throws; registry access errors → signal = false + logged at debug.
- **Files:** `src/AcsTool.PacketCapture/Backend/NpcapInstallStatus.cs` (new), `tests/AcsTool.PacketCapture.Tests/NpcapInstallStatusTests.cs` (new).
- **Acceptance:** On Linux: returns `Installed=false`, no exception. Windows CI runner (no Npcap): `Installed=false`. Registry
  reads use `RegistryView.Registry64`/`Registry32` explicitly. No `SharpPcap` type referenced (native never loaded).
- **Tests:** unit tests with a fake registry/file abstraction (all 8 signal combinations); `--smoke-exit` unaffected.
- **Deps:** PT1.1 (status types).
- **Size:** S.

### INS-T02 Publish profile for releases — S
- **Goal:** A reproducible publish used by CI and releases: self-contained win-x64 folder, no single-file, no trimming.
- **Description:** Add `src/AcsTool.App/Properties/PublishProfiles/win-x64.pubxml` (new) with `SelfContained=true`,
  `RuntimeIdentifier=win-x64`, `PublishSingleFile=false`, `PublishTrimmed=false`, `DebugType=embedded` (or keep PDBs separate and
  upload them as a separate release asset — choose embedded for simplicity), `SatelliteResourceLanguages=en`. `publish.ps1` gains
  `-Version <x.y.z>` and `-Profile` parameters and passes `-p:Version=`/`-p:InformationalVersion=`. Ensure `THIRD-PARTY-NOTICES.md`
  is in the output (already copied by the csproj); extend notices to the other packages (PT0.2 review n6 follow-up).
- **Files:** `src/AcsTool.App/Properties/PublishProfiles/win-x64.pubxml` (new), `publish.ps1`, `THIRD-PARTY-NOTICES.md`.
- **Acceptance:** `./publish.ps1 -Version 1.2.3` → `out/win-x64/AcsTool.exe` file version 1.2.3; output contains
  `SharpPcap.dll`, `PacketDotNet.dll`, `THIRD-PARTY-NOTICES.md`; no `*.pdb` needed to run; `--smoke-exit` exit 0.
- **Tests:** CI Windows job unchanged and green; a `publish` check in the release workflow (INS-T08).
- **Deps:** none.
- **Size:** S.

### INS-T03 Measurements: size and startup — S
- **Goal:** Replace guesses with numbers for INS-D2 (folder size, compressed setup size, startup time with/without ReadyToRun).
- **Description:** On the Windows runner: publish folder size, file count, setup size after LZMA2/solid; `--smoke-exit` wall time
  (5 runs, median) for default vs `PublishReadyToRun=true`. Record in `docs/IMPLEMENTATION_NOTES.md` § "Installer (INS)".
- **Files:** `docs/IMPLEMENTATION_NOTES.md`.
- **Acceptance:** Numbers recorded; ReadyToRun decision documented (default: off unless median startup > 2 s, NFR-14).
- **Tests:** none.
- **Deps:** INS-T02, INS-T05 (setup built).
- **Size:** S.

### INS-T04 Versioning from the git tag — S
- **Goal:** One version for the assembly, the file properties, the setup file name, the Add/Remove Programs entry and the release.
- **Description:** Tag format `vMAJOR.MINOR.PATCH` with optional pre-release suffix `v1.2.3-rc.1`. A small PowerShell helper
  `tools/Get-ReleaseVersion.ps1` (new) derives: `Version` (numeric `MAJOR.MINOR.PATCH`, used for `VersionInfoVersion` of the setup,
  which must be numeric), `InformationalVersion` (full tag without `v`, plus `+<sha>` locally), and `IsPrerelease`. Release builds
  pass them to `dotnet publish` and to ISCC (`/DAppVersion=…`, `/DAppNumericVersion=…`). Non-tag builds: `0.0.0-dev+<sha>`.
  `Directory.Build.props` `<Version>0.1.0</Version>` stays the fallback for local builds.
- **Files:** `tools/Get-ReleaseVersion.ps1` (new), `publish.ps1`, `installer/AcsTool.iss` (INS-T05).
- **Acceptance:** `v1.2.3` → FileVersion `1.2.3` (numeric; Windows FileVersion cannot hold a suffix), ProductVersion /
  InformationalVersion `1.2.3+<sha>`, setup `AcsTool-Setup-1.2.3-win-x64.exe`, ARP `DisplayVersion` `1.2.3`;
  `v1.2.3-rc.1` → pre-release GitHub Release; invalid tag (e.g. `v1.2`) fails the workflow with a clear message.
- **Tests:** Pester not required; a small table of cases run in the workflow (`workflow_dispatch` with a version input) and checked in the log.
- **Deps:** none.
- **Size:** S.

### INS-T05 Inno Setup script — S/M
- **Goal:** `AcsTool-Setup-<version>-win-x64.exe` that installs the publish folder, with the Npcap guidance page.
- **Description:** `installer/AcsTool.iss` (new):
  - `[Setup]`: fixed `AppId` GUID (generate once, never change), `AppName=AcsTool`, `AppVersion={#AppVersion}`,
    `DefaultDirName={autopf}\AcsTool`, `PrivilegesRequired=lowest`, `PrivilegesRequiredOverridesAllowed=dialog`,
    `ArchitecturesAllowed=x64compatible`, `ArchitecturesInstallIn64BitMode=x64compatible`, `MinVersion=10.0`,
    `OutputBaseFilename=AcsTool-Setup-{#AppVersion}-win-x64`, `Compression=lzma2`, `SolidCompression=yes`,
    `CloseApplications=yes`, `WizardStyle=modern`, `LicenseFile` only if a LICENSE exists (INS-Q3), `SetupIconFile` if an app icon exists.
  - `[Files]`: everything from `out\win-x64\*` recursively, `ignoreversion` for upgrades.
  - `[Tasks]`: `desktopicon` (unchecked); `firewall` (unchecked, INS-D6); `npcaplink` (unchecked).
  - `[Icons]`: Start menu `AcsTool`; desktop; optional URL shortcut to https://npcap.com.
  - `[Run]`: firewall rule (task `firewall`); "Launch AcsTool" checkbox on the finish page (`nowait postinstall skipifsilent`).
  - `[UninstallRun]` / `[Code]`: remove firewall rule; optional user-data removal (INS-T07).
  - `[Code]`: Npcap detection (INS-D3 signals, 64-bit registry view) + custom page after the "Select Tasks" page, shown only when
    Npcap is not detected; page text per INS-D3 with *Open npcap.com* (`ShellExec`) and *Copy link*; downgrade block.
  - Silent mode: the guidance page is skipped; Npcap status is written to the `/LOG=` file.
- **Files:** `installer/AcsTool.iss` (new), `installer/README.md` (new: how to build locally), `installer/npcap-info.txt` (new, optional: the guidance text kept in one place).
- **Acceptance:** Compiles with the preinstalled `ISCC.exe` on `windows-latest` (`ISCC /DAppVersion=… /DPublishDir=… installer\AcsTool.iss`).
  Interactive install on a PC without Npcap shows the guidance page; with Npcap it does not. No Npcap binary is inside the setup
  (checked by listing the compiled files / `7z l` on the setup). Silent install `/VERYSILENT /CURRENTUSER` succeeds with exit 0.
- **Tests:** INS-T10 (CI smoke). Manual: W-INS-01…06 (§5).
- **Deps:** INS-T02, INS-T04.
- **Size:** S/M.

### INS-T06 In-app Npcap guidance parity — S
- **Goal:** The app's Npcap banners say the same thing as the installer page and link to https://npcap.com.
- **Description:** Use `INpcapInstallDetector` (INS-T01) together with `ICaptureBackend.Probe()` to distinguish:
  *not installed* → "Npcap is not installed. Live capture is disabled; you can still open .pcap/.pcapng files. [Get Npcap]"
  (existing text from `SharpPcapBackend`); *installed but not loadable* → "Npcap seems to be installed but its wpcap.dll could not be
  loaded (wrong architecture or damaged install); reinstall Npcap from https://npcap.com" (PT0.2 review n5). The `[Get Npcap]`
  action opens the URL via the existing platform services.
- **Files:** `src/AcsTool.PacketCapture/Backend/SharpPcapBackend.cs` or the PT1.10 banner mapping in Presentation, tests.
- **Acceptance:** Table test over (install signals × probe status) → expected message; no native load added at app start.
- **Tests:** unit tests with fakes; CI green on both runners.
- **Deps:** INS-T01, PT1.10 (banners). If PT1.10 has not landed, this is folded into PT1.10/PT1.15.
- **Size:** S.

### INS-T07 Uninstall, upgrade, shortcuts, app data, firewall — S
- **Goal:** Clean lifecycle.
- **Description:** Upgrade in place (same `AppId`); downgrade blocked; Start-menu shortcut; desktop task; app data kept by default
  with an opt-in removal of `%APPDATA%\AcsTool` and `%LOCALAPPDATA%\AcsTool` on uninstall (never `Documents\AcsTool\exports`);
  optional firewall rule (INS-D6) created only when the task is checked and setup is elevated, removed on uninstall.
- **Files:** `installer/AcsTool.iss`.
- **Acceptance:** Install v(n) over v(n-1) → one ARP entry, new version, settings preserved; uninstall → program folder and
  shortcuts gone, data kept unless opted in; firewall rule absent after uninstall if it was added.
- **Tests:** INS-T10 covers install/upgrade/uninstall silently; firewall rule only checked manually (needs elevation).
- **Deps:** INS-T05.
- **Size:** S.

### INS-T08 GitHub Actions release workflow — M
- **Goal:** Pushing a tag `v*` produces a GitHub Release with the setup, the portable zip and checksums.
- **Description:** `.github/workflows/release.yml` (new):
  - Triggers: `push: tags: ['v*']`, `workflow_dispatch` (inputs: `version`, `prerelease`).
  - `permissions: contents: write` (always) and `id-token: write` (needed if Artifact Signing uses OIDC).
  - Job `test` (optional reuse): could call `ci.yml` via `workflow_call`; simpler: run `./build.ps1 -NoCoverage` in the Windows job and `./build.sh` in a Linux job like CI.
  - Job `windows` (`windows-latest`): checkout (fetch-depth 0 for tags) → setup-dotnet (`global-json-file: global.json`) →
    `tools/Get-ReleaseVersion.ps1` → `./build.ps1 -NoCoverage` → `./publish.ps1 -Version <v>` → `--smoke-exit` →
    **sign the published binaries** (INS-T09; skipped when `vars.SIGNING_PROVIDER` is `none`/unset) →
    `& "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe" /DAppVersion=… /DAppNumericVersion=… /DPublishDir=…\out\win-x64 installer\AcsTool.iss`
    (setup is compiled from that already-signed folder) →
    portable zip `AcsTool-<v>-win-x64-portable.zip` (`Compress-Archive` of the same signed folder) →
    **sign the setup `.exe`** (INS-T09; same skip rule) →
    `SHA256SUMS.txt` (`Get-FileHash -Algorithm SHA256`, after all signing) → installer smoke test (INS-T10) → upload workflow artifacts →
    `gh release create <tag> --verify-tag --generate-notes [--prerelease] <files>` (gh is preinstalled; uses `GITHUB_TOKEN`).
  - Release notes: generated notes + a fixed footer: unsigned warning + how to run past SmartScreen, SHA-256 pointer, Npcap note
    ("packet capture needs Npcap from https://npcap.com; not included").
- **Files:** `.github/workflows/release.yml` (new), `tools/Get-ReleaseVersion.ps1`, `tools/release-notes-footer.md` (new).
- **Acceptance:** `workflow_dispatch` with version `0.0.0-test` builds setup + zip + checksums and uploads them as workflow
  artifacts **without** creating a release (release only on tag or explicit input). A real tag `v*` creates the release with the three assets.
  Actions pinned to major versions like `ci.yml` (`actions/checkout@v7`, `actions/setup-dotnet@v6`).
- **Tests:** dry run via `workflow_dispatch`; TesterBot checks the artifact contents and checksums.
- **Deps:** INS-T04, INS-T05.
- **Size:** M.

### INS-T09 Signing hook behind a flag — S
- **Goal:** Prepare signing without requiring credentials now.
- **Description:** Two signing points in `release.yml`, both skipped when `vars.SIGNING_PROVIDER` is `none`/unset (log
  "unsigned build" and continue). Order (must not be reversed — otherwise the setup and the portable zip would contain an
  unsigned `AcsTool.exe`):
  1. After publish (and `--smoke-exit`), sign the published binaries (`AcsTool.exe` and any other shipped exes/dlls that should be signed).
  2. Build the setup and the portable zip **from that signed folder**.
  3. Sign the setup `.exe`.
  4. Compute checksums (always after the last signature).
  Providers: if `vars.SIGNING_PROVIDER == 'artifact-signing'` use `azure/artifact-signing-action` (needs
  `AZURE_CLIENT_ID`/`TENANT_ID`/`SUBSCRIPTION_ID` via OIDC or secrets, endpoint, account and profile names; the job must have
  `id-token: write` when using OIDC); if `signtool` use a base64 PFX secret + password with
  `signtool sign /fd SHA256 /tr <timestamp> /td SHA256`; if `signpath` use `signpath/github-action-submit-signing-request`.
- **Files:** `.github/workflows/release.yml`.
- **Acceptance:** With no variables set the workflow succeeds and logs "unsigned build". A misconfigured provider (variable set,
  secret missing) fails clearly instead of silently producing an unsigned release.
- **Tests:** dry run unsigned; signed path verified only when credentials exist (INS-Q2).
- **Deps:** INS-T08.
- **Size:** S.

### INS-T10 Installer smoke test in CI — S/M
- **Goal:** Every release build proves install → launch → upgrade → uninstall works silently.
- **Description:** `tools/Test-Installer.ps1` (new), run on `windows-latest` after the setup is built:
  1. `AcsTool-Setup-<v>-win-x64.exe /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CURRENTUSER /LOG=install.log` → exit 0.
  2. Assert `{localappdata}\Programs\AcsTool\AcsTool.exe` exists; Start-menu shortcut exists; ARP entry
     `HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall\{AppId}_is1` has `DisplayVersion` `1.2.3`. Check both version
     fields on the installed exe, as T04 specifies: **FileVersion** `1.2.3` and **ProductVersion** / InformationalVersion `1.2.3+<sha>`.
  3. Launch installed `AcsTool.exe --smoke-exit` → exit 0 (also proves the publish is complete).
  4. Npcap: runner has no Npcap → `install.log` contains the "Npcap not detected" line.
  5. Upgrade: run the same setup again silently → still one ARP entry, exit 0.
  6. Uninstall: `unins000.exe /VERYSILENT /SUPPRESSMSGBOXES /NORESTART` → program folder gone, ARP entry gone, `%APPDATA%\AcsTool` kept.
- **Files:** `tools/Test-Installer.ps1` (new), `.github/workflows/release.yml`, optionally `ci.yml` (build the setup on every push to catch script breakage early — recommended).
- **Acceptance:** All steps green on `windows-latest`; failures print the Inno log.
- **Tests:** the script itself; a deliberate broken path (wrong version) fails.
- **Deps:** INS-T05, INS-T08.
- **Size:** S/M.

### INS-T11 Docs — S
- **Goal:** Users can download, verify and install; know about Npcap and SmartScreen.
- **Description:** README "Install on Windows" (download from Releases, SmartScreen *More info → Run anyway* for unsigned builds,
  verify SHA-256 with `Get-FileHash`, Npcap optional from npcap.com with recommended options, and a note that the **free Npcap
  licence allows use on up to 5 systems**). User guide `getting-started.md` and `troubleshooting.md` (Npcap not detected /
  installed but not loadable, firewall prompt); `docs/IMPLEMENTATION_NOTES.md` § Installer. **T11 replaces the current
  "publish a folder" steps** in `docs/user-guide/getting-started.md` §4 with download-the-setup instructions (the publish
  script stays documented for developers).
- **Files:** `README.md`, `docs/user-guide/getting-started.md`, `docs/user-guide/troubleshooting.md`, `docs/IMPLEMENTATION_NOTES.md`.
- **Acceptance:** ReviewerBot doc review; instructions match the built setup (names, switches).
- **Deps:** INS-T05, INS-T08.
- **Size:** S.

---

## 5. Manual Windows checklist (TesterBot / Fariborz)

| ID | Check |
|---|---|
| W-INS-01 | Clean Windows 10/11 x64 **without** .NET and **without** Npcap: setup installs per-user without UAC; guidance page shown with working npcap.com link; app starts; proxy and simulator work; packet capture shows "not installed". |
| W-INS-02 | Same PC **with** Npcap (default options): no guidance page; capture works as a standard user. |
| W-INS-03 | Npcap "admin only": app reports access denied as designed (D4); installer reports Npcap installed. |
| W-INS-04 | Per-machine install (all users) with UAC; Start-menu entry for all users. |
| W-INS-05 | Upgrade over previous version: settings kept; one ARP entry. Uninstall: data kept; opt-in removal works. |
| W-INS-06 | Unsigned build: SmartScreen prompt appears; *More info → Run anyway* works; SHA-256 matches `SHA256SUMS.txt`. |
| W-INS-07 | Firewall task checked (elevated): rule exists for TCP 7547 Private, program-scoped; removed on uninstall. |

---

## 6. Open questions for Fariborz (each has a default that does not block)

| ID | Question | Default (used unless changed) |
|---|---|---|
| **INS-Q1** | Per-user install by default, or per-machine? | Per-user default, per-machine via the setup's dialog (INS-D4). |
| **INS-Q2** | Pay for code signing (Azure Artifact Signing Basic $9.99/month, or an OV certificate)? Individuals outside US/Canada cannot use Artifact Signing Public Trust. | Ship **unsigned** with SmartScreen instructions and SHA-256; signing hook ready (INS-T09). |
| **INS-Q3** | Add a `LICENSE` to the repo? (Needed for SignPath; also clarifies redistribution.) | No licence added by bots; SignPath not pursued. |
| **INS-Q4** | Also publish a portable `.zip` next to the setup? | Yes (same publish folder; cheap). |
| **INS-Q5** | Guidance on Npcap's "WinPcap API-compatible mode": design §5.4 says "either way". Should the guidance recommend *checked*? | Recommend **checked** (harmless; the compatible location is what most guides assume). Confirm on a Windows PC with Npcap (W-INS-02). |
| **INS-Q6** | Offer the optional Windows Firewall rule task in setup? | Yes, **unchecked** by default (INS-D6). |

---

## 7. Risks

| Risk | Mitigation |
|---|---|
| SmartScreen / browser download warnings for unsigned setup | Instructions in release notes and README; SHA-256; signing hook ready. |
| Npcap licence violation by accident (someone adds Npcap to the setup) | Acceptance check in INS-T05: list setup contents; ReviewerBot checklist item "Npcap not redistributed" (PACKET_TRACE_TASKS). |
| Inno version drift on runners | Use only Inno 6 features; log `ISCC` version in the workflow. |
| Self-contained size | LZMA2/solid compression; measure in INS-T03. |
| Per-user install + firewall rule needs elevation | Task disabled/annotated when not elevated; Windows' own prompt remains. |

---

## Changelog

- **r2 (2026-12-04, PlannerBot, branch `docs/installer-plan-fixes`):** follow-up to ReviewerBot's review of
  `docs/installer-plan` @ `8539da5` (OK TO MERGE; one Minor and nits).
  - **m1:** T08/T09 signing order is now publish → sign published binaries → build setup and zip from that signed folder →
    sign the setup `.exe` → checksums. The release job also gets `id-token: write` for Artifact Signing OIDC.
  - **n1:** baseline retargeted to `main` @ `e276c8a`, with PT1.2 merged at `10f89c6`.
  - **n2:** T04 states FileVersion `1.2.3` and ProductVersion `1.2.3+<sha>`; T10 asserts both, plus ARP `DisplayVersion`.
  - **n3:** this document is linked from the root README and the user-guide index; T11 notes that it replaces the
    getting-started "publish a folder" steps.
  - **n4:** INS-D3 guidance page and T11 mention Npcap's free 5-system cap (the licence bullet already had it).
