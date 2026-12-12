using FluentAssertions;
using HPD.Agent.Hosting.Data;

namespace HPD.Agent.Hosting.Remote.Tests;

public sealed class SessionServiceTests : IClassFixture<RemoteServerFixture>
{
    private readonly RemoteServerFixture _server;

    public SessionServiceTests(RemoteServerFixture server) => _server = server;

    [Fact]
    public async Task A_session_created_remotely_is_the_one_the_runtime_reads()
    {
        var created = await _server.Remote.Sessions.CreateSessionAsync(new CreateSessionRequest(Title: "first"));

        created.Id.Should().NotBeNullOrEmpty();
        created.Title.Should().Be("first");
        var seen = await _server.InProcess.Sessions.GetSessionAsync(created.Id);
        Parity.Wire(created).Should().Be(Parity.Wire(seen));
        Parity.Wire(await _server.Remote.Sessions.GetSessionAsync(created.Id)).Should().Be(Parity.Wire(seen));
    }

    [Fact]
    public async Task A_session_is_created_with_the_given_id_and_with_no_request_at_all()
    {
        (await _server.Remote.Sessions.CreateSessionAsync(new CreateSessionRequest("chosen-session-id"))).Id
            .Should().Be("chosen-session-id");
        (await _server.Remote.Sessions.CreateSessionAsync()).Id.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task Update_renames_a_session_and_a_missing_session_is_null_in_both()
    {
        var created = await _server.Remote.Sessions.CreateSessionAsync();

        var updated = await _server.Remote.Sessions.UpdateSessionAsync(created.Id, new UpdateSessionRequest(Title: "renamed"));

        updated!.Title.Should().Be("renamed");
        (await _server.InProcess.Sessions.GetSessionAsync(created.Id))!.Title.Should().Be("renamed");
        (await _server.InProcess.Sessions.UpdateSessionAsync("missing-session", new UpdateSessionRequest(Title: "x"))).Should().BeNull();
        (await _server.Remote.Sessions.UpdateSessionAsync("missing-session", new UpdateSessionRequest(Title: "x"))).Should().BeNull();
    }

    [Fact]
    public async Task A_missing_session_is_null_in_both()
    {
        (await _server.InProcess.Sessions.GetSessionAsync("missing-session")).Should().BeNull();
        (await _server.Remote.Sessions.GetSessionAsync("missing-session")).Should().BeNull();
    }

    [Fact]
    public async Task Delete_answers_true_once_and_false_for_a_missing_session_in_both()
    {
        var created = await _server.Remote.Sessions.CreateSessionAsync();

        (await _server.Remote.Sessions.DeleteSessionAsync(created.Id)).Should().BeTrue();
        (await _server.InProcess.Sessions.GetSessionAsync(created.Id)).Should().BeNull();
        (await _server.Remote.Sessions.DeleteSessionAsync(created.Id)).Should().BeFalse();
        (await _server.InProcess.Sessions.DeleteSessionAsync(created.Id)).Should().BeFalse();
    }

    [Fact]
    public async Task Search_lists_the_same_sessions_with_and_without_a_request()
    {
        var created = await _server.Remote.Sessions.CreateSessionAsync(
            new CreateSessionRequest(Metadata: new Dictionary<string, object> { ["team"] = "search-me" }));

        var all = await _server.Remote.Sessions.SearchSessionsAsync();
        var filtered = await _server.Remote.Sessions.SearchSessionsAsync(
            new SearchSessionsRequest(new Dictionary<string, object> { ["team"] = "search-me" }));

        all.Select(session => session.Id).Should().Contain(created.Id);
        Parity.Wire(all.ToList()).Should().Be(Parity.Wire((await _server.InProcess.Sessions.SearchSessionsAsync()).ToList()));
        filtered.Should().ContainSingle().Which.Id.Should().Be(created.Id);
        Parity.Wire(filtered.ToList()).Should().Be(Parity.Wire(
            (await _server.InProcess.Sessions.SearchSessionsAsync(
                new SearchSessionsRequest(new Dictionary<string, object> { ["team"] = "search-me" }))).ToList()));
    }

    [Fact]
    public async Task A_session_id_with_url_significant_characters_round_trips()
    {
        var id = "plus+dot.under_score-dash~tilde";
        var created = await _server.InProcess.Sessions.CreateSessionAsync(new CreateSessionRequest(id));

        (await _server.Remote.Sessions.GetSessionAsync(created.Id))!.Id.Should().Be(id);
        (await _server.Remote.Sessions.DeleteSessionAsync(id)).Should().BeTrue();
    }
}
