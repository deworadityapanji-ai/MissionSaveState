# Mission Save State 0.6.3 Beta

Save and resume a running Nuclear Option mission. The mod supports **single-player and the multiplayer host**. Multiplayer clients cannot save or apply a snapshot.

**[Download the latest release](https://github.com/deworadityapanji-ai/MissionSaveState/releases/latest)** (BepInEx 5 plugin).

Press **F10** (or **Save Mission** in the pause menu) mid-mission, then come back later with **Continue** or **Load Save** on the main menu. The save keeps the battle as you left it: units and their damage, missing wings and other broken-off parts, airbases, objectives, destroyed buildings, ammo, funds, parked and carrier aircraft, convoys and ships on their routes, and hangars.

> **Experimental beta.** It is built for single-player. Keep backups of saves you care about, and please report problems on the [issues page](https://github.com/deworadityapanji-ai/MissionSaveState/issues) with the log files listed under *Report a bug*. Co-op support may come later.

### Known minor issues

- Fires and smoke on damaged units don't come back after loading.
- Missiles in flight at the moment of saving are not restored.
- AI pilots restart their current task after loading.

## Install

1. With Nuclear Option closed and BepInEx 5 installed, extract the release ZIP into the Nuclear Option folder. The DLL goes in `BepInEx/plugins/MissionSaveState/`. Replace the previous copy when upgrading.
2. Launch the game and check `BepInEx/LogOutput.log` for `Mission Save State 0.6.3 beta loaded.`

## Save and resume

1. Press **F10** in an ongoing mission or choose **Save Mission** from the pause menu. Wait for **Mission saved** before assuming the save is ready. A second press during a save or within two seconds of completion is ignored.
2. Choose **Load Save** on the main menu, or open **Missions → Saves** and pick a save. **Continue** starts the newest save directly if it supports single-player. If startup fails, a notification gives the reason and the Saves tab opens with the save selected when the native filter can list it. The multiplayer host can choose **Saves** in the lobby’s mission picker.
3. To back up a save, copy its whole folder from `%USERPROFILE%/AppData/LocalLow/Shockfront/NuclearOption/MissionSaves/`. Keep `savestate.json` beside the mission JSON. The game’s picker has no Delete action. To remove a save, close the game and remove that save’s folder.

The first launch with the mod moves eligible saves from the old User library to Saves. The game can also list played saves in Recent. User and All contain the regular mission library.

## Settings

Edit `BepInEx/config/com.personal.missionsavestate.cfg` under `[General]`, or use BepInEx ConfigurationManager if installed.

| Setting | Default | Effect |
|---|---|---|
| `SaveShortcut` | F10 | Saves the current mission. |
| `SaveOnExit` | Off | Saves before leaving an ongoing mission, restarting it, or closing the game. Wins and losses skip the exit save. |
| `PlaySaveSound` | On | Plays the game’s rank-up chime after a successful save. If the chime is unavailable, the radio notification plays. |
| `MaxSaves` | 0 | Keeps all saves at 0. Set 1–999 to delete the oldest saves after a successful save, including an exit autosave. |

`MaxSaves` only prunes recognized folders in `MissionSaves`. It uses the time recorded in the sidecar or the folder’s last write time for older saves. Pruning runs in the background. If the game closes before it finishes, the next launch resumes it while the limit is enabled.

## What comes back

Saves restore the live units, airbase ownership, objectives and destroyed buildings, supported ammo and damage including missing non-critical parts, faction and player progress, mission time, factory timers, surface orders, landed aircraft, and hangar occupancy. The most noticeable limits are AI aircraft tasks, queued hangar launches, and remote multiplayer player state. See the testing notes and full limits below.

## Report a bug

Include the Nuclear Option and mod versions, single-player or hosted mode, what you did, and what happened. Attach `BepInEx/LogOutput.log` from the game folder and `%USERPROFILE%/AppData/LocalLow/Shockfront/NuclearOption/Player.log`. For a restore issue, include the save folder if you can share it. **The 0.6.3 chime and save limit still need in-game verification.**

## Technical and testing notes

The plugin reads sidecar versions 1 to 5 from both Saves and the legacy User group. If a sidecar is missing, unsupported, or mismatched, the game uses its normal startup. The mission editor keeps its User library.

### Existing saves

After the main menu finishes loading, a one-time migration scans the default `Missions` folder. A folder qualifies if it contains `savestate.json` or ends in ` - save yyyy-MM-dd HHmm`, optionally followed by ` (n)`. It must also contain a mission JSON named after the folder. The plugin moves each qualifying folder intact. A collision adds ` (migrated 2)`, or the next available number, to the destination folder. If a move fails, the original remains in User and the migration retries on a later game launch. The log records each move or failure.

### Menu and migration checks

- Launch the game with a legacy save and a regular User mission. Look for `Migrated mission save '<name>' to '<path>'.` or `Could not migrate mission save '<name>':`. Check that the legacy save appears in Saves, and the regular mission is still in User and All.
- Save with **F10** and look for `Saved '<name>' to '<path>'.` with the path under `MissionSaves`. Return to the main menu. Use keyboard or controller navigation to reach **Load Save** and **Continue**.
- Choose **Load Save** and look for `Opened the Saves mission tab.` Choose **Continue** with two saves, including a vanilla Domination save as the newest. Check that it starts directly on the default map and logs `Continuing mission save '<name>'.` followed by the sidecar load lines below. With an unreadable or multiplayer-only newest save, check the failure notification and the Saves tab fallback.
- Save in flight, on the map, and from **Save Mission** while paused. Check the confirmation and sound, the two-second repeat guard, and that pause navigation and selection remain usable. The `Saved '<name>' to '<path>'.` line breaks out capture, serialization, and disk time. A client should lack the pause button and receive a host-only message on F10.
- With `SaveOnExit` on, check Quit to Menu, Restart, hosted End Game, and normal application close. Look for one `Exit autosave took` line per exit. Repeat after victory or defeat and check that no exit autosave is created. Check a write failure for `Save on exit failed:` and verify that exit still proceeds.
- With a backed-up save library, set `MaxSaves = 2` and write another save. Look for `Deleted old save '<name>' (MaxSaves = 2)`. Check that the new save remains in Saves and regular User missions are still present.

## What the export captures

The export captures live aircraft, ground vehicles, ships, grounded ejected pilots, and missiles in flight. It sets the local player's aircraft as player-controlled and captures aircraft fuel and weapon selections. It also captures current faction funds, warhead stockpiles, reserve settings, and the time of day.

The export updates the ownership of mission-listed airbases and creates overrides for built-in map airbases that lack a mission entry. Carrier and other attached airbases follow their unit's faction. The log counts updated entries and new overrides separately.

Captured units keep their existing unique names where available. Their names are removed from copied scripted spawn lists so the game starts them immediately. Previously spawned units that are now dead, destroyed, or otherwise omitted are removed from those lists too. Units still waiting for their original trigger keep their original entries and spawn instructions. The export log reports the number of names removed across all scripted spawn lists.

## Objective and building restoration

The sidecar records objective status, running progress, confirmed destroyed unit names, and destroyed or disabled buildings. The host restores buildings and starting units before it resumes objective checks. Completed objectives keep their status without replaying their outcomes. Running objectives resume with their saved progress, and future triggers remain available.

Destroy-unit objectives keep confirmed destroyed targets in their original slots, including targets whose objects are gone. The original completion rules still apply. An in-order objective resumes at the saved slot and evaluates later slots in sequence. A target whose destruction was never recorded can still produce the game's missing-reference warning.

Progress includes the native completion lists for destroy-unit, spot-unit, capture-airbase, reach-waypoint, and complete-other-objective tasks, plus reach-unit progress, wait timers, crash counts, successful-sortie score, and dialogue acknowledgement. The empty objective type stores status only. Disabled repairable buildings use the game's repair system from a newly initialized repair state. Exact building repair progress is outside this snapshot.

## Campaign restoration

- Aircraft and vehicle stock use the native mission faction supplies. The host also restores faction score, escalation, pending bonus income, the excess-funds threshold, runtime economy and deployment parameters, and weapon, airframe, join, and donation restrictions.
- The host restores the local player's faction even when the save has no player aircraft. The saved faction stays locked for that session. The host restores rank, score, progress toward the next rank, and allocation after native startup and faction join. The join preserves the saved faction balance. Saves without a faction, or whose faction is missing from the mission, use the game's faction selection.
- Mission time resumes from the saved elapsed time. Objective wait timers still use their own clocks. Unit and warhead factories resume from the saved scheduler deadline. The plugin also aligns the production display at load. The game does not update the warhead factory's display timestamp after each production.
- Named aircraft, vehicles, and ships resume supported weapon counts after each unit finishes initializing its weapons. This includes the host's aircraft if it spawns later. Guns restore loaded rounds, magazines, and the current reload countdown. Missile launchers restore ready rounds and the launch cell. Empty `MountedMissile` racks, including bombs using that component, are hidden and remain available for native rearming. Aircraft also restore flare and chaff counts and accrued sortie score.

## Unit restoration

- Surviving aircraft, ground vehicle, and ship parts restore HP through the game's part-damage callbacks. The plugin clamps HP above structural failure thresholds and suppresses fuel leaks, combat alerts, and AI hit reactions during application.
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

## Not restored yet

- Critical detachments, stand-alone wheel breaks that leave the attached part intact, fuel leaks and fires, existing ship flooding, wrecks, scenery destruction, and exact building repair progress.
- Player-owned airframe inventory, reserve requests, faction deployment and income scheduler phases, tracking, and warhead distribution among individual airbases.
- AI aircraft tasks, surface convoy/formation membership, and specialized task state such as repair assignments, wreck recovery, landing-craft docking, or the remaining duration of a timed hold.
- Durable effects of completed outcomes beyond the captured state.
- Cargo and troop counts, sling loads, special flare and smoke mounts, pod and jammer state, launcher rearm queues, rotary rack phase, and gun heat or firing cooldowns.
- Queued hangar launches whose aircraft had yet to spawn, and AI taxi tasks. An unfinished empty bay door cycle resumes while the bay is reserved.
- Pilot ownership or AI state beyond parking. Airborne and waterborne ejected pilots are omitted.
- Missile guidance source, remaining propellant, and exact velocity direction. A missile target is recorded by name when the target is also exported or retained as a live mission-listed static unit. The game resolves that name once at spawn, so a missile can still lose its target if the target spawns later, including the player aircraft.
- Multiplayer clients cannot export or apply the sidecar. A hosted export records the host's aircraft as the player aircraft. Remote clients may still see missing-target warnings or different objective progress for destroyed targets that only the host can resolve.

## Build and install

Build from the project root.

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/build.ps1
```

Run `scripts/install.ps1` to install the Release build into the game's BepInEx plugins folder. The script refuses to install while Nuclear Option is running.

Run `scripts/package.ps1` to build Release and generate `dist/MissionSaveState-0.6.3.zip`.
