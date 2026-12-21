using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using BepInEx.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace BossRule;

internal static class SharedReports {
    private sealed class CaptureState {
        public bool Opened;
        public int Expected;
        public bool LocalSaved;
        public readonly Dictionary<ushort, ReportParts> Incoming = new();
        public readonly Dictionary<ushort, byte[]> Complete = new();
        public readonly HashSet<ushort> Written = new();
    }

    public static Action<ReportPart>? Send;
    public static Action<string>? Notify;
    private static readonly Dictionary<string, CaptureState> Captures = new();
    private static readonly Queue<string> Order = new();
    private static readonly Queue<ReportPart> Outgoing = new();
    private static readonly Queue<(float time, string kind)> Events = new();
    private static string _folder = "";
    private static ManualLogSource? _log;
    private static float _next;

    public static void Init(string folder, ManualLogSource log) {
        _folder = folder;
        _log = log;
        BepInEx.Logging.Logger.Listeners.Add(DiagnosticLog.Instance);
        Application.logMessageReceived += OnLog;
    }

    // Only known categories enter the shared timeline. Raw logs may contain chat, paths and account IDs.
    private static void OnLog(string message, string stack, LogType type) {
        string? kind = type switch {
            LogType.Exception => "Unity exception",
            LogType.Error => "Unity error",
            _ when message.StartsWith("[BossRule] Arena wave made:") => "wave requested",
            _ when message.StartsWith("[BossRule] ArenaFollow received: Arena Wave:") => "wave received",
            _ when message.StartsWith("[BossRule] ArenaFollow sent: Arena Wave:") => "wave sent",
            _ when message.StartsWith("[BossRule] Resolving escaped arena enemy") => "escaped enemy recovery",
            _ => null
        };
        if (kind == null) return;
        if (Events.Count >= 128) Events.Dequeue();
        Events.Enqueue((Time.realtimeSinceStartup, kind));
    }

    private static CaptureState State(string id) {
        if (Captures.TryGetValue(id, out var state)) return state;
        if (Order.Count >= 8) Captures.Remove(Order.Dequeue());
        Order.Enqueue(id);
        return Captures[id] = new CaptureState();
    }

    public static bool Open(string id, int expected) {
        var state = State(id);
        if (state.Opened) return false;
        state.Opened = true;
        state.Expected = expected;
        foreach (var peer in state.Complete.Keys.ToArray()) SavePeer(id, state, peer);
        return true;
    }

    public static void Capture(string id, string? scene, bool host, List<MarkEnemy> enemies,
        List<CopiedAction> actions, float now) {
        var hero = HeroController.SilentInstance;
        var report = new JObject {
            ["logs"] = JArray.FromObject(DiagnosticLog.Instance.Snapshot()),
            ["utc"] = DateTime.UtcNow.ToString("O"),
            ["frame"] = Time.frameCount,
            ["hero"] = hero == null ? null : JObject.FromObject(new { hero.acceptingInput, hero.controlReqlinquished,
                hero.cState.transitioning, hero.cState.dead, hero.cState.hazardRespawning, locks = hero.HeroLockState.ToString(),
                health = PlayerData.instance?.health, downed = Rebind.IsDown,
                isInvincible = PlayerData.instance?.isInvincible, invulnerable = hero.cState.Invulnerable,
                damageMode = hero.damageMode.ToString(), canTakeDamage = hero.CanTakeDamage(),
                hero.cState.recoiling, hero.cState.hazardDeath, transitionState = hero.transitionState.ToString(),
                x = hero.transform.position.x, y = hero.transform.position.y }),
            ["build"] = BossRulePlugin.Version, ["mark"] = id, ["scene"] = scene, ["sceneHost"] = host,
            ["arenas"] = JArray.FromObject(UnityEngine.Object.FindObjectsByType<BattleScene>(FindObjectsSortMode.None)
                .Select(b => new { b.name, started = StartGate.BattleStarted(b), completed = StartGate.BattleCompleted(b),
                    b.currentWave, b.currentEnemies, b.enemiesToNext, waveStatus = ArenaWaves.WaveStatus(b),
                    waves = b.waves?.Select(w => w == null ? null : new { w.name, children = w.transform.childCount }) })),
            ["enemies"] = JArray.FromObject(enemies),
            ["timeline"] = JArray.FromObject(Events.Select(e => new { ago = now - e.time, e.kind })),
            ["audio"] = JArray.FromObject(UnityEngine.Object.FindObjectsByType<AudioSource>(FindObjectsSortMode.None)
                .Where(a => a.isPlaying && a.clip != null).Take(64)
                .Select(a => new { clip = a.clip.name, a.loop, x = a.transform.position.x, y = a.transform.position.y })),
            ["copiedActionCount"] = actions.Count,
            ["actions"] = JArray.FromObject(actions.Skip(Math.Max(0, actions.Count - 64)).Select(a =>
                new { ago = now - a.Time, a.Way, a.Fsm, a.State, a.Action }))
        };
        var bytes = Fit(report);
        var path = ReportDirectory(id);
        File.WriteAllText(Path.Combine(path, "local.json"), JObject.Parse(Encoding.UTF8.GetString(bytes)).ToString());
        var state = State(id);
        state.LocalSaved = true;
        AnnounceComplete(id, state);
        int count = (bytes.Length + ReportParts.Size - 1) / ReportParts.Size;
        if (Outgoing.Count + count > 8 * ReportParts.MaxParts) {
            _log?.LogWarning("[MARK] Report backlog full; local report saved");
            return;
        }
        for (int i = 0; i < count; i++) {
            int offset = i * ReportParts.Size;
            var part = new byte[Math.Min(ReportParts.Size, bytes.Length - offset)];
            Array.Copy(bytes, offset, part, 0, part.Length);
            Outgoing.Enqueue(new ReportPart { MarkId = id, Index = (byte)i, Count = (byte)count, Bytes = part });
        }
    }

    private static byte[] Fit(JObject report) {
        byte[] Encode() => Encoding.UTF8.GetBytes(report.ToString(Formatting.None));
        var bytes = Encode();
        foreach (var key in new[] { "actions", "audio", "timeline", "enemies", "arenas" }) {
            var rows = (JArray)report[key]!;
            while (bytes.Length > ReportParts.MaxBytes && rows.Count > 0) {
                report["truncated"] = true;
                for (int i = (rows.Count + 1) / 2; i > 0; i--) rows.RemoveAt(rows.Count - 1);
                bytes = Encode();
            }
        }
        return bytes;
    }

    public static void Tick() {
        if (Outgoing.Count == 0 || Time.realtimeSinceStartup < _next) return;
        _next = Time.realtimeSinceStartup + .08f;
        try {
            Send?.Invoke(Outgoing.Peek());
            Outgoing.Dequeue();
        } catch (InvalidOperationException) {
            // The disconnect callback clears the queue. A transient send failure retries next tick.
        }
    }

    public static void Receive(ReportPart part) {
        if (!Guid.TryParseExact(part.MarkId, "N", out _) ||
            !ReportParts.Valid(part.Index, part.Count, part.Bytes.Length)) return;
        var state = State(part.MarkId);
        if (state.Written.Contains(part.Source) || state.Complete.ContainsKey(part.Source)) return;
        if (!state.Incoming.TryGetValue(part.Source, out var parts)) {
            parts = new ReportParts(part.Count);
            state.Incoming.Add(part.Source, parts);
        }
        var bytes = parts.Add(part.Index, part.Count, part.Bytes);
        if (bytes == null) return;
        state.Incoming.Remove(part.Source);
        state.Complete.Add(part.Source, bytes);
        if (state.Opened) SavePeer(part.MarkId, state, part.Source);
    }

    private static string ReportDirectory(string id) =>
        Directory.CreateDirectory(Path.Combine(_folder, id, "shared")).FullName;

    private static void SavePeer(string id, CaptureState state, ushort peer) {
        try {
            var bytes = state.Complete[peer];
            var json = JObject.Parse(Encoding.UTF8.GetString(bytes));
            if ((string?)json["mark"] == id) {
                File.WriteAllText(Path.Combine(ReportDirectory(id), $"peer-{peer}.json"), json.ToString());
                state.Written.Add(peer);
                AnnounceComplete(id, state);
                _log?.LogInfo($"[MARK] Received peer {peer}'s report for {id}");
            }
        } catch (Exception e) {
            _log?.LogWarning($"[MARK] Could not save peer report ({e.GetType().Name})");
        }
        state.Complete.Remove(peer);
    }

    private static void AnnounceComplete(string id, CaptureState state) {
        if (state.LocalSaved && state.Written.Count + 1 == state.Expected)
            Notify?.Invoke($"F9 {id}: all {state.Expected} reports saved in marks/{id}/shared");
    }

    public static void Reset() {
        Captures.Clear();
        Order.Clear();
        Outgoing.Clear();
        Events.Clear();
        DiagnosticLog.Instance.Dispose();
        _next = 0;
    }
}
