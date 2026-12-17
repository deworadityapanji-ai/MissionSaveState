# Nuclear Option 0.35 port audit

Mission Save State 0.8.0 targets Unity 6000.3.28f1 and .NET Standard 2.1 with BepInEx 5. Game references are relative to the local 0.35 Assembly-CSharp decompile unless marked otherwise.

| Hook or lookup | Status | 0.35 evidence and handling |
| --- | --- | --- |
| Custom unit names | Changed | `UnitRegistry.cs:17,131–159` exposes `TryGetUnit` and keeps a private `uniqueNameLookup`. Resolve living units through the public method and read the registry for enumeration and name reservation, including destroyed names. |
| Damage and detachment IDs | Changed | `Unit.cs:831–835` registers by zero-based slot, as in 0.34.6 `Unit.cs:780–784`. Use `DamageableIndex.Index` (`DamageableIndex.cs:14,25–27`) at the boundary so legacy sidecars retain their numeric representation. |
| Attachment fields and detachment | Changed | `UnitPart.cs:9–33,404–417` uses `AttachInfo.ParentPart`, `Broken`, and `Break`. The stock RPC calls the same method (`Unit.cs:2391–2399`). `AeroPart.cs:266–314` uses a unit-relative break offset and applies drag to the parent. |
| Cargo detachment suppression | Changed | `MountedUnit.cs:121,334–340` owns the old `MountedCargo` callback. Its suppression stays scoped to reconstructing detachments. |
| Aircraft loadout | Changed | `NuclearOption.SavedMission/Loadout.cs:118` exposes `mounts` and `NuclearOption.SavedMission/SavedMount.cs:27–38` converts each mount. The native converter accepts legacy `Key` records (`NuclearOption.SavedMission/NewtonsoftHelper.cs:201–245`). |
| Auto tags and main menu scene | Changed | `NuclearOption.SavedMission/MissionTag.cs:152` takes the mission alone. `NuclearOption.SceneLoading/MapLoader.cs:31,65` exposes the scene on `MapLoader.i`. |
| Kill reward suppression | Changed | `Unit.cs:1638–1643` adds a `KillCause` overload. Patch the implementation used by both call paths. |
| Rigidbody velocity | Changed | Use `linearVelocity` as in `AeroPart.cs:279,310` and `ShipPart.cs:231`. |
| Factory schedule and progress | Changed | `Factory.cs:37–41,127–163,220–238` replaces the per-production callback with a one-second `Produce` callback and an accumulated tick count. Convert the existing remaining-time field to and from the counter and next tick. `SlowUpdateExtensions.cs:16–20,118–139,160` retains the timer array, deadline layout and delegate fields. |
| Save notification and HUD | Changed | `GameplayUI.cs:34,205–208` uses its assigned `MessageUI`. `MessageUI.cs:27,73,95–104` still queues game messages. `NuclearOption.PhysicalHUD/HUDModeManager.cs:58–66` uses the same path for HUD mode changes. Use the existing IMGUI toast if the feed, its text or a parent canvas is inactive. |
| Rank-up chime | Still valid | `KillDisplay.cs:35,155,167` and `SoundManager.cs:77` retain the clip and playback method. |
| Camera state and switch notification | Still valid | `CameraStateManager.cs:227,238–262` retains the instance `Action` and `SwitchState`. Stock states implement `ChangeState` (`CameraCockpitState.cs:315`, `CameraChaseState.cs:383`, `CameraOrbitState.cs:378`). The reflected view fields remain in `CameraChaseState.cs:65` and `CameraOrbitState.cs:10–22`. The mod subscribes to no game events that changed to `SafeEvent`. |
| Restart, host, shutdown and loading screen | Still valid | `MissionManager.cs:411`, `NetworkManagerNuclearOption.cs:758,972`, `LoadingScreen.cs:24,41,57`. |
| Pause and mission picker fields | Still valid | `LeaderboardMenu.cs:33`, `MainMenu.cs:63`, `SinglePlayerMenu.cs:15`, `MissionPicker.cs:30,33`, `MissionSelectPanel.cs:28,36,42`, `MissionSelectGroupButtons.cs:29`, `MissionGroup.cs:42,592,616`. |
| Hangar doors, occupancy and departure | Still valid | `Hangar.cs:343,346,361,392,675,734,769,788`. The departure wait still takes a radius and cancellation token. |
| Vehicle, ship and service orders | Still valid | `GroundVehicle.cs:220–230`, `Ship.cs:140`, `PathfindingAgent.cs:9`, `ShipAI.cs:34,50,52`, `WreckCollector.cs:27,29`, `Repairer.cs:21`, `UnitCommand.cs:31`. |
| Weapon and countermeasure state | Still valid | `Weapon.cs:19`, `Gun.cs:198–227`, `MissileLauncher.cs:26–51`, `MountedMissile.cs:60,225`, `CountermeasureManager.cs:97,131`. |
| Objective progress | Still valid | `CompleteOrderObjective.cs:10–14,57`, `CompleteOrderList.cs:33`, `ReachUnitsObjective.cs:30–42,236`, `CrashAircraftObjective.cs:22,58`, `SuccessfulSortieObjective.cs:22,50`, `DialogueBoxObjective.cs:23`, `WaitTimeObjective.cs:17–21`. |

## Harmony and explicitly named members

The signatures in this table include the original method argument names used by Harmony. A prefix or postfix that uses only Harmony's reserved arguments can omit the remaining game arguments. The overloaded kill method and cargo suppression changes are listed above.

| Hook or reflection target | Status | 0.35 declaration |
| --- | --- | --- |
| `AeroPart.SpawnFragments` | Still valid | `AeroPart.cs:653` · `public override void SpawnFragments()` |
| `AeroPart.streamlining` | Still valid | `AeroPart.cs:25` · `private float streamlining;` |
| `AIHeloTakeoffState.Takeoff_OnTakeDamage` | Still valid | `AIHeloTakeoffState.cs:95` · `private void Takeoff_OnTakeDamage(UnitPart.OnApplyDamage _)` |
| `AIPilotTakeoffState.Takeoff_OnTakeDamage` | Still valid | `AIPilotTakeoffState.cs:81` · `private void Takeoff_OnTakeDamage(UnitPart.OnApplyDamage _)` |
| `AIPilotTaxiState.Taxi_OnTakeDamage` | Still valid | `AIPilotTaxiState.cs:277` · `private void Taxi_OnTakeDamage(UnitPart.OnApplyDamage _)` |
| `Aircraft.OnStartClient` | Still valid | `Aircraft.cs:1325` · `private void OnStartClient()` |
| `AircraftActionsReport.ReportText` | Still valid | `AircraftActionsReport.cs:30` · `public void ReportText(string report, float displayTime)` |
| `Building.Collapse` | Still valid | `Building.cs:484` · `private async UniTask Collapse()` |
| `Building.repairTime` | Still valid | `Building.cs:41` · `protected float repairTime = 1000000f;` |
| `CompleteOrderObjective.allItems` | Still valid | `CompleteOrderObjective.cs:12` · `protected List<T> allItems = new List<T>();` |
| `DestroyUnitObjective.CheckComplete` | Still valid | `DestroyUnitObjective.cs:51` · `protected override bool CheckComplete(SavedUnit item)` |
| `DestroyUnitObjective.Load` | Still valid | `DestroyUnitObjective.cs:15` · `public override void Load(MissionLookups lookups)` |
| `DialogueBoxObjective.OnStart` | Still valid | `DialogueBoxObjective.cs:76` · `public override void OnStart()` |
| `FactionHQ.bonusIncome` | Still valid | `FactionHQ.cs:85` · `private float bonusIncome;` |
| `FuelTank.FuelTank_OnDetach` | Still valid | `FuelTank.cs:140` · `private void FuelTank_OnDetach(UnitPart part)` |
| `FuelTank.FuelTank_OnPartApplyDamage` | Still valid | `FuelTank.cs:159` · `private void FuelTank_OnPartApplyDamage(UnitPart.OnApplyDamage e)` |
| `GameplayUI.ShowJoinMenu` | Still valid | `GameplayUI.cs:145` · `public void ShowJoinMenu()` |
| `GroundVehicle.OnStartClient` | Still valid | `GroundVehicle.cs:722` · `private void OnStartClient()` |
| `GroundVehicle.Vehicle_OnObjectiveStarted` | Still valid | `GroundVehicle.cs:697` · `private void Vehicle_OnObjectiveStarted(Objective objective)` |
| `Hangar.RpcHangarAvailable` | Still valid | `Hangar.cs:675` · `private void RpcHangarAvailable()` |
| `KillDisplay.rankIncreaseClip` | Still valid | `KillDisplay.cs:35` · `private AudioClip rankIncreaseClip;` |
| `LandingGear.BreakWheel` | Still valid | `LandingGear.cs:483` · `private void BreakWheel()` |
| `LeaderboardMenu.currentMode` | Still valid | `LeaderboardMenu.cs:67` · `private MenuMode currentMode;` |
| `LeaderboardMenu.JoinFactionCallback` | Still valid | `LeaderboardMenu.cs:200` · `public void JoinFactionCallback(FactionHQ HQ)` |
| `LeaderboardMenu.Open` | Still valid | `LeaderboardMenu.cs:105` · `public void Open(MenuMode mode)` |
| `LeaderboardMenu.primaryActionButton` | Still valid | `LeaderboardMenu.cs:33` · `private Button primaryActionButton;` |
| `LeaderboardMenu.Update` | Still valid | `LeaderboardMenu.cs:265` · `private void Update()` |
| `MainMenu.Update` | Still valid | `MainMenu.cs:194` · `private void Update()` |
| `MessageUI.messageText` | Still valid | `MessageUI.cs:27` · `private TextMeshProUGUI messageText;` |
| `Mission.OnSceneLoaded` | Still valid | `Mission.cs:160` · `public void OnSceneLoaded(MissionManager manager)` |
| `MissionGroup.i` | Still valid | `MissionGroup.cs:592` · `private static Fields i;` |
| `MissionManager.MissionTime` | Still valid | `MissionManager.cs:87` · `public float MissionTime` |
| `MissionManager.StartMission` | Still valid | `MissionManager.cs:358` · `public static void StartMission()` |
| `MissionManager.UpdateNetworkData` | Still valid | `MissionManager.cs:695` · `public void UpdateNetworkData(Objective obj, List<int> data)` |
| `MissionPicker.ConfirmPressed` | Still valid | `MissionPicker.cs:190` · `private void ConfirmPressed()` |
| `MissionPicker.Start` | Still valid | `MissionPicker.cs:115` · `private void Start()` |
| `MissionRunner.OnMissionStart` | Still valid | `MissionRunner.cs:40` · `public void OnMissionStart()` |
| `MissionRunner.StartObjective` | Still valid | `MissionRunner.cs:79` · `internal void StartObjective(Objective obj, bool addToActive = true)` |
| `MissionRunner.Update` | Still valid | `MissionRunner.cs:49` · `public void Update()` |
| `MissionSaveLoad.TryGetObjectiveGraphLayoutPath` | Still valid | `MissionSaveLoad.cs:603` · `public static bool TryGetObjectiveGraphLayoutPath(MissionKey key, out string path)` |
| `MissionSelectPanel.SelectedMission` | Still valid | `MissionSelectPanel.cs:42` · `public MissionKey SelectedMission { get; private set; }` |
| `MountedMissile.RemoveFromHardpoint` | Still valid | `MountedMissile.cs:225` · `private void RemoveFromHardpoint()` |
| `NetworkManagerNuclearOption.ServerMissionStartPlayer` | Still valid | `NetworkManagerNuclearOption.cs:189` · `private void ServerMissionStartPlayer(Mission mission, Player player)` |
| `NetworkManagerNuclearOption.StopAsync` | Still valid | `NetworkManagerNuclearOption.cs:972` · `public async UniTask StopAsync(bool setDisconnectReason)` |
| `PartDamageTracker.PartDamageTracker_OnPartDetached` | Still valid | `PartDamageTracker.cs:13` · `private void PartDamageTracker_OnPartDetached(UnitPart part)` |
| `PilotPlayerState.simulatedThrottle` | Still valid | `PilotPlayerState.cs:24` · `private float simulatedThrottle;` |
| `Player.PlayerScore` | Still valid | `Player.cs:135` · `public float PlayerScore` |
| `Player.scoreOffset` | Still valid | `Player.cs:46` · `private float scoreOffset;` |
| `Player.ServerApplyFaction` | Still valid | `Player.cs:1284` · `private void ServerApplyFaction(FactionHQ newHQ)` |
| `Player.ValidateFactionChange` | Still valid | `Player.cs:1240` · `private bool ValidateFactionChange(FactionHQ newHQ, bool skipPreventJoin = false)` |
| `QuitMissionButton.HostQuit` | Still valid | `QuitMissionButton.cs:88` · `private void HostQuit()` |
| `QuitMissionButton.QuitGame` | Still valid | `QuitMissionButton.cs:99` · `private void QuitGame()` |
| `ReachUnitsObjective.RefreshTargets` | Still valid | `ReachUnitsObjective.cs:236` · `private void RefreshTargets()` |
| `Ship.OnStartClient` | Still valid | `Ship.cs:217` · `private void OnStartClient()` |
| `Ship.Ship_OnObjectiveStarted` | Still valid | `Ship.cs:388` · `private void Ship_OnObjectiveStarted(Objective objective)` |
| `ShipPart.Flood` | Still valid | `ShipPart.cs:93` · `public void Flood()` |
| `SinglePlayerMenu.Awake` | Still valid | `SinglePlayerMenu.cs:17` · `private void Awake()` |
| `SlowUpdateExtensions.runner` | Still valid | `SlowUpdateExtensions.cs:160` · `private static Runner runner;` |
| `Spawner.AfterSpawn` | Still valid | `Spawner.cs:141` · `private void AfterSpawn(SavedUnit savedUnit, Unit spawnedUnit)` |
| `Spawner.SpawnAircraft` | Still valid | `Spawner.cs:445` · `public Aircraft SpawnAircraft(Player player, GameObject prefab, Loadout loadout, float fuelLevel, LiveryKey livery, GlobalPosition globalPosition, Quaternion rotation, Vector3 startingVel, Hangar spawningHangar, FactionHQ HQ, string uniqueName, float skill, float bravery)` |
| `Spawner.TrySpawnPlayerAircraft` | Still valid | `Spawner.cs:89` · `private bool TrySpawnPlayerAircraft(SavedAircraft savedAircraft, Player player, out Aircraft aircraft)` |
| `Spawner.TrySpawnSavedUnitInternal` | Still valid | `Spawner.cs:161` · `private bool TrySpawnSavedUnitInternal(SavedUnit savedUnit, out Unit unit)` |
| `StatusDisplay.AddMessage` | Still valid | `StatusDisplay.cs:92` · `public void AddMessage(AudioClip message)` |
| `UnitPart.attachInfo` | Still valid | `UnitPart.cs:120` · `protected AttachInfo attachInfo;` |
| `UnitPart.criticalPart` | Still valid | `UnitPart.cs:67` · `protected bool criticalPart;` |
| `UnitPart.integrityThreshold` | Still valid | `UnitPart.cs:96` · `protected float integrityThreshold = float.MinValue;` |
| `UnitPart.SpawnFragments` | Still valid | `UnitPart.cs:436` · `public virtual void SpawnFragments()` |
| `UnitPart.structuralThreshold` | Still valid | `UnitPart.cs:93` · `protected float structuralThreshold;` |

Two targets use generated or inherited lookup paths. `LandingGear.BreakWheel` receives Harmony's `___gearHinge` injection from `LandingGear.cs:170`. `SpawnUnitOutcome.UnitsToSpawn` remains a `List<SavedUnit>` at `SpawnUnitOutcome.cs:14`. The `Player.PlayerScore` setter remains private at `Player.cs:143`.

## Files changed

- Project and DLL paths in `MissionSaveState.csproj`, `scripts/package.ps1` and `scripts/install.ps1`.
- Unique-name resolution and enumeration in `NamedUnits.cs`, `SaveState.cs`, `Snapshot.cs`, `RestorePatches.cs`, `HangarProgress.cs`, `LandedAircraftProgress.cs` and `SurfaceOrderProgress.cs`.
- Part IDs, detachment and motion in `DetachedPartProgress.cs`, `UnitContinuity.cs`, `UnitContinuityPatches.cs`, `Snapshot.cs` and `LandedAircraftProgress.cs`.
- Native factory timing, loadout snapshots, save menus and feedback in `FactoryProgress.cs`, `Snapshot.cs`, `SaveMenuPatches.cs` and `SaveFeedback.cs`.
- Supported game version and audit in `README.md`, `docs/TECHNICAL.md` and this report.

## Verification and first game tests

### Follow-up after the 0.8.0 in-game test

The original 0.8.0 package saved successfully and loaded the sidecar without Harmony errors. With the sidecar present, the host joined Primeva but the saved aircraft `Agentic_Own` was still pending after 60 seconds. The same mission without the sidecar seated the host within about six seconds.

In 0.34.6, `MissionObjectivesFactory.cs:104–119` appended the initial spawn outcome to Mission Start. The mod's replacement for `MissionRunner.OnMissionStart` searched that outcome list when Mission Start was already complete. In 0.35, `MissionObjectivesFactory.cs:113–128` assigns `MissionObjectives.StartingUnitsOutcome` and `MissionRunner.cs:40–46` completes it before starting Mission Start. The restore still looked in the old list, so it skipped the starting units entirely.

`RestorePatches.cs` now completes `StartingUnitsOutcome` before applying saved objective statuses, as 0.35 does before starting the objective. `SpawnUnitOutcome.cs:103–157` submits those units, and `Spawner.cs:238–242` queues player-controlled entries. `MissionManager.cs:396–407` runs mission startup before `NetworkManagerNuclearOption.cs:177–204` asks the spawner to seat the host. `Spawner.cs:80–103,432–442` consumes the queued aircraft and uses its saved position and rotation through the native spawn-point resolver. The faction lock and the ledger restore still run on their existing hooks.

First retest the exact Primeva sidecar restart. Check that the host seats in `Agentic_Own` at the saved pose and that the pending-ammo warning clears. The corrected package still needs this live retest.

The build and packaging scripts completed with 0 errors using the local NuGet cache. MSBuild emitted one `MSB3277` warning for a `System.IO.Compression` version conflict between the .NET Standard reference pack and the game assemblies. The release ZIP is `dist/MissionSaveState-0.8.0.zip`.

Every audited feature has a stock mechanism in 0.35. The sidecar reader still accepts versions 1–5 and the existing payload fields retain their types. Live Harmony patch application, legacy-save loading and the visibility and audio of notifications remain unverified under the shell-only scope. Prefab damageable registration order can change between game versions even though the saved IDs retain their numeric format.

1. Start Nuclear Option 0.35 and check BepInEx logs for patch application. Confirm Continue, Load Save and both pause actions appear. Save with F10 in Physical HUD, legacy HUD and while paused, checking the message and sound.
2. Quick Load a current save in orbit view and Continue an existing 0.7.3 save with a missing wing and partial damage. Check the correct parts, camera view, mounted stores and aircraft on decks or in hangars. Look for stray debris and unexpected rank or kill rewards.
3. Save partway through active unit and warhead production. Verify the next production finishes after the expected remaining time and subsequent cycles use the stock interval. Check objective progress, vehicle orders, gun reload and countermeasure counts across the same reload.
