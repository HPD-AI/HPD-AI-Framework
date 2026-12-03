using System.Text;
using HPD.Agent;
using HPD.OpenApi.Core;

var config = new AgentConfig();
const string spec = """{"openapi":"3.0.1","info":{"title":"Sample","version":"1.0"},"servers":[{"url":"https://example.com"}],"paths":{"/hello":{"get":{"operationId":"hello","responses":{"200":{"description":"OK"}}}}}}""";
using var input = new MemoryStream(Encoding.UTF8.GetBytes(spec));
var result = await new OpenApiDocumentParser().ParseAsync(input, new OpenApiCoreConfig());
if (result.Operations.Count != 1) throw new InvalidOperationException("Expected one parsed operation.");
Console.WriteLine($"HPD loaded: {config.GetType().FullName}; parsed operations: {result.Operations.Count}");
