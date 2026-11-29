#nullable enable

namespace HPD.Media.Sip.Tests.Dialogs;

/// <summary>Dialog IDs (RFC 3261 section 12) and the identifiers the dialog layer generates (design section 7.1).</summary>
public sealed class SipDialogIdTests
{
    [Fact]
    public void Uac_and_uas_compute_mirrored_ids()
    {
        // RFC 3261 section 12: for a UAC the local tag is the From tag and the remote tag the To tag; a UAS swaps them.
        SipRequest bye = DialogMessages.IncomingInDialog("BYE", 2, localTag: "bob-tag", remoteTag: "alice-tag");

        SipDialogId uas = SipDialogId.ForUasMessage(bye);
        SipDialogId uac = SipDialogId.ForUacMessage(bye);

        Assert.Equal(new SipDialogId(DialogMessages.CallId, "bob-tag", "alice-tag"), uas);
        Assert.Equal(new SipDialogId(DialogMessages.CallId, "alice-tag", "bob-tag"), uac);
    }

    [Fact]
    public void Tags_compare_without_case_and_call_id_with_case()
    {
        // RFC 3261 section 7.3.1 (parameter values case-insensitive) and 8.1.1.4 (Call-ID compared byte by byte).
        var id = new SipDialogId("abc@host", "TagA", "TagB");

        Assert.Equal(id, new SipDialogId("abc@host", "taga", "TAGB"));
        Assert.Equal(id.GetHashCode(), new SipDialogId("abc@host", "taga", "TAGB").GetHashCode());
        Assert.NotEqual(id, new SipDialogId("ABC@host", "TagA", "TagB"));
        Assert.NotEqual(id, new SipDialogId("abc@host", "TagA", null));
    }

    [Fact]
    public void Missing_tags_give_no_id_or_a_null_remote_tag()
    {
        SipRequest invite = DialogMessages.IncomingInvite();

        Assert.False(SipDialogId.TryForUasMessage(invite, out _));
        Assert.Throws<ArgumentException>(() => SipDialogId.ForUasMessage(invite));

        // A UAC computing the ID of a response without a To tag (RFC 2543 peer): the remote tag is null (RFC 3261 section 12.1.2).
        SipRequest outgoing = DialogMessages.OutgoingInvite();
        SipResponse untagged = DialogMessages.IncomingResponse(outgoing, 200, toTag: null);
        Assert.True(SipDialogId.TryForUacMessage(untagged, out SipDialogId id));
        Assert.Null(id.RemoteTag);
    }

    [Fact]
    public void Generated_tags_call_ids_and_cseqs_follow_design_7_1()
    {
        var tags = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < 1000; i++)
        {
            string tag = SipDialogId.CreateTag();
            Assert.Equal(16, tag.Length);
            Assert.All(tag, c => Assert.True(char.IsAsciiHexDigitLower(c) || char.IsAsciiDigit(c)));
            Assert.True(tags.Add(tag));

            uint cseq = SipDialogId.CreateInitialCSeq();
            Assert.InRange(cseq, 1u, (uint)int.MaxValue);
        }

        string callId = SipDialogId.CreateCallId("pbx.example.com");
        Assert.Matches("^[0-9a-f]{32}@pbx\\.example\\.com$", callId);
        Assert.Matches("^[0-9a-f]{32}$", SipDialogId.CreateCallId(null));
    }

    [Fact]
    public async Task Pjsip_issue_5100_zero_hash_tag_is_found_again()
    {
        // pjsip dlg_core_test.c:27-91 (issue 5100): a dialog registered under a local tag whose hash is zero must be found
        // again by incoming traffic. The tag is the bug report's; lookups use other letter cases too (tags compare without
        // case, RFC 3261 section 7.3.1), and a different tag must not match.
        const string zeroHashTag = "d48600d9-514b-4655-a606-43a65dc1f54b";
        var transactions = new FakeTransactionLayer();
        await using var layer = new SipDialogLayer(transactions);
        var handler = new RecordingDialogHandler();
        SipRequest invite = DialogMessages.IncomingInvite();
        var server = new FakeServerTransaction(invite, toTag: zeroHashTag);
        SipResponse ok = server.CreateResponse(200);
        ok.Headers.Add(SipHeaderNames.Contact, "<sip:bob@192.0.2.4>");
        Assert.True(layer.TryCreateUasDialog(server, ok, handler, null, out SipDialog? dialog, out _));

        Assert.Same(dialog, layer.FindDialog(new SipDialogId(DialogMessages.CallId, zeroHashTag, "1928301774")));
        Assert.Same(dialog, layer.FindDialog(new SipDialogId(DialogMessages.CallId, zeroHashTag.ToUpperInvariant(), "1928301774")));
        Assert.Null(layer.FindDialog(new SipDialogId(DialogMessages.CallId, "abc123", "1928301774")));

        var bye = new FakeServerTransaction(DialogMessages.IncomingInDialog("BYE", 314160, localTag: zeroHashTag.ToUpperInvariant()));
        Assert.True(layer.TryHandleRequest(bye));
        Assert.Equal(200, (await bye.WaitFinalAsync()).StatusCode);
        Assert.Single(handler.Requests);
    }
}
