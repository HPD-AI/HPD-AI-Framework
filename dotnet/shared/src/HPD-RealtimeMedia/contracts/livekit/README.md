# LiveKit Protocol

The LiveKit protocol definitions `HPD-Media.LiveKit` speaks, the list of messages it generates
code for, and golden vectors that check the generated codec against LiveKit's own.

| File | What it is |
| --- | --- |
| `livekit_rtc.proto`, `livekit_models.proto`, `livekit_room.proto`, `livekit_sip.proto`, `livekit_agent_dispatch.proto` | The protocol definitions, copied unchanged |
| `messages.txt` | The root messages the client uses; the generator emits them and their transitive closure |
| `vectors/*.json` | Golden vectors written by the JavaScript SDK's codec |
| `vectors/schema-1.54.2.json` | The fields and enum values `@livekit/protocol` 1.54.2 knows, for the closure of `messages.txt` |
| `LICENSE` | The Apache License 2.0 the definitions are distributed under |

## Source And License

The `.proto` files come from [livekit/protocol](https://github.com/livekit/protocol), directory
`protobufs/`, at commit `36e1b27375d9`. They are copied byte for byte, including their copyright
and license headers ("Copyright 2023 LiveKit, Inc.", Apache License 2.0). `LICENSE` is the
license text distributed with the protocol. LiveKit server 1.13.11 speaks this protocol.

Only the files the client needs are copied. Their remaining imports are not part of the subset:

| Import | Why it is not needed |
| --- | --- |
| `logger/options.proto` | Custom field options such as `(logger.name)`; the generator ignores options |
| `livekit_metrics.proto` | `MetricsBatch`, reached only through `DataPacket.metrics` (skipped) |
| `livekit_egress.proto` | Egress requests, reached only through `RoomEgress` (skipped) |
| `livekit_agent.proto` | Imported by `livekit_agent_dispatch.proto`; nothing in the closure uses it |
| `google/protobuf/duration.proto`, `timestamp.proto`, `empty.proto` | Built into the generator |
| `google/protobuf/any.proto` | Reached only from SIP messages outside the closure |

## Generated Code

`tools/HPD-RealtimeMedia.ProtobufGenerator` parses the `.proto` files, takes the transitive closure
of the messages in `messages.txt`, and writes `src/HPD-Media.LiveKit/Protocol/Generated/*.g.cs`
(plus a JSON writer for the tests). `skip` lines in `messages.txt` leave a type out: fields of that
type are not generated, and a reader skips them and counts them as unknown fields. Two types are
skipped, `livekit.RoomEgress` (`CreateRoomRequest.egress`) and `livekit.MetricsBatch`
(`DataPacket.metrics`). Every skip must be reached, and every other type the closure reaches
must be defined, or the generator fails.

After changing a `.proto` file or `messages.txt`, regenerate from `dotnet/shared/src/HPD-RealtimeMedia`:

```bash
dotnet run --project tools/HPD-RealtimeMedia.ProtobufGenerator -- \
  --contracts contracts/livekit \
  --output src/HPD-Media.LiveKit/Protocol/Generated \
  --test-output ../../test/HPD-RealtimeMedia/HPD.Media.LiveKit.Tests/Generated
```

`--check` writes nothing and exits with 1 when the checked-in code is stale. The test
`GeneratorTests.CheckedInGeneratedCode_IsUpToDate` fails in the same case.

## Golden Vectors

`tools/livekit-vectors` builds representative instances of every message the client uses with
`@livekit/protocol` 1.54.2 (the JavaScript SDK's generated protobuf-es classes) on
`@bufbuild/protobuf` 1.10.1, the protobuf-es version that package depends on. Each vector holds the
binary encoding (`hex`) and the protobuf-es JSON form (`json`). The tests decode every vector with
the generated C# code, compare the result with the JSON, and encode it back to the same bytes.
Vectors with `omittedJsonKeys` set a field of a skipped type; the tests check that it is skipped
and counted.

To regenerate (the output is deterministic):

```bash
cd tools/livekit-vectors
npm ci
npm run vectors                 # writes contracts/livekit/vectors
npm run vectors -- --coverage   # also prints the fields no vector sets
```

## Fields Not Covered By The Vectors

`@livekit/protocol` 1.54.2 is built from a protocol commit slightly older than `36e1b27375d9`.
What the pinned files add on top of it cannot appear in a vector; interop with LiveKit server
1.13.11 covers it instead. `ProtocolVersionCoverageTests` keeps this list exact:

<!-- not-in-vectors:start -->
- `livekit.ConnectionSettings.candidate_protocol` = 6
<!-- not-in-vectors:end -->

Every field and enum value the package knows is in the pinned files, under the same name.
