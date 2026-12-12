using DawVcs.Domain.Remotes;
using DawVcs.Infrastructure.Remotes.Ssh;

using FluentAssertions;

using Xunit;

namespace DawVcs.Infrastructure.Tests.Remotes;

public sealed class HostingProtocolV2Tests
{
    private static WireCapabilities Offer => WireCapabilities.Advertise(new ServeConfiguration(),
        new HostedRepository { AllowPush = true });

    [Fact]
    public void Fallback_RequiresPlainLegacyIncompatibility()
    {
        var rejection = new WireResponse { Error = "incompatible" };
        SshRemoteTransport.IsLegacyRejection(rejection).Should().BeTrue();
        SshRemoteTransport.IsLegacyRejection(rejection with { Error = "denied" }).Should().BeFalse();
        SshRemoteTransport.IsLegacyRejection(rejection with { Version = 2 }).Should().BeFalse();
        SshRemoteTransport.IsLegacyRejection(rejection with { Capabilities = Offer }).Should().BeFalse();
        SshRemoteTransport.IsLegacyRejection(rejection with { Configuration = "unexpected" }).Should().BeFalse();
    }

    [Fact]
    public void Negotiation_RejectsInvalidOffers()
    {
        foreach (var offer in new[]
        {
            Offer with { Versions = [1, 3] }, Offer with { Versions = [2, 2] },
            Offer with { MaxRequests = 0 }, Offer with { SessionTimeoutSeconds = -1 },
            Offer with { MaxTransferBytes = 0 }, Offer with { MaxObjectBytes = RemoteWire.MaxObjectBytes + 1 },
            Offer with { Features = [""] }, Offer with { Features = null! }
        })
            Assert.Throws<IncompatibleRemoteRepositoryException>(() => offer.Negotiate());

        Assert.Throws<PushRejectedException>(() => (Offer with { Read = false }).Negotiate());
    }

    [Fact]
    public void UnknownFeatures_DoNotEnableValidationOrBlockReads()
    {
        var offer = Offer with { Features = ["future", "Validate"] };
        var budget = new SessionBudget(offer.Negotiate());
        budget.CheckRequest(new WireRequest { Operation = "refs" });
        Assert.Throws<IncompatibleRemoteRepositoryException>(() =>
            budget.CheckRequest(new WireRequest { Operation = "validate" })).Message.Should().Contain("validate");
    }

    [Fact]
    public void Budget_CountsHelloAndCumulativeBodies()
    {
        var budget = new SessionBudget((Offer with { MaxRequests = 2, MaxTransferBytes = 60 }).Negotiate());
        budget.CheckRequest(new WireRequest { Operation = "get" });
        Assert.Throws<RemoteException>(() => budget.CheckRequest(new WireRequest { Operation = "refs" }));
        budget.Charge(56);
        budget.Charge(4);
        Assert.Throws<RemoteException>(() => budget.Charge(1));
    }
}
