# Review: PT1.3 frame decoder, protocol tree and Info formatter

- Branch `feat/packet-trace-pt1.3` @ `d1ad1f6`, base `main` @ `1d4ec76`. Two commits: `3f75fb7` (PT1.2 re-review nits) and
  `d1ad1f6` (PT1.3). 24 files, +3685/-7.
- Reviewer: ReviewerBot, Fri 2026-12-04, 06:14–06:35 EST (America/New_York)
- Method: fresh private clone `/tmp/rv-pt13/repo` (shared checkout untouched, still on `spike/pt0-npcap`). Release build and
  `dotnet test --filter "Category!=Perf"`, with XPlat coverage. 20 source mutations. Throwaway harnesses in `/tmp/rv-pt13`
  (`harness` compares against the oracle, `fuzz`, `probe`, `pdn` checks PacketDotNet). Oracle: tshark 4.4.19 (`/tmp/rv-ws`).
  Packet generator: scapy 2.8.0. 108 generated packets, one pcap per link type, plus the earlier `/workspace/projects/pt13-work`
  pcaps. No source changes, commits or pushes.

## Verdict: FIXES NEEDED (1 Major)

The decoding mostly matches tshark for every link type, VLAN/QinQ, Null/Loop byte order, TCP options and ICMP/ICMPv6.
The relative sequence numbers match tshark. But a crafted **chunked HTTP** segment makes both `InfoFormatter.Format` and
`ProtocolTreeBuilder.Build` throw `IndexOutOfRangeException` / `ArgumentOutOfRangeException`. That breaks the documented
"never throws" contract for hostile captures. The fix is one bounds check. The 3f75fb7 nits are all done.

## CI (verified with gh)
- Run 47322982397: **success**, head `d1ad1f65c148…` (= branch tip), 06:11–06:13 EST. Both linux and windows succeeded.
- linux: Presentation 63, Simulator 101, Core 348+2s, Proxy 108, PacketCapture 288+5s → 908 passed / 7 skipped.
- windows: Presentation 63, PacketCapture 289+4s, Core 348+2s, Proxy 108, Simulator 101 → 909 passed / 4 skipped. The
  `--smoke-exit` step ran (job green).

## Local run
- Release build: 0 warnings, 0 errors.
- Full suite, 3 runs: each 909 passed, 6 skipped, 0 failed. No flakiness.
- PT1.3 test classes: **78 test cases** (FrameDecoderTests 18 methods, InfoFormatterTests 10, ProtocolTreeTests 8,
  DecoderHostileInputTests 7, plus InlineData rows).
- Coverage of the new `src/AcsTool.PacketCapture/Decode/*` and `Model/*`: **lines 1098/1338 (82.1 %), branches 690/1056 (65.3 %)**.

  | File | Lines | Branches |
  |---|---|---|
  | FrameParser.cs | 86.8 % | 84.5 % |
  | HttpSegment.cs | 93.0 % | 80.9 % |
  | ProtocolTreeBuilder.cs | 88.2 % | 74.8 % |
  | InfoFormatter.cs | 86.8 % | 73.6 % |
  | DnsSummary.cs | 76.6 % | 50.0 % |
  | TlsRecordSniffer.cs | 60.6 % | 36.5 % |
  | ProtocolNames.cs | 62.4 % | 54.7 % |
  | CapturedFrame.cs | 97.1 % | 50.0 % |

## Status of the 3f75fb7 nits (PT1.2 re-review)
| Nit | Status | Evidence |
|---|---|---|
| r1-n1 `PcapWriter.cs:146` comment | **Fixed** | Now "Wireshark calls such files corrupt (PT1.2 review m1)". The false claim that the reader rejects frames over 262,144 is gone. |
| r1-n2 `MaxBlockBytes` upper bound | **Fixed** (one residual nit) | `MaxBlockBytesLimit = 256 MiB` (`CaptureFileModel.cs:83`), enforced in the init accessor, so the constructor and `with` both check it. Test `CaptureReadLimits_MaxBlockBytes_HasUpperBound` passes. **Residual:** the readers allocate the claimed block before reading it (`new byte[length - 12]` at `PcapngReader.cs:158`, `new byte[included]` at `PcapReader.cs:130`). With `MaxBlockBytes = 256 MiB`, a 24-byte pcapng and a 40-byte pcap that claim a 256 MiB block each caused a **256 MiB allocation** before "Truncated" was thrown. The default 16 MiB caps this at 16 MiB. See n7. |
| r1-n4 comment-cap wording | **Fixed** | The `CommentCollector` xmldoc (`PcapngReader.cs:396`) and IMPLEMENTATION_NOTES M1 now say a later smaller comment can be kept only when the byte cap was hit, and that once the count cap is reached every later comment is dropped. |
| r1-n7 `PcapngWriter` ctor Dispose guard | **Fixed** | `PcapngWriter.cs:55-61` wraps `stream.Dispose()` in try/catch (IOException), the same as `PcapWriter.DisposeStreamOnFailedOpen`. Test `Writers_HeaderWriteFailure_KeepsOriginalError_WhenDisposeThrows` passes. |

## Oracle comparison (tshark 4.4.19)
Links: Ethernet, Null (LE and BE family), Loop (BE), Raw, SLL, SLL2. Each was tested with IPv4/IPv6 × TCP/UDP/ICMP.
- **Addresses, ports, transport and Info text match tshark** for all 6 link types × 2 IP versions × 3 transports. The only
  differences are the known ones: our TCP Info shows raw seq/ack unless the caller passes `TcpRelativeBases`, and tshark adds
  analysis prefixes such as "[TCP Retransmission]".
- Null/Loop byte order: for DLT_NULL both byte orders decode (v4 family 2, v6 24/28/30), matching tshark. For DLT_LOOP only
  big-endian is accepted, also matching tshark.
- VLAN (0x8100), QinQ (0x8100/0x8100, 0x88A8/0x8100, 0x9100/0x8100): decoded. Three stacked tags: we stop after 2 (documented),
  and tshark decodes all three (n5).
- IPv4 options, Ethernet padding (total-length clip), DF: match.
- IPv6 Hop-by-Hop + Destination, Routing: TCP found. ESP / No Next Header: stop, with an Info text of our own. AH: both we and
  tshark flag malformed in the crafted case.
- Fragments: non-first IPv4/IPv6 fragments are not dissected (documented). The first fragment with MF is shown by us as
  UDP/TCP. tshark, with its default IP reassembly on, shows "Fragmented IP protocol (proto=UDP …)". With
  `ip.defragment:FALSE`, tshark shows the UDP ports like we do. Acceptable.
- TCP options (MSS, WS, SACK_PERM, TS, SACK), URG, all flags incl. NS ("AE"): Info matches tshark.
- ICMP/ICMPv6 echo, unreachable, TTL exceeded, redirect: match, apart from tshark's "(request in N)" pairing and spacing.
- DNS: our Info is the DNS summary ("Standard query 0x1234 A acs.example.com"). That is richer than tshark's plain UDP line
  when DNS dissection is off. Fine.
- TLS ClientHello/SNI, alerts, application data: match tshark.
- HTTP/CWMP: see below.
- Relative seq/ack: the test's expected strings equal tshark's `_ws.col.Info` for `/workspace/projects/pt13-work/tcp-session.pcap`
  (handshake across the 32-bit wrap, data, FINs, second mid-stream connection). Wraparound is handled with `unchecked`.

## Findings

### M1 (Major) Crafted chunked HTTP throws from InfoFormatter and ProtocolTreeBuilder
`src/AcsTool.PacketCapture/Decode/HttpSegment.cs:254`
```csharp
if (pos + size + 2 > body.Length || body[pos + size] != (byte)'\r' || body[pos + size + 1] != (byte)'\n')
```
`size` comes from `int.TryParse(..., NumberStyles.AllowHexSpecifier)`, so it can be anything from `int.MinValue` to
`int.MaxValue`. The `pos + size + 2` addition overflows, and `body[pos + size]` can be out of range.
Repro: Ethernet/IPv4/TCP payload `POST /acs HTTP/1.1\r\nTransfer-Encoding: chunked\r\n\r\n7FFFFFFF\r\nab\r\n0\r\n\r\n`.

| Chunk size text | InfoFormatter.Format | ProtocolTreeBuilder.Build |
|---|---|---|
| `7FFFFFFC`, `7FFFFFFD`, `7FFFFFFE`, `7FFFFFFF` | **IndexOutOfRangeException** | **IndexOutOfRangeException** |
| `80000000`, `FFFFFFFE` | **ArgumentOutOfRangeException** | **ArgumentOutOfRangeException** |
| `40000000`, `3B9ACA00` | `POST /acs` | ok |

This contradicts the class docs ("Never throws") and IMPLEMENTATION_NOTES ("Malformed: never throws"). Any offline file or live
frame can carry this payload. If the tree or Info is built on a background task without a catch, the exception is unhandled.
Fix: reject negative sizes and do the arithmetic in `long`:
```csharp
if (size < 0 || (long)pos + size + 2 > body.Length || body[pos + size] != (byte)'\r' || body[pos + size + 1] != (byte)'\n')
    return false;
```
Add tests for chunk sizes `7FFFFFFF` and `80000000`. The existing `HttpChunkedWithBadChunkSize_IsHttpOnly` uses `zz`, which is
rejected by `TryParse` before reaching this line. Mutation M12 (the long-safe version) **survived**, so no test guards this.

### Minor
- **m1 Control characters reach UI strings from TLS SNI and CWMP event codes.**
  - `TlsRecordSniffer.cs:152`: `Encoding.ASCII.GetString` keeps bytes < 0x20.
  - `InfoFormatter.cs:226`: the CWMP `EventCode` is copied verbatim.
  - Repro: a ClientHello SNI `a \x1b[31m \0 \n b` gives Info `Client Hello (SNI=a<ESC>[31m<NUL><LF>b)` and a tree row
    `Server Name: …`. An Inform whose `<EventCode>` contains `&#xA;` gives `POST /acs, Inform (1 BOOT<LF>X, M Reboot)`.
  - HTTP start lines and headers are sanitised (`HttpSegment.Latin1` maps non-printables to '.'), and so are DNS names. The fix
    is to apply the same rule to SNI and event codes.
- **m2 TCP options: only the first 10 are kept.** `_tcpOptions = new TcpOptionInfo[10]` (`FrameParser.cs:96`, loop at 626).
  A 40-byte option area of NOPs is legal and holds 40 options. The tree's "Options: (40 bytes)" node then lists only 10
  children, which cover bytes 54–63. There is no overlap, but the list is incomplete. An MSS/WS/TS option placed after the
  10th option is missing from Info too. Fix: size the array to 40 (the maximum option bytes), or append a "[…] N more
  options" row. Mutation M08 survived.
- **m3 Test gaps.** Of 20 mutations, 6 were killed, 13 survived and 1 did not compile.

  | Killed | Survived |
  |---|---|
  | Null BE-family fallback, Loop byte order, IPv4 non-first fragment skip, relative base for a non-SYN first segment, relative wraparound, ZeroWindow hint | VLAN cap 2→3, VLAN type 0x88A8 dropped, IPv6 extension limit 8→64, TCP option length 0 not marked malformed, TCP option array 10→40, request-without-CL complete, chunk overflow made safe, CWMP ignores BodyComplete, CWMP ignores 64 KiB limit, Latin1 keeps control chars, UDP length < 8 not malformed, TLS SNI encoding, IPv6 non-first fragment parsed |

  Some of these are equivalent or cosmetic. The real gaps are the M1 overflow, the CWMP BodyComplete gate, and the 64 KiB
  limit. The BodyComplete test `Format_InformBodySplitAcrossSegments_ShowsHttpOnly` cuts 200 bytes, so the XML is broken and
  `CwmpParser` fails anyway. A case where the XML is complete but the chunk terminator or Content-Length is not (for example
  chunked, XML complete, last `0\r\n\r\n` missing) would guard it. I checked that case by hand: it correctly shows `POST /acs`.
- **m4 TCP data offset < 5: the ports are lost.** `FrameParser.cs:585-589` returns without filling `Transport`. Info becomes
  "IPv4 protocol TCP (6) [Malformed Packet]" and there is no TCP node. tshark still shows `src → dst … bogus TCP header length`.
  Truncated TCP headers (< 20 bytes) do keep the ports when at least 4 bytes are present. Fix: record the ports and
  `TransportKind.Tcp` before bailing out, or add a TCP node marked malformed.

### Nits
- **n1** `FrameParser.cs:86` xmldoc: "PacketDotNet parses the IP and TCP/UDP headers of a validated IP packet." That is stale:
  nothing in `Decode/` uses PacketDotNet. Fix the sentence.
- **n2** Design `docs/PACKET_TRACE_DESIGN.md:134` still says `FrameDecoder (PacketDotNet)`, and line 24 says "decoded with
  PacketDotNet". The deviation is recorded in TASKS and IMPLEMENTATION_NOTES but not in the design. PlannerBot should update it.
- **n3** A request with no Content-Length and no Transfer-Encoding is marked `BodyComplete = true` with an empty body
  (`HttpSegment.cs:143-148`). The body may in fact continue in later segments. It is harmless for the CWMP label, because an
  empty body is not labelled. But PT2 reassembly should not trust this flag. Document it or rename it.
- **n4** `TcpRelativeBases` holds no state. The per-flow base map lives in the test (a `Dictionary`). There is no memory growth
  here, but **PT1.4's stream tracker needs a cap** on flows and bases. Retransmissions and SYN-less mid-stream starts follow
  Wireshark's first-segment rule through `BaseForFirstSegment`.
- **n5** More than 2 VLAN tags, or more than 8 IPv6 extension headers, stop decoding without setting `Malformed`
  (a 9-HbH chain gives "IPv6 protocol 0"). This is documented and bounded. Informational.
- **n6** `FrameParser` copies the frame (`frame.ToArray()`, `FrameParser.cs:101`). `Summarize`, `Build` and `Format` each build
  their own parser, so showing one row and its tree copies the frame two or three times. At the 262,144-byte snap that is
  ≤ 0.75 MiB per selected frame. It is documented as "pooled buffers can come later". Fine for PT1.3.
- **n7** r1-n2 residual: at `MaxBlockBytes = 256 MiB`, a tiny truncated file still makes the reader allocate up to 256 MiB
  (measured: 256.0 MiB for a 24-byte pcapng and a 40-byte pcap). Only a caller can raise the limit. Fix, optional: read into
  a growable buffer, or clamp the allocation to the remaining stream length when the stream is seekable.
- **n8** UDP length larger than the IP payload sets `Truncated`, not `Malformed`. tshark says "[BAD UDP LENGTH 400 > IP
  PAYLOAD LENGTH]". Cosmetic.

## InfoFormatter: CWMP labelling
| Case | Result |
|---|---|
| POST, Content-Length = body, Inform complete | `POST /acs, Inform (1 BOOT, M Reboot)` ✔ |
| POST, Content-Length larger than the bytes present (split) | `POST /acs` ✔ |
| POST, no Content-Length, whole Inform present | `POST /acs` (conservative; see n3) |
| Chunked, complete, with chunk extension and trailer | `POST /acs, Inform (1 BOOT, M Reboot)` ✔ |
| Chunked, XML complete, final `0` chunk missing / trailer CRLF missing | `POST /acs` ✔ |
| Chunked, LF-only line endings | `POST /acs` (chunk data must end with CRLF, `HttpSegment.cs:254`) |
| Chunk size 7FFFFFFC–7FFFFFFF / 80000000 | **throws** (M1) |
| Response 200 with GPVResponse / InformResponse / Fault / GetRPCMethods | `HTTP/1.1 200 OK, GPVResponse` etc. ✔ |
| Response 200, no CL, body present | `HTTP/1.1 200 OK` ✔ |
| UTF-16 Inform | `POST /acs` (body doesn't start with `<`) |
| Duplicate conflicting Content-Length | first one used → `POST /acs` |
| Control chars in the request target | replaced by '.' ✔ |

## Fuzz / hostile input (harness `/tmp/rv-pt13/fuzz`)
- Seeds: 262 frames (repo pcap fixtures, generated oracle pcaps, pt13-work pcaps).
- Truncation at every offset of every seed × 7 link kinds: 214,375 cases.
- Random and structured mutations (random bytes, bit flips, 0x00/0xFF/0xC0, truncations, appended junk, IPv6 extension chains,
  VLAN chains, TCP option patterns): about 450,000 cases.
- **Total 664,471 cases: 0 exceptions, 0 runs > 1 s (max 22.8 ms), 0 allocations > 16 MiB (max 89.3 KiB), 0 tree
  nesting/overlap violations.**
- The fuzz did **not** generate the chunked-HTTP overflow (M1), which targeted probing found. Random fuzz rarely produces a
  valid HTTP start line plus `Transfer-Encoding: chunked` plus a huge hex size. Add that case as a structured seed.
- Other hostile cases: 10,000 tiny chunks (60 KB frame) took 1.3 ms / 1.31 MiB. 100 × 8 KB headers took 0.3 ms / 2.44 MiB.
  DNS with 16 long questions took 0.2 ms. A 1.7 MB Inform with 2,000 events is over the 64 KiB CWMP limit and is not parsed
  (3 ms).
- TCP option length 0 and DNS pointer loops: bounded (tests exist).

## Deviation: bounded managed parser instead of PacketDotNet
I verified all three claims against PacketDotNet 1.4.8 (`/tmp/rv-pt13/pdn`):
- `Packet.ParsePacket(LinkLayers.Loop, …)` → `NotImplementedException: linkLayers is not yet implemented`. **Confirmed.**
- DLT_NULL with a big-endian family (`00 00 00 02`): accessing the payload → `NotImplementedException: Protocol of 0 is not
  implemented`. **Confirmed.**
- Truncated Ethernet frames: `IndexOutOfRangeException` (keep 10–46) and `NullReferenceException` (keep 49–52). **Confirmed.**
- `TcpPacket.OptionsCollection` with a TCP option of length 0: still running after 3 s. **Confirmed infinite loop.**

**Assessment: the deviation is justified.** Loop, Null-BE and truncated or hostile frames are exactly the inputs a capture
tool must survive. The managed parser is bounded: VLAN ≤ 2, IPv6 extension headers ≤ 8, TCP options ≤ 10 stored, DNS pointer
jumps ≤ 32 and backward-only, TLS records ≤ 16, HTTP lines ≤ 8 KB and ≤ 100, chunks ≤ 10,000. PacketDotNet is still used to
build test frames (`PacketBuilder`). Follow-up: update the design doc (n2).

## Architecture, threading, smoke-exit
- The layout matches design §5.1: `Decode/` and `Model/`. `FrameSummary` matches §6.1, with `StreamId = -1` and
  `Direction = Unknown` until PT1.4. `CapturedFrame` adds `HasTimestamp` for SPB frames, as the PT2 note in TASKS asks.
  `LinkKind` stays in `Backend/`.
- Locked decisions: D8 (no retained buffers beyond the frame; one copy per decode), D10, D11, D15 and D16 are not affected. No
  device, UI or correlation code changed. Design and TASKS on `1d4ec76` are revision r3. There is no r4 on main; the
  `CapturedFrame` xmldoc's "(r4 note)" refers to the PT2 SPB note in TASKS.
- Thread safety: the parsers are per-call instances. The static `CwmpParser` in `InfoFormatter` is stateless: 20,000 parallel
  `Format` calls on the same Inform frame all returned the same label. DTDs are prohibited in `CwmpParser`.
- `--smoke-exit`: PT1.3 adds no static constructors or native loads. The Windows CI smoke step is green. I did not check loaded
  native modules directly on Linux (the WPF app is Windows-only).

## Docs vs code
IMPLEMENTATION_NOTES "Frame decoder + protocol tree" and the TASKS "Landed" paragraph match the code (caps, link layers,
CWMP rules, relative-seq rule, no Windows fixture). Exceptions:
- "Malformed: never throws" is false because of M1.
- The stale PacketDotNet sentence in `FrameParser.cs:86` (n1) and in the design (n2).

## Not verified
- Windows runtime behaviour beyond the green CI Windows job, and a direct native-module check for `--smoke-exit`.
- A real "Windows fixture" for relative sequence numbers. None exists; the synthetic tshark-checked session was used instead.
- Protocol column text (only the Info column and the tree were compared).
- TCP reassembly or HTTP across segments (PT2 scope).
