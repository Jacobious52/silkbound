using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using SSMP.Util;
using HutongGames.PlayMaker.Actions;
using SSMP.Game.Client.Entity.Action;
using SSMP.Game.Client.Entity.Component;
using SSMP.Networking.Client;
using SSMP.Game.Server;
using SSMP.Networking.Packet;
using SSMP.Networking.Packet.Data;
using MonoMod.RuntimeDetour;
using UnityEngine;
using UnityEngine.SceneManagement;
using Logger = SSMP.Logging.Logger;
using Object = UnityEngine.Object;

#pragma warning disable CS8604 // Possible null reference argument.
#pragma warning disable CS8625 // Cannot convert null literal to non-nullable reference type.
#pragma warning disable CS0618 // Type or member is obsolete

namespace SSMP.Game.Client.Entity;

/// <summary>
/// Manager class that handles entity creation, updating, networking and destruction.
/// </summary>
internal class EntityManager {
    /// <summary>
    /// The net client for networking.
    /// </summary>
    private readonly NetClient _netClient;

    /// <summary>
    /// Dictionary mapping entity IDs to their respective entity instances.
    /// </summary>
    private readonly Dictionary<ushort, Entity> _entities;

    private readonly List<EntitySpawnDetails> _startupSpawns = [];

    /// <summary>
    /// Latest buffered unreliable update for each entity, waiting on entity registration or role assignment.
    /// </summary>
    private readonly Dictionary<ushort, EntityUpdate> _pendingEntityUpdates;

    /// <summary>
    /// Buffered reliable updates waiting on entity registration or role assignment, (coop) each with when it was
    /// first buffered (LateSpawns).
    /// </summary>
    private readonly Queue<(ReliableEntityUpdate Update, bool AlreadyInScene, float Since)> _pendingReliableUpdates;

    /// <summary>
    /// Maximum reliable updates that can be buffered because packet collections encode their item count as a ushort.
    /// </summary>
    private const int MaxPendingReliableUpdates = ushort.MaxValue;

    /// <summary>
    /// (coop) The rest of a reliable update that waits for the next frame with its death (Entity.UpdateData), and its
    /// entity's updates behind it, in order, each with the frame it waits from.
    /// </summary>
    private readonly List<(ReliableEntityUpdate Update, bool AlreadyInScene, int Frame)> _held = [];

    /// <summary>
    /// Detour hook for intercepting FSM queries targeting inactive game objects.
    /// </summary>
    private Hook? _findGameObjectHook;

    // Both flags are set together in InitializeSceneHost / InitializeSceneClient.
    public bool IsSceneHost { get; private set; }

    /// <summary>
    /// Raised with the new value each time the scene role is set, after the entities follow it.
    /// </summary>
    public event Action<bool>? SceneHostChangedEvent;

    /// <summary>
    /// Whether the client's role (host vs client) has been determined for the current scene.
    /// </summary>
    private bool _sceneRoleDetermined;
    private readonly RoomAssignment _assignment = new();

    internal void TransferRole(uint epoch, bool demote) => ApplyTransfer(_assignment.Transfer(epoch, demote));
    internal void FinishEntry(uint epoch) => ApplyTransfer(_assignment.Enter(epoch));

    private void ApplyTransfer((uint Epoch, bool Demote)? transfer) {
        if (transfer is not { } role) return;
        if (role.Demote) InitializeSceneClient(role.Epoch);
        else if (!IsSceneHost) BecomeSceneHost(role.Epoch);
    }

    /// <summary>
    /// Gets all currently registered active entities.
    /// </summary>
    public Dictionary<ushort, Entity>.ValueCollection ActiveEntities => _entities.Values;

    /// <summary>
    /// (Silkbound) Who runs each entity the server handed on (EntityRunners): what this game was told (kind), the
    /// runner (or EntityRunners.SceneHost) and the epoch. Absent: the scene host, as before.
    /// </summary>
    private readonly Dictionary<ushort, (byte Kind, ushort Runner, uint Epoch)> _runners = new();

    /// <summary>(Silkbound) Whether this game runs the entity: handed to it, or the scene host's and this game hosts.</summary>
    public bool Runs(Entity entity) {
        var kind = _runners.TryGetValue(entity.Id, out var runner) ? runner.Kind : EntityRunners.HostRuns;
        return kind == EntityRunners.YouRun || kind == EntityRunners.HostRuns && IsSceneHost;
    }

    /// <summary>
    /// (Silkbound) Asks the server to hand an entity this game runs to another player (or back to the scene host:
    /// EntityRunners.SceneHost), and follows it at once, so the request goes after the entity's last updates and no two
    /// games run it. A refusal hands it back (ApplyRunner).
    /// </summary>
    internal void RequestRunner(Entity entity, ushort requested) {
        var data = new EntityNetworkData { Type = EntityComponentType.Runner };
        data.Packet.Write(requested);
        _netClient.UpdateManager.AddEntityData(entity.Id, data);
        Logger.Info($"(coop) runner: {entity.Id} {entity.Type} asked for " +
                    $"{(requested == EntityRunners.SceneHost ? "host" : "player " + requested)}");
        var epoch = _runners.TryGetValue(entity.Id, out var was) ? was.Epoch : 0u;
        _runners[entity.Id] = (requested == EntityRunners.SceneHost ? EntityRunners.HostRuns : EntityRunners.OtherRuns,
            requested, epoch);
        entity.MakeFollower(epoch);
    }

    /// <summary>
    /// (Silkbound) The server's answer on who runs an entity: this game takes it over, lets it go, or (another game's
    /// run changed hands) follows the new runner from its first update.
    /// </summary>
    private void ApplyRunner(Entity entity, EntityNetworkData answer) {
        var packet = new Packet(answer.Packet.ToArray());
        var kind = packet.ReadByte();
        var runner = packet.ReadUShort();
        var epoch = packet.ReadUInt();
        var had = _runners.TryGetValue(entity.Id, out var was);
        if (had && epoch < was.Epoch) return;

        var ran = Runs(entity);
        // (Silkbound) a player who handed it back is not handed it again at once (GrabHandover.PingPongGuard)
        if (had && was.Kind == EntityRunners.OtherRuns && kind == EntityRunners.HostRuns) {
            _handedBack[entity.Id] = (was.Runner, Time.unscaledTime);
        }

        _runners[entity.Id] = (kind, runner, epoch);
        var runs = Runs(entity);
        var fresh = StartsOver(entity);
        _runnerHeld.Remove(entity.Id);
        _sentHeld.Remove(entity.Id);
        Logger.Info($"(coop) runner: {entity.Id} {entity.Type} -> " +
                    $"{(kind == EntityRunners.YouRun ? "you" : runner == EntityRunners.SceneHost ? "host" : "player " + runner)} (epoch {epoch})");
        if (runs && !ran) entity.MakeHost(epoch, fresh);
        else if (!runs && ran) entity.MakeFollower(epoch);
        else if (!runs && (!had || epoch != was.Epoch)) entity.InitializeClient(epoch);
    }

    /// <summary>(Silkbound) The player's ID of a remote figure (PlayerManager.PlayerIdOf), set by the client manager.</summary>
    internal static Func<GameObject, ushort?>? PlayerIdOf;

    // (Silkbound) the grab enemies' hand-overs (GrabHandover): the next look, whom each picks since when, when it last
    // picked this game's hero, and who handed it back when
    private float _nextGrabCheck;
    private readonly Dictionary<ushort, (ushort Player, float Since)> _picked = new();
    private readonly Dictionary<ushort, float> _pickedMe = new();
    private readonly Dictionary<ushort, (ushort Player, float At)> _handedBack = new();

    // (Silkbound) whether the hero of the game that runs each grab enemy is held, as that game last said (a takeover
    // after it left held starts the enemy over: GrabHandover.StartsOver), and what this game last said of its own
    private readonly Dictionary<ushort, bool> _runnerHeld = new();
    private readonly Dictionary<ushort, bool> _sentHeld = new();

    /// <summary>(Silkbound) Whether a takeover of the entity starts it over (<see cref="GrabHandover.StartsOver"/>).</summary>
    private bool StartsOver(Entity entity) =>
        GrabHandover.StartsOver(entity.IsGrabCapable, _runnerHeld.TryGetValue(entity.Id, out var held) && held);

    /// <summary>
    /// (Silkbound) A grab enemy's grab asks only the local hero (docs/superpowers/specs/2026-12-04-grab-handover-design.md):
    /// the scene host hands one that picks another player to that player's game, and that game hands it back once it
    /// picks someone else for a while, unless its hero is held.
    /// </summary>
    private void CheckGrabRunners() {
        var now = Time.unscaledTime;
        if (now < _nextGrabCheck || !_sceneRoleDetermined || HeroController.instance == null) return;
        _nextGrabCheck = now + GrabHandover.CheckEvery;
        var hero = HeroController.instance.gameObject;

        // a barnacle's hold takes input without relinquishing control: either one is held
        var controller = HeroController.instance;
        var held = controller.controlReqlinquished || !controller.acceptingInput;
        var leaving = controller.cState.transitioning || global::GameManager.instance.IsInSceneTransition;
        foreach (var entity in _entities.Values.ToList()) {
            if (!entity.IsGrabCapable || entity.Object.Host == null || !Runs(entity)) {
                _picked.Remove(entity.Id);
                _pickedMe.Remove(entity.Id);
                continue;
            }

            // a dead one stays where it died: handed on, its corpse showed as a live copy in the other game (grab Kill);
            // its word still goes out first, or a spent one's last "held" stood and a takeover revived it
            var gone = !entity.Object.Host.activeInHierarchy ||
                       entity.Object.Host.TryGetComponent<HealthManager>(out var health) &&
                       GrabHandover.Done(health.GetIsDead(), health.hp);
            var heldWord = GrabHandover.HeldWord(held, leaving, controller.cState.dead, gone);
            if (heldWord is { } saying && (!_sentHeld.TryGetValue(entity.Id, out var said) || said != saying)) {
                _sentHeld[entity.Id] = saying;
                var word = new EntityNetworkData { Type = EntityComponentType.RunnerHeld };
                word.Packet.Write(saying);
                _netClient.UpdateManager.AddEntityData(entity.Id, word);
                Logger.Info($"(coop) held: {entity.Id} {entity.Type} says {saying}");
            }

            if (gone) {
                _picked.Remove(entity.Id);
                _pickedMe.Remove(entity.Id);
                continue;
            }

            var target = PlayerTargetRegistry.GetTrackedPlayerRoot(GamePatcher.PickOf(entity.Object.Host));
            if (IsSceneHost) {
                if ((target != null && target != hero ? PlayerIdOf?.Invoke(target) : null) is not { } id) {
                    _picked.Remove(entity.Id);
                    continue;
                }

                if (!_picked.TryGetValue(entity.Id, out var picked) || picked.Player != id) {
                    _picked[entity.Id] = picked = (id, now);
                }

                var sinceHandedBack = _handedBack.TryGetValue(entity.Id, out var back) && back.Player == id
                    ? now - back.At
                    : float.MaxValue;
                if (!GrabHandover.HandsOver(now - picked.Since, sinceHandedBack, held)) continue;
                _picked.Remove(entity.Id);
                HandWithFamily(entity, id);
            } else {
                if (target == hero || !_pickedMe.ContainsKey(entity.Id)) _pickedMe[entity.Id] = now;
                if (!GrabHandover.HandsBack(now - _pickedMe[entity.Id], held)) {
                    continue;
                }

                _pickedMe.Remove(entity.Id);
                HandWithFamily(entity, EntityRunners.SceneHost);
            }
        }
    }

    /// <summary>
    /// (Silkbound) Hands an entity on with the entities its original holds or is held by (a boss's parts), so one game
    /// runs them all. A scene root holding it does not count (rooms group unrelated enemies under one object); its own
    /// parts always do.
    /// </summary>
    private void HandWithFamily(Entity entity, ushort to) {
        var own = entity.Object.Host.transform;
        static bool Holds(Transform holder, Transform held) {
            for (var parent = held.parent; parent != null; parent = parent.parent) {
                if (parent == holder) return true;
            }

            return false;
        }

        foreach (var other in _entities.Values.ToList()) {
            if (other == entity || other.Object.Host == null || !Runs(other)) continue;
            var theirs = other.Object.Host.transform;
            if (Holds(own, theirs) || theirs.parent != null && Holds(theirs, own)) RequestRunner(other, to);
        }

        RequestRunner(entity, to);
    }

    /// <summary>
    /// (Silkbound) Whether this game was handed an entity whose original has this name: its own save state (a kill
    /// flag) is this game's to send, as the scene host's is for the rest.
    /// </summary>
    internal bool RunsHanded(string objectName) => _runners.Any(r => r.Value.Kind == EntityRunners.YouRun &&
        _entities.TryGetValue(r.Key, out var entity) && entity.Object.Host != null && entity.Object.Host.name == objectName);

    /// <summary>
    /// (Silkbound) The awake, living grab enemies, for the probe: "id:Type:host|you|player N@x,y" joined by " ; " (where this
    /// game shows it: its original if it runs it, else its copy).
    /// </summary>
    internal string DescribeRunners() => string.Join(" ; ", _entities.Values
        .Where(entity => entity.IsGrabCapable)
        .Select(entity => (entity, shown: Runs(entity) ? entity.Object.Host : entity.Object.Client))
        .Where(pair => pair.shown != null && pair.shown.activeInHierarchy &&
                       !(pair.shown.TryGetComponent<HealthManager>(out var health) &&
                         GrabHandover.Done(health.GetIsDead(), health.hp)))
        .Select(pair => {
            var (kind, runner, _) = _runners.TryGetValue(pair.entity.Id, out var known)
                ? known
                : (EntityRunners.HostRuns, EntityRunners.SceneHost, 0u);
            var who = kind == EntityRunners.YouRun ? "you" : runner == EntityRunners.SceneHost ? "host" : "player " + runner;
            var at = pair.shown.transform.position;
            return FormattableString.Invariant($"{pair.entity.Id}:{pair.entity.Type}:{who}@{at.x:0.0},{at.y:0.0}");
        }));

    public EntityManager(NetClient netClient) {
        _netClient = netClient;
        _entities = new Dictionary<ushort, Entity>();
        _pendingEntityUpdates = new Dictionary<ushort, EntityUpdate>();
        _pendingReliableUpdates = new Queue<(ReliableEntityUpdate, bool, float)>();
    }

    /// <summary>
    /// Initialize the entity manager by initializing the processor and action hooks.
    /// </summary>
    public void Initialize() {
        EntityProcessor.Initialize(_entities, _netClient);
    }

    /// <summary>
    /// Register the hooks for entity-related operations.
    /// </summary>
    public void RegisterHooks() {
        MonoBehaviourUtil.Instance.OnUpdateEvent += CheckGrabRunners;
        FsmActionHooks.RegisterHooks();
        MusicComponent.RegisterHooks();
        // (coop, 0.3.23) a room's random child pick leaves out SSMP's copies (Crawl_03's Crypt Worms)
        RandomChildPicks.Register();

        EntityFsmActions.EntitySpawnEvent += OnGameObjectSpawned;
        SceneManager.sceneLoaded += OnSceneLoaded;
        SceneManager.activeSceneChanged += OnSceneChanged;

        _findGameObjectHook = new Hook(
            typeof(FindGameObject).GetMethod(
                nameof(FindGameObject.OnEnter),
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance
            ),
            OnFindGameObject
        );
    }

    /// <summary>
    /// Deregister the hooks for entity-related operations.
    /// </summary>
    public void DeregisterHooks() {
        MonoBehaviourUtil.Instance.OnUpdateEvent -= CheckGrabRunners;
        FsmActionHooks.DeregisterHooks();
        MusicComponent.DeregisterHooks();
        RandomChildPicks.Deregister();

        EntityFsmActions.EntitySpawnEvent -= OnGameObjectSpawned;
        SceneManager.sceneLoaded -= OnSceneLoaded;
        SceneManager.activeSceneChanged -= OnSceneChanged;

        _findGameObjectHook?.Dispose();
        _findGameObjectHook = null;

        ClearEntities();
    }

    /// <summary>
    /// Initializes the entity manager if we are the scene host.
    /// </summary>
    public void InitializeSceneHost(uint sceneHostEpoch = 0) {
        Logger.Info($"We are scene host, releasing control of all registered entities (epoch {sceneHostEpoch})");
        IsSceneHost = true;
        foreach (var entity in _entities.Values) entity.InitializeHost(sceneHostEpoch);
        _sceneRoleDetermined = true;
        ResolveStartupSpawns();
        DrainPendingUpdates();
        RaiseSceneHostChanged();
    }

    /// <summary>
    /// Initializes the entity manager if we are a scene client.
    /// </summary>
    public void InitializeSceneClient(uint sceneHostEpoch = 0) {
        Logger.Info($"We are scene client, taking control of all registered entities (epoch {sceneHostEpoch})");
        IsSceneHost = false;
        foreach (var entity in _entities.Values) {
            // A delegated runner stays in charge of its own enemy.
            if (!Runs(entity)) entity.InitializeClient(sceneHostEpoch);
        }
        _sceneRoleDetermined = true;
        ResolveStartupSpawns();
        DrainPendingUpdates();
        RaiseSceneHostChanged();
    }

    /// <summary>
    /// Updates the entity manager if we become the scene host.
    /// </summary>
    public void BecomeSceneHost(uint sceneHostEpoch = 0) {
        Logger.Info($"Becoming scene host (epoch {sceneHostEpoch})");
        IsSceneHost = true;
        foreach (var (id, entity) in _entities) {
            // (Silkbound) one this game already runs, or another player's game runs, stays as it is
            if (_runners.TryGetValue(id, out var runner) && runner.Kind != EntityRunners.HostRuns) continue;

            // (coop) one entity's throw must not stop the takeover of the rest (and the retarget and the event below)
            try {
                entity.MakeHost(sceneHostEpoch, StartsOver(entity));
                _runnerHeld.Remove(id);
            } catch (Exception e) {
                var name = entity.Object.Client != null ? entity.Object.Client.name
                    : entity.Object.Host != null ? entity.Object.Host.name : "both gone";
                Logger.Error($"Entity {id} ({entity.Type}, '{name}') could not be made host: {e.GetType().Name}: {e.Message}");
            }
        }

        // Immediately refresh targeting fields for all active enemies
        GamePatcher.ForceImmediateRetarget();
        RaiseSceneHostChanged();
    }

    private void RaiseSceneHostChanged() {
        try {
            SceneHostChangedEvent?.Invoke(IsSceneHost);
        } catch (Exception e) {
            Logger.Warn($"Exception thrown while invoking SceneHostChanged event:\n{e}");
        }
    }

    /// <summary>
    /// Attempts to spawn a networked entity. No-ops if the ID is already registered (assumed spawned by action).
    /// </summary>
    public void SpawnEntity(ushort id, EntityType spawningType, EntityType spawnedType) {
        Logger.Info($"Trying to spawn entity with ID {id} with types: {spawningType}, {spawnedType}");

        if (_entities.ContainsKey(id)) {
            Logger.Info($"  Entity with ID {id} already exists, assuming it has been spawned by action");
            return;
        }

        // Any entity of the same type works as a template - FSMs and components are identical across instances.
        var templateEntity = _entities.Values.FirstOrDefault(e => e.Type == spawningType);
        if (templateEntity == null) {
            Logger.Warn("Could not find entity with same type for spawning");
            return;
        }

        var spawnedObject = EntitySpawner.SpawnEntityGameObject(
            spawningType,
            spawnedType,
            templateEntity.Object.Client,
            templateEntity.GetClientFsms()
        );

        var processor = new EntityProcessor {
            GameObject = spawnedObject,
            IsSceneHost = IsSceneHost,
            IsSceneHostDetermined = _sceneRoleDetermined,
            LateLoad = true,
            SpawnedId = id
        }.Process();

        if (!processor.Success) {
            Logger.Warn($"Could not process game object of spawned entity: {spawnedObject.name}");
        }
    }

    /// <summary>
    /// Applies an unreliable entity update (position, scale, animation).
    /// Returns false and buffers the update if the entity isn't ready yet.
    /// </summary>
    public bool HandleEntityUpdate(EntityUpdate update, bool alreadyInSceneUpdate = false) {
        // The game that runs an entity owns its state; updates from peers are ignored (Silkbound: per entity, Runs).
        if (!_entities.TryGetValue(update.Id, out var entity) || !_sceneRoleDetermined) {
            if (IsSceneHost) return true;
            BufferEntityUpdate(update);
            return false;
        }

        if (Runs(entity)) return true;

        if (update.UpdateTypes.Contains(EntityUpdateType.Position)) {
            entity.UpdatePosition(update.Position);
        }

        if (update.UpdateTypes.Contains(EntityUpdateType.Scale)) {
            entity.UpdateScale(update.Scale);
        }

        if (update.UpdateTypes.Contains(EntityUpdateType.Animation)) {
            entity.UpdateAnimation(
                update.AnimationId,
                (tk2dSpriteAnimationClip.WrapMode) update.AnimationWrapMode,
                alreadyInSceneUpdate
            );
        }

        if (update.UpdateTypes.Contains(EntityUpdateType.Depth)) {
            entity.UpdateDepth(update.Depth);
        }

        return true;
    }

    /// <summary>
    /// Applies a reliable entity update (active state, host FSM data, generic data).
    /// Returns false and buffers the update if the entity isn't ready yet.
    /// </summary>
    /// <param name="since">(coop) When a buffered update was first buffered; null for one that arrives now.</param>
    public bool HandleReliableEntityUpdate(
        ReliableEntityUpdate update,
        bool alreadyInSceneUpdate = false,
        float? since = null
    ) {
        if (!_entities.TryGetValue(update.Id, out var entity) || !_sceneRoleDetermined) {
            if (_pendingReliableUpdates.Count >= MaxPendingReliableUpdates) {
                Logger.Error(
                    $"Could not buffer reliable entity update for unknown or undetermined entity {update.Id}: " +
                    $"pending limit of {MaxPendingReliableUpdates} reached; rejecting update"
                );
                return true;
            }

            // (coop) with whether it is the room's stored state: replayed as a live one, a late arrival whose boss
            // registers later (a boss scene loads after the room) spawned copies of what had ended (CopiesLate)
            _pendingReliableUpdates.Enqueue((update, alreadyInSceneUpdate, since ?? Time.unscaledTime));
            return false;
        }

        // (coop) an update behind a death that waits a frame waits with it, in order
        if (_held.Count > 0) {
            var ahead = _held.FindLastIndex(h => h.Update.Id == update.Id);
            if (ahead >= 0) {
                _held.Add((update, alreadyInSceneUpdate, _held[ahead].Frame));
                return false;
            }
        }

        // Death effects must read visibility before this same packet hides the copy.
        var runs = Runs(entity);
        var hideAfterDeath = !runs && update.UpdateTypes.Contains(EntityUpdateType.Active) &&
                             update.UpdateTypes.Contains(EntityUpdateType.Data) &&
                             DeathOrder.FinishesDeathBeforeHide(update.IsActive,
                                 update.GenericData.Any(data => data.Type == EntityComponentType.Death));

        // Active state and host FSM are driven by the game that runs the entity; the others are consumers only.
        if (!runs) {
            if (update.UpdateTypes.Contains(EntityUpdateType.Active) && !hideAfterDeath)
                entity.UpdateIsActive(update.IsActive);

            if (update.UpdateTypes.Contains(EntityUpdateType.HostFsm))
                entity.UpdateHostFsmData(update.HostFsmData);
        }

        if (update.UpdateTypes.Contains(EntityUpdateType.Data)) {
            // (Silkbound) who runs it, and whether that game's hero is held, are the entity manager's; the answers are
            // applied after the data that came with them
            foreach (var word in update.GenericData.Where(data => data.Type == EntityComponentType.RunnerHeld)) {
                _runnerHeld[entity.Id] = new Packet(word.Packet.ToArray()).ReadBool();
                Logger.Info($"(coop) held: {entity.Id} {entity.Type} runner says {_runnerHeld[entity.Id]}");
            }

            var answers = update.GenericData.FindAll(data => data.Type == EntityComponentType.Runner);
            update.GenericData.RemoveAll(data => data.Type is EntityComponentType.Runner or EntityComponentType.RunnerHeld);

            // (coop) an update that waited seconds for its entity replays no followed throws (LateSpawns)
            var late = since is { } at && LateSpawns.Late(Time.unscaledTime - at);
            var waits = entity.UpdateData(update.GenericData, alreadyInSceneUpdate, late);
            foreach (var answer in answers) ApplyRunner(entity, answer);
            if (waits >= 0) {
                // (coop) the rest waits for the next frame with its death and hide; what was applied comes out
                update.GenericData.RemoveRange(0, waits);
                update.UpdateTypes.Remove(EntityUpdateType.HostFsm);
                if (!hideAfterDeath) update.UpdateTypes.Remove(EntityUpdateType.Active);
                _held.Add((update, alreadyInSceneUpdate, Time.frameCount));
                ThreadUtil.RunActionOnMainThread(ApplyHeld);
                return false;
            }
        }

        if (hideAfterDeath)
            entity.UpdateIsActive(false);

        return true;
    }

    /// <summary>
    /// (coop) Applies the held updates whose frame has passed, in order; the others wait for the next frame.
    /// </summary>
    private void ApplyHeld() {
        var frame = Time.frameCount;
        var due = _held.FindAll(h => h.Frame < frame);
        _held.RemoveAll(h => h.Frame < frame);
        if (_held.Count > 0) ThreadUtil.RunActionOnMainThread(ApplyHeld);
        foreach (var (update, alreadyInScene, _) in due) {
            if (HandleReliableEntityUpdate(update, alreadyInScene)) ReleaseUpdate(update);
        }
    }

    /// <summary>
    /// Callback method for when the scene changes. Will clear existing entities and start checking for
    /// new entities.
    /// </summary>
    /// <param name="oldScene">The old scene.</param>
    /// <param name="newScene">The new scene.</param>
    private void OnSceneChanged(Scene oldScene, Scene newScene) {
        Logger.Info("Scene changed, clearing registered entities");
        ClearEntities();

        if (!_netClient.IsConnected) return;

        _sceneRoleDetermined = false;
        FindEntitiesInScene(newScene, lateLoad: false);
        DrainPendingUpdates();
    }

    /// <summary>
    /// Callback method for when a scene is loaded.
    /// </summary>
    /// <param name="scene">The scene that is loaded.</param>
    /// <param name="mode">The load scene mode.</param>
    private void OnSceneLoaded(Scene scene, LoadSceneMode mode) {
        var activeScene = SceneManager.GetActiveScene().name;

        // Boss/boss-defeated scenes share a name prefix with the base scene; skip unrelated additively-loaded scenes.
        // The game also loads the next room additively while the old one is still active (GameManager.nextSceneName),
        // and many share its prefix (Shellwood_01b after Shellwood_01, Bone_East_10_Church after Bone_East_10):
        // scanning it here disabled its enemies before OnSceneChanged registers them and records their active state.
        if (!_netClient.IsConnected || mode != LoadSceneMode.Additive || string.IsNullOrEmpty(activeScene) ||
            !scene.name.StartsWith(activeScene, StringComparison.Ordinal) || scene.name == activeScene ||
            scene.name == global::GameManager.SilentInstance?.nextSceneName) return;

        Logger.Info($"Additional scene loaded ({scene.name}), looking for entities");
        FindEntitiesInScene(scene, lateLoad: true);
        DrainPendingUpdates();
    }

    /// <summary>
    /// Find entities to register in the given scene.
    /// </summary>
    /// <param name="scene">The scene to find entities in.</param>
    /// <param name="lateLoad">Whether this scene was loaded late.</param>
    private void FindEntitiesInScene(Scene scene, bool lateLoad) {
        var objects = CollectEntityCandidates(scene);

        foreach (var obj in objects) {
            new EntityProcessor {
                GameObject = obj,
                IsSceneHost = IsSceneHost,
                IsSceneHostDetermined = _sceneRoleDetermined,
                LateLoad = lateLoad,
                UseStableSceneId = true
            }.Process();
        }
    }

    /// <summary>
    /// Gathers all GameObjects in the scene that are candidates for entity registration.
    /// Handles EnemyDeathEffects owners and several component-driven object types
    /// (Climber, Walker, BigCentipede, CameraLockArea, DreamPlatform).
    /// </summary>
    private static IEnumerable<GameObject> CollectEntityCandidates(Scene scene) {
        if (WakesHiddenMakers()) PreMakeHidden(scene);

        // (coop) the room's own objects only: a scan of every loaded object grows with the game's GlobalPool (SceneScan)
        var roots = SceneScan.SceneOnly() && scene.isLoaded ? scene.GetRootGameObjects() : null;

        T[] All<T>(bool hidden) where T : UnityEngine.Component => roots == null
            ? Object.FindObjectsOfType<T>(hidden)
            : roots.SelectMany(r => r.GetComponentsInChildren<T>(true))
                   .Where(c => hidden || c.gameObject.activeInHierarchy).ToArray();

        var fromDeathEffects = All<EnemyDeathEffects>(false)
                                     .Where(e => e.gameObject.scene == scene)
                                     .SelectMany(ExpandDeathEffects);

        var fromFsms = All<PlayMakerFSM>(true)
                             .Where(fsm => fsm.gameObject.scene == scene)
                             .Select(fsm => fsm.gameObject);

        var fromComponents = new[] {
            All<Climber>(true).Select(c => c.gameObject),
            All<Walker>(true).Select(c => c.gameObject),
            All<BigCentipede>(true).Select(c => c.gameObject),
            All<CameraLockArea>(true).Select(c => c.gameObject),
            All<DreamPlatform>(true).Select(c => c.gameObject),
            FlockCopies.TracksFlockCopies()
                ? All<FlockFlyer>(true).Select(c => c.gameObject)
                : Enumerable.Empty<GameObject>(),
        }.SelectMany(x => x);

        return fromDeathEffects
               // Expand each object to itself and all children
               .Concat(fromFsms)
               .SelectMany(obj => obj == null ? [] : obj.GetChildren().Prepend(obj))
               .Concat(fromComponents)
               .Where(obj => obj.scene == scene && !IsCorpseObject(obj))
               .Distinct();
    }

    private static readonly FieldInfo PreMadePrefab =
        typeof(PreInstantiateGameObject).GetField("prefab", BindingFlags.NonPublic | BindingFlags.Instance)!;

    private static readonly MethodInfo SetPreMade =
        typeof(PreInstantiateGameObject).GetProperty(nameof(PreInstantiateGameObject.InstantiatedGameObject))!.GetSetMethod(true)!;

    /// <summary>
    /// (coop, 0.3.23) An enemy whose corpse makes an object of its own (a Shellwood Goomba's corpse its Shellwood Gnat) but
    /// that waits hidden at the scan (Shellwood_01's two under Black Thread States/Normal World) made its corpse and the
    /// corpse its gnat only when it woke, after the scan, in the scene host's game alone: the other games hide the original
    /// first, so it never wakes there. That gnat had no id and the others never saw it (gnat_ids). Its corpse and the
    /// corpse's object are made now, as the game makes them when it wakes, in each game, so the scan gives the object the
    /// same id everywhere; the prefab is cleared so the corpse's own Awake keeps that object.
    /// </summary>
    private static void PreMakeHidden(Scene scene) {
        if (!scene.isLoaded) return;
        foreach (var effects in scene.GetRootGameObjects().SelectMany(r => r.GetComponentsInChildren<EnemyDeathEffects>(true))) {
            if (effects.gameObject.activeInHierarchy || !effects.CorpsePrefab
                || !effects.CorpsePrefab.GetComponentInChildren<PreInstantiateGameObject>(true)) continue;
            try {
                effects.PreInstantiate();
            } catch (Exception) {
                continue;  // as ExpandDeathEffects: a PersonalObjectPool corpse cannot be made this early
            }

            foreach (var pre in effects.GetComponentsInChildren<PreInstantiateGameObject>(true)) {
                if (pre.InstantiatedGameObject || PreMadePrefab.GetValue(pre) is not GameObject prefab || !prefab) continue;
                var made = Object.Instantiate(prefab);
                made.SetActive(false);
                SetPreMade.Invoke(pre, [made]);
                PreMadePrefab.SetValue(pre, null);
            }
        }
    }

    /// <summary>(coop) Not inlined: gnat_ids' twin skips it, which gives false (a hidden maker's gnat is made late).</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static bool WakesHiddenMakers() => true;

    private static bool IsCorpseObject(GameObject gameObject) {
        return gameObject.name.StartsWith("corpse", StringComparison.OrdinalIgnoreCase) ||
               gameObject.GetComponent<Corpse>() != null ||
               gameObject.GetComponent<ActiveCorpse>() != null ||
               gameObject.GetComponent<CorpseItems>() != null ||
               gameObject.GetComponentInParent<Corpse>() != null ||
               gameObject.GetComponentInParent<ActiveCorpse>() != null ||
               gameObject.GetComponentInParent<CorpseItems>() != null;
    }

    /// <summary>
    /// Pre-instantiates death effects and returns only their owning game object as an entity candidate.
    /// </summary>
    private static IEnumerable<GameObject> ExpandDeathEffects(EnemyDeathEffects deathEffects) {
        try {
            deathEffects.PreInstantiate();
        } catch (Exception) {
            // PersonalObjectPool objects cannot be pre-instantiated this early.
        }

        return [deathEffects.gameObject];
    }

    /// <summary>
    /// Callback method for when a game object is spawned from an existing entity.
    /// </summary>
    /// <param name="details">The entity spawn details containing how the entity was spawned.</param>
    /// <returns>Whether an entity was registered from this spawn.</returns>
    private bool OnGameObjectSpawned(EntitySpawnDetails details) {
        if (_entities.Values.Any(e => e.Object.Host == details.GameObject)) {
            Logger.Debug("Spawned object was already a registered entity");
            return true;
        }

        // An entity spawn the other games cannot build stays a copy of the FSM action that spawned it, so they still
        // see it. A projectile whose name contains its enemy's ("Trobbio Bomb") matches the enemy's registry entry,
        // and as an entity spawn it failed in their games, so they saw nothing
        if (EntityRegistry.TryGetEntry(details.GameObject, out var spawnedEntry)) {
            if (!EntitySpawnRules.Builds(spawnedEntry.Type, details.GameObject.name)) return false;
            if (EntitySpawnRules.WaitsForSceneRole(spawnedEntry.Type, _sceneRoleDetermined)) {
                _startupSpawns.Add(details);
                Logger.Debug($"Holding native startup spawn: {details.GameObject.name}");
                return true;
            }
        }

        var processor = new EntityProcessor {
            GameObject = details.GameObject,
            IsSceneHost = IsSceneHost,
            IsSceneHostDetermined = _sceneRoleDetermined,
            LateLoad = true
        }.Process();

        if (!processor.Success) return false;

        if (!IsSceneHost) {
            Logger.Warn("Game object was spawned while not scene host, this shouldn't happen");
            return false;
        }

        var spawningGameObject = details.Type switch {
            EntitySpawnType.FsmAction => details.Action?.Fsm?.GameObject,
            EntitySpawnType.EnemySpawnerComponent => details.SpawningGameObject,
            _ => null
        };

        if (spawningGameObject == null) {
            Logger.Error($"Invalid EntitySpawnDetails for type: {details.Type}");
            return false;
        }

        if (!EntityRegistry.TryGetEntry(spawningGameObject, out var entry)) {
            Logger.Warn("Could not find registry entry for spawning type of object");
            return false;
        }

        var topLevel = processor.Entities[0];
        Logger.Info(
            $"Notifying server of entity ({spawningGameObject.name}, {entry.Type}) spawning entity ({details.GameObject.name}, {topLevel.Type}) with ID {topLevel.Id}"
        );
        _netClient.UpdateManager.SetEntitySpawn(topLevel.Id, entry.Type, topLevel.Type);

        return true;
    }

    private void ResolveStartupSpawns() {
        foreach (var spawn in _startupSpawns) {
            if (spawn.GameObject == null) continue;
            if (IsSceneHost) OnGameObjectSpawned(spawn);
            else Object.Destroy(spawn.GameObject);
        }
        _startupSpawns.Clear();
    }

    /// <summary>
    /// Replays buffered updates for entities that are now registered and whose scene role is known.
    /// Updates that still can't be applied remain owned by their respective pending store.
    /// </summary>
    private void DrainPendingUpdates() {
        var pendingEntityUpdates = _pendingEntityUpdates.Values.ToArray();
        _pendingEntityUpdates.Clear();

        foreach (var update in pendingEntityUpdates) {
            if (!HandleEntityUpdate(update)) continue;
            ReleaseUpdate(update);
        }

        // Iterate a snapshot count; newly buffered reliable updates stay in the queue.
        var count = _pendingReliableUpdates.Count;
        for (var i = 0; i < count; i++) {
            var (update, alreadyInScene, since) = _pendingReliableUpdates.Dequeue();
            if (!HandleReliableEntityUpdate(update, alreadyInScene, since)) continue;
            ReleaseUpdate(update);
        }
    }

    /// <summary>
    /// Clears all the registered entities, and resets static components.
    /// </summary>
    private void ClearEntities() {
        _assignment.Reset();
        IsSceneHost = false;
        _sceneRoleDetermined = false;
        _startupSpawns.Clear();
        _runners.Clear();
        _picked.Clear();
        _pickedMe.Clear();
        _handedBack.Clear();
        _runnerHeld.Clear();
        _sentHeld.Clear();
        foreach (var entity in _entities.Values) entity.Destroy();
        _entities.Clear();

        foreach (var pendingUpdate in _pendingEntityUpdates.Values) {
            ReleaseUpdate(pendingUpdate);
        }

        _pendingEntityUpdates.Clear();

        foreach (var (pendingUpdate, _, _) in _pendingReliableUpdates) {
            ReleaseUpdate(pendingUpdate);
        }

        _pendingReliableUpdates.Clear();
        foreach (var (heldUpdate, _, _) in _held) {
            ReleaseUpdate(heldUpdate);
        }

        _held.Clear();
        MusicComponent.ClearInstance();
    }

    /// <summary>
    /// Buffers an unreliable update, retaining only the latest value for each update type of an entity.
    /// </summary>
    private void BufferEntityUpdate(EntityUpdate update) {
        if (!_pendingEntityUpdates.TryGetValue(update.Id, out var pending)) {
            _pendingEntityUpdates.Add(update.Id, update);
            return;
        }

        if (update.UpdateTypes.Contains(EntityUpdateType.Position)) {
            pending.UpdateTypes.Add(EntityUpdateType.Position);
            pending.Position = update.Position;
        }

        if (update.UpdateTypes.Contains(EntityUpdateType.Scale)) {
            pending.UpdateTypes.Add(EntityUpdateType.Scale);
            pending.Scale.Merge(update.Scale);
        }

        if (update.UpdateTypes.Contains(EntityUpdateType.Animation)) {
            pending.UpdateTypes.Add(EntityUpdateType.Animation);
            pending.AnimationId = update.AnimationId;
            pending.AnimationWrapMode = update.AnimationWrapMode;
        }

        if (update.UpdateTypes.Contains(EntityUpdateType.Depth)) {
            pending.UpdateTypes.Add(EntityUpdateType.Depth);
            pending.Depth = update.Depth;
        }

        ReleaseUpdate(update);
    }

    // Once an update is buffered, the pending store owns its lifetime until it is applied or discarded.
    /// <summary>
    /// Discards and returns the buffered entity update packet to the object pool.
    /// </summary>
    /// <param name="update">The update packet to release.</param>
    private static void ReleaseUpdate(BaseEntityUpdate update) {
        switch (update) {
            case EntityUpdate entityUpdate:
                ObjectPool<EntityUpdate>.Return(entityUpdate);
                break;
            case ReliableEntityUpdate reliableEntityUpdate:
                ObjectPool<ReliableEntityUpdate>.Return(reliableEntityUpdate);
                break;
        }
    }

    // Patch: intercept FindGameObject.OnEnter so that entities the system has made inactive are still findable.
    /// <summary>
    /// Detour hook for <c>FindGameObject.OnEnter</c>. Resolves inactive entities by matching their name against registered host objects.
    /// </summary>
    /// <param name="orig">The original method.</param>
    /// <param name="self">The action instance.</param>
    private void OnFindGameObject(Action<FindGameObject> orig, FindGameObject self) {
        orig(self);

        if (self.store.Value != null) return;

        // This particular FSM state finds a Roller via tag; letting our code handle it breaks Blocker Control logic.
        if (self.State.Name == "Can Roller?" && self.Fsm.Name == "Blocker Control") return;

        Logger.Debug($"OnFindGameObject, find failed: looking for '{self.objectName.Value}'");

        // Tag-based finds won't match our entities by name.
        if (self.withTag.Value != "Untagged") return;

        foreach (var entity in _entities.Values) {
            var host = entity.Object.Host;
            if (host != null && host.name == self.objectName.Value) {
                self.store.Value = host;
                Logger.Debug($"  Name matches host object of entity: ({entity.Id}, {entity.Type})");
                return;
            }
        }

        Logger.Debug("  Name did not match any entity");
    }
}
