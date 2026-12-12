using System.Text;
using FluentAssertions;
using HPD.Agent.Hosting.Lifecycle;

namespace HPD.Agent.Hosting.Remote.Tests;

public sealed class ContentServiceTests : IClassFixture<RemoteServerFixture>
{
    private readonly RemoteServerFixture _server;

    public ContentServiceTests(RemoteServerFixture server) => _server = server;

    private async Task<(string Session, string Thread)> NewThreadAsync()
    {
        var session = (await _server.Remote.Sessions.CreateSessionAsync()).Id;
        return (session, (await _server.Remote.Sessions.GetSessionAsync(session))!.FirstThreadId!);
    }

    [Fact]
    public async Task Content_uploaded_remotely_downloads_with_its_bytes_type_and_name_in_both_views()
    {
        var (session, thread) = await NewThreadAsync();
        var bytes = Encoding.UTF8.GetBytes("remote notes ☃");

        var uploaded = await _server.Remote.Content.UploadContentAsync(
            session, thread, new MemoryStream(bytes), "notes.txt", "text/plain");

        uploaded.Status.Should().Be(AgentServiceStatus.Success);
        var id = uploaded.Value!.ContentId;
        foreach (var content in new[] { _server.Remote.Content, _server.InProcess.Content })
        {
            var download = await content.DownloadContentAsync(session, thread, id);
            download.Status.Should().Be(AgentServiceStatus.Success);
            download.Value!.Data.Should().Equal(bytes);
            download.Value.ContentType.Should().Be("text/plain");
            download.Value.FileName.Should().Be("notes.txt");
        }
        Parity.Same(
            await _server.InProcess.Content.ListContentAsync(session, thread),
            await _server.Remote.Content.ListContentAsync(session, thread));
    }

    [Fact]
    public async Task Binary_content_survives_the_round_trip_unchanged()
    {
        var (session, thread) = await NewThreadAsync();
        var bytes = Enumerable.Range(0, 256).Select(value => (byte)value).ToArray();

        var uploaded = await _server.Remote.Content.UploadContentAsync(
            session, thread, new MemoryStream(bytes), "all-bytes.bin", "application/octet-stream");
        var download = await _server.Remote.Content.DownloadContentAsync(session, thread, uploaded.Value!.ContentId);

        download.Value!.Data.Should().Equal(bytes);
    }

    [Fact]
    public async Task Delete_removes_content_and_a_second_delete_is_not_found_in_both()
    {
        var (session, thread) = await NewThreadAsync();
        var uploaded = await _server.Remote.Content.UploadContentAsync(
            session, thread, new MemoryStream([1, 2, 3]), "a.bin", null);
        var id = uploaded.Value!.ContentId;

        (await _server.Remote.Content.DeleteContentAsync(session, thread, id)).Status.Should().Be(AgentServiceStatus.Success);

        Parity.Same(await _server.InProcess.Content.DeleteContentAsync(session, thread, id),
            await _server.Remote.Content.DeleteContentAsync(session, thread, id));
        Parity.Same(await _server.InProcess.Content.DownloadContentAsync(session, thread, id),
            await _server.Remote.Content.DownloadContentAsync(session, thread, id));
    }

    [Fact]
    public async Task A_missing_thread_is_not_found_for_every_method_in_both()
    {
        var (session, _) = await NewThreadAsync();
        var i = _server.InProcess.Content;
        var r = _server.Remote.Content;

        Parity.Same(await i.ListContentAsync(session, "missing"), await r.ListContentAsync(session, "missing"), "list");
        Parity.Same(await i.DownloadContentAsync(session, "missing", "c"), await r.DownloadContentAsync(session, "missing", "c"), "download");
        Parity.Same(await i.DeleteContentAsync(session, "missing", "c"), await r.DeleteContentAsync(session, "missing", "c"), "delete");
        Parity.Same(
            await i.UploadContentAsync(session, "missing", new MemoryStream([1]), "a.bin", null),
            await r.UploadContentAsync(session, "missing", new MemoryStream([1]), "a.bin", null),
            "upload");
        (await r.ListContentAsync(session, "missing")).Status.Should().Be(AgentServiceStatus.NotFound);
    }
}
