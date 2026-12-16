# API reference

For hosting panels, monitoring tools and scripts. The JSON API is on the live map's port (`8790` unless you changed it) and works when `[LiveMap]` is on. The [server list query](#a2s-query-responder) (A2S) has its own port and works without the map.

## GET /api/status

```bash
curl "http://your-server-ip:8790/api/status"
```

A shortened answer:

```json
{
  "serverName": "My server",
  "worldName": "MyWorld",
  "pluginVersion": "0.13.32",
  "day": 12,
  "uptimeSeconds": 13320,
  "timeOfDay": 0.42,
  "players": 3,
  "maxPlayers": 10,
  "view": "public",
  "console": false,
  "map": {
    "state": "ready",
    "progress": 1,
    "textureSize": 2048,
    "pixelSize": 12,
    "worldRadius": 10500,
    "fog": { "mode": "off", "revision": 0, "size": 512, "hide": false }
  }
}
```

| Field | Meaning |
|---|---|
| `serverName` / `worldName` | The server's name and the world's name. |
| `joinCode` | Current PlayFab crossplay join code. Admin view only; absent from shared/public responses and when no code is available. Treat this value as a server-access credential. |
| `seed` / `seedName` | The world seed: `seedName` is the text the world was created with (what a seed-map site asks for) and `seed` is the game's numeric hash of it (the same values the map writes to its cache `meta.json`). Admin view only, like `joinCode`: absent from shared and public responses, including the token-free `StatusPublic` answer, because a seed shows where every boss altar, dungeon and ore field is. |
| `day` | Current in-game day number. |
| `uptimeSeconds` | Seconds since the dedicated server process started. Available at every authorized view tier, including public status responses when `StatusPublic` permits them. |
| `timeOfDay` | 0..1 fraction of the current day. |
| `lastSavedUnixMs` | When the last world save that worked ended (the game's own "World save (5/5) done"); 0 before the first one. |
| `lastSaveFailedUnixMs` | When the last world save failed, 0 when none failed since the start. Admin view only. |
| `players` | Players online. The shared and public views count only players who share their position in the game, unless `RespectInGameVisibility = false`. |
| `maxPlayers` | The player limit in force: `[Server] MaxPlayers`, or Valheim's 10. |
| `pluginVersion` | The ValheimOne version the server is running. |
| `view` | `admin`, `shared`, or `public`: which view level answered the request. |
| `console` | `true` only for admin-token requests when the web console is enabled. |
| `map.state` / `map.progress` | World-render lifecycle for the map front-end. |
| `map.fog` | Fog available to this view: `mode` is `off`, `trails` or `explored`; `revision` advances as ground is revealed; `worldSpan` is its fixed world extent. `hide` selects an opaque cover, while `locked` requires it. Public opaque fog and enabled Shared fog are locked; Admin has an optional preview. `poiPolicy` reports the Shared point-of-interest allowlist. |

## Access rules

- `[LiveMap] StatusPublic = true` (default): `/api/status` answers **without a token** even when the map itself is token-locked (`AccessToken` set, `PublicView = false`). Tokenless callers get the public view. This is intended for hosting-panel status polls. Set it to `false` to require map access for status too.
- `/api/catalog` is always public because it contains static game data only. All remaining endpoints follow the normal map rules: `AccessToken` grants the admin view; `PublicView` controls whether tokenless visitors get the read-only public map.
- `[LiveMap] RelayKey`, when set, comes before every rule above: a request that is not from the server machine itself and does not carry the same value in an `X-Relay-Key` header gets `403 {"error":"forbidden"}`, on every route. It is for hosts that serve the map through their own web server.

## GET /api/catalog

`GET /api/catalog` returns the Codex, every item and recipe, to every view tier, including tokenless callers when `PublicView = false`. It contains no world, player, seed, position, or ZDO data. The server reuses `catalog.json` from the LiveMap sidecar directory when its game, mod, and schema versions match.

```json
{
  "version": { "game": "1.0.31", "mod": "0.13.32", "schema": 1 },
  "generatedUtc": "2026-12-01T12:00:00.000Z",
  "items": [
    {
      "token": "SwordIron",
      "name": "Iron sword",
      "description": "A survivor's friend.",
      "type": "OneHandedWeapon",
      "maxQuality": 4,
      "toolTier": 3,
      "weight": 0.8,
      "maxStackSize": 1,
      "teleportable": true,
      "damage": { "base": { "slash": 55 }, "perLevel": { "slash": 6 } },
      "recipes": [
        {
          "enabled": true,
          "amount": 1,
          "station": { "prefab": "forge", "name": "Forge" },
          "minStationLevel": 1,
          "ingredients": [
            { "prefab": "Iron", "name": "Iron", "amount": 20, "amountPerLevel": 10 }
          ]
        }
      ],
      "sources": [],
      "uses": [],
      "droppedBy": []
    }
  ]
}
```

Armor items add an `armor` base/per-level summary. Conversion outputs list `sources` and their inputs list matching `uses`; methods are `smelter`, `cooking`, or `fermenter`. Creature drops include the creature prefab, localized name, and 0..1 base `chance`. Responses send a strong content-hash `ETag` and `Cache-Control: public, max-age=86400`; a matching `If-None-Match` receives `304 Not Modified`.

## Admin API

These need the admin token: `?token=...` in the address or an `X-LiveMap-Token` header. Without it they answer `401`, also when `PublicView = true`. With an empty `AccessToken` nobody can use them.

| Endpoint | What it does |
|---|---|
| `POST /api/console/exec` | Runs a console command |
| `GET /api/console/log` | The server log, new lines only if you like |
| `GET /api/console/meta` | The commands the console may run |
| `POST /api/admin/kick` | Kicks a player |
| `POST /api/admin/ban`, `POST /api/admin/unban` | Bans or unbans a player |
| `GET /api/admin/banlist` | The ban list |
| `POST /api/admin/shutdown` | Schedules or cancels a shutdown |
| `POST /api/admin/chat` | Sends a server shout |
| `POST /api/admin/save` | Saves the world |
| `GET /api/stats` | The server's numbers now |
| `GET /api/stats/history` | The server's numbers for the last 24 hours |
| `POST` and `GET /api/stats/objects` | Counts the objects in the world |

The console, kick, ban, ban list and shutdown endpoints also need `ConsoleEnabled = true`, and answer `404` without it. Chat, save and the numbers don't.

Bodies are JSON, up to 8 KB, and need a `Content-Length` header. With `curl`, send an empty body as `-d ''`.

### Console

- `exec` takes `{"command":"vo players"}` and returns `{"ok":true,"output":[...]}`. A command that isn't in `ConsoleWhitelist` gets `403`, unless `AllowAllCommands = true`.
- `log` takes `?cursor=N&max=M` and returns `{"cursor":N,"lines":[...]}`. Pass the returned cursor back to get only new lines. The server keeps the last `ConsoleLogLines` lines (500 by default).
- Commands that need cheats, such as `sleep`, answer `not valid in the current context` until you run `devcommands`. Add `devcommands` to `ConsoleWhitelist` first.
- `say` isn't in the default list, because it does nothing on a dedicated server. Use `POST /api/admin/chat`.

### Kick, ban and unban

Send `{"player":"..."}` with a character name, IP address or user ID.

### Shutdown

Send `{"seconds":60,"message":"Maintenance"}`, with 5 to 3600 seconds. The server warns players, saves and shuts down. Send `{"action":"cancel"}` to stop it. The answer has the deadline and the message.

### Chat

Send `{"text":"..."}`, up to 256 characters. The limit is 5 messages every 10 seconds.

### Save

`POST /api/admin/save` runs the game's own save, so it works when another mod has broken the console. It answers at once with `{"ok":true,"alreadySaving":false}`.

Add `?wait=<seconds>` (1 to 120) to get the answer when the save has ended:

- Saved: `{"ok":true,"saved":true,"alreadySaving":false,"savedUnixMs":...,"durationMs":...}`
- Not saved: `{"ok":false,"saved":false,"error":"..."}`

| `error` | What happened |
|---|---|
| `save failed` | The save failed. `stage` is `write` when the game couldn't write the files and `exception` for anything else, and `message` says why. |
| `save not finished` | The save was still running when the wait ended. `waitedMs` says how long that was. |
| `the game skipped the save` | The game refused to save, for example when the world didn't load. Also without `wait`. |
| `world not loaded` | There is no world to save yet |
| `not enough disk space to save` | The disk is too full |

A save that was already running doesn't count. The answer is about the next one.

### Stats

`GET /api/stats` returns uptime, players, world objects (ZDOs), memory, frame times, the world's day and time, and a pending shutdown. `workingSetBytes` is the memory of the whole process.

`GET /api/stats/history` returns one sample a minute for the last 24 hours, across restarts. `?since=<unixMs>` returns only newer ones.

- `samples`: `unixMs` (the end of the minute), `frameAvgMs`, `frameMaxMs`, `frames`, `framesOver100Ms`, `zdoCount`, `monoHeapBytes`, `workingSetBytes`, `players` and `peers`.
- `runs`: one entry per server start, with `bootUnixMs`, `lastSampleUnixMs` and `stop`. `stop` is `clean`, `running`, or `none` when the server crashed or was killed.
- `intervalSeconds` (60), `retentionMinutes` (1440) and `bootUnixMs` for this run.

### Object count

`POST /api/stats/objects` starts a count and `GET` returns it. Counting takes at most 2 ms of each frame, so a big world takes longer but doesn't stutter. The shared and public views get `404`.

- `POST` answers `202` when a count starts or is running, `200` with `"cached":true` when the last one is under 5 minutes old, and `409` while the map is reading the world for something else. Try again a little later.
- `state` is `idle`, `scanning`, `ready` or `failed`, with `scanProgress` and `scanEtaSeconds` while it counts.
- `objects` is the total. `kinds` has the 20 most common kinds as `{prefab,count}`.
- `owners` has the 20 players who built the most as `{creatorId,name,objects}`. `name` is empty when the server can't tell who it is.

## Map data

| Endpoint | Who gets it | What it returns |
|---|---|---|
| `GET /api/players` | Everyone, with fewer fields on the public map | The players online |
| `GET /api/activity` | Admin, shared | What happened on the server |
| `GET /api/events` | Everyone | A live stream of changes |
| `GET /api/chat` | Admin, shared | The last 32 chat messages |
| `/api/webpins` | Admin, shared, public with `PublicWebPins = true` | Web pins |
| `GET /api/entities` | Admin, shared | Ships, carts, portals, tombstones, wards, beds and creatures. Needs `EntityLayer = true`. |
| `GET /api/leaderboard` | Admin, shared | Playtime, deaths and distance for up to 50 players |
| `GET /api/heatmap` | Admin, shared | Where players have been. `?window=24h` or `?window=7d`. |
| `GET /api/timelapse` | Admin, shared, public with `PublicTimelapse = true` | The list of timelapse frames |
| `GET /api/timelapse/frame` | Same as the list | One frame, `?t=<unix-ms>` |
| `GET /api/dungeons` | Admin, shared | The dungeon entrances found so far |
| `GET /api/dungeons/{id}` | Admin, shared | One dungeon's rooms and the players in it |

A view that can't have an endpoint gets `404`. Web pins answer `403` instead.

The map page uses a few more, such as `/api/pois`, `/api/regions`, `/api/pins`, `/api/trail` and `/tiles/`. They aren't described here.

### Players

`GET /api/players` returns `{"players":[...],"unixMs":...,"snapshotAgeMs":...}`. `"stale":true` is added when the newest data is older than three updates. The data is read every `PlayerUpdateSeconds`, or every 30 seconds while nobody is on.

| Field | Views | Meaning |
|---|---|---|
| `name` | All | Character name. Empty on the public map unless `PublicShowPlayerNames = true`. |
| `x`, `y`, `z` | All | Position in metres. `y` is the height. |
| `id` | Admin, shared | The player's game session. It changes each time their game starts. |
| `biome`, `speedMps`, `headingDeg` | Admin, shared | Where they are, how fast and which way they move |
| `facingDeg` | Admin, shared | Which way the body faces: 0 is +z, 90 is +x. Left out when the server doesn't know. |
| `sessionStartUnixMs`, `distanceTodayM` | Admin, shared | When they joined and how far they went today |
| `health`, `maxHealth`, `dead`, `pvp`, `inBed` | Admin, shared | The character's state |
| `inDungeon` | Admin, shared | `{id,label}` while inside a dungeon |
| `platformId` | Admin | The player's account as the ban list writes it, such as `Steam_<SteamID64>`. It stays the same when they rejoin. Empty when the connection gives none. |

While `RespectInGameVisibility = true`, the shared and public views list only players who share their position in the game.

### Activity

`GET /api/activity?cursor=N` returns `{enabled,bootUnixMs,cursor,events:[{id,unixMs,type,data}]}`, the newest 100 after `cursor`. Ids start again at every server start, so start over when `bootUnixMs` changes.

| `type` | When |
|---|---|
| `server.start`, `server.stop` | The server started or stopped |
| `player.join`, `player.leave`, `player.death` | A player joined, left or died |
| `raid.start`, `raid.end` | A raid started or ended: `{name,event}` |
| `boss.defeated` | A boss was killed: `{name,key,firstTime}`. Sent on every kill. |
| `world.save` | A save ended: `{durationMs}` |
| `world.save_failed` | A save failed: `{stage,message}` with the game's own message |
| `day.change` | A new day began |
| `admin.command`, `admin.action` | An admin ran a command or used an admin tool |

The shared view gets no `admin.` entries and no `steamId` on `player.join`.

### Live stream

`GET /api/events` is a Server-Sent Events stream. It sends `players`, `status` and map pings as they change, `webpins` with the new revision when a pin changes, `chat` and `activity` to the admin and shared views, and `log` to the admin view when the console is on. At most 6 admin, 3 shared and 2 public streams can be open. The next one gets `409`.

### Chat messages

`GET /api/chat` returns `{"chats":[...]}`, oldest first. Each message has `sequence`, `x`, `z`, `playerName`, `text`, `shout` and `unixMs`. Player chat is there only with `MirrorChat = true`. Server shouts always are.

### Web pins

`GET /api/webpins` returns `{revision,sharedEditing,pins:[...]}`. Each pin has `id`, `x`, `z`, `icon`, `label`, `checked`, `createdUnixMs`, `updatedUnixMs` and `own`. Only the admin view gets `author`.

Add a pin with `POST /api/webpins` and `{"x":0,"z":0,"icon":"...","label":"..."}`. Change or delete one with `PATCH` or `DELETE` on `/api/webpins/{id}`. The limit is 5 changes a second.

The admin view can change every pin. With `SharedPinEditing = true`, the shared view can add pins and change its own: send the same `X-Pin-Editor` header each time, a random key of 32 lowercase hex characters. `own` is `true` on the pins made with that key.

### Ships, carts and portals

`GET /api/entities` is refreshed every 30 seconds, and creatures every 10, while a map asks for it. Each kind has a limit between 150 and 500, and `truncated` is set when there are more.

The admin and shared views also get the running raid as `event` on `/api/status`: `{name,x,z,radius,elapsed,duration}`, or `null`. It doesn't need `EntityLayer`.

## A2S query responder

The standalone `[Query]` feature provides an A2S-compatible (Source Engine Query) UDP responder for server browsers, monitoring tools, and hosting-panel query infrastructure. It works when `[LiveMap]` is disabled and gives crossplay servers an A2S surface they do not have natively.

Enable it in `valheimone.cfg`:

```ini
[Query]
Enabled = true
QueryPort = 0
PublicPlayerNames = false
```

| Key | Default | Meaning |
|---|---|---|
| `Enabled` | `false` | Starts the standalone UDP responder. Changes hot-reload and start or stop the listener. |
| `QueryPort` | `0` | UDP listen port. `0` selects the game port plus 4; port changes hot-reload and restart the listener. |
| `PublicPlayerNames` | `false` | Returns real player names from A2S_PLAYER when enabled; otherwise returns generic `Player N` slots. |

A2S `max_players` reports the effective gameplay cap: `[Server] MaxPlayers` when set, otherwise Valheim's default of 10. (`[Query] MaxPlayers` is deprecated. A value still in the config file is reported only when `[Server] MaxPlayers` is unset.)

The automatic port is the Valheim game port plus 4. Vanilla non-crossplay Valheim already answers Steam queries on the game port plus 1, so the separate default avoids colliding with that listener. Open the selected port for inbound UDP traffic.

### Responses

- **A2S_INFO** reports the live server name; world name as the map; folder `valheim`; game `Valheim`; live peer count; configured maximum players; dedicated server type `d`; environment byte reporting the host OS (`l` Linux, `w` Windows); password flag; game version (for example, `1.0.31`); game port; keywords `valheimone,vo=<version>`; and 64-bit game ID `892970`.
- **A2S_PLAYER** reports connected player slots. With `PublicPlayerNames = false`, names are returned as generic `Player N` labels, matching the Live Map's privacy stance; set it to `true` to return live player names.

Both A2S_INFO and A2S_PLAYER use the standard S2C_CHALLENGE flow: the responder issues a challenge for the requesting client, the client repeats the request with that challenge, and the challenge expires after 30 seconds. Wrong challenges are re-challenged; malformed and oversized (over 1400 bytes) packets are dropped without throwing.

The responder uses one background thread and serves an immutable status snapshot refreshed on the main thread every 2 seconds, or every 30 while nobody is on. If the UDP port cannot be bound, it logs one warning and retries every 30 seconds. A socket that stops working while the server runs is let go and opened again the same way.

With `python-a2s`:

```bash
python -m pip install python-a2s
```

```python
import a2s
print(a2s.info(("your-server-ip", 2460)))  # game port 2456 plus 4
```

## World save summary

After every world save that works, a dedicated server writes `<world>.valheimone.json` in `worlds_local`, next to the world's `.db` (older worlds) or its folder (Valheim 1.0 worlds). It is written to `<world>.valheimone.json.tmp` and then renamed, so a copy of the folder never holds half a file. A failed save writes nothing.

```json
{"worldName":"Dedicated","seedName":"AbCdEfGhIj","day":412,"bossesDefeated":["defeated_eikthyr","defeated_gdking"],"playersSinceLastSave":["Astrid","Bjorn"],"savedUnixMs":1762300000000,"pluginVersion":"0.13.32","gameVersion":"1.0.31"}
```

| Field | Meaning |
|---|---|
| `worldName` / `seedName` | The world and the seed text it was made with. |
| `day` | The in-game day at the save. |
| `bossesDefeated` | The world's `defeated_*` global keys, sorted. |
| `playersSinceLastSave` | Every character name connected at any time since the previous save, sorted. Player-chosen text, escaped as JSON. |
| `savedUnixMs` | When the save ended. |
| `pluginVersion` / `gameVersion` | The ValheimOne version and the game version that wrote the save. |

## Shared point-of-interest groups

`SharedPoiGroups` accepts `all` (default), `none`, or these space-separated keys.
Unknown keys grant no additional group access. Shared viewers cannot override this setting
through URL parameters. Chat, stats, player positions and user-created pins are separate from
these point-of-interest layers. Fog hides unknown points even within an allowed group.

`spawn`, `boss`, `trader`, `dungeon_crypt`, `dungeon_sunkencrypt`, `dungeon_trollcave`, `dungeon_frostcave`, `dungeon_mine`, `dungeon_ashlands`, `dungeon_bearcave`, `dungeon_morkhalla`, `dungeon_windingtunnels`, `spawner_greydwarf`, `spawner_bonepile`, `spawner_draugrpile`, `spawner_firehole`, `spawner_charred`, `spawner_other`, `ore_copper`, `ore_tin`, `ore_iron`, `ore_silver`, `ore_obsidian`, `ore_meteorite`, `ore_leviathan`, `forage_berries`, `forage_thistle`, `forage_mushroom`, `forage_seeds`, `forage_crops`, `forage_dragonegg`, `forage_blackcore`, `structure_camp`, `structure_tarpit`, `structure_shipwreck`, `structure_ruins`, `structure_mistlands`, `structure_deepnorth`, `structure_forge`, `structure_runestone`, `bases`, `misc`, `ghosts`.

Admin map requests may use `fogpreview=1` on `/api/pois`, `/api/regions` and `/fog.png`
to render an exploration preview. This is an optional display choice, never an authentication
parameter. It cannot disable owner-enforced fog or permit a denied Shared group.
