#pragma warning disable MEAI001
using System.ClientModel;
using System.ClientModel.Primitives;
using System.Net;
using System.Text.Json;
using System.Threading.Channels;
using HPD.Agent.Providers.Audio.OpenAI;
using HPD.Agent.Voice.Providers;
using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Audio;

namespace HPD.Agent.Voice.Tests.Providers;

/// <summary>
/// OpenAI text to speech streams: <c>/v1/audio/speech</c> sends its body in chunks, so a call can play the first audio
/// before the whole piece is synthesized (the first real call waited for whole synthesis of each piece).
/// </summary>
public sealed class OpenAITextToSpeechStreamingTests
{
    [Fact]
    public async Task StreamingAudio_GivesEachChunkAsItArrives_NotAfterTheWholeBody()
    {
        var body = new ChunkedBody();
        var handler = new SpeechHandler(body);
        using var client = Create(handler);

        await using var updates = client.GetStreamingAudioAsync("Hello there.", new TextToSpeechOptions { AudioFormat = "pcm" })
            .GetAsyncEnumerator();
        var first = updates.MoveNextAsync().AsTask();
        body.Write([1, 2, 3, 4]);
        Assert.True(await first.WaitAsync(TimeSpan.FromSeconds(10)));
        var data = Assert.IsType<DataContent>(Assert.Single(updates.Current.Contents));
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, data.Data.ToArray());
        Assert.Equal("audio/pcm", data.MediaType);
        Assert.Equal(TextToSpeechResponseUpdateKind.AudioUpdating, updates.Current.Kind);

        body.Write([5, 6]);
        Assert.True(await updates.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(new byte[] { 5, 6 }, Assert.IsType<DataContent>(Assert.Single(updates.Current.Contents)).Data.ToArray());
        body.Complete();
        Assert.False(await updates.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)));

        using var request = JsonDocument.Parse(handler.RequestBody!);
        Assert.Equal("tts-1", request.RootElement.GetProperty("model").GetString());
        Assert.Equal("Hello there.", request.RootElement.GetProperty("input").GetString());
        Assert.Equal("nova", request.RootElement.GetProperty("voice").GetString());
        Assert.Equal("pcm", request.RootElement.GetProperty("response_format").GetString());
        Assert.False(request.RootElement.TryGetProperty("stream_format", out _)); // sse is refused by tts-1
        Assert.EndsWith("/audio/speech", handler.RequestUri!.AbsolutePath, StringComparison.Ordinal);
    }

    [Fact]
    public void Profile_SaysItStreamsCompletedText_InPcm()
    {
        using var client = Create(new SpeechHandler(new ChunkedBody()));
        var profile = Assert.IsType<TextToSpeechCapabilityProfile>(client.GetService(typeof(TextToSpeechCapabilityProfile)));

        Assert.True(profile.SupportsCompletedTextAudioStreaming);
        Assert.Equal(["pcm"], profile.PreferredStreamingFormats);
    }

    [Fact]
    public async Task StreamingAudio_AnErrorStatus_Throws()
    {
        var handler = new SpeechHandler(new ChunkedBody(), HttpStatusCode.BadRequest);
        using var client = Create(handler);

        await Assert.ThrowsAsync<ClientResultException>(async () =>
        {
            await foreach (var _ in client.GetStreamingAudioAsync("Hello.", new TextToSpeechOptions { AudioFormat = "pcm" }))
            {
            }
        });
    }

    private static OpenAITextToSpeechClient Create(HttpMessageHandler handler)
    {
        var options = new OpenAIClientOptions
        {
            Endpoint = new Uri("https://example.test/v1"),
            Transport = new HttpClientPipelineTransport(new HttpClient(handler)),
            RetryPolicy = new ClientRetryPolicy(maxRetries: 0)
        };
        return new OpenAITextToSpeechClient(new AudioClient("tts-1", new ApiKeyCredential("test-key"), options), "tts-1", "nova", "pcm");
    }

    private sealed class SpeechHandler(ChunkedBody body, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        public string? RequestBody { get; private set; }

        public Uri? RequestUri { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestUri = request.RequestUri;
            RequestBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            if (status != HttpStatusCode.OK)
                return new HttpResponseMessage(status) { Content = new StringContent("{\"error\":{\"message\":\"bad\"}}") };
            var content = new StreamContent(body);
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("audio/pcm");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        }
    }

    /// <summary>A response body the test writes chunk by chunk; reads wait for the next chunk.</summary>
    private sealed class ChunkedBody : Stream
    {
        private readonly Channel<byte[]> _chunks = Channel.CreateUnbounded<byte[]>();
        private byte[] _current = [];
        private int _offset;

        public void Write(byte[] chunk) => _chunks.Writer.TryWrite(chunk);

        public void Complete() => _chunks.Writer.TryComplete();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            while (_offset >= _current.Length)
            {
                if (!await _chunks.Reader.WaitToReadAsync(cancellationToken))
                    return 0;
                if (_chunks.Reader.TryRead(out var next))
                {
                    _current = next;
                    _offset = 0;
                }
            }
            var count = Math.Min(buffer.Length, _current.Length - _offset);
            _current.AsMemory(_offset, count).CopyTo(buffer);
            _offset += count;
            return count;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer, offset, count).GetAwaiter().GetResult();

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
