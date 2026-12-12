using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using GlobalEnums;
using MonoMod.RuntimeDetour;
using SSMP.Collection;
using SSMP.Game.Client.Entity;
using SSMP.Game.Client.Save.Complex;
using SSMP.Game.Settings;
using SSMP.Networking.Client;
using SSMP.Networking.Packet.Data;
using SSMP.Serialization;
using SSMP.Util;
using TeamCherry.SharedUtils;
using UnityEngine;
using UnityEngine.SceneManagement;
using Logger = SSMP.Logging.Logger;
using MapZone = GlobalEnums.MapZone;
using Object = UnityEngine.Object;

// ReSharper disable AssignNullToNotNullAttribute
#pragma warning disable CS8620 // Argument cannot be used for parameter due to differences in the nullability of
// reference types.
#pragma warning disable CS8602 // Dereference of a possibly null reference.
#pragma warning disable CS8604 // Possible null reference argument.
#pragma warning disable CS8625 // Cannot convert null literal to non-nullable reference type.

namespace SSMP.Game.Client.Save;

/// <summary>
/// Class that manages save data synchronisation.
/// </summary>
internal class SaveManager {
    /// <summary>
    /// The save data instance that contains mappings for what to sync and their indices.
    /// </summary>
    private static SaveDataMapping SaveDataMapping => SaveDataMapping.Instance;

    /// <summary>
    /// The net client instance to send save updates.
    /// </summary>
    private readonly NetClient _netClient;

    /// <summary>
    /// The entity manager to check whether we are scene host.
    /// </summary>
    private readonly EntityManager _entityManager;

    /// <summary>
    /// The save changes instance to apply immediate in-world changes from received save data.
    /// </summary>
    private readonly SaveChanges _saveChanges;

    /// <summary>
    /// List of data classes for each FSM that has a persistent int/bool or geo rock attached to it.
    /// </summary>
    private readonly List<PersistentFsmData> _persistentFsmData;

    /// <summary>
    /// The current scene's saved objects already looked at (watched or skipped), and that scene: a later look adds
    /// only the ones that came out since.
    /// </summary>
    private readonly HashSet<Object> _seenPersistents = [];

    private Scene _persistentScene;

    private float _nextPersistentLook;

    /// <summary>
    /// Dictionary of BossSequenceDoor.Completion structs in the PlayerData for comparing changes against.
    /// </summary>
    private readonly Dictionary<string?, BossSequenceDoor.Completion> _bsdCompHashes;

    /// <summary>
    /// Dictionary of BossStatue.Completion structs in the PlayerData for comparing changes against.
    /// </summary>
    private readonly Dictionary<string?, BossStatue.Completion> _bsCompHashes;

    /// <summary>
    /// Dictionary of hash codes for list variables in the PlayerData for comparing changes against.
    /// </summary>
    private readonly Dictionary<string?, int> _listHashes;

    /// <summary>
    /// List of FieldInfo for fields in PlayerData that are simple values that should be synced. Used for looping
    /// over to check for changes and network those changes.
    /// </summary>
    private readonly List<FieldInfo> _playerDataSimpleSyncFields;

    /// <summary>
    /// For each of <see cref="_playerDataSimpleSyncFields"/>, a compiled check whether it differs between the current
    /// and the last PlayerData, or null for a field compared by reflection; built when connecting.
    /// </summary>
    private Func<PlayerData, PlayerData, bool>?[] _playerDataChanged = [];

    /// <summary>
    /// Dictionary of variable names mapped to FieldInfo for fields in PlayerData that are compound values that should
    /// be synced. Used for resetting the instance of PlayerData for last values and checking for updates to compound
    /// values.
    /// </summary>
    private readonly List<FieldInfo> _playerDataCompoundSyncFields;

    /// <summary>
    /// Names of the item containers in PlayerData that should be synced (see <see cref="ComplexFieldSpecs"/>).
    /// </summary>
    private readonly List<string> _complexSyncFields;

    /// <summary>
    /// The last read projection of each synced item container, for finding changes; null until connected.
    /// </summary>
    private Dictionary<string, Projection>? _lastComplex;

    /// <summary>
    /// Seconds between item container polls; reading every container by reflection each frame costs frame time.
    /// </summary>
    private const float ComplexPollInterval = 0.2f;

    /// <summary>
    /// The unscaled time of the last item container poll.
    /// </summary>
    private float _lastComplexPoll;
    private bool _guestLoadoutReady;
    private string? _lastGuestLoadout;

    /// <summary>
    /// (coop) Whether the update being applied is the server's value for this player's refused change of a one-of-a-kind
    /// action (decision "The lock").
    /// </summary>
    private bool _putBack;

    /// <summary>
    /// Whether the join's snapshot is being applied (0.3.23 K8: its refreshes are a load's).
    /// </summary>
    private bool _joining;

    /// <summary>
    /// (coop) The hook that skips the game's own save in a friend's game (<see cref="SaveGameUnlessFriend"/>).
    /// </summary>
    private Hook? _saveGameHook;

    /// <summary>(coop) The hook that keeps a friend's game's version backups (<see cref="KeepBackupsUnlessHosting"/>).</summary>
    private Hook? _deleteBackupsHook;

    /// <summary>(coop, 0.3.21) The hook that sends this game's semi-persistent resets (<see cref="ResetSemiEverywhere"/>).
    /// </summary>
    private Hook? _resetSemiHook;

    /// <summary>(coop, 0.3.21) The game whose room saves send a shared enemy id's death (<see cref="OnRoomSaved"/>).
    /// </summary>
    private global::GameManager? _roomSaves;

    /// <summary>(coop, 0.3.21) The shared enemy ids of a room save (id, enemies, semi) and whether this game was the
    /// room's scene host, read on the next update (<see cref="SendRoomSavedDeaths"/>), or null.</summary>
    private (Dictionary<PersistentItemKey, (int n, bool semi)> ids, bool host)? _roomSaved;

    /// <summary>(coop, 0.3.21) The room's enemy ids two or more enemies share (how many, semi-persistent), noted as
    /// the room is watched: at its leave a killed enemy's own object is gone (the both-killed probe, f8b03dd).</summary>
    private readonly Dictionary<PersistentItemKey, (int n, bool semi)> _roomShared = new();

    /// <summary>(coop, 0.3.21) Another game's reset arrived: this game runs its own once, next update.</summary>
    private bool _semiResetDue;

    /// <summary>(coop, 0.3.21) This game runs a reset another game sent: not sent again.</summary>
    private bool _applyingSemiReset;

    /// <summary>
    /// PlayerData instance that contains the last values of the currently used PlayerData for comparison checking.
    /// </summary>
    private PlayerData? _lastPlayerData;

    /// <summary>
    /// List of HashSet variables in PlayerData.
    /// </summary>
    private static readonly List<string> HashSetVariables = [
        "scenesEncounteredBench",
        "scenesEncounteredCocoon",
        "scenesMapped",
        "scenesVisited"
    ];

    /// <summary>
    /// Whether the player is hosting the server, which means that player specific save data is not networked
    /// to the server.
    /// </summary>
    public bool IsHostingServer { get; set; }

    /// <summary>
    /// The server settings this client received, for whether item sharing is on.
    /// </summary>
    private readonly ServerSettings _serverSettings;

    /// <summary>
    /// The save updates sent in the last minute, for a rejoin after a dropped connection.
    /// </summary>
    private readonly HeldSaveUpdates _held;

    public SaveManager(NetClient netClient, EntityManager entityManager, ServerSettings serverSettings) {
        _netClient = netClient;
        _entityManager = entityManager;
        _serverSettings = serverSettings;
        _saveChanges = new SaveChanges();
        _held = new HeldSaveUpdates();

        _persistentFsmData = [];
        _bsdCompHashes = new Dictionary<string?, BossSequenceDoor.Completion>();
        _bsCompHashes = new Dictionary<string?, BossStatue.Completion>();
        _listHashes = new Dictionary<string?, int>();
        _playerDataSimpleSyncFields = [];
        _playerDataCompoundSyncFields = [];
        _complexSyncFields = [];
    }

    /// <summary>
    /// Initializes the save manager by loading the save data json.
    /// </summary>
    public void Initialize() {
        _netClient.ConnectEvent += OnConnect;

        foreach (var field in typeof(PlayerData).GetFields()) {
            var fieldName = field.Name;

            if (!SaveDataMapping.PlayerDataVarProperties.TryGetValue(fieldName, out var varProps)
                || !varProps.Sync
               ) {
                continue;
            }

            var compoundField = SaveDataMapping.StringListVariables.Contains(fieldName) ||
                                SaveDataMapping.BossSequenceDoorCompletionVariables.Contains(fieldName) ||
                                SaveDataMapping.BossStatueCompletionVariables.Contains(fieldName) ||
                                SaveDataMapping.VectorListVariables.Contains(fieldName) ||
                                SaveDataMapping.IntListVariables.Contains(fieldName) ||
                                HashSetVariables.Contains(fieldName);

            if (ComplexFieldSpecs.All.ContainsKey(fieldName)) {
                _complexSyncFields.Add(fieldName);
            } else if (compoundField) {
                _playerDataCompoundSyncFields.Add(field);
            } else {
                _playerDataSimpleSyncFields.Add(field);
            }
        }
    }

    /// <summary>
    /// Register the relevant hooks for save-related operations.
    /// </summary>
    public void RegisterHooks() {
        SceneManager.activeSceneChanged += OnSceneChanged;

        // (coop) First, so a one-of-a-kind action's marker is closed before the frame's changes are compared
        ClaimHooks.Register();
        FleaCampSeats.Register();
        // (coop, 0.3.22) after ClaimHooks, so its hand-in hook is the outer one: a refused hand-in opens no marker
        DeliveryCarrier.Register();
        try {
            _saveGameHook ??= new Hook(
                typeof(global::GameManager).GetMethod(
                    nameof(global::GameManager.SaveGame), BindingFlags.NonPublic | BindingFlags.Instance, null,
                    [typeof(int), typeof(Action<bool>), typeof(bool), typeof(AutoSaveName)], null
                )!,
                SaveGameUnlessFriend
            );
        } catch (Exception e) {
            Logger.Error($"Could not hook the game's save, a friend's game saves into its own folder as before:\n{e}");
        }
        try {
            _deleteBackupsHook ??= new Hook(
                typeof(global::Platform).GetMethod(nameof(global::Platform.DeleteVersionBackupsForSlot))!,
                KeepBackupsUnlessHosting
            );
        } catch (Exception e) {
            Logger.Error($"Could not hook the game's backup deletion, a friend's new game may delete its own:\n{e}");
        }
        try {
            _resetSemiHook ??= new Hook(
                typeof(global::GameManager).GetMethod(nameof(global::GameManager.ResetSemiPersistentItems))!,
                ResetSemiEverywhere
            );
        } catch (Exception e) {
            Logger.Error($"Could not hook the game's semi-persistent reset, a death or bench resets this game only:\n{e}");
        }
        MonoBehaviourUtil.Instance.OnUpdateEvent += ClaimHooks.OnUpdate;
        MonoBehaviourUtil.Instance.OnUpdateEvent += OnUpdatePlayerData;
        MonoBehaviourUtil.Instance.OnUpdateEvent += OnUpdatePersistents;
        MonoBehaviourUtil.Instance.OnUpdateEvent += OnUpdateCompounds;
        MonoBehaviourUtil.Instance.OnUpdateEvent += OnUpdateComplex;
        MonoBehaviourUtil.Instance.OnUpdateEvent += _saveChanges.OnUpdate;
    }

    /// <summary>
    /// Deregister the relevant hooks for save-related operations.
    /// </summary>
    public void DeregisterHooks() {
        _guestLoadoutReady = false;
        _lastGuestLoadout = null;
        SceneManager.activeSceneChanged -= OnSceneChanged;

        MonoBehaviourUtil.Instance.OnUpdateEvent -= ClaimHooks.OnUpdate;
        ClaimHooks.Deregister();
        FleaCampSeats.Deregister();
        DeliveryCarrier.Deregister();
        _saveGameHook?.Dispose();
        _saveGameHook = null;
        _resetSemiHook?.Dispose();
        _resetSemiHook = null;
        if (_roomSaves != null) _roomSaves.SavePersistentObjects -= OnRoomSaved;
        _roomSaves = null;
        MonoBehaviourUtil.Instance.OnUpdateEvent -= OnUpdatePlayerData;
        MonoBehaviourUtil.Instance.OnUpdateEvent -= OnUpdatePersistents;
        MonoBehaviourUtil.Instance.OnUpdateEvent -= OnUpdateCompounds;
        MonoBehaviourUtil.Instance.OnUpdateEvent -= OnUpdateComplex;
        MonoBehaviourUtil.Instance.OnUpdateEvent -= _saveChanges.OnUpdate;
    }

    /// <summary>
    /// Callback method for when the player connects to a server, so we can reset the player data.
    /// </summary>
    /// <param name="serverInfo">The server info received from the server.</param>
    private void OnConnect(ServerInfo serverInfo) {
        // The server took the held save updates with the join (or they were another run's)
        _held.Connected(serverInfo.RunId);

        if (serverInfo.FullSynchronisation) {
            ResetLastPlayerData();
        }
    }

    /// <summary>
    /// Resets the PlayerData instance that stores the last values of all synchronised fields.
    /// </summary>
    private void ResetLastPlayerData() {
        var pd = PlayerData.instance;

        _lastPlayerData = new PlayerData();
        _playerDataChanged = _playerDataSimpleSyncFields.Select(ChangedCheck).ToArray();

        foreach (var field in _playerDataSimpleSyncFields) {
            var value = field.GetValue(pd);
            field.SetValue(_lastPlayerData, value);
        }

        foreach (var field in _playerDataCompoundSyncFields) {
            var value = field.GetValue(pd);
            field.SetValue(_lastPlayerData, GetCompoundCopy(value));
        }

        _lastComplex = _complexSyncFields.ToDictionary(name => name, ComplexFieldReader.Read);
    }

    /// <summary>
    /// A compiled check whether a PlayerData field differs between two instances, with the same Equals as before.
    /// Comparing the 1300 synced fields every frame by reflection (two boxed reads and a closure each) made about
    /// 95 MB of garbage a second, and the game's collector then raised its heap limit by 10% again and again (the
    /// game grew to 8.8 GB in an hour).
    /// </summary>
    /// <param name="field">The field.</param>
    /// <returns>The check, or null if it cannot be compiled (that field is then compared by reflection).</returns>
    private static Func<PlayerData, PlayerData, bool>? ChangedCheck(FieldInfo field) {
        try {
            var current = Expression.Parameter(typeof(PlayerData), "current");
            var last = Expression.Parameter(typeof(PlayerData), "last");
            Expression a = Expression.Field(current, field), b = Expression.Field(last, field);
            var type = field.FieldType;
            var typedEquals = type.GetMethod(nameof(Equals), [type]);
            Expression equal = !type.IsValueType
                ? Expression.Call(typeof(object).GetMethod(nameof(Equals), [typeof(object), typeof(object)])!, a, b)
                : typedEquals != null && typedEquals.GetParameters()[0].ParameterType == type
                    // float's own Equals, as the boxed one: NaN equals NaN
                    ? Expression.Call(a, typedEquals, b)
                    : Expression.Equal(a, b);
            return Expression.Lambda<Func<PlayerData, PlayerData, bool>>(Expression.Not(equal), current, last).Compile();
        } catch (Exception e) {
            Logger.Warn($"Comparing PlayerData.{field.Name} by reflection, no compiled check: {e.Message}");
            return null;
        }
    }

    /// <summary>
    /// Update hook that sends the changes in the synced item containers, a few times per second.
    /// </summary>
    private void OnUpdateComplex() {
        if (_lastComplex == null || Time.unscaledTime - _lastComplexPoll < ComplexPollInterval) {
            return;
        }

        var gm = global::GameManager.instance;
        if (!gm || gm.GameState == GameState.MAIN_MENU) {
            return;
        }

        _lastComplexPoll = Time.unscaledTime;
        SendGuestLoadout();
        foreach (var name in _complexSyncFields) {
            SendComplexChanges(name);
        }
    }

    private void SendGuestLoadout() {
        if (_guestLoadoutReady && _netClient.IsConnected && !IsHostingServer) {
            var loadout = CrestLoadout.Read(PlayerData.instance);
            if (loadout != _lastGuestLoadout) {
                CheckSendSaveUpdate(CrestLoadout.Field, () => EncodeSaveDataValue(CrestLoadout.Field, loadout));
                _lastGuestLoadout = loadout;
            }
        }
    }

    /// <summary>
    /// Send the changes in the item container since it was last read, as a change list.
    /// </summary>
    /// <param name="name">The name of the container field.</param>
    private void SendComplexChanges(string name) {
        if (_lastComplex == null || !_lastComplex.TryGetValue(name, out var last)) {
            return;
        }

        var spec = ComplexFieldSpecs.All[name];
        var current = ComplexFieldReader.Read(name);
        _lastComplex[name] = current;

        var changes = ProjectionOps.Diff(last, current, spec);
        if (changes.Count == 0) {
            return;
        }

        Logger.Debug($"Item container ({name}) changed: {changes.Count} changes");
        // The containers are Additive in save-data.json: shared ones travel as changes, per-player ones as new
        // values, because the server's copy of a player's container may start empty
        CheckSendSaveUpdate(
            name,
            () => EncodeSaveDataValue(name, ProjectionOps.Encode(true, ProjectionOps.Diff(last, current, spec, absolute: true))),
            () => EncodeSaveDataValue(name, ProjectionOps.Encode(false, changes))
        );
    }

    /// <summary>
    /// Apply an item container update from the server. Our own unsent changes go out first, so the update does not
    /// hide them, and the result is taken as known, so it is not sent back.
    /// </summary>
    /// <param name="name">The name of the container field.</param>
    /// <param name="data">The update: changes, or new values when its snapshot flag is set.</param>
    private void ApplyComplexUpdate(string name, byte[] data) {
        // An empty value is a container the server never stored
        if (data.Length == 0) {
            return;
        }

        var (snapshot, changes) = ProjectionOps.Decode(data);
        SendComplexChanges(name);
        ComplexFieldApplier.Apply(name, snapshot, changes);
        if (_lastComplex != null) {
            _lastComplex[name] = ComplexFieldReader.Read(name);
        }
    }

    /// <summary>
    /// Update hook to check for changes in the PlayerData instance.
    /// </summary>
    private void OnUpdatePlayerData() {
        var pd = PlayerData.instance;
        if (_lastPlayerData == null) {
            return;
        }

        var gm = global::GameManager.instance;
        if (!gm) {
            return;
        }

        if (gm.GameState == GameState.MAIN_MENU) {
            return;
        }

        for (var i = 0; i < _playerDataSimpleSyncFields.Count; i++) {
            if (_playerDataChanged[i] is { } changed && !changed(pd, _lastPlayerData)) {
                continue;
            }

            // In its own method: the closures it sends with would otherwise be allocated for every field, every frame
            SendPlayerDataChange(pd, _lastPlayerData, _playerDataSimpleSyncFields[i]);
        }
    }

    /// <summary>
    /// Send a PlayerData field's change, if it changed since the last read.
    /// </summary>
    /// <param name="pd">The current PlayerData.</param>
    /// <param name="lastPlayerData">The PlayerData with the last values.</param>
    /// <param name="field">The field.</param>
    private void SendPlayerDataChange(PlayerData pd, PlayerData lastPlayerData, FieldInfo field) {
        var currentValue = field.GetValue(pd);
        var lastValue = field.GetValue(lastPlayerData);

        if (Equals(currentValue, lastValue)) {
            return;
        }

        Logger.Debug($"PlayerData value changed from: {lastValue} to {currentValue}");

        field.SetValue(lastPlayerData, currentValue);

        if (field.FieldType == typeof(int)) {
            CheckSendSaveUpdate(
                field.Name,
                () => EncodeSaveDataValue(field.Name, currentValue),
                () => {
                    var delta = (int) currentValue - (int) lastValue;
                    return EncodeSaveDataValue(field.Name, delta);
                }
            );
        } else {
            CheckSendSaveUpdate(field.Name, () => EncodeSaveDataValue(field.Name, currentValue));
        }
    }

    /// <summary>
    /// Callback method for when the scene changes. Used to check for GeoRock, PersistentInt and PersistentBool
    /// instances in the scene.
    /// </summary>
    /// <param name="oldScene">The old scene.</param>
    /// <param name="newScene">The new scene.</param>
    private void OnSceneChanged(Scene oldScene, Scene newScene) {
        _persistentFsmData.Clear();
        _seenPersistents.Clear();
        _roomShared.Clear();
        _persistentScene = newScene;
        WatchPersistents(newScene);

        // (coop, 0.3.21) joined again after the room's items (their Awake joined it as the room loaded), so its turn
        // comes after theirs; shortcut: an enemy brought out later saves after it, fine while shared ids are out at load
        if (_roomSaves != null) _roomSaves.SavePersistentObjects -= OnRoomSaved;
        _roomSaves = global::GameManager.instance;
        if (_roomSaves != null) _roomSaves.SavePersistentObjects += OnRoomSaved;
    }

    /// <summary>
    /// Watch the GeoRock, PersistentInt and PersistentBool instances out in the scene that were not looked at yet.
    /// </summary>
    /// <param name="newScene">The scene.</param>
    private void WatchPersistents(Scene newScene) {
        foreach (var geoRock in Object.FindObjectsByType<GeoRock>(FindObjectsSortMode.None)) {
            var geoRockObject = geoRock.gameObject;

            if (geoRockObject.scene != newScene || !_seenPersistents.Add(geoRock)) {
                continue;
            }

            var persistentItemData = new PersistentItemKey {
                Id = geoRockObject.name,
                SceneName = global::GameManager.GetBaseSceneName(geoRockObject.scene.name)
            };

            Logger.Info($"Found Geo Rock in scene: {persistentItemData}");

            var fsm = geoRock.GetComponent<PlayMakerFSM>();
            if (!fsm) {
                Logger.Info("  Could not find FSM belonging to Geo Rock object, skipping");
                continue;
            }

            var fsmInt = fsm.FsmVariables.GetFsmInt("Hits");

            var persistentFsmData = new PersistentFsmData {
                PersistentItemKey = persistentItemData,
                Owner = geoRock,
                GetCurrentInt = () => fsmInt.Value,
                // (coop, 0.3.21) an arrived 0 on a rock still standing here breaks it as the game's BreakFromBreaker
                // does, its last hit sent as TAKE DAMAGE (only Hits set to 0, it stayed in Idle)
                SetCurrentInt = value => {
                    if (GeoRockHold.Breaks(fsmInt.Value, value)) {
                        fsmInt.Value = 1;
                        fsm.SendEvent("TAKE DAMAGE");
                    } else {
                        fsmInt.Value = value;
                    }
                },
                LastIntValue = fsmInt.Value
            };

            _persistentFsmData.Add(persistentFsmData);
        }

        foreach (var persistentBoolItem in Object.FindObjectsByType<PersistentBoolItem>(FindObjectsSortMode.None)) {
            var itemObject = persistentBoolItem.gameObject;

            if (itemObject.scene != newScene || !_seenPersistents.Add(persistentBoolItem)) {
                continue;
            }

            // The id and scene the game saves the object under
            var persistentItemData = new PersistentItemKey {
                Id = persistentBoolItem.ItemData.ID,
                SceneName = persistentBoolItem.ItemData.SceneName
            };

            Logger.Info($"Found persistent bool in scene: {persistentItemData}");

            Func<bool>? getCurrentBoolFunc = null;
            Action<bool>? setCurrentBoolAction = null;
            System.Action? fsmTick = null;

            var fsm = FSMUtility.FindFSMWithPersistentBool(itemObject.GetComponents<PlayMakerFSM>());
            if (fsm) {
                // (0.3.33) an arrived "done" no other path plays (a moss berry the other player took) sends the FSM
                // where its room-load check sends a done one, once nothing has played its own sequence for a moment:
                // a copied swing's break, arriving 10 to 20 ms after the value, still plays out (PersistentApply.DoneState)
                var checks = itemObject.GetComponent<HealthManager>() ? [] : DoneChecks(fsm);
                var doneHold = new ArenaWinHold();
                if (checks.Count > 0) {
                    fsmTick = () => {
                        if (!fsm) return;
                        var done = PersistentApply.DoneState(fsm.ActiveStateName, checks);
                        if (doneHold.Due(Time.unscaledTime, done == null)) {
                            Logger.Info($"Arrived done sent {fsm.gameObject.name}'s {fsm.FsmName} from {fsm.ActiveStateName} to {done}");
                            fsm.SetStateAsUpdate(done);
                        }
                    };
                }

                var fsmBool = fsm.FsmVariables.GetFsmBool("Activated");
                getCurrentBoolFunc = () => fsmBool.Value;
                setCurrentBoolAction = value => {
                    var before = fsmBool.Value;
                    fsmBool.Value = value;
                    // (coop, 0.3.21) a break from another game breaks the live object its own way (ArrivedBreaks)
                    var state = fsm.Fsm?.ActiveState;
                    var arrived = state == null ? null : ArrivedBreaks.Of(fsm.gameObject.name, fsm.FsmName, value, before,
                        state.Transitions.Select(t => t.EventName).ToList());
                    if (arrived is { } how) {
                        Logger.Info($"Arrived break sent to {fsm.gameObject.name}'s {fsm.FsmName} in {state!.Name}: {how.Event ?? how.State}");
                        if (how.Event != null) fsm.SendEvent(how.Event);
                        else fsm.SetStateAsUpdate(how.State);
                    } else if (value && !before) {
                        doneHold.Left(Time.unscaledTime);
                    }
                };
            }

            var vinePlatform = itemObject.GetComponent<VinePlatform>();
            if (vinePlatform) {
                getCurrentBoolFunc = () => vinePlatform.activated;
                setCurrentBoolAction = value => vinePlatform.activated = value;
            }

            var breakable = itemObject.GetComponent<Breakable>();
            if (breakable) {
                getCurrentBoolFunc = () => breakable.isBroken;
                setCurrentBoolAction = value => {
                    if (breakable.isBroken == value) return;
                    breakable.isBroken = value;
                    // Match the game's saved-break handler so the intact mesh and collision go away too.
                    if (value) breakable.SetAlreadyBroken();
                };
            }

            var dreamPlant = itemObject.GetComponent<DreamPlant>();
            if (dreamPlant) {
                getCurrentBoolFunc = () => dreamPlant.completed;
                setCurrentBoolAction = value => dreamPlant.completed = value;
            }

            var dreamPlantOrb = itemObject.GetComponent<DreamPlantOrb>();
            if (dreamPlantOrb) {
                getCurrentBoolFunc = () => dreamPlantOrb.pickedUp;
                setCurrentBoolAction = value => dreamPlantOrb.pickedUp = value;
            }

            // A lever another player turned on plays its own hit here (its sound, then its gates' opening sequence);
            // loading the value jumped its gates open with none (0.3.21, Bone_01's Great Bone Gate)
            var lever = itemObject.GetComponent<Lever_tk2d>();
            if (lever) {
                getCurrentBoolFunc = persistentBoolItem.GetCurrentValue;
                setCurrentBoolAction = value => {
                    var action = lever.isActiveAndEnabled
                        ? PersistentApply.ForLever(value, LeverHit.IsActivated(lever))
                        : LeverArrival.Load;
                    if (action == LeverArrival.Hit) {
                        LeverHit.Play(lever);
                    } else if (action == LeverArrival.Load) {
                        persistentBoolItem.PreSetup();
                    }
                };
            }

            // (0.3.21 Task 8) the other lever class the same: its own hit, once (Bone_08's lever)
            var plainLever = itemObject.GetComponent<Lever>();
            if (plainLever) {
                getCurrentBoolFunc = persistentBoolItem.GetCurrentValue;
                setCurrentBoolAction = value => {
                    var action = plainLever.isActiveAndEnabled
                        ? PersistentApply.ForLever(value, LeverHit.IsActivated(plainLever))
                        : LeverArrival.Load;
                    if (action == LeverArrival.Hit) {
                        LeverHit.Play(plainLever);
                    } else if (action == LeverArrival.Load) {
                        persistentBoolItem.PreSetup();
                    }
                };
            }

            // Any other saved object (pickups, levers, ...): read it as the game does, and apply an arriving value
            // through the game's own loading, from the value stored in SceneData
            if (getCurrentBoolFunc == null || setCurrentBoolAction == null) {
                getCurrentBoolFunc = persistentBoolItem.GetCurrentValue;
                setCurrentBoolAction = _ => {
                    if (LoadsArrivedObjects()) persistentBoolItem.PreSetup();
                };
            }

            // (coop, 0.3.21) an enemy another game killed: its copy here never runs its own Die (HealthManager.isDead
            // stays false), so leaving the room saved it alive over the arrived death (Bone_04's Rock Roller); the
            // arrived death overrides the item's value, which its save then keeps (a semi-persistent reset still
            // sets it back)
            if (itemObject.GetComponent<HealthManager>()) {
                var load = setCurrentBoolAction;
                setCurrentBoolAction = value => {
                    load(value);
                    if (value && KeepsArrivedDeaths()) persistentBoolItem.SetValueOverride(true);
                };
            }

            // A gate its own lever here is opening keeps its sequence: the other game's value, sent as that game's
            // sequence started, loaded it open mid-way (0.3.21, Bone_04's Bone Gate)
            var openingLever = LeverHit.LeverOf(itemObject);
            var openingPlain = LeverHit.PlainLeverOf(itemObject);
            if (openingLever || openingPlain) {
                var load = setCurrentBoolAction;
                setCurrentBoolAction = value => {
                    var leverOn = openingLever
                        ? LeverHit.IsActivated(openingLever!)
                        : openingPlain && LeverHit.IsActivated(openingPlain!);
                    if (!PersistentApply.LeftToItsLever(value, leverOn)) {
                        load(value);
                    }
                };
            }

            // A wave arena running or ending here keeps its own end: the other game's win, loaded, completed it at
            // once with a quick gate open (0.3.21, Bone_18's arena)
            var battle = itemObject.GetComponent<BattleScene>();
            System.Action? arenaTick = null;
            if (battle) {
                var loadWin = setCurrentBoolAction;
                var held = new ArenaWinHold();
                setCurrentBoolAction = value => {
                    if (!PersistentApply.LeftToItsArena(value, battle && ArenaState.Started(battle), battle && ArenaState.Done(battle))) {
                        loadWin(value);
                    } else if (value && ArenaWinHold.Loads()) {
                        held.Left(Time.unscaledTime);
                        Logger.Info($"Arena {persistentItemData} left to its own end: started {ArenaState.Started(battle)}, completed {ArenaState.Done(battle)}");
                    }
                };
                // with the room's win message missing, a left win is loaded after all (arena_after, 0.3.21)
                arenaTick = () => {
                    if (battle && held.Due(Time.unscaledTime, ArenaState.Done(battle))) {
                        // the win's stored value may have gone back to this game's own since it came (a run's held load
                        // read it false and left the arena running): stored again before the game's own load reads it
                        var bools = SceneData.instance.PersistentBools;
                        var stored = bools.TryGetValue(persistentItemData.SceneName, persistentItemData.Id, out var saved) && saved.Value;
                        Logger.Info($"Arena {persistentItemData} not ending {ArenaWinHold.GraceS} s after the other game's win: loaded (started {ArenaState.Started(battle)}, its stored win {stored})");
                        if (ArenaWinHold.StoresAgain()) {
                            if (saved != null) {
                                saved.Value = true;
                            } else {
                                bools.SetValue(new PersistentItemData<bool> { ID = persistentItemData.Id, SceneName = persistentItemData.SceneName, Value = true });
                            }
                        }
                        loadWin(true);
                        Logger.Info($"Arena {persistentItemData} after the load: started {ArenaState.Started(battle)}, completed {ArenaState.Done(battle)}");
                    }
                };
            }

            var persistentFsmData = new PersistentFsmData {
                PersistentItemKey = persistentItemData,
                Owner = persistentBoolItem,
                Semi = persistentBoolItem.GetIsSemiPersistent(),
                Enemies = itemObject.GetComponent<HealthManager>()
                    ? EnemiesWithId(persistentItemData.Id, persistentItemData.SceneName)
                    : 0,
                GetCurrentBool = getCurrentBoolFunc,
                SetCurrentBool = setCurrentBoolAction,
                Tick = fsmTick + arenaTick,
                LastBoolValue = SceneData.instance.PersistentBools.TryGetValue(
                    persistentItemData.SceneName,
                    persistentItemData.Id,
                    out var saved
                )
                    // The game is about to load this value into the object; that is not a change to send
                    ? saved.Value
                    : getCurrentBoolFunc.Invoke()
            };

            _persistentFsmData.Add(persistentFsmData);
            if (persistentFsmData.Enemies > 1) {
                _roomShared[persistentItemData] = (persistentFsmData.Enemies, persistentFsmData.Semi);
            }
        }

        foreach (var persistentIntItem in Object.FindObjectsByType<PersistentIntItem>(FindObjectsSortMode.None)) {
            var itemObject = persistentIntItem.gameObject;

            if (itemObject.scene != newScene || !_seenPersistents.Add(persistentIntItem)) {
                continue;
            }

            var persistentItemData = new PersistentItemKey {
                Id = persistentIntItem.ItemData.ID,
                SceneName = persistentIntItem.ItemData.SceneName
            };

            Logger.Info($"Found persistent int in scene: {persistentItemData}");

            // Read it as the game does, and apply an arriving value through the game's own loading; (0.3.21) a live
            // StateChangeSequence behind it plays its states as the doer's game did (PersistentApply.ForSequence)
            var sequence = itemObject.GetComponent<StateChangeSequence>();
            var holder = itemObject.GetComponent<BreakableHolder>();
            var cache = RosaryHits.CacheOf(persistentIntItem);
            var persistentFsmData = new PersistentFsmData {
                PersistentItemKey = persistentItemData,
                Owner = persistentIntItem,
                Semi = persistentIntItem.GetIsSemiPersistent(),
                GetCurrentInt = persistentIntItem.GetCurrentValue,
                SetCurrentInt = value => {
                    // (0.3.21) a live BreakableHolder with more hits left plays the doer's hits (PersistentApply.ForHolder)
                    if (holder && PersistentApply.ForHolder(value, HolderHits.Left(holder), holder.isActiveAndEnabled)) {
                        HolderHits.Play(holder, value);
                        return;
                    }

                    // (0.3.21) a live RosaryCache with fewer hits is owed the doer's (PersistentApply.ForCache)
                    if (cache && PersistentApply.ForCache(value, RosaryHits.State(cache!), cache!.isActiveAndEnabled)) {
                        RosaryHits.Owe(cache!, value);
                        return;
                    }

                    var action = sequence
                        ? PersistentApply.ForSequence(value, SequenceState(sequence), sequence.isActiveAndEnabled)
                        : SequenceArrival.Load;
                    if (action == SequenceArrival.Play) {
                        sequence.SetState(value);
                    } else if (action == SequenceArrival.Load) {
                        persistentIntItem.PreSetup();
                    }
                },
                LastIntValue = SceneData.instance.PersistentInts.TryGetValue(
                    persistentItemData.SceneName,
                    persistentItemData.Id,
                    out var saved
                )
                    ? saved.Value
                    : persistentIntItem.GetCurrentValue()
            };

            _persistentFsmData.Add(persistentFsmData);
        }
    }

    /// <summary>(0.3.21) A StateChangeSequence's state now (its stateValue, what its PersistentIntItem saves).</summary>
    private static readonly HarmonyLib.AccessTools.FieldRef<StateChangeSequence, int> SequenceState =
        HarmonyLib.AccessTools.FieldRefAccess<StateChangeSequence, int>("stateValue");

    /// <summary>
    /// Checks if a save update should be sent and send it using the encode function to encode the value of the
    /// changed variable.
    /// </summary>
    /// <param name="name">The name of the variable that was changed.</param>
    /// <param name="encodeFunc">Function to encode the value of the variable to a byte array.</param>
    /// <param name="deltaEncodeFunc">Function to encode the delta value of the variable of the type is applicable.
    /// </param>
    private void CheckSendSaveUpdate(string name, Func<byte[]> encodeFunc, Func<byte[]>? deltaEncodeFunc = null) {
        // If we are not connected or the 'permadeathMode' is 2, meaning we have broken/lost Steel Soul
        if (!_netClient.IsConnected || PlayerData.instance.GetInt("permadeathMode") == 2) {
            return;
        }

        if (!SaveDataMapping.PlayerDataVarProperties.TryGetValue(name, out var varProps)) {
            Logger.Info($"Not in save data values, not sending save update ({name})");
            return;
        }

        if (!varProps.Sync) {
            Logger.Info($"Value should not sync, not sending save update ({name})");
            return;
        }

        // If we should do the scene host check and the player is not scene host, skip sending
        if (!varProps.IgnoreSceneHost && !_entityManager.IsSceneHost) {
            Logger.Info($"Not scene host, but required, not sending save update ({name})");
            return;
        }

        if (!SaveDataMapping.PlayerDataIndices.TryGetValue(name, out var index)) {
            Logger.Info($"Cannot find save data index, not sending save update ({name})");
            return;
        }

        // Only shared values travel as deltas; the server stores a per-player value as it arrives, so an Item value
        // with item sharing off must be sent whole
        var shared = SaveSyncRules.IsShared(
            varProps.Kind,
            varProps.SyncType == SaveDataMapping.SyncType.Server,
            _serverSettings.ItemSharing
        );

        Func<byte[]> toUseEncodeFunc;
        if (varProps.Additive && shared && deltaEncodeFunc != null) {
            toUseEncodeFunc = deltaEncodeFunc;

            Logger.Debug($"Sending \"{name}\" as save update (additive)");
        } else {
            toUseEncodeFunc = encodeFunc;

            Logger.Debug($"Sending \"{name}\" as save update");
        }

        SendSaveUpdate(
            index, toUseEncodeFunc.Invoke(), ClaimHooks.MarkerFor(name, varProps.Kind == SaveKind.Item, null),
            toUseEncodeFunc == deltaEncodeFunc
        );
    }

    /// <summary>
    /// (coop) The game's own save, skipped in a friend's game while it plays in the host's world, and answered as saved so
    /// the game's flows that wait for it go on. The friend's progress lives in the host's save (its own values in the
    /// host's mod save); the game saves by itself at a bench and when a quest ends, and a friend's game in co-op is on
    /// profile 0, so it wrote user.dat (slot 0), its restore point and shared.dat into the friend's own save folder.
    /// </summary>
    /// <summary>
    /// (coop) A friend's game (connected, not hosting) deletes no version backups: its new game in the host's world ran
    /// the game's RunStartNewGame, which deletes those of the slot its menu last loaded, the player's own.
    /// </summary>
    private void KeepBackupsUnlessHosting(
        Action<global::Platform, int, Action<bool>> orig,
        global::Platform self,
        int slot,
        Action<bool> callback
    ) {
        if (_netClient.IsConnected && !IsHostingServer) {
            Logger.Info($"Kept slot {slot}'s version backups: this game plays in the host's world");
            callback?.Invoke(true);
            return;
        }

        orig(self, slot, callback);
    }

    private void SaveGameUnlessFriend(
        Action<global::GameManager, int, Action<bool>, bool, AutoSaveName> orig,
        global::GameManager self,
        int saveSlot,
        Action<bool> callback,
        bool withAutoSave,
        AutoSaveName autoSaveName
    ) {
        if (_netClient.IsConnected && !IsHostingServer && SkipsFriendSaves()) {
            SendGuestLoadout();
            Logger.Info("Skipped the game's own save: this game plays in the host's world");
            callback?.Invoke(true);
            return;
        }

        orig(self, saveSlot, callback, withAutoSave, autoSaveName);
    }

    /// <summary>
    /// (coop, 0.3.21) Whether an arriving value of a saved object with no handler of its own (a pickup taken in the
    /// other game) loads here at once, through the game's own load.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)] // pickups_at_once's twin switches it off with a patch
    private static bool LoadsArrivedObjects() => true;

    /// <summary>
    /// A saved object's FSM states for PersistentApply.DoneState: each one's name, the event its test of the Activated
    /// bool sends when true (null: no such test), and its transitions by event.
    /// </summary>
    private static List<(string, string?, IReadOnlyDictionary<string, string>)> DoneChecks(PlayMakerFSM fsm) {
        var states = fsm.FsmStates.Select(state => (
            state.Name,
            state.Actions.OfType<HutongGames.PlayMaker.Actions.BoolTest>()
                .FirstOrDefault(test => test.boolVariable?.Name == "Activated")?.isTrue?.Name,
            (IReadOnlyDictionary<string, string>) state.Transitions
                .Where(t => !string.IsNullOrEmpty(t.EventName) && !string.IsNullOrEmpty(t.ToState))
                .GroupBy(t => t.EventName)
                .ToDictionary(g => g.Key, g => g.First().ToState)
        )).ToList();
        return states.Any(state => state.Item2 != null) ? states : [];
    }

    /// <summary>(coop) Whether a friend's game skips its own saves while in the host's world.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)] // a check's twin switches it off with a patch
    private static bool SkipsFriendSaves() => true;

    /// <summary>
    /// Send a save update, numbered and held for a minute, so one a dropped connection lost goes out again when this
    /// player joins the same host again.
    /// </summary>
    /// <param name="index">The save data index.</param>
    /// <param name="value">The encoded value.</param>
    /// <param name="claim">(coop) The one-of-a-kind action the change is part of, or "" (decision "The lock";
    /// ClaimHooks.MarkerFor).</param>
    /// <param name="delta">Whether the value is a change to add rather than the new value.</param>
    private void SendSaveUpdate(ushort index, byte[] value, string claim, bool delta = false) {
        _netClient.UpdateManager.SetSaveUpdate(
            index, value, _held.Add(index, value, delta, Time.unscaledTimeAsDouble, claim), claim
        );
    }

    /// <summary>
    /// The save updates to offer the host at a join: those this game held from the server run it was last in, or
    /// null.
    /// </summary>
    public HeldSaveData? HeldForRejoin() => _held.ForRejoin() is var (runId, updates)
        ? new HeldSaveData {
            RunId = runId,
            Updates = updates.Select(u => new SaveUpdate {
                    Number = u.Number, SaveDataIndex = u.Index, Value = u.Value, Claim = u.Claim
                })
                .ToList()
        }
        : null;

    /// <summary>
    /// Forget the world objects whose part the game destroyed: they throw when read or set (every frame in rooms such
    /// as Library_13, and at a join after leaving a room for the main menu).
    /// </summary>
    private void DropDestroyedPersistents() =>
        _persistentFsmData.RemoveAll(data => {
            if (data?.Owner is not { } owner || owner != null) return false;
            // a bool whose object went in the frame it changed: its stored change still goes out (DroppedChange)
            if (!data.IsInt && SceneData.instance != null) {
                var has = SceneData.instance.PersistentBools.TryGetValue(data.PersistentItemKey.SceneName, data.PersistentItemKey.Id, out var stored);
                if (DroppedChange.Of(has, has && stored.Value, data.LastBoolValue) is { } change) {
                    Logger.Info($"Dropped destroyed {data.PersistentItemKey}: stored {change}, last compared {data.LastBoolValue}");
                    if (DroppedChange.Sends()) SendBoolChange(data, change);
                }
            }
            return true;
        });

    /// <summary>
    /// (coop, 0.3.21) This game's death or bench rest resets its semi-persistent values (killed Pilgrims) as the game
    /// alone does; first each synced one goes out as a reset, so the server drops it and every other game runs its own
    /// reset (live items too) and the players' games bring them back alike (probe_kill_save: only the resting or dying
    /// player's game had).
    /// </summary>
    private void ResetSemiEverywhere(Action<global::GameManager> orig, global::GameManager self) {
        if (!_applyingSemiReset && _netClient.IsConnected && SemiPersistence.AsAlone() && SceneData.instance != null) {
            var resets = new List<(ushort, byte[])>();
            SceneData.instance.PersistentBools.Mutate(item => {
                var key = new PersistentItemKey { Id = item.ID, SceneName = item.SceneName };
                if (item.IsSemiPersistent && SaveDataMapping.PersistentBoolVarProperties.TryGetValue(key, out var props) &&
                    props.Sync && SaveDataMapping.PersistentBoolIndices.TryGetValue(key, out var index)) {
                    resets.Add((index, SemiPersistence.ResetOf((byte) (item.Value ? 1 : 0))));
                }
            });
            SceneData.instance.PersistentInts.Mutate(item => {
                var key = new PersistentItemKey { Id = item.ID, SceneName = item.SceneName };
                if (item.IsSemiPersistent && SaveDataMapping.PersistentIntVarProperties.TryGetValue(key, out var props) &&
                    props.Sync && SaveDataMapping.PersistentIntIndices.TryGetValue(key, out var index)) {
                    resets.Add((index, SemiPersistence.ResetOf((byte) item.Value)));
                }
            });
            foreach (var (index, value) in resets) {
                SendSaveUpdate(index, value, "");
            }

            Logger.Info($"Semi-persistent values reset in this game: {resets.Count} sent as resets");
        }

        orig(self);
    }

    /// <summary>
    /// Whether saved objects that come out after the scene loaded are watched too.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)] // a check's twin switches it off with a patch
    private static bool TracksLateItems() => true;

    /// <summary>(coop, 0.3.21) Whether an enemy another game killed keeps its arrived death in this game's save. Not
    /// inlined: the enemy sweep's twin (--skip-save) skips it.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool KeepsArrivedDeaths() => true;

    /// <summary>(coop, 0.3.21) How many enemies of the loaded rooms save under this id (SSMP's copies have their own).</summary>
    private static int EnemiesWithId(string id, string scene) {
        var n = 0;
        foreach (var item in Object.FindObjectsByType<PersistentBoolItem>(FindObjectsInactive.Include,
                     FindObjectsSortMode.None)) {
            if (item.ItemData.ID == id && item.ItemData.SceneName == scene && item.GetComponent<HealthManager>()) n++;
        }

        return n;
    }

    /// <summary>
    /// (coop, 0.3.21) The game saves the room (GameManager.SavePersistentObjects: leaving it, a hazard respawn or a
    /// bench save; a hook on SaveLevelState never ran at a leave): its enemies' ids and this game's scene host role are
    /// noted, and the next update sends the shared ones' deaths (<see cref="SendRoomSavedDeaths"/>). Read here, the
    /// value came from before the room's enemies saved (this handler ran first: the both-killed probe sent one leave
    /// late).
    /// </summary>
    private void OnRoomSaved() {
        if (!_netClient.IsConnected || SceneData.instance == null) return;

        // noted as the room was watched: a killed enemy's own object is gone by its leave (only SSMP's copies were found)
        var shared = new Dictionary<PersistentItemKey, (int n, bool semi)>(_roomShared);
        _roomSaved = (shared, _entityManager.IsSceneHost);
    }

    /// <summary>
    /// (coop, 0.3.21) After a room save (<see cref="OnRoomSaved"/>), as the room's scene host: an enemy id two or more
    /// enemies share goes out if its saved value is a death (both killed), the value a game alone keeps; its kill was
    /// held (<see cref="SemiPersistence.HoldsKill"/>), and a False is never sent.
    /// </summary>
    private void SendRoomSavedDeaths() {
        if (_roomSaved is not { } room) return;
        var (shared, host) = room;
        _roomSaved = null;
        if (!_netClient.IsConnected || SceneData.instance == null) return;

        foreach (var (key, (n, semi)) in shared) {
            var stored = SceneData.instance.PersistentBools.TryGetValue(key.SceneName, key.Id, out var saved) &&
                         saved.Value;
            if (!SemiPersistence.SendsLeave(n, stored, host) ||
                !SaveDataMapping.PersistentBoolVarProperties.TryGetValue(key, out var props) || !props.Sync ||
                !SaveDataMapping.PersistentBoolIndices.TryGetValue(key, out var index)) continue;
            Logger.Info($"Sending the room's saved death of {key} ({n} enemies share the id)");
            SendSaveUpdate(
                index, SemiPersistence.Encode(1, semi && SemiPersistence.AsAlone()),
                ClaimHooks.MarkerFor(null, false, $"{key.SceneName}:{key.Id}")
            );
        }
    }

    /// <summary>A saved bool's new value: logged, kept as the last compared, and sent if it is synced.</summary>
    private void SendBoolChange(PersistentFsmData data, bool value) {
        data.LastBoolValue = value;

        var itemData = data.PersistentItemKey;

        Logger.Info($"Value for {itemData} changed to: {value}");

        if (!_netClient.IsConnected) {
            return;
        }

        if (SemiPersistence.HoldsKill(data.Enemies)) {
            Logger.Info($"Held to the room's save: {itemData} ({data.Enemies} enemies share the id)");
            return;
        }

        if (!SaveDataMapping.PersistentBoolVarProperties.TryGetValue(itemData, out var varProps) ||
            !varProps.Sync) {
            Logger.Info(
                $"Not in persistent bool save data values or false in sync props, not sending save update ({itemData.Id}, {itemData.SceneName})"
            );
            return;
        }

        // If we should do the scene host check and the player is not scene host, skip sending
        // (Silkbound) unless this game runs the enemy the item is: its kill was made here (grab hand-over)
        if (!varProps.IgnoreSceneHost && !_entityManager.IsSceneHost && !_entityManager.RunsHanded(itemData.Id)) {
            Logger.Info(
                $"Not scene host, not sending persistent bool save update ({itemData.Id}, {itemData.SceneName})"
            );
            return;
        }

        if (!SaveDataMapping.PersistentBoolIndices.TryGetValue(itemData, out var index)) {
            Logger.Info(
                $"Cannot find persistent bool save data index, not sending save update ({itemData.Id}, {itemData.SceneName})"
            );
            return;
        }

        Logger.Info($"Sending persistent bool ({itemData.Id}, {itemData.SceneName}) as save update");

        SendSaveUpdate(
            index, SemiPersistence.Encode((byte) (value ? 1 : 0), data.Semi && SemiPersistence.AsAlone()),
            ClaimHooks.MarkerFor(null, false, $"{itemData.SceneName}:{itemData.Id}")
        );
    }

    /// <summary>
    /// Called every unity update. Used to check for changes in the GeoRock/PersistentInt/PersistentBool FSMs.
    /// </summary>
    private void OnUpdatePersistents() {
        SendRoomSavedDeaths();
        DropDestroyedPersistents();

        // (coop, 0.3.21) another game's death or bench rest: this game resets as its own would, live items too (the
        // game alone's ResetSemiPersistentObjects), once for the burst of values
        if (_semiResetDue && global::GameManager.instance is { } gameManager) {
            _semiResetDue = false;
            _applyingSemiReset = true;
            try {
                gameManager.ResetSemiPersistentItems();
                Logger.Info("Semi-persistent values reset as another game's death or bench rest did");
            } finally {
                _applyingSemiReset = false;
            }
        }

        using var enumerator = _persistentFsmData.GetEnumerator();

        while (enumerator.MoveNext()) {
            var persistentFsmData = enumerator.Current;
            if (persistentFsmData == null) {
                continue;
            }

            persistentFsmData.Tick?.Invoke();

            if (persistentFsmData.IsInt) {
                var value = persistentFsmData.GetCurrentInt.Invoke();
                if (persistentFsmData.Held.Due(Time.unscaledTime, value) is { } held) {
                    Logger.Info($"Geo rock {persistentFsmData.PersistentItemKey} set to the scene host's {held} (this game had {value})");
                    persistentFsmData.SetCurrentInt.Invoke(held);
                    persistentFsmData.LastIntValue = held;
                    continue;
                }

                if (value == persistentFsmData.LastIntValue) {
                    continue;
                }

                persistentFsmData.LastIntValue = value;

                var itemData = persistentFsmData.PersistentItemKey;

                Logger.Info($"Value for {itemData} changed to: {value}");

                if (!_netClient.IsConnected) {
                    continue;
                }

                if (SaveDataMapping.GeoRockBools.TryGetValue(itemData, out var shouldSync) && shouldSync) {
                    if (!_entityManager.IsSceneHost) {
                        Logger.Info(
                            $"Not scene host, not sending geo rock save update ({itemData.Id}, {itemData.SceneName})"
                        );
                        continue;
                    }

                    if (!SaveDataMapping.GeoRockIndices.TryGetValue(itemData, out var index)) {
                        Logger.Info(
                            $"Cannot find geo rock save data index, not sending save update ({itemData.Id}, {itemData.SceneName})"
                        );
                        continue;
                    }

                    Logger.Info($"Sending geo rock ({itemData.Id}, {itemData.SceneName}) as save update");

                    SendSaveUpdate(index, [(byte) value], ClaimHooks.MarkerFor(null, false, $"{itemData.SceneName}:{itemData.Id}"));
                } else if (
                    SaveDataMapping.PersistentIntVarProperties.TryGetValue(itemData, out var varProps) &&
                    varProps.Sync
                ) {
                    // If we should do the scene host check and the player is not scene host, skip sending
                    if (!varProps.IgnoreSceneHost && !_entityManager.IsSceneHost &&
                        !_entityManager.RunsHanded(itemData.Id)) {
                        Logger.Info(
                            $"Not scene host, not sending persistent int save update ({itemData.Id}, {itemData.SceneName})"
                        );
                        continue;
                    }

                    if (!SaveDataMapping.PersistentIntIndices.TryGetValue(itemData, out var index)) {
                        Logger.Info(
                            $"Cannot find persistent int save data index, not sending save update ({itemData.Id}, {itemData.SceneName})"
                        );
                        continue;
                    }

                    Logger.Info($"Sending persistent int ({itemData.Id}, {itemData.SceneName}) as save update");

                    SendSaveUpdate(
                        index, SemiPersistence.Encode((byte) value, persistentFsmData.Semi && SemiPersistence.AsAlone()),
                        ClaimHooks.MarkerFor(null, false, $"{itemData.SceneName}:{itemData.Id}")
                    );
                } else {
                    Logger.Info("Cannot find persistent int/geo rock data bool, not sending save update");
                }
            } else {
                var value = persistentFsmData.GetCurrentBool.Invoke();
                if (value == persistentFsmData.LastBoolValue) {
                    continue;
                }

                SendBoolChange(persistentFsmData, value);
            }
        }

        // A saved object the story brings out after the room loaded (Bonetown's Fixer Pilgrim and its talk count) is
        // watched from then on, or its changes never reach the other players. It is looked for after the compare above,
        // so its first compare comes a frame later, once its Start has loaded its saved value: switched on in this
        // frame, it still holds its default, which would go out as a change.
        if (TracksLateItems() && Time.unscaledTime >= _nextPersistentLook) {
            _nextPersistentLook = Time.unscaledTime + 0.5f;
            WatchPersistents(_persistentScene);
        }
    }

    /// <summary>
    /// Called every unity update. Used to check for changes in non-primitive variables in the PlayerData.
    /// </summary>
    private void OnUpdateCompounds() {
        void CheckUpdates<TVar, TCheck>(
            List<string?> variableNames,
            Dictionary<string?, TCheck> checkDict,
            Func<TVar, TCheck> newCheckFunc,
            Func<TCheck, TCheck, bool> changeFunc,
            Func<object, object, byte[]> deltaEncodeFunc = null
        ) {
            foreach (var varName in variableNames) {
                // Get current value from player data based on the variable name
                var currentValue = (TVar) typeof(PlayerData).GetField(varName).GetValue(PlayerData.instance);
                // Get the value with which to check whether this current value is new or not
                // In some cases this is the same value, in others this is a hash of the value
                var currentCheckValue = newCheckFunc.Invoke(currentValue);

                // Check if the dictionary contains the last value to check against
                if (!checkDict.TryGetValue(varName, out var lastCheckValue)) {
                    // If not, we put the value in the dictionary and continue
                    checkDict[varName] = currentCheckValue;
                    continue;
                }

                // Invoke the change function to check whether there is a difference between the current and last value
                if (!changeFunc(currentCheckValue, lastCheckValue)) {
                    continue;
                }

                Logger.Debug($"Compound variable ({varName}) changed value");

                // Since the value changed, we update it in the dictionary
                checkDict[varName] = currentCheckValue;

                if (deltaEncodeFunc == null) {
                    CheckSendSaveUpdate(varName, () => EncodeSaveDataValue(varName, currentValue));
                } else {
                    var lastValue = _lastPlayerData.GetVariable<TVar>(varName);

                    CheckSendSaveUpdate(
                        varName,
                        () => EncodeSaveDataValue(varName, currentValue),
                        () => deltaEncodeFunc.Invoke(currentValue, lastValue)
                    );

                    // Also update the current value in the PlayerData instance for last values
                    // We copy the value, because otherwise it will be updated whenever the list is updated
                    _lastPlayerData.SetVariable(varName, (TVar) GetCompoundCopy(currentValue));
                }
            }
        }

        CheckUpdates<List<string>, int>(
            SaveDataMapping.StringListVariables,
            _listHashes,
            GetListHashCode,
            (hash1, hash2) => hash1 != hash2,
            (currentValue, lastValue) => {
                var currentList = currentValue as List<string> ?? [];
                var lastList = lastValue as List<string> ?? [];

                // TODO: also allow for negative updates, where something is deleted from the list
                // this also holds for the other two lambdas below
                var deltaList = currentList.Except(lastList).ToList();

                Logger.Debug(
                    $"String list var updated, currentList: {string.Join(", ", currentList)}, lastList: {string.Join(", ", lastList)}, deltaList: {string.Join(", ", deltaList)}"
                );

                return EncodeSaveDataValue(null, deltaList);
            }
        );

        CheckUpdates<BossSequenceDoor.Completion, BossSequenceDoor.Completion>(
            SaveDataMapping.BossSequenceDoorCompletionVariables,
            _bsdCompHashes,
            bsdComp => bsdComp,
            (b1, b2) =>
                b1.canUnlock != b2.canUnlock ||
                b1.unlocked != b2.unlocked ||
                b1.completed != b2.completed ||
                b1.allBindings != b2.allBindings ||
                b1.noHits != b2.noHits ||
                b1.boundNail != b2.boundNail ||
                b1.boundShell != b2.boundShell ||
                b1.boundCharms != b2.boundCharms ||
                b1.boundSoul != b2.boundSoul
        );

        CheckUpdates<BossStatue.Completion, BossStatue.Completion>(
            SaveDataMapping.BossStatueCompletionVariables,
            _bsCompHashes,
            bsComp => bsComp,
            (b1, b2) =>
                b1.hasBeenSeen != b2.hasBeenSeen ||
                b1.isUnlocked != b2.isUnlocked ||
                b1.completedTier1 != b2.completedTier1 ||
                b1.completedTier2 != b2.completedTier2 ||
                b1.completedTier3 != b2.completedTier3 ||
                b1.seenTier3Unlock != b2.seenTier3Unlock ||
                b1.usingAltVersion != b2.usingAltVersion
        );

        CheckUpdates<List<Vector3>, int>(
            SaveDataMapping.VectorListVariables,
            _listHashes,
            GetListHashCode,
            (hash1, hash2) => hash1 != hash2,
            (currentValue, lastValue) => {
                var currentList = currentValue as List<Vector3> ?? [];
                var lastList = lastValue as List<Vector3> ?? [];

                var deltaList = currentList.Except(lastList).ToList();

                Logger.Debug(
                    $"Vector3 list var updated, currentList: {string.Join(", ", currentList)}, lastList: {string.Join(", ", lastList)}, deltaList: {string.Join(", ", deltaList)}"
                );

                return EncodeSaveDataValue(null, deltaList);
            }
        );

        CheckUpdates<List<int>, int>(
            SaveDataMapping.IntListVariables,
            _listHashes,
            GetListHashCode,
            (hash1, hash2) => hash1 != hash2,
            (currentValue, lastValue) => {
                var currentList = currentValue as List<int> ?? [];
                var lastList = lastValue as List<int> ?? [];

                var deltaList = currentList.Except(lastList).ToList();

                Logger.Debug(
                    $"Integer list var updated, currentList: {string.Join(", ", currentList)}, lastList: {string.Join(", ", lastList)}, deltaList: {string.Join(", ", deltaList)}"
                );

                return EncodeSaveDataValue(null, deltaList);
            }
        );

        CheckUpdates<HashSet<string>, int>(
            HashSetVariables,
            _listHashes,
            hashSet => GetListHashCode(hashSet?.ToList()),
            (hash1, hash2) => hash1 != hash2,
            (currentValue, lastValue) => {
                var currentSet = currentValue as HashSet<string> ?? [];
                var lastSet = lastValue as HashSet<string> ?? [];

                var deltaList = currentSet.Except(lastSet).ToList();

                Logger.Debug(
                    $"HashSet string var updated, currentSet: {string.Join(", ", currentSet)}, lastSet: {string.Join(", ", lastSet)}, deltaList: {string.Join(", ", deltaList)}"
                );

                return EncodeSaveDataValue(null, deltaList);
            }
        );
    }

    /// <summary>
    /// Callback method for when a save update is received.
    /// </summary>
    /// <param name="saveUpdate">The save update that was received.</param>
    public void UpdateSaveWithData(SaveUpdate saveUpdate) {
        Logger.Info($"Received save update for index: {saveUpdate.SaveDataIndex}");

        var index = saveUpdate.SaveDataIndex;
        var value = saveUpdate.Value;

        // (coop) The server's value for this player's refused change of a one-of-a-kind action (decision "The lock"):
        // applied to this player's own values too (its money back), which the hosting player's game otherwise keeps
        if (saveUpdate.Claim.Length > 0) {
            Logger.Info($"The server put back save index {index}: {saveUpdate.Claim} is another player's");
            ClaimHooks.PutBack(saveUpdate.Claim);
        }

        _putBack = saveUpdate.Claim.Length > 0;
        try {
            UpdateSaveWithData(index, value);
        } finally {
            _putBack = false;
        }
    }

    /// <summary>
    /// Set the save data from the given CurrentSave by overriding all values.
    /// </summary>
    /// <param name="currentSave">The save data to set.</param>
    public void SetSaveWithData(CurrentSave currentSave) {
        if (IsHostingServer) {
            Logger.Info("Received current save, but player is hosting, not updating");
            return;
        }

        Logger.Info("Received current save, updating...");

        // The per-frame check that drops them is off while not connected, so objects of the room left on the way to
        // the main menu are still listed, and setting one threw and stopped the join before it entered the game
        DropDestroyedPersistents();

        // (0.3.22) One value that can't be applied is skipped, not the whole join (SaveSyncRules.ApplyEach)
        // and logged as an error: CoopQA's error log keeps only Error and Fatal, so a Warn would pass every check unseen
        // (0.3.23 K8) the snapshot's values are a load: their refreshes are a load's (SaveChanges.Refreshes)
        _joining = true;
        try {
            SaveDataMapping.PlayerDataIndices.TryGetValue(CrestLoadout.Field, out var loadoutIndex);
            SaveSyncRules.ApplyEach(
                // Crest unlocks create native slots. Restore personal tools after those slots exist.
                currentSave.SaveData.OrderBy(pair => pair.Key == loadoutIndex),
                UpdateSaveWithData,
                (index, e) => Logger.Error($"Could not apply save data with index {index}, skipping:\n{e}")
            );
        } finally {
            _joining = false;
        }
        _guestLoadoutReady = true;
    }

    /// <summary>
    /// Update the local save with the given data (index and encoded value).
    /// </summary>
    /// <param name="index">The index of the save data.</param>
    /// <param name="encodedValue">A byte array containing the encoded value of the save data.</param>
    /// <exception cref="NotImplementedException">Thrown when the type belonging to the save data cannot be decoded
    /// due to a missing implementation.</exception>
    private void UpdateSaveWithData(ushort index, byte[] encodedValue) {
        var pd = PlayerData.instance;
        var sceneData = SceneData.instance;

        if (SaveDataMapping.PlayerDataIndices.TryGetValue(index, out var name)) {
            // Older guest snapshots can still contain transient values such as isInvincible.
            if (!SaveDataMapping.PlayerDataVarProperties[name].Sync ||
                CheckPlayerSpecificHosting(SaveDataMapping.PlayerDataVarProperties, name)) {
                return;
            }

            if (name == CrestLoadout.Field) {
                CrestLoadout.Apply(pd, (string)DecodeSaveDataValue(name, encodedValue)!);
                _lastGuestLoadout = CrestLoadout.Read(pd);
                return;
            }
            Logger.Info($"Received save update ({index}, {name})");

            if (ComplexFieldSpecs.All.ContainsKey(name)) {
                ApplyComplexUpdate(name, (byte[]) DecodeSaveDataValue(name, encodedValue));
                return;
            }

            var decodedObject = DecodeSaveDataValue(name, encodedValue);
            // (coop, 0.3.22) the value before the arrival: an unchanged one is not refreshed (SaveChanges.Refreshes)
            var own = SaveChanges.Refreshed(name) ? typeof(PlayerData).GetField(name)?.GetValue(pd) : null;

            switch (decodedObject) {
                case bool decodedBool:
                    _lastPlayerData?.SetBool(name, decodedBool);
                    pd.SetBool(name, decodedBool);
                    FleaArrival.Apply(name, decodedBool);
                    break;
                case float decodedFloat:
                    _lastPlayerData?.SetFloat(name, decodedFloat);
                    pd.SetFloat(name, decodedFloat);
                    break;
                case int decodedInt:
                    _lastPlayerData?.SetInt(name, decodedInt);
                    pd.SetInt(name, decodedInt);
                    break;
                case long decodedLong:
                    _lastPlayerData?.SetVariable(name, decodedLong);
                    pd.SetVariable(name, decodedLong);
                    break;
                case ulong decodedULong:
                    _lastPlayerData?.SetVariable(name, decodedULong);
                    pd.SetVariable(name, decodedULong);
                    break;
                case uint decodedUInt:
                    _lastPlayerData?.SetVariable(name, decodedUInt);
                    pd.SetVariable(name, decodedUInt);
                    break;
                case short decodedShort:
                    _lastPlayerData?.SetVariable(name, decodedShort);
                    pd.SetVariable(name, decodedShort);
                    break;
                case ushort decodedUShort:
                    _lastPlayerData?.SetVariable(name, decodedUShort);
                    pd.SetVariable(name, decodedUShort);
                    break;
                case double decodedDouble:
                    _lastPlayerData?.SetVariable(name, decodedDouble);
                    pd.SetVariable(name, decodedDouble);
                    break;
                case string decodedString:
                    _lastPlayerData?.SetString(name, decodedString);
                    pd.SetString(name, decodedString);
                    break;
                case Vector2 decodedVec2:
                    _lastPlayerData?.SetVariable(name, decodedVec2);
                    pd.SetVariable(name, decodedVec2);
                    break;
                case Vector3 decodedVec3:
                    _lastPlayerData?.SetVector3(name, decodedVec3);
                    pd.SetVector3(name, decodedVec3);
                    break;
                case List<string> decodedStringList:
                    // First set the new string list hash, so we don't trigger an update and subsequently a feedback
                    // loop
                    _listHashes[name] = GetListHashCode(decodedStringList);
                    _lastPlayerData?.SetVariable(name, (List<string>) GetCompoundCopy(decodedStringList));
                    pd.SetVariable(name, decodedStringList);
                    break;
                case BossSequenceDoor.Completion decodedBsdComp:
                    // First set the new bsdComp obj in the dict, so we don't trigger an update and subsequently a
                    // feedback loop
                    _bsdCompHashes[name] = decodedBsdComp;
                    _lastPlayerData?.SetVariable(name, (BossSequenceDoor.Completion) GetCompoundCopy(decodedBsdComp));
                    pd.SetVariable(name, decodedBsdComp);
                    break;
                case BossStatue.Completion decodedBsComp:
                    // First set the new bsComp obj in the dict, so we don't trigger an update and subsequently a
                    // feedback loop
                    _bsCompHashes[name] = decodedBsComp;
                    _lastPlayerData?.SetVariable(name, (BossStatue.Completion) GetCompoundCopy(decodedBsComp));
                    pd.SetVariable(name, decodedBsComp);
                    break;
                case List<Vector3> decodedVec3List:
                    // First set the new string list hash, so we don't trigger an update and subsequently a feedback
                    // loop
                    _listHashes[name] = GetListHashCode(decodedVec3List);
                    _lastPlayerData?.SetVariable(name, (List<Vector3>) GetCompoundCopy(decodedVec3List));
                    pd.SetVariable(name, decodedVec3List);
                    break;
                case MapZone decodedMapZone:
                    _lastPlayerData?.SetVariable(name, decodedMapZone);
                    pd.SetVariable(name, decodedMapZone);
                    break;
                case List<int> decodedIntList:
                    // First set the new string list hash, so we don't trigger an update and subsequently a feedback
                    // loop
                    _listHashes[name] = GetListHashCode(decodedIntList);
                    _lastPlayerData?.SetVariable(name, (List<int>) GetCompoundCopy(decodedIntList));
                    pd.SetVariable(name, decodedIntList);
                    break;
                case byte[] decodedBytes: {
                    // (Silkbound) one array in both, as a sent change leaves them: the per-frame check compares by
                    // reference, so two copies read as a change, went back, and the two games sent an arrived
                    // HeroCorpseMarkerGuid to each other forever (12k times in one session)
                    var copy = decodedBytes.ToArray();
                    _lastPlayerData?.SetVariable(name, copy);
                    pd.SetVariable(name, copy);
                    break;
                }
                case HashSet<string> decodedHashSet: {
                    var listRepresentation = decodedHashSet.ToList();
                    _listHashes[name] = GetListHashCode(listRepresentation);
                    _lastPlayerData?.SetVariable(name, (HashSet<string>) GetCompoundCopy(decodedHashSet));
                    pd.SetVariable(name, decodedHashSet);
                    break;
                }
                case null: {
                    // The sender's value was never set (a null string or list): set ours to null too
                    var field = typeof(PlayerData).GetField(name);
                    if (_lastPlayerData != null) {
                        field?.SetValue(_lastPlayerData, null);
                    }

                    field?.SetValue(pd, null);
                    break;
                }
                default: {
                    if (decodedObject.GetType().IsEnum) {
                        SetEnum(_lastPlayerData, name, decodedObject);
                        SetEnum(pd, name, decodedObject);
                    } else {
                        throw new ArgumentException($"Could not decode type: {decodedObject.GetType()}");
                    }

                    break;
                }
            }

            _saveChanges.ApplyPlayerDataSaveChange(name, own, decodedObject, _joining);
        }

        if (SaveDataMapping.GeoRockIndices.TryGetValue(index, out var itemData)) {
            var value = encodedValue[0];

            Logger.Info($"Received geo rock save update: {itemData.Id}, {itemData.SceneName}, {value}");

            foreach (var persistentFsmData in _persistentFsmData) {
                var existingItemData = persistentFsmData.PersistentItemKey;

                if (existingItemData.Id == itemData.Id && existingItemData.SceneName == itemData.SceneName) {
                    if (GeoRockHold.Holds()) {
                        persistentFsmData.Held.Received(value, Time.unscaledTime);
                    } else {
                        persistentFsmData.SetCurrentInt.Invoke(value);
                        persistentFsmData.LastIntValue = value;
                    }
                }
            }

            sceneData.SaveMyState(
                new GeoRockData {
                    id = itemData.Id,
                    sceneName = itemData.SceneName,
                    hitsLeft = value
                }
            );
        } else if (SaveDataMapping.PersistentBoolIndices.TryGetValue(index, out itemData)) {
            if (CheckPlayerSpecificHosting(SaveDataMapping.PersistentBoolVarProperties, itemData)) {
                return;
            }

            var value = encodedValue[0] == 1;
            var kind = SemiPersistence.KindOf(encodedValue);

            Logger.Info($"Received persistent bool save update: {itemData.Id}, {itemData.SceneName}, {value} (kind {kind})");

            // (coop) another game's death or bench rest reset it: the room's next load has it back, as in that game
            if (kind == SemiPersistence.Reset) {
                sceneData.PersistentBools.Remove(itemData.SceneName, itemData.Id);
                _semiResetDue = true;
                return;
            }

            // The game loads a room's objects from SceneData when the room is entered
            if (sceneData.PersistentBools.TryGetValue(itemData.SceneName, itemData.Id, out var savedBool)) {
                savedBool.Value = value;
                if (kind == SemiPersistence.Semi) savedBool.IsSemiPersistent = true;
            } else {
                sceneData.PersistentBools.SetValue(
                    new PersistentItemData<bool> {
                        ID = itemData.Id, SceneName = itemData.SceneName, Value = value,
                        IsSemiPersistent = kind == SemiPersistence.Semi
                    }
                );
            }

            var matched = false;
            foreach (var persistentFsmData in _persistentFsmData) {
                var existingItemData = persistentFsmData.PersistentItemKey;

                if (existingItemData.Id == itemData.Id && existingItemData.SceneName == itemData.SceneName) {
                    Logger.Debug($"Setting last bool value for {existingItemData} to {value}");
                    persistentFsmData.SetCurrentBool.Invoke(value);
                    // What the object shows now: if it ignored the value, that must not go back out as a change
                    persistentFsmData.LastBoolValue = persistentFsmData.GetCurrentBool.Invoke();
                    matched = true;
                }
            }

            // (coop, 0.3.21) a following game keeps the original enemy switched off, which the scan of items skips:
            // its own save on leaving the room wrote it alive over the arrived death (Bone_04's Rock Roller,
            // e-arrived-green-p3-2), so the death is kept on it here
            if (!matched && value && KeepsArrivedDeaths()) {
                foreach (var item in Object.FindObjectsByType<PersistentBoolItem>(
                             FindObjectsInactive.Include, FindObjectsSortMode.None
                         )) {
                    if (item.ItemData.ID == itemData.Id && item.ItemData.SceneName == itemData.SceneName &&
                        item.GetComponent<HealthManager>()) {
                        item.SetValueOverride(true);
                        Logger.Info($"Arrived death kept on the switched-off ({itemData.Id}, {itemData.SceneName})");
                    }
                }
            }

            _saveChanges.ApplyPersistentValueSaveChange(itemData);
        } else if (SaveDataMapping.PersistentIntIndices.TryGetValue(index, out itemData)) {
            if (CheckPlayerSpecificHosting(SaveDataMapping.PersistentIntVarProperties, itemData)) {
                return;
            }

            var value = (int) encodedValue[0];
            // Add a special case for the -1 value that some persistent ints might have
            // 255 is never used in the byte space, so we use it for compact networking
            if (value == 255) {
                value = -1;
            }

            var kind = SemiPersistence.KindOf(encodedValue);

            Logger.Info($"Received persistent int save update: {itemData.Id}, {itemData.SceneName}, {value} (kind {kind})");

            if (kind == SemiPersistence.Reset) {
                sceneData.PersistentInts.Remove(itemData.SceneName, itemData.Id);
                _semiResetDue = true;
                return;
            }

            if (sceneData.PersistentInts.TryGetValue(itemData.SceneName, itemData.Id, out var savedInt)) {
                savedInt.Value = value;
                if (kind == SemiPersistence.Semi) savedInt.IsSemiPersistent = true;
            } else {
                sceneData.PersistentInts.SetValue(
                    new PersistentItemData<int> {
                        ID = itemData.Id, SceneName = itemData.SceneName, Value = value,
                        IsSemiPersistent = kind == SemiPersistence.Semi
                    }
                );
            }

            foreach (var persistentFsmData in _persistentFsmData) {
                var existingItemData = persistentFsmData.PersistentItemKey;

                if (existingItemData.Id == itemData.Id && existingItemData.SceneName == itemData.SceneName) {
                    persistentFsmData.SetCurrentInt.Invoke(value);
                    persistentFsmData.LastIntValue = persistentFsmData.GetCurrentInt.Invoke();
                }
            }

            _saveChanges.ApplyPersistentValueSaveChange(itemData);
        }

        // Do the checks for whether the player is hosting and the received save data is player specific and should
        // thus be ignored. Returns true if the data should be ignored, false otherwise.
        bool CheckPlayerSpecificHosting<TKey>(Dictionary<TKey, SaveDataMapping.VarProperties> dict, TKey value) {
            if (!IsHostingServer || _putBack) {
                return false;
            }

            if (!dict.TryGetValue(value, out var varProps)) {
                return true;
            }

            if (SaveSyncRules.IsShared(
                    varProps.Kind,
                    varProps.SyncType == SaveDataMapping.SyncType.Server,
                    _serverSettings.ItemSharing
                )) {
                return false;
            }

            Logger.Info($"Received player specific save update ({index}, {name}), but player is hosting");
            return true;
        }
    }

    /// <summary>
    /// Encode a save data value by first recasting HK/Unity internal types to SSMP types and then using the EncodeUtil.
    /// </summary>
    /// <param name="name">The name of the save data variable.</param>
    /// <param name="value">The object to encode, which should be part of save data.</param>
    /// <returns>A byte array containing the encoded data.</returns>
    private static byte[] EncodeSaveDataValue(string? name, object? value) {
        // First cast HK or Unity internal types to SSMP types, this is to make sure we can use our internal
        // EncodeUtil to encode all types. This util is also used on the server side, where (in the case of the
        // standalone server) we have no reference of HK or Unity internal types
        var casted = value switch {
            Vector2 v => (Math.Vector2) v,
            Vector3 v => (Math.Vector3) v,
            MapZone m => (Serialization.MapZone) m,
            BossStatue.Completion c => (BossStatueCompletion) c,
            BossSequenceDoor.Completion c => (BossSequenceDoorCompletion) c,
            List<Vector3> l => l.Select(v => (Math.Vector3) v).ToList(),
            _ => value
        };

        return EncodeUtil.EncodeSaveDataValue(casted, name);
    }

    /// <summary>
    /// A received enum (the caravan's stop, the Bell Beast's station) set on its player data field. PlayerData's
    /// generic SetVariable took it as an object, and its field lookup wants the field's own type: no shared enum landed.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)] // a check's twin (enum_sync) switches it off with a patch
    private static void SetEnum(PlayerData? data, string name, object value) {
        if (data != null) {
            typeof(PlayerData).GetField(name)?.SetValue(data, value);
        }
    }

    /// <summary>
    /// Decode a save data value by first using the EncodeUtil and then recasting SSMP types to SS/Unity internal types. 
    /// </summary>
    /// <param name="name">The name of the save data variable.</param>
    /// <param name="encodedValue">A byte array containing the encoded data.</param>
    /// <returns>The decoded object.</returns>
    private static object? DecodeSaveDataValue(string? name, byte[] encodedValue) {
        var val = EncodeUtil.DecodeSaveDataValue(name, encodedValue);

        // Now we cast SSMP types to SS or Unity internal types, this is to make sure we can use our internal
        // EncodeUtil to decode all types. This util is also used on the server side, where (in the case of the
        // standalone server) we have no reference of SS or Unity internal types
        return val switch {
            Math.Vector2 v => (Vector2) v,
            Math.Vector3 v => (Vector3) v,
            Serialization.MapZone m => (MapZone) m,
            BossStatueCompletion c => (BossStatue.Completion) c,
            BossSequenceDoorCompletion c => (BossSequenceDoor.Completion) c,
            List<Math.Vector3> l => l.Select(v => (Vector3) v).ToList(),
            int i when name != null && typeof(PlayerData).GetField(name)?.FieldType is { IsEnum: true } t => Enum
                .ToObject(t, i),
            _ => val
        };
    }

    /// <summary>
    /// Get the current save data as a dictionary with mapped indices and encoded values. This returns the global save
    /// data if the <paramref name="server"/> boolean is set. Otherwise, it returns the player save data.
    /// </summary>
    /// <returns>A dictionary with mapped indices and byte-encoded values.</returns>
    public static Dictionary<ushort, byte[]> GetCurrentSaveData(bool server, bool itemSharing) {
        var pd = PlayerData.instance;

        var saveData = new Dictionary<ushort, byte[]>();

        void AddToSaveData<TCollection, TLookup>(
            IEnumerable<TCollection> enumerable,
            Func<TCollection, TLookup> keyFunc,
            object syncMapping,
            BiLookup<TLookup, ushort> indexMapping,
            Func<TCollection, object> valueFunc
        ) {
            foreach (var collectionValue in enumerable) {
                var key = keyFunc.Invoke(collectionValue);

                if (syncMapping is Dictionary<TLookup, bool> boolMapping) {
                    if (!boolMapping.TryGetValue(key, out var shouldSync) || !shouldSync) {
                        continue;
                    }

                    // Since all geo rocks are server data, we need to check whether we are actually trying to get
                    // server data or not and continue appropriately
                    if (!server) {
                        continue;
                    }
                } else if (syncMapping is Dictionary<TLookup, SaveDataMapping.VarProperties> syncPropMapping) {
                    if (!syncPropMapping.TryGetValue(key, out var varProps)) {
                        continue;
                    }

                    // Skip values that are not supposed to be synced, or ones that have the property that it is
                    // server data. Since we will not require the hosting player's save data on the server.
                    if (!varProps.Sync) {
                        continue;
                    }

                    // Check whether the sync type corresponds with the server parameter. If it is server data, but
                    // we are trying to get player data, we continue
                    var shared = SaveSyncRules.IsShared(
                        varProps.Kind,
                        varProps.SyncType == SaveDataMapping.SyncType.Server,
                        itemSharing
                    );
                    if (shared != server) {
                        continue;
                    }
                }

                if (!indexMapping.TryGetValue(key, out var index)) {
                    continue;
                }

                var value = valueFunc.Invoke(collectionValue);

                saveData.Add(index, EncodeSaveDataValue(key as string, value));
            }
        }

        AddToSaveData(
            typeof(PlayerData).GetFields(),
            fieldInfo => fieldInfo.Name,
            SaveDataMapping.PlayerDataVarProperties,
            SaveDataMapping.PlayerDataIndices,
            // An item container is stored as its snapshot
            fieldInfo => ComplexFieldSpecs.All.ContainsKey(fieldInfo.Name)
                ? ProjectionOps.Encode(true, ProjectionOps.Snapshot(ComplexFieldReader.Read(fieldInfo.Name)))
                : fieldInfo.GetValue(pd)
        );

        // AddToSaveData(
        //     sd.geoRocks,
        //     geoRock => new PersistentItemKey {
        //         Id = geoRock.id,
        //         SceneName = geoRock.sceneName
        //     },
        //     SaveDataMapping.GeoRockBools,
        //     SaveDataMapping.GeoRockIndices,
        //     geoRock => geoRock.hitsLeft
        // );

        if (server) {
            // World objects the host's game has saved (walls, levers, pickups, ...), in the one byte they travel as
            void AddWorldObject(
                string sceneName,
                string id,
                Dictionary<PersistentItemKey, SaveDataMapping.VarProperties> varProperties,
                BiLookup<PersistentItemKey, ushort> indices,
                byte value,
                bool semi
            ) {
                var key = new PersistentItemKey { Id = id, SceneName = sceneName };
                if (varProperties.TryGetValue(key, out var varProps) && varProps.Sync && indices.TryGetValue(key, out var index)) {
                    saveData[index] = SemiPersistence.Encode(value, semi && SemiPersistence.AsAlone());
                }
            }

            SceneData.instance.PersistentBools.Mutate(item => AddWorldObject(
                item.SceneName, item.ID, SaveDataMapping.PersistentBoolVarProperties,
                SaveDataMapping.PersistentBoolIndices, (byte) (item.Value ? 1 : 0), item.IsSemiPersistent
            ));
            // -1 travels as 255
            SceneData.instance.PersistentInts.Mutate(item => AddWorldObject(
                item.SceneName, item.ID, SaveDataMapping.PersistentIntVarProperties,
                SaveDataMapping.PersistentIntIndices, (byte) item.Value, item.IsSemiPersistent
            ));
        }

        return saveData;
    }

    /// <summary>
    /// Get the hash code of the combined values in a list.
    /// </summary>
    /// <param name="list">The list to calculate the hash code for.</param>
    /// <returns>0 if the list is empty or null, otherwise a hash code matching the specific order of values in the list.
    /// </returns>
    private static int GetListHashCode<T>(List<T>? list) {
        if (list == null || list.Count == 0) {
            return 0;
        }

        return list
               .Select(item => item?.GetHashCode() ?? 0)
               .Aggregate((total, nextCode) => total ^ nextCode);
    }

    /// <summary>
    /// Get a copy of the given object for compound objects in the PlayerData, such as string lists, integer lists,
    /// completion for boss sequences or boss doors, etc.
    /// </summary>
    /// <param name="value">The object value to get a copy from.</param>
    /// <returns>The copy of the given value.</returns>
    /// <exception cref="ArgumentException">Thrown when a copy cannot be made, due to the given value being of a
    /// non-compound or non-PlayerData type.</exception>
    private static object? GetCompoundCopy(object? value) {
        switch (value) {
            // Unset compound fields (e.g. on a fresh PlayerData) stay unset
            case null:
                return null;
            case List<string> stringListValue:
                return new List<string>(stringListValue);
            case List<int> intListValue:
                return new List<int>(intListValue);
            case List<Vector3> vecListValue:
                return new List<Vector3>(vecListValue);
            case BossSequenceDoor.Completion bsdComp:
                return new BossSequenceDoor.Completion {
                    canUnlock = bsdComp.canUnlock,
                    unlocked = bsdComp.unlocked,
                    completed = bsdComp.completed,
                    allBindings = bsdComp.allBindings,
                    noHits = bsdComp.noHits,
                    boundNail = bsdComp.boundNail,
                    boundShell = bsdComp.boundShell,
                    boundCharms = bsdComp.boundCharms,
                    boundSoul = bsdComp.boundSoul,
                    viewedBossSceneCompletions = bsdComp.viewedBossSceneCompletions == null
                        ? []
                        : [..bsdComp.viewedBossSceneCompletions]
                };
            case BossStatue.Completion bsComp:
                return new BossStatue.Completion {
                    hasBeenSeen = bsComp.hasBeenSeen,
                    isUnlocked = bsComp.isUnlocked,
                    completedTier1 = bsComp.completedTier1,
                    completedTier2 = bsComp.completedTier2,
                    completedTier3 = bsComp.completedTier3,
                    seenTier3Unlock = bsComp.seenTier3Unlock,
                    usingAltVersion = bsComp.usingAltVersion
                };
            case HashSet<string> hashSetStringValue:
                return new HashSet<string>(hashSetStringValue);
            default:
                throw new ArgumentException($"Cannot get copy of value with type: {value.GetType()}");
        }
    }
}
