# Silkbound 602 debug playtest

Use 0.3.3602 on every participating computer. In r2modman, create a separate profile, install the Silksong BepInEx pack, then import the 602 r2 ZIP as a local mod. For a manual install, use the Windows Steam package with the existing BepInEx setup. Keep the 505 installation or profile for regular sessions.

## Capture a multiplayer bug

Press **F9** once as the bug happens. The server asks every connected player to capture the same mark. Stay connected until chat reports that all reports have arrived. In the BossRule plugin folder open `marks/<mark-id>/shared/`. Each computer has its own `local.json` and a `peer-<session-player-id>.json` for each other participant. A disconnect during transfer can leave a partial set. Finished reports are immediately readable.

Compare the scene host with followers. For arena stalls, compare the active wave, its remaining enemy count, enemy positions and active FSM states. For input problems, compare control and transition flags. For repeating sounds, check the playing clips and loop flags. Reports include UTC, build, frame, live module revision, selected recent log events, and recently copied FSM actions. The wire report is capped at 75 KiB per player. A truncated report is marked. Local screenshots, the named player record, and raw BepInEx logs stay on the computer that captured them. Shared reports carry game object and clip names, positions, and temporary session player IDs.

## Reload a multiplayer fix

Both players, including the host, start on 602 in their debug installation or r2modman profile. Start modded once after installing the base plugin. Subsequent module changes can take effect in the running session.

1. Both players press **F8** in a quiet room. The game checks the public 602 release on Jacobious52/silkbound and displays the patch number, description from the filename, and SHA-256 prefix. A player joining a vote looks up that exact revision.
2. Read the preview and press **F8 again** to approve within 45 seconds. Each machine verifies the download against GitHub's asset digest. The host votes through the same game client. Chat reports success after every player has applied the same revision. Wait for success on both screens before playing.
3. For a local development build, place trusted bytes in `BepInEx/config/SilkboundLive/fix.module` and use **Shift+F8** on each client. Removing that file and using Shift+F8 proposes the built-in implementation. In r2modman the path is inside the active profile.
4. A hash mismatch, failed apply, or timeout triggers recovery. Joining or leaving restores the built-in revision. Approved online patches live in memory for the session. A restart or rollback can be necessary for hooks that changed game state.

## Publish a live fix

Commit the module change on the debug branch. Run `tools/publish-live-602 0002-splinter-entrance` with a fresh four-digit number and short name. The script builds the committed LiveModule.Example source against the published 602 DLL, pushes a source tag to the fork, and attaches the module to the 602 prerelease. It requires Git, .NET SDK, gh, tar, and unzip. Once the asset appears, F8 finds it. Ordinary pushes and PRs are never installed by the game.

For automatic builds from tags, the optional workflow template is `tools/live-602.workflow.yml`. A repository maintainer with GitHub workflow permission can install it as `.github/workflows/live-602.yml`. Once enabled, push a tag such as `live-602-0002-splinter-entrance` instead of running the local publisher.

## Build another module

Build SSMP in Release as described in the repository README, edit `LiveModule.Example/EscapePolicy.cs`, then run `dotnet build LiveModule.Example -c Release`. The module can implement one public `IArenaEscapePolicy`, supply class-level Harmony patches, or do both. Reference the same BepInEx HarmonyX assembly as 602 for patch classes. Publish it with the release script or stage it locally with Shift+F8. The hash identifies the actual binary and travels with each F9 report.

The network carries revision hashes, local approvals and results. Each client retains its own staged bytes and previous module in memory. F8 approval applies to those specific bytes. Trust for published modules rests with the fork’s release publishers and GitHub’s HTTPS API. Only use modules from a developer you trust.

Live reload is intended for reversible gameplay hooks. Different machines can spend a few frames or network round trips on different revisions during apply or rollback. Patches that change the wire protocol, save schema, or plugin initialization require a full coordinated restart. Removing hooks cannot undo an already-written save or restart an existing coroutine. Mono retains loaded assemblies until exit.
