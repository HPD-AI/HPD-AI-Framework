using System.Text;
using HPD.AI.Platform.Studio;

namespace HPD.Agent.Studio;

/// <summary>Owns the closed command contracts for the Agent Studio experimentation loop.</summary>
internal static class AgentStudioExperimentContracts
{
    internal const string CreateSession = "agent.session.create";
    internal const string CreateThread = "agent.thread.create";
    internal const string ForkThread = "agent.thread.fork";
    internal const string ClientToolRespond = "agent.client-tool.respond";
    internal const string PermissionRespond = "agent.permission.respond";
    internal const string QuestionRespond = "agent.question.respond";
    internal const string SubmitInput = "agent.input.submit";
    internal const string CancelExecution = "agent.execution.cancel";
    internal const string DeleteSession = "agent.session.delete";
    internal const string DeleteThread = "agent.thread.delete";
    internal const string SaveProviderKey = "agent.provider.key.save";
    internal const string DeleteProviderKey = "agent.provider.key.delete";
    internal const string BeginSignIn = "agent.provider.signin.begin";
    internal const string CompleteSignIn = "agent.provider.signin.complete";
    internal const string PollSignIn = "agent.provider.signin.poll";
    internal const string CancelSignIn = "agent.provider.signin.cancel";
    internal const string SignOut = "agent.provider.signout";
    internal const string RenameConnection = "agent.provider.connection.rename";
    internal const string MakeDefaultConnection = "agent.provider.connection.make-default";
    internal const string TestConnection = "agent.provider.connection.test";

    /// <summary>The sign-in commands that need an acknowledgement; the rest act on a sign-in they began.</summary>
    internal static bool Acknowledged(string commandId) => commandId is BeginSignIn or SignOut;

    /// <summary>The Studio runtime commands executed without an acknowledgement.</summary>
    internal static bool Unacknowledged(string commandId) => commandId is
        CompleteSignIn or PollSignIn or CancelSignIn or RenameConnection or MakeDefaultConnection or TestConnection;

    private static readonly StudioNamedTypeContract EmptyInput = Node("agent.experiment.empty-input",
        Obj());
    private static readonly StudioNamedTypeContract CreateThreadInput = Node("agent.experiment.thread-create-input",
        Obj(P("name", "agent.studio.thread-name"), P("sessionId", "agent.studio.text")));
    private static readonly StudioNamedTypeContract ForkThreadInput = Node("agent.experiment.thread-fork-input",
        Obj(PN("fromMessageId", "agent.studio.optional-text"), P("name", "agent.studio.thread-name"),
            P("sessionId", "agent.studio.text"), P("threadId", "agent.studio.text")));
    private static readonly StudioNamedTypeContract SubmitInputInput = Node("agent.experiment.input-submit-input",
        Obj(P("sessionId", "agent.studio.text"), P("text", "agent.studio.message-text"),
            P("threadId", "agent.studio.text")));
    private static readonly StudioNamedTypeContract CancelExecutionInput = Node("agent.experiment.execution-cancel-input",
        Obj(P("sessionId", "agent.studio.text"), P("threadExecutionId", "agent.studio.text"),
            P("threadId", "agent.studio.text")));
    private static readonly StudioNamedTypeContract PermissionRespondInput = Node("agent.experiment.permission-respond-input",
        Obj(P("choiceId", "agent.studio.text"), PN("feedback", "agent.studio.optional-text"),
            P("requestId", "agent.studio.text"), P("sessionId", "agent.studio.text"),
            P("sourceName", "agent.studio.text"), P("threadId", "agent.studio.text")));
    private static readonly StudioNamedTypeContract QuestionRespondInput = Node("agent.experiment.question-respond-input",
        Obj(P("answersJson", "agent.studio.answers-json"), P("outcome", "agent.studio.question-outcome"),
            P("requestId", "agent.studio.text"), P("sessionId", "agent.studio.text"),
            P("sourceName", "agent.studio.text"), P("threadId", "agent.studio.text")));
    private static readonly StudioNamedTypeContract ClientToolRespondInput = Node("agent.experiment.client-tool-respond-input",
        Obj(PN("contentText", "agent.studio.optional-text"), PN("errorMessage", "agent.studio.optional-text"),
            P("outcome", "agent.studio.client-tool-outcome"), P("requestId", "agent.studio.text"),
            P("sessionId", "agent.studio.text"), P("threadId", "agent.studio.text")));
    private static readonly StudioNamedTypeContract DeleteThreadInput = Node("agent.experiment.thread-delete-input",
        Obj(P("recursive", "agent.studio.boolean")));
    private static readonly StudioNamedTypeContract SaveProviderKeyInput = Node("agent.experiment.provider-key-save-input",
        Obj(PN("displayName", "agent.studio.optional-text"), P("secretName", "agent.studio.text"),
            P("value", "agent.studio.provider-secret")));
    private static readonly StudioNamedTypeContract RenameConnectionInput = Node("agent.experiment.provider-connection-rename-input",
        Obj(P("connectionId", "agent.studio.text"), PN("displayName", "agent.studio.optional-text")));
    private static readonly StudioNamedTypeContract MakeDefaultConnectionInput = Node("agent.experiment.provider-connection-default-input",
        Obj(P("backendKey", "agent.studio.text"), P("connectionId", "agent.studio.text"), P("providerKey", "agent.studio.text")));
    private static readonly StudioNamedTypeContract TestConnectionInput = Node("agent.experiment.provider-connection-test-input",
        Obj(P("backendKey", "agent.studio.text"), P("connectionId", "agent.studio.text"), P("modelId", "agent.studio.text"),
            P("providerKey", "agent.studio.text")));
    private static readonly StudioNamedTypeContract DeleteProviderKeyInput = Node("agent.experiment.provider-key-delete-input",
        Obj(P("secretName", "agent.studio.text")));

    private static readonly StudioNamedTypeContract CreateSessionResult = ResultNode(
        "agent.experiment.session-create-result",
        PN("sessionId", "agent.studio.optional-text"), PN("threadId", "agent.studio.optional-text"));
    private static readonly StudioNamedTypeContract CreateThreadResult = ResultNode(
        "agent.experiment.thread-create-result",
        PN("name", "agent.studio.optional-text"), PN("sessionId", "agent.studio.optional-text"),
        PN("threadId", "agent.studio.optional-text"));
    private static readonly StudioNamedTypeContract ForkThreadResult = ResultNode(
        "agent.experiment.thread-fork-result",
        PN("name", "agent.studio.optional-text"), PN("sessionId", "agent.studio.optional-text"),
        PN("sourceThreadId", "agent.studio.optional-text"), PN("threadId", "agent.studio.optional-text"));
    private static readonly StudioNamedTypeContract SubmitInputResult = ResultNode(
        "agent.experiment.input-submit-result",
        PN("admission", "agent.studio.optional-text"), PN("sessionId", "agent.studio.optional-text"),
        PN("startedAt", "agent.studio.optional-text"), PN("threadExecutionId", "agent.studio.optional-text"),
        PN("threadId", "agent.studio.optional-text"));
    private static readonly StudioNamedTypeContract CancelExecutionResult = ResultNode(
        "agent.experiment.execution-cancel-result",
        PN("cancellationApplied", "agent.studio.boolean"),
        PN("sessionId", "agent.studio.optional-text"), PN("status", "agent.studio.optional-text"),
        PN("threadExecutionId", "agent.studio.optional-text"), PN("threadId", "agent.studio.optional-text"));
    private static readonly StudioNamedTypeContract PermissionRespondResult = ResultNode(
        "agent.experiment.permission-respond-result",
        PN("message", "agent.studio.optional-text"), PN("requestId", "agent.studio.optional-text"),
        PN("status", "agent.studio.optional-text"));
    private static readonly StudioNamedTypeContract QuestionRespondResult = ResultNode(
        "agent.experiment.question-respond-result",
        PN("message", "agent.studio.optional-text"), PN("requestId", "agent.studio.optional-text"),
        PN("status", "agent.studio.optional-text"));
    private static readonly StudioNamedTypeContract ClientToolRespondResult = ResultNode(
        "agent.experiment.client-tool-respond-result",
        PN("message", "agent.studio.optional-text"), PN("requestId", "agent.studio.optional-text"),
        PN("status", "agent.studio.optional-text"));
    private static readonly StudioNamedTypeContract DeleteResult = Node(
        "agent.experiment.delete-result",
        Obj([
            "{\"name\":\"acknowledgements\",\"wireName\":\"acknowledgements\",\"typeId\":\"agent.studio.command-acknowledgements.one\",\"required\":true,\"nullable\":false,\"disclosureShape\":\"none\"}",
            "{\"name\":\"deleted\",\"wireName\":\"deleted\",\"typeId\":\"agent.studio.boolean\",\"required\":true,\"nullable\":true,\"disclosureShape\":\"none\"}",
            "{\"name\":\"expiresAtUtc\",\"wireName\":\"expiresAtUtc\",\"typeId\":\"agent.studio.optional-text\",\"required\":true,\"nullable\":true,\"disclosureShape\":\"none\"}",
            "{\"name\":\"mode\",\"wireName\":\"mode\",\"typeId\":\"agent.studio.experiment-mode\",\"required\":true,\"nullable\":false,\"disclosureShape\":\"none\"}",
            "{\"name\":\"previewChecksum\",\"wireName\":\"previewChecksum\",\"typeId\":\"agent.studio.sha256\",\"required\":true,\"nullable\":false,\"disclosureShape\":\"none\"}",
            "{\"name\":\"receiptChecksum\",\"wireName\":\"receiptChecksum\",\"typeId\":\"agent.studio.optional-sha256\",\"required\":true,\"nullable\":true,\"disclosureShape\":\"none\"}",
        ]));

    private static readonly StudioNamedTypeContract BeginSignInInput = Node("agent.experiment.provider-signin-begin-input",
        Obj(P("accountId", "agent.studio.provider-account"), P("backendKey", "agent.studio.text"),
            P("flow", "agent.studio.provider-signin-flow"), P("providerKey", "agent.studio.text")));
    private static readonly StudioNamedTypeContract CompleteSignInInput = Node("agent.experiment.provider-signin-complete-input",
        Obj(P("accountId", "agent.studio.provider-account"), P("backendKey", "agent.studio.text"),
            P("callbackUrl", "agent.studio.optional-text"), P("providerKey", "agent.studio.text"),
            P("transactionId", "agent.studio.text")));
    private static readonly StudioNamedTypeContract SignInTransactionInput = Node("agent.experiment.provider-signin-transaction-input",
        Obj(P("accountId", "agent.studio.provider-account"), P("backendKey", "agent.studio.text"),
            P("providerKey", "agent.studio.text"), P("transactionId", "agent.studio.text")));
    private static readonly StudioNamedTypeContract SignOutInput = Node("agent.experiment.provider-signout-input",
        Obj(P("accountId", "agent.studio.provider-account"), P("backendKey", "agent.studio.text"),
            P("providerKey", "agent.studio.text")));
    private static readonly StudioNamedTypeContract AcknowledgedSignInResult = Node(
        "agent.experiment.provider-signin-acknowledged-result",
        Obj([
            "{\"name\":\"acknowledgements\",\"wireName\":\"acknowledgements\",\"typeId\":\"agent.studio.command-acknowledgements.one\",\"required\":true,\"nullable\":false,\"disclosureShape\":\"none\"}",
            "{\"name\":\"applied\",\"wireName\":\"applied\",\"typeId\":\"agent.studio.boolean\",\"required\":true,\"nullable\":false,\"disclosureShape\":\"none\"}",
            PN("authorizationUri", "agent.studio.optional-text"),
            PN("challengeExpiresAtUtc", "agent.studio.optional-text"),
            "{\"name\":\"expiresAtUtc\",\"wireName\":\"expiresAtUtc\",\"typeId\":\"agent.studio.optional-text\",\"required\":true,\"nullable\":true,\"disclosureShape\":\"none\"}",
            "{\"name\":\"mode\",\"wireName\":\"mode\",\"typeId\":\"agent.studio.experiment-mode\",\"required\":true,\"nullable\":false,\"disclosureShape\":\"none\"}",
            "{\"name\":\"previewChecksum\",\"wireName\":\"previewChecksum\",\"typeId\":\"agent.studio.sha256\",\"required\":true,\"nullable\":false,\"disclosureShape\":\"none\"}",
            "{\"name\":\"receiptChecksum\",\"wireName\":\"receiptChecksum\",\"typeId\":\"agent.studio.optional-sha256\",\"required\":true,\"nullable\":true,\"disclosureShape\":\"none\"}",
            PN("remoteRevoked", "agent.studio.boolean"),
            PN("transactionId", "agent.studio.optional-text"),
            PN("userCode", "agent.studio.optional-text"),
            PN("verificationUri", "agent.studio.optional-text"),
        ]));
    private static readonly StudioNamedTypeContract SignInResult = ResultNode(
        "agent.experiment.provider-signin-result",
        PN("nextPollAtUtc", "agent.studio.optional-text"), PN("status", "agent.studio.optional-text"));

    private static readonly StudioNamedTypeContract ConnectionResult = ResultNode(
        "agent.experiment.provider-connection-result",
        PN("elapsedMilliseconds", "agent.studio.optional-text"), PN("failure", "agent.studio.optional-text"),
        PN("status", "agent.studio.optional-text"));

    private static readonly StudioNamedTypeContract ProviderKeyResult = Node(
        "agent.experiment.provider-key-result",
        Obj([
            "{\"name\":\"acknowledgements\",\"wireName\":\"acknowledgements\",\"typeId\":\"agent.studio.command-acknowledgements.one\",\"required\":true,\"nullable\":false,\"disclosureShape\":\"none\"}",
            "{\"name\":\"applied\",\"wireName\":\"applied\",\"typeId\":\"agent.studio.boolean\",\"required\":true,\"nullable\":false,\"disclosureShape\":\"none\"}",
            "{\"name\":\"expiresAtUtc\",\"wireName\":\"expiresAtUtc\",\"typeId\":\"agent.studio.optional-text\",\"required\":true,\"nullable\":true,\"disclosureShape\":\"none\"}",
            "{\"name\":\"mode\",\"wireName\":\"mode\",\"typeId\":\"agent.studio.experiment-mode\",\"required\":true,\"nullable\":false,\"disclosureShape\":\"none\"}",
            "{\"name\":\"previewChecksum\",\"wireName\":\"previewChecksum\",\"typeId\":\"agent.studio.sha256\",\"required\":true,\"nullable\":false,\"disclosureShape\":\"none\"}",
            "{\"name\":\"receiptChecksum\",\"wireName\":\"receiptChecksum\",\"typeId\":\"agent.studio.optional-sha256\",\"required\":true,\"nullable\":true,\"disclosureShape\":\"none\"}",
        ]));

    internal static StudioNamedTypeContract Input(string commandId) => commandId switch
    {
        CreateSession => EmptyInput,
        CreateThread => CreateThreadInput,
        ForkThread => ForkThreadInput,
        ClientToolRespond => ClientToolRespondInput,
        PermissionRespond => PermissionRespondInput,
        QuestionRespond => QuestionRespondInput,
        SubmitInput => SubmitInputInput,
        CancelExecution => CancelExecutionInput,
        DeleteSession => EmptyInput,
        DeleteThread => DeleteThreadInput,
        SaveProviderKey => SaveProviderKeyInput,
        DeleteProviderKey => DeleteProviderKeyInput,
        BeginSignIn => BeginSignInInput,
        CompleteSignIn => CompleteSignInInput,
        PollSignIn or CancelSignIn => SignInTransactionInput,
        SignOut => SignOutInput,
        RenameConnection => RenameConnectionInput,
        MakeDefaultConnection => MakeDefaultConnectionInput,
        TestConnection => TestConnectionInput,
        _ => throw new ArgumentOutOfRangeException(nameof(commandId)),
    };

    internal static StudioNamedTypeContract Result(string commandId) => commandId switch
    {
        CreateSession => CreateSessionResult,
        CreateThread => CreateThreadResult,
        ForkThread => ForkThreadResult,
        ClientToolRespond => ClientToolRespondResult,
        PermissionRespond => PermissionRespondResult,
        QuestionRespond => QuestionRespondResult,
        SubmitInput => SubmitInputResult,
        CancelExecution => CancelExecutionResult,
        DeleteSession => DeleteResult,
        DeleteThread => DeleteResult,
        SaveProviderKey or DeleteProviderKey => ProviderKeyResult,
        BeginSignIn or SignOut => AcknowledgedSignInResult,
        CompleteSignIn or PollSignIn or CancelSignIn => SignInResult,
        RenameConnection or MakeDefaultConnection or TestConnection => ConnectionResult,
        _ => throw new ArgumentOutOfRangeException(nameof(commandId)),
    };

    private static StudioNamedTypeContract ResultNode(string id, params string[] fields) =>
        Node(id, Obj([
            "{\"name\":\"acknowledgements\",\"wireName\":\"acknowledgements\",\"typeId\":\"agent.studio.experiment-empty-acknowledgements\",\"required\":true,\"nullable\":false,\"disclosureShape\":\"none\"}",
            "{\"name\":\"expiresAtUtc\",\"wireName\":\"expiresAtUtc\",\"typeId\":\"agent.studio.optional-text\",\"required\":true,\"nullable\":true,\"disclosureShape\":\"none\"}",
            "{\"name\":\"mode\",\"wireName\":\"mode\",\"typeId\":\"agent.studio.experiment-mode\",\"required\":true,\"nullable\":false,\"disclosureShape\":\"none\"}",
            "{\"name\":\"previewChecksum\",\"wireName\":\"previewChecksum\",\"typeId\":\"agent.studio.sha256\",\"required\":true,\"nullable\":false,\"disclosureShape\":\"none\"}",
            "{\"name\":\"receiptChecksum\",\"wireName\":\"receiptChecksum\",\"typeId\":\"agent.studio.optional-sha256\",\"required\":true,\"nullable\":true,\"disclosureShape\":\"none\"}",
            .. fields,
        ]));

    private static StudioNamedTypeContract Node(string id, string descriptor) =>
        StudioNamedTypeContract.Create(id, Encoding.UTF8.GetBytes(descriptor));

    private static string P(string name, string typeId) =>
        $"{{\"name\":\"{name}\",\"wireName\":\"{name}\",\"typeId\":\"{typeId}\",\"required\":true,\"nullable\":false,\"disclosureShape\":\"none\"}}";

    private static string PN(string name, string typeId) =>
        $"{{\"name\":\"{name}\",\"wireName\":\"{name}\",\"typeId\":\"{typeId}\",\"required\":true,\"nullable\":true,\"disclosureShape\":\"none\"}}";

    private static string Obj(params string[] properties) =>
        $"{{\"kind\":\"object\",\"properties\":[{string.Join(',', properties.Order(StringComparer.Ordinal))}],\"additionalProperties\":false}}";
}
