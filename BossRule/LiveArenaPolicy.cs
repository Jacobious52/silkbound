using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using BepInEx.Logging;
using UnityEngine;
using HarmonyLib;
using BepInEx;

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
    internal sealed class Module {
        public readonly string Hash;
        private readonly byte[]? _image;
        public Assembly? Assembly { get; private set; }
        public IArenaEscapePolicy? Policy { get; private set; }

        public Module(string hash, byte[]? image) { Hash = hash; _image = image; }

        public void Prepare() {
            if (_image == null || Assembly != null) return;
            var assembly = System.Reflection.Assembly.Load(_image);
            var type = assembly.GetExportedTypes().SingleOrDefault(t =>
                typeof(IArenaEscapePolicy).IsAssignableFrom(t) && !t.IsAbstract);
            if (type == null && !assembly.GetTypes().Any(t => t.IsDefined(typeof(HarmonyPatch), false)))
                throw new InvalidDataException("No arena policy or Harmony patches in module");
            Policy = type == null ? null : (IArenaEscapePolicy)Activator.CreateInstance(type);
            Assembly = assembly;
        }
    }
    internal static readonly Module Default = new(ReloadAgreement.BuiltIn, null);
    internal static Module Current { get; private set; } = Default;
    private static readonly Harmony Hooks = new("bossrule.debug.live");
    public static string Revision { get; private set; } = ReloadAgreement.BuiltIn;

    public static void Init(ManualLogSource log) {
        _path = Path.Combine(Paths.ConfigPath, "SilkboundLive", "fix.module");
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        _log = log;
        _log.LogInfo("[LIVE] Shift+F8 stages BepInEx/config/SilkboundLive/fix.module");
    }

    // Only a local F8 reads a module. A network message can never specify a file or supply bytes.
    public static Module Stage() {
        byte[] bytes;
        try { bytes = File.ReadAllBytes(_path); }
        catch (FileNotFoundException) { return Default; }
        using var sha = SHA256.Create();
        var hash = BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "");
        if (hash == Revision) return Current;
        return new(hash, bytes);
    }

    public static bool Activate(Module next) {
        if (Revision == next.Hash) return true;
        try {
            next.Prepare();
            Hooks.UnpatchSelf();
            if (next.Assembly != null) Hooks.PatchAll(next.Assembly);
            _active = next.Policy;
            Current = next;
            Revision = next.Hash;
            _log?.LogInfo($"[LIVE] Active revision {Revision}");
            return true;
        } catch (Exception e) {
            // The coordinator retains the last agreed image for rollback, even if the staged file changed.
            Revision = "apply-failed";
            _log?.LogWarning($"[LIVE] Activation failed ({e.GetType().Name})");
            return false;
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
