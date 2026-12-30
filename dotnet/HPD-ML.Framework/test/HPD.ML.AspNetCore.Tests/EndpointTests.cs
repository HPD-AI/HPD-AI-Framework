namespace HPD.ML.AspNetCore.Tests;

using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.Images;
using HPD.ML.Recommendation;
using HPD.ML.Regression;
using HPD.ML.Serialization.Zip;
using HPD.ML.TimeSeries;
using HPD.ML.Transforms;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

public sealed class EndpointTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("hpd-ml-web").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private string Saved(IModel model, string name)
    {
        string path = Path.Combine(_folder, name + ".zip");
        model.Save(path);
        return path;
    }

    private string Priced(float slope = 2, string name = "price")
    {
        var data = InMemoryDataHandle.FromColumns(
            ("Size", Enumerable.Range(0, 20).Select(i => (float)i).ToArray()),
            ("Price", Enumerable.Range(0, 20).Select(i => slope * i).ToArray()));
        return Saved(
            (ITransform.Concatenate("Features", "Size")
                | ILearner.OrdinaryLeastSquares("Price", options: new() { L2Regularization = 0 })).Fit(data),
            name);
    }

    private string Shop()
    {
        var ratings = InMemoryDataHandle.FromColumns(
            ("User", Enumerable.Range(0, 60).Select(i => $"u{i % 5}").ToArray()),
            ("Item", Enumerable.Range(0, 60).Select(i => $"i{i * 7 % 11}").ToArray()),
            ("Stars", Enumerable.Range(0, 60).Select(i => 1f + i % 5).ToArray()));
        return Saved(ILearner.MatrixFactorization("User", "Item", "Stars").Fit(ratings), "shop");
    }

    private static async Task<WebApplication> Start(Action<HPDMLBuilder> configure, bool management = false)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddHPDML(configure);
        var app = builder.Build();
        app.MapHPDML("/ml");
        if (management)
            app.MapHPDMLManagement("/ml");
        await app.StartAsync();
        return app;
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> Read(Task<HttpResponseMessage> sent)
    {
        var response = await sent;
        var bytes = await response.Content.ReadAsByteArrayAsync();
        return (response.StatusCode, bytes.Length == 0 ? default : JsonDocument.Parse(bytes).RootElement);
    }

    private static Task<(HttpStatusCode Status, JsonElement Body)> Post(HttpClient client, string address, string json)
        => Read(client.PostAsync(address, new StringContent(json, Encoding.UTF8, "application/json")));

    [Fact]
    public async Task AModel_IsListed_Described_AndAsked()
    {
        await using var app = await Start(ml => ml.AddModel("price", Priced()));
        var client = app.GetTestClient();

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/ml/health")).StatusCode);
        var (_, list) = await Read(client.GetAsync("/ml/models"));
        var model = list.GetProperty("models")[0];
        Assert.Equal("price", model.GetProperty("name").GetString());
        Assert.DoesNotContain(_folder, list.GetRawText()); // where the file is, is nobody's business
        Assert.Equal("number", model.GetProperty("operations")[0].GetProperty("inputs").GetProperty("properties")
            .GetProperty("Size").GetProperty("type").GetString());

        var (status, answer) = await Post(client, "/ml/models/price/predict", """{"rows": [{"Size": 1}, {"Size": 2.5}]}""");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(model.GetProperty("version").GetString(), answer.GetProperty("version").GetString());
        Assert.Equal([2, 5], answer.GetProperty("rows").EnumerateArray().Select(r => Math.Round(r.GetProperty("Score").GetDouble(), 3)));
    }

    [Fact]
    public async Task AnOperation_TakesSettings()
    {
        await using var app = await Start(ml => ml.AddModel("shop", Shop()));
        var client = app.GetTestClient();

        var (status, answer) = await Post(client, "/ml/models/shop/recommend", """{"rows": [{"User": "u1"}], "settings": {"count": 3, "includeSeen": true}}""");

        Assert.Equal(HttpStatusCode.OK, status);
        var row = answer.GetProperty("rows")[0];
        Assert.Equal(3, row.GetProperty("Items").GetArrayLength());
        Assert.Equal(3, row.GetProperty("Scores").GetArrayLength());
        Assert.True(row.GetProperty("Known").GetBoolean());

        var (refused, problem) = await Post(client, "/ml/models/shop/recommend", """{"rows": [{"User": "u1"}], "settings": {"count": 1.5, "many": 1}}""");
        Assert.Equal(HttpStatusCode.BadRequest, refused);
        Assert.Contains("'count' must be a whole number", problem.GetProperty("detail").GetString());
        Assert.Contains("there is no setting 'many'", problem.GetProperty("detail").GetString());
    }

    [Theory]
    [InlineData("""{"rows": [{"Size": "big"}, {"Rooms": 1}]}""", HttpStatusCode.BadRequest, "row 1: 'Size' must be a number")]
    [InlineData("""{"rows": [{"Size": "big"}, {"Rooms": 1}]}""", HttpStatusCode.BadRequest, "row 2: 'Size' is missing")]
    [InlineData("""{"rows": [{"Size": 1e99}]}""", HttpStatusCode.BadRequest, "row 1: 'Size' must be a number")]
    [InlineData("""{"rows": [1]}""", HttpStatusCode.BadRequest, "row 1 is not an object")]
    [InlineData("""{"row": []}""", HttpStatusCode.BadRequest, "no 'row'")]
    [InlineData("""{}""", HttpStatusCode.BadRequest, "'rows' is missing")]
    [InlineData("""{"rows": [""", HttpStatusCode.BadRequest, "not JSON")]
    [InlineData("""{"rows": [{"Size": 1}, {"Size": 2}, {"Size": 3}]}""", HttpStatusCode.RequestEntityTooLarge, "at most 2 rows")]
    public async Task AWrongRequest_IsRefused_WithWhatIsWrong(string json, HttpStatusCode expected, string said)
    {
        await using var app = await Start(ml =>
        {
            ml.AddModel("price", Priced());
            ml.Runtime = new() { MaxRowsPerCall = 2 };
        });

        var (status, problem) = await Post(app.GetTestClient(), "/ml/models/price/predict", json);

        Assert.Equal(expected, status);
        Assert.Contains(said, problem.GetRawText().Replace("\\u0027", "'"));
    }

    [Fact]
    public async Task UnknownNames_Types_AndSizes_AreRefused()
    {
        await using var app = await Start(ml =>
        {
            ml.AddModel("price", Priced());
            ml.MaxRequestBytes = 100;
        });
        var client = app.GetTestClient();

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/ml/models/rent")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Post(client, "/ml/models/rent/predict", "{}")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Post(client, "/ml/models/price/forecast", "{}")).Status);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType,
            (await client.PostAsync("/ml/models/price/predict", new StringContent("Size=1"))).StatusCode);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge,
            (await Post(client, "/ml/models/price/predict", $$"""{"rows": [{"Size": 1, "Note": "{{new string('a', 200)}}"}]}""")).Status);
        // Without management, nothing changes what is served.
        Assert.NotEqual(HttpStatusCode.NoContent, (await client.DeleteAsync("/ml/models/price")).StatusCode);
    }

    [Fact]
    public async Task ASession_IsOpened_Pushed_AndDeleted()
    {
        var history = InMemoryDataHandle.FromColumns(("Sales", Enumerable.Range(0, 60).Select(i => 10f + i % 5).ToArray()));
        string path = Saved(ILearner.SsaForecasting("Sales", new() { WindowSize = 10, Horizon = 3 }).Fit(history), "sales");
        await using var app = await Start(ml => ml.AddModel("sales", path));
        var client = app.GetTestClient();
        string Rows(int count) => JsonSerializer.Serialize(new { rows = Enumerable.Range(0, count).Select(i => new { Sales = 10f + i % 5 }) });

        var (created, session) = await Post(client, "/ml/models/sales/forecast/sessions", """{"key": "store-7"}""");
        Assert.Equal(HttpStatusCode.Created, created);
        Assert.Equal("store-7", session.GetProperty("id").GetString());
        const string address = "/ml/models/sales/forecast/sessions/store-7";

        var (_, warming) = await Post(client, address, Rows(5));
        Assert.Empty(warming.GetProperty("rows").EnumerateArray());
        var (status, answer) = await Post(client, address, Rows(20));
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(3, answer.GetProperty("rows")[0].GetProperty("Forecast").GetArrayLength());

        var unnamed = await client.PostAsync("/ml/models/sales/forecast/sessions", null);
        Assert.Equal(HttpStatusCode.Created, unnamed.StatusCode);
        Assert.Equal(32, unnamed.Headers.Location!.OriginalString.Split('/')[^1].Length);

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync(address)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync(address)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Post(client, address, Rows(1))).Status);

        var (_, description) = await Read(client.GetAsync("/ml/openapi.json"));
        Assert.True(description.GetProperty("paths").TryGetProperty("/ml/models/sales/forecast/sessions/{id}", out _));
    }

    [Fact]
    public async Task AVersion_IsShadowed_Promoted_AndDropped_OverHttp()
    {
        var data = InMemoryDataHandle.FromColumns(("Sales", Enumerable.Range(0, 60).Select(i => 10f + i % 5).ToArray()));
        var more = InMemoryDataHandle.FromColumns(("Sales", Enumerable.Range(0, 60).Select(i => 50f + i % 7).ToArray()));
        var learner = ILearner.SsaForecasting("Sales", new() { WindowSize = 10, Horizon = 3 });
        string old = Saved(learner.Fit(data), "old"), next = Saved(learner.Fit(more), "new");
        await using var app = await Start(
            ml => { ml.ModelFolder = System.IO.Path.GetDirectoryName(old); ml.AddModel("sales", old); }, management: true);
        var client = app.GetTestClient();

        var put = await client.PutAsync("/ml/models/sales",
            JsonContent.Create(new { file = System.IO.Path.GetFileName(next), shadow = true }));
        Assert.True(put.StatusCode == HttpStatusCode.OK, await put.Content.ReadAsStringAsync());
        var (_, described) = await Read(client.GetAsync("/ml/models/sales"));
        var versions = described.GetProperty("versions").EnumerateArray().ToArray();
        Assert.Equal(["serving", "shadow"], versions.Select(v => v.GetProperty("role").GetString()));
        Assert.Equal(0, versions[1].GetProperty("comparison").GetProperty("calls").GetInt32());
        string first = versions[0].GetProperty("version").GetString()!, second = versions[1].GetProperty("version").GetString()!;

        var (status, answer) = await Post(client, "/ml/models/sales/forecast",
            JsonSerializer.Serialize(new { rows = Enumerable.Repeat(new { Sales = 10f }, 12), key = "shop-1" }));
        Assert.True(status == HttpStatusCode.OK, answer.ToString());
        Assert.Equal(first, answer.GetProperty("version").GetString());

        var (promoted, now) = await Post(client, "/ml/models/sales/promote", $$"""{"version": "{{second}}"}""");
        Assert.Equal(HttpStatusCode.OK, promoted);
        Assert.Equal(second, now.GetProperty("version").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await client.DeleteAsync($"/ml/models/sales/versions/{second}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/ml/models/sales/versions/{first}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync($"/ml/models/sales/versions/{first}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Post(client, "/ml/models/sales/promote", """{"version": "none"}""")).Status);
    }

    [Fact]
    public async Task Drift_IsReported_OverHttp()
    {
        await using var app = await Start(ml => ml.AddModel("price", Priced()));
        var client = app.GetTestClient();
        await Post(client, "/ml/models/price/predict",
            JsonSerializer.Serialize(new { rows = Enumerable.Range(0, 200).Select(i => new { Size = 1000f + i }) }));

        var (status, report) = await Read(client.GetAsync("/ml/models/price/drift"));

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(report.GetProperty("drifted").GetBoolean(), report.ToString());
        var size = report.GetProperty("columns").EnumerateArray().First(c => c.GetProperty("column").GetString() == "Size");
        Assert.Equal("drifted", size.GetProperty("state").GetString());
        Assert.Equal(200, size.GetProperty("rows").GetInt32());
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/ml/models/none/drift")).StatusCode);
    }

    [Fact]
    public async Task Feedback_AndUpdate_OverHttp()
    {
        static ILearner Pipeline() => ITransform.Concatenate("Features", "Size")
            | ILearner.OnlineGradientDescent("Price", options: new() { NumberOfIterations = 20 });
        var sizes = Enumerable.Range(0, 100).Select(i => i / 100f).ToArray();
        var data = InMemoryDataHandle.FromColumns(("Size", sizes), ("Price", sizes.Select(s => 2 * s).ToArray()));
        string path = Saved(Pipeline().Fit(data), "price");
        await using var app = await Start(
            ml =>
            {
                ml.ModelFolder = System.IO.Path.GetDirectoryName(path);
                ml.AddModel("price", path, new() { Learning = new() { Learner = Pipeline(), Label = "Price" } });
            },
            management: true);
        var client = app.GetTestClient();

        var (_, answer) = await Post(client, "/ml/models/price/predict",
            JsonSerializer.Serialize(new { rows = sizes.Select(s => new { Size = s }) }));
        string id = answer.GetProperty("id").GetString()!;
        var told = await client.PostAsync("/ml/models/price/feedback", new StringContent(
            JsonSerializer.Serialize(new { id, rows = sizes.Select(s => new { Price = 3 * s }) }),
            System.Text.Encoding.UTF8, "application/json"));
        Assert.True(told.StatusCode == HttpStatusCode.NoContent, await told.Content.ReadAsStringAsync());

        var (status, update) = await Post(client, "/ml/models/price/update", "{}");
        Assert.True(status == HttpStatusCode.OK, update.ToString());
        Assert.Equal(80, update.GetProperty("learnedRows").GetInt32());
        Assert.False(update.TryGetProperty("path", out _));
        var (_, described) = await Read(client.GetAsync("/ml/models/price"));
        Assert.Equal(update.GetProperty("version").GetString(),
            described.GetProperty("learning").GetProperty("lastUpdate").GetProperty("version").GetString());

        Assert.Equal(HttpStatusCode.NotFound,
            (await Post(client, "/ml/models/price/feedback", """{"id": "none", "rows": [{"Price": 1}]}""")).Status);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await Post(client, "/ml/models/price/feedback", $$"""{"id": "{{id}}", "rows": [{"Price": 1}]}""")).Status);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/ml/models/price/feedback/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync($"/ml/models/price/feedback/{id}")).StatusCode);
    }

    [Fact]
    public async Task AModelThatKeepsNothing_HasNoSessions()
    {
        await using var app = await Start(ml => ml.AddModel("price", Priced()));

        var (status, problem) = await Post(app.GetTestClient(), "/ml/models/price/predict/sessions", "{}");

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains("needs no session", problem.GetProperty("detail").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // the step that opens the file reads a copy of the column
    public async Task APhoto_IsSentAsAPart_AndNeverReadFromAPath(bool copied)
    {
        var photos = Enumerable.Range(0, 6).Select(i =>
        {
            string path = Path.Combine(_folder, $"{i}.bmp");
            File.WriteAllBytes(path, Bitmap((byte)(i * 40)));
            return path;
        }).ToArray();
        var data = InMemoryDataHandle.FromColumns(
            ("Photo", photos), ("Price", Enumerable.Range(0, 6).Select(i => (float)i).ToArray()));
        ILearner learner = ILearner.OrdinaryLeastSquares("Price", "Pixels", new() { L2Regularization = 1 });
        learner = copied
            ? new ColumnCopyTransform("Photo", "Copy") | (new LoadImageTransform("Copy", 2, 2, "Pixels") | learner)
            : new LoadImageTransform("Photo", 2, 2, "Pixels") | learner;
        var model = learner.Fit(data);
        await using var app = await Start(ml => ml.AddModel("photo", Saved(model, "photo")));
        var client = app.GetTestClient();

        var form = new MultipartFormDataContent
        {
            { new StringContent("""{"rows": [{"Photo": "one"}]}"""), "request" },
            { new ByteArrayContent(Bitmap(120)), "one", "one.bmp" }
        };
        var (status, answer) = await Read(client.PostAsync("/ml/models/photo/predict", form));
        Assert.True(status == HttpStatusCode.OK, answer.ToString());
        Assert.True(answer.GetProperty("rows")[0].GetProperty("Score").TryGetDouble(out _));

        // The path of a file that is there is only the name of a part that is not.
        var (refused, _) = await Post(client, "/ml/models/photo/predict",
            JsonSerializer.Serialize(new { rows = new[] { new { Photo = photos[0] } } }));
        Assert.Equal(HttpStatusCode.BadRequest, refused);

        var damaged = new MultipartFormDataContent
        {
            { new StringContent("""{"rows": [{"Photo": "one"}]}"""), "request" },
            { new ByteArrayContent([1, 2, 3]), "one", "one.bmp" }
        };
        var (unable, problem) = await Read(client.PostAsync("/ml/models/photo/predict", damaged));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, unable);
        Assert.DoesNotContain(_folder, problem.GetRawText());

        var (_, description) = await Read(client.GetAsync("/ml/openapi.json"));
        Assert.True(description.GetProperty("paths").GetProperty("/ml/models/photo/predict").GetProperty("post")
            .GetProperty("requestBody").GetProperty("content").TryGetProperty("multipart/form-data", out _));
    }

    /// <summary>A grey picture of 2 by 2 pixels.</summary>
    private static byte[] Bitmap(byte grey)
    {
        var file = new MemoryStream();
        var writer = new BinaryWriter(file);
        writer.Write("BM"u8);
        foreach (int number in new[] { 70, 0, 54, 40, 2, 2 })
            writer.Write(number);
        writer.Write((short)1);
        writer.Write((short)24);
        foreach (int number in new[] { 0, 16, 2835, 2835, 0, 0 })
            writer.Write(number);
        for (int row = 0; row < 2; row++)
            writer.Write([grey, grey, grey, grey, grey, grey, 0, 0]);
        return file.ToArray();
    }

    [Fact]
    public async Task Management_LoadsFromItsFolderOnly_AndRemoves()
    {
        Priced(2, "first");
        Priced(3, "second");
        File.WriteAllText(Path.Combine(_folder, "broken.zip"), "not a model");
        await using var app = await Start(ml => ml.ModelFolder = _folder, management: true);
        var client = app.GetTestClient();
        Task<(HttpStatusCode Status, JsonElement Body)> Put(string file)
            => Read(client.PutAsync("/ml/models/price", JsonContent.Create(new { file })));

        Assert.Equal(HttpStatusCode.OK, (await Put("first.zip")).Status);
        Assert.Equal(HttpStatusCode.OK, (await Put("second.zip")).Status);
        var (_, answer) = await Post(client, "/ml/models/price/predict", """{"rows": [{"Size": 1}]}""");
        Assert.Equal(3, answer.GetProperty("rows")[0].GetProperty("Score").GetDouble(), 3);

        foreach (var outside in new[] { "../first.zip", Path.Combine(_folder, "first.zip"), "..", "" })
            Assert.Equal(HttpStatusCode.BadRequest, (await Put(outside)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Put("third.zip")).Status);
        var (broken, problem) = await Put("broken.zip");
        Assert.Equal(HttpStatusCode.BadRequest, broken);
        Assert.DoesNotContain(_folder, problem.GetRawText());

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync("/ml/models/price")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync("/ml/models/price")).StatusCode);
    }

    [Fact]
    public async Task AConfiguredModelThatWasRemoved_MakesTheServerNotReady()
    {
        await using var app = await Start(ml =>
        {
            ml.AddModel("price", Priced());
            ml.ModelFolder = _folder;
        }, management: true);
        var client = app.GetTestClient();

        await client.DeleteAsync("/ml/models/price");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/ml/health")).StatusCode);
    }

    [Fact]
    public async Task AModelThatCannotLoad_StopsTheStart()
        => await Assert.ThrowsAsync<FileNotFoundException>(
            () => Start(ml => ml.AddModel("price", Path.Combine(_folder, "none.zip"))));
}
