using SSMP.Networking.Client;
using SSMP.Networking.Packet.Data;
using SSMP.Util;
using UnityEngine;

namespace SSMP.Game.Client.Entity.Component;

// Only Head is an entity. The shell, solid body and pusher are siblings or uncles of Head,
// so replaying the head's world position alone leaves them behind on the follower.
internal sealed class WhalePoseComponent : EntityComponent {
    private readonly Transform _root, _group;
    private readonly Collider2D?[] _sources, _targets;
    private readonly float[] _sample = new float[WhalePose.Count];
    private float[]? _last, _received;
    private float _refresh;

    internal WhalePoseComponent(NetClient net, ushort id, HostClientPair<GameObject> pair)
        : base(net, id, pair) {
        _group = pair.Host.transform.parent;
        _root = _group.parent;
        _sources = Boxes(pair.Host.transform);
        _targets = Boxes(pair.Client.transform);
        MonoBehaviourUtil.Instance.OnLateUpdateEvent += Apply;
    }

    private static Collider2D?[] Boxes(Transform head) => [
        head.Find("Head Collider Idle")?.GetComponent<Collider2D>(),
        head.Find("Head Collider Submerge")?.GetComponent<Collider2D>()
    ];

    public override void OnUpdate() {
        if (IsControlled || !_root || !_group || !GameObject.Host || !GameObject.Host.activeInHierarchy) return;
        var head = GameObject.Host.transform;
        var local = head.localPosition;
        if (head.parent != _group || _group.parent != _root) return;
        if (head.TryGetComponent<HealthManager>(out var health) &&
            WhalePose.Displaced(local.x, local.y, health.hp)) {
            SSMP.Logging.Logger.Info($"Whale mount restored from {local.x:F2},{local.y:F2}");
            head.localPosition = new Vector3(WhalePose.MountX, WhalePose.MountY, local.z);
        }
        ReadPart(_root, 0);
        ReadPart(_group, 5);
        _sample[10] = head.eulerAngles.z;
        var flags = 0;
        for (var i = 0; i < _sources.Length; i++) {
            var box = _sources[i];
            if (box == null) continue;
            if (box.gameObject.activeSelf) flags |= 1 << (2 * i);
            if (box.enabled) flags |= 2 << (2 * i);
        }
        _sample[11] = flags;
        if (Time.unscaledTime < _refresh && !BodyBox.Changed(_last, _sample)) return;
        _refresh = Time.unscaledTime + 0.25f;
        _sample.CopyTo(_last ??= new float[WhalePose.Count], 0);
        var data = new EntityNetworkData { Type = EntityComponentType.WhalePose };
        foreach (var value in _sample) data.Packet.Write(value);
        SendData(data);

        void ReadPart(Transform part, int index) {
            var offset = part.position - head.position;
            _sample[index] = offset.x;
            _sample[index + 1] = offset.y;
            _sample[index + 2] = part.eulerAngles.z;
            _sample[index + 3] = part.localScale.x;
            _sample[index + 4] = part.localScale.y;
        }
    }

    public override void Update(EntityNetworkData data, bool alreadyInSceneUpdate) {
        if (!IsControlled || data.Packet.Length != WhalePose.Count * sizeof(float)) return;
        for (var i = 0; i < _sample.Length; i++) _sample[i] = data.Packet.ReadFloat();
        if (!WhalePose.Valid(_sample)) return;
        _sample.CopyTo(_received ??= new float[WhalePose.Count], 0);
        Apply();
    }

    // Anchor both parts to the interpolated copy, even between position packets.
    private void Apply() {
        if (!IsControlled || _received is not { } pose || !_root || !_group ||
            !GameObject.Client || !GameObject.Client.activeInHierarchy || !GameObject.Host) return;
        var head = GameObject.Client.transform;
        Place(_root, 0);
        Place(_group, 5);
        head.rotation = Quaternion.Euler(0, 0, pose[10]);
        // Preserve the original local mount for a future takeover. Only the copy is rendered.
        var flags = (int)pose[11];
        for (var i = 0; i < _targets.Length; i++) {
            var box = _targets[i];
            if (box == null || _sources[i] == null) continue;
            var active = (flags & (1 << (2 * i))) != 0;
            if (box.gameObject.activeSelf != active) box.gameObject.SetActive(active);
            box.enabled = (flags & (2 << (2 * i))) != 0;
        }

        void Place(Transform part, int index) {
            var p = head.position;
            part.localScale = new Vector3(pose[index + 3], pose[index + 4], part.localScale.z);
            part.SetPositionAndRotation(new Vector3(p.x + pose[index], p.y + pose[index + 1], part.position.z),
                Quaternion.Euler(0, 0, pose[index + 2]));
        }
    }

    protected override void InitializeHost() => _last = _received = null;
    public override void InitializeClient(uint sceneHostEpoch) => _received = null;
    public override void Destroy() => MonoBehaviourUtil.Instance.OnLateUpdateEvent -= Apply;
}
