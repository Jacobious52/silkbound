using System;
using UnityEngine;
using System.Threading;
using System.Threading.Tasks;

namespace BossRule;

internal static class SessionReload {
    public static Action<ReloadPoll>? Send;
    private static ReloadView? _view;
    private static LiveArenaPolicy.Module _stable = LiveArenaPolicy.Default;
    private static LiveArenaPolicy.Module? _staged;
    private static ReloadVote _vote;
    private static float _next, _lastReply;
    private static CancellationTokenSource? _cancel;
    private static Task<HotfixPreview?>? _download;
    private static HotfixPreview? _preview;
    private static float _expires;

    private static void ClearPreview() {
        _cancel?.Cancel();
        _cancel?.Dispose();
        _cancel = null;
        _download = null;
        _preview = null;
    }

    internal static string Connection { get; private set; } = "";

    public static void Reset() {
        ClearPreview();
        Connection = Guid.NewGuid().ToString("N");
        _view = null;
        _stable = LiveArenaPolicy.Default;
        _staged = null;
        _vote = ReloadVote.Poll;
        _next = 0;
        _lastReply = Time.realtimeSinceStartup;
        if (!LiveArenaPolicy.Activate(_stable)) Say("Could not remove live hooks. Restart before playing.");
    }

    public static void Tick(bool connected) {
        float now = Time.realtimeSinceStartup;
        if (connected && _view != null && now - _lastReply > 15 && _vote is ReloadVote.Applied or ReloadVote.Ready) {
            Fail("Lost contact with the reload coordinator.");
        }
        bool previewUpdated = false;
        if (_download is { IsCompleted: true } done) {
            _download = null;
            previewUpdated = true;
            try {
                _preview = done.GetAwaiter().GetResult();
                _expires = now + 45;
                if (_preview == null) Say("No matching published 602 hotfix.");
                else if (_preview.Asset.Hash == LiveArenaPolicy.Revision) {
                    Say($"Already running {_preview.Asset.Name}.");
                    _preview = null;
                } else Say($"GitHub: {_preview.Asset.Name} [{Short(_preview.Asset.Hash)}]. Press F8 again to approve.");
            } catch (Exception e) { Say($"GitHub check failed: {e.Message}"); }
        }
        if (_preview != null && now > _expires) _preview = null;
        if (!previewUpdated && Input.GetKeyDown(KeyCode.F8)) {
            if (connected && (_view == null || now - _lastReply > 15)) Say("Waiting for the server before staging.");
            else if (!connected || _vote == ReloadVote.Poll) {
                try {
                    bool local = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);
                    string? requested = connected && _view?.Phase == ReloadPhase.Voting ? _view.Target : null;
                    if (!local && _preview != null && requested != null && requested != _preview.Asset.Hash) ClearPreview();
                    if (!local && requested != ReloadAgreement.BuiltIn && _preview == null) {
                        if (_download == null) {
                            ClearPreview();
                            _cancel = new CancellationTokenSource();
                            _download = GitHubHotfix.Fetch(requested, _cancel.Token);
                            Say("Checking the 602 hotfix release on Jacobious52/silkbound…");
                        }
                        return;
                    }
                    var image = local ? LiveArenaPolicy.Stage() :
                        requested == ReloadAgreement.BuiltIn ? LiveArenaPolicy.Default : _preview!.Module;
                    ClearPreview();
                    if (!connected) {
                        var previous = LiveArenaPolicy.Current;
                        if (!LiveArenaPolicy.Activate(image)) LiveArenaPolicy.Activate(previous);
                    } else if (_view!.Phase == ReloadPhase.Idle && image.Hash == _stable.Hash) {
                        Say($"Already using {Short(image.Hash)}.");
                    } else {
                        _staged = image;
                        _vote = ReloadVote.Ready;
                        _next = 0;
                        Say($"Approved {Short(image.Hash)} locally. Waiting for the group.");
                    }
                } catch (Exception e) {
                    Say($"Local module could not be staged ({e.GetType().Name}).");
                    if (connected && _view?.Phase == ReloadPhase.Voting) _vote = ReloadVote.Failed;
                }
            }
        }
        if (!connected || now < _next) return;
        if (_vote == ReloadVote.Applied && LiveArenaPolicy.Revision != _staged?.Hash) Fail("Candidate failed during activation.");
        if (_vote == ReloadVote.Poll && LiveArenaPolicy.Revision != _stable.Hash) _vote = ReloadVote.Failed;
        _next = now + 0.5f;
        try {
            Send?.Invoke(new ReloadPoll { Connection = Connection, Round = _view?.Round ?? 0,
                Vote = _vote, Hash = _staged?.Hash ?? "" });
        } catch (InvalidOperationException) { /* A disconnect can precede its callback. */ }
    }

    public static void Receive(ReloadView next) {
        if (_view != null && (next.Round < _view.Round ||
            (next.Round == _view.Round && next.Phase < _view.Phase))) return;
        _lastReply = Time.realtimeSinceStartup;
        if (next.Round != _view?.Round) {
            var previous = _view;
            ClearPreview();
            _view = next;
            // Accept a new committed hash only if this client has actually installed it.
            if (next.Stable == ReloadAgreement.BuiltIn) _stable = LiveArenaPolicy.Default;
            else if (next.Stable == LiveArenaPolicy.Revision) _stable = LiveArenaPolicy.Current;
            _staged = null;
            _vote = ReloadVote.Poll;
            if (_stable.Hash != next.Stable || !LiveArenaPolicy.Activate(_stable)) {
                Fail("Stable revision disagrees with the server. Requesting recovery.");
                return;
            }
            if (previous != null) Say($"{next.Result}. Agreed revision: {Short(next.Stable)}.");
            if (next.Phase == ReloadPhase.Voting) Prompt(next);
        } else if (next.Phase == ReloadPhase.Voting && _view.Phase != next.Phase) Prompt(next);
        _view = next;
        if (next.Phase == ReloadPhase.Applying && _vote == ReloadVote.Ready) {
            if (_staged == null || _staged.Hash != next.Target || !LiveArenaPolicy.Activate(_staged)) {
                Fail("Local apply failed.");
            } else {
                _vote = ReloadVote.Applied;
                _next = 0;
            }
        }
    }

    private static void Fail(string reason) {
        bool restored = LiveArenaPolicy.Activate(_stable);
        _vote = ReloadVote.Failed;
        _next = 0;
        Say(restored ? reason : $"{reason} Rollback failed. Restart before playing.");
    }
    private static void Prompt(ReloadView view) {
        if (_vote == ReloadVote.Poll) Say($"Group requests {Short(view.Target)}. Press F8 to check the published patch.");
    }
    private static string Short(string hash) => hash.Substring(0, Math.Min(12, hash.Length));
    private static void Say(string message) => SharedReports.Notify?.Invoke("[LIVE] " + message);
}
