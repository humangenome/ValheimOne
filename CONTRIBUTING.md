# Contributing to ValheimOne

Bugs: [open an issue](https://github.com/HumanGenome/ValheimOne/issues/new/choose). For a large feature, open an issue first so we can agree on it before you build it.

## Build

[Build it yourself](docs/verifying.md#build-it-yourself) has every step. `./build.sh` refuses any .NET SDK other than the one in `global.json`. Keep the build free of warnings and errors.

## Code

1. Target the Valheim version named by `SupportedGameVersion` in `src/ValheimOne/Networking/VersionInfo.cs`, the BepInEx pack version in `tools/package-release.sh` and `net472`. Vanilla members whose shape differs between game builds go through `GameCompat` (newest shape first, older shape second) so one build runs on both.
2. Keep each feature behind `IFeatureModule`, and make its section `Enabled = false` by default. Only `[Server]`, `[ActivityLog]` and `[Network]` are on by default.
3. Declare typed keys and who the module runs for (server, synced or client) through `FeatureRegistry`.
4. Prefer small, stable Harmony hooks, handle missing game APIs, and log something a server owner can act on.
5. Update `README.md`, `docs/` and `CHANGELOG.md` when a setting or what players see changes.

`tools/timelapse-demo-seed.py` makes up timelapse frames for working on the timelapse screen. Use an empty test folder, and say in the caption of any picture that the data is made up.

## Before you patch a game method

Check that the method or field exists, and is visible at run time, in the original Valheim assembly and not only in the publicized copy. Use a public API where there is one, and cached reflection for private members. Prefer prefixes and postfixes: the player-cap rewrites in `ServerHostModule` and the send-queue read in `NetworkModule` are the only transpilers, and a new one needs its reason in the pull request. Install patches at startup and check `Enabled` at run time, so a synced setting can turn a feature on without a restart.

## No ValheimPlus code

ValheimOne is written from scratch. Don't copy, adapt or look at ValheimPlus source code while you work on it. You can match how a feature behaves from your own notes or from playing the game. Respect the license of every dependency.
