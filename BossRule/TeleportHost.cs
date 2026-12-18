using SSMP.Api.Client;
using SSMP.Api.Command;
using SSMP.Api.Command.Client;
using UnityEngine;

namespace BossRule;

// In a listen-server game the host connects first. Room authority can move
// between players, so never use IsSceneHost to select a teleport target.
internal sealed class TeleportHost : IClientCommand, ICommandWithDescription {
    private readonly IClientApi _api;
    private readonly System.Func<bool> _connected;

    public TeleportHost(IClientApi api, System.Func<bool> connected) {
        _api = api;
        _connected = connected;
    }

    public string Trigger => "/tphost";
    public string[] Aliases => [];
    public string Description => "Move to the session host in the same room.";

    public void Execute(string[] arguments) {
        var chat = _api.UiManager.ChatBox;
        if (arguments.Length != 1) {
            chat.AddMessage("Usage: /tphost");
            return;
        }
        var hero = HeroController.SilentInstance;
        if (!_connected() || hero == null || hero.Body == null || !hero.isHeroInPosition ||
            hero.cState.dead || hero.cState.transitioning || hero.cState.hazardRespawning ||
            hero.cState.hazardDeath || hero.controlReqlinquished || Rebind.IsDown || Spectate.Watching ||
            PlayerData.instance == null || PlayerData.instance.health <= 0) {
            chat.AddMessage("Wait until you're alive and in control before using /tphost.");
            return;
        }
        const ushort hostId = 0;
        var host = _api.ClientManager.GetPlayer(hostId);
        if (host == null || !host.IsInLocalScene || host.PlayerObject == null ||
            !host.PlayerObject.activeInHierarchy || Rebind.IsDowned(hostId) || Spectate.IsWatching(hostId)) {
            chat.AddMessage("The host must be another active player in this room.");
            return;
        }
        var target = host.PlayerObject.transform.position;
        if (!TeleportRule.ValidPosition(target.x, target.y)) {
            chat.AddMessage("The host's position isn't ready yet.");
            return;
        }
        target.z = hero.transform.position.z;
        hero.Body.linearVelocity = Vector2.zero;
        hero.Body.position = target;
        hero.transform.position = target;
        var camera = GameManager.SilentInstance?.cameraCtrl;
        if (camera != null) camera.PositionToHeroInstant(true);
        chat.AddMessage("Moved to the host.");
    }
}
