# Mission Save State

**Save a Nuclear Option mission and pick it up later, right where you left off.**

**[⬇ Download the latest release](https://github.com/deworadityapanji-ai/MissionSaveState/releases/latest)** · Beta · BepInEx 5 mod

Long mission and need to stop? Press a key, quit, and come back tomorrow with the battle exactly as it was: your plane's damage (yes, even that missing wing), the airbases you captured, the objectives you finished, the convoys still on the road and the jets parked on the carrier.

> **Experimental beta, made for single-player.** Keep a copy of saves you care about. If something goes wrong, please [open an issue](https://github.com/deworadityapanji-ai/MissionSaveState/issues). Co-op may come later.

## How it works

1. **Save:** press **F10** during a mission, or open the pause menu and choose **Save Mission**. You'll see "Mission saved" and hear a chime.
2. **Quick Load:** press **F9** or choose **Quick Load** in the pause menu to reload the newest save of the mission you're playing. Handy for practising a manoeuvre.
3. **Continue:** on the main menu, **Continue** jumps straight into your newest save.
4. **Load Save:** opens the new **Saves** tab, where you can pick any save.

## Install

Mission Save State 0.10.0 supports Nuclear Option 0.35 (Unity 6).

1. Install [BepInEx 5](https://github.com/BepInEx/BepInEx/releases) for Nuclear Option if you don't have it yet.
2. Close the game and extract the release ZIP into your Nuclear Option folder.
3. Start the game. **Continue** and **Load Save** now appear on the main menu.

To update, extract the new ZIP over the old one. Your saves are kept.

## Settings

Change these with the F1 menu (if you have [ConfigurationManager](https://github.com/BepInEx/BepInEx.ConfigurationManager)) or in `BepInEx/config/com.personal.missionsavestate.cfg`.

| Setting | Default | What it does |
|---|---|---|
| Save shortcut | F10 | The key that saves. |
| Quick load shortcut | F9 | Loads the newest save of the current mission. |
| Confirm quick load | Off | Press twice within three seconds to load. |
| Save on exit | Off | Saves automatically when you leave or restart a mission or close the game, unless the mission is already won or lost. |
| Play save sound | On | Plays a chime when a save finishes. |
| Max saves | 10 | Keeps your 10 newest saves and deletes older ones automatically. Set 0 to keep every save. |
| Continue button | On | Shows Continue on the main menu. |
| Load Save button | On | Shows Load Save on the main menu. |
| Save Mission button | On | Shows Save Mission in the pause menu. F10 still works. |
| Quick Load button | On | Shows Quick Load in the pause menu. F9 still works. |
| Restore camera view | On | Keeps your cockpit or third-person view when your saved aircraft spawns. |

Your saves are always available under **Missions > Saves**.

## What's saved

- ✅ Units and their damage, including broken-off wings and parts
- ✅ Airbases, objectives, destroyed buildings
- ✅ Your faction, rank, funds and ammo
- ✅ Parked and carrier aircraft, hangars, convoys and ships on their routes
- ✅ Your camera view (cockpit or third person)
- ✅ Your cockpit settings: gear, throttle, radar, selected weapon, targets and more
- ✅ The enemies your side has scouted
- ✅ Weather, clouds and wind
- ✅ Supply containers, including ones dropped during the mission
- ✅ Your credit for kills, repairs and refuelling by units you deployed
- ✅ How much cargo is left in a plane, and the vehicles you just dropped from it
- ✅ Loads hanging from a sling hook
- ✅ How AI aircraft were flying, and whether they were taking off or landing
- ✅ Reinforcement groups, whether they have arrived or are still on their way

**Known minor issues:** fires and smoke don't come back after loading, missiles in flight may disappear, and AI pilots pick a new target.

## Your saves

Saves are stored in `%USERPROFILE%\AppData\LocalLow\Shockfront\NuclearOption\MissionSaves\`, one folder per save. To delete or back up a save, close the game and delete or copy its folder.

## Report a bug

[Open an issue](https://github.com/deworadityapanji-ai/MissionSaveState/issues) and tell us what you did and what happened. Please attach these two files:

- `BepInEx/LogOutput.log` in your Nuclear Option folder
- `%USERPROFILE%\AppData\LocalLow\Shockfront\NuclearOption\Player.log`

If a save loads wrong, attaching that save's folder helps a lot.

## Thank you

A big thank you to **[RAGessler](https://github.com/RAGessler)**, who has reported bugs in detail and then sent the fixes too:

- [#3](https://github.com/deworadityapanji-ai/MissionSaveState/pull/3): cockpit settings and scouted enemies now come back after loading, and the HUD ammo counter is right.
- [#6](https://github.com/deworadityapanji-ai/MissionSaveState/pull/6): factories changed during a mission stay changed, and destroyed spotting targets no longer lose their objective's progress.

---

Modders and testers: see the [technical notes](https://github.com/deworadityapanji-ai/MissionSaveState/blob/main/docs/TECHNICAL.md) for how saving works, what isn't restored yet, and how to build. Licensed under [MIT](https://github.com/deworadityapanji-ai/MissionSaveState/blob/main/LICENSE).
