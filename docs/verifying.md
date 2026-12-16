# Verifying a release

Every release can be rebuilt from its tag, and you get the same `ValheimOne.dll`, byte for byte. The steps are for Linux.

## Build it yourself

You need `git`, `curl`, `unzip`, `jq` and [SteamCMD](https://developer.valvesoftware.com/wiki/SteamCMD). The build reads files from the Valheim dedicated server and the BepInEx pack, and looks for both in `~/valheim-modding`.

1. Get the source and the .NET SDK version it asks for.

   ```bash
   git clone https://github.com/HumanGenome/ValheimOne.git
   cd ValheimOne
   curl -sSL https://dot.net/v1/dotnet-install.sh | bash -s -- --version "$(jq -r .sdk.version global.json)" --install-dir "$HOME/.dotnet"
   export PATH="$HOME/.dotnet:$PATH" DOTNET_ROOT="$HOME/.dotnet"
   ```

2. Download the Valheim dedicated server. It needs no Steam account.

   ```bash
   steamcmd +force_install_dir "$HOME/valheim-modding/server" +login anonymous +app_update 896660 validate +quit
   ```

3. Make the copies of the game files the build uses.

   ```bash
   dotnet tool install --global BepInEx.AssemblyPublicizer.CLI --version 0.4.3
   mkdir -p "$HOME/valheim-modding/publicized"
   for f in assembly_valheim assembly_utils assembly_guiutils; do
     DOTNET_ROLL_FORWARD=LatestMajor "$HOME/.dotnet/tools/assembly-publicizer" \
       "$HOME/valheim-modding/server/valheim_server_Data/Managed/$f.dll" \
       --output "$HOME/valheim-modding/publicized/${f}_publicized.dll"
   done
   ```

4. Download the BepInEx pack.

   ```bash
   pack="$(sed -nE 's/^bepinex_pack_version="([^"]+)"/\1/p' tools/package-release.sh)"
   curl -fL -o bepinex-pack.zip "https://thunderstore.io/package/download/denikson/BepInExPack_Valheim/$pack/"
   unzip -q bepinex-pack.zip -d "$HOME/valheim-modding/bepinex"
   rm bepinex-pack.zip
   ```

5. Run `./build.sh`. The mod is at `src/ValheimOne/bin/Release/net472/ValheimOne.dll`.

## Check a release

Set `VERSION` to the release you want to check, and download its plugin-only ZIP from the [releases page](https://github.com/HumanGenome/ValheimOne/releases) into the `ValheimOne` folder.

```bash
VERSION=0.13.32
git checkout --detach "v$VERSION"
tools/verify-reproducible.sh --against "ValheimOne-$VERSION.zip"
```

The script builds the DLL from the tag and compares it with the DLL in the ZIP and with the hash recorded in `tools/release/provenance.tsv`. It ends with `REPRODUCIBLE` and the version when all three match, and with `NOT REPRODUCIBLE` when they don't.

An older release may not build on today's Valheim files. The Valheim build each release was made with is in the `valheim_buildid` column of `tools/release/provenance.tsv`.

## The Thunderstore package

The Thunderstore package is the same source built with `-p:ValheimOneHostingCredit=false`, which leaves out the link at the bottom of the map's sidebar. At the release tag, `tools/package-thunderstore.sh` rebuilds its DLL and archive and checks both against `tools/release/thunderstore-provenance.tsv`.
