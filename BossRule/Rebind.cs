using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using GlobalEnums;
using HarmonyLib;
using SSMP.Api.Client;
using SSMP.Api.Server;
using UnityEngine;

namespace BossRule;

/// <summary>
/// (Silkbound) Rebind in each player's game: a player who runs out of masks with a friend up in the room is downed in
/// their cocoon instead of dying, and a friend's Bind at the cocoon frees them with that Bind's heal. The server
/// (<see cref="RebindRooms"/>) orders downs, rescues and window ends; this game sends what its player did and shows
/// the news. A down that ends unrescued is today's death path (<see cref="Spectate"/>'s watch, or the game's death).
/// </summary>
internal sealed class Rebind {
    public static Rebind? Instance { get; private set; }

    /// <summary>Whether the local player is downed.</summary>
    public static bool IsDown => Instance?._down == true;

    /// <summary>Whether another player (by id) is downed in this game's room.</summary>
    public static bool IsDowned(ushort id) => Instance?._downed.Contains(id) == true;

    /// <summary>The game's own death (nonLethal false, DeathTypes.Normal).</summary>
    internal static readonly Func<HeroController, IEnumerator> DieCall = hero =>
        (IEnumerator) AccessTools.Method(typeof(HeroController), "Die")
            .Invoke(hero, [false, Enum.ToObject(AccessTools.Inner(typeof(HeroController), "DeathTypes"), 0)]);

    private readonly IClientManager _client;
    private readonly Action<RebindMessage> _send;
    private readonly Func<bool> _cutsceneOn;
    private readonly HashSet<ushort> _downed = new();

    /// <summary>The next death goes on as the game's own (a down that ended, or one not to be caught again).</summary>
    private bool _pass;

    private bool _down;
    private string _downScene = "";
    private Vector3 _downAt;
    private float _windowEnd;
    private bool _expiredSent;
    private float _letGoHeld;

    /// <summary>How long a downed player holds Jump to let go (a press in a panic does not).</summary>
    private const float LetGoSeconds = 1.5f;
    private bool _leftWhileDown;

    private int _used;
    private string? _usedScene;

    private bool _wasBinding;
    private ushort? _rescuing;
    private int _heal;
    // the heal the last Bind's Done gave a friend: back to this player if the server found no one to free
    private int _doneHeal;
    private bool _bindDone;

    /// <summary>The kind of the hero's last damage and its frame: a hazard's down sits on its last safe ground.</summary>
    private static HazardType _lastHazard = HazardType.NON_HAZARD;
    private static int _lastHitFrame = -1;

    public Rebind(IClientManager client, Action<RebindMessage> send, Func<bool> cutsceneOn) {
        _client = client;
        _send = send;
        _cutsceneOn = cutsceneOn;
        Instance = this;
    }

    private IServerSettings Settings => _client.ServerSettings;

    /// <summary>
    /// From <see cref="Spectate.DiePrefix"/>: whether this death becomes a down (or is one already under way), which
    /// the game's death then skips.
    /// </summary>
    public static bool TakesDeath(HeroController hero, bool nonLethal) {
        if (Instance is not { } r) return false;
        if (r._pass) {
            r._pass = false;
            return false;
        }

        // damage ticks (acid, frost) can call the death again while down: nothing happens
        if (r._down) return true;

        var friendUp = r._client.Players.Any(p => p.IsInLocalScene && !IsDowned(p.Id) && !Spectate.IsWatching(p.Id));
        if (!RebindRule.MayGoDown(r.Settings.RebindEnabled, nonLethal, friendUp, r._used, r.Settings.RebindsPerFight)) return false;

        r.GoDown(hero);
        return true;
    }

    /// <summary>Prefix on <c>HeroController.TakeDamage</c>: the kind of the last damage taken.</summary>
    public static void TakeDamagePrefix(HazardType hazardType) {
        _lastHazard = hazardType;
        _lastHitFrame = Time.frameCount;
    }

    /// <summary>
    /// Prefix on <c>HeroController.AddHealth</c>: during a Bind at a downed friend's cocoon the heal is theirs, not
    /// this player's.
    /// </summary>
    public static bool AddHealthPrefix(int amount) {
        if (Instance is not { _rescuing: not null } r) return true;
        r._heal += amount;
        return false;
    }

    /// <summary>Postfix on <c>HeroController.BindCompleted</c>: the Bind went through (a crest's Bind may heal 0).</summary>
    public static void BindCompletedPostfix() {
        if (Instance is { _rescuing: not null } r) r._bindDone = true;
    }

    private void GoDown(HeroController hero) {
        var hazard = RebindRule.OnSafeGround(_lastHazard is not (HazardType.ENEMY or HazardType.NON_HAZARD or HazardType.EXPLOSION),
            _lastHitFrame, Time.frameCount);
        // Finish locating the cocoon before suppressing any further death calls.
        _downAt = hazard ? SafeGround(hero) : hero.transform.position;
        _downScene = GameManager.instance.sceneName;
        _down = true;
        _expiredSent = false;
        _letGoHeld = 0f;
        _windowEnd = Time.unscaledTime + Settings.RebindWindowSeconds;
        // a Bind under way at another's cocoon fails: the server's wait for it ends
        if (_rescuing is { } target) _send(new RebindMessage { Kind = (byte) RebindKind.Failed, Scene = _downScene, Player = target });
        _rescuing = null;
        _heal = 0;
        Spectate.Hold(hero, _client);
        hero.transform.position = _downAt;
        RebindLook.Show(RebindLook.Self, hero.transform, Settings.RebindWindowSeconds);
        _send(new RebindMessage { Kind = (byte) RebindKind.Down, Scene = _downScene });
        Debug.Log($"[BossRule] Rebind: down in {_downScene}{(hazard ? " (hazard: on safe ground)" : "")}");
    }

    /// <summary>The hazard's respawn point on the ground below it, as the game's hazard respawn finds it.</summary>
    private static Vector3 SafeGround(HeroController hero) {
        var ground = hero.FindGroundPoint(PlayerData.instance.hazardRespawnLocation, true);
        ground.z = hero.transform.position.z;
        return ground;
    }

    /// <summary>Once per frame: the window's end, a rescue Bind's start and end, the rescue count's resets.</summary>
    public void Tick() {
        if (_leftWhileDown) {
            _leftWhileDown = false;
            if (Spectate.Leaving || HeroController.SilentInstance == null) Restore();
            else EndDown();
        }

        var scene = GameManager.SilentInstance?.sceneName;
        if (scene != _usedScene || PlayerData.instance is { atBench: true }) {
            _usedScene = scene;
            _used = 0;
        }

        if (_down) {
            // the room changed under a downed player: the server has dropped them, the down is a death at once
            if (scene != _downScene) {
                EndDown(backToCocoon: false);
                return;
            }

            // A hit or scripted sequence can release the hero after GoDown.
            // Keep the cocoon and rescue position together until the server replies.
            if (HeroController.SilentInstance is { } downHero &&
                RebindRule.RestoreHold(_expiredSent || Spectate.Leaving || downHero.cState.dead ||
                    downHero.cState.transitioning || downHero.cState.hazardRespawning,
                    downHero.acceptingInput, downHero.controlReqlinquished, downHero.damageMode == DamageMode.NO_DAMAGE)) {
                Spectate.Hold(downHero, _client);
                downHero.transform.position = _downAt;
            }

            // (coop) with no window (0, the default) a down lasts until a friend frees them or they let go: Jump held
            _letGoHeld = InputHandler.Instance is { } input && input.inputActions.Jump.IsPressed ? _letGoHeld + Time.unscaledDeltaTime : 0f;
            var windowOver = Settings.RebindWindowSeconds > 0 && Time.unscaledTime >= _windowEnd;
            if (!_expiredSent && (windowOver || _letGoHeld >= LetGoSeconds || _cutsceneOn())) {
                if (_letGoHeld >= LetGoSeconds) Debug.Log("[BossRule] Rebind: let go");
                _expiredSent = true;
                _send(new RebindMessage { Kind = (byte) RebindKind.Expired, Scene = _downScene });
            }

            return;
        }

        if (HeroController.SilentInstance is not { } hero) return;
        var binding = hero.cState.isBinding;
        if (binding && !_wasBinding && FriendAtCocoon(hero) is { } friend) {
            _rescuing = friend;
            _heal = 0;
            _bindDone = false;
            _send(new RebindMessage { Kind = (byte) RebindKind.Begun, Scene = scene ?? "", Player = friend });
            Debug.Log($"[BossRule] Rebind: Binding at player {friend}'s cocoon");
        } else if (!binding && _wasBinding && _rescuing is { } target) {
            var freed = _bindDone || _heal > 0;
            _doneHeal = freed ? _heal : 0;
            _send(new RebindMessage {
                Kind = (byte) (freed ? RebindKind.Done : RebindKind.Failed), Scene = scene ?? "", Player = target,
                Heal = (byte) Math.Min(byte.MaxValue, Math.Max(1, _heal))
            });
            Debug.Log($"[BossRule] Rebind: the Bind at player {target}'s cocoon {(freed ? $"freed them ({_heal})" : "failed")}");
            _rescuing = null;
            _heal = 0;
        }

        _wasBinding = binding;
    }

    private ushort? FriendAtCocoon(HeroController hero) {
        var at = hero.transform.position;
        foreach (var id in _downed) {
            if (!_client.TryGetPlayer(id, out var p) || p?.PlayerObject is not { } obj) continue;
            var d = obj.transform.position - at;
            if (RebindRule.AtCocoon(d.x, d.y)) return id;
        }

        return null;
    }

    /// <summary>The server's news (Yours: about this game's player).</summary>
    public void Received(RebindMessage m) {
        var kind = (RebindKind) m.Kind;
        if (m.Yours && kind == RebindKind.Failed) {
            // this player's Bind's Done found no one to free (their window ended first, or another's Bind freed them):
            // the heal it gave went to no one, so it is this player's again
            if (_doneHeal > 0 && HeroController.SilentInstance is { } own) own.AddHealth(_doneHeal);
            Debug.Log($"[BossRule] Rebind: the Bind freed no one after all: {_doneHeal} back");
            _doneHeal = 0;
            return;
        }

        if (!m.Yours) {
            if (kind == RebindKind.Down) {
                if (!RebindRule.SameScene(m.Scene, GameManager.SilentInstance?.sceneName)) return;
                if (!_client.TryGetPlayer(m.Player, out var p) || p?.PlayerObject is not { } obj) return;
                _downed.Add(m.Player);
                Spectate.SetShown(_client, m.Player, false);
                RebindLook.Show(m.Player, obj.transform, Settings.RebindWindowSeconds, p.Username, m.Passed);
            } else if (kind is RebindKind.Freed or RebindKind.Ended) {
                Forget(m.Player);
            }

            return;
        }

        if (!_down) return;
        if (kind == RebindKind.Freed) {
            var hero = HeroController.instance;
            Restore();
            if (m.Heal > 0) {
                hero.AddHealth(m.Heal);
                AccessTools.Method(typeof(HeroController), "StartInvulnerable").Invoke(hero, [hero.INVUL_TIME]);
                _used++;
            }

            Debug.Log($"[BossRule] Rebind: freed ({m.Heal})");
        } else if (kind == RebindKind.Ended) {
            EndDown();
        }
    }

    /// <summary>Another player is no longer downed here (freed, dead, gone from the room or the game).</summary>
    public void Forget(ushort id) {
        if (!_downed.Remove(id)) return;
        RebindLook.Hide(id);
        Spectate.SetShown(_client, id, true);
        // a Bind under way at their cocoon is this player's own again
        if (_rescuing == id) StopRescue();
    }

    /// <summary>A boss fight was won while this player was downed: back next to a friend at full health.</summary>
    public void RiseForWin() {
        var hero = HeroController.instance;
        var friend = _client.Players.Where(p => p.IsInLocalScene && p.PlayerObject != null && !IsDowned(p.Id))
            .Select(p => p.PlayerObject!.transform).FirstOrDefault();
        Restore();
        if (friend != null) hero.transform.position = friend.position + Vector3.right;
        hero.RefillHealthToMax();
        _send(new RebindMessage { Kind = (byte) RebindKind.Risen, Scene = _downScene });
        Debug.Log("[BossRule] Rebind: the boss was beaten while down: back in");
    }

    /// <summary>The local player changed scenes: remote downs and rescue state from the old room no longer apply.</summary>
    public void OnSceneChanged() {
        foreach (var id in _downed.ToList()) Forget(id);
        StopRescue();
        _doneHeal = 0;
        RebindLook.Clear();
    }

    /// <summary>A listed boss fight started: its rescues count from 0.</summary>
    public void FightStarted() => _used = 0;

    /// <summary>
    /// The connection ended: no one can free this player. Decided on the next frame, as Spectate does: a quit to the
    /// menu restores without a death, anything else is the game's death.
    /// </summary>
    public void OnDisconnect() {
        foreach (var id in _downed.ToList()) Forget(id);
        StopRescue();
        if (_down) _leftWhileDown = true;
    }

    /// <summary>The down ended unrescued: the hero back where it went down (in that room), and today's death path for it.</summary>
    private void EndDown(bool backToCocoon = true) {
        Restore();
        if (HeroController.SilentInstance is not { } hero) return;
        if (backToCocoon) hero.transform.position = _downAt;
        _pass = true;
        hero.StartCoroutine(DieCall(hero));
        Debug.Log("[BossRule] Rebind: no rescue: the death goes on");
    }

    private void Restore() {
        _down = false;
        RebindLook.Hide(RebindLook.Self);
        if (HeroController.SilentInstance is { } hero) {
            Spectate.Release(hero, _client);
        } else {
            HeroBox.Inactive = false;
            _client.SetLocalPlayerTargetable(true);
        }
    }

    /// <summary>A rescue Bind given up: what it healed so far goes to this player after all.</summary>
    private void StopRescue() {
        if (_rescuing == null) return;
        _rescuing = null;
        if (_heal > 0 && HeroController.SilentInstance is { } hero) hero.AddHealth(_heal);
        _heal = 0;
    }
}
