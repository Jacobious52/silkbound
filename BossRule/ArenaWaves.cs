using System;
using System.Linq;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using SSMP.Util;
using SSMP.Game.Client.Entity;
using SSMP.Game.Client.Entity.Component;
using UnityEngine;
using Object = UnityEngine.Object;

namespace BossRule;

/// <summary>
/// (coop) An ordinary wave arena (a BattleScene in a room the boss catalog does not list) starts and moves on to each wave
/// in every game in its room as it does in the game that runs the room. Each game ran its own: in a game that does not
/// run the room the arena started only as its own hero walked in, so with the friend outside or late its gates never
/// shut there, and its waves counted SSMP's hidden originals of the enemies, so they stopped (Bone_01's waves 3 and 4,
/// Dock_08's 6 and 7, Room_Forge's 5, both ways round; the Act 1 sweep's arena rows, 0.3.21 Part C). The scene host's
/// game sends each arena's start and each wave as it starts (and the wave it is on every second while it runs, for a
/// player who comes into the room later); a following game starts its own arena when its hero reaches the trigger and each
/// wave the host's reached, and its own count no longer moves its waves on. Its end stays ArenaWins'.
/// </summary>
internal static class ArenaWaves {
    /// <summary>A follow message's state that is an arena's wave: "Arena Wave: ", the arena's path, "|", the wave.</summary>
    public const string Prefix = "Arena Wave: ";

    private static readonly MethodInfo StartWave = AccessTools.Method(typeof(BattleScene), "StartWave");

    /// <summary>The scene host's wave of each arena in this room (a following game).</summary>
    private static readonly Dictionary<string, int> HostWave = new();

    // A fresh BattleScene can reuse the same path after a retry in the same room.
    private sealed class Progress {
        public int Kicked = -1;
        public int Activated = -1;
        public BattleWave? Pending;
        public bool Followed;
        public bool SawLast;
        public float ClearSince = -1f;
        public bool Ending;
        public bool Resumed;
    }

    private static readonly ConditionalWeakTable<BattleScene, Progress> Local = new();

    internal static object? WaveStatus(BattleScene battle) =>
        Local.TryGetValue(battle, out var progress)
            ? new { requested = progress.Kicked, activated = progress.Activated, pending = progress.Pending != null }
            : null;

    private sealed class Spawn {
        public Vector3? LocalPosition;
        public bool OutsideLastCheck;
        public float? WaitingSince;
        public string? WaitingState;
        public bool Retried;
        public EntryWait? Entry;
    }

    private static readonly ConditionalWeakTable<BattleScene, Dictionary<Transform, Spawn>> Spawns = new();

    // TagDamager bypasses HealthManager.Hit and uses the first TagDamageTaker.
    // A cloned taker can lack its non-serialized owner. HealthManager.Awake adds
    // another taker, but the trigger still finds the unbound one first.
    private static readonly FieldInfo? TagOwner = AccessTools.TypeByName("TagDamageTaker") is { } taker
        ? AccessTools.Field(taker, "owner") : null;

    public static bool AllowCrewTag(Collider2D __0) {
        if (GameManager.SilentInstance?.sceneName != ArenaWave.CrewRoom || __0 == null ||
            (ArenaWins.NotSceneHost?.Invoke() != true && ArenaWins.SceneHost?.Invoke() != true)) return true;
        var enemy = __0.GetComponentInParent<HealthManager>();
        if (enemy == null) return true;
        if (SSMP.Game.Client.Entity.Entity.WaitingForCrewWave(enemy.gameObject)) return false;
        if (TagOwner?.DeclaringType is { } type && TagOwner.FieldType.IsInstanceOfType(enemy) &&
            SSMP.Game.Client.Entity.Entity.OriginalOf(enemy.gameObject) != null &&
            enemy.GetComponent(type) is { } receiver && TagOwner.GetValue(receiver) == null)
            TagOwner.SetValue(receiver, enemy);
        return true;
    }

    // Capture the authored positions before combat, including the children of later, inactive waves.
    public static void RememberSpawns(BattleScene __instance) {
        var positions = Spawns.GetOrCreateValue(__instance);
        foreach (var wave in __instance.waves) {
            if (wave == null) continue;
            foreach (Transform child in wave.transform) {
                if (child.TryGetComponent<HealthManager>(out _))
                    positions[child] = new Spawn { LocalPosition = child.localPosition };
            }
        }
    }

    private static void ResolveEscapedEnemy(BattleScene battle) {
        var game = GameManager.SilentInstance;
        if (game == null || (game.sceneName != battle.gameObject.scene.name &&
            (game.tilemap == null || game.tilemap.gameObject.scene != battle.gameObject.scene))) return;
        var hero = HeroController.SilentInstance;
        var positions = Spawns.GetOrCreateValue(battle);
        for (int i = 0; i <= battle.currentWave && i < battle.waves.Count; i++) {
            var wave = battle.waves[i];
            if (wave == null) continue;
            foreach (Transform child in wave.transform) {
                if (!positions.TryGetValue(child, out var spawn)) {
                    if (!child.TryGetComponent<HealthManager>(out _)) continue;
                    positions[child] = spawn = new Spawn();
                }
                // An authority handoff can leave a wave member without its original spawn record.
                // Compare it with the player in the arena using a larger margin in that case.
                if (!spawn.LocalPosition.HasValue && !hero) continue;
                var origin = spawn.LocalPosition is { } local ? wave.transform.TransformPoint(local) : hero!.transform.position;
                var delta = child.position - origin;
                bool outside = child.gameObject.activeInHierarchy &&
                    ArenaWave.EscapedInRoom(delta.x, delta.y, game.sceneWidth, game.sceneHeight,
                        spawn.LocalPosition.HasValue);
                if (outside && spawn.OutsideLastCheck && child.TryGetComponent<HealthManager>(out var enemy) && enemy.hp > 0) {
                    // Die can remove the wave child and start the next wave synchronously.
                    // Finish this scan before touching the changed wave hierarchy again.
                    spawn.OutsideLastCheck = false;
                    Debug.Log($"[BossRule] Resolving escaped arena enemy through normal death: {PathOf(child)}");
                    enemy.Die(null, AttackTypes.Generic, true);
                    return;
                }
                spawn.OutsideLastCheck = outside;
            }
        }
    }

    private static string? _room;
    private static float _nextSend, _nextLook;

    /// <summary>Record the guest's start during the intro. Only announce a host start once the game accepts it.</summary>
    public static void StartBattlePrefix(BattleScene __instance) {
        var room = GameManager.SilentInstance?.sceneName;
        if (room != null && ArenaWins.NotSceneHost?.Invoke() == true &&
            ArenaWave.Tracks(room, ArenaWins.CatalogRoom?.Invoke(room)) && Follows() && !StartGate.BattleCompleted(__instance)) {
            NewRoom(room);
            var progress = Local.GetOrCreateValue(__instance);
            if (progress.Kicked < 0) progress.Kicked = 0;
        }

        // StartGate may still defer this call. Tick checks the actual started flag.
        _nextSend = 0;
    }

    /// <summary>Prefix on <c>BattleScene.StartWave</c>: the scene host's game sends each wave as it starts.</summary>
    public static void StartWavePrefix(BattleScene __instance, int waveNumber) {
        // (0.3.21, print only: arena_waves' lag failure) what started each wave, in either game; StartWave is a
        // coroutine, so this runs as it is made, before its start delay sets currentWave
        var from = new System.Diagnostics.StackTrace(1, false).GetFrames()?.Skip(1).Take(5)
            .Select(f => f.GetMethod()?.Name).Where(n => n != null);
        Debug.Log($"[BossRule] Arena wave made: {PathOf(__instance.transform)} {waveNumber} (current {__instance.currentWave}, " +
                  $"from {string.Join(" < ", from ?? Enumerable.Empty<string?>())})");
        // currentWave is still zero during the first delay, and holds the previous index on later delays.
        if (waveNumber >= 0 && waveNumber < __instance.waves.Count) {
            var progress = Local.GetOrCreateValue(__instance);
            if (waveNumber == 0) {
                progress.Activated = -1;
                progress.Followed = false;
                progress.SawLast = false;
                progress.Ending = false;
                progress.ClearSince = -1f;
            }
            progress.Followed |= Following(__instance);
            progress.Kicked = waveNumber;
            progress.Pending = __instance.waves[waveNumber];
        }
        // Announce from Tick after WaveStarted. StartWave only queued a coroutine.
    }

    public static void WaveStartedPostfix(BattleWave __instance, BattleScene ___battleScene) {
        if (___battleScene != null && Local.TryGetValue(___battleScene, out var progress) &&
            progress.Pending == __instance) {
            progress.Pending = null;
            progress.Activated = progress.Kicked;
            _nextSend = 0;
            if (Spawns.TryGetValue(___battleScene, out var spawns)) {
                foreach (Transform child in __instance.transform) {
                    if (!spawns.TryGetValue(child, out var spawn)) continue;
                    spawn.Entry = null;
                    spawn.WaitingSince = null;
                    spawn.Retried = spawn.OutsideLastCheck = false;
                }
            }
            if (progress.Kicked == 2 && __instance.transform.childCount == 1) progress.SawLast = true;
        }
    }

    /// <summary>
    /// Prefix on <c>BattleScene.WaveEnd</c>: in a following game the arena's own count does not move its waves on (it
    /// counts SSMP's hidden originals); the scene host's waves do.
    /// </summary>
    public static bool WaveEndPrefix(BattleScene __instance) {
        if (Following(__instance)) return false;
        if (ArenaWins.SceneHost?.Invoke() != true || GameManager.SilentInstance?.sceneName is not { } room ||
            !ArenaWave.Tracks(room, ArenaWins.CatalogRoom?.Invoke(room)) || !Local.TryGetValue(__instance, out var progress)) return true;
        return !ArenaWave.DuplicateAdvance(__instance.currentWave, progress.Kicked, progress.Pending != null);
    }

    // A follower can start the wave with hidden originals. On promotion the
    // incoming snapshot still has the enemies waiting for their entry signal.
    // Replay only the missed event, never WaveStarted (it increments the count).
    private static void WakeWaitingEntries(BattleScene battle, string room) {
        if (!Local.TryGetValue(battle, out var progress) ||
            !ArenaWave.CanRetryEntry(battle.currentWave, progress.Activated, progress.Pending != null,
                battle.currentEnemies, battle.waves.Count)) return;
        var spawns = Spawns.GetOrCreateValue(battle);
        for (int i = 0; i <= battle.currentWave; i++) {
            var wave = battle.waves[i];
            if (wave == null) continue;
            foreach (Transform child in wave.transform) {
                if (!child.gameObject.activeInHierarchy || !child.TryGetComponent<HealthManager>(out var hm) ||
                    hm.isDead || hm.hp <= 0) continue;
                if (!spawns.TryGetValue(child, out var spawn)) spawns[child] = spawn = new Spawn();
                var renderer = child.GetComponentInChildren<tk2dSpriteAnimator>(true)?.GetComponent<Renderer>();
                if (renderer == null) continue;
                var wait = spawn.Entry ??= new EntryWait();
                if (renderer.enabled) {
                    wait.Retry(null, true, Time.time);
                    continue;
                }

                // Only a local transition out of the current state proves that an
                // unfamiliar enemy is listening. Global transitions can restart AI.
                var known = room == CrewWave.Armada && battle.name == "Battle Scene B" && battle.waves.Count == 4;
                var control = child.GetComponents<PlayMakerFSM>().FirstOrDefault(f =>
                    f.isActiveAndEnabled && f.FsmName == "Control" &&
                    ((known && CrewWave.ArmadaEntry(child.name, f.ActiveStateName)) ||
                     f.Fsm.ActiveState?.Transitions?.Any(t =>
                         ArenaWave.EntryTransition(f.ActiveStateName, t.EventName, t.ToState)) == true));
                if (!wait.Retry(control?.ActiveStateName, false, Time.time) || control == null) continue;
                Debug.Log($"[BossRule] Retrying BATTLE START for {PathOf(child)} in {control.ActiveStateName}");
                if (known && CrewWave.ArmadaEntry(child.name, control.ActiveStateName))
                    FSMUtility.SendEventToGameObject(child.gameObject, "BATTLE START", false);
                else control.SendEvent("BATTLE START");
                return; // An entry can reparent the enemy during iteration.
            }
        }
    }

    // A takeover can miss the single BATTLE START sent by BattleWave.WaveStarted.
    // Retry it once on the original Control FSM, never on a clone or a future wave.
    private static void WakeCrew(BattleScene battle) {
        if (battle.waves.Count != 4 || battle.currentWave < 1 || battle.currentWave >= 4 ||
            !Spawns.TryGetValue(battle, out var spawns)) return;
        for (var i = 1; i <= battle.currentWave; i++) {
            var wave = battle.waves[i];
            if (wave == null) continue;
            foreach (Transform child in wave.transform) {
                if (!spawns.TryGetValue(child, out var spawn) || spawn.Retried ||
                    !child.gameObject.activeInHierarchy || !child.TryGetComponent<HealthManager>(out var hm) ||
                    hm.hp <= 0 || hm.isDead) continue;
                var control = child.GetComponents<PlayMakerFSM>().FirstOrDefault(f => f.FsmName == "Control");
                if (control == null || !control.isActiveAndEnabled) continue;
                var state = control.ActiveStateName;
                var standby = ArenaWave.CrewStandby(child.name, state);
                if (standby == null && !ArenaWave.MissedCrewStart(child.name, state)) {
                    spawn.WaitingSince = null;
                    continue;
                }
                if (spawn.WaitingState != state || !spawn.WaitingSince.HasValue) {
                    spawn.WaitingState = state;
                    spawn.WaitingSince = Time.time;
                    continue;
                }
                if (Time.time - spawn.WaitingSince.Value < 3f) continue;
                spawn.Retried = true;
                // Only the setup states seen stuck after host migration. Return to the
                // corresponding native waiting state seen in the healthy first wave.
                if (standby != null) {
                    if (!control.FsmStates.Any(s => s.Name == standby)) continue;
                    control.SetStateAsUpdate(standby);
                    if (control == null || control.ActiveStateName != standby) return;
                }
                Debug.Log($"[BossRule] Retrying BATTLE START for {child.name} in {control.ActiveStateName}");
                control.SendEvent("BATTLE START");
                return;
            }
        }
    }

    // After the last player holding the room dies the new runner can retain the boss
    // but restart the arena at zero. Only resume a final wave witnessed in this battle.
    private static bool ResumeCrew(BattleScene battle) {
        var progress = Local.GetOrCreateValue(battle);
        var waves = battle.waves;
        if (progress.Resumed || waves.Count != 4 || battle.currentWave >= 3 || waves.Any(w => w == null) ||
            !CrewCombatComponent.SawFinal(battle)) return false;
        var final = waves[3].transform;
        var boss = final.Find("Bay Pirate Hulk Kelp Variant");
        bool resting = boss != null && boss.gameObject.activeInHierarchy &&
            boss.TryGetComponent<HealthManager>(out var hp) && hp.hp > 0 && !hp.isDead &&
            boss.GetComponents<PlayMakerFSM>().Any(f => f.FsmName == "Control" && f.ActiveStateName == "Kelp Rest");
        bool earlierAlive = false;
        for (var i = 0; i < 3; i++) {
            foreach (Transform child in waves[i].transform) {
                if (child.gameObject.activeInHierarchy) earlierAlive = true;
            }
        }
        if (earlierAlive || !resting || progress.Pending != null) progress.ClearSince = -1f;
        else if (progress.ClearSince < 0) progress.ClearSince = Time.time;
        if (!ArenaWave.ResumeCrew(battle.currentWave, waves.Count, true, progress.Pending != null,
                earlierAlive, resting, Time.time - progress.ClearSince)) return false;

        // Reuse the game's own final wave activation and existing boss HP.
        progress.Resumed = true;
        battle.currentEnemies = 0;
        battle.StartCoroutine((IEnumerator) StartWave.Invoke(battle, [3]));
        Debug.Log("[BossRule] Resuming crew final wave after room transfer");
        return true;
    }

    private static bool RecoverFort(BattleScene battle) {
        if (battle.name != "Battle Scene" || !Local.TryGetValue(battle, out var progress) || progress.Ending)
            return false;
        var waves = battle.waves;
        if (progress.Pending != null || battle.currentWave != 2 || waves.Count != 3 ||
            waves.Any(w => w == null) || !progress.Followed || !progress.SawLast ||
            waves[2].transform.childCount != 0 || battle.currentEnemies != 4 ||
            battle.enemiesToNext != 0 || Time.timeScale <= 0f) {
            progress.ClearSince = -1f;
            return false;
        }

        // The final enemy must have left the wave, and no live original or detached
        // copy may remain. Never delete enemies or manufacture a persistent win flag.
        foreach (var wave in waves) {
            foreach (Transform child in wave.transform) {
                if (!child.gameObject.activeInHierarchy) continue;
                progress.ClearSince = -1f;
                return false;
            }
        }
        var live = Object.FindObjectsByType<HealthManager>(FindObjectsSortMode.None)
            .Any(h => h != null && h.hp > 0 && !h.isDead);
        if (live) progress.ClearSince = -1f;
        else if (progress.ClearSince < 0f) progress.ClearSince = Time.time;
        if (!ArenaWave.FortCleared(battle.currentWave, waves.Count, battle.currentEnemies, battle.enemiesToNext,
                waves[0].transform.childCount, waves[1].transform.childCount, waves[2].transform.childCount,
                progress.Followed, progress.SawLast, live, Time.time - progress.ClearSince)) return false;
        progress.Ending = true;
        Debug.Log("[BossRule] Fort arena cleared after handover, discounting four inactive earlier-wave originals");
        battle.currentEnemies = 0;
        battle.WaveEnd();
        return true;
    }

    /// <summary>The scene host's arena at path in room started that wave: this game's follows at the next look.</summary>
    public static void Received(string room, string text) {
        if (ArenaWave.Parse(text) is not var (path, wave) || wave < 0) return;
        NewRoom(room);
        HostWave.TryGetValue(path, out var had);
        HostWave[path] = ArenaWave.Announced(room, had, wave);
        _nextLook = 0f;
    }

    /// <summary>
    /// Once per frame: the scene host's game sends its running arenas' waves every second; a following game's arenas take
    /// their steps every 0.2 s.
    /// </summary>
    public static void Tick() {
        var room = GameManager.SilentInstance?.sceneName;
        NewRoom(room);
        if (room == null || !ArenaWave.Tracks(room, ArenaWins.CatalogRoom?.Invoke(room))) return;
        if (ArenaWins.SceneHost?.Invoke() == true && Time.unscaledTime >= _nextSend) {
            _nextSend = Time.unscaledTime + 1f;
            foreach (var battle in Object.FindObjectsByType<BattleScene>(FindObjectsSortMode.None)) {
                if (battle.isActiveAndEnabled && StartGate.BattleStarted(battle) && !StartGate.BattleCompleted(battle)) {
                    if (room == "Bay_Fort_08" && RecoverFort(battle)) continue;
                    if (room == ArenaWave.CrewRoom) {
                        if (ResumeCrew(battle)) continue;
                        WakeCrew(battle);
                    }
                    else {
                        WakeWaitingEntries(battle, room);
                        ResolveEscapedEnemy(battle);
                    }
                    SendWave(battle, battle.currentWave);
                }
            }
        }

        if (ArenaWins.NotSceneHost?.Invoke() != true || Time.unscaledTime < _nextLook || !Follows()) return;
        _nextLook = Time.unscaledTime + 0.2f;
        foreach (var battle in Object.FindObjectsByType<BattleScene>(FindObjectsSortMode.None)) {
            var path = PathOf(battle.transform);
            if (!battle.isActiveAndEnabled || !HostWave.TryGetValue(path, out var hostWave)) continue;
            // A stale out-of-range maximum would mask every subsequent valid announcement.
            if (hostWave >= battle.waves.Count) {
                HostWave.Remove(path);
                continue;
            }
            if (room == ArenaWave.CrewRoom) CrewCombatComponent.Announce(battle, hostWave);
            var started = StartGate.BattleStarted(battle);
            // The catalog interaction owns this intro. Catch up only after it has started locally.
            if (room == ArenaWave.CrewRoom && !started) continue;
            var progress = Local.GetOrCreateValue(battle);
            var kicked = Math.Max(progress.Kicked, started ? battle.currentWave : -1);
            var step = ArenaWave.For(started, StartGate.BattleCompleted(battle), kicked, hostWave,
                started || kicked >= 0 || LocalHeroCanStart(battle),
                started && ArenaWave.WaitingForActivation(progress.Kicked, progress.Activated, progress.Pending != null),
                battle.waves.Count);
            if (step == WaveStep.Start) {
                battle.StartBattle();
            } else if (step == WaveStep.Wave) {
                battle.StartCoroutine((IEnumerator) StartWave.Invoke(battle, [kicked + 1]));
            }

            if (step != WaveStep.None) Debug.Log($"[BossRule] The arena {path} follows the room's: {step} {progress.Kicked}");
        }
    }

    // Starting a BattleScene closes its gates immediately. Use the same trigger shapes as the vanilla entry check,
    // while preserving scripted starts in arenas with no enabled entry trigger.
    private static bool LocalHeroCanStart(BattleScene battle) {
        var hero = HeroController.SilentInstance;
        if (hero == null || !hero.isHeroInPosition) return false;

        var box = battle.GetComponent<BoxCollider2D>();
        var polygon = battle.GetComponent<PolygonCollider2D>();
        bool EnabledTrigger(Collider2D? collider) => collider != null && collider.enabled && collider.isTrigger;
        var hasBox = EnabledTrigger(box);
        var hasPolygon = EnabledTrigger(polygon);
        if (!hasBox && !hasPolygon) return true;

        foreach (var collider in hero.GetComponents<Collider2D>()) {
            if (!collider.enabled) continue;
            if (hasBox && box.Distance(collider).isOverlapped ||
                hasPolygon && polygon.Distance(collider).isOverlapped) return true;
        }

        return false;
    }

    /// <summary>
    /// The switch the twin turns off (a skipped bool method returns false): a following game's arena runs on its own, as
    /// before 0.3.21.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static bool Follows() => true;

    private static bool Following(BattleScene battle) {
        var room = GameManager.SilentInstance?.sceneName;
        return room != null && ArenaWins.NotSceneHost?.Invoke() == true && ArenaWave.Tracks(room, ArenaWins.CatalogRoom?.Invoke(room)) &&
               Follows() && HostWave.TryGetValue(PathOf(battle.transform), out var wave) && wave < battle.waves.Count;
    }

    private static void SendWave(BattleScene battle, int wave) {
        var room = GameManager.SilentInstance?.sceneName;
        if (room == null || ArenaWins.SceneHost?.Invoke() != true || !ArenaWave.Tracks(room, ArenaWins.CatalogRoom?.Invoke(room))) return;
        try {
            // Wave zero also signals that the gates have closed. Later waves are
            // only advertised after the game has updated currentWave.
            if (!StartGate.BattleStarted(battle) || wave != battle.currentWave) return;
            ArenaWins.Send?.Invoke(room, Prefix + ArenaWave.Message(PathOf(battle.transform), wave));
        } catch (InvalidOperationException e) {
            // SSMP's connection closed before its disconnect reached this frame (as ArenaWins)
            Debug.Log($"[BossRule] An arena's wave was not sent: {e.Message}");
        }
    }

    private static void NewRoom(string? room) {
        if (room != _room) ResetVisit(room);
    }

    internal static void ResetVisit(string? room) {
        _nextLook = _nextSend = 0;
        _room = room;
        HostWave.Clear();
        // Time spent following another game is not evidence of a local stall.
        foreach (var battle in Object.FindObjectsByType<BattleScene>(FindObjectsSortMode.None)) {
            if (!Spawns.TryGetValue(battle, out var spawns)) continue;
            foreach (var spawn in spawns.Values) {
                spawn.Entry = null;
                spawn.WaitingSince = null;
                spawn.OutsideLastCheck = false;
            }
        }
    }

    private static string PathOf(Transform t) => t.parent == null ? t.name : PathOf(t.parent) + "/" + t.name;
}
