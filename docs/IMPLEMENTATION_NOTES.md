# Implementation notes (MVP: M0–M4)

Status, deviations from `docs/PLAN.md` and known gaps. Every deviation includes the reason for it.

## Status per milestone

| Milestone | Status | Main contents |
|---|---|---|
| M0 (T0.1–T0.3) | done | Solution, `Directory.Build.props` with a single `AcsToolTfm` (net8.0 at the time; net10.0 since the .NET 10 migration), central package management, analyzers (`latest-recommended`, warnings become errors when `CI=true`), `build.sh`/`build.ps1`/`publish.ps1`, GitHub CI (Linux build+test; Windows build+publish+`--smoke-exit`). |
| M1 (T1.1–T1.8) | done | `AcsTool.Core`: CWMP model and namespaces, tolerant parser, summarizer, deterministic builders (InformBuilder), in-memory session store with change feed, AuthRedactor, net helpers (UpstreamSender, ErrorClassifier, PhaseTracker, TLS, connect callback), settings and persistence. |
| M2 (T2.1–T2.6) | done | `AcsTool.Proxy`: Kestrel `ProxyServer`, `CpeSessionTracker`/`ProxySession`, `HeaderRewriter`, `UpstreamForwarder`, `ProxyRequestHandler`, DI. `AcsTool.Testing.FakeAcs` with Basic/Digest auth, cookies, delays, status codes and abort. |
| M3 (T3.1–T3.7) | done | `AcsTool.Simulator`: profiles, validator, JSON profile store, parameter store, HTTP transport, RPC dispatcher (GRM/GPN/GPV/SPV), client session state machine, `SimulatedCpe` and `SimulationEngine`, sim → proxy → FakeAcs end-to-end test. |
| M4 (T4.1–T4.6) | done (code + automated tests); manual Windows smoke not run here | `AcsTool.Presentation` (UI-free view models, `SessionFeedPump`, banners and abstractions) and the `AcsTool.App` WPF shell (Generic Host, Serilog file log, DPAPI secrets, views, Light theme, `--smoke-exit`). |

## Deviations

### Build and tooling
- `global.json` requires SDK 10.0.403 or newer within 10.0.x (`rollForward: latestFeature`). Until the .NET 10 migration it required 8.0.427+; before the CI fix below it used `latestMajor`, which let SDK 10 analyzers in. The TFM is net10.0 through `AcsToolTfm` (see "Migration to .NET 10").
- NSubstitute is not used; the tests rely on hand-written fakes (`FakeAcs`, `FakeTransport`, `RecordingSink`, TestKit). AvalonEdit is not used either; the MVP raw and pretty views are read-only monospace `TextBox`es. Reason: fewer dependencies, and the fakes were simpler and more deterministic.
- Some CA rules are suppressed in `.editorconfig`:
  - Product code: CA2007 (ConfigureAwait; the library convention is enforced by review), CA1848/CA1873 (LoggerMessage delegates), and CA1707/CA1711/CA1716/CA1720 (naming of CWMP domain types such as `Fault`, `Event`, `...Stream`).
  - Tests only: CA1707, CA2007, CA1001, CA1861, CA2000, CA5394.
  - Reason: these rules are noise for this code base. All other `latest-recommended` rules stay on, and the build has 0 warnings.
- `build.sh` excludes `Category=Perf` tests by default (`--include-perf` runs them). That is why Core.Tests runs 302 tests through the script and 303 through plain `dotnet test`.
- The CI Windows smoke step uses `Start-Process -Wait -PassThru`. Reason: `AcsTool.exe` is a WinExe, and PowerShell neither waits for it nor checks its exit code.

### Proxy (M2)
- Request headers are forwarded in Kestrel's order (not wire order). `Expect` is not forwarded. Kestrel `MaxRequestBodySize` is `null`, and the handler enforces `MaxRequestBodyBytes` itself so the 413 is recorded.
- The end-of-session rules run before the response is relayed to the CPE. The per-session `Gate` semaphore is never disposed, so a late `Release` stays safe.
- **End rule extension (§3.6.4).** The plan ends a session only on an empty ACS response to an empty CPE POST. Many CPEs close the connection once the ACS answers their last RPC response with 204 (they already sent their empty POST). Others send one more empty POST, as in the plan's T2.5 flow. The proxy now handles both:
  - `ProxySession.CpeSentEmpty` records that the CPE has sent an empty POST.
  - When the ACS then answers a CPE response with an empty body, the session goes into `AwaitingFinalEmpty`.
  - A trailing empty POST ends the session at once.
  - Otherwise the sweeper ends it as Completed/AcsFault/CpeFault after `CompletionGrace` = 2 s of idle time. The sweeper runs every 1 s (the plan said 5 s; shortened for this rule), so the UI can show "in progress" for up to about 3 s.
- The T2.5 acceptance test says "5 exchanges", but the flow it describes has 4 HTTP requests: Inform, empty, GPVResponse, empty. The test asserts those 4, in order.
- Set-Cookie rewriting was pulled forward from M5: `Domain` is stripped; the Secure flag is stripped only when the CPE leg is HTTP and the upstream is HTTPS; a `Path` that the CPE's request path would not match (upstream base path or `PathMode=Fixed`, e.g. `Path=/tr069` while the CPE posts to `/acs`) is rewritten to `Path=/` with a note (review m13).
- All four upstream TLS modes are implemented. Only `Strict` is exercised by tests; HTTPS tests are M6.
- The DNS-failure test depends on the environment. In sandboxes where every name resolves (a DNS sinkhole), it accepts Connect/Timeout instead of `Dns`.

### Simulator (M3)
- Folder layout is `Profiles/`, `Parameters/`, `Transport/`, `Rpc/`, `Session/`, `Engine/`, which differs slightly from the plan's tree. The types are the same.
- `ParameterStore` returns `FaultOr<T>` instead of the plan's separate `LookupResult`/`NamesResult`/`SpvResult`. Reason: one shape for "value or CWMP fault (+ per-parameter faults)".
- Profile `Count` must be 1. Multi-instance expansion (`{i}`, `{i:D6}`) exists in the engine but is rejected by validation until fleet support lands (M8).
- There is no automatic retry/backoff or periodic Inform scheduling (M8). A failed session puts the CPE in `Error` with `RetryCount++` and keeps the pending events. The next manual "Send Inform now" retries.
- Follow-ups (reboot, download, etc.) are not executed (M7). AddObject/DeleteObject and attributes are not implemented (M7). Unimplemented RPCs return fault 9000, and GetRPCMethods lists only the implemented methods.
- Raw Inform templates are not supported (M9).
- Exchanges are recorded after the transport returns. The transport captures the request headers it sends itself instead of using a `CaptureHandler`.

### Presentation / App (M4)
- `SynchronousUiDispatcher` lives in `AcsTool.Presentation` (not `AcsTool.Testing`). Reason: the tests and the design-time/headless paths both use it, and Presentation must not depend on Testing.
- `SessionFeedPump.IsCollecting` was added so tests can wait deterministically.
- Feed filtering is done in the view model (not a WPF `ICollectionView`). Reason: it is testable on Linux.
- The ProxyViewModel test binds to a free ephemeral port rather than port 0, because port validation is 1–65535.
- Not done (scheduled for v1 or later): the in-app log panel / `InAppLogSink` (logs go to the rolling file only), the dark theme, and the export dialog (M9).

## Known gaps against MVP acceptance criteria
- T4.6 manual smoke checklist (below) has not been run on Windows. The WPF app was only compiled and published (self-contained win-x64) on Linux. Its XAML is compiled there, but it was never rendered.
- The parser performance test (`Category=Perf`, 1 MB Inform in under 50 ms) takes the best of 5 timed runs, because a single timed run failed at 71 ms (Debug build, test assemblies running in parallel). It is excluded from `build.sh` by default but runs under plain `dotnet test`.
- HTTPS proxy listener and TLS-mode tests are not in scope until M6.

## Manual smoke checklist (Windows, T4.6)
1. Run `AcsTool.exe`. On the Proxy tab, set listen port 7547 and the upstream URL of a local ACS, then Start. The status bar shows `Proxy: Running`.
2. On the Simulator tab, create a TR-098 profile with ACS URL `http://127.0.0.1:7547/acs`, save it, start it, and click "Send Inform now".
3. The feed shows a Proxy session and a Simulator session for the same device, and both end Completed. A proxied session without a trailing empty POST completes within about 3 s.
4. Select a session. The Raw tab shows the XML, the Pretty toggle formats it, and Authorization is redacted until revealed.
5. Close the window. The proxy and simulator stop, and the process exits within a few seconds.
6. Run `AcsTool.exe --smoke-exit`. It exits with code 0.
7. Resize the main window slowly across its minimum size on both tabs. Scrollbars appear only below the minimum, the Simulator tab shows no scrollbar at the default size, and the Simulator splitter resizes the profile editor against the lower pane. (Rendering can't be checked on Linux.)
8. Password binding (review R2-M1). On a fresh install (no profiles or settings file yet), click **+ From TR-098** first (no profile is created automatically), select the new profile and type a password into the Password field. Use credentials that an ACS requiring Basic or Digest auth accepts. Save and restart the app. Start the profile and click "Send Inform now". The CPE authenticates: the session shows an auth challenge followed by success and ends Completed, not AuthFailed. The password field shows dots and never plain text.
9. Proxy notes (doc review g, n3). With an ACS that sets a cookie with `Domain=` (Cookies = PassThrough), run a proxied session, select the exchange whose response carries `Set-Cookie`, and open the Summary tab. A **Proxy notes** list appears below the Response fields with `• Set-Cookie Domain stripped`. An exchange without notes shows no Proxy notes header.

## Review fixes (docs/reviews/REVIEW_M0-M4.md, branch fix/review-m0-m4)

Fixed, each with tests: M1, M2, M3, M4, M5, M6, m1, m5, m6, m8, m10, m11, m12 (partly), m13, m14, plus the user-reported clipped-tab layout bug.

Decisions and deviations:
- **M1/M2:** Persisted settings reach their consumers reactively through `SettingsHolder.Changed`, not by loading settings before DI resolution. Loading twice would lose the corrupt-settings-file banner. Consumers are the Proxy tab (only while stopped and editable), store limits, feed size/order and the status bar. A changed simulator concurrency limit takes effect the next time a profile starts while no CPE is running. The old gate is not disposed, because in-flight waiters may still hold it.
- **M4:** Summaries are still parsed from the full captured body, but each list keeps at most 200 items plus an "… and K more" field. The Raw view holds the full captured body. The capture budget is an estimate: body bytes + 2 × (header and summary field characters) + warnings.
- **M6:** While paused, the feed coalesces updates by session id. Above 10,000 pending ids, or when a resync batch arrives, it drops the list and does a full resync from the store on resume. Sessions evicted during the pause therefore do not reappear.
- **m8:** An undecryptable DPAPI password throws `SecretUnprotectException`. The editor shows a warning and keeps the stored ciphertext unless the password is retyped, and Start is refused with a validation error. Real DPAPI behaviour can't be tested on Linux, so tests use a fake protector.
- **m10:** Upstream URLs containing user:password@ are rejected by both validators. As a second line of defence, the proxy redacts userinfo in logs and session targets (warning event 1013).
- **m13:** Upstream Set-Cookie Path values that the CPE's request path doesn't path-match (RFC 6265 §5.1.4) become `Path=/`, with a note on the exchange. The earlier note on cookie paths was corrected.
- **m14:** Idle/grace and end-to-end tests now use `FakeTimeProvider`. Coverage was added for Basic auth through the proxy, the ManagedPerCpe cookie jar, and byte-identical responses with multi-valued headers.
- **UI layout:** Every tab (main and settings windows) is hosted in a ScrollViewer. Views are bound to the viewport size, with MinWidth/MinHeight, so star rows and DataGrid virtualization still work when there is room, and scrollbars appear only when the window is smaller. The simulator profile editor also scrolls on its own. Fixed widths were replaced by star/Auto + MinWidth. Rendering can't be checked on Linux; `XamlLayoutTests` lint the XAML instead, and visual confirmation on Windows is still pending.

Deferred:
- **m12 (part):** The upstream `SocketsHttpHandler` is still created inside the tracker lock. The custom CA is now preloaded at Start (a missing or invalid file fails Start with `ProxyStartException`), so creating the handler does no I/O. Moving it out of the lock would mean restructuring `Resolve`, which is out of proportion to the remaining risk.
- **Outside the requested scope, unchanged:** m2 (a late trailing empty POST becomes an orphan row), m3 (cookie-pair correlation ambiguity), m4 (simulator capture shows post-response cookies), m7 (pretty-print race), m15 (Settings window ✕ / OnClosing robustness), and nits n1–n8.

Follow-up after the re-review and TesterBot's re-verification (fast-forwarded to TesterBot's `tester/m0-m4-fix`, d355a8a):
- **R-M1:** The Proxy tab reloads the persisted proxy settings after Stop and after a failed Start. The Settings window (a singleton view model) also refreshes from the current settings each time it opens. Before this, a save made while the proxy was running was overwritten by stale tab values on Stop → Start, and the Settings window could show stale values and write them back. M1 is now fully fixed.
- **m9:** The simulator password is a `PasswordBox` bound through the `PasswordBoxAssistant` attached property; values pushed by the view model are not echoed back. A PasswordBox can't hold null, so it reports "" after an empty or undecryptable password is loaded. The editor therefore doesn't count a null ↔ "" change as an edit, which keeps the m8 ciphertext-keeping intact. There is no "show password" toggle.
- **R-m1/NEW-01:** The Simulator view MinHeight went from 760 to 560, and the row minimums (240 + 300) fit within it. The editor MinHeight went from 520 to 360. At the default window size there is no outer scrollbar. The inner editor scrollbar can still appear when the Running CPEs list is tall.
- **NEW-02:** The Simulator layout now has three rows: editor, splitter, and a lower pane holding Running CPEs plus feed/detail. The splitter resizes the editor against that whole pane, not against the Auto-sized Running CPEs row.
- **BUG-01:** A SOAP Fault answering the Inform ends the proxy session as AcsFault immediately. This is checked before the HTTP status, because SOAP 1.1 faults usually come with HTTP 500. A Fault answering any later CPE message still leaves the session open, because the ACS may continue. TesterBot's repro is un-skipped and the characterization test was flipped.
- **BUG-03:** The environment-dependent network tests use `Xunit.SkippableFact` (1.5.23; xUnit 2.9 has no built-in dynamic skip), so they report Skipped instead of Passed.
- **R2-M1** (re-review 2): The PasswordBox never forwarded typing for profiles whose password starts out null. Those are all the default profiles and every profile without a password. The cause was that PasswordChanged was only hooked when the bound value changed, and a null → null binding never fires. A separate `PasswordBoxAssistant.Attach="True"` now hooks the event independently of the value, with no double subscription. The echo logic moved to the UI-free `PasswordSync`, which is unit-tested with a fake box, and a XAML lint test asserts `Attach="True"`. Loading a profile is still not counted as a user edit (m8/m9). Smoke step 8 covers this on Windows.
- **R2-n1:** The Fault-to-Inform rule (BUG-01) does not apply to HTTP 401 or 407. A 401 still goes through the auth challenge and retry logic. A 407 keeps its existing HttpError handling.
- **R2-n4:** The nested DockPanels in `SimulatorView.xaml` were reindented. This is whitespace only.
- **CI and `ACSTOOL_SKIP_NET_TIMEOUT`:** Nothing in CI sets the variable (checked `.github/workflows`, `build.sh` and `build.ps1`; there are no runsettings files). There are now guards against it being set: the Linux CI job has a step that fails if it is set, and `build.sh` / `build.ps1` exit with an error when `CI=true` and the variable is set.

Deferred after the final review (re-review 3, @ 1b8fe03):
- **Still deferred from earlier rounds:** R2-n2 (an empty POST after a Fault becomes an orphan session; to be folded into the m2 fix), R2-n3 (Settings opened from code-behind), and R-n1–R-n6, along with m2, m3, m4, m7, m15, part of m12, and n1–n8.

## CI fix (branch fix/ci-analyzers)

- **Root cause:** After the merge, every Actions run failed in both jobs with `CA1859` in `tests/AcsTool.Core.Tests/SessionStoreTests.cs(17,60)`. Under `CI=true`, warnings are errors. `global.json` pinned 8.0.400 with `rollForward: latestMajor`. setup-dotnet installed SDK 8.0.427, but the runner images also come with .NET 9 and 10 SDKs (`dotnet --info` lists 10.0.403 on Linux and 10.0.402 on Windows), and `latestMajor` picks the newest installed SDK. CI therefore built with SDK 10, whose analyzers flag this case; local builds used 8.0.427, which doesn't.
- **Reproduced locally:** With SDK 10.0.403 installed side by side in `~/.dotnet`, the same single CA1859 error appeared. Pinning `AnalysisLevel` alone did not help, because the rule is part of the 8.0 set and the SDK 10 analyzer simply detects more cases. With the fix, SDK 10.0.403 reports no other new analyzer findings.
- **Fix:**
  - `SessionStoreTests.Drain` now takes `InMemorySessionStore`.
  - `global.json` sets `8.0.427` with `rollForward: latestFeature`. 8.0.427 is a **minimum**, not an exact pin (review n4). The build uses the newest installed 8.0.x SDK at or above it, never 9 or 10. setup-dotnet installs the latest 8.0 SDK (`--channel 8.0`), so newer 8.0 patch releases are picked up automatically, which is intended for security fixes. `AnalysisLevel` 8.0-recommended limits analyzer drift. For a bit-exact toolchain, `rollForward: disable` would be needed, with manual bumps.
  - Both CI jobs use `setup-dotnet` with `global-json-file: global.json`, so CI and local builds can't drift, and print `dotnet --info`.
  - `AnalysisLevel` is pinned to `8.0-recommended` instead of `latest-recommended`.
- **R3-n1:** The Windows job now runs `./build.ps1 -NoCoverage` (restore, build and all non-Perf tests, including the `ACSTOOL_SKIP_NET_TIMEOUT` guard) before publishing and `--smoke-exit`.
- **First test run on Windows** (found by R3-n1): two tests failed only on the Windows runner.
  - `Build_Inform_MatchesGoldenFile`: the checkout's `core.autocrlf` converted the fixtures to CRLF. `.gitattributes` now marks `tests/fixtures/** -text`, so fixtures stay byte-exact.
  - `FailedSession_ErrorStateKeepsEvents_ManualRetryIncrementsRetryCount` failed because of an observer race in the tests (review n1).
    - **The flake:** `SimulatedCpe` bumps `SessionsRun` before it publishes the final state, both before and after this branch. A test that waited only for the count and then asserted the state could see InSession.
    - **The real fix:** the tests now wait for both the count and the final state. This applies to `TransportAndEngineTests` and, since fix/ci-followups (n2), `TesterScenarioTests`.
    - **Supporting change:** the increment now comes after the event bookkeeping and just before `SetState`, so every `StateChanged` observer sees a consistent snapshot: count, `LastResult` and pending events. The Running CPEs row, which reads the count inside `StateChanged`, therefore shows the new value.
    - **Pinned by tests:** `StateChanged_CarriesNewSessionsRun_ForFinalState` and `StateChanged_CarriesNewSessionsRun_ForErrorState` deterministically record (state, count) pairs in the handler (m1).
    - **Thread safety:** `SessionsRun` is written with `Interlocked.Increment` and read with `Volatile.Read` (n2).
  - Network tests needed no Windows skip.
- **Result:** CI is green on both jobs with SDK 8.0.427. Each job runs Core 308, Proxy 97, Simulator 65 and Presentation 54 tests with 0 skipped; on the GitHub runners the DNS test actually runs.
- **Actions runtime (fix/ci-followups):** `actions/checkout` moved from v4 to v7 and `actions/setup-dotnet` from v4 to v6, the current majors, both on `node24`. The v4 actions targeted the deprecated Node 20 and were forced onto Node 24 with a warning annotation. The v6/v7 release notes list only ESM and dependency migrations plus fork-PR hardening, no input changes; `global-json-file` is still supported.

Deferred after the fix/ci-followups review (non-blocking):
- Replace the dead-port test (`TransportAndEngineTests.cs:216-219`) with a FakeAcs that returns HTTP 500.
- Pin the GitHub Actions to commit SHAs and add Dependabot to keep them updated.
- Add `permissions: contents: read` to `ci.yml`.
- Consider pinning the Linux runner to `ubuntu-24.04` instead of `ubuntu-latest`.
- TesterBot: the CPE loop's catch block sets Error without bumping `SessionsRun`.

## Migration to .NET 10 (branch chore/net10, plan Q1 resolved)

- **Targets:**
  - `AcsToolTfm` is `net10.0` and the App targets `net10.0-windows` (still `EnableWindowsTargeting`).
  - `global.json` requires 10.0.403 with `rollForward: latestFeature`, so it uses the newest installed 10.0.x and never 11.
  - `AnalysisLevel` is `10.0-recommended`. The SDK 10 analyzers reported no new findings, and no suppressions were added.
- **Packages:**
  - `Microsoft.Extensions.*` 8.0.x → 10.0.14.
  - `Microsoft.AspNetCore.TestHost` 8.0.33 → 10.0.14. Kestrel still comes through the `Microsoft.AspNetCore.App` FrameworkReference.
  - `Microsoft.Extensions.TimeProvider.Testing` 8.10.0 → 10.11.0.
  - `CommunityToolkit.Mvvm` 8.4.0 → 8.4.2.
  - `Serilog.Extensions.Hosting` 8.0.0 → 10.0.0 and `Serilog.Sinks.File` 6.0.0 → 7.0.0.
  - `Microsoft.NET.Test.Sdk` 17.14.1 → 18.11.0.
  - `xunit.runner.visualstudio` 2.8.2 → 4.0.1, which still runs v2 tests.
  - `coverlet.collector` 6.0.4 → 10.1.0.
  - `Xunit.SkippableFact` 1.5.23 → 1.5.85.
  - `xunit` stays 2.9.3, the latest v2. Moving to xunit.v3 is a separate migration, deferred: v3 has a built-in `Assert.Skip`, so it would replace SkippableFact.
  - `System.Security.Cryptography.ProtectedData` was **removed**. On net10.0-windows it is part of the WindowsDesktop shared framework, and SDK 10 raises NU1510 ("will not be pruned"), an error under CI. The self-contained publish still ships `System.Security.Cryptography.ProtectedData.dll` from the desktop runtime, and the DPAPI calls are unchanged.
- **Behaviour changes checked** (against the .NET 9 and 10 and ASP.NET Core 10 breaking-change lists):
  - **X509 (SYSLIB0057, .NET 9):** `TlsValidatorFactory.LoadCertificate` used the obsolete `new X509Certificate2(byte[])` under a pragma. It now uses `X509CertificateLoader.LoadCertificate` for DER, falling back to `LoadPkcs12Collection` for password-less PFX, which the old constructor accepted implicitly. PEM still goes through `CreateFromPem`. New tests cover PEM, DER, PFX and garbage. `new X509Certificate2(X509Certificate)` in the validation callback is a copy constructor and is not obsolete.
  - **Kestrel / ASP.NET Core 10:**
    - The proxy uses `WebApplication.CreateSlimBuilder`, not the now-obsolete `WebHostBuilder`/`IWebHost`.
    - None of the other ASP.NET Core 10 breaking changes apply: cookie-auth API redirects, IExceptionHandler diagnostics, `IPNetwork`/`KnownNetworks`, OpenAPI and Razor.
  - **HttpClient / SocketsHttpHandler:**
    - The per-session `SocketsHttpHandler` is created directly, without `IHttpClientFactory`, so the .NET 9 factory changes (header and query redaction in logs, default handler) don't apply.
    - The "HTTP/3 disabled with PublishTrimmed" change doesn't apply either, because the app is not trimmed and uses HTTP/1.1 upstream.
  - **TLS / SslStream:** no API or behaviour change hit; tests pass. On Unix .NET 10 requires OpenSSL 1.1.1+, which the runners and this box have.
  - **DPAPI:** `ProtectedData` behaves the same; only the packaging changed (see above). It can still only be exercised on Windows.
  - **WPF:**
    - .NET 10 rejects empty `<Grid.ColumnDefinitions>`/`<Grid.RowDefinitions>` with MC3063. We have none; the XAML compiles on SDK 10.
    - .NET 10 also crashes on a mistyped `DynamicResource`. We have no `DynamicResource` at all.
    - The "`GetXmlNamespaceMaps` type change" (.NET 9) is not used.
  - **Other:**
    - Runtime SIGTERM default handlers were removed. The App is WPF, and the Generic Host's lifetime handles shutdown, so nothing changes.
    - Configuration null values are now preserved, but settings use our own JSON store, not `IConfiguration` binding.
    - C# 14 span overload resolution: compiles and passes.
    - `dotnet restore` now audits transitive packages, and it reports nothing.
- **Verified locally:**
  - `CI=true ./build.sh` passed with 0 warnings and all tests run on the net10.0 runtime (10.0.14), coverage included.
  - The Release build of the App produced `net10.0-windows/AcsTool.dll`.
  - `dotnet publish -r win-x64 --self-contained` from Linux succeeded. Its runtimeconfig includes NETCore, WindowsDesktop and AspNetCore 10.0.14.
  - Running the app (smoke checklist) is only possible on Windows. CI's `--smoke-exit` step covers start and exit.

## Doc-review bug fixes (branch fix/doc-findings)

From the BUG TRIAGE in the user-guide review (items a, d, f, g; b, c, e and h are by design or doc-only and stay with the docs branch):

- **a:** `CwmpClientSession` now checks for a SOAP Fault answering the Inform before it looks at the HTTP status, so Fault + HTTP 500 ends as `AcsFault`, the same as the proxy (`CpeSessionTracker.EvaluateEnd`). 401 and 407 keep their status classification (`AuthFailed` / `HttpError`). A 500 with a non-Fault body, or a non-Inform exchange answered with a 500 Fault, stays `HttpError`, which also matches the proxy. The user guide's "simulator says HTTP error" troubleshooting entry and the simulator-mode note can be dropped on the docs branch.
- **d:** Settings *Restore defaults* keeps `proxy.tls` and `proxy.maxRequestBodyBytes`. The window doesn't edit them, so they're carried over like the Simulator/Ui/Logging sections. `Build()` already started from `_base.Proxy`; the loss came from `RestoreDefaults` replacing `_base`.
- **f:** The CustomCa start error now reads "TLS mode CustomCa needs proxy.tls.customCaPath in settings.json." (no Settings → TLS page until M5).
- **g:** The session detail Summary tab lists the selected exchange's proxy notes under "Proxy notes" (hidden when empty), via `ExchangeItemViewModel.Notes`/`HasNotes`. The XAML is covered by lint only; it needs a look in the Windows smoke run.

## Packet trace skeleton (branch feat/packet-trace, PT0.2)

`src/AcsTool.PacketCapture` with SharpPcap 6.3.1 and PacketDotNet 1.4.8, `ICaptureBackend.Probe()` (brought forward from PT1.1) and `AddAcsToolPacketCapture()`, called from `AddAcsToolPresentation`. Review: [docs/reviews/REVIEW_feat-packet-trace-PT0.2.md](reviews/REVIEW_feat-packet-trace-PT0.2.md).

- **CI and the native library:** the Linux runner (ubuntu-latest) has libpcap, so `Probe()` takes the Available path there and `Probe_RealBackend_NativeLibraryMissing_IsNotInstalled` is skipped. The Windows runner has no Npcap, so the real NotInstalled path runs there. Live-capture tests stay opt-in (`ACSTOOL_PCAP_LIVE=1`).
- **No load at startup:** Presentation smoke tests assert that neither SharpPcap nor PacketDotNet is loaded after building the shell, `InitializeAsync` and the `--smoke-exit` sequence. No Presentation test may call `Probe()` on the real backend.
- **Review fixes done:** m1 (docs reworded), m2 (assembly-load smoke tests), m3 (exact SharpPcap copyright), m4 (Available with 0 devices gets a repair hint), n1 (task scope notes), n2 (design section refs), n3 (`LibPcapLiveDeviceList.New()`, one enumeration, no static), n4 (`libpcap.so.0` candidate), Known (`THIRD-PARTY-NOTICES.md` ships next to `AcsTool.exe`).
- **Deferred:** n5 (friendlier BadImageFormat / wrong-architecture message) goes with the PT1.15 banners. n6: notices for the non-packet-capture packages (Serilog, CommunityToolkit.Mvvm, Microsoft.Extensions) are a follow-up; the file's intro now says it covers packet capture only. PT0.1 spike findings and `tests/fixtures/pcap/` are still pending from `spike/pt0-npcap`.

## Transport endpoints on exchanges (branch feat/packet-trace, PT0.3)

Closes design gaps G1–G3 in Core only (design §6.2); the proxy and simulator start filling them in PT0.4.

- `ExchangeEndpoints` (downstream connection id / remote / local, upstream local / remote, upstream connection serial) and `ExchangeRecord.Endpoints` (init property, null until reported).
- `ISessionSink.SetExchangeEndpoints` is a default no-op interface method, so existing sinks compile unchanged. Note for PT0.4: the delegating test sinks (`RecordingSink` in Simulator.Tests, `EndThrowsSink` in Proxy.Tests) therefore drop endpoints until they forward the call.
- `InMemorySessionStore.SetExchangeEndpoints` replaces the record under `_gate`, raises one `Updated`, leaves `CapturedBytes` unchanged, and ignores unknown sessions or sequence numbers. Endpoints are stored with IPv4-mapped IPv6 normalised (`EndPointUtil.Normalize`, the same rule as `ProxyRequestHandler.Snapshot`).
- `PhaseTracker.LocalEndPoint` and `ConnectionSerial`: `BeginConnect` increments the serial and clears the local endpoint (so a failed connect reports none); `Reset` (per exchange, pooled reuse) keeps both. `ConnectCallbackFactory` passes `socket.LocalEndPoint` to `MarkConnected`.
- **Review fixes (docs/reviews/REVIEW_feat-packet-trace-PT0.3.md):** m1 `InMemorySessionStore` implements `ISessionSink.SetExchangeEndpoints` explicitly (signature drift is a compile error) and a test calls it through `ISessionSink`; m4 `BeginConnect` also clears `RemoteEndPoint`; n1 serial documented as "unique, increasing per session, failed attempts leave gaps"; n2 `RemoteEndPoint` normalised and read under the lock like `LocalEndPoint`; n3 `UpstreamRemote` may be the HTTP proxy's endpoint.
- **Pending for PT0.4 (from the PT0.3 review):** m2 set `Upstream*` only when *this* exchange reached Connected (and, in the simulator, only when no redirect happened, `req.RequestUri == _url`); otherwise report upstream as null. m3 add `PhaseTracker.SnapshotUpstream()` that reads local, remote, serial and connected under one lock, and use only that in PT0.4. n5 switch `ProxyRequestHandler.Snapshot` to `EndPointUtil.Normalize`. n4 (multi-address connect test) optional.

## Proxy and simulator fill in endpoints (branch feat/packet-trace, PT0.4)

The PT0.3 review's pending items m2, m3 and n5 are done here.

- **Proxy:** `IncomingRequest` gains `LocalIp`/`LocalPort` (init properties, from `ctx.Connection.LocalIpAddress/LocalPort`) plus `RemoteEndPoint`/`LocalEndPoint` helpers. `ProxyRequestHandler` calls `SetExchangeEndpoints` right after `CompleteExchange`, with downstream from the CPE connection and upstream from `session.Tracker.SnapshotUpstream()`. The 413 orphan path records downstream only. `Snapshot` now uses `EndPointUtil.Normalize` (n5).
- **Simulator:** `TransportResponse.Endpoints` (upstream only) is filled by `HttpCwmpTransport`; `CwmpClientSession` stores it. The upstream socket is claimed only when it was opened to the final request URI's host and port (see review M1 below), not merely when the request was not redirected.
- **Which exchanges get upstream endpoints (m2):** `PhaseTracker.SnapshotUpstream()` reads local, remote, serial and connected under one lock (m3) and sets `CarriedCurrentExchange` only when a socket connected during this exchange or this exchange received response headers. So a failure before connect, or while waiting for a pooled connection, reports upstream as null. Known conservative gap: an exchange that times out on a *reused* pooled socket before any headers also reports upstream null, though it did use that socket. The exact fix is the per-request stream stamp (PT2).
- **Test sinks:** `RecordingSink` (Simulator.Tests) and `EndThrowsSink` (Proxy.Tests) forward `SetExchangeEndpoints`. `RecordingSink` does not add it to `Calls`, so the existing call-order assertions are unchanged.
- **FakeAcs:** `FakeAcsRequest.RemoteEndPoint` records the client endpoint per request.
- **Review fixes (docs/reviews/REVIEW_feat-packet-trace-PT0.4.md):**
  - M1 (simulator): the PT0.4 rule "after an auto-redirect no upstream socket is claimed" only covered the redirected exchange itself. The handler keeps one pool per authority (original ACS, redirect target) but one tracker, which only knows the *last* socket that connected, so a later exchange that reused the original ACS socket was credited with the redirect target's socket. Now `ConnectCallbackFactory` passes `context.DnsEndPoint` to `PhaseTracker.BeginConnect(DnsEndPoint)`, `UpstreamSnapshot.Target` carries it, and `HttpCwmpTransport` uses `SnapshotUpstream(req.RequestUri)`, which claims the socket only when its target host and port equal the final request URI's (host case-insensitive, IPv6 brackets ignored). Consequences: a redirected exchange whose target socket connected (or was the last socket and received headers) is claimed with the target's socket; a later exchange on the original pooled socket after a redirect target connected reports upstream null (conservative, same as the pooled-timeout gap). The proxy keeps the unfiltered `SnapshotUpstream()`: it has one upstream authority, and with `UseSystemProxy` the DnsEndPoint is the HTTP proxy's.
  - m1 (proxy + simulator): an exchange that failed in the `Dns` or `Connect` phase reports upstream null, even if a background connect lands before the snapshot.
  - n1 proxy test with `BindAddress="::"` (dual-mode) and an IPv4 CPE pins IPv4 storage of `ClientEndpoint` and the downstream endpoints. n2 `IncomingRequest` keeps the parsed `IPAddress` (internal init `RemoteAddress`/`LocalAddress`) so `RemoteEndPoint`/`LocalEndPoint` don't re-parse; the extra `Normalized()` in `ExchangeEndpoints.Create` stays, because `Create` is public and documents normalised output. n4 a `ClientSessionTests` case checks that `RecordingSink` forwards endpoints to the store. n5 `_connectedThisExchange` sits with the other state fields. n6 this note.
  - Skipped n3 (move `SetExchangeEndpoints` after `RelayAsync`): the session can end (`EndAsync`) before the relay, so consumers and tests that wait for the session end could read an exchange without endpoints, and a relay failure would drop them. The saving is microseconds.

## Capture backend (branch feat/packet-trace-pt1, PT1.1)

`ICaptureBackend.ListDevices/Open`, `ICaptureSession`, `SharpPcapBackend` + `SharpPcapCaptureSession`, `DeviceSelector.Auto` (D10) and `FakeCaptureBackend` (`AcsTool.Testing`). Review: [docs/reviews/REVIEW_feat-packet-trace-PT1.1.md](reviews/REVIEW_feat-packet-trace-PT1.1.md).

- **Threading (PT-1):** the capture callback reads the frame delegate with `Volatile.Read` and takes no lock; it copies the span into an exact-size array, stamps UTC ticks (`PosixTimeval.Value`, so ns resolution survives) and the original length, and calls the consumer. A throwing consumer is caught and counted (`SharpPcapCaptureSession.CallbackFailures`, internal diagnostic) so SharpPcap's loop survives. A private `_lifecycle` lock serialises `Start`/`Stop`/`Dispose` only; the capture thread never touches it. `Stop` clears the delegate first (in-flight packets become no-ops), then calls `StopCapture`, which joins the capture thread, then detaches the handler. Holding the lifecycle lock across `StopCapture` is deliberate: it stops a concurrent `Start` from launching a second loop on the same handle while the first is still winding down. `ReadCounters` takes no lock (a disposed session throws `ObjectDisposedException`; a racing close gives default counters).
- **Stop timeout:** `LibPcapLiveDevice.Open` sets `StopCaptureTimeout` to 2 × read timeout (200 ms), but SharpPcap's Unix loop polls for up to 500 ms. `SharpPcapBackend.Open` raises it to `max(2 × ReadTimeout, 750 ms)`. This is an upper bound only; Stop returns as soon as the thread exits. If a driver ever wedges past it, SharpPcap gives up waiting and Stop is best-effort.
- **CaptureOpenOptions.InterfaceId** (not in the first design draft of §5.2, now noted there): the PCAPNG IDB index stamped on every `RawFrame`; 0 lets the backend choose.
- **DeviceSelector:** binding a loopback address (`127.0.0.1`, `::1`, `::ffff:127.0.0.1`) selects the loopback device(s). Every loopback device counts, because Npcap's loopback adapter lists no addresses. A specific bind address selects the NIC that owns it even when that NIC reports down; the up flag only filters the `0.0.0.0`/`::` case.
- **Test seam:** `LibPcapLiveDevice` is public and not sealed, with virtual start/stop/open/close/filter/statistics and a protected `SendPacketArrivalEvent`. `tests/AcsTool.PacketCapture.Tests/TestLiveDevice.cs` subclasses it (`base(null!)`) with a SharpPcap-like capture thread, and `SharpPcapBackend` has a separate internal constructor that takes a `findDevice` delegate (stored as `Func<string, object?>`: a SharpPcap type in a field or on the default constructor chain makes `new SharpPcapBackend()` load SharpPcap, which the Presentation smoke tests catch). So the real session and `Open` run in CI without libpcap: busy-thread Stop/Dispose join, restart, Start twice, Start failure, frame copy, timestamp and original length, callback failures, counters, configuration mapping, bad filter close, NotInstalled, and `ToInfo` flags.
- **Review fixes (docs/reviews/REVIEW_feat-packet-trace-PT1.1.md):**
  - M1: lock-free callback and Stop joins, as above. Regression tests `Stop_UnderTraffic_JoinsCaptureThread_AndNoCallbacksAfter` and `Dispose_UnderTraffic_…` fail on 5d747b9 (Stop hits the 3 s test timeout) and pass now.
  - m1: if `StartCapture` throws, the handler and delegate are removed and the error comes out as `CaptureOpenException(Error)` with the original as the inner exception. A retry delivers each frame once.
  - m2: loopback bind, as above.
  - m3: the seam tests above, plus `ToUtcTicks` rows (µs, ns, rounding), `FakeCaptureBackendTests` now checks that Stop joined the feeder and that no callbacks arrive after Stop, and new `DeviceSelector` rows (host:port, bracketed IPv6, IPv4-mapped, loopback bind, mapped bind, down NIC with a specific bind, missing or invalid bind, no devices).
  - m4: `StopCaptureTimeout`, as above.
  - m5: this note, the PT1.1 Landed note in `PACKET_TRACE_TASKS.md`, the PT-1 comment in `SharpPcapCaptureSession`, and the §5.2 `InterfaceId` comment.
  - n1: `Classify` maps `PcapException.Error` `PermissionDenied`/`PromiscuousPermissionDenied` to AccessDenied. The message-text check stays as a fallback, because libpcap often reports open failures as `Generic` with only text.
  - n2: frame-callback exceptions are counted (`CallbackFailures`).
  - n3 (fake fidelity): `ReadCounters` after `Dispose` throws `ObjectDisposedException`; `Open` rejects a device that is not in `Devices` (`CaptureOpenException(Error)`, like the real backend); `Counters` is read on every poll, so tests can change it mid-run; the feeder reads its delegate lock-free. Kept as it was: the fake's Stop releases its lock before joining. The real session now joins under a lock that the capture thread never takes, so both join without contention.
  - Skipped: n4 (resolving a machine name to a local address and matching IPv6 scope IDs is a larger change; it goes with the D10 UI work). n5 (the `ToUtcTicks` fallback is unreachable but harmless defensive code). n6 (`AcsTool.Testing` → PacketCapture reference; harmless).
- **Re-review 1 (OK TO MERGE):** r1-m1 is documented, not guarded: `ICaptureSession.Start`/`Stop` xmldoc says `onFrame` must not call `Stop` or `Dispose`, because the capture thread cannot join itself and the call waits out the StopCapture timeout (≈750 ms). No behaviour change. Deferred: n-r1 (test pinning the `PcapError` code check), n-r2 (stuck-thread test for clearing the delegate first), n-r3 (fake feeder liveness assert), n-r4 (deterministic M1 overlap; IPv4-mapped test at `DeviceSelector.cs:105`).
- **Not verified here:** live capture with `ACSTOOL_PCAP_LIVE=1` (no libpcap or capture privileges in the sandbox), so real Stop timing under traffic, AccessDenied from a real device, and the kernel buffer and ns timestamp settings rely on the Linux runner and manual Windows checks.

## Capture file formats (branch feat/packet-trace-pt1.2, PT1.2)

`src/AcsTool.PacketCapture/Files`: `PcapngWriter`, `PcapWriter`, `PcapReader`, `PcapngReader`, `CaptureFileReader` (format detection, `Open`, `ReadAll` within a budget), `CaptureFileException`, `CaptureTimestamps`, `LinkTypes`. All managed: no SharpPcap or PacketDotNet type is touched, so file I/O works without Npcap/libpcap and `--smoke-exit` is unaffected (nothing in Presentation/App calls it yet). Review: `docs/reviews/REVIEW_feat-packet-trace-PT1.2.md` (FIXES NEEDED @ ee173e4); the fixes are described under **Review fixes** below.

- **Writer (PCAPNG, D6 / §12.1):** little-endian; one SHB with `shb_userappl` (default `AcsTool <informational version>` without the `+sha` suffix), `shb_os` (default `RuntimeInformation.OSDescription`) and optional `shb_hardware`; section length -1 (streaming). `AddInterface(PcapngInterface)` writes one IDB per call (link type, snap length, `if_name`, `if_description`, `if_tsresol` = 7, `if_filter` type 0 + BPF string) and returns its id. `WritePacket` writes an EPB with the 64-bit 100 ns timestamp (so `DateTime.Ticks` round-trip exactly) and an optional `opt_comment`; packets without a comment carry no options at all. Each block is built in one pooled buffer and written with a single `Stream.Write`. Arguments are checked (unknown interface, original < captured length, before 1970, option > 65,535 bytes). Not thread-safe; atomic temp-file + rename is the export service's job (PT1.12).
- **Writer (PCAP):** one link type per file, version 2.4, little-endian. Default `PcapTimestampPrecision.Nanosecond` (`0xA1B23C4D`, lossless for ticks); `Microsecond` truncates. Seconds are 32-bit, so timestamps past 2106 are rejected.
- **Readers:** pull-based `ICaptureFileReader.TryReadNext` over any stream (non-seekable is fine: `CaptureFileReader.Open` reads 4 bytes, detects the format and replays them). PCAP: µs and ns magic, both byte orders, link type = low 16 bits of the header field. PCAPNG: every SHB starts a new section with its own byte order and interface table; frames carry a file-global interface id (`CaptureFileInterface.Id`; `SectionIndex`/`LocalId` keep the original coordinates). IDB options read: `if_name`, `if_description`, `if_filter` (type 0), `if_tsresol` (10^-n up to 38, 2^-n up to 126; others are corrupt), `if_tsoffset`. Packet blocks: EPB, SPB (no timestamp: `HasTimestamp = false`, time = Unix epoch; captured length = min(original, block, snap length)), legacy OPB. Several `opt_comment`s are joined with `\n`. ISB, NRB, DSB, custom and unknown blocks are skipped.
- **Timestamps:** `CaptureTimestamps.ToTicksUtc` uses `Int128` so no resolution or offset overflows; finer-than-100 ns values round half away from zero (same rule as the live `SharpPcapCaptureSession.ToUtcTicks`); results outside the `DateTime` range are clamped.
- **Errors and budget:** a bad file header (unknown magic, no leading SHB, truncated header, PCAP major ≠ 2) throws `CaptureFileException` with offset 0. Later problems (truncated block/record, length < 12 or not a multiple of 4, trailing length mismatch, block over `CaptureReadLimits.MaxBlockBytes` (16 MiB, checked before allocating), captured length past the block, packet for an undefined interface, option past the block, PCAPNG major ≠ 1, and since the review fixes more than `MaxSections` (1,024) sections, more than `MaxInterfaces` (65,536, file-wide) interfaces, or section/interface metadata over `MaxMetadataBytes` (16 MiB)) throw from `TryReadNext` with the failing block's offset; `ReadAll` turns that into `CaptureFileContent.Error` and keeps every earlier frame. The error is **sticky**: after a `CaptureFileException`, later `TryReadNext` calls throw the same exception again without reading on (m2). `ReadAll` stops before the frame that would exceed `MaxFrames` (200,000) or `MaxBytes` (128 MiB, D8) and sets `StoppedAtLimit`. What `MaxBytes` counts (review M2): each frame's captured data **plus 2 bytes per character of its comment** (`CaptureFileReader.FrameCost`), i.e. the in-memory UTF-16 size, so comment-only frames are not free.
- **Review fixes (PT1.2 review by ReviewerBot @ ee173e4):**
  - **M1 comments:** `opt_comment`s of a block are collected in a `List<string>` and joined once with `\n` (was `existing + "\n" + value` per option, quadratic: 400k empty comments took 43 s / 149 GiB). Per block, at most `MaxCommentsPerBlock` = **64** comments and `MaxCommentBytesPerBlock` = **65,536** UTF-8 bytes of comment text are kept; a comment that would exceed either cap is ignored (not an error). A later smaller comment can still be kept if only the byte cap was hit, but once the 64-comment count cap is reached every later comment is dropped. Nothing is allocated for ignored comments. Applies to packet blocks and SHB comments.
  - **M2 budget:** `MaxBytes` charges comment characters (above). New caps, all corrupt when exceeded (the block that goes over is the error offset, earlier frames kept): `MaxSections` = **1,024** SHBs, `MaxInterfaces` = **65,536** IDBs per file across sections, `MaxMetadataBytes` = **16 MiB** for what is kept about sections and interfaces (64 bytes per record + 2 bytes per character of `shb_userappl`/`shb_os`/`shb_hardware`/SHB comment/`if_name`/`if_description`/`if_filter`). Worst case kept in memory is then bounded by about `MaxBytes` + `MaxMetadataBytes` + one `MaxBlockBytes` block ≈ 160 MiB.
  - **n4 limits validation:** every `CaptureReadLimits` value must be positive (`MaxBlockBytes` at least 28, the smallest SHB); the two comment caps may be 0 (= drop comments). Checked in the constructor and in `with` expressions.
  - **m1 writers:** `PcapWriter.WritePacket` and `PcapngWriter.WritePacket` throw `ArgumentOutOfRangeException` when the frame is larger than the snap length (if non-zero) or larger than 262,144 (`PcapngBlocks.MaxPacketBytes`, Wireshark's maximum). Nothing is written for a rejected frame.
  - **n2:** `PcapngWriter`'s pooled block buffers are returned with `clearArray: true`, so packet bytes (cleartext CWMP auth headers) do not stay in `ArrayPool<byte>.Shared`.
  - **n3:** `CaptureFileReader.Open` and both writer constructors dispose the stream on any failure before it is handed to the reader/writer, unless `leaveOpen`.
  - **n5:** the writers' default snap length stays **262,144** (the golden `golden-writer.pcapng` records it for the default `PcapngInterface`, and it is Wireshark's maximum, so the default never rejects a frame Wireshark would accept). It differs from D8's live snap length 65,535 on purpose; export callers (PT1.12) should pass the capture's snap length. Documented on the constructors.
  - **m3 tests:** data after `opt_endofopt` (EPB and IDB), FCS/reserved bits in the PCAP link-type field, unassigned/custom option codes, hostile inputs (16 MiB length claim then EOF, IDB/SHB floods at the default caps, 3,000 seeded random mutations), and the `ws-*` fixtures. Both previously surviving mutants are now killed.
  - **Deferred:** n1 (each block body is copied up to 3 times; pooled read buffer) and n8 (keep comments as a list instead of joining with `\n`, for PT1.13's mapping to `CapturedFrame`). Performance only / later mapping; recorded here.
  - **PT2:** correlation must skip SPB frames (`HasTimestamp == false`); noted in `PACKET_TRACE_TASKS.md` PT2.
- **Fixtures (`tests/fixtures/pcap/`):** `make_fixtures.py` packs them with `struct` straight from the specs, independent of the C# code: µs/ns × LE/BE PCAP; a three-section PCAPNG (LE / BE / LE, Ethernet + Null + Linux SLL + Raw, `if_tsresol` 6/9/2^-20/7, `if_tsoffset`, `if_filter`, EPB/SPB/OPB, comments, an unknown block, ISB, NRB); and the golden writer outputs (`golden-writer.pcapng` / `.pcap`) that `PcapngWriter`/`PcapWriter` must reproduce byte for byte. `make_fixtures.py --scapy` also writes `scapy-us.pcap`, `scapy-ns.pcap` and `scapy.pcapng` with scapy 2.8 as a third-party producer. `FileFormatTests` (73 tests) covers detection, both readers, the golden bytes, writer→reader round trips (500 random frames over 4 interfaces with comments; PCAP µs/ns), truncation at several cut points, each corruption case, the budgets, non-seekable trickle streams, and argument checks. `Capinfos_AcceptsWriterOutput_WhenOnPath` runs only when Wireshark's `capinfos` is on PATH.
- **Wireshark-made fixtures (`ws-*`, added with the review fixes):** `ws-comments.pcapng`, `ws-dsb.pcapng` (has a Decryption Secrets Block), `ws-from-ns.pcapng`, `ws-merged.pcapng` (two IDBs), `ws-nsec.pcap`, `ws-usec.pcap`. Provenance: made by ReviewerBot during its PT1.2 review with **Wireshark 4.4.18 `editcap`/`mergecap`** (Debian trixie packages extracted without root) from this repo's own synthetic/scapy fixtures, in its private clone `/tmp/rv-pt12`. Evidence in the files: the `shb_userappl` "Editcap (Wireshark) 4.4.18" (the three editcap pcapng files) and "Mergecap (Wireshark) 4.4.18" plus "File1: /tmp/rv-pt12/tests/fixtures/pcap/us-le.pcap / File2: …/scapy.pcapng" (merged); the two `ws-*` PCAP files carry no tool string, but have snap length 262,144 (editcap's output) where the scapy sources have 65,535, with identical records and payloads to `scapy-us.pcap` / `scapy-ns.pcap`, matching the review's `editcap -F nsecpcap` / pcap conversions. They were left untracked in the worktree by an earlier stopped run and are committed now. They are derived from synthetic payloads (RFC 5737 addresses), so no third-party capture data. The expected values in `FileFormatHardeningTests.cs` are ReviewerBot's tshark 4.4.18 output. Still missing: a file written by `tcpdump` itself and a capture saved by the Wireshark GUI.
- **Deviation:** the task lists "one Wireshark-made file from PT0.1 + one `tcpdump` ns file". PT0.1 left no capture files on `spike/pt0-npcap`, and this sandbox has neither Wireshark nor tcpdump (no apt access). The scapy files and the `ws-*` editcap/mergecap files (above) cover third-party producers for now. Add a `tcpdump --time-stamp-precision=nano -w` file on a machine that has it, and run the `capinfos` test there.
- **Reader output type:** `CaptureFileFrame` (interface id, ticks, original length, exact-size `byte[]`, comment, `HasTimestamp`), not the §6.1 `CapturedFrame`, which needs `FrameSummary` from the decoder (PT1.3). PT1.13 maps one to the other.

## Frame decoder + protocol tree (branch feat/packet-trace-pt1.3, PT1.3)

First commit on the branch: PT1.2 re-review nits r1-n1 (writer doc no longer claims the reader rejects frames over 262,144),
r1-n2 (`CaptureReadLimits.MaxBlockBytes` now 28 … `MaxBlockBytesLimit` = 256 MiB, checked in the constructor and `with`),
r1-n4 (comment-cap wording: a later smaller comment can be kept only when the byte cap was hit; after the 64-comment count cap
every later comment is dropped), r1-n7 (`PcapngWriter` constructor guards the stream `Dispose` like `PcapWriter`).

- **API:** `Decode/FrameDecoder.Summarize` (span + `LinkKind`, `RawFrame`, `CaptureFileFrame`), `Decode/ProtocolTreeBuilder.Build`,
  `Decode/InfoFormatter.Format`, `Decode/TcpRelativeBases`. Model (`Model/`, design §6.1): `FrameSummary`, `TransportKind`,
  `TcpFlags`, `StreamDirection`, `FrameHints`, `ProtocolNode`, `CapturedFrame` (with `HasTimestamp`, `FromRawFrame`,
  `FromFileFrame`). `LinkKind` stays in `Backend/`; no second DLT table (file link types via `LinkTypes.ToLinkKind`).
- **Parser:** `Decode/FrameParser` (internal) is a bounded managed parser. PacketDotNet 1.4.8 is not used for decoding:
  `Packet.ParsePacket(LinkLayers.Loop, …)` throws `NotImplementedException`; a DLT_NULL header with a big-endian family throws
  "Protocol of 0 is not implemented"; truncated frames throw `IndexOutOfRangeException`; and reading
  `TcpPacket.OptionsCollection` loops forever when a TCP option has length 0 (found by mutation; a hostile capture could hang
  the ingest thread). `tests/AcsTool.Testing/PacketBuilder.cs` does use PacketDotNet to build IPv4/IPv6 + TCP/UDP and writes the
  Null/Loop/SLL/SLL2 link headers by hand.
- **Link layers:** Ethernet (up to 2 VLAN tags 0x8100/0x88A8/0x9100), Null and Loop (4-byte family: 2 = IPv4, 24/28/30 = IPv6;
  DLT_LOOP is big-endian, DLT_NULL takes whichever byte order reads as an IP family), Raw IP (version nibble), Linux SLL (16),
  Linux SLL2 (20). `LinkKind.Other` → no layers, not malformed.
- **IP:** IPv4 IHL ≥ 5 within the frame; total length clips Ethernet padding and flags `Truncated` when larger than captured.
  Non-first fragments are not dissected at transport level (`Fragmented`). IPv6 walks up to 8 extension headers
  (Hop-by-Hop, Routing, Destination, Fragment, AH); ESP / No Next Header stop.
- **Transport:** TCP data offset ≥ 5 within the IP payload; options parsed with length checks (length < 2 → malformed, stop).
  UDP length checked (≥ 8). ICMP/ICMPv6 type/code/id/seq.
- **Tree:** the root `Frame` node has the layer nodes as siblings, each covering its header bytes (as Wireshark's top-level
  protocol nodes); application nodes (DNS / TLS / HTTP (segment) / Data) follow the transport header and cover the payload, so
  siblings never overlap and children lie inside their parent. Bit-field pairs that share bytes (IPv4 flags + fragment offset,
  TCP data offset + flags) are one row. Relative/raw sequence numbers: raw is a child of the relative row.
- **HTTP (segment):** start line + header lines that end within the segment; the node ends after the blank line when the header
  section is complete. The body is complete when Content-Length bytes are present, or chunked data ends with the 0 chunk and
  its trailer terminator.
- **CWMP in Info:** only when the body is complete in the segment and ≤ `InfoFormatter.MaxCwmpBodyBytes` (64 KiB, "small"),
  starts with `<` (after BOM/whitespace) and Core's `CwmpParser` finds a known CWMP message. Inform → `Inform (e1, e2)`,
  others → `Kind.ShortName()` (e.g. `GPV`). Result: `POST /acs, Inform (1 BOOT)`. Without CWMP the request Info is
  `POST /acs` (version dropped, per the task); responses keep `HTTP/1.1 200 OK`.
- **Relative sequence numbers:** `relative = raw − base (mod 2^32)`. Base for the first segment in a direction: SYN → seq
  (relative 0), otherwise seq − 1 (relative 1). Ack uses the opposite direction's base. Callers pass `TcpRelativeBases`; PT1.4's
  stream tracker will compute them. The acceptance mentions a "Windows fixture"; none exists in the repo or on the box, so
  `InfoFormatterTests.Format_RelativeSequenceNumbers_MatchTshark_OnTcpSession` compares with tshark 4.4.19 output for a
  synthetic session (handshake across the 32-bit wrap, data, FINs, and a second mid-stream connection).
- **Malformed:** never throws; `Hints.Malformed` for truncated link/IP/transport headers, bad IHL/version/data offset, bad
  option lengths; the Info column appends ` [Malformed Packet]`. Tests: 10,000 random frames × all link kinds and 5,000
  mutated fixture frames × all link kinds, trees checked for nesting/overlap.
- **Review fixes (ReviewerBot PT1.3 @ `d1ad1f6`):**
  - M1: chunk sizes are parsed as `uint` (8 hex digits can exceed `int.MaxValue`) and the chunk bounds check uses
    `(long)pos + size + 2 > body.Length`. Sizes 7FFFFFFC–FFFFFFFF no longer throw from `InfoFormatter`/`ProtocolTreeBuilder`.
  - m1: TLS SNI uses `HttpSegment.Latin1` and CWMP event codes `HttpSegment.SanitizeText` (control/non-ASCII → '.').
  - m2: up to 40 TCP options are stored (40 NOPs in the 40-byte option area).
  - m4: TCP data offset < 5: the fixed 20-byte header is shown as a TCP node with the ports; the Header Length row shows the bogus
    value ("[bogus, must be at least 20]"); options and payload are not dissected; `Malformed` is set (as tshark).
  - n7: `ByteSource.ReadBounded` allocates at most the remaining length for seekable streams, otherwise grows from 64 KiB. A
    24-byte pcapng / 40-byte pcap claiming a 256 MiB block no longer allocates 256 MiB (was ~268 MB allocated, now < 4 MiB).
  - n8: UDP length > declared IP payload → `Malformed` (tshark "[BAD UDP LENGTH n > IP PAYLOAD LENGTH]"); a snap-truncated capture
    whose UDP length fits the declared IP payload stays `Truncated`.
  - TesterBot info: Raw frames whose version nibble is neither 4 nor 6 → `Malformed`. This is our own choice, not tshark's
    (r1-n10): tshark 4.4.19 shows such frames as "Raw packet data" without a malformed marker; only a 1-byte Raw frame is
    "[Malformed Packet]" there, because it is truncated. `LinkKind.Other` (unsupported link types) is not flagged.
  - 64 KiB CWMP limit: one IP packet is at most 65,535 bytes, so a 65,536-byte HTTP body cannot arrive in one frame; the test uses
    the largest body one frame can carry.
- **PT1.3 re-review 1 nits (branch feat/packet-trace-pt1.4, first commit):**
  - r1-n9: tests `ChunkedHttp_ChunkDataEndsAtSegmentEnd_IsHttpOnly` (`2\r\nXY` and `2\r\nXY\r`) — both give `POST /acs`; they
    kill the mutant that drops the `+2` in the chunk bounds check.
  - r1-n10: the Raw bad-version `Malformed` flag is documented as our own choice (see above).
  - r1-n11: a truncated TCP header of 4-19 bytes now sets `TransportKind.Tcp` with the ports (`TransportInfo.TruncatedHeader`);
    the TCP node covers the bytes present and only shows rows whose bytes are fully present; Info is `src → dst` (plus
    `[flags] Seq= Win=` from 16 bytes, as tshark) and ends with ` [Malformed Packet]`. Under 4 bytes there is still no TCP node.
- **m3 mutation equivalence (PT1.3 re-review 1):**
  - The `len < 2` mutant (TCP option length) is **not** equivalent: `len < 1` lets option length 1 through without `Malformed`.
    `DecoderReviewFixTests.TcpOptionLengthOne_IsMalformed` kills it.
  - "Ignore BodyComplete" **is equivalent**: `HttpSegment` stores `Body` only together with `BodyComplete = true`, so the next
    condition `http.Body is not { Length: > 0 }` already rejects every incomplete body.
  - The exact 64 KiB CWMP edge cannot be reached in one frame: the largest HTTP body one frame can carry is 65,473 bytes
    (Null/IPv6; Raw/Null over IPv4: 65,453), below 65,536.

## PT1.4 TCP stream tracker (branch feat/packet-trace-pt1.4)

- **API:** `TcpStreamTracker.Track(number, ticks, hasTimestamp, frame, link)` → `TcpSegmentResult { Summary, RelativeBases,
  IsRequestStart, State }`. Overloads take `CapturedFrame`, `RawFrame` or `CaptureFileFrame`. The returned `Summary` is the
  decoder summary with `StreamId`, `Direction` and stream hints filled in; stored frames are not modified (the ingest pipeline,
  PT1.6, decides where to keep the result). `GetConversation(id)` / `GetConversations()` return immutable snapshots.
- **Which frames get a stream:** TCP with both IP addresses and at least 14 TCP header bytes (ports, seq, ack, flags). Not TCP,
  non-first IP fragments, and TCP headers cut before the flags → `StreamId` −1, `Direction` Unknown, no bases. A truncated TCP
  header of 14–19 bytes (r1-n11) is tracked by ports/seq/flags; its payload length is 0.
- **Stream ids (Wireshark-like `tcp.stream` order, from 0):** one current conversation per canonical `TcpStreamKey`. A SYN or
  SYN-ACK starts a new stream when that direction already has a base and (its seq differs from the base, or the current stream
  saw a FIN or RST) — Wireshark `packet-tcp.c` "Port numbers reused". A retransmitted SYN with the same seq before any FIN/RST
  stays in the same stream. Later non-SYN segments of the tuple join the current stream.
- **Roles:** the SYN (no ACK) sender is the client; the SYN-ACK sender is the server. Without a SYN, the lower port is the
  server; equal ports → the lower endpoint in canonical order is the server (`RolesFromSyn = false`). A later SYN in the same
  stream fixes heuristic roles. Earlier frames keep the direction returned at the time.
- **Relative bases (Wireshark):** first segment of a direction: SYN → base = seq; otherwise base = seq − 1. If the ACK bit is
  set and the opposite direction has no base yet, opposite base = ack − 1. If the opposite base is still unknown it is reported
  as 0 (relative ack = raw ack).
- **Sequence analysis (per direction):** received sequence ranges (SYN and FIN count as one sequence number) are kept merged,
  at most 32; above that the two ranges with the smallest hole are merged (bounded memory, may hide a small gap). Offsets use
  signed 32-bit differences from the first sequence seen (Wireshark GT_SEQ/LT_SEQ), exact within 2 GiB.
  - Retransmission: the segment's whole sequence range was already received. Exception: keep-alive (0–1 byte starting one before
    the next expected seq, no SYN/FIN), as Wireshark.
  - Out-of-order: new (not fully received) data that lies below the highest sequence seen, i.e. a late segment filling a hole or
    a partial overlap. The segment that opens a gap (starts past the next expected seq; tshark "Previous segment not captured")
    is not `OutOfOrder`; it increments `TcpConversation.Gaps`.
  - Data after FIN: payload in a direction that already sent a FIN in an earlier segment.
- **State:** `Reset` if an RST was seen; `Closed` if FINs in both directions; `FinWait` if a FIN in one direction; `Partial` if no
  SYN/SYN-ACK was seen; `Established` if a SYN-ACK was seen and either the client's handshake ACK or data followed; otherwise
  `SynSent`.
- **SYN unanswered ≥ 3 s:** set on a later timestamped frame of a conversation that saw a SYN (no ACK), no SYN-ACK and no RST,
  when that frame's timestamp is ≥ 3 s after the SYN. Frames without a timestamp (PCAPNG SPB) are not used for this. There is no
  timer: a conversation whose last frame is the SYN is only flagged when another frame of it arrives.
- **Request starts (r2):** a client→server segment whose payload starts with an HTTP method token (`GET `, `POST `, `PUT `,
  `DELETE `, `HEAD `, `OPTIONS `, `PATCH `, `CONNECT `, `TRACE `), not a retransmission and not at a relative sequence already
  recorded. Stored per conversation as `RequestStart(FrameNumber, relative Sequence)`, max 1,024 (then `DroppedRequestStarts`).
- **Byte counts:** captured TCP payload bytes per direction, retransmissions included; SYN/FIN are not counted.
- **Bounded state (deferred PT1.3 n4):** `MaxConversations` (default 65,536) conversations in total (current and superseded
  streams). When exceeded, the least recently used conversation is evicted (`EvictedConversations`); if it was the current stream
  of its tuple, the tuple's next segment starts a new stream id. Per direction ≤ 32 sequence ranges; per conversation ≤ 1,024
  request starts. Hostile tests: 50,000 distinct flows with cap 1,000; 20,000 flows × (SYN, RST, SYN) with cap 500; 5,000 holes in
  one direction; 20,000 random frames × 6 link types; 20,000 mutated/cut TCP frames.
- **Never throws:** `Track` wraps the analysis in a catch-all (except `OutOfMemoryException`) that falls back to the decoder
  summary with `StreamId` −1. The constructor rejects a cap < 1.
- **tshark comparison:** `tests/fixtures/pcap/pt14-streams.pcap` (scapy, 31 frames). Stream ids and relative seq/ack in Info match
  tshark 4.4.19 on every frame; retransmission, out-of-order and port-reuse hints agree with tshark's "[TCP …]" prefixes.
