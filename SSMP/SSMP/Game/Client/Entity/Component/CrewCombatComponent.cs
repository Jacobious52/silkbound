using System.Runtime.CompilerServices;
using SSMP.Networking.Client;
using SSMP.Networking.Packet.Data;
using UnityEngine;

namespace SSMP.Game.Client.Entity.Component;

// The crew boss is present from the intro. Its clone can join mid-attack, before the
// local BattleScene finishes its start delays. Keep combat state tied to the runner.
internal sealed class CrewCombatComponent : EntityComponent {
    private static readonly ConditionalWeakTable<BattleScene, CrewCombatComponent> ByBattle = new();
    private readonly BattleScene _battle;
    private readonly BoxCollider2D _host, _copy;
    private readonly HealthManager _source, _target;
    private float _next;
    private bool _sawFinal;
    private int _wave = -1, _announced = -1;

    internal static void Announce(BattleScene battle, int wave) {
        if (wave is >= 0 and <= 3 && ByBattle.TryGetValue(battle, out var state) && state.IsControlled)
            state._announced = wave;
    }

    public override void InitializeClient(uint sceneHostEpoch) {
        _wave = _announced = -1;
    }
    private bool _enabled, _invincible;
    private int _layer, _direction;
    private Vector2 _size, _offset;

    internal CrewCombatComponent(NetClient net, ushort id, HostClientPair<GameObject> pair,
        BattleScene battle, BoxCollider2D host, BoxCollider2D copy) : base(net, id, pair) {
        _battle = battle;
        _host = host;
        _copy = copy;
        _source = pair.Host.GetComponent<HealthManager>();
        _target = pair.Client.GetComponent<HealthManager>();
        ByBattle.AddOrUpdate(battle, this);
    }

    internal static int Observed(BattleScene battle) =>
        ByBattle.TryGetValue(battle, out var state) ? CrewWave.Confirmed(state._wave, state._announced) : -1;

    internal static bool SawFinal(BattleScene battle) =>
        ByBattle.TryGetValue(battle, out var state) && state._sawFinal;

    public override void OnUpdate() {
        if (IsControlled || !_battle || !_host || !_source || !_host.gameObject.activeInHierarchy) return;
        var wave = _battle.currentWave;
        if (wave < 0 || wave > 3) return;
        if (_wave == wave && Time.unscaledTime < _next && _enabled == _host.enabled &&
            _invincible == _source.IsInvincible && _layer == _host.gameObject.layer &&
            _direction == _source.InvincibleFromDirection && _size == _host.size && _offset == _host.offset) return;
        _next = Time.unscaledTime + 0.25f;
        _sawFinal |= wave == 3;
        _wave = wave;
        _enabled = _host.enabled;
        _invincible = _source.IsInvincible;
        _direction = _source.InvincibleFromDirection;
        _layer = _host.gameObject.layer;
        _size = _host.size;
        _offset = _host.offset;
        var data = new EntityNetworkData { Type = EntityComponentType.CrewCombat };
        data.Packet.Write((byte)wave);
        data.Packet.Write(_enabled);
        data.Packet.Write(_invincible);
        data.Packet.Write((byte)_layer);
        data.Packet.Write(_direction);
        data.Packet.Write(_size.x);
        data.Packet.Write(_size.y);
        data.Packet.Write(_offset.x);
        data.Packet.Write(_offset.y);
        SendData(data);
    }

    public override void Update(EntityNetworkData data, bool alreadyInSceneUpdate) {
        if (!IsControlled || !_battle || !_copy || !_target || data.Packet.Length != 24) return;
        var wave = data.Packet.ReadByte();
        var enabled = data.Packet.ReadBool();
        var invincible = data.Packet.ReadBool();
        var layer = data.Packet.ReadByte();
        var direction = data.Packet.ReadInt();
        var size = new Vector2(data.Packet.ReadFloat(), data.Packet.ReadFloat());
        var offset = new Vector2(data.Packet.ReadFloat(), data.Packet.ReadFloat());
        if (!CrewWave.ValidCombat(wave, layer, size.x, size.y, offset.x, offset.y)) return;
        _sawFinal |= wave == 3;
        _wave = wave;
        _copy.gameObject.layer = layer;
        _copy.size = size;
        _copy.offset = offset;
        _copy.enabled = enabled;
        _target.IsInvincible = invincible;
        _target.InvincibleFromDirection = direction;
    }

    protected override void InitializeHost() => _next = 0;

    public override void Destroy() {
        if (ByBattle.TryGetValue(_battle, out var state) && state == this) ByBattle.Remove(_battle);
    }
}
