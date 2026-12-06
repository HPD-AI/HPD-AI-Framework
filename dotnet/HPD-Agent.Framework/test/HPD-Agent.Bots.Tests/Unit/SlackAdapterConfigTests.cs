using FluentAssertions;
using HPD.Agent.Bots.Slack;

namespace HPD.Agent.Bots.Tests.Unit;

/// <summary>
/// Tests for <see cref="SlackBotConfig"/> — verifies required-field validation,
/// whitespace trimming on init, and default values for optional settings.
/// </summary>
public class SlackBotConfigTests
{
    // ── Required field validation ─────────────────────────────────────

    [Fact]
    public void SigningSecret_Null_ThrowsArgumentNullException()
    {
        var act = () => new SlackBotConfig
        {
            SigningSecret = null!,
            BotToken      = "xoxb-token",
        };

        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void BotToken_Null_ThrowsArgumentNullException()
    {
        var act = () => new SlackBotConfig
        {
            SigningSecret = "signing-secret",
            BotToken      = null!,
        };

        act.Should().Throw<ArgumentNullException>();
    }

    // ── Whitespace trimming ───────────────────────────────────────────

    [Fact]
    public void SigningSecret_WithLeadingTrailingSpaces_IsTrimmed()
    {
        var config = new SlackBotConfig
        {
            SigningSecret = "  my-secret  ",
            BotToken      = "xoxb-token",
        };

        config.SigningSecret.Should().Be("my-secret");
    }

    [Fact]
    public void BotToken_WithLeadingTrailingSpaces_IsTrimmed()
    {
        var config = new SlackBotConfig
        {
            SigningSecret = "secret",
            BotToken      = "  xoxb-abc-123  ",
        };

        config.BotToken.Should().Be("xoxb-abc-123");
    }

    // ── Default values ────────────────────────────────────────────────

    [Fact]
    public void DefaultValues_AreCorrect()
    {
        var config = new SlackBotConfig
        {
            SigningSecret = "s",
            BotToken      = "t",
        };

        config.UseNativeStreaming.Should().BeFalse();
        config.BotUserId.Should().BeNull();
        config.Binding.Should().BeNull();
        config.WhenBusy.Should().BeNull();
        config.MaxAttachmentBytes.Should().Be(20 * 1024 * 1024);
    }

    // ── Optional fields ───────────────────────────────────────────────

    [Fact]
    public void OptionalFields_CanBeSetExplicitly()
    {
        var config = new SlackBotConfig
        {
            SigningSecret      = "s",
            BotToken           = "t",
            BotUserId          = "U12345",
            Binding            = new HPD.Agent.Channels.ChannelBinding.Agent("my-agent"),
            WhenBusy           = HPD.Agent.AgentBusyBehavior.Queue,
            UseNativeStreaming  = true,
        };

        config.BotUserId.Should().Be("U12345");
        config.Binding.Should().Be(new HPD.Agent.Channels.ChannelBinding.Agent("my-agent"));
        config.ToChannelOptions().WhenBusy.Should().Be(HPD.Agent.AgentBusyBehavior.Queue);
        config.UseNativeStreaming.Should().BeTrue();
    }

}
