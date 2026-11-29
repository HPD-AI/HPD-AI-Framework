using System.Diagnostics;
using static HPD.Media.Sip.Tests.Messages.SipMessageTestSupport;

namespace HPD.Media.Sip.Tests.Messages;

/// <summary>
/// A deterministic mutation fuzzer over the torture corpus (design 13.1): no exception escapes parsing, typed access throws
/// only its documented exceptions, nothing hangs, and one parse never allocates more than the message size limit.
/// </summary>
public sealed class SipMessageFuzzTests
{
    private static readonly byte[] Specials = "\r\n \t:;,<>\"%[]@=?&\\/*0z9"u8.ToArray();

    [Fact]
    public void MutatedMessagesNeverThrowOrHang() => Run(iterations: 30_000, seed: 4475);

    /// <summary>The nightly run: 10^6 iterations; enabled with HPD_SIP_FUZZ=1 (Release recommended).</summary>
    [Fact]
    [Trait("Category", "Nightly")]
    public void NightlyMillionIterations()
    {
        if (Environment.GetEnvironmentVariable("HPD_SIP_FUZZ") != "1")
        {
            return;
        }

        Run(iterations: 1_000_000, seed: 5118);
    }

    private static void Run(int iterations, int seed)
    {
        byte[][] corpus = Rfc4475Names.Select(Rfc4475).Concat(Rfc5118Names.Select(Rfc5118)).Append(TypicalInvite).ToArray();
        var random = new Random(seed);
        var slowest = TimeSpan.Zero;
        long largestAllocation = 0;
        for (int i = 0; i < iterations; i++)
        {
            byte[] input = Mutate(corpus[random.Next(corpus.Length)], random);
            SipParseMode mode = (i & 1) == 0 ? SipParseMode.Datagram : SipParseMode.Stream;
            long before = GC.GetAllocatedBytesForCurrentThread();
            long started = Stopwatch.GetTimestamp();
            SipParseResult result;
            try
            {
                result = SipMessageParser.Parse(input, mode);
            }
            catch (Exception exception)
            {
                Assert.Fail($"Iteration {i} ({mode}) threw {exception}\nInput: {Convert.ToBase64String(input)}");
                return;
            }

            TimeSpan elapsed = Stopwatch.GetElapsedTime(started);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            slowest = elapsed > slowest ? elapsed : slowest;
            largestAllocation = Math.Max(largestAllocation, allocated);
            Assert.True(elapsed < TimeSpan.FromSeconds(1), $"Iteration {i} took {elapsed}.");
            Assert.True(allocated <= SipParserLimits.Default.MaxMessageBytes, $"Iteration {i} allocated {allocated} bytes.\nInput: {Convert.ToBase64String(input)}");

            if (result.Status == SipParseStatus.Success)
            {
                Exercise(result.Message!, i, input);
            }
            else if (result.Status == SipParseStatus.Error && result.Error!.CanRespond)
            {
                _ = result.Error.CreateResponse("fuzz.example.com").ToString();
            }

            Assert.InRange(result.BytesConsumed, 0, int.MaxValue);
        }

        Assert.True(slowest < TimeSpan.FromSeconds(1));
    }

    private static void Exercise(SipMessage message, int iteration, byte[] input)
    {
        try
        {
            _ = message.Via.Count;
            _ = message.From.Tag;
            _ = message.To.Uri.ToString();
            _ = message.CallId;
            _ = message.CSeq;
            _ = message.ContentType;
            _ = message.GetBody();
            if (message is SipRequest request)
            {
                _ = request.RequestUri.ToString();
                _ = request.MaxForwards;
            }
            else
            {
                _ = ((SipResponse)message).ReasonPhrase;
            }

            foreach (SipHeader header in message.Headers)
            {
                _ = header.Value.Length;
            }

            TryTyped(() => message.Contact);
            TryTyped(() => message.Route);
            TryTyped(() => message.RecordRoute);
            message.Headers.TryGet(SipHeaderFields.SessionExpires, out _);
            message.Headers.TryGet(SipHeaderFields.Warning, out _);
            message.Headers.TryGet(SipHeaderFields.RetryAfter, out _);
            message.Headers.TryGet(SipHeaderFields.Date, out _);
            message.Headers.TryGet(SipHeaderFields.Accept, out _);
            if (message.GetBody() is { } body)
            {
                SipMultipart.TryGetSessionDescription(body, out _);
            }

            byte[] written = SipMessageWriter.ToArray(message);
            SipParseResult reparsed = SipMessageParser.Parse(written, SipParseMode.Stream);
            Assert.NotEqual(SipParseStatus.Incomplete, reparsed.Status);
            message.Clone();
        }
        catch (Exception exception) when (exception is not Xunit.Sdk.XunitException)
        {
            Assert.Fail($"Iteration {iteration}: typed access threw {exception}\nInput: {Convert.ToBase64String(input)}");
        }
    }

    private static void TryTyped(Func<object> read)
    {
        try
        {
            _ = read();
        }
        catch (FormatException)
        {
            // Documented: a malformed on-demand header reports itself when read.
        }
    }

    private static byte[] Mutate(byte[] source, Random random)
    {
        var bytes = new List<byte>(source);
        int operations = 1 + random.Next(4);
        for (int op = 0; op < operations && bytes.Count > 0; op++)
        {
            int position = random.Next(bytes.Count);
            switch (random.Next(8))
            {
                case 0:
                    bytes[position] = (byte)random.Next(256);
                    break;
                case 1:
                    bytes.Insert(position, Specials[random.Next(Specials.Length)]);
                    break;
                case 2:
                    bytes.RemoveRange(position, Math.Min(bytes.Count - position, 1 + random.Next(16)));
                    break;
                case 3:
                {
                    int length = Math.Min(bytes.Count - position, 1 + random.Next(64));
                    bytes.InsertRange(random.Next(bytes.Count), bytes.GetRange(position, length));
                    break;
                }

                case 4:
                    bytes.RemoveRange(position, bytes.Count - position);
                    break;
                case 5:
                    bytes.InsertRange(position, "\r\n "u8.ToArray());
                    break;
                case 6:
                    bytes[position] = Specials[random.Next(Specials.Length)];
                    break;
                default:
                    bytes.InsertRange(position, System.Text.Encoding.ASCII.GetBytes(random.Next(3) switch
                    {
                        0 => "99999999999999999999",
                        1 => "Content-Length: 7\r\n",
                        _ => ";;,,\"\\"
                    }));
                    break;
            }
        }

        return bytes.ToArray();
    }
}
