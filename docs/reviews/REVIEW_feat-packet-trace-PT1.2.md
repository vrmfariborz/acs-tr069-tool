# Review: PT1.2 managed PCAP/PCAPNG writers + readers

- Branch `feat/packet-trace-pt1.2` @ `ee173e4` (one commit), diff `720d676..ee173e4` (28 files, +2326/-0)
- Reviewer: ReviewerBot, Wed 2026-11-11 ~10:56–11:10 Asia/Tehran (UTC+3:30)
- Method: private clone `/tmp/rv-pt12` (detached at ee173e4; shared checkout not touched; no servers, Perf excluded).
  Release build + `dotnet test --filter "Category!=Perf"` + XPlat coverage; 20 source mutations on key lines; throwaway fuzz /
  hostile-input harness `/tmp/rv-fuzz` (net10 console referencing the built `AcsTool.PacketCapture.dll`); external validation
  with **Wireshark 4.4.18 tshark/capinfos/editcap/mergecap** (Debian trixie .debs extracted into `/tmp/rv-ws`, no root),
  **scapy 2.8.0** and **dpkt 1.9.8** (`pip --user`).

## Verdict: FIXES NEEDED (2 Major)

Format handling is correct and well tested; external tools agree byte-for-byte/value-for-value. The two Majors are both
hostile-file resource problems in the reader (users open untrusted captures, and the reader runs in the same process as the proxy).

## CI (verified with gh)
- Run 42976708866: **success**, head `ee173e4ccc06…` (= branch tip), 2026-11-11 10:33–10:35 Asia/Tehran.
- linux: Core 348+2s, Proxy 108, Simulator 101, Presentation 63, PacketCapture 173+5s → 793 passed, 7 skipped. 0 warnings.
- windows: Core 348+2s, Proxy 108, Simulator 101, Presentation 63, PacketCapture 174+4s → 794 passed, 6 skipped. 0 warnings.

## Local run (box)
- Release build: 0 warnings, 0 errors (AnalysisLevel 10.0-recommended, TreatWarningsAsErrors).
- All tests (`ACSTOOL_SKIP_NET_TIMEOUT=1` locally, so Core skips 2 extra): 792 passed, 8 skipped, 0 failed.
  PacketCapture 174 passed, 4 skipped; **FileFormatTests = 73** (72 run + Capinfos skipped without capinfos).
- `Capinfos_AcceptsWriterOutput_WhenOnPath` with real capinfos 4.4.18 on PATH: **passed**.
- Coverage of `src/AcsTool.PacketCapture/Files/*` (FileFormatTests): **lines 535/570 (93.9 %), branches 252/285 (88.4 %)**.
  Uncovered: writers' `Flush()`, public `PcapReader/PcapngReader(Stream)` ctors, some CaptureFileException ctors.
- Mutations: 17 effective; **15 killed**, 2 survived (+1 equivalent, 2 no-op mutants discarded).
  Killed: trailer-length check, EPB padding, per-section IDB reset, MaxBlockBytes (pcapng + pcap), round-half, budget `>`,
  option padding, SPB snaplen cap, if_tsoffset, OPB u16 interface id, tsresol support check, comment join, option-past-block,
  SHB major version, PCAP µs truncation, ReadAll error capture.
  **Survived:** `opt_endofopt` → keep parsing (no test with data after endofopt); PCAP linktype `& 0xFFFF` removed (no test with FCS bits set).

## Format correctness (checked against draft-ietf-opsawg-pcap / -pcapng and Wireshark 4.4.18)
- SHB: BOM detection both orders, length read in the section's order, min 28, %4, trailer check, major must be 1 (minor free). OK.
- IDB: linktype u16 + reserved, snaplen u32 (0 = unlimited), if_name 2 / if_description 3 / if_tsresol 9 / if_filter 11 (type 0) /
  if_tsoffset 14 (i64 s). 10^-n ≤ 38 and 2^-n ≤ 126 via Int128, no overflow; offset applied; clamped to DateTime range. OK.
- EPB/OPB: captured vs block checked, 32-bit padding, options after padded data, trailer checked; OPB uses u16 if-id + drops. OK.
- SPB: captured = min(original, block, snaplen); HasTimestamp=false. OK.
- Options: code/len/pad4, stops at endofopt or end, missing endofopt tolerated, unknown codes skipped, overrun → CFE. OK.
- Multi-section/multi-interface: per-section byte order and IDB table, file-global ids. OK.
- PCAP: 0xA1B2C3D4 / 0xA1B23C4D in both orders, major 2, linktype low 16 bits. OK.
- Timestamps: ns→ticks rounds half away from zero (same as live `ToUtcTicks`); PCAP writer µs truncates, ns lossless; 2106 limit enforced.
- **External validation (writer):** files from PcapngWriter (3 IDBs Ethernet/Null/SLL2, 40 EPBs, data 14–22 B for every padding
  case, UTF-8 comments) and PcapWriter ns/µs (incl. a 2106-02-07 timestamp): tshark reads with no errors and every
  interface id / epoch time / cap_len / len / comment matches expected (0 mismatches); capinfos shows if_name, if_description,
  if_filter, tsresol 7, shb_os/userappl; scapy and dpkt read all three.
- **External validation (reader):** reader output on all fixtures matches tshark (tshark shows the unknown 0xBAD block as a record;
  the reader skips it per spec). Files made by **editcap/mergecap 4.4.18** (pcapng from ns pcap, comments, merged 2-IDB file,
  DSB from `--inject-secrets`, nsecpcap, pcap) all read with values equal to tshark's (DSB skipped).

## Fuzz / hostile input (harness `/tmp/rv-fuzz`)
- Truncation at every offset of all 10 fixtures + a writer-made file (plain + non-seekable trickle): 4,206 cases.
- Random mutation (bit flips, byte sets, interesting u16/u32 incl. lengths 0/8/12/0x00FFFFFC/0x7FFFFFFF/0xFFFFFFFF, magics, BOMs;
  inserts/deletes; every 10th via trickle stream): 60,000 + 500,000 cases.
- Result: **564,206 cases, 0 non-CaptureFileException exceptions, 0 cases > 1 s, 0 cases allocating > 64 MiB, 0 bad offsets**,
  truncated reads always a prefix of the full read with `Error.Offset ≤ cut`.
- Hand-built hostile files (the random fuzz cannot reach these):

| Case | Input | Result |
|---|---|---|
| EPB with 100k empty `opt_comment` | 390 KiB | 0.94 s, 9.5 GiB allocated |
| EPB with 200k empty `opt_comment` | 781 KiB | 5.0 s, 37 GiB allocated |
| EPB with 400k empty `opt_comment` | 1.5 MiB | **43 s, 149 GiB allocated** (quadratic; a 16 MiB block ≈ 4M options ≈ 1 h per block) |
| 2,000,000 IDBs | 38 MiB | 2M interfaces kept, ~350 MiB working set (≈9×) |
| 1,000,000 SHBs | 27 MiB | 1M sections kept, ~120 MiB allocated |
| 4,000 EPBs × 65,000-byte comment, 0 data | 248 MiB | 0 bytes counted against MaxBytes, 260M comment chars, **1.1 GiB working set** |
| 8 × 16 MiB unknown blocks | 128 MiB | OK, 2 × 16 MiB allocated per skipped block |
| 16 MiB length claim then EOF | 48 B | Truncated error at right offset; 16 MiB allocated first (bounded) |
| PCAP, 300k zero-length records | 4.6 MiB | stops at 200,000 frames, StoppedAtLimit = true |

## Findings

### M1 (Major) Quadratic comment joining: a 1.5 MiB file blocks the reader for 43 s; a 16 MiB block for about an hour
- `src/AcsTool.PacketCapture/Files/PcapngReader.cs:328` `Append` does `existing + "\n" + value` per option, called from `:313`
  (packet comments) and `:160` (SHB comments). N `opt_comment` options of 4 bytes each → O(N²) char copies. Measured above.
- `ReadAll` has no cancellation, so PT1.13 "Open file" on a hostile capture pins a core and churns GC for minutes to hours.
- Fix: collect into a `List<string>`/`StringBuilder` and `string.Join` once; also cap per-block comment count/length
  (e.g. keep the first 64 KiB of comment text and ignore the rest). Add a regression test (e.g. 200k empty comments < 1 s).

### M2 (Major) The D8 budget counts only `Data` bytes; interfaces, sections and comments are unbounded (≈2–9× file size in memory)
- `CaptureFileReader.cs:72` checks only `frames.Count` and `frame.Data.Length`. `PcapngReader.cs:206` (`_interfaces.Add`),
  `:168` (`_sections.Add`) and comment strings (UTF-16, 2× their UTF-8 size) are never budgeted; skipped blocks never count toward
  `MaxFrames` either.
- Measured: 38 MiB of IDBs → 2M `CaptureFileInterface` records (~350 MiB); 248 MiB of comment-only EPBs → 1.1 GiB working set
  with 0 bytes counted. A ~1 GiB hostile file → several GiB → OOM of the whole app (proxy included).
- D8 / design §7 says offline files obey the same budget, with a worst case of ~160 MiB.
- Fix: count comment bytes (and option strings) toward `MaxBytes`, or cap comment length per frame; cap interfaces (e.g. 65,536)
  and sections (e.g. 1,024) as corrupt beyond that; optionally count skipped/metadata blocks toward a block limit.
  Add tests for each cap. Update IMPLEMENTATION_NOTES "Errors and budget" to say what is counted.

### m1 (Minor) Writers accept frames that Wireshark and our own reader reject
- `PcapWriter.cs:56-75`, `PcapngWriter.cs:92-120`: no check of `data.Length` against the snap length or any maximum.
  A 17 MiB frame gives files tshark calls corrupt ("bigger than maximum of 262144") and `CaptureFileReader` rejects
  (`MaxBlockBytes`). Data > snaplen (100 B with snaplen 10) is also written silently.
- Fix: throw `ArgumentOutOfRangeException` when `data.Length > snapLength` (if non-zero) or > 262,144; add tests.

### m2 (Minor) Reader state after a CaptureFileException is undefined; the next TryReadNext resumes inside the bad block
- `PcapngReader.cs:86` throws after consuming only the 8-byte header. Calling `TryReadNext` again (the streaming API allows it)
  parses the block body as new headers: in the harness, 5 more errors at offsets 168, 176, 184… and, with luckier bytes,
  could return garbage frames. `ReadAll` is fine because it stops.
- Fix: make the fault sticky (remember the exception; rethrow it or return false on later calls) and document it on
  `ICaptureFileReader.TryReadNext`; add a test.

### m3 (Minor) Test gaps
- No test with data after `opt_endofopt`, with FCS bits in the PCAP linktype field (both mutants survived), with a truly unknown
  option code (the fixture's code 2 on an EPB is `epb_flags`), or for M1/M2/m1/m2 above.
- Suggest adding the Wireshark-made files I produced (`editcap -F pcapng`, `mergecap` 2-IDB merge, `editcap --inject-secrets`
  with a DSB, `editcap -F nsecpcap`). They are small and derived from the repo's own synthetic fixtures. A real tcpdump ns file
  is still missing.

### Nits
- n1 `PcapngReader.cs:275-284` and `:302`: each block body is allocated, then copied again (`rest[..^4]`), then the packet is copied
  again (`ToArray`), so 3 copies of every frame and 2×16 MiB for each skipped block. Read into a reusable/pooled buffer, and skip
  unknown blocks without keeping them.
- n2 `PcapngWriter.cs:244`: pooled block buffers go back to `ArrayPool.Shared` uncleared, so packet bytes (cleartext CWMP auth
  headers) stay in the shared pool. Use `Return(_array, clearArray: true)`.
- n3 `CaptureFileReader.cs:30-49`: if `stream.Read` throws a non-CaptureFileException before the reader takes ownership, the
  stream isn't disposed (the catch only handles CaptureFileException). Writers likewise don't dispose the stream when the header
  write in the constructor throws.
- n4 `CaptureFileModel.cs:53`: `CaptureReadLimits` isn't validated. A negative `MaxBlockBytes` becomes a huge uint and disables
  the cap.
- n5 Writer default snap length is 262,144 (`PcapWriter.cs:26`, `PcapngWriter.cs:20`), but D8 `SnapLength` is 65,535. Callers
  should pass the capture's real value, so either drop the default or document it.
- n6 `FileFormatTests.cs:852`: the result of `WaitForExit(10_000)` is ignored, so `ExitCode` throws if capinfos is still running.
  stderr is redirected but never read.
- n7 `make_fixtures.py:10` refers to "Fixture* constants" that don't exist (the expected values are inline in the tests).
- n8 Joining comments with `\n` loses information when a comment contains `\n`. Consider `IReadOnlyList<string>` when mapping to
  `CapturedFrame` in PT1.13.

## Deviations (author's list)
- `CaptureFileFrame` instead of `CapturedFrame`: **accept**. `CapturedFrame` needs `FrameSummary` (PT1.3), the fields map 1:1
  plus `HasTimestamp`, and PT1.13 does the mapping.
- scapy fixtures instead of Wireshark/tcpdump ones: **accept for now**. This review closes most of the gap: tshark, capinfos,
  editcap and mergecap 4.4.18 agree with both readers and accept both writers. Add the editcap/mergecap files (m3); the tcpdump
  ns file is still open.
- SPB `HasTimestamp=false`, time = Unix epoch: **accept** (matches the spec; Wireshark also shows no time). PT2 correlation must
  skip frames where `HasTimestamp` is false; note that in TASKS PT2.
- Multiple comments joined by `\n`: **accept the behaviour, not the implementation** (M1; n8).
- `PcapWriter` defaults to ns: **acceptable** (lossless; Wireshark/libpcap ≥ 1.5 and tcpdump read it). Since PCAP export is the
  "legacy" option for old tools, µs would be the safer default, or let the PT1.12 export dialog choose. Judgement call, not blocking.

## Fixtures and licensing
- `python3 make_fixtures.py --scapy` (scapy 2.8.0) regenerates **all 10 files byte-identical**. Total about 3 KB.
- Synthetic payloads, RFC 5737 192.0.2.x addresses and locally administered MACs, so there's no third-party capture data. scapy
  (GPL-2.0) is only an optional generator; its output isn't a derivative work, and nothing ships in the app. OK.

## Docs vs code
- IMPLEMENTATION_NOTES PT1.2 and the TASKS "Landed" note match the code, except:
  - "Errors and budget" should say `MaxBytes` counts frame data only (or the new caps after M2).
  - The capinfos test has now run once (reviewer, capinfos 4.4.18). It isn't in CI.
- Design §9's "fallback to SharpPcap reader for unrecognised formats" isn't implemented. That's fine for PT1.2; keep it in mind
  for PT1.13.

## Not verified
- tcpdump-made ns file and a capture saved by the Wireshark GUI on Windows (the editcap/mergecap output stands in).
- Windows-specific file I/O (CI Windows job green only).
- Performance on large legitimate files (> 100 MB) beyond the hostile cases above.

---

# Re-review 1 @ 2f977fd

- Branch `feat/packet-trace-pt1.2` @ `2f977fd` (one fix commit), diff `ee173e4..2f977fd` (22 files, +1044/-37)
- Reviewer: ReviewerBot, Fri 2026-12-04 ~05:34–05:45 EST
- Method: fresh private clone `/tmp/rv-pt12` (detached at 2f977fd; shared checkout untouched, still on spike/pt0-npcap).
  Release build + full `dotnet test --filter "Category!=Perf"` with XPlat coverage; 20 source mutations; throwaway harness
  `/tmp/rv-fuzz` (fuzz + sticky checks, hostile files, cap edges, legitimate large files, writer size checks); Wireshark
  4.4.19 tshark/capinfos/editcap/mergecap re-extracted without root (`/tmp/rv-ws`); scapy 2.8.0.

## Verdict: OK TO MERGE

Both Majors are fixed and measured. m1–m3 and n2/n3/n4/n6/n7 are fixed. What's left is a handful of nits; none blocks.

## CI (verified with gh)
- Run 47313540571: **success**, head `2f977fd54cd6…` (= branch tip), 2026-12-04 05:11–05:13 EST.
- linux: Core 348+2s, Proxy 108, Simulator 101, Presentation 63, PacketCapture 208+5s. 0 warnings.
- windows: Core 348+2s, Proxy 108, Simulator 101, Presentation 63, PacketCapture 209+4s. 0 warnings.

## Local run
- Release build: 0 warnings, 0 errors.
- Full suite: 828 passed, 7 skipped, 0 failed. PacketCapture 209 passed, 4 skipped.
- **FileFormatTests + FileFormatHardeningTests: 108 test cases** (was 73).
- Capinfos test with real capinfos on PATH: passed.
- Coverage of `src/AcsTool.PacketCapture/Files/*`: **lines 629/664 (94.7 %), branches 294/323 (91.0 %)** (was 93.9 / 88.4 %).
  Uncovered in the new code: `PcapWriter.DisposeStreamOnFailedOpen` catch (`PcapWriter.cs:82-85`, Dispose throwing IOException).
- Mutations: 20 applied; **19 killed, 1 survived**.
  - m3 survivors from the first review are now **killed**: `opt_endofopt` continue (2 tests), PCAP link-type `& 0xFFFF` (3 cases).
  - Also killed: comment count cap, comment byte cap, section cap (disabled and off-by-one), interface cap (disabled and
    off-by-one), metadata cap, metadata string charge, FrameCost comment term, sticky error (pcapng and pcap), writer max-size
    and snap-length checks, pcapng writer size-check call, pool clear, limits validation.
  - The 400k-comment test also fails when each comment allocates a big string, so it guards the M1 bound.
  - **Survived:** `handedOff` guard in `CaptureFileReader.Open` (`CaptureFileReader.cs:54`). Equivalent in practice: once handed
    off, the reader constructors close the stream themselves on a header failure, so the mutant only double-disposes.

## Hostile-file repros (defaults)

| Case | ee173e4 | 2f977fd |
|---|---|---|
| EPB with 400k empty comments (1.5 MiB) | 43 s, 149 GiB allocated | **15 ms, 3.1 MiB allocated**, comment = 64 kept (63 chars) |
| EPB with 400k 1-byte comments (3 MiB) | 3 s, 19 GiB | 2 ms, 6.1 MiB |
| EPB with 16 MiB of 60 KB comments | n/a | 15 ms, 31 MiB allocated |
| SHB with 200k comments | n/a | 6 ms, 1.5 MiB |
| OPB with 400k empty comments | n/a | 2 ms |
| 2,000,000 IDBs (38 MiB) | 2M interfaces kept, ~350 MiB | **stops at 65,536 interfaces**, 11.5 MiB allocated |
| 1,000,000 SHBs (27 MiB) | 1M sections kept | **stops at 1,024 sections** (offset 28,672), 0.2 MiB |
| 4,000 EPBs × 65,000-byte comment, 0 data (248 MiB) | 1.1 GiB working set, nothing counted | **stops at 1,032 frames**, StoppedAtLimit, charged 128 MiB, peak live heap 177 MiB |
| ~1 GiB: 16,000 EPBs × 65,000-byte comment (992 MiB) | n/a | same 1,032 frames, peak live heap 177 MiB |
| 300 IDBs × 3 × 65,535-byte option strings (56 MiB) | n/a | stops at 42 interfaces (metadata 16 MiB) |
| 1,024 SHBs × 64 KiB comments (64 MiB) | n/a | stops at 127 sections (metadata 16 MiB) |
| 300k SPBs / pcap zero-length records | n/a | stop at 200,000 frames |

The 177 MiB peak live heap for comment floods is about the 128 MiB budget plus the 200k-frame-list overhead and the
3 copies per block (deferred n1). It's bounded and doesn't grow with file size.

## Cap edges
- Sections: 1,024 → OK; 1,025 → corrupt at offset 28,672 (the 1,025th SHB).
- Interfaces: 65,536 → OK; 65,537 → corrupt at 1,310,748. Across sections: 2 × 32,768 → OK; +1 → corrupt at 1,310,776. The
  interface cap is file-wide.
- Metadata: 4 records × 64 = 256 with MaxMetadataBytes 256 → OK; 5 → corrupt at the 5th record. With a 1,000-char if_name:
  4,192 → OK; limit 4,191 → corrupt.
- Comments per block: 64 → 64 kept; 65 → 64 kept (the 65th ignored, no error). Bytes: 32,768 + 32,768 → both kept (65,537 chars
  with the newline); 32,768 + 32,769 + "c" → the middle one ignored, "c" kept.
- MaxBytes with comments: one frame (10 data + 100-char comment = 210): 210 → kept, 209 → stopped. Two frames: 420 → 2, 419 → 1.
- Sticky: the original m2 repro (block length 0x7FFFFFF0) now rethrows the same exception on every later call, with Position
  unchanged. In the fuzz run no sticky violations were seen either.
- Limits validation: MaxBlockBytes 27 rejected, 28 accepted; comment caps 0 accepted; `with { MaxFrames = 0 }` rejected.

## Fuzz
- Truncation at every offset of all 16 fixtures (plain + non-seekable trickle): 6,442 cases.
- Random mutations: 300,000 (every 10th via trickle; sticky check on every 5th and every truncation).
- **306,442 cases: 0 non-CaptureFileException exceptions, 0 cases > 1 s, 0 allocations > 64 MiB, 0 bad offsets, 0 prefix
  violations, 0 sticky violations.**

## Legitimate files
- 128 MiB pcapng written by PcapngWriter (158,127 frames of 800 B, AcsTool comment on every 5th) → all 158,127 read, no stop,
  no error, 473 ms.
- 128 MiB classic pcap → all 164,483 frames read.
- All 16 fixtures, including the six `ws-*`, read by tshark without errors, and the reader matches tshark's values.
- **ws-* provenance:** regenerated with editcap/mergecap. The pcap files are byte-identical. The four pcapng files differ in
  exactly one byte: the tool version string, 4.4.18 (committed) vs 4.4.19 (today's Debian package). The provenance is confirmed.
- `make_fixtures.py --scapy` regenerates the other 10 fixtures byte-identical.

## Status of previous findings
| ID | Status | Evidence |
|---|---|---|
| M1 quadratic comment join | **Fixed** | List + one `string.Join` (`PcapngReader.cs:399-414`); 400k comments 15 ms / 3.1 MiB (claim: < 5 s, < 32 MiB) |
| M2 budget ignores comments/metadata | **Fixed** | `FrameCost` = data + 2 × comment chars (`CaptureFileReader.cs:78-85, 99-103`); section/interface/metadata caps (`PcapngReader.cs:175-178, 232-235, 374-382`) |
| m1 writer frame size | **Fixed** | `PcapWriter.CheckFrameSize` (`PcapWriter.cs:149-160`), called by both writers. Verified: snap 10 / 100 B rejected; 262,144 B accepted; 262,145 B rejected even with snap 300,000 |
| m2 sticky errors | **Fixed** | Both readers wrap `TryReadNext` and rethrow the stored error |
| m3 surviving mutants | **Fixed** | Both killed (see above) |
| n2 pool not cleared | **Fixed** | `Return(_array, clearArray: true)` (`PcapngWriter.cs:258`), tested |
| n3 stream leak on open failure | **Fixed** | `CaptureFileReader.cs:31-58`, writer constructors |
| n4 limits not validated | **Fixed** | `CaptureReadLimits` init accessors (`CaptureFileModel.cs:82-109`) |
| n5 writer default snap 262,144 | **Documented** (as agreed) | Constructor xmldoc; IMPLEMENTATION_NOTES n5 |
| n6 capinfos WaitForExit | **Fixed** | Async pipe reads + timeout + kill (`FileFormatTests.cs`) |
| n7 make_fixtures "Fixture*" | **Fixed** | Wording changed |
| n1 extra copies, n8 comment list | Deferred | Documented in IMPLEMENTATION_NOTES |

## New findings (all Nits)
- **r1-n1** `PcapWriter.cs:147`: the xmldoc says `CaptureFileReader` rejects frames over 262,144. It doesn't: the reader only
  rejects records over `MaxBlockBytes` (16 MiB). I checked a pcap record with incl_len 300,000, which reads fine. Fix: say
  "Wireshark calls such files corrupt".
- **r1-n2** `CaptureFileModel.cs:86`: `MaxBlockBytes` has no upper bound. `int.MaxValue` is accepted, which switches off the
  pre-allocation cap that stops a 4 GiB length claim. Only a caller can set it. Fix: cap it at e.g. 256 MiB, or document it.
- **r1-n3** Writers check `data.Length` only, not `originalLength`. A frame with originalLength = int.MaxValue and 10 bytes of
  data is written. That's legal (a snapped packet) but unusual. Informational only.
- **r1-n4** IMPLEMENTATION_NOTES M1 and the `CommentCollector` xmldoc say "later smaller comments can still be kept". That's
  true only for the byte cap. Once the 64-comment count cap is reached, every later comment is dropped. Fix: qualify the sentence.
- **r1-n5** The count cap also drops *empty* comments, so 400k empty comments become 63 newlines. Harmless.
- **r1-n6** IMPLEMENTATION_NOTES provenance: "left untracked in the worktree by an earlier stopped run" can't be checked from
  here. The 4.4.18 version string supports the claim.
- **r1-n7** `PcapngWriter` constructor disposes the stream in its catch without guarding against Dispose throwing;
  `PcapWriter.DisposeStreamOnFailedOpen` does guard. Cosmetic inconsistency.

## Docs vs code
IMPLEMENTATION_NOTES "Errors and budget" and "Review fixes", the design §7 offline-budget sentence, and the TASKS "Review
fixes" and PT2 SPB note match the code and the defaults (64 / 65,536 / 1,024 / 65,536 / 16 MiB). The copied review
`docs/reviews/REVIEW_feat-packet-trace-PT1.2.md` is identical to my notes. Exceptions: r1-n1 and r1-n4.

## Not verified
- A tcpdump-made ns file and a capture saved by the Wireshark GUI.
- Windows-specific behaviour beyond the green CI Windows job.
- Reader snap-length enforcement on read: the reader doesn't trim records to the file's snaplen. That's pre-existing and not a
  regression.
