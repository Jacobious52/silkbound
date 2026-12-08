# Silkbound 600 debug playtest

Use 0.3.3600 on every participating computer. In r2modman, create a separate profile, install the Silksong BepInEx pack, then import the 600 r2 ZIP as a local mod. For a manual install, use the Windows Steam package with the existing BepInEx setup. Keep the 505 installation or profile for regular sessions.

## Capture a multiplayer bug

Press **F9** once as the bug happens. The server asks every connected player to capture the same mark. Stay connected until chat reports that all reports have arrived. In the BossRule plugin folder open `marks/<mark-id>/shared/`. Each computer has its own `local.json` and a `peer-<session-player-id>.json` for each other participant. A disconnect during transfer can leave a partial set. Finished reports are immediately readable.

Compare the scene host with followers. For arena stalls, compare the active wave, its remaining enemy count, enemy positions and active FSM states. For input problems, compare control and transition flags. For repeating sounds, check the playing clips and loop flags. Reports include UTC, build, frame, live module revision, selected recent log events, and recently copied FSM actions. The wire report is capped at 75 KiB per player. A truncated report is marked. Local screenshots, the named player record, and raw BepInEx logs stay on the computer that captured them. Shared reports carry game object and clip names, positions, and temporary session player IDs.

## Try a fix during play

600 reads a local .NET Standard 2.1 assembly from `live/fix.module` beside BossRule.dll. Press **F8** after replacing it. Check the BepInEx log for `[LIVE]` and use F9 to record the loaded revision on each computer. Removing the file and pressing F8 restores the built-in implementation. Loading also runs at game startup.

The packaged `live/example.module` is an inactive compiled example implementing the 505 escape threshold. Copy it to `live/fix.module` and press F8 to exercise the loader. To change it, build SSMP in Release as described in the repository README, edit `LiveModule.Example/EscapePolicy.cs` and run `dotnet build LiveModule.Example -c Release`. Copy the resulting LiveModule.Example.dll under the name `fix.module`. Use a completed build and replace the target file in one operation where possible.

A module can supply one public `IArenaEscapePolicy`, class-level Harmony patches, or both. For Harmony patches reference the game's BepInEx HarmonyX assembly and target the game or mod method from a class marked with `[HarmonyPatch]`. The loader removes its own previous patch set when switching modules. Keep module changes in those patches or the policy so removal can reverse them. Existing coroutines, already-applied save changes, and ordinary plugin initialization can require a room reload or game restart. Mono retains loaded assembly images until exit.

Only install locally trusted modules. F9 sends diagnostic data. Installing a code change on another player's computer is a separate local action. For a host-only arena policy, load it on the scene host. For a change to both sides of simulation, install the same module on both computers.
