using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using BepInEx.Logging;
using UnityEngine;
using HarmonyLib;

namespace BossRule;

// This contract is deliberately small: policies decide whether an observed enemy escaped.
// Arena ownership, death handling and network messages remain in the loaded plugin.
public interface IArenaEscapePolicy {
    bool Escaped(float dx, float dy, float roomWidth, float roomHeight);
}

internal static class LiveArenaPolicy {
    private static string _path = "";
    private static ManualLogSource? _log;
    private static IArenaEscapePolicy? _active;
    private static Assembly? _module;
    private static readonly Harmony Hooks = new("bossrule.debug.live");
    public static string Revision { get; private set; } = "built-in";

    public static void Init(string folder, ManualLogSource log) {
        _path = Path.Combine(folder, "live", "fix.module");
        _log = log;
        Reload();
    }

    public static void Tick() {
        if (Input.GetKeyDown(KeyCode.F8)) Reload();
    }

    private static void Reload() {
        try {
            if (!File.Exists(_path)) {
                if (_module != null) Hooks.UnpatchSelf();
                _module = null;
                _active = null;
                Revision = "built-in";
                _log?.LogInfo("[LIVE] Built-in arena policy active");
                return;
            }
            var bytes = File.ReadAllBytes(_path);
            using var sha = SHA256.Create();
            var hash = BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "");
            if (hash == Revision) return;
            var candidate = Assembly.Load(bytes);
            var type = candidate.GetExportedTypes().SingleOrDefault(t =>
                typeof(IArenaEscapePolicy).IsAssignableFrom(t) && !t.IsAbstract);
            var next = type == null ? null : (IArenaEscapePolicy)Activator.CreateInstance(type);
            if (type == null && !candidate.GetTypes().Any(t => t.IsDefined(typeof(HarmonyPatch), false)))
                throw new InvalidDataException("No arena policy or Harmony patches in module");
            if (_module != null) Hooks.UnpatchSelf();
            try {
                Hooks.PatchAll(candidate);
            } catch {
                Hooks.UnpatchSelf();
                if (_module != null) Hooks.PatchAll(_module);
                throw;
            }
            _module = candidate;
            _active = next;
            Revision = hash;
            _log?.LogInfo($"[LIVE] Activated arena policy {hash}");
        } catch (Exception e) {
            _log?.LogWarning($"[LIVE] Reload failed ({e.GetType().Name}); active policy: {Revision}");
        }
    }

    public static bool Escaped(float dx, float dy, float width, float height) {
        if (_active != null) {
            try { return _active.Escaped(dx, dy, width, height); }
            catch (Exception e) {
                _log?.LogWarning($"[LIVE] Policy failed ({e.GetType().Name}); using built-in recovery");
                _active = null;
                Revision += "/built-in-policy";
            }
        }
        return ArenaWave.Escaped(dx, dy, width, height);
    }
}
