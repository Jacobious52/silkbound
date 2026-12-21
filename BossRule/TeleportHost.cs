using System;
using System.Linq;
using SSMP.Api.Client;
using SSMP.Api.Command;
using SSMP.Api.Command.Client;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace BossRule;

// The listen-server host connects first. Room authority can move between players.
internal sealed class TeleportHost : IClientCommand, ICommandWithDescription {
    private readonly IClientApi _api;
    private readonly Func<bool> _connected;
    private readonly Action<HostTravel> _send;
    private readonly TravelRequest _travel = new();
    private IChatBox Chat => _api.UiManager.ChatBox;

    public TeleportHost(IClientApi api, Func<bool> connected, Action<HostTravel> send) {
        _api = api;
        _connected = connected;
        _send = send;
    }

    public string Trigger => "/tphost";
    public string[] Aliases => [];
    public string Description => "Travel to the session host, including across rooms.";

    private static bool Ready(HeroController hero) =>
        hero != null && hero.Body != null && hero.isHeroInPosition && !hero.cState.dead &&
        !hero.cState.transitioning && !hero.cState.hazardRespawning && !hero.cState.hazardDeath &&
        !hero.controlReqlinquished && !Rebind.IsDown && !Spectate.Watching &&
        PlayerData.instance != null && PlayerData.instance.health > 0 &&
        GameManager.SilentInstance?.GameState == GlobalEnums.GameState.PLAYING;

    public void Execute(string[] arguments) {
        if (arguments.Length != 1) { Chat.AddMessage("Usage: /tphost"); return; }
        if (_travel.Pending) { Chat.AddMessage("Travel already in progress."); return; }
        if (!_connected() || !Ready(HeroController.SilentInstance)) {
            Chat.AddMessage("Wait until you're alive and in control before using /tphost.");
            return;
        }
        var host = _api.ClientManager.GetPlayer(0);
        if (host == null) { Chat.AddMessage("No remote host found."); return; }
        if (host.IsInLocalScene) {
            if (!Move(host)) Chat.AddMessage("The host isn't ready yet.");
            return;
        }
        _send(new HostTravel { Request = _travel.Begin(Time.unscaledTime) });
        Chat.AddMessage("Checking the host's room...");
    }

    public void Receive(HostTravel packet) {
        if (!_connected()) return;
        var gm = GameManager.SilentInstance;
        var scene = SceneManager.GetActiveScene().name;
        if (packet.Guest != 0) {
            // Reply with a real entrance in the loaded room, even after a bench respawn.
            if (gm != null && Ready(HeroController.SilentInstance) && scene == gm.sceneName &&
                !SSMP.Util.SceneUtil.IsNonGameplayScene(scene)) {
                var gate = TransitionPoint.TransitionPoints
                    .Where(t => t != null && t.isActiveAndEnabled && t.gameObject.scene.name == scene &&
                        TeleportRule.NormalGate(t.gameObject.name))
                    .OrderByDescending(t => t.gameObject.name == gm.entryGateName).FirstOrDefault();
                if (gate != null) {
                    packet.Scene = scene;
                    packet.Gate = gate.gameObject.name;
                }
            }
            _send(packet);
            return;
        }

        if (!_travel.Accept(packet.Request, Time.unscaledTime)) return;
        if (gm == null || _api.ClientManager.GetPlayer(0) == null || !Ready(HeroController.SilentInstance) ||
            string.IsNullOrEmpty(packet.Scene) ||
            SSMP.Util.SceneUtil.IsNonGameplayScene(packet.Scene) || !TeleportRule.NormalGate(packet.Gate)) {
            Chat.AddMessage("No usable entrance yet. Try /tphost when both players are in control.");
            return;
        }
        _travel.Load(packet.Scene, Time.unscaledTime);
        if (scene == packet.Scene) { Entered(scene); return; }
        Chat.AddMessage("Travelling to the host...");
        gm.BeginSceneTransition(new GameManager.SceneLoadInfo { SceneName = packet.Scene, EntryGateName = packet.Gate });
    }

    public void Entered(string scene) => _travel.Entered(scene);
    public void Cancel() => _travel.Cancel();

    public void Tick() {
        if (!_travel.Pending) return;
        if (_travel.Expired(Time.unscaledTime)) {
            Cancel();
            Chat.AddMessage("Travel timed out. Check both players have 533 or later and try /tphost again.");
            return;
        }
        if (!_travel.Arrived || !Ready(HeroController.SilentInstance)) return;
        var host = _api.ClientManager.GetPlayer(0);
        if (host != null && host.IsInLocalScene && Move(host)) Cancel();
    }

    private bool Move(IClientPlayer host) {
        if (host.PlayerObject == null || !host.PlayerObject.activeInHierarchy ||
            Rebind.IsDowned(0) || Spectate.IsWatching(0)) return false;
        var target = host.PlayerObject.transform.position;
        if (!TeleportRule.ValidPosition(target.x, target.y)) return false;
        var hero = HeroController.SilentInstance;
        target.z = hero.transform.position.z;
        hero.Body.linearVelocity = Vector2.zero;
        hero.Body.position = target;
        hero.transform.position = target;
        var camera = GameManager.SilentInstance?.cameraCtrl;
        if (camera != null) camera.PositionToHeroInstant(true);
        Chat.AddMessage("Moved to the host.");
        return true;
    }
}
