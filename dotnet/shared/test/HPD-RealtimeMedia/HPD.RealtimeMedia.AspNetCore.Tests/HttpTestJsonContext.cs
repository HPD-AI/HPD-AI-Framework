#nullable enable

using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace HPD.RealtimeMedia.AspNetCore.Tests;

/// <summary>
/// Source-generated JSON for the tests' HTTP bodies. The tests write and read the wire as <see cref="JsonObject"/>, independent of
/// the library's own DTOs, with the web defaults <c>System.Net.Http.Json</c> uses.
/// </summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(JsonObject))]
internal sealed partial class HttpTestJsonContext : JsonSerializerContext;
