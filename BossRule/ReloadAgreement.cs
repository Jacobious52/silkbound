using System;
using System.Collections.Generic;
using System.Linq;

namespace BossRule;

internal enum ReloadPhase : byte { Idle, Voting, Applying }
internal enum ReloadVote : byte { Poll, Ready, Applied, Failed }
internal enum ReloadResult : byte { Waiting, Succeeded, Mismatch, TimedOut, Failed, RosterChanged }
internal sealed record ReloadView(int Round, ReloadPhase Phase, string Stable, string Target, ReloadResult Result);

// All peers, including the player running the listen server, vote through the same authenticated connection.
internal sealed class ReloadAgreement {
    public const string BuiltIn = "built-in";
    private readonly HashSet<ushort> _players = new(), _ready = new(), _applied = new();
    private double _deadline;
    public ReloadView View { get; private set; } = new(1, ReloadPhase.Idle, BuiltIn, "", ReloadResult.Waiting);

    public void RosterChanged() {
        _players.Clear();
        Finish(BuiltIn, ReloadResult.RosterChanged);
    }

    public ReloadView Poll(ushort id, ushort[] roster, int round, ReloadVote vote, string hash, double now) {
        if (!_players.SetEquals(roster)) {
            RosterChanged();
            _players.UnionWith(roster);
        }
        if (View.Phase != ReloadPhase.Idle && now >= _deadline) Finish(View.Stable, ReloadResult.TimedOut);
        if (round != View.Round || !_players.Contains(id)) return View;
        if (vote == ReloadVote.Failed) {
            // If a committed module fails at runtime, converge on the built-in implementation.
            Finish(View.Phase == ReloadPhase.Idle ? BuiltIn : View.Stable, ReloadResult.Failed);
        } else if (vote == ReloadVote.Ready && ValidHash(hash)) {
            if (View.Phase == ReloadPhase.Idle && hash != View.Stable) {
                View = View with { Phase = ReloadPhase.Voting, Target = hash, Result = ReloadResult.Waiting };
                _deadline = now + 60;
            }
            if (View.Phase == ReloadPhase.Voting) {
                if (hash != View.Target) Finish(View.Stable, ReloadResult.Mismatch);
                else if (_ready.Add(id) && _ready.SetEquals(_players)) {
                    View = View with { Phase = ReloadPhase.Applying };
                    _deadline = now + 15;
                }
            }
        } else if (vote == ReloadVote.Applied && View.Phase == ReloadPhase.Applying &&
                   hash == View.Target && _applied.Add(id) && _applied.SetEquals(_players)) {
            Finish(hash, ReloadResult.Succeeded);
        }
        return View;
    }

    public static bool ValidHash(string hash) => hash == BuiltIn ||
        (hash.Length == 64 && hash.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F'));

    private void Finish(string stable, ReloadResult result) {
        _ready.Clear();
        _applied.Clear();
        View = new(View.Round + 1, ReloadPhase.Idle, stable, "", result);
    }
}
