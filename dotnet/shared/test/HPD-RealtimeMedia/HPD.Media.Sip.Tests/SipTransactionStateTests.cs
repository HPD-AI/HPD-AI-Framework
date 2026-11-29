#nullable enable

namespace HPD.Media.Sip.Tests;

public sealed class SipTransactionStateTests
{
    [Fact]
    public void ClientTransactionStates_CoverRfc3261AndRfc6026()
    {
        Assert.Equal(
            [
                SipClientTransactionState.Calling,
                SipClientTransactionState.Trying,
                SipClientTransactionState.Proceeding,
                SipClientTransactionState.Accepted,
                SipClientTransactionState.Completed,
                SipClientTransactionState.Terminated
            ],
            Enum.GetValues<SipClientTransactionState>());
    }

    [Fact]
    public void ServerTransactionStates_CoverRfc3261AndRfc6026()
    {
        Assert.Equal(
            [
                SipServerTransactionState.Trying,
                SipServerTransactionState.Proceeding,
                SipServerTransactionState.Accepted,
                SipServerTransactionState.Completed,
                SipServerTransactionState.Confirmed,
                SipServerTransactionState.Terminated
            ],
            Enum.GetValues<SipServerTransactionState>());
    }

    [Fact]
    public void ClientTransactionFailure_NoneIsTheDefault()
    {
        Assert.Equal(SipClientTransactionFailure.None, default(SipClientTransactionFailure));
        Assert.Equal(
            [SipTransportProtocol.Udp, SipTransportProtocol.Tcp, SipTransportProtocol.Tls],
            Enum.GetValues<SipTransportProtocol>());
    }
}
