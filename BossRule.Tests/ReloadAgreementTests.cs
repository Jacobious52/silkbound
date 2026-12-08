using Xunit;

namespace BossRule.Tests;

public class ReloadAgreementTests {
    private readonly ReloadAgreement _server = new();
    private readonly ushort[] _roster = [12, 42];
    private readonly string _a = new('A', 64), _b = new('B', 64);
    private int Round => _server.View.Round;

    public ReloadAgreementTests() => _server.Poll(12, _roster, 0, ReloadVote.Poll, "", 0);
    private ReloadView Send(ushort id, ReloadVote vote, string hash, double now = 1) =>
        _server.Poll(id, _roster, Round, vote, hash, now);

    private void ApplyBoth(string hash) {
        Assert.Equal(ReloadPhase.Voting, Send(12, ReloadVote.Ready, hash).Phase);
        Assert.Equal(ReloadPhase.Voting, Send(12, ReloadVote.Ready, hash).Phase);
        Assert.Equal(ReloadPhase.Applying, Send(42, ReloadVote.Ready, hash).Phase);
    }

    [Fact]
    public void Host_and_guest_each_approve_and_ack_the_same_revision() {
        ApplyBoth(_a);
        Assert.Equal(ReloadAgreement.BuiltIn, Send(42, ReloadVote.Applied, _a).Stable);
        Assert.Equal(_a, Send(12, ReloadVote.Applied, _a).Stable);
        ApplyBoth(ReloadAgreement.BuiltIn);
        Send(12, ReloadVote.Applied, ReloadAgreement.BuiltIn);
        Assert.Equal(ReloadAgreement.BuiltIn, Send(42, ReloadVote.Applied, ReloadAgreement.BuiltIn).Stable);
    }

    [Fact]
    public void Failed_replacement_retains_prior_agreement_and_old_votes_expire() {
        ApplyBoth(_a);
        Send(12, ReloadVote.Applied, _a);
        Send(42, ReloadVote.Applied, _a);
        ApplyBoth(_b);
        var old = Round;
        Send(42, ReloadVote.Applied, _b);
        Assert.Equal(_a, Send(12, ReloadVote.Failed, _b).Stable);
        Assert.Equal(ReloadPhase.Idle, _server.Poll(42, _roster, old, ReloadVote.Ready, _b, 3).Phase);
    }

    [Fact]
    public void Different_bytes_cancel_without_apply() {
        Send(42, ReloadVote.Ready, _a);
        Assert.Equal(ReloadResult.Mismatch, Send(12, ReloadVote.Ready, _b).Result);
    }

    [Fact]
    public void Missing_ack_and_roster_changes_cancel() {
        ApplyBoth(_a);
        Send(42, ReloadVote.Applied, _a);
        Assert.Equal(ReloadResult.TimedOut, Send(12, ReloadVote.Poll, "", 40).Result);
        var old = Round;
        Send(12, ReloadVote.Ready, _a);
        var changed = _server.Poll(42, [42], old, ReloadVote.Ready, _a, 50);
        Assert.Equal(ReloadResult.RosterChanged, changed.Result);
        Assert.Equal(ReloadAgreement.BuiltIn, changed.Stable);
    }
}
