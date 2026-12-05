using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using BepInEx;
using BepInEx.Logging;
using HarmonyLib;
using Rewired;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

namespace MiniflightBridge
{
    /// <summary>
    /// BepInEx 5 plugin giving Liftoff 2.0 full parity with miniflight's AIGP runner:
    ///   - Auto-launches directly into a requested race + drone from env vars.
    ///   - Publishes native race state & exact gate centers to MINIFLIGHT_RACE_STATUS_FILE (JSONL).
    ///   - Accepts direct stick / arm / disarm / reset commands over local UDP (no focus required).
    /// Completely dormant unless at least one MINIFLIGHT_* env var is set.
    /// </summary>
    [BepInPlugin("com.miniflight.liftoff.bridge", "Miniflight Liftoff Bridge", "0.1.0")]
    public class Plugin : BaseUnityPlugin
    {
        internal static ManualLogSource Log;
        internal static Plugin Instance;

        // Wire protocol: magic(1) + seq(2) + cmd(1) + roll(4) + pitch(4) + yaw(4) + throttle(4) + flags(1) = 21 bytes
        private const byte Magic = 0x4D; // 'M'
        private const int PacketSize = 21;
        private const byte CmdSticks = 1;
        private const byte CmdArm = 2;
        private const byte CmdDisarm = 3;
        private const byte CmdReset = 4;
        private const byte CmdPing = 5;
        private const byte FlagArmed = 1 << 0;

        // Environment configuration
        private string _raceId;
        private int _raceVersion = -1;
        private string _raceName;
        private string _droneId;
        private int _droneVersion = -1;
        private string _droneName;
        private string _raceStatusPath;
        private int _controlPort;
        private bool _skipCountdown;
        private bool _infiniteRace;
        private bool _muteAudio;
        private bool _bridgeActive;
        private static BridgeRunner _runner;
        private float _nextAutoLaunchTryTime;
        private float _nextAutoLaunchLogTime;
        private float _nextPopupScanTime;
        private float _lastPopupClickTime = -10f;
        private float _autoLaunchDeadline;
        private float _raceFoundSince = -1f;
        private string _lastLoggedPopupSignature = "";
        private bool _shutdownDone;

        // Direct UDP input state (lock-protected)
        internal static readonly object InputLock = new object();
        internal static bool InputOverrideActive;
        internal static float InjectedRoll;
        internal static float InjectedPitch;
        internal static float InjectedYaw;
        internal static float InjectedThrottle = -1.0f;
        internal static bool InjectedArmed;
        internal static bool ArmEdgePending;
        internal static bool DisarmEdgePending;
        internal static long LastCommandTicks;
        private const double FailsafeSeconds = 0.5;

        // Rewired action IDs resolved dynamically at runtime
        internal static int ActionThrottle = -1;
        internal static int ActionYaw = -1;
        internal static int ActionPitch = -1;
        internal static int ActionRoll = -1;
        internal static int ActionArm = -1;
        internal static int ActionDisarm = -1;
        internal static int ActionReset = -1;
        private static bool _actionsLogged;

        // Main-thread command queue
        private readonly ConcurrentQueue<Action> _mainQueue = new ConcurrentQueue<Action>();
        private UdpClient _udp;
        private Thread _udpThread;
        private volatile bool _running;

        // Race observer state
        private StreamWriter _statusWriter;
        private bool _autoLaunchDone;
        private bool _gateCentersPublished;
        private bool _countdownSkipRequested;
        private bool _raceStarted;
        private bool _raceCompleted;
        private bool _raceValid = true;
        private float _raceStartUnityTime;
        private float _raceFinishTimeSeconds;
        private int _activeGateIndex;
        private int _currentLap = 1;
        private int _totalLaps = 1;
        private int _collisionCount;
        private bool _droneArmed;
        private float _nextStatusWriteTime;
        private List<string> _orderedCheckpointIds = new List<string>();
        private FlightManager _hookedFlightManager;
        private CurrentContentContainer _hookedContentContainer;
        private Harmony _harmony;

        private void Awake()
        {
            Instance = this;
            Log = Logger;

            _raceId = System.Environment.GetEnvironmentVariable("MINIFLIGHT_LIFTOFF_RACE_ID");
            if (int.TryParse(System.Environment.GetEnvironmentVariable("MINIFLIGHT_LIFTOFF_RACE_VERSION"), out var rv))
                _raceVersion = rv;
            _raceName = System.Environment.GetEnvironmentVariable("MINIFLIGHT_LIFTOFF_RACE");
            _droneId = System.Environment.GetEnvironmentVariable("MINIFLIGHT_LIFTOFF_DRONE_ID");
            if (int.TryParse(System.Environment.GetEnvironmentVariable("MINIFLIGHT_LIFTOFF_DRONE_VERSION"), out var dv))
                _droneVersion = dv;
            _droneName = System.Environment.GetEnvironmentVariable("MINIFLIGHT_LIFTOFF_DRONE");
            _raceStatusPath = System.Environment.GetEnvironmentVariable("MINIFLIGHT_RACE_STATUS_FILE");
            int.TryParse(System.Environment.GetEnvironmentVariable("MINIFLIGHT_CONTROL_PORT"), out _controlPort);
            _skipCountdown = System.Environment.GetEnvironmentVariable("MINIFLIGHT_SKIP_COUNTDOWN") == "1";
            _infiniteRace = System.Environment.GetEnvironmentVariable("MINIFLIGHT_LIFTOFF_INFINITE") == "1";
            _muteAudio = System.Environment.GetEnvironmentVariable("MINIFLIGHT_MUTE") == "1" || Application.isBatchMode;

            _bridgeActive = !string.IsNullOrEmpty(_raceId)
                || !string.IsNullOrEmpty(_raceName)
                || !string.IsNullOrEmpty(_raceStatusPath)
                || _controlPort > 0;

            if (!_bridgeActive)
            {
                Log.LogInfo("Dormant (no MINIFLIGHT_* env vars set).");
                return;
            }

            Application.runInBackground = true;
            if (_muteAudio)
            {
                AudioListener.volume = 0f;
            }
            Log.LogInfo($"Active: raceId={_raceId} raceName={_raceName} droneId={_droneId} droneName={_droneName} infinite={_infiniteRace} mute={_muteAudio} controlPort={_controlPort} status={_raceStatusPath}");

            if (!string.IsNullOrEmpty(_raceStatusPath))
            {
                try
                {
                    var dir = Path.GetDirectoryName(_raceStatusPath);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    _statusWriter = new StreamWriter(new FileStream(_raceStatusPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false))
                    {
                        AutoFlush = true
                    };
                }
                catch (Exception ex)
                {
                    Log.LogError($"Failed to open race status file {_raceStatusPath}: {ex}");
                }
            }

            _harmony = new Harmony("com.miniflight.liftoff.bridge");
            ApplyHarmonyPatches();

            if (_controlPort > 0)
            {
                InputOverrideActive = true;
                StartUdpServer(_controlPort);
            }

            if (!string.IsNullOrEmpty(_raceId) || !string.IsNullOrEmpty(_raceName))
            {
                _autoLaunchDeadline = Time.realtimeSinceStartup + 90f;
                Log.LogInfo("Auto-launch armed; waiting for Liftoff startup & repositories...");
            }

            // Survive BepInEx_Manager destruction when HideManagerGameObject = false:
            // host our Update loop on a HideAndDontSave runner and re-ensure it on every scene load.
            SceneManager.sceneLoaded += OnSceneLoaded;
            Application.quitting += Shutdown;
            EnsureRunner();
        }

        private static void OnSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            Log?.LogInfo($"Scene loaded: '{scene.name}' (mode={mode})");
            if (Instance != null && Instance._muteAudio) AudioListener.volume = 0f;
            EnsureRunner();
        }

        internal static void EnsureRunner()
        {
            if (_runner != null) return;
            var go = new GameObject("MiniflightBridgeRunner");
            go.hideFlags = HideFlags.HideAndDontSave;
            DontDestroyOnLoad(go);
            _runner = go.AddComponent<BridgeRunner>();
            Log?.LogInfo("Created persistent MiniflightBridgeRunner.");
        }

        private void Shutdown()
        {
            if (_shutdownDone) return;
            _shutdownDone = true;
            _running = false;
            SceneManager.sceneLoaded -= OnSceneLoaded;
            try { _udp?.Close(); } catch { }
            try { _statusWriter?.Dispose(); } catch { }
            try { _harmony?.UnpatchSelf(); } catch { }
        }

        internal void Tick()
        {
            if (!_bridgeActive) return;

            if (_muteAudio && AudioListener.volume != 0f)
            {
                AudioListener.volume = 0f;
            }

            while (_mainQueue.TryDequeue(out var act))
            {
                try { act(); }
                catch (Exception ex) { Log.LogError($"Main-thread action error: {ex}"); }
            }

            ResolveRewiredActions();
            EnsureFlightHooks();

            // Auto-dismiss startup confirmation dialogs (e.g. external game modifications warning)
            // and auto-launch directly into the configured race + drone with zero clicks.
            if (!_autoLaunchDone && (!string.IsNullOrEmpty(_raceId) || !string.IsNullOrEmpty(_raceName)))
            {
                float now = Time.realtimeSinceStartup;
                if (now >= _nextPopupScanTime)
                {
                    _nextPopupScanTime = now + 0.25f;
                    TryDismissStartupPopups(now);
                }

                if (now >= _nextAutoLaunchTryTime && (now - _lastPopupClickTime) >= 0.6f)
                {
                    _nextAutoLaunchTryTime = now + 0.5f;
                    if (now <= _autoLaunchDeadline)
                    {
                        if (TryLaunchConfiguredRace(now))
                        {
                            _autoLaunchDone = true;
                        }
                    }
                    else
                    {
                        Log.LogError("Timed out waiting to auto-launch Liftoff race.");
                        _autoLaunchDone = true;
                    }
                }
            }

            // Failsafe sticks if control packets stop arriving.
            if (InputOverrideActive)
            {
                lock (InputLock)
                {
                    if (LastCommandTicks > 0)
                    {
                        double age = (Stopwatch.GetTimestamp() - LastCommandTicks) / (double)Stopwatch.Frequency;
                        if (age > FailsafeSeconds)
                        {
                            InjectedRoll = 0f;
                            InjectedPitch = 0f;
                            InjectedYaw = 0f;
                            InjectedThrottle = -1f;
                        }
                    }
                }
            }

            // Observe race state every 50ms (matching AIGP race.lua).
            if (_statusWriter != null && Time.realtimeSinceStartup >= _nextStatusWriteTime)
            {
                _nextStatusWriteTime = Time.realtimeSinceStartup + 0.05f;
                ObserveAndWriteRaceStatus();
            }
        }

        // ==================== Harmony Patches ====================

        private void ApplyHarmonyPatches()
        {
            try
            {
                // 1. Rewired input injection (completely unobfuscated in Rewired_Core.dll).
                if (_controlPort > 0)
                {
                    var pType = typeof(Player);
                    PatchPostfix(pType.GetMethod("GetAxis", new[] { typeof(int) }), nameof(RewiredPatches.GetAxisByIdPostfix));
                    PatchPostfix(pType.GetMethod("GetAxis", new[] { typeof(string) }), nameof(RewiredPatches.GetAxisByNamePostfix));
                    PatchPostfix(pType.GetMethod("GetAxisRaw", new[] { typeof(int) }), nameof(RewiredPatches.GetAxisByIdPostfix));
                    PatchPostfix(pType.GetMethod("GetAxisRaw", new[] { typeof(string) }), nameof(RewiredPatches.GetAxisByNamePostfix));
                    PatchPostfix(pType.GetMethod("GetButton", new[] { typeof(int) }), nameof(RewiredPatches.GetButtonByIdPostfix));
                    PatchPostfix(pType.GetMethod("GetButton", new[] { typeof(string) }), nameof(RewiredPatches.GetButtonByNamePostfix));
                    PatchPostfix(pType.GetMethod("GetButtonDown", new[] { typeof(int) }), nameof(RewiredPatches.GetButtonDownByIdPostfix));
                    PatchPostfix(pType.GetMethod("GetButtonDown", new[] { typeof(string) }), nameof(RewiredPatches.GetButtonDownByNamePostfix));
                }

                // 2. Race lifecycle hooks (all unobfuscated in Assembly-CSharp.dll).
                PatchPostfix(typeof(RaceCountdown).GetMethod("DoCountdown", Type.EmptyTypes), nameof(RacePatches.CountdownStartPostfix));
                PatchPostfix(typeof(RaceCountdown).GetMethod("DoCountdown", new[] { typeof(float) }), nameof(RacePatches.CountdownStartPostfix));
                PatchPostfix(typeof(RaceCheckpoint).GetMethod("Trigger", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance), nameof(RacePatches.CheckpointTriggerPostfix));
                PatchPostfix(typeof(RaceCheckpoint).GetMethod("MarkAsNext", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance), nameof(RacePatches.CheckpointMarkNextPostfix));
                PatchPostfix(typeof(DroneHUDModule.LapCounterDefault).GetMethod("DisplayLap", new[] { typeof(int), typeof(int) }), nameof(RacePatches.DisplayLapPostfix));
                PatchPostfix(typeof(SinglePlayerRaceScoreButtonPanel).GetMethod("OnEnable", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance), nameof(RacePatches.RaceFinishedPanelPostfix));
                PatchPostfix(typeof(DroneObjectCollider).GetMethod("HitWithPropeller", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance), nameof(RacePatches.PropHitPostfix));
                PatchPostfix(typeof(DroneTerrainCollider).GetMethod("HitWithPropeller", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance), nameof(RacePatches.PropHitPostfix));

                Log.LogInfo("Harmony patches applied.");
            }
            catch (Exception ex)
            {
                Log.LogError($"Harmony patch setup failed: {ex}");
            }
        }

        private void PatchPostfix(MethodInfo target, string patchMethodName)
        {
            if (target == null)
            {
                Log.LogWarning($"Patch target missing for {patchMethodName}");
                return;
            }
            var patchType = patchMethodName.StartsWith("Get") ? typeof(RewiredPatches) : typeof(RacePatches);
            var postfix = patchType.GetMethod(patchMethodName, BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
            _harmony.Patch(target, postfix: new HarmonyMethod(postfix));
        }

        private void ResolveRewiredActions()
        {
            if (_actionsLogged || !ReInput.isReady || ReInput.mapping == null) return;
            _actionsLogged = true;
            var sb = new StringBuilder("Rewired actions: ");
            foreach (var action in ReInput.mapping.Actions)
            {
                sb.Append($"{action.id}={action.name}, ");
                var lower = (action.name ?? "").ToLowerInvariant();
                if (ActionThrottle < 0 && lower.Contains("throttle")) ActionThrottle = action.id;
                else if (ActionYaw < 0 && lower.Contains("yaw")) ActionYaw = action.id;
                else if (ActionPitch < 0 && lower.Contains("pitch")) ActionPitch = action.id;
                else if (ActionRoll < 0 && lower.Contains("roll")) ActionRoll = action.id;
                else if (ActionArm < 0 && lower == "arm") ActionArm = action.id;
                else if (ActionDisarm < 0 && lower == "disarm") ActionDisarm = action.id;
                else if (ActionReset < 0 && lower == "reset") ActionReset = action.id;
            }
            Log.LogInfo(sb.ToString());
            Log.LogInfo($"Mapped Rewired IDs: throttle={ActionThrottle} yaw={ActionYaw} pitch={ActionPitch} roll={ActionRoll} arm={ActionArm} disarm={ActionDisarm} reset={ActionReset}");
        }

        // ==================== FlightManager & Collision Hooks ====================

        private void EnsureFlightHooks()
        {
            var fm = FlightManager.use;
            var cc = CurrentContentContainer.use;
            if (fm == null || cc == null) return;
            if (fm == _hookedFlightManager && cc == _hookedContentContainer) return;

            _hookedFlightManager = fm;
            _hookedContentContainer = cc;
            Log.LogInfo($"Attaching FlightManager & CurrentContentContainer hooks (inRace={cc.InRace}, inInfinite={cc.InInfiniteRace}).");
            fm.onDroneResetStart += () =>
            {
                _countdownSkipRequested = false;
                _raceStarted = false;
                _raceCompleted = false;
                _raceValid = true;
                _raceFinishTimeSeconds = 0f;
                _activeGateIndex = 0;
                _currentLap = 1;
                _collisionCount = 0;
                _droneArmed = false;
                Log.LogInfo("Drone reset started.");
            };
            fm.onPlayerDroneArmed += () =>
            {
                _droneArmed = true;
                Log.LogInfo("Drone armed.");
                // If countdown is skipped or not active, race starts immediately on arm in FreeFlight/skip mode.
                var hud = DroneHUD.use;
                if (_skipCountdown && hud != null && hud.RaceCountdown != null && hud.RaceCountdown.IsCountingDown)
                {
                    hud.RaceCountdown.DoSkipStart();
                }
            };
            fm.onDroneCrashed += () =>
            {
                _collisionCount++;
                Log.LogInfo($"Drone crashed (collisions={_collisionCount}).");
            };
            fm.onDroneKilled += () =>
            {
                _collisionCount++;
                _raceValid = false;
                Log.LogInfo($"Drone killed (collisions={_collisionCount}).");
            };
            fm.onPlayerDroneBuilt += drone =>
            {
                AttachDroneCollisionRelay(drone);
            };
            cc.onLevelLoaded += level =>
            {
                _gateCentersPublished = false;
                _countdownSkipRequested = false;
                _raceStarted = false;
                _raceCompleted = false;
                _raceValid = true;
                _activeGateIndex = 0;
                _currentLap = 1;
                _collisionCount = 0;
                _orderedCheckpointIds = ExtractOrderedCheckpointIds(cc.Race);
                _totalLaps = cc.Race != null ? Math.Max(1, cc.Race.requiredLaps) : 1;
                Log.LogInfo($"Level loaded: inRace={cc.InRace}, checkpoints={_orderedCheckpointIds.Count}, laps={_totalLaps}");
            };

            if (fm.CurrentDrone != null) AttachDroneCollisionRelay(fm.CurrentDrone);
            if (cc.InRace || cc.InInfiniteRace)
            {
                _orderedCheckpointIds = ExtractOrderedCheckpointIds(cc.Race);
                _totalLaps = cc.Race != null ? Math.Max(1, cc.Race.requiredLaps) : 1;
            }
        }

        private void AttachDroneCollisionRelay(object drone)
        {
            if (drone == null) return;
            try
            {
                var rbProp = drone.GetType().GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                    .FirstOrDefault(p => p.PropertyType == typeof(Rigidbody));
                var rb = rbProp?.GetValue(drone) as Rigidbody;
                if (rb != null && rb.gameObject.GetComponent<DroneCollisionRelay>() == null)
                {
                    rb.gameObject.AddComponent<DroneCollisionRelay>();
                }
            }
            catch (Exception ex)
            {
                Log.LogWarning($"Could not attach DroneCollisionRelay: {ex.Message}");
            }
        }

        internal void NotifyCollision(string otherName, float impulse)
        {
            // Ignore ground pad contact before race GO.
            if (!_raceStarted || _raceCompleted) return;
            if (impulse < 0.15f) return;
            _collisionCount++;
            Log.LogInfo($"Collision #{_collisionCount} with {otherName} (impulse={impulse:F2})");
        }

        internal void NotifyCountdownStarted(RaceCountdown cd)
        {
            if (cd == null) return;
            cd.onCountDownFinished -= OnCountdownFinished;
            cd.onCountDownFinished += OnCountdownFinished;
            if (_skipCountdown && !_countdownSkipRequested)
            {
                _countdownSkipRequested = true;
                Log.LogInfo("Skipping race countdown (MINIFLIGHT_SKIP_COUNTDOWN=1).");
                cd.DoSkipStart();
            }
        }

        internal void OnCountdownFinished()
        {
            _raceStarted = true;
            _raceStartUnityTime = Time.time;
            Log.LogInfo($"Race GO! t={_raceStartUnityTime:F3}");
        }

        internal void NotifyCheckpointTriggered(RaceCheckpoint cp)
        {
            if (cp == null) return;
            if (!_raceStarted)
            {
                _raceStarted = true;
                _raceStartUnityTime = Time.time;
            }
            var idx = _orderedCheckpointIds.IndexOf(cp.CheckpointID);
            if (idx >= 0)
            {
                int nGates = _orderedCheckpointIds.Count;
                int prevInLap = _activeGateIndex > 0 ? ((_activeGateIndex - 1) % nGates) : -1;
                if (_activeGateIndex >= nGates && idx == 0 && prevInLap > 0)
                {
                    _currentLap = Math.Max(_currentLap, (_activeGateIndex / nGates) + 1);
                }
                int absGate = (_currentLap - 1) * nGates + idx + 1;
                _activeGateIndex = Math.Max(_activeGateIndex, absGate);
            }
            else
            {
                _activeGateIndex++;
            }
            Log.LogInfo($"Checkpoint triggered: {cp.CheckpointID} -> active_gate_index={_activeGateIndex} lap={_currentLap}/{_totalLaps}");
            // Complete immediately when crossing the final checkpoint on the final lap (non-infinite race).
            var cc = CurrentContentContainer.use;
            bool isInfinite = cc != null && cc.InInfiniteRace;
            if (!isInfinite && !_raceCompleted && _orderedCheckpointIds.Count > 0
                && idx == _orderedCheckpointIds.Count - 1 && _currentLap >= _totalLaps)
            {
                NotifyRaceCompleted();
            }
        }

        internal void NotifyCheckpointMarkedNext(RaceCheckpoint cp, bool isNext)
        {
            if (!isNext || cp == null) return;
            var idx = _orderedCheckpointIds.IndexOf(cp.CheckpointID);
            if (idx >= 0)
            {
                _activeGateIndex = (_currentLap - 1) * _orderedCheckpointIds.Count + idx;
            }
        }

        internal void NotifyLapDisplayed(int lap, int totalLaps)
        {
            _currentLap = Math.Max(1, lap);
            _totalLaps = Math.Max(1, totalLaps);
        }

        internal void NotifyRaceCompleted()
        {
            if (_raceCompleted) return;
            _raceCompleted = true;
            _raceFinishTimeSeconds = _raceStarted ? (Time.time - _raceStartUnityTime) : 0f;
            Log.LogInfo($"Race completed! finish_time={_raceFinishTimeSeconds:F3}s collisions={_collisionCount}");
            ObserveAndWriteRaceStatus();
        }

        // ==================== Race Status JSONL ====================

        private List<string> ExtractOrderedCheckpointIds(Race race)
        {
            var ids = new List<string>();
            if (race == null || race.checkPointPassages == null || race.checkPointPassages.Count == 0)
                return ids;

            var byUid = new Dictionary<string, RaceCheckpointPassage>();
            RaceCheckpointPassage start = null;
            foreach (var p in race.checkPointPassages)
            {
                if (p == null) continue;
                if (!string.IsNullOrEmpty(p.passageId)) byUid[p.passageId] = p;
                if (start == null && (p.passageType.ToString() == "Start" || p.passageType.ToString() == "StartFinish"))
                    start = p;
            }
            if (start == null) start = race.checkPointPassages[0];

            var visited = new HashSet<string>();
            var cur = start;
            while (cur != null && !visited.Contains(cur.passageId))
            {
                visited.Add(cur.passageId);
                if (!string.IsNullOrEmpty(cur.checkPointID))
                    ids.Add(cur.checkPointID);
                if (cur.passageType.ToString() == "Finish")
                    break;
                var nextId = (cur.nextPassageIDs != null && cur.nextPassageIDs.Count > 0) ? cur.nextPassageIDs[0] : null;
                if (string.IsNullOrEmpty(nextId) || !byUid.TryGetValue(nextId, out cur))
                    break;
            }
            return ids;
        }

        private void PublishGateCentersIfReady()
        {
            if (_gateCentersPublished || _statusWriter == null) return;
            var cc = CurrentContentContainer.use;
            if (cc == null || (!cc.InRace && !cc.InInfiniteRace)) return;

            var checkpoints = UnityEngine.Object.FindObjectsOfType<RaceCheckpoint>();
            if (checkpoints == null || checkpoints.Length == 0) return;

            var byId = new Dictionary<string, RaceCheckpoint>();
            foreach (var cp in checkpoints)
            {
                if (!string.IsNullOrEmpty(cp.CheckpointID) && !byId.ContainsKey(cp.CheckpointID))
                    byId[cp.CheckpointID] = cp;
            }

            if (_orderedCheckpointIds.Count == 0)
                _orderedCheckpointIds = ExtractOrderedCheckpointIds(cc.Race);

            var centers = new List<string>();
            var orderedList = _orderedCheckpointIds.Count > 0
                ? _orderedCheckpointIds.Where(id => byId.ContainsKey(id)).Select(id => byId[id]).ToList()
                : checkpoints.ToList();

            if (orderedList.Count == 0) return;

            foreach (var cp in orderedList)
            {
                // Convert Unity world (x right, y up, z forward) -> miniflight NED (north=z, east=x, down=-y).
                Vector3 p = cp.VisualizerPosition;
                centers.Add(string.Format(
                    CultureInfo.InvariantCulture,
                    "[{0:F6},{1:F6},{2:F6}]",
                    p.z, p.x, -p.y));
            }
            _statusWriter.WriteLine("{\"gate_centers\":[" + string.Join(",", centers) + "]}");
            _gateCentersPublished = true;
            Log.LogInfo($"Published {centers.Count} live gate_centers to race-status.jsonl.");
        }

        private void ObserveAndWriteRaceStatus()
        {
            if (_statusWriter == null) return;
            var cc = CurrentContentContainer.use;
            if (cc == null || (!cc.InRace && !cc.InInfiniteRace)) return;

            PublishGateCentersIfReady();

            float elapsed = _raceStarted
                ? (_raceCompleted ? _raceFinishTimeSeconds : (Time.time - _raceStartUnityTime))
                : 0f;

            var line = string.Format(
                CultureInfo.InvariantCulture,
                "{{\"started\":{0},\"valid\":{1},\"completed\":{2},\"time_seconds\":{3:F6},\"active_gate_index\":{4},\"lap\":{5},\"total_laps\":{6},\"finish_time_seconds\":{7:F6},\"armed\":{8},\"collisions\":{9}}}",
                _raceStarted ? "true" : "false",
                _raceValid ? "true" : "false",
                _raceCompleted ? "true" : "false",
                elapsed,
                _activeGateIndex,
                _currentLap,
                _totalLaps,
                _raceFinishTimeSeconds,
                _droneArmed ? "true" : "false",
                _collisionCount);
            _statusWriter.WriteLine(line);
        }

        // ==================== Startup Popup Auto-Confirm & Auto-Launch ====================

        private static string ExtractUiText(GameObject root)
        {
            if (root == null) return "";
            var sb = new StringBuilder();
            foreach (var txt in root.GetComponentsInChildren<Text>(false))
            {
                if (!string.IsNullOrWhiteSpace(txt.text))
                {
                    if (sb.Length > 0) sb.Append(" | ");
                    sb.Append(txt.text.Trim());
                }
            }
            // Also read TextMeshPro (TMP_Text) components via reflection without a hard compile-time ref.
            foreach (var comp in root.GetComponentsInChildren<Component>(false))
            {
                if (comp == null) continue;
                var tn = comp.GetType().Name;
                if (tn.IndexOf("TextMeshPro", StringComparison.OrdinalIgnoreCase) >= 0
                    || tn.IndexOf("TMP_Text", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    var prop = comp.GetType().GetProperty("text", BindingFlags.Public | BindingFlags.Instance);
                    var val = prop?.GetValue(comp) as string;
                    if (!string.IsNullOrWhiteSpace(val))
                    {
                        if (sb.Length > 0) sb.Append(" | ");
                        sb.Append(val.Trim());
                    }
                }
            }
            return sb.ToString();
        }

        private void TryDismissStartupPopups(float now)
        {
            if ((now - _lastPopupClickTime) < 0.6f) return;
            var cc = CurrentContentContainer.use;
            if (cc != null && (cc.InRace || cc.InInfiniteRace)) return;

            var buttons = UnityEngine.Object.FindObjectsOfType<Button>();
            if (buttons == null || buttons.Length == 0) return;

            var visibleLabels = new List<string>();
            foreach (var btn in buttons)
            {
                if (btn == null || !btn.gameObject.activeInHierarchy || !btn.interactable) continue;
                var label = ExtractUiText(btn.gameObject).Trim();
                if (string.IsNullOrEmpty(label)) continue;
                var lower = label.ToLowerInvariant();
                visibleLabels.Add(label);

                // Inspect enclosing panel (walk up up to 3 parents) to check dialog context.
                Transform panel = btn.transform;
                for (int i = 0; i < 3 && panel.parent != null; i++)
                    panel = panel.parent;
                var panelText = ExtractUiText(panel.gameObject);
                var panelLower = panelText.ToLowerInvariant();

                bool looksLikeModOrNotice =
                    panelLower.Contains("modif") ||
                    panelLower.Contains("external") ||
                    panelLower.Contains("third") ||
                    panelLower.Contains("bepin") ||
                    panelLower.Contains("unsupported") ||
                    panelLower.Contains("leaderboard") ||
                    panelLower.Contains("warning") ||
                    panelLower.Contains("controller");

                bool isConfirmButton =
                    lower == "confirm" ||
                    lower == "accept" ||
                    lower == "i understand" ||
                    lower == "acknowledge" ||
                    (looksLikeModOrNotice && (lower == "ok" || lower == "continue" || lower == "yes" || lower == "close"));

                if (isConfirmButton)
                {
                    var snippet = panelText.Length > 140 ? panelText.Substring(0, 140) + "..." : panelText;
                    Log.LogInfo($"Auto-clicking startup popup button '{label}' (context='{snippet}')");
                    _lastPopupClickTime = now;
                    btn.onClick.Invoke();
                    return;
                }
            }

            if (visibleLabels.Count > 0)
            {
                var sig = SceneManager.GetActiveScene().name + ":" + string.Join(",", visibleLabels.Take(12));
                if (sig != _lastLoggedPopupSignature)
                {
                    _lastLoggedPopupSignature = sig;
                    Log.LogInfo($"Visible UI buttons ({sig})");
                }
            }
        }

        private bool TryLaunchConfiguredRace(float now)
        {
            var sceneName = SceneManager.GetActiveScene().name;
            var sl = SceneLoader.use;
            var cc = CurrentContentContainer.use;
            var envC = EnvironmentContainer.use;

            // Wait until SplashScreen / LoadingScreen finishes and we are on MainMenu (or a loaded level).
            if (sceneName == "SplashScreen" || sceneName == "LoadingScreen" || sl == null || envC == null)
            {
                if (now >= _nextAutoLaunchLogTime)
                {
                    _nextAutoLaunchLogTime = now + 2.5f;
                    Log.LogInfo($"Auto-launch waiting (scene={sceneName}, sl={sl != null}, envC={envC != null})");
                }
                return false;
            }

            // Already in a race (e.g. user loaded manually)? Mark done.
            if (cc != null && (cc.InRace || cc.InInfiniteRace))
            {
                Log.LogInfo("Already inside race scene; skipping auto-launch.");
                return true;
            }

            try
            {
                var asm = typeof(Level).Assembly;
                var flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

                // 1. Find RaceQuickInfo via the Race repository singleton.
                RaceQuickInfo raceInfo = FindRace(asm, flags);
                if (raceInfo == null)
                {
                    if (now >= _nextAutoLaunchLogTime)
                    {
                        _nextAutoLaunchLogTime = now + 2.5f;
                        Log.LogInfo($"Auto-launch waiting for RaceQuickInfo (scene={sceneName}, raceId={_raceId}, raceName={_raceName})");
                    }
                    return false;
                }

                // 2. Find TrackQuickInfo via TrackDependency.
                TrackQuickInfo trackInfo = FindTrack(asm, flags, raceInfo.TrackDependency.str, raceInfo.TrackDependency.version);
                if (trackInfo == null)
                {
                    if (now >= _nextAutoLaunchLogTime)
                    {
                        _nextAutoLaunchLogTime = now + 2.5f;
                        Log.LogInfo($"Auto-launch waiting for TrackQuickInfo ({raceInfo.TrackDependency.str})");
                    }
                    return false;
                }

                // 3. Find Environment.
                var env = envC.GetEnvironment(trackInfo.environment);
                if (env == null)
                {
                    if (now >= _nextAutoLaunchLogTime)
                    {
                        _nextAutoLaunchLogTime = now + 2.5f;
                        Log.LogWarning($"Environment '{trackInfo.environment}' not found yet.");
                    }
                    return false;
                }

                // 4. Optional DroneConfiguration selection (give drone repo up to 5s after race is ready).
                if (_raceFoundSince < 0f) _raceFoundSince = now;
                DroneConfiguration droneConfig = FindDrone(asm, flags);
                bool wantsDrone = !string.IsNullOrEmpty(_droneId) || !string.IsNullOrEmpty(_droneName);
                if (wantsDrone && droneConfig == null && (now - _raceFoundSince) < 5f)
                {
                    if (now >= _nextAutoLaunchLogTime)
                    {
                        _nextAutoLaunchLogTime = now + 2.5f;
                        Log.LogInfo($"Auto-launch waiting for DroneConfiguration (droneId={_droneId}, droneName={_droneName})");
                    }
                    return false;
                }
                if (droneConfig != null)
                {
                    bool setUd = TrySetUserDataDrone(asm, flags, droneConfig);
                    if (cc != null) cc.SetDroneConfiguration(droneConfig);
                    Log.LogInfo($"Selected drone: {droneConfig.Name} (userData={setUd}, cc={cc != null})");
                }
                else if (wantsDrone)
                {
                    Log.LogWarning($"Requested drone '{_droneName ?? _droneId}' not found; using Liftoff's current drone.");
                }

                // 5. Build Level matching PopupQuickSinglePlayerPlaySetup.OnStartGame().
                var variant = env.DefaultInfo;
                var strategy = CreateSinglePlayerPauseStrategy(asm);
                var levelFlags = _infiniteRace ? LevelFlags.InfiniteRace : LevelFlags.Race;
                var levelCtor = typeof(Level).GetConstructors(flags).First(c => c.GetParameters().Length == 4);
                var level = (Level)levelCtor.Invoke(new object[] { levelFlags, env, variant, strategy });
                level.raceInfo = raceInfo;
                level.trackInfo = trackInfo;

                // 6. Construct SceneLoader's Level-taking loading context and launch!
                var slLoad = typeof(SceneLoader).GetMethod("Load", flags);
                var ctxInterface = slLoad.GetParameters()[0].ParameterType;
                var levelCtxType = asm.GetTypes().FirstOrDefault(t =>
                    !t.IsInterface && !t.IsAbstract && ctxInterface.IsAssignableFrom(t)
                    && t.GetConstructor(flags, null, new[] { typeof(Level) }, null) != null);
                if (levelCtxType == null)
                {
                    Log.LogError("Could not find Level loading context type for SceneLoader.Load.");
                    return false;
                }

                var ctx = Activator.CreateInstance(levelCtxType, new object[] { level });
                Log.LogInfo($"Auto-launching {levelFlags} '{raceInfo.Name}' on '{env.DisplayName}'...");
                slLoad.Invoke(sl, new[] { ctx });
                return true;
            }
            catch (Exception ex)
            {
                if (now >= _nextAutoLaunchLogTime)
                {
                    _nextAutoLaunchLogTime = now + 2.5f;
                    Log.LogWarning($"Auto-launch attempt deferred: {ex.Message}");
                }
                return false;
            }
        }

        private static bool TrySetUserDataDrone(Assembly asm, BindingFlags flags, DroneConfiguration droneConfig)
        {
            try
            {
                var udMgrType = asm.GetTypes().FirstOrDefault(t =>
                    !t.IsInterface && !t.IsAbstract
                    && t.GetProperties(flags).Any(p => p.PropertyType == typeof(UserData)));
                if (udMgrType == null) return false;
                var mgr = GetSingletonInstance(udMgrType);
                if (mgr == null) return false;
                var udProp = udMgrType.GetProperties(flags).FirstOrDefault(p => p.PropertyType == typeof(UserData));
                var userData = udProp?.GetValue(mgr) as UserData;
                if (userData == null) return false;
                userData.CurrentDroneConfiguration = droneConfig;
                return true;
            }
            catch (Exception ex)
            {
                Log?.LogWarning($"Failed to set UserData.CurrentDroneConfiguration: {ex.Message}");
                return false;
            }
        }

        private static object GetSingletonInstance(Type repoType)
        {
            var flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.FlattenHierarchy;
            for (var cur = repoType; cur != null; cur = cur.BaseType)
            {
                foreach (var p in cur.GetProperties(flags))
                {
                    if (p.GetIndexParameters().Length == 0 && p.PropertyType.IsAssignableFrom(repoType))
                    {
                        try
                        {
                            var v = p.GetValue(null);
                            if (v != null) return v;
                        }
                        catch { }
                    }
                }
                foreach (var f in cur.GetFields(flags))
                {
                    if (f.FieldType.IsAssignableFrom(repoType))
                    {
                        try
                        {
                            var v = f.GetValue(null);
                            if (v != null) return v;
                        }
                        catch { }
                    }
                }
            }
            return null;
        }

        private RaceQuickInfo FindRace(Assembly asm, BindingFlags flags)
        {
            // Find the Race repository class (has method taking (string, int) returning RaceQuickInfo).
            var repoType = asm.GetTypes().FirstOrDefault(t =>
                !t.IsInterface && !t.IsAbstract && t.GetMethods(flags).Any(m =>
                    m.ReturnType == typeof(RaceQuickInfo)
                    && m.GetParameters().Length == 2
                    && m.GetParameters()[0].ParameterType == typeof(string)
                    && m.GetParameters()[1].ParameterType == typeof(int)));
            if (repoType == null) return null;
            var repo = GetSingletonInstance(repoType);
            if (repo == null) return null;

            if (!string.IsNullOrEmpty(_raceId))
            {
                if (_raceVersion > 0)
                {
                    var m2 = repoType.GetMethods(flags).First(m =>
                        m.ReturnType == typeof(RaceQuickInfo)
                        && m.GetParameters().Length == 2
                        && m.GetParameters()[0].ParameterType == typeof(string)
                        && m.GetParameters()[1].ParameterType == typeof(int));
                    var exact = m2.Invoke(repo, new object[] { _raceId, _raceVersion }) as RaceQuickInfo;
                    if (exact != null) return exact;
                }
                var m1 = repoType.GetMethods(flags).FirstOrDefault(m =>
                    m.ReturnType == typeof(RaceQuickInfo)
                    && m.GetParameters().Length == 1
                    && m.GetParameters()[0].ParameterType == typeof(string));
                if (m1 != null)
                {
                    var found = m1.Invoke(repo, new object[] { _raceId }) as RaceQuickInfo;
                    if (found != null) return found;
                }
            }

            // Fallback: search by race name across all tracks in visible environments.
            if (!string.IsNullOrEmpty(_raceName))
            {
                var listRaces = repoType.GetMethods(flags).FirstOrDefault(m =>
                    m.ReturnType == typeof(List<RaceQuickInfo>)
                    && m.GetParameters().Length >= 1
                    && m.GetParameters()[0].ParameterType == typeof(string));
                var trackRepoType = asm.GetTypes().FirstOrDefault(t =>
                    !t.IsInterface && !t.IsAbstract && t.GetMethods(flags).Any(m =>
                        m.ReturnType == typeof(List<TrackQuickInfo>)
                        && m.GetParameters().Length >= 1
                        && m.GetParameters()[0].ParameterType == typeof(Environment)));
                if (listRaces != null && trackRepoType != null)
                {
                    var trackRepo = GetSingletonInstance(trackRepoType);
                    var listTracks = trackRepoType.GetMethods(flags).First(m =>
                        m.ReturnType == typeof(List<TrackQuickInfo>)
                        && m.GetParameters().Length >= 1
                        && m.GetParameters()[0].ParameterType == typeof(Environment));
                    foreach (var env in EnvironmentContainer.use.GetAllVisible(false))
                    {
                        var tArgs = BuildDefaultArgs(listTracks, env);
                        var tracks = listTracks.Invoke(trackRepo, tArgs) as List<TrackQuickInfo>;
                        if (tracks == null) continue;
                        foreach (var tr in tracks)
                        {
                            var rArgs = BuildDefaultArgs(listRaces, tr.LocalID.str);
                            var races = listRaces.Invoke(repo, rArgs) as List<RaceQuickInfo>;
                            if (races == null) continue;
                            var hit = races.FirstOrDefault(r =>
                                r.Name != null && r.Name.IndexOf(_raceName, StringComparison.OrdinalIgnoreCase) >= 0);
                            if (hit != null) return hit;
                        }
                    }
                }
            }
            return null;
        }

        private static object[] BuildDefaultArgs(MethodInfo m, object firstArg)
        {
            var ps = m.GetParameters();
            var args = new object[ps.Length];
            args[0] = firstArg;
            for (int i = 1; i < ps.Length; i++)
            {
                if (ps[i].HasDefaultValue) args[i] = ps[i].DefaultValue;
                else if (ps[i].ParameterType.IsValueType) args[i] = Activator.CreateInstance(ps[i].ParameterType);
                else args[i] = null;
            }
            return args;
        }

        private TrackQuickInfo FindTrack(Assembly asm, BindingFlags flags, string trackId, int version)
        {
            var repoType = asm.GetTypes().FirstOrDefault(t =>
                !t.IsInterface && !t.IsAbstract && t.GetMethods(flags).Any(m =>
                    m.ReturnType == typeof(TrackQuickInfo)
                    && m.GetParameters().Length == 2
                    && m.GetParameters()[0].ParameterType == typeof(string)
                    && m.GetParameters()[1].ParameterType == typeof(int)));
            if (repoType == null) return null;
            var repo = GetSingletonInstance(repoType);
            if (repo == null) return null;

            if (version > 0)
            {
                var m2 = repoType.GetMethods(flags).First(m =>
                    m.ReturnType == typeof(TrackQuickInfo)
                    && m.GetParameters().Length == 2
                    && m.GetParameters()[0].ParameterType == typeof(string)
                    && m.GetParameters()[1].ParameterType == typeof(int));
                var exact = m2.Invoke(repo, new object[] { trackId, version }) as TrackQuickInfo;
                if (exact != null) return exact;
            }
            var m1 = repoType.GetMethods(flags).FirstOrDefault(m =>
                m.ReturnType == typeof(TrackQuickInfo)
                && m.GetParameters().Length == 1
                && m.GetParameters()[0].ParameterType == typeof(string));
            return m1?.Invoke(repo, new object[] { trackId }) as TrackQuickInfo;
        }

        private DroneConfiguration FindDrone(Assembly asm, BindingFlags flags)
        {
            if (string.IsNullOrEmpty(_droneId) && string.IsNullOrEmpty(_droneName))
                return null;
            var repoType = asm.GetTypes().FirstOrDefault(t =>
                !t.IsInterface && !t.IsAbstract && t.GetMethods(flags).Any(m =>
                    m.ReturnType == typeof(DroneConfiguration)
                    && m.GetParameters().Length == 2
                    && m.GetParameters()[0].ParameterType == typeof(string)
                    && m.GetParameters()[1].ParameterType == typeof(int)));
            if (repoType == null) return null;
            var repo = GetSingletonInstance(repoType);
            if (repo == null) return null;

            if (!string.IsNullOrEmpty(_droneId))
            {
                if (_droneVersion > 0)
                {
                    var m2 = repoType.GetMethods(flags).First(m =>
                        m.ReturnType == typeof(DroneConfiguration)
                        && m.GetParameters().Length == 2
                        && m.GetParameters()[0].ParameterType == typeof(string)
                        && m.GetParameters()[1].ParameterType == typeof(int));
                    var exact = m2.Invoke(repo, new object[] { _droneId, _droneVersion }) as DroneConfiguration;
                    if (exact != null) return exact;
                }
                var m1 = repoType.GetMethods(flags).FirstOrDefault(m =>
                    m.ReturnType == typeof(DroneConfiguration)
                    && m.GetParameters().Length == 1
                    && m.GetParameters()[0].ParameterType == typeof(string));
                var found = m1?.Invoke(repo, new object[] { _droneId }) as DroneConfiguration;
                if (found != null) return found;
            }

            if (!string.IsNullOrEmpty(_droneName))
            {
                var listMethod = repoType.GetMethods(flags).FirstOrDefault(m =>
                    m.ReturnType == typeof(List<DroneConfiguration>) && m.GetParameters().Length <= 1);
                if (listMethod != null)
                {
                    var lArgs = listMethod.GetParameters().Length == 0 ? null : BuildDefaultArgs(listMethod, null);
                    var drones = listMethod.Invoke(repo, lArgs) as List<DroneConfiguration>;
                    var hit = drones?.FirstOrDefault(d =>
                        d.Name != null && d.Name.IndexOf(_droneName, StringComparison.OrdinalIgnoreCase) >= 0);
                    if (hit != null) return hit;
                }
            }
            return null;
        }

        private static object CreateSinglePlayerPauseStrategy(Assembly asm)
        {
            var flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
            var stratInterface = typeof(Level).GetField("menuButtonStrategy", flags).FieldType;
            // Read the exact strategy constructed inside PopupQuickSinglePlayerPlaySetup.OnStartGame.
            try
            {
                var onStart = typeof(PopupQuickSinglePlayerPlaySetup).GetMethod("OnStartGame", flags);
                var il = onStart.GetMethodBody().GetILAsByteArray();
                var mod = onStart.Module;
                for (int i = 0; i + 4 < il.Length; i++)
                {
                    if (il[i] == 0x73) // newobj
                    {
                        int token = BitConverter.ToInt32(il, i + 1);
                        try
                        {
                            var ctor = mod.ResolveMember(token) as ConstructorInfo;
                            if (ctor != null && stratInterface.IsAssignableFrom(ctor.DeclaringType) && ctor.GetParameters().Length == 0)
                                return ctor.Invoke(null);
                        }
                        catch { }
                    }
                }
            }
            catch { }
            var fallback = asm.GetTypes().FirstOrDefault(t =>
                !t.IsInterface && !t.IsAbstract && stratInterface.IsAssignableFrom(t) && t.GetConstructor(Type.EmptyTypes) != null);
            return fallback != null ? Activator.CreateInstance(fallback) : null;
        }

        // ==================== UDP Control Server ====================

        private void StartUdpServer(int port)
        {
            _running = true;
            _udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, port));
            _udp.Client.ReceiveTimeout = 200;
            _udpThread = new Thread(UdpLoop) { IsBackground = true, Name = "MiniflightBridgeUdp" };
            _udpThread.Start();
            Log.LogInfo($"UDP command bridge listening on 127.0.0.1:{port}");
        }

        private void UdpLoop()
        {
            var remote = new IPEndPoint(IPAddress.Any, 0);
            while (_running)
            {
                byte[] data;
                try
                {
                    data = _udp.Receive(ref remote);
                }
                catch (SocketException)
                {
                    continue;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch
                {
                    continue;
                }

                if (data == null || data.Length < PacketSize || data[0] != Magic)
                    continue;

                byte cmd = data[3];
                float roll = BitConverter.ToSingle(data, 4);
                float pitch = BitConverter.ToSingle(data, 8);
                float yaw = BitConverter.ToSingle(data, 12);
                float throttle = BitConverter.ToSingle(data, 16);
                byte flags = data[20];
                bool armed = (flags & FlagArmed) != 0;

                if (cmd == CmdPing)
                {
                    try { _udp.Send(new byte[] { Magic, 0x01 }, 2, remote); } catch { }
                    continue;
                }

                if (cmd == CmdReset)
                {
                    lock (InputLock)
                    {
                        InjectedRoll = 0f;
                        InjectedPitch = 0f;
                        InjectedYaw = 0f;
                        InjectedThrottle = -1f;
                        InjectedArmed = false;
                        LastCommandTicks = Stopwatch.GetTimestamp();
                    }
                    _mainQueue.Enqueue(() =>
                    {
                        var fm = FlightManager.use;
                        if (fm != null)
                        {
                            Log.LogInfo("Executing remote ForceReset().");
                            fm.ForceReset();
                        }
                    });
                    try { _udp.Send(new byte[] { Magic, 0x01 }, 2, remote); } catch { }
                    continue;
                }

                lock (InputLock)
                {
                    if (cmd == CmdSticks)
                    {
                        InjectedRoll = Mathf.Clamp(roll, -1f, 1f);
                        InjectedPitch = Mathf.Clamp(pitch, -1f, 1f);
                        InjectedYaw = Mathf.Clamp(yaw, -1f, 1f);
                        InjectedThrottle = Mathf.Clamp(throttle, -1f, 1f);
                        if (armed && !InjectedArmed) ArmEdgePending = true;
                        else if (!armed && InjectedArmed) DisarmEdgePending = true;
                        InjectedArmed = armed;
                    }
                    else if (cmd == CmdArm)
                    {
                        InjectedRoll = 0f;
                        InjectedPitch = 0f;
                        InjectedYaw = 0f;
                        InjectedThrottle = -1f;
                        if (!InjectedArmed) ArmEdgePending = true;
                        InjectedArmed = true;
                    }
                    else if (cmd == CmdDisarm)
                    {
                        InjectedRoll = 0f;
                        InjectedPitch = 0f;
                        InjectedYaw = 0f;
                        InjectedThrottle = -1f;
                        if (InjectedArmed) DisarmEdgePending = true;
                        InjectedArmed = false;
                    }
                    LastCommandTicks = Stopwatch.GetTimestamp();
                }
            }
        }
    }

    internal class BridgeRunner : MonoBehaviour
    {
        private void Update()
        {
            Plugin.Instance?.Tick();
        }
    }

    internal class DroneCollisionRelay : MonoBehaviour
    {
        private void OnCollisionEnter(Collision collision)
        {
            if (Plugin.Instance == null || collision == null) return;
            Plugin.Instance.NotifyCollision(collision.gameObject != null ? collision.gameObject.name : "unknown", collision.impulse.magnitude);
        }
    }

    internal static class RewiredPatches
    {
        private static bool TryGetInjectedAxis(int actionId, out float value)
        {
            value = 0f;
            if (!Plugin.InputOverrideActive) return false;
            lock (Plugin.InputLock)
            {
                if (actionId == Plugin.ActionThrottle) { value = Plugin.InjectedThrottle; return true; }
                if (actionId == Plugin.ActionYaw) { value = Plugin.InjectedYaw; return true; }
                if (actionId == Plugin.ActionPitch) { value = Plugin.InjectedPitch; return true; }
                if (actionId == Plugin.ActionRoll) { value = Plugin.InjectedRoll; return true; }
            }
            return false;
        }

        private static bool TryGetInjectedAxisByName(string actionName, out float value)
        {
            value = 0f;
            if (!Plugin.InputOverrideActive || string.IsNullOrEmpty(actionName)) return false;
            var lower = actionName.ToLowerInvariant();
            lock (Plugin.InputLock)
            {
                if (lower.Contains("throttle")) { value = Plugin.InjectedThrottle; return true; }
                if (lower.Contains("yaw")) { value = Plugin.InjectedYaw; return true; }
                if (lower.Contains("pitch")) { value = Plugin.InjectedPitch; return true; }
                if (lower.Contains("roll")) { value = Plugin.InjectedRoll; return true; }
            }
            return false;
        }

        internal static void GetAxisByIdPostfix(int actionId, ref float __result)
        {
            if (TryGetInjectedAxis(actionId, out var val)) __result = val;
        }

        internal static void GetAxisByNamePostfix(string actionName, ref float __result)
        {
            if (TryGetInjectedAxisByName(actionName, out var val)) __result = val;
        }

        internal static void GetButtonByIdPostfix(int actionId, ref bool __result)
        {
            if (!Plugin.InputOverrideActive) return;
            if (Plugin.ActionArm >= 0 && actionId == Plugin.ActionArm)
            {
                lock (Plugin.InputLock) { __result = Plugin.InjectedArmed; }
            }
            else if (Plugin.ActionDisarm >= 0 && actionId == Plugin.ActionDisarm)
            {
                lock (Plugin.InputLock) { __result = !Plugin.InjectedArmed; }
            }
        }

        internal static void GetButtonByNamePostfix(string actionName, ref bool __result)
        {
            if (!Plugin.InputOverrideActive || string.IsNullOrEmpty(actionName)) return;
            if (string.Equals(actionName, "Arm", StringComparison.OrdinalIgnoreCase))
            {
                lock (Plugin.InputLock) { __result = Plugin.InjectedArmed; }
            }
            else if (string.Equals(actionName, "Disarm", StringComparison.OrdinalIgnoreCase))
            {
                lock (Plugin.InputLock) { __result = !Plugin.InjectedArmed; }
            }
        }

        internal static void GetButtonDownByIdPostfix(int actionId, ref bool __result)
        {
            if (!Plugin.InputOverrideActive) return;
            if (Plugin.ActionArm >= 0 && actionId == Plugin.ActionArm)
            {
                lock (Plugin.InputLock)
                {
                    if (Plugin.ArmEdgePending) { Plugin.ArmEdgePending = false; __result = true; }
                }
            }
            else if (Plugin.ActionDisarm >= 0 && actionId == Plugin.ActionDisarm)
            {
                lock (Plugin.InputLock)
                {
                    if (Plugin.DisarmEdgePending) { Plugin.DisarmEdgePending = false; __result = true; }
                }
            }
        }

        internal static void GetButtonDownByNamePostfix(string actionName, ref bool __result)
        {
            if (!Plugin.InputOverrideActive || string.IsNullOrEmpty(actionName)) return;
            if (string.Equals(actionName, "Arm", StringComparison.OrdinalIgnoreCase))
            {
                lock (Plugin.InputLock)
                {
                    if (Plugin.ArmEdgePending) { Plugin.ArmEdgePending = false; __result = true; }
                }
            }
            else if (string.Equals(actionName, "Disarm", StringComparison.OrdinalIgnoreCase))
            {
                lock (Plugin.InputLock)
                {
                    if (Plugin.DisarmEdgePending) { Plugin.DisarmEdgePending = false; __result = true; }
                }
            }
        }
    }

    internal static class RacePatches
    {
        internal static void CountdownStartPostfix(RaceCountdown __instance)
        {
            Plugin.Instance?.NotifyCountdownStarted(__instance);
        }

        internal static void CountdownSkipPostfix()
        {
            Plugin.Instance?.OnCountdownFinished();
        }

        internal static void CheckpointTriggerPostfix(RaceCheckpoint __instance)
        {
            Plugin.Instance?.NotifyCheckpointTriggered(__instance);
        }

        internal static void CheckpointMarkNextPostfix(RaceCheckpoint __instance, bool isNext)
        {
            Plugin.Instance?.NotifyCheckpointMarkedNext(__instance, isNext);
        }

        internal static void DisplayLapPostfix(int lap, int totalLaps)
        {
            Plugin.Instance?.NotifyLapDisplayed(lap, totalLaps);
        }

        internal static void RaceFinishedPanelPostfix()
        {
            Plugin.Instance?.NotifyRaceCompleted();
        }

        internal static void PropHitPostfix(float __result)
        {
            if (__result > 0.05f) Plugin.Instance?.NotifyCollision("propeller_hit", __result);
        }
    }
}
