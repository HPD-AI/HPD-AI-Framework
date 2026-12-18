using System.Text.Json;
using System.Text.Json.Serialization;

namespace HPD.Agent;

/// <summary>
/// How an agent behaves by voice: on calls the voice package (<c>HPD-Agent.Voice</c>) answers, and when replies are
/// read aloud outside calls. Set it with <see cref="AgentConfigVoiceExtensions.WithVoice"/>; change it for one run with
/// <see cref="AgentRunConfig.Voice"/>. One type serves the agent definition and the run.
/// </summary>
/// <remarks>
/// <para>
/// Behavior only. Which speech-to-text, text-to-speech, realtime, voice-activity and end-of-turn providers the agent
/// uses, and which voice it speaks in, are its <see cref="AgentConfig.Clients"/>. Whether a call runs on speech-to-text
/// and text-to-speech or on a realtime model follows the run's resolved transport
/// (<see cref="AgentClientsConfig.Transport"/>). Phone lines, hosting and recording storage are runtime options of
/// <c>AddVoice</c>.
/// </para>
/// <para>
/// Plain serializable data: the <c>voice</c> section of an agent definition, readable without the voice package. Unknown
/// fields are refused. A missing section means every default below. In a run, a member left unset inherits the agent's
/// value, and each nested group (<see cref="BargeIn"/>, <see cref="Turn"/>, <see cref="Output"/>, <see cref="Recording"/>,
/// <see cref="Uploads"/>) is layered member by member, so a run can change one member of a group without replacing it.
/// The greeting, its redial window and the approval time limit are agent level only: they apply to calls, which take no
/// run configuration. <see cref="AgentRunConfig.Resets"/> returns a member (<c>/voice/readAloud</c>) or a whole group
/// (<c>/voice/turn</c>) to the agent's value.
/// </para>
/// </remarks>
[AgentConfig(Section = "voice")]
[JsonConverter(typeof(SettingsJsonConverter<VoiceSettings>))]
public sealed partial record VoiceSettings
{
    /// <summary>Whether the agent answers calls and reads replies aloud at all. Default: true.</summary>
    [RunConfig(Combine.Replace)] public partial bool Enabled { get; init; } = true;

    /// <summary>
    /// A fixed line the agent says when a call starts, before the caller speaks, with no model call; null for no
    /// greeting (the default). Each call is greeted, except one that reconnects soon after the caller's last call.
    /// Agent level only: there is no run when it is said, so a run configuration cannot set it.
    /// </summary>
    public partial string? Greeting { get; init; }

    /// <summary>
    /// How soon after the caller's last call ended a new call from them is not greeted again: a dropped call redialled.
    /// <see cref="TimeSpan.Zero"/> greets every call. Measured from this process's memory of the last call, so the first
    /// call after a restart is always greeted. Agent level only, like <see cref="Greeting"/>. Default: 2 minutes.
    /// </summary>
    public partial TimeSpan GreetingRedialWindow { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>How the caller answers permission requests on a call. Default: <see cref="VoiceApprovals.SpeechOrDtmf"/>.</summary>
    [RunConfig(Combine.Replace)] public partial VoiceApprovals Approvals { get; init; } = VoiceApprovals.SpeechOrDtmf;

    /// <summary>
    /// How long the caller has to answer a permission request on a call, from the end of the spoken prompt. Silence for
    /// this long selects the request's deny choice. Agent level only: calls take no run configuration. Default: 15 s.
    /// </summary>
    public partial TimeSpan ApprovalTimeout { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Whether replies are spoken in runs that are not calls, such as a chat app's read-aloud button. On a call every
    /// reply is spoken whatever this says. A run can set it, for example to <see cref="ReadAloudMode.Always"/> for one
    /// read-aloud request. Default: <see cref="ReadAloudMode.Off"/>.
    /// </summary>
    [RunConfig(Combine.Replace)] public partial ReadAloudMode ReadAloud { get; init; } = ReadAloudMode.Off;

    /// <summary>How the caller interrupts the agent while it speaks.</summary>
    public partial VoiceBargeInSettings BargeIn { get; init; } = new();

    /// <summary>When the caller's turn is over and is sent to the agent.</summary>
    public partial VoiceTurnSettings Turn { get; init; } = new();

    /// <summary>How reply text is cut into pieces for text-to-speech.</summary>
    public partial VoiceOutputSettings Output { get; init; } = new();

    /// <summary>What of a call is kept beyond its transcript.</summary>
    public partial VoiceRecordingSettings Recording { get; init; } = new();

    /// <summary>
    /// What a run does with an audio file sent in a user message (not a call): give it to the model, or a transcript of
    /// it, or a note that it was sent, or refuse it. Applies whatever <see cref="Enabled"/> says.
    /// </summary>
    public partial VoiceUploadsSettings Uploads { get; init; } = new();

    /// <summary>
    /// The effective voice settings of a run: the agent's <see cref="AgentConfig.Voice"/> (the defaults when it has none) with the
    /// run's <see cref="AgentRunConfig.Voice"/> layered over it member by member and the run's voice resets applied.
    /// </summary>
    /// <param name="agent">The agent definition; null uses the defaults.</param>
    /// <param name="run">The run; null returns the agent's settings.</param>
    /// <returns>The settings the run uses.</returns>
    /// <exception cref="AgentRunConfigurationException">The run sets a member a run cannot change, or a reset pointer is invalid.</exception>
    /// <exception cref="InvalidOperationException">The run's values, combined with the agent's, break a rule between two settings.</exception>
    public static VoiceSettings Resolve(AgentConfig? agent, AgentRunConfig? run)
    {
        var effective = RunSections.Voice.Resolve(agent?.Voice, run);
        if (run?.Voice is { } layer && Settings.AnySet(layer))
        {
            var errors = effective.ValidateRelations("Voice").ToArray();
            if (errors.Length > 0) throw new InvalidOperationException(string.Join(" ", errors));
        }
        return effective;
    }

    /// <summary>The problems with these settings, each naming its member under <paramref name="path"/>.</summary>
    internal IEnumerable<string> Validate(string path) => Validate(path, onlySet: false);

    /// <summary>
    /// The problems with these settings. With <paramref name="onlySet"/> true (a run layer, whose unset members take the agent's values) only the
    /// members the layer sets are checked, and a rule between two settings only when the layer sets both; the effective value is checked against
    /// those rules when the run is resolved (see <see cref="Resolve"/>).
    /// </summary>
    internal IEnumerable<string> Validate(string path, bool onlySet)
    {
        bool Checked(string member) => !onlySet || Settings.IsSet(this, member);
        if (Checked("greeting") && Greeting is not null && string.IsNullOrWhiteSpace(Greeting))
            yield return $"{path}.Greeting must have text, or be null for no greeting.";
        if (Checked("greetingRedialWindow") && GreetingRedialWindow < TimeSpan.Zero)
            yield return $"{path}.GreetingRedialWindow must not be negative.";
        if (Checked("approvals") && !Enum.IsDefined(Approvals))
            yield return $"{path}.Approvals is not one of Off, Speech or SpeechOrDtmf.";
        if (Checked("approvalTimeout") && ApprovalTimeout <= TimeSpan.Zero)
            yield return $"{path}.ApprovalTimeout must be positive.";
        if (Checked("readAloud") && !Enum.IsDefined(ReadAloud))
            yield return $"{path}.ReadAloud is not one of Off, Always or WhenInputWasAudio.";
        foreach (var error in VoiceSections.Validate(path, BargeIn, Turn, Output, Recording, Uploads, onlySet))
            yield return error;
    }

    /// <summary>The rules that relate two settings, checked on a complete value.</summary>
    internal IEnumerable<string> ValidateRelations(string path) => VoiceSections.ValidateRelations(path, BargeIn, Turn, onlySet: false);
}

/// <summary>Checks the nested groups of <see cref="VoiceSettings"/>.</summary>
internal static class VoiceSections
{
    internal static IEnumerable<string> Validate(
        string path,
        VoiceBargeInSettings bargeIn,
        VoiceTurnSettings turn,
        VoiceOutputSettings output,
        VoiceRecordingSettings recording,
        VoiceUploadsSettings uploads,
        bool onlySet)
    {
        bool B(string member) => !onlySet || Settings.IsSet(bargeIn, member);
        bool T(string member) => !onlySet || Settings.IsSet(turn, member);
        bool O(string member) => !onlySet || Settings.IsSet(output, member);
        if (B("minSpeech") && bargeIn.MinSpeech < TimeSpan.Zero)
            yield return $"{path}.BargeIn.MinSpeech must not be negative.";
        if (B("minWords") && bargeIn.MinWords < 0)
            yield return $"{path}.BargeIn.MinWords must not be negative.";
        if (T("completeSilence") && turn.CompleteSilence <= TimeSpan.Zero)
            yield return $"{path}.Turn.CompleteSilence must be positive.";
        if (T("completeThreshold") && (double.IsNaN(turn.CompleteThreshold) || turn.CompleteThreshold is < 0 or > 1))
            yield return $"{path}.Turn.CompleteThreshold must be from 0 to 1.";
        if (T("transcriptWait") && turn.TranscriptWait < TimeSpan.Zero)
            yield return $"{path}.Turn.TranscriptWait must not be negative.";
        if (T("commits") && !Enum.IsDefined(turn.Commits))
            yield return $"{path}.Turn.Commits is not one of Local or Provider.";
        if (T("commitTimeout") && turn.CommitTimeout <= TimeSpan.Zero)
            yield return $"{path}.Turn.CommitTimeout must be positive.";
        var preemptive = turn.Preemptive;
        bool P(string member) => !onlySet || Settings.IsSet(preemptive, member);
        if (P("maxAttempts") && preemptive.MaxAttempts < 1)
            yield return $"{path}.Turn.Preemptive.MaxAttempts must be at least 1.";
        if (P("maxSpeechDuration") && preemptive.MaxSpeechDuration <= TimeSpan.Zero)
            yield return $"{path}.Turn.Preemptive.MaxSpeechDuration must be positive.";
        if (P("timeout") && preemptive.Timeout <= TimeSpan.Zero)
            yield return $"{path}.Turn.Preemptive.Timeout must be positive.";
        if (O("chunking") && !Enum.IsDefined(output.Chunking))
            yield return $"{path}.Output.Chunking is not one of Sentence or Phrase.";
        if (O("transcriptTiming") && !Enum.IsDefined(output.TranscriptTiming))
            yield return $"{path}.Output.TranscriptTiming is not one of Spoken or Generated.";
        if (O("maxChunkCharacters") && output.MaxChunkCharacters < 1)
            yield return $"{path}.Output.MaxChunkCharacters must be at least 1.";
        _ = recording; // Every value of its members is valid.
        if ((!onlySet || Settings.IsSet(uploads, "handling")) && !Enum.IsDefined(uploads.Handling))
            yield return $"{path}.Uploads.Handling is not one of Transcribe, ReferenceOnly, Reject or SendToModel.";
        foreach (var error in ValidateRelations(path, bargeIn, turn, onlySet))
            yield return error;
    }

    /// <summary>The rules that relate two settings. With <paramref name="onlySet"/>, a rule applies only when the layer sets both.</summary>
    internal static IEnumerable<string> ValidateRelations(string path, VoiceBargeInSettings bargeIn, VoiceTurnSettings turn, bool onlySet)
    {
        if ((!onlySet || Settings.IsSet(bargeIn, "resumeAfterFalseInterruption") && Settings.IsSet(bargeIn, "falseInterruptionTimeout"))
            && bargeIn.ResumeAfterFalseInterruption && bargeIn.FalseInterruptionTimeout <= TimeSpan.Zero)
            yield return $"{path}.BargeIn.FalseInterruptionTimeout must be positive when BargeIn.ResumeAfterFalseInterruption is true.";
        if ((!onlySet || Settings.IsSet(turn, "incompleteSilence") && Settings.IsSet(turn, "completeSilence"))
            && turn.IncompleteSilence < turn.CompleteSilence)
            yield return $"{path}.Turn.IncompleteSilence must be at least Turn.CompleteSilence.";
    }
}

/// <summary>How the caller answers a permission request on a call.</summary>
[JsonConverter(typeof(VoiceApprovalsJsonConverter))]
public enum VoiceApprovals
{
    /// <summary>The caller is not asked; the request waits for another client, such as an operator.</summary>
    Off = 0,

    /// <summary>The caller answers by saying yes or no, or a choice's name.</summary>
    Speech = 1,

    /// <summary>The caller answers by speech, or on a phone line by pressing a choice's number.</summary>
    SpeechOrDtmf = 2
}

/// <summary>When replies are spoken in runs that are not calls.</summary>
[JsonConverter(typeof(ReadAloudModeJsonConverter))]
public enum ReadAloudMode
{
    /// <summary>Text only.</summary>
    Off = 0,

    /// <summary>
    /// The final answer is synthesized with the agent's text-to-speech client and attached as audio: stored in the
    /// session's content store and announced by a durable <c>SpeechOutputArtifactCapturedEvent</c> naming the message and
    /// the content id. The message itself keeps only its text, so the model never reads the audio back. Needs the voice
    /// package (<c>AddVoice</c>).
    /// </summary>
    Always = 1,

    /// <summary>As <see cref="Always"/>, only when the input the run answers contained audio, such as a voice note.</summary>
    WhenInputWasAudio = 2
}

/// <summary>How reply text is cut for text-to-speech.</summary>
[JsonConverter(typeof(VoiceTextChunkingJsonConverter))]
public enum VoiceTextChunking
{
    /// <summary>Whole sentences: the most natural speech.</summary>
    Sentence = 0,

    /// <summary>Phrases, cut at commas and similar marks too: speech starts sooner.</summary>
    Phrase = 1
}

/// <summary>When the agent's live transcript on a call gets its text (like LiveKit's <c>sync_transcription</c>).</summary>
[JsonConverter(typeof(VoiceTranscriptTimingJsonConverter))]
public enum VoiceTranscriptTiming
{
    /// <summary>As the text's audio plays: the transcript shows what the caller has heard.</summary>
    Spoken = 0,

    /// <summary>As the model writes it, ahead of the speech.</summary>
    Generated = 1
}

/// <summary>Who decides where the caller's speech is cut into final transcripts on a call.</summary>
[JsonConverter(typeof(VoiceTranscriptCommitsJsonConverter))]
public enum VoiceTranscriptCommits
{
    /// <summary>The call's voice activity detection commits the speech at each end of speech.</summary>
    Local = 0,

    /// <summary>The speech-to-text provider's own turn detection commits it.</summary>
    Provider = 1
}

/// <summary>How the caller interrupts the agent while it speaks (barge-in).</summary>
[AgentConfig]
[JsonConverter(typeof(SettingsJsonConverter<VoiceBargeInSettings>))]
public sealed partial record VoiceBargeInSettings
{
    /// <summary>Whether caller speech stops the agent's speech and its running turn. Default: true.</summary>
    [RunConfig(Combine.Replace)] public partial bool Enabled { get; init; } = true;

    /// <summary>
    /// How long the caller must speak over the agent to interrupt it. Shorter sounds (a cough, an "mm-hm") do not.
    /// Default: 300 ms.
    /// </summary>
    [RunConfig(Combine.Replace)] public partial TimeSpan MinSpeech { get; init; } = TimeSpan.FromMilliseconds(300);

    /// <summary>
    /// How many transcribed words (interim ones count) the caller must also say over the agent to interrupt it.
    /// 0 interrupts on <see cref="MinSpeech"/> alone. Default: 0.
    /// </summary>
    [RunConfig(Combine.Replace)] public partial int MinWords { get; init; }

    /// <summary>
    /// Whether barge-in first pauses the agent's speech instead of stopping it, and resumes it when the caller
    /// goes quiet for <see cref="FalseInterruptionTimeout"/> without a turn being sent (a cough, a noise, a word
    /// said to someone else). When false, barge-in stops the speech and its running turn at once. Default: true.
    /// </summary>
    [RunConfig(Combine.Replace)] public partial bool ResumeAfterFalseInterruption { get; init; } = true;

    /// <summary>
    /// The quiet after a paused interruption at which the agent's speech resumes, when no caller turn was sent.
    /// Applies when <see cref="ResumeAfterFalseInterruption"/> is true. Default: 2 s.
    /// </summary>
    [RunConfig(Combine.Replace)] public partial TimeSpan FalseInterruptionTimeout { get; init; } = TimeSpan.FromSeconds(2);
}

/// <summary>When the caller's turn is over and is sent to the agent (end of turn).</summary>
/// <remarks>
/// The silences are starting values: the end-of-turn detector or the transcript says whether the caller sounds done,
/// and the matching silence decides. With no detector configured, <see cref="IncompleteSilence"/> alone ends a turn.
/// </remarks>
[AgentConfig]
[JsonConverter(typeof(SettingsJsonConverter<VoiceTurnSettings>))]
public sealed partial record VoiceTurnSettings
{
    /// <summary>The silence after which a turn that sounds complete is sent. Default: 300 ms.</summary>
    [RunConfig(Combine.Replace)] public partial TimeSpan CompleteSilence { get; init; } = TimeSpan.FromMilliseconds(300);

    /// <summary>
    /// The silence after which a turn that sounds unfinished is sent anyway. A turn whose transcript ends with a
    /// hesitation ("um", "uh") waits twice this. Default: 1.5 s.
    /// </summary>
    [RunConfig(Combine.Replace)] public partial TimeSpan IncompleteSilence { get; init; } = TimeSpan.FromMilliseconds(1500);

    /// <summary>
    /// The end-of-turn probability, from 0 to 1, at or above which a turn sounds complete. Default: 0.5.
    /// </summary>
    [RunConfig(Combine.Replace)] public partial double CompleteThreshold { get; init; } = 0.5;

    /// <summary>
    /// How long, from the moment the caller stopped speaking, a turn that is otherwise over waits for the final
    /// transcript. A final transcript that arrives sooner sends the turn at once; when the wait runs out, the latest
    /// interim transcript is sent. With no transcript of the latest speech by then, the first final that arrives sends
    /// the turn, and an interim that arrives first waits up to this long again for its final. A final transcript that
    /// arrives after its turn was sent is dropped. Default: 1 s.
    /// </summary>
    [RunConfig(Combine.Replace)] public partial TimeSpan TranscriptWait { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Who decides where the caller's speech is cut into final transcripts. <see cref="VoiceTranscriptCommits.Local"/>
    /// (the default): the call's voice activity detection, at each end of speech. <see cref="VoiceTranscriptCommits.Provider"/>:
    /// the speech-to-text provider's own turn detection, tuned in the provider's options under
    /// <c>Clients.SpeechToText</c>; a provider or model that cannot fails the call's transcription. Calls on a realtime
    /// model ignore it.
    /// </summary>
    [RunConfig(Combine.Replace)] public partial VoiceTranscriptCommits Commits { get; init; } = VoiceTranscriptCommits.Local;

    /// <summary>
    /// How long a commit waits for its final transcript before it is let go (and logged), so a final that never arrives
    /// does not hold the transcription. The turn does not wait this long: it waits at most <see cref="TranscriptWait"/>.
    /// Must be positive. Default: 5 s.
    /// </summary>
    [RunConfig(Combine.Replace)] public partial TimeSpan CommitTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Whether short acknowledgements said while the agent speaks ("mm-hm", "right") are ignored: they neither
    /// interrupt nor start a turn. A turn of nothing but hesitation ("um", "uh") is not sent either, whether or not the
    /// agent speaks. Default: true.
    /// </summary>
    [RunConfig(Combine.Replace)] public partial bool IgnoreBackchannels { get; init; } = true;

    /// <summary>
    /// Preemptive replies: the reply starts while the caller's turn may not be over yet, from the text transcribed so
    /// far, and is used only if the turn ends with that text.
    /// </summary>
    public partial VoicePreemptiveSettings Preemptive { get; init; } = new();
}

/// <summary>
/// Preemptive replies on a call (decision D20 (b)): when the speech-to-text commits the caller's words before the end of
/// the turn is confirmed, the agent's reply to them starts at once, unspoken and unrecorded. When the turn ends with the
/// same words, and the conversation, instructions and tools are still what the reply started from, the turn uses it and
/// what it has already generated is spoken at once; otherwise it is dropped and the turn runs as usual.
/// </summary>
/// <remarks>
/// <para>
/// A preemptive reply runs only the model's first response, and holds it: no tool runs and no approval is asked until the
/// turn adopts it, and a dropped one leaves nothing in the conversation, its events or its usage records. More words from
/// the caller drop it, and the next commit starts another. The caller's words are compared ignoring case, punctuation
/// and spacing, since speech-to-text formats a committed transcript differently from an interim one; history keeps the
/// turn's final words. It costs a model call each time it is dropped.
/// </para>
/// <para>Calls on a realtime model ignore it.</para>
/// </remarks>
[AgentConfig]
[JsonConverter(typeof(SettingsJsonConverter<VoicePreemptiveSettings>))]
public sealed partial record VoicePreemptiveSettings
{
    /// <summary>Whether replies start before the end of the caller's turn is confirmed. Default: true.</summary>
    [RunConfig(Combine.Replace)] public partial bool Enabled { get; init; } = true;

    /// <summary>How many preemptive replies one caller turn may start. Must be at least 1. Default: 3.</summary>
    [RunConfig(Combine.Replace)] public partial int MaxAttempts { get; init; } = 3;

    /// <summary>
    /// The longest the caller may have spoken in the turn for a preemptive reply to start: longer turns change more and
    /// are not answered early. Must be positive. Default: 10 s.
    /// </summary>
    [RunConfig(Combine.Replace)] public partial TimeSpan MaxSpeechDuration { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How long a preemptive reply is held for its turn: one the turn has not adopted (or dropped) by then is withdrawn,
    /// as pipecat's speculation timeout. Must be positive. Default: 5 s.
    /// </summary>
    [RunConfig(Combine.Replace)] public partial TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(5);
}

/// <summary>How reply text is cut for text-to-speech.</summary>
[AgentConfig]
[JsonConverter(typeof(SettingsJsonConverter<VoiceOutputSettings>))]
public sealed partial record VoiceOutputSettings
{
    /// <summary>
    /// Where reply text is cut. Each piece is released for speech at its end mark, with no minimum length and without
    /// waiting for the next sentence, so the first audio starts after the first sentence. Default:
    /// <see cref="VoiceTextChunking.Sentence"/>.
    /// </summary>
    [RunConfig(Combine.Replace)] public partial VoiceTextChunking Chunking { get; init; } = VoiceTextChunking.Sentence;

    /// <summary>
    /// When the call's live transcript of the agent (<c>SpeechOutputProgressEvent</c>) gets its text.
    /// <see cref="VoiceTranscriptTiming.Spoken"/> (the default): as its audio plays, word by word, so the text shown is the
    /// text heard. <see cref="VoiceTranscriptTiming.Generated"/>: as the model writes it. The same events either way; a cut
    /// reply's <c>SpeechOutputInterruptedEvent</c> carries the text heard in both.
    /// </summary>
    [RunConfig(Combine.Replace)] public partial VoiceTranscriptTiming TranscriptTiming { get; init; } = VoiceTranscriptTiming.Spoken;

    /// <summary>The most characters in one piece; a longer sentence is cut at a phrase. Default: 360.</summary>
    [RunConfig(Combine.Replace)] public partial int MaxChunkCharacters { get; init; } = 360;

    /// <summary>
    /// Whether markdown, code blocks, tables and emoji are removed and links shortened before speaking. Default: true.
    /// </summary>
    [RunConfig(Combine.Replace)] public partial bool StripMarkdown { get; init; } = true;
}

/// <summary>What of a call is kept beyond its transcript, which is always the conversation's messages.</summary>
[AgentConfig]
[JsonConverter(typeof(SettingsJsonConverter<VoiceRecordingSettings>))]
public sealed partial record VoiceRecordingSettings
{
    /// <summary>
    /// Whether the call's audio is recorded: a stereo 16 kHz WAV, the caller on the left and the agent on the right,
    /// stored in the session's content store when the call ends. Default: false.
    /// </summary>
    [RunConfig(Combine.Replace)] public partial bool CallAudio { get; init; }

    /// <summary>
    /// Whether the audio of each reply spoken on a call is stored in the session's content store as a WAV, trimmed to
    /// what the caller heard, when its playback ends. Read-aloud audio is always stored. Default: false.
    /// </summary>
    [RunConfig(Combine.Replace)] public partial bool ReplyAudio { get; init; }
}

/// <summary>
/// What a run does with an audio file in a user message: a voice note, an MP3 or WAV upload (not a call).
/// </summary>
/// <remarks>
/// A chat model is assumed not to hear audio, so by default it is given a transcript. For a chat model that takes audio
/// input (for example <c>gpt-4o-audio-preview</c>, Gemini or Voxtral), set <see cref="UploadedAudioHandling.SendToModel"/>.
/// A run on a realtime model (<see cref="AgentModelTransportMode.Realtime"/>) is always given the file, because the
/// realtime model hears audio, and these settings do not apply to it.
/// </remarks>
[AgentConfig]
[JsonConverter(typeof(SettingsJsonConverter<VoiceUploadsSettings>))]
public sealed partial record VoiceUploadsSettings
{
    /// <summary>How the file is handled. Default: <see cref="UploadedAudioHandling.Transcribe"/>.</summary>
    [RunConfig(Combine.Replace)] public partial UploadedAudioHandling Handling { get; init; } = UploadedAudioHandling.Transcribe;
}

/// <summary>What a run on a chat model does with an audio file in a user message (<see cref="VoiceUploadsSettings.Handling"/>).</summary>
[JsonConverter(typeof(UploadedAudioHandlingJsonConverter))]
public enum UploadedAudioHandling
{
    /// <summary>
    /// The model gets a transcript made with the agent's speech-to-text client
    /// (<see cref="AgentClientsConfig.SpeechToText"/>). With no speech-to-text client the run is refused with a clear error.
    /// </summary>
    Transcribe = 0,

    /// <summary>The model gets a note that an audio file was sent (its name, type and size), not the file or a transcript.</summary>
    ReferenceOnly = 1,

    /// <summary>A user message with an audio file is refused: the run fails before the model is called.</summary>
    Reject = 2,

    /// <summary>
    /// The model gets the file itself, for a chat model that takes audio input. Nothing checks that it does: a model
    /// that does not take audio fails with the provider's error. No speech-to-text client is needed.
    /// </summary>
    SendToModel = 3
}

/// <summary>Reads and writes <see cref="UploadedAudioHandling"/> as its camel-case name and refuses numbers.</summary>
public sealed class UploadedAudioHandlingJsonConverter : JsonStringEnumConverter<UploadedAudioHandling>
{
    /// <summary>Creates the converter.</summary>
    public UploadedAudioHandlingJsonConverter() : base(JsonNamingPolicy.CamelCase, allowIntegerValues: false) { }
}

/// <summary>Reads and writes <see cref="VoiceApprovals"/> as its camel-case name and refuses numbers.</summary>
public sealed class VoiceApprovalsJsonConverter : JsonStringEnumConverter<VoiceApprovals>
{
    /// <summary>Creates the closed string converter.</summary>
    public VoiceApprovalsJsonConverter() : base(JsonNamingPolicy.CamelCase, allowIntegerValues: false) { }
}

/// <summary>Reads and writes <see cref="ReadAloudMode"/> as its camel-case name and refuses numbers.</summary>
public sealed class ReadAloudModeJsonConverter : JsonStringEnumConverter<ReadAloudMode>
{
    /// <summary>Creates the closed string converter.</summary>
    public ReadAloudModeJsonConverter() : base(JsonNamingPolicy.CamelCase, allowIntegerValues: false) { }
}

/// <summary>Reads and writes <see cref="VoiceTextChunking"/> as its camel-case name and refuses numbers.</summary>
public sealed class VoiceTextChunkingJsonConverter : JsonStringEnumConverter<VoiceTextChunking>
{
    /// <summary>Creates the closed string converter.</summary>
    public VoiceTextChunkingJsonConverter() : base(JsonNamingPolicy.CamelCase, allowIntegerValues: false) { }
}

/// <summary>Reads and writes <see cref="VoiceTranscriptTiming"/> as its camel-case name and refuses numbers.</summary>
public sealed class VoiceTranscriptTimingJsonConverter : JsonStringEnumConverter<VoiceTranscriptTiming>
{
    /// <summary>Creates the closed string converter.</summary>
    public VoiceTranscriptTimingJsonConverter() : base(JsonNamingPolicy.CamelCase, allowIntegerValues: false) { }
}

/// <summary>Reads and writes <see cref="VoiceTranscriptCommits"/> as its camel-case name and refuses numbers.</summary>
public sealed class VoiceTranscriptCommitsJsonConverter : JsonStringEnumConverter<VoiceTranscriptCommits>
{
    /// <summary>Creates the closed string converter.</summary>
    public VoiceTranscriptCommitsJsonConverter() : base(JsonNamingPolicy.CamelCase, allowIntegerValues: false) { }
}
