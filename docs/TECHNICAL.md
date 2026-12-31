# Mission Save State: technical notes

Mission Save State 0.10.0 targets Nuclear Option 0.35 (Unity 6000.3.28f1) and BepInEx 5. See the [README](../README.md) for player instructions.

## Persistent host

Frame updates, hotkeys, save completion, pending restore checks, confirmation expiry, feedback overlays, and paused feedback audio run on the hidden `MissionSaveState.Host` object with `DontDestroyOnLoad`. This keeps the mod running if a scene load destroys BepInEx's manager object. The plugin retains its managed state, logger, config subscriptions, and application quit handler until actual application shutdown. Only the host drives Update and OnGUI. The existing main-menu update patch recreates a lost host.

Startup logs `Running from a persistent host object.` If the BepInEx component is destroyed, the log records `BepInEx manager object was destroyed; Mission Save State keeps running.`

## Save library

The first launch with the mod moves eligible saves from the old User library to Saves. The game can also list played saves in Recent. User and All contain the regular mission library.

Saves live in `%USERPROFILE%/AppData/LocalLow/Shockfront/NuclearOption/MissionSaves/`, one folder per save with the mission JSON and a `savestate.json` sidecar. `MaxSaves` only prunes recognized folders in `MissionSaves`. It uses the time recorded in the sidecar or the folder’s last write time for older saves. Pruning runs in the background. If the game closes before it finishes, the next launch resumes it while the limit is enabled.

## Sidecar versions

The plugin reads sidecar versions 1 to 5 from both Saves and the legacy User group. If a sidecar is missing, unsupported, or mismatched, the game uses its normal startup. The mission editor keeps its User library.

### Existing saves

After the main menu finishes loading, a one-time migration scans the default `Missions` folder. A folder qualifies if it contains `savestate.json` or ends in ` - save yyyy-MM-dd HHmm`, optionally followed by ` (n)`. It must also contain a mission JSON named after the folder. The plugin moves each qualifying folder intact. A collision adds ` (migrated 2)`, or the next available number, to the destination folder. If a move fails, the original remains in User and the migration retries on a later game launch. The log records each move or failure.

### Menu and migration checks

The `Main Menu` config section controls the Continue and Load Save shortcuts. Changes are applied on the next main-menu update. Test all four visibility combinations with a controller or keyboard and check that focus moves to a visible button when its current button is hidden.

The `Pause Menu` section controls the Save Mission and Quick Load buttons. Setting changes apply on the next pause-menu update, or when the menu opens. The shared button layout removes hidden buttons from navigation. Test all four combinations and verify F10 and F9 still work when both buttons are hidden.

### Quick Load

Quick Load uses the newest matching mission JSON by write time in the Saves group. It compares mission titles after stripping save timestamps, collision numbers, and migration suffixes. It applies the game's filename character rules and compares case-insensitively. Original missions and saves made from a reloaded save share the same base title. Missions with identical normalized titles share a save history.

F9 and the pause button share confirmation, availability checks, and the restart path. Quick Load uses the native restart eligibility rule, including hosted auto-start sessions. A win or loss still permits a reload. A pending save write or the save cooldown blocks it. The transition reads the chosen save before stopping the current mission and uses the same loading screen, shutdown sequence, and offline host startup as Restart Mission. The loaded Saves-group key is carried into normal sidecar restoration. SaveOnExit skips the transition.

- Create two saves for the current mission and a newer save for a different mission. Use **F9** and the pause button. Check that both select the newest save for the current mission. Repeat while playing from a migrated save and after victory or defeat.
- Enable `ConfirmQuickLoad` and rebind the shortcut. Verify the prompt shows the new shortcut, expires after three seconds, and can be confirmed with either the shortcut or the pause button.
- Press F9 during a save or its cooldown, with no matching save, and as a multiplayer client. Check the corresponding feedback. With an unreadable matching save, check that the active mission stays running.
- With `SaveOnExit` enabled, look for `Quick loading mission save '<name>'.` and `Found sidecar v5 for '<name>'.` on a v5 reload. Check that the transition does not create a new save.

### Camera view

The optional `cameraView` field records the vanilla cockpit, chase, or orbit view while following the player's own aircraft. It includes chase and orbit zoom and orbit pan and tilt. Continue and the Saves tab use the sidecar field. Quick Load uses the live view from the press that starts loading, including when confirmation is enabled. Older sidecars still load without a stored camera view.

The camera restore runs once, one frame after the saved local aircraft spawns and the game sets cockpit view. A camera change during that frame cancels the restore. Saves made with the map open or with an unsupported camera state omit the field. Third-party camera modes remain outside this feature. `General/RestoreCameraView` turns restoration off.

- Save in chase or orbit, switch views, then start the save via **Continue** and the **Saves** tab. Check for `Restored camera view '<state>'.` and verify the external view's zoom. For orbit, also verify pan and tilt.
- Quick-load the same save from a different view. Check that the live view wins. Repeat with no player aircraft in the save and with the camera setting off.

### Cockpit settings

The optional `cockpit` field records gear, throttle, the custom axis (nozzles), radar, flight assist, auto hover, linked guns, selected weapon and countermeasure, and the target list of the local player's aircraft, in the air and on the ground. It is applied once, a few frames after the saved player aircraft has its player pilot, because the game sets its own defaults until then. Weapons and countermeasures are selected by stepping, and targets through the HUD, so the displays follow.

- Save in flight with gear down, radar off, a missile selected, and two targets, then quick-load. Check that each comes back, and look for `Restored cockpit settings.`

### Known enemy units

The optional `tracking` field records, for each faction, the units it knows, with their last known position and the age of the sighting. Missiles are left out. After mission startup the host reports each unit to its faction through the game's own call, then puts back the saved position and age. Units a sensor has already found again keep the newer sighting.

- Scout a unit outside sensor range, save, and quick-load. Check that it is still on the map, and look for `Restored <count> units known to the factions.`

### World state and unit settings

The optional `world` field records weather, cloud height, wind, their targets and the timers of the game's random changes. It also holds the control value of contested airbases, unit group formations, and the time left on an End Game outcome that is counting down. The game captures airbases 100 times faster in the first ten seconds of a scene. The plugin turns that off when it loads a save with this field.

The optional `traits` field records, per unit, skill, bravery, extra capture strength and defense, unit group, and the faction of map buildings outside airbases. Both fields are applied once after mission startup.

- Save during bad weather with an airbase half captured, then quick-load. Check that both continue, and look for `Restored weather, <count> contested airbases and <count> pending mission ends.` and `Restored settings of <count> units.`

### Units deployed by the player

The game pays the player for what their deployed units do, but the mission file has no field for the player, so saved units spawn without one. The optional `owners` field records, per vehicle and container, what pays the host player: `vehicle` (repairs), `record` (kills and airbase captures, read from the unit's `PersistentUnit`), `rearm` and `refuel`. It is applied once, as soon as both the units and the player in the saved faction are there. Units deployed by other players in a hosted game are not recorded. Saves without this field load as before, and their units stay without an owner.

The game itself never pays for rearming from a dropped container, because `Rearmer.Awake` looks up the owner before the spawner sets it. The plugin leaves that alone.

- Deploy a launcher, a repair truck, and a fuel container, save, and quick-load. Check that their kills, repairs, and refuelling still add to your score, and look for `Restored the player as owner of <count>/<count> units.`

### State audit

`tests/StateAudit` is a separate test plugin that is never shipped. **F7** changes everything a mission outcome can change, and **F6** writes the simple fields of the level, factions, airbases, groups, and units to `BepInEx/audit_<n>.json`. To look for state that the save misses:

1. Press F7, wait for units to settle, press F6 twice, save, and quick-load.
2. Press F6 twice more and run `python tests/StateAudit/compare.py audit_1.json audit_2.json audit_3.json audit_4.json`.
3. Go through each reported field. Steady values that differ after the load are either rebuilt by the game or missing from the save.

Run it after each game update and whenever a new outcome type appears in `NuclearOption.SavedMission.Outcomes`.

### General save and resume checks

- Launch the game with a legacy save and a regular User mission. Look for `Migrated mission save '<name>' to '<path>'.` or `Could not migrate mission save '<name>':`. Check that the legacy save appears in Saves, and the regular mission is still in User and All.
- Save with **F10** and look for `Saved '<name>' to '<path>'.` with the path under `MissionSaves`. Return to the main menu. Use keyboard or controller navigation to reach **Load Save** and **Continue**.
- Choose **Load Save** and look for `Opened the Saves mission tab.` Choose **Continue** with two saves, including a vanilla Domination save as the newest. Check that it starts directly on the default map and logs `Continuing mission save '<name>'.` followed by the sidecar load lines below. With an unreadable or multiplayer-only newest save, check the failure notification and the Saves tab fallback.
- Save in flight, on the map, and from **Save Mission** while paused. Check the confirmation and sound, the two-second repeat guard, and that pause navigation and selection remain usable. The `Saved '<name>' to '<path>'.` line breaks out capture, serialization, and disk time. A client should lack the pause button and receive a host-only message on F10.
- With `SaveOnExit` on, check Quit to Menu, Restart, hosted End Game, and normal application close. Look for one `Exit autosave took` line per exit. Repeat after victory or defeat and check that no exit autosave is created. Check a write failure for `Save on exit failed:` and verify that exit still proceeds.
- With a backed-up save library, set `MaxSaves = 2` and write another save. Look for `Deleted old save '<name>' (MaxSaves = 2)`. Check that the new save remains in Saves and regular User missions are still present.

## What the export captures

The export captures live aircraft, ground vehicles, ships, supply containers, grounded ejected pilots, and missiles in flight. It sets the local player's aircraft as player-controlled and captures aircraft fuel and weapon selections. It also captures current faction funds, warhead stockpiles, reserve settings, and the time of day.

The export updates the ownership of mission-listed airbases and creates overrides for built-in map airbases that lack a mission entry. Carrier and other attached airbases follow their unit's faction. The log counts updated entries and new overrides separately.

Captured units keep their existing unique names where available. Their names are removed from copied scripted spawn lists so the game starts them immediately. Previously spawned units that are now dead, destroyed, or otherwise omitted are removed from those lists too. Units still waiting for their original trigger keep their original entries and spawn instructions. This covers units listed one by one and units spawned as a group. Units already in play lose their list of alternative spawn points, because the game would pick a random one again on load. The game holds back every unit of a group that a spawn outcome names, so units of such a group that are already in play keep their membership in the sidecar only. Destroyed scenery is left out of the export. The export log reports the number of names removed across all scripted spawn lists.

## Objective and building restoration

The sidecar records objective status, running progress, confirmed destroyed unit names, and destroyed or disabled buildings. The host restores buildings and starting units before it resumes objective checks. Completed objectives keep their status without replaying their outcomes. Running objectives resume with their saved progress, and future triggers remain available.

Destroy-unit and spot-unit objectives keep confirmed destroyed targets in their original slots, including targets whose objects are gone. The original completion rules still apply: a destroyed target counts for a destroy-unit objective, while a spot-unit objective only counts targets that were spotted before the save. An in-order objective resumes at the saved slot and evaluates later slots in sequence. A target whose destruction was never recorded can still produce the game's missing-reference warning.

Progress includes the native completion lists for destroy-unit, spot-unit, capture-airbase, reach-waypoint, and complete-other-objective tasks, plus reach-unit progress, wait timers, crash counts, successful-sortie score, and dialogue acknowledgement. The empty objective type stores status only. Disabled repairable buildings use the game's repair system from a newly initialized repair state. Exact building repair progress is outside this snapshot.

## Campaign restoration

- Aircraft and vehicle stock use the native mission faction supplies. The host also restores faction score, escalation, pending bonus income, the excess-funds threshold, runtime economy and deployment parameters, the vehicle reserve, the cargo supply rule, and weapon, airframe, join, and donation restrictions.
- The host restores the local player's faction even when the save has no player aircraft. The saved faction stays locked for that session. The host restores rank, score, progress toward the next rank, and allocation after native startup and faction join. The join preserves the saved faction balance. Saves without a faction, or whose faction is missing from the mission, use the game's faction selection.
- Mission time resumes from the saved elapsed time. Objective wait timers still use their own clocks. Unit and warhead factories get back the product and production interval they had when saved, including changes made by mission outcomes and factories that were switched off, and resume from the saved scheduler deadline. The plugin also aligns the production display at load. The game does not update the warhead factory's display timestamp after each production.
- Named aircraft, vehicles, and ships resume supported weapon counts after each unit finishes initializing its weapons. This includes the host's aircraft if it spawns later. Guns restore loaded rounds, magazines, and the current reload countdown. Missile launchers restore ready rounds and the launch cell. Empty `MountedMissile` racks, including bombs using that component, are hidden and remain available for native rearming. The station continues with the first missile that is left. Aircraft also restore flare and chaff counts and accrued sortie score.

## Unit restoration

- Surviving aircraft, ground vehicle, and ship parts restore HP through the game's part-damage callbacks. The plugin clamps HP above structural failure thresholds and suppresses fuel leaks, combat alerts, and AI hit reactions during application. The first damage stops the damage display from fading out the parts of a new aircraft, so the plugin hides the undamaged ones itself.
- Destroyed buildings are hidden at once when they are disabled again, or they would collapse on every load. The game's own repair shows them again.
- Aircraft in the air resume velocity, spin, engine speeds, propeller pitch, stick and flight computer state. AI aircraft also resume gear, throttle, nozzles, steering, and a takeoff or landing on the same runway and in the same landing phase (`flights` in `continuity`). Without this, an AI pilot has no destination until its first check, which the game takes for the middle of the map at sea level. Saves without the field get a point straight ahead.
- Detached non-critical assemblies on surviving units restore after attached-part HP. Native detachment updates the affected systems and includes child parts. Debris is hidden and inert, and the restore skips combat reactions and new fuel leaks or ship flooding. Critical structures such as cockpits and critical ship compartments are omitted.
- Landed aircraft restore pose, velocity, gear, brakes, ignition, and throttle. Player and AI controls resume normally from there. Moving-deck aircraft spawn in the carrier's frame with the carrier's velocity at the contact point. The game's wheel physics then handles contact. If the carrier cannot be matched, the aircraft uses ordinary mission placement and the plugin warns.
- Ground vehicles and ships resume active destinations, remaining scripted waypoints, and hold or anchor state. The game rebuilds their routes. Known target-dependent destinations are dropped with a warning if the target is unavailable.
- An aircraft still clearing its original hangar keeps the bay reserved at its saved pose. Land hangar doors stay open until the aircraft clears the native departure radius. Carrier bays that normally close the elevator doors after launching resume that sequence. Active door cycles in empty bays finish without replaying a queued launch. If the owner or bay cannot be matched, the aircraft uses its ordinary saved placement.

For a new v5 save and reload, look for these lines in `BepInEx/LogOutput.log`:

- `Wrote sidecar v5 for '<mission>':` includes counts for hangar links, empty hangar door cycles, and detached assemblies by root.
- `Found sidecar v5 for '<mission>'.`
- `Restored sidecar v5 for '<mission>':` reports the objective and building counts.
- `Restored sidecar v5 campaign for '<mission>':` reports the campaign counts.
- `Restored sidecar v5 unit state for '<mission>': <count> damaged units, <count> parked aircraft, <count> surface orders, <count> hangar links, <count> detached parts.` The detached count includes child parts restored by the game.
- `Restored sidecar v3 parked aircraft '<unit>'.` also appears for late aircraft and uses the existing v3 subsystem log label. Entries still waiting a minute after startup appear under `Sidecar v3 <section> still pending after 60 seconds:`.
- `Restored sidecar v5 ammo for '<unit>'.` appears once per unit. Pending ammo is listed under `Sidecar ammo still pending after 60 seconds`.
- To test faction restoration, save after losing your aircraft, reload, and look for `Restored sidecar v5 player faction '<faction>'`. Check that the map opens for that faction and allocation and faction funds match the save. If the ledger has to wait, look for `Sidecar player ledger awaiting the local player in saved faction`.
- To test hangars, save while your aircraft or an AI aircraft is inside or rolling out of a hangar. Reload and verify the aircraft keeps its position, the doors allow it to exit, and the bay refuses another spawn until the aircraft clears it and the door cycle finishes. Look for `Restored sidecar v5 hangar link for '<aircraft>' at '<bay>'.` Aircraft that arrive after startup are included in this per-aircraft log. A missing or disabled bay logs `Sidecar could not restore hangar '<bay>' for '<aircraft>':`.
- To test detachments, lose a wing or aileron while still able to fly, save, and reload. Check that the part stays missing, the aircraft handles like it did before the save, and startup shows no kill, crash, or ejection from restoration. Look for `Restored <count> detached parts on '<unit>'.` This line also covers aircraft that spawn after the startup summary.
- To test flights, save while AI aircraft are taking off, landing and turning, and quick-load. They must fly on without diving or tumbling. Look for `Resumed <task> of '<aircraft>'.`
- To test cargo, drop part of a cargo plane's load, save while the plane is still next to it, and quick-load. The dropped units must be outside, and only the rest aboard. The game turns a dropped vehicle's component off until the plane is clear of it, so the export must not take that for a wreck. Cargo still on the ramp counts as aboard. Drones carried in the hold are counted the same way. A unit saved under its cargo parachutes gets them back (`parachuting` in `traits`). Saves made before this load with a full hold, as before.
- To test sling loads, lift a vehicle or container with a sling hook, save in flight, and quick-load. The load must hang on the hook again. Look for `Restored sling load '<load>' on '<aircraft>'.` The optional `slings` field records, per aircraft, its load, the line length, and the load's place seen from the aircraft. The load is held still until its aircraft has spawned, then hooked on at the aircraft's speed, so a swing starts again from its saved angle. If the two cannot be matched within a minute, the load is let go and the plugin warns.

## Not restored yet

- Critical detachments, stand-alone wheel breaks that leave the attached part intact, fuel leaks and fires, existing ship flooding, wrecks, destruction of scenery and containers built into the map, partial damage to buildings, and exact building repair progress.
- Player-owned airframe inventory, reserve requests, faction deployment and income scheduler phases, and warhead distribution among individual airbases.
- AI aircraft targets, attack modes and tasks other than takeoff and landing, convoy membership, and specialized task state such as repair assignments, wreck recovery, landing-craft docking, or the remaining duration of a timed hold.
- Troop counts, a pilot being winched up, an empty hook that is let down, special flare and smoke mounts, pod and jammer state, launcher rearm queues, rotary rack phase, and gun heat or firing cooldowns.
- Queued hangar launches whose aircraft had yet to spawn, and AI taxi tasks. An unfinished empty bay door cycle resumes while the bay is reserved.
- Pilot ownership or AI state beyond parking. Airborne and waterborne ejected pilots are omitted.
- Missile guidance source, remaining propellant, and exact velocity direction. A missile target is recorded by name when the target is also exported or retained as a live mission-listed static unit. The game resolves that name once at spawn, so a missile can still lose its target if the target spawns later, including the player aircraft.
- Units deployed by remote players lose their owner. Damage dealt before the save does not count toward a later kill.
- Multiplayer clients cannot export or apply the sidecar. A hosted export records the host's aircraft as the player aircraft. Remote clients may still see missing-target warnings or different objective progress for destroyed targets that only the host can resolve.

## Build and install

Build from the project root.

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/build.ps1
```

Run `scripts/install.ps1` to install the Release build into the game's BepInEx plugins folder. The script refuses to install while Nuclear Option is running.

Run `scripts/package.ps1` to build Release and generate `dist/MissionSaveState-<version>.zip`.
