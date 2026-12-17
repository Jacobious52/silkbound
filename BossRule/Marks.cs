using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using BepInEx.Configuration;
using BepInEx.Logging;
using HutongGames.PlayMaker;
using SSMP.Api.Client;
using UnityEngine;

namespace BossRule;

/// <summary>
/// The mark key: on a friend night a player marks a moment that looks wrong, and every connected game writes what it
/// shows then (a screenshot and a record) under the same mark, in BossRule\marks\&lt;id&gt;\ in its game folder.
/// </summary>
internal static class Marks {
    /// <summary>
    /// The copied actions of the last 10 s, filled by the patches on SSMP's two copy dispatchers.
    /// </summary>
    private static readonly RecentActions Recent = new();

    private static ConfigEntry<KeyboardShortcut>? _key;
    private static ManualLogSource? _log;
    private static string _folder = "";
    private static IClientApi? _api;
    private static Action<Mark>? _send;
    private static float _lastPress = -10f;

    public static void Init(ConfigFile config, ManualLogSource log, string pluginFolder) {
        _key = config.Bind("Mark", "Key", new KeyboardShortcut(KeyCode.F9),
            "Marks this moment in every player's game: a screenshot and a record in BepInEx\\plugins\\BossRule\\marks");
        _log = log;
        _folder = Path.Combine(pluginFolder, "marks");
        SharedReports.Init(_folder, log);
    }

    public static void Connect(IClientApi api, Action<Mark> send) {
        _api = api;
        _send = send;
    }

    /// <summary>
    /// Once per frame, from the plugin: a press of the key while connected marks this moment.
    /// </summary>
    public static void Tick(bool connected) {
        if (!connected || _api == null || _key == null || !_key.Value.IsDown()) return;
        // a second press within 1 s is the same moment
        if (Time.realtimeSinceStartup - _lastPress < 1f) return;
        _lastPress = Time.realtimeSinceStartup;

        var presser = _api.ClientManager.Username;
        var id = Guid.NewGuid().ToString("N");
        SendsMark(new Mark { Id = id, By = presser });
    }

    [MethodImpl(MethodImplOptions.NoInlining)] // a check's twin switches it off with a patch
    public static void SendsMark(Mark mark) => _send?.Invoke(mark);

    /// <summary>
    /// Another player's mark, from the server: its id and name come from another game, so are made safe as names here,
    /// and a flood of them is one moment.
    /// </summary>
    public static void Received(Mark mark) {
        if (_api == null || !Guid.TryParseExact(mark.Id, "N", out _) || !SharedReports.Open(mark.Id, mark.Peers)) return;
        _api.UiManager.ChatBox.AddMessage($"F9 {mark.Id}: collecting {mark.Peers} player reports");
        Write(mark.Id, MarkRecord.Safe(mark.By));
    }

    /// <summary>
    /// SSMP's copy dispatcher made data of an action this game runs (EntityFsmActions.GetNetworkDataFromAction).
    /// </summary>
    public static void SentPostfix(FsmStateAction action, bool __result) {
        if (__result) Add("sent", action);
    }

    /// <summary>
    /// SSMP's copy dispatcher applies an action on a copy here (EntityFsmActions.ApplyNetworkDataFromAction).
    /// </summary>
    public static void AppliedPrefix(FsmStateAction action) => Add("applied", action);

    private static void Add(string way, FsmStateAction action) =>
        Recent.Add(Time.realtimeSinceStartup, way, action.Owner != null ? action.Owner.name : "", action.Fsm?.Name ?? "",
            action.State?.Name ?? "", action.GetType().Name);

    private static void Write(string id, string by) {
        var scene = GameManager.SilentInstance != null ? GameManager.SilentInstance.sceneName : null;
        var player = _api!.ClientManager.Username;
        var now = Time.realtimeSinceStartup;
        try {
            var dir = Path.Combine(_folder, id);
            Directory.CreateDirectory(dir);
            var file = MarkRecord.Safe(player) is { Length: > 0 } safe ? safe : "player";
            TryCapture(id, "screenshot", () => ScreenCapture.CaptureScreenshot(Path.Combine(dir, file + ".png")));
            var enemies = new List<MarkEnemy>();
            TryCapture(id, "enemies", () => CollectEnemies(id, enemies));
            var actions = Recent.Since(now);
            TryCapture(id, "shared report", () => SharedReports.Capture(id, scene, _api.ClientManager.IsSceneHost, enemies, actions, now));
            File.WriteAllText(Path.Combine(dir, file + ".json"),
                MarkRecord.Json(id, by, player, DateTimeOffset.Now, scene, Players(scene), enemies, actions, now));
            _log!.LogInfo($"[MARK] {id} by {by} in {scene}");
        } catch (Exception e) {
            // a mark must not break the night (a full disk, a locked folder)
            _log!.LogWarning($"[MARK] {id} not written: {e}");
        }
    }

    /// <summary>
    /// This hero and SSMP's other players: those outside this room without a scene or position.
    /// </summary>
    private static List<MarkPlayer> Players(string? scene) {
        var players = new List<MarkPlayer>();
        if (HeroController.SilentInstance != null) {
            var p = HeroController.SilentInstance.transform.position;
            players.Add(new MarkPlayer(_api!.ClientManager.Username, scene, p.x, p.y));
        }

        foreach (var other in _api!.ClientManager.Players) {
            var container = other.IsInLocalScene ? other.PlayerContainer : null;
            players.Add(container != null
                ? new MarkPlayer(other.Username, scene, container.transform.position.x, container.transform.position.y)
                : new MarkPlayer(other.Username, null, null, null));
        }

        return players;
    }

    /// <summary>
    /// Each active enemy in the loaded scenes, with its FSMs' active states.
    /// </summary>
    private static void CollectEnemies(string id, List<MarkEnemy> enemies) {
        foreach (var h in UnityEngine.Object.FindObjectsByType<HealthManager>(FindObjectsSortMode.None)) {
            if (h == null) continue;
            var fsms = new Dictionary<string, string?>();
            foreach (var fsm in h.GetComponents<PlayMakerFSM>()) {
                TryCapture(id, "enemy FSM", () => fsms.TryAdd(fsm.FsmName, fsm.ActiveStateName));
            }
            var p = h.transform.position;
            var enemy = new MarkEnemy(PathOf(h.transform), h.hp, p.x, p.y, fsms, p.z);
            TryCapture(id, "enemy animation", () => {
                var animator = h.GetComponentInChildren<tk2dSpriteAnimator>(true);
                if (animator != null)
                    enemy = enemy with { Clip = animator.CurrentClip?.name, Frame = animator.CurrentFrame,
                        RendererEnabled = animator.GetComponent<Renderer>()?.enabled };
            });
            if (h.name is "Head" or "Head(Clone)" && h.transform.Find("Head Collider Submerge") != null) {
                TryCapture(id, "whale hitboxes", () => {
                    var boxes = h.GetComponentsInChildren<Collider2D>(true).Select(box => {
                        var bounds = box.bounds;
                        return new MarkBox(box.name, box.gameObject.activeInHierarchy, box.enabled,
                            box.gameObject.layer, bounds.center.x, bounds.center.y, bounds.size.x, bounds.size.y);
                    }).ToList();
                    enemy = enemy with { Invincible = h.IsInvincible,
                        InvincibleFromDirection = h.InvincibleFromDirection, HeadBoxes = boxes };
                });
            }
            if (h.name is "Bay Pirate Hulk Kelp Variant" or "Bay Pirate Hulk Kelp Variant(Clone)") {
                TryCapture(id, "crew combat", () => {
                    var original = SSMP.Game.Client.Entity.Entity.OriginalOf(h.gameObject) ?? h.gameObject;
                    var battle = original.GetComponentInParent<BattleScene>(true);
                    var box = h.GetComponent<BoxCollider2D>();
                    enemy = enemy with {
                        Invincible = h.IsInvincible, InvincibleFromDirection = h.InvincibleFromDirection,
                        WaitingForWave = SSMP.Game.Client.Entity.Entity.WaitingForCrewWave(h.gameObject),
                        RunnerWave = battle == null ? null : SSMP.Game.Client.Entity.Component.CrewCombatComponent.Observed(battle),
                        CrewBody = box == null ? null : new MarkBox(box.name, box.gameObject.activeInHierarchy,
                            box.enabled, box.gameObject.layer, box.bounds.center.x, box.bounds.center.y,
                            box.bounds.size.x, box.bounds.size.y)
                    };
                });
            }
            enemies.Add(enemy);
        }
    }

    private static void TryCapture(string id, string section, Action capture) {
        try {
            capture();
        } catch (Exception e) {
            _log?.LogWarning($"[MARK] {id} failed to capture {section}: {e}");
        }
    }

    private static string PathOf(Transform t) => t.parent == null ? t.name : PathOf(t.parent) + "/" + t.name;
}
