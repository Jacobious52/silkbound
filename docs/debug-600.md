# Silkbound 601 debug playtest

Use 0.3.3601 on every participating computer. In r2modman, create a separate profile, install the Silksong BepInEx pack, then import the 601 r2 ZIP as a local mod. For a manual install, use the Windows Steam package with the existing BepInEx setup. Keep the 505 installation or profile for regular sessions.

## Capture a multiplayer bug

Press **F9** once as the bug happens. The server asks every connected player to capture the same mark. Stay connected until chat reports that all reports have arrived. In the BossRule plugin folder open `marks/<mark-id>/shared/`. Each computer has its own `local.json` and a `peer-<session-player-id>.json` for each other participant. A disconnect during transfer can leave a partial set. Finished reports are immediately readable.

Compare the scene host with followers. For arena stalls, compare the active wave, its remaining enemy count, enemy positions and active FSM states. For input problems, compare control and transition flags. For repeating sounds, check the playing clips and loop flags. Reports include UTC, build, frame, live module revision, selected recent log events, and recently copied FSM actions. The wire report is capped at 75 KiB per player. A truncated report is marked. Local screenshots, the named player record, and raw BepInEx logs stay on the computer that captured them. Shared reports carry game object and clip names, positions, and temporary session player IDs.

## Reload a multiplayer fix

Both players, including the host, start on 601 in their debug installation or r2modman profile. Start modded once after installing the base plugin. Subsequent module changes can take effect in the running session.

1. Stage the same trusted module on every computer. The file is `BepInEx/config/SilkboundLive/fix.module`. On r2modman use **Settings → Browse profile folder** to reach the active profile. A patch-only local-mod ZIP places its payload under `config/SilkboundLive/fix.module`. To stage it while the manager or game is busy, copy that payload directly into the profile. The manual Steam installation uses the same path relative to the game directory.
2. Move to a quiet room and stop fighting. Any one player presses **F8** to propose their staged revision. Each other player presses **F8** on their own keyboard after staging. The host participates through their game client too. Chat shows a shortened SHA-256 digest. The comparison uses all 256 bits.
3. Wait until **every screen** reports `Succeeded` and the same revision before continuing. The server collects approval from the current roster, authorizes local activation, and then requires acknowledgements from everyone. If bytes differ, a player fails to apply, or an acknowledgement times out, check chat and the BepInEx log. Clients reconcile with the last committed module. Joining, leaving, and disconnecting reset the group to built-in, so new players can start with the same baseline.
4. To revert deliberately, remove the staged file on every PC and repeat F8. If rollback itself fails, restart the affected client before continuing. F9 still collects the active revision on every machine.

The first test patch is the compiled example, using the built-in escape threshold. The release includes it as `example-fix.module` for manual staging and as a patch-only r2 ZIP. If a manager preserves a previous config file during an upgrade, replace `fix.module` from the new ZIP and stage again.

## Build another module

Build SSMP in Release as described in the repository README, edit `LiveModule.Example/EscapePolicy.cs`, then run `dotnet build LiveModule.Example -c Release`. The module can implement one public `IArenaEscapePolicy`, supply class-level Harmony patches, or do both. Reference the same BepInEx HarmonyX assembly as 601 for patch classes. Ship the compiled assembly as `fix.module` by the same manual or profile workflow. The hash identifies the actual binary and travels with each F9 report.

The network carries revision hashes, local approvals and results. Each client retains its own staged bytes and previous module in memory. F8 approval applies to those specific bytes. Only use modules from a developer you trust.

Live reload is intended for reversible gameplay hooks. Different machines can spend a few frames or network round trips on different revisions during apply or rollback. Patches that change the wire protocol, save schema, or plugin initialization require a full coordinated restart. Removing hooks cannot undo an already-written save or restart an existing coroutine. Mono retains loaded assemblies until exit.
