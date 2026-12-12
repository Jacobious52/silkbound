using System;
using System.Linq;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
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
        public BattleWave? Pending;
    }

    private static readonly ConditionalWeakTable<BattleScene, Progress> Local = new();

    private sealed class Spawn {
        public Vector3? LocalPosition;
        public bool OutsideLastCheck;
    }

    private static readonly ConditionalWeakTable<BattleScene, Dictionary<Transform, Spawn>> Spawns = new();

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

    /// <summary>Announce the host's start and record a guest's own start before the game's start delay.</summary>
    public static void StartBattlePrefix(BattleScene __instance) {
        var room = GameManager.SilentInstance?.sceneName;
        if (room != null && ArenaWins.NotSceneHost?.Invoke() == true &&
            ArenaWins.CatalogRoom?.Invoke(room) == false && Follows() && !StartGate.BattleCompleted(__instance)) {
            NewRoom(room);
            var progress = Local.GetOrCreateValue(__instance);
            if (progress.Kicked < 0) progress.Kicked = 0;
        }

        SendWave(__instance, 0);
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
            progress.Kicked = waveNumber;
            progress.Pending = __instance.waves[waveNumber];
        }
        SendWave(__instance, waveNumber);
    }

    public static void WaveStartedPostfix(BattleWave __instance, BattleScene ___battleScene) {
        if (___battleScene != null && Local.TryGetValue(___battleScene, out var progress) &&
            progress.Pending == __instance) progress.Pending = null;
    }

    /// <summary>
    /// Prefix on <c>BattleScene.WaveEnd</c>: in a following game the arena's own count does not move its waves on (it
    /// counts SSMP's hidden originals); the scene host's waves do.
    /// </summary>
    public static bool WaveEndPrefix(BattleScene __instance) => !Following(__instance);

    /// <summary>The scene host's arena at path in room started that wave: this game's follows at the next look.</summary>
    public static void Received(string room, string text) {
        if (ArenaWave.Parse(text) is not var (path, wave) || wave < 0) return;
        NewRoom(room);
        if (!HostWave.TryGetValue(path, out var had) || wave > had) HostWave[path] = wave;
        _nextLook = 0f;
    }

    /// <summary>
    /// Once per frame: the scene host's game sends its running arenas' waves every second; a following game's arenas take
    /// their steps every 0.2 s.
    /// </summary>
    public static void Tick() {
        var room = GameManager.SilentInstance?.sceneName;
        NewRoom(room);
        if (room == null || ArenaWins.CatalogRoom?.Invoke(room) != false) return;
        if (ArenaWins.SceneHost?.Invoke() == true && Time.unscaledTime >= _nextSend) {
            _nextSend = Time.unscaledTime + 1f;
            foreach (var battle in Object.FindObjectsByType<BattleScene>(FindObjectsSortMode.None)) {
                if (battle.isActiveAndEnabled && StartGate.BattleStarted(battle) && !StartGate.BattleCompleted(battle)) {
                    ResolveEscapedEnemy(battle);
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
            if (hostWave >= battle.waves.Count) HostWave.Remove(path);
            var started = StartGate.BattleStarted(battle);
            var progress = Local.GetOrCreateValue(battle);
            var kicked = Math.Max(progress.Kicked, started ? battle.currentWave : -1);
            var step = ArenaWave.For(started, StartGate.BattleCompleted(battle), kicked, hostWave,
                started || kicked >= 0 || LocalHeroCanStart(battle), progress.Pending != null, battle.waves.Count);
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
        return room != null && ArenaWins.NotSceneHost?.Invoke() == true && ArenaWins.CatalogRoom?.Invoke(room) == false &&
               Follows() && HostWave.TryGetValue(PathOf(battle.transform), out var wave) && wave < battle.waves.Count;
    }

    private static void SendWave(BattleScene battle, int wave) {
        var room = GameManager.SilentInstance?.sceneName;
        if (room == null || ArenaWins.SceneHost?.Invoke() != true || ArenaWins.CatalogRoom?.Invoke(room) != false) return;
        try {
            ArenaWins.Send?.Invoke(room, Prefix + ArenaWave.Message(PathOf(battle.transform), wave));
        } catch (InvalidOperationException e) {
            // SSMP's connection closed before its disconnect reached this frame (as ArenaWins)
            Debug.Log($"[BossRule] An arena's wave was not sent: {e.Message}");
        }
    }

    private static void NewRoom(string? room) {
        if (room == _room) return;
        _room = room;
        HostWave.Clear();
    }

    private static string PathOf(Transform t) => t.parent == null ? t.name : PathOf(t.parent) + "/" + t.name;
}
