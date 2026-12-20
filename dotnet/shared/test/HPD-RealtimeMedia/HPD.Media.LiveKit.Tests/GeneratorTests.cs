#nullable enable

using HPD.RealtimeMedia.ProtobufGenerator;

namespace HPD.Media.LiveKit.Tests;

/// <summary>The proto3 parser, name resolution, the closure of messages.txt, naming, and emission.</summary>
public sealed class GeneratorTests
{
    private const string Manifest = "source test 0000\nnamespace Test.Protocol\n";

    [Fact]
    public void Parser_ReadsTheProto3Subset()
    {
        ProtoFile file = ProtoParser.Parse(
            """
            // License header.

            syntax = "proto3";
            package demo.v1;
            import "google/protobuf/duration.proto";
            import public "other.proto";
            option csharp_namespace = "Demo.Proto";
            option go_package = "example.com/demo";

            /* A block
             * comment. */
            // The outer message.
            message Outer {
              option deprecated = true;
              // Nested enum.
              enum Mode { MODE_UNSPECIFIED = 0; MODE_ON = 1 [deprecated = true]; }
              message Inner { repeated sint64 values = 1 [packed = false]; }

              reserved 4, 9 to 11, 20 to max;
              reserved "old", "older";
              string name = 1 [(logger.name) = "Name", (logger.redact_format) = "<{{ .Size }}>"];
              optional int32 count = 2; // trailing
              map<string, Inner> inners = 3 [
                (logger.sensitivity) = SENSITIVITY_PII
              ];
              oneof choice {
                option (custom.opt) = { a: 1 b: "x" };
                bytes raw = 5;
                Mode mode = 6;
                google.protobuf.Duration wait = 7;
              }
              repeated fixed32 ids = 8;
              .demo.v1.Outer.Inner absolute = 12 [deprecated = true, json_name = "abs"];
              double ratio = 13;
              sfixed64 big = 14;
              ;
            }

            enum Alias {
              option allow_alias = true;
              ALIAS_ZERO = 0;
              ALIAS_ONE = 1;
              ALIAS_UNO = 1;
              NEGATIVE = -5;
            }

            service Things {
              rpc Get(Outer) returns (Outer.Inner);
              rpc Old(Outer) returns (stream Outer) { option deprecated = true; }
            }
            """,
            "demo.proto");

        Assert.Equal("demo.v1", file.Package);
        Assert.Equal("Demo.Proto", file.CSharpNamespace);
        Assert.Equal(["google/protobuf/duration.proto", "other.proto"], file.Imports);

        ProtoMessage outer = Assert.Single(file.Messages);
        Assert.Equal("demo.v1.Outer", outer.FullName);
        Assert.True(outer.Deprecated);
        // Adjacent comments form one block; a blank line detaches a comment (the license header).
        Assert.Equal("A block\ncomment.\nThe outer message.", outer.Comment);
        Assert.Equal([(4, 4), (9, 11), (20, int.MaxValue)], outer.ReservedNumbers);
        Assert.Equal(["old", "older"], outer.ReservedNames);
        Assert.Equal("demo.v1.Outer.Mode", Assert.Single(outer.NestedEnums).FullName);
        Assert.Equal("Nested enum.", outer.NestedEnums[0].Comment);
        Assert.True(outer.NestedEnums[0].Values[1].Deprecated);

        ProtoMessage inner = Assert.Single(outer.NestedMessages);
        Assert.False(inner.Fields[0].IsPacked);
        Assert.Equal(ProtoScalar.SInt64, inner.Fields[0].Type.Scalar);

        Assert.Equal(["name", "count", "inners", "raw", "mode", "wait", "ids", "absolute", "ratio", "big"], outer.Fields.Select(static f => f.Name));
        Assert.Equal(FieldLabel.Optional, outer.Fields[1].Label);
        Assert.Equal("trailing", outer.Fields[1].Comment);
        Assert.Equal(ProtoScalar.String, outer.Fields[2].MapKey);
        Assert.Equal("Inner", outer.Fields[2].Type.Name);
        ProtoOneof choice = Assert.Single(outer.Oneofs);
        Assert.Equal(["raw", "mode", "wait"], choice.Fields.Select(static f => f.Name));
        Assert.Equal("google.protobuf.Duration", outer.Fields[5].Type.Name);
        Assert.True(outer.Fields[6].IsPacked);
        Assert.Equal(".demo.v1.Outer.Inner", outer.Fields[7].Type.Name);
        Assert.True(outer.Fields[7].Deprecated);
        Assert.Equal("abs", outer.Fields[7].JsonNameOption);

        ProtoEnum alias = Assert.Single(file.Enums);
        Assert.True(alias.AllowAlias);
        Assert.Equal([0, 1, 1, -5], alias.Values.Select(static v => v.Number));

        ProtoService service = Assert.Single(file.Services);
        Assert.Equal("demo.v1.Things", service.FullName);
        Assert.Equal(["Get", "Old"], service.Methods.Select(static m => m.Name));
        Assert.True(service.Methods[1].ServerStreaming);
        Assert.False(service.Methods[1].ClientStreaming);
    }

    [Theory]
    [InlineData("syntax = \"proto2\"; message A { }", "only proto3")]
    [InlineData("message A { }", "no 'syntax")]
    [InlineData("edition = \"2023\";", "editions")]
    [InlineData("syntax = \"proto3\"; message A { required int32 a = 1; }", "'required'")]
    [InlineData("syntax = \"proto3\"; message A { int32 a = 1; int32 b = 1; }", "share number 1")]
    [InlineData("syntax = \"proto3\"; message A { int32 a = 1; string a = 2; }", "used twice")]
    [InlineData("syntax = \"proto3\"; message A { reserved 2 to 4; int32 a = 3; }", "reserved number 3")]
    [InlineData("syntax = \"proto3\"; message A { reserved \"a\"; int32 a = 1; }", "is reserved")]
    [InlineData("syntax = \"proto3\"; message A { int32 a = 0; }", "outside 1..")]
    [InlineData("syntax = \"proto3\"; message A { int32 a = 536870912; }", "outside 1..")]
    [InlineData("syntax = \"proto3\"; message A { int32 a = 19500; }", "reserved for the protobuf implementation")]
    [InlineData("syntax = \"proto3\"; enum E { ONE = 1; }", "must be zero")]
    [InlineData("syntax = \"proto3\"; enum E { A = 0; B = 0; }", "allow_alias")]
    [InlineData("syntax = \"proto3\"; enum E { option allow_alias = true; A = 0; B = 1; }", "no aliases")]
    [InlineData("syntax = \"proto3\"; message A { map<float, string> m = 1; }", "not a valid map key")]
    [InlineData("syntax = \"proto3\"; message A { map<bytes, string> m = 1; }", "not a valid map key")]
    [InlineData("syntax = \"proto3\"; message A { oneof o { repeated int32 a = 1; } }", "oneof field cannot be 'repeated'")]
    [InlineData("syntax = \"proto3\"; message A { oneof o { map<string, string> a = 1; } }", "cannot be a map")]
    [InlineData("syntax = \"proto3\"; message A { oneof o { } }", "has no fields")]
    [InlineData("syntax = \"proto3\"; message A { string s = 1 [packed = true]; }", "[packed]")]
    [InlineData("syntax = \"proto3\"; message A { int32 a = 1 [default = 3]; }", "default values")]
    [InlineData("syntax = \"proto3\"; message A { extensions 100 to 200; }", "extensions")]
    [InlineData("syntax = \"proto3\"; extend A { int32 b = 1; }", "'extend'")]
    [InlineData("syntax = \"proto3\"; message A { group G = 1 { } }", "groups")]
    [InlineData("syntax = \"proto3\"; message A { int32 a = 1 }", "expected ';'")]
    [InlineData("syntax = \"proto3\"; /* open", "unterminated block comment")]
    [InlineData("syntax = \"proto3\"; message A { string s = \"x; }", "unterminated string")]
    [InlineData("syntax = \"proto3\"; message A { int32 a = 1; ", "is not closed")]
    [InlineData("syntax = \"proto3\"; package a; package b;", "more than one 'package'")]
    public void Parser_RejectsWhatTheGeneratorDoesNotSupport(string source, string message)
    {
        ProtoParseException exception = Assert.Throws<ProtoParseException>(() => ProtoParser.Parse(source, "bad.proto"));
        Assert.Contains(message, exception.Message, StringComparison.Ordinal);
        Assert.StartsWith("bad.proto(", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Parser_AcceptsLabelKeywordsAsTypeAndFieldNames()
    {
        ProtoFile file = ProtoParser.Parse(
            "syntax = \"proto3\"; message optional { } message A { optional optional = 1; repeated optional repeated = 2; int32 map = 3; }",
            "names.proto");

        ProtoMessage a = file.Messages[1];
        Assert.Equal(FieldLabel.Implicit, a.Fields[0].Label);
        Assert.Equal("optional", a.Fields[0].Type.Name);
        Assert.Equal(FieldLabel.Repeated, a.Fields[1].Label);
        Assert.Equal("repeated", a.Fields[1].Name);
        Assert.Equal("map", a.Fields[2].Name);
    }

    [Fact]
    public void Schema_ResolvesNamesFromTheInnermostScopeOutwards()
    {
        var schema = new ProtoSchema(
        [
            ProtoParser.Parse(
                """
                syntax = "proto3";
                package a.b;
                message Thing { }
                message Outer {
                  message Thing { }
                  message Deep { Thing near = 1; b.Thing far = 2; .a.b.Thing absolute = 3; google.protobuf.Timestamp time = 4; Missing gone = 5; }
                }
                """,
                "scope.proto"),
        ]);

        var deep = (ProtoMessage)schema.Types["a.b.Outer.Deep"];
        Assert.Equal("a.b.Outer.Thing", Resolve(schema, deep, "Thing"));
        Assert.Equal("a.b.Thing", Resolve(schema, deep, "b.Thing"));
        Assert.Equal("a.b.Thing", Resolve(schema, deep, ".a.b.Thing"));
        Assert.Equal("google.protobuf.Timestamp", Resolve(schema, deep, "google.protobuf.Timestamp"));
        Assert.Null(schema.Resolve("Missing", deep, "a.b", out IReadOnlyList<string> candidates));
        Assert.Equal(["a.b.Outer.Deep.Missing", "a.b.Outer.Missing", "a.b.Missing", "a.Missing", "Missing"], candidates);
    }

    [Fact]
    public void Schema_RejectsDuplicateDefinitions()
    {
        ProtoFile one = ProtoParser.Parse("syntax = \"proto3\"; package p; message A { }", "one.proto");
        ProtoFile two = ProtoParser.Parse("syntax = \"proto3\"; package p; message A { }", "two.proto");
        Assert.Contains("already defined", Assert.Throws<ProtoParseException>(() => new ProtoSchema([one, two])).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Closure_FollowsFieldsMapValuesAndParents_AndLeavesTheRestOut()
    {
        GeneratorResult result = ProtoCodeGenerator.Generate(
            Manifest + "p.Root\n",
            Sources(
                """
                syntax = "proto3";
                package p;
                message Root { Holder.Kind kind = 1; map<string, Value> values = 2; repeated Leaf leaves = 3; google.protobuf.Duration wait = 4; }
                message Holder { enum Kind { KIND_NONE = 0; } Unused unused = 1; }
                message Value { int32 v = 1; }
                message Leaf { Leaf next = 1; }
                message Unused { }
                enum Lonely { LONELY_ZERO = 0; }
                """));

        string[] included = result.Model.Included.Select(static type => type.FullName).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(["google.protobuf.Duration", "p.Holder", "p.Holder.Kind", "p.Leaf", "p.Root", "p.Unused", "p.Value"], included);
    }

    [Fact]
    public void Closure_OmitsFieldsOfSkippedTypes_AndRequiresEverySkipToBeUsed()
    {
        const string source =
            """
            syntax = "proto3";
            package p;
            message Root { Defined defined = 1; Undefined undefined = 2; int32 kept = 3; oneof o { Defined in_oneof = 4; int32 other = 5; } }
            message Defined { }
            """;

        GeneratorResult result = ProtoCodeGenerator.Generate(Manifest + "p.Root\nskip p.Defined\nskip p.Undefined\n", Sources(source));
        Assert.Equal(["p.Root.defined -> p.Defined", "p.Root.undefined -> p.Undefined", "p.Root.in_oneof -> p.Defined"],
            result.Model.Omitted.Select(static o => $"{o.Field.Owner.FullName}.{o.Field.Name} -> {o.SkippedType}"));
        Assert.DoesNotContain(result.Model.Included, static type => type.FullName == "p.Defined");
        string code = result.RuntimeFiles["Test.g.cs"];
        Assert.Contains("Field 2 'undefined' (p.Undefined) is not generated", code, StringComparison.Ordinal);
        Assert.Contains("p.Root.undefined = 2 (p.Undefined)", code, StringComparison.Ordinal);
        Assert.DoesNotContain("InOneof", code, StringComparison.Ordinal);
        Assert.Contains("Other = 5,", code, StringComparison.Ordinal);

        ProtoParseException unused = Assert.Throws<ProtoParseException>(() =>
            ProtoCodeGenerator.Generate(Manifest + "p.Root\nskip p.Defined\nskip p.Undefined\nskip p.Nothing\n", Sources(source)));
        Assert.Contains("'skip p.Nothing' is not reached", unused.Message, StringComparison.Ordinal);

        ProtoParseException unresolved = Assert.Throws<ProtoParseException>(() => ProtoCodeGenerator.Generate(Manifest + "p.Root\n", Sources(source)));
        Assert.Contains("'Undefined', which is not defined", unresolved.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("p.Missing\n", "root 'p.Missing' is not defined")]
    [InlineData("p.E\n", "is an enum")]
    [InlineData("p.Root\np.Root\n", "listed twice")]
    [InlineData("Root\n", "not a package-qualified type name")]
    [InlineData("p.Root\nskip p.Root\n", "both a root and skipped")]
    [InlineData("frobnicate p.Root\n", "unknown statement")]
    public void Manifest_Mistakes_AreReported(string lines, string message)
    {
        ProtoParseException exception = Assert.Throws<ProtoParseException>(() =>
            ProtoCodeGenerator.Generate(Manifest + lines, Sources("syntax = \"proto3\"; package p; message Root { } enum E { E_ZERO = 0; }")));
        Assert.Contains(message, exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Manifest_RequiresSourceAndNamespace()
    {
        Assert.Contains("missing 'source'", Assert.Throws<ProtoParseException>(() => GeneratorManifest.Parse("namespace A\np.X\n")).Message, StringComparison.Ordinal);
        Assert.Contains("missing 'namespace'", Assert.Throws<ProtoParseException>(() => GeneratorManifest.Parse("source s\np.X\n")).Message, StringComparison.Ordinal);
        Assert.Contains("not a C# namespace", Assert.Throws<ProtoParseException>(() => GeneratorManifest.Parse("source s\nnamespace 1A\np.X\n")).Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("mid_to_track_id", "MidToTrackId", "midToTrackId")]
    [InlineData("candidateInit", "CandidateInit", "candidateInit")]
    [InlineData("a1b", "A1B", "a1b")]
    [InlineData("x__y", "XY", "xY")]
    [InlineData("_private", "Private", "Private")]
    [InlineData("sip_dtmf", "SipDtmf", "sipDtmf")]
    public void Names_FollowTheProtocConventions(string proto, string pascal, string json)
    {
        Assert.Equal(pascal, CSharpNames.ToPascalCase(proto));
        Assert.Equal(json, CSharpNames.ToJsonName(proto));
    }

    [Theory]
    [InlineData("SIPTransport", "SIP_TRANSPORT_TCP", "Tcp")]
    [InlineData("AudioTrackFeature", "TF_NO_DTX", "TfNoDtx")]
    [InlineData("SDK", "REACT_NATIVE", "ReactNative")]
    [InlineData("Mode", "MODE", "Mode")]
    [InlineData("Codec", "CODEC_2", "_2")]
    [InlineData("VideoQuality", "H264", "H264")]
    [InlineData("Edition", "Standard", "Standard")]
    public void EnumValueNames_DropTheEnumPrefixAndBecomePascalCase(string enumName, string value, string expected)
    {
        Assert.Equal(expected, CSharpNames.ToEnumValueName(enumName, value));
    }

    [Fact]
    public void Emitter_NestsTypesAndAvoidsMemberCollisions()
    {
        GeneratorResult result = ProtoCodeGenerator.Generate(
            Manifest + "p.Leave\n",
            Sources(
                """
                syntax = "proto3";
                package p;
                message Leave {
                  enum Action { ACTION_NONE = 0; ACTION_GO = 1; }
                  Action action = 1;
                  string leave = 2;
                  int32 write_to = 3;
                  oneof message { int32 none = 4; string message_case = 5; }
                }
                """));

        string code = result.RuntimeFiles["Test.g.cs"];
        Assert.Contains("public global::Test.Protocol.Leave.Types.Action Action { get; set; }", code, StringComparison.Ordinal);
        Assert.Contains("public string Leave_", code, StringComparison.Ordinal);
        Assert.Contains("public int WriteTo_ { get; set; }", code, StringComparison.Ordinal);
        Assert.Contains("public enum MessageOneofCase", code, StringComparison.Ordinal);
        Assert.Contains("None_ = 4,", code, StringComparison.Ordinal);
        Assert.Contains("public string? MessageCase\n", code, StringComparison.Ordinal);
        Assert.Contains("public MessageOneofCase MessageCase_ =>", code, StringComparison.Ordinal);
        Assert.Contains("Go = 1,", code, StringComparison.Ordinal);
    }

    [Fact]
    public void Emitter_WritesEnumAliasesAndNegativeValues_AndJsonUsesTheFirstName()
    {
        GeneratorResult result = ProtoCodeGenerator.Generate(
            Manifest + "p.M\n",
            Sources("syntax = \"proto3\"; package p; enum Level { option allow_alias = true; LEVEL_LOW = 0; LEVEL_MINIMUM = 0; LEVEL_DOWN = -1; } message M { Level level = 1; repeated Level levels = 2; }"));

        string code = result.RuntimeFiles["Test.g.cs"];
        Assert.Contains("Low = 0,\n    Minimum = 0,\n    Down = -1,", code, StringComparison.Ordinal);
        Assert.Contains("writer.WriteEnum((int)Level);", code, StringComparison.Ordinal);
        Assert.Contains("case 16u:", code, StringComparison.Ordinal);
        Assert.Contains("case 18u:", code, StringComparison.Ordinal);

        string json = result.TestFiles[ProtoCodeGenerator.TestFileName];
        Assert.Contains("case 0: return \"LEVEL_LOW\";", json, StringComparison.Ordinal);
        Assert.DoesNotContain("LEVEL_MINIMUM", json, StringComparison.Ordinal);
    }

    [Fact]
    public void Emitter_RejectsEnumValuesThatCollideInCSharp()
    {
        ProtoParseException exception = Assert.Throws<ProtoParseException>(() => ProtoCodeGenerator.Generate(
            Manifest + "p.M\n",
            Sources("syntax = \"proto3\"; package p; enum Color { COLOR_RED = 0; RED = 1; } message M { Color c = 1; }")));
        Assert.Contains("both become 'Red'", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Output_IsDeterministic_IndependentOfFileOrder_AndHasNoTimestamps()
    {
        GeneratorResult first = ProtoCodeGenerator.GenerateFromDirectory(RepositoryPaths.Contracts);
        GeneratorResult second = ProtoCodeGenerator.GenerateFromDirectory(RepositoryPaths.Contracts);
        Assert.Equal(first.RuntimeFiles, second.RuntimeFiles);
        Assert.Equal(first.TestFiles, second.TestFiles);

        var reversed = Directory.EnumerateFiles(RepositoryPaths.Contracts, "*.proto")
            .OrderByDescending(static path => path, StringComparer.Ordinal)
            .ToDictionary(static path => Path.GetFileName(path), File.ReadAllText);
        GeneratorResult third = ProtoCodeGenerator.Generate(File.ReadAllText(Path.Combine(RepositoryPaths.Contracts, "messages.txt")), reversed);
        Assert.Equal(first.RuntimeFiles, third.RuntimeFiles);

        foreach ((string name, string content) in first.RuntimeFiles.Concat(first.TestFiles))
        {
            Assert.DoesNotContain('\r', content);
            Assert.StartsWith("// <auto-generated>\n", content, StringComparison.Ordinal);
            Assert.Contains("Source: livekit/protocol 74479d5d92ba.", content, StringComparison.Ordinal);
            Assert.DoesNotMatch(@"20\d\d-\d\d-\d\d", content);
            Assert.EndsWith("}\n", content, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// The checked-in generated code is what the generator makes from the checked-in contracts.
    /// Regenerate from dotnet/shared/src/HPD-RealtimeMedia with
    /// <c>dotnet run --project tools/HPD-RealtimeMedia.ProtobufGenerator -- --contracts contracts/livekit --output src/HPD-Media.LiveKit/Protocol/Generated --test-output ../../test/HPD-RealtimeMedia/HPD.Media.LiveKit.Tests/Generated</c>.
    /// </summary>
    [Fact]
    public void CheckedInGeneratedCode_IsUpToDate()
    {
        GeneratorResult result = ProtoCodeGenerator.GenerateFromDirectory(RepositoryPaths.Contracts);

        var stale = new List<string>();
        stale.AddRange(ProtoCodeGenerator.Write(result.RuntimeFiles, RepositoryPaths.GeneratedRuntime, checkOnly: true));
        stale.AddRange(ProtoCodeGenerator.Write(result.TestFiles, RepositoryPaths.GeneratedTests, checkOnly: true));

        Assert.True(stale.Count == 0, "Regenerate the LiveKit protocol code; stale: " + string.Join(", ", stale));
    }

    [Fact]
    public void LiveKitClosure_CoversTheRootsAndTheServerApiMethods()
    {
        GeneratorResult result = ProtoCodeGenerator.GenerateFromDirectory(RepositoryPaths.Contracts);
        GeneratorModel model = result.Model;

        foreach (string root in model.Manifest.Roots)
        {
            Assert.Contains(model.Included, type => type.FullName == root);
        }

        Assert.Equal(
            [
                "livekit.CreateRoomRequest.egress -> livekit.RoomEgress",
                "livekit.DataPacket.metrics -> livekit.MetricsBatch",
                "livekit.RoomAgentDispatch.thread_session_channel -> livekit.ThreadSessionChannel",
            ],
            model.Omitted.Select(static o => $"{o.Field.Owner.FullName}.{o.Field.Name} -> {o.SkippedType}").Order(StringComparer.Ordinal));

        (string Service, string Method)[] methods =
        [
            ("livekit.RoomService", "CreateRoom"), ("livekit.RoomService", "DeleteRoom"), ("livekit.RoomService", "ListRooms"),
            ("livekit.RoomService", "ListParticipants"), ("livekit.RoomService", "GetParticipant"), ("livekit.RoomService", "RemoveParticipant"),
            ("livekit.RoomService", "UpdateParticipant"), ("livekit.RoomService", "MutePublishedTrack"), ("livekit.RoomService", "UpdateSubscriptions"),
            ("livekit.RoomService", "SendData"), ("livekit.RoomService", "UpdateRoomMetadata"),
            ("livekit.SIP", "CreateSIPParticipant"), ("livekit.SIP", "TransferSIPParticipant"),
        ];
        foreach ((string service, string method) in methods)
        {
            ProtoRpc rpc = model.Schema.Services[service].Methods.Single(m => m.Name == method);
            ProtoFile file = model.Schema.Files.Single(f => f.Services.Any(s => s.FullName == service));
            Assert.True(model.IsIncluded(model.Schema.ResolveOrThrow(rpc.Request, null, file)), $"{service}/{method} request");
            Assert.True(model.IsIncluded(model.Schema.ResolveOrThrow(rpc.Response, null, file)), $"{service}/{method} response");
        }

        Assert.Contains(model.Included, static type => type.FullName == "google.protobuf.Duration");
        Assert.Equal(model.Messages.Count(), Generated.ProtoJson.MessageNames.Count);
    }

    private static string Resolve(ProtoSchema schema, ProtoMessage scope, string name) =>
        schema.Resolve(name, scope, scope.File.Package, out _)?.FullName ?? "<unresolved>";

    private static Dictionary<string, string> Sources(string source) => new() { ["test.proto"] = source };
}
