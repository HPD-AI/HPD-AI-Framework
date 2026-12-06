namespace HPD.Agent.Bots;

/// <summary>
/// Marks the method that shows a bot's requests: permissions, questions and every other request a conversation
/// raises. The source generator implements <see cref="IBotChannelRenderer.RenderRequestAsync"/> with it, so
/// <see cref="BotChannels"/> calls it for each request it shows.
/// </summary>
/// <remarks>
/// <para>The method is <c>private</c> or <c>internal</c>, has the signature
/// <c>ValueTask&lt;string?&gt; Method(BotRequest request, CancellationToken cancellationToken)</c>, and returns the
/// platform message that shows the request, or null when none was posted. The bot class implements
/// <see cref="IBotChannelRenderer"/> and does not implement <see cref="IBotChannelRenderer.RenderRequestAsync"/>
/// itself. At most one method per bot class carries it.</para>
/// <para>Show <see cref="BotRequest.Prompt"/> and answer a picked choice with <see cref="BotChannels.RespondAsync"/>.
/// Requests are always shown; a bot that should answer some automatically uses permission middleware, as any agent
/// does.</para>
/// </remarks>
[AttributeUsage(AttributeTargets.Method, Inherited = false)]
public sealed class HpdPermissionHandlerAttribute : Attribute { }
