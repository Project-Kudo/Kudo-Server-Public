# Kudo-Server

The old game server of Project Kudo: a MelonLoader mod (`KudoServerLS1.dll`) that turns **a second copy of the July 31st 2020 Fall Guys client** into the game server.

The real dedicated server was never released, but the client build still contains most of the game: every level, the character code, the networking, and the server half of the level scripts. This mod switches all of that on in "server mode" and fills in what was missing:
- the round and show rules, with rounds picked the way the original show director did
- the server copies of the players
- bots for all 25 launch rounds
- the round "directors" that only existed in the server build

> **This is the final version.** Project Kudo has moved on to its own client and server, so this one isn't updated or supported any more. It's here for whoever wants to learn from it or build on it.

## Using it? Credit us

You're free to use, change and share this, also on your own server, as long as you **credit Project Kudo or ByZN with a link to https://github.com/Project-Kudo** somewhere your players can easily see it (your README, website, Discord, credits screen...), before you put it out. The exact terms are in [LICENSE](LICENSE).

## What's not in here

- **No game files.** You need your own copy of the July 31st 2020 build. Please don't ask us for it.
- **No client mod.** A normal client logs in and matchmakes through the original servers, so by itself it can't join this one. You need a client mod that points it here.
- **No backend.** The server runs without one, and can also report to one (see [Backend](#backend)).

## What you need

- Two copies of the July 31st 2020 build: one as the client, one as the server
- [MelonLoader](https://github.com/LavaGang/MelonLoader) 0.7.3 on both. Start each one once, so MelonLoader makes its `Il2CppAssemblies`
- The .NET SDK (6 or newer)

## Building

1. Copy `local.props.example` to `local.props` and put your two folders in it (`GameDir` = the client copy, `ServerDir` = the server copy).
2. Run:

```
dotnet build
```

This builds `bin\Debug\net6.0\KudoServerLS1.dll` and copies it into `<ServerDir>\Mods`.

## Running it

In the server copy (the exe has whatever name yours has):

```
FallGuys_client_game.exe -fgserver -fgport 15100 -fgdummies 40 -batchmode -nographics
```

- **No `-fgserver`:** the mod does nothing, so it's harmless in a normal client.
- **With `-fgserver`:** the game hosts on UDP `-fgport` (default 15099) through the game's own `FG_UnityInternetNetworkManager`, and waits for players.

**Flow of a show:**
1. The first player connects and the round opens.
2. Every expected player asks for their spawn, or 60 s pass (`-fgwait`).
3. The roster is made: real players plus bots up to 60, and every client gets every bean.
4. Everyone is ready, the countdown starts, then GO.
5. At the end of the round, the server sends results (every bean, split into several messages if needed) and ends the round for each player. After 16 s on the qualification screen (`-fgresultstime`), the qualified players reconnect for the next round. Eliminated players stay on their results screen, kept connected, until they leave.
6. The show ends after a final.

### Before you let strangers in

- **Admin commands:** with a backend, only accounts it gives the role `admin` can use them. **Without a backend there is no check:** anyone whose client sends admin commands can use them (`Kudo.MayAdmin` in `Backend/Kudo.cs`). Change that before you open a server without a backend.
- **Anti-cheat:** `Game/AntiCheat.cs` only catches the very obvious (flying, teleporting, extreme speed). Players' own games decide where they are, so don't count on it for more.

## Backend

Optional. Start the server with these and it talks to yours:

```
-kudobackend http://127.0.0.1:8081 -kudoserverid <id> -kudosecret <secret>
```

Every call is a `POST` to `<backend>/api/gs/<path>` with the header `x-kudo-secret: <secret>` and a JSON body that always has `serverId`:

| Path | When | Extra fields |
|---|---|---|
| `ready` | hosting has started | |
| `heartbeat` | every 15 s | `round` |
| `ticket` | a client connected | `ticket` |
| `refused` | the server turned a client away | `ticket`, `why` |
| `round` | a round is over | `round`, `roundNumber`, `results` (per account: `accountId`, `qualified`, `won`, `position`, `players`, `teamPosition`, `teamScore`, `tailPercent`) |
| `left` | a player left for good | `accountId` |
| `cheat` | the anti-cheat caught someone | `accountId`, `name`, `round`, `what`, `acted` |
| `done` | the show is over, or nobody came back for 90 s | |

Only the answer to `ticket` is used: `{ "ok": true, "accountId", "username", "role", "expected", "loadout", "emotes" }`. `expected` is how many real players to wait for, `loadout` and `emotes` are item ids by slot (see `Kudo.OnConnect`). Anything without `"ok": true` gets the client disconnected.

## If you write a client mod

A client mod has to get the game to connect here. On top of the game's own messages, the server sends a few extra ones, as `GMT_SERVER_DEBUG_INSTRUCTION` with an instruction number the game doesn't have (`ServerMode.SendModInstruction`), and a client mod should handle them:

| Number | Name | `iParam1` | `fParam1`, `fParam2` |
|---|---|---|---|
| 200 | `ModSetMass`: an object's weight changed | the object's net id | the mass |
| 201 | `ModHeld`: someone is holding a player, sent 10 times a second | the held player's net id | where the grabber is (x, z) |
| 202 | `ModTussle`: that hold ended in a shove | the player's net id | the direction (x, z) |
| 203 | `ModCarry`: something was picked up or dropped | the object's net id | the carrier's net id, 1 = picked up / 0 = dropped |
| 204 | `ModReleaseObject`: two games are simulating the same object | the object's net id | the net id of the player who keeps it (everyone else lets go) |

Players pick things up in their own game: the client puts the object's net id in its carry task (`Players.cs`, `CarrySync.cs`). Comments that mention files like `Carry.cs`, `LocalObjects.cs` or `ModChannel.cs` are about our own client mod, which isn't in this repository.

## Folder layout

All code is in one namespace, `KudoServer`. The SDK project compiles every `.cs` file under the folder, so files can be moved freely.

### `Core/`: hosting and "being the server"
| File | What it is |
|---|---|
| `Mod.cs` | MelonLoader entry point (`[MelonInfo]`). Reads the arguments (`Mod.ArgValue`), starts hosting, and pumps the network every frame. It keeps the headless instance running in the background at 60 fps. |
| `MessageHandler.cs` | `LoggingProcessor`: every message a client sends (connect, ping, motor tasks, spawn request, ready states...). Also the round opening, roster, spawning and start sequence for several players (`SpawnRoster`, `SendRosterTo`, `StartRound`), and disconnects. |
| `ServerMode.cs` | Makes the level scripts believe they run on a server (`GameStateView` says `IsGameServer`) and gives them the server actions they call. Spawns and possesses networked objects, relays their transforms, and sends events. Has `SendToAllExcept`, which gives **every client its own copy** of a message: a message queued on two connections is sent wiped to the second one. |
| `ServerRpc.cs` | Level-script RPCs (tiles shaking, cannons, Jump Showdown's platforms...) sent to the clients. |
| `ServerClock.cs` | Keeps the server's clock on real time during a round (missed physics steps are run after a hitch, not dropped). |
| `NoQuickEdit.cs` | Turns off the console's QuickEdit, so clicking on the window doesn't freeze the server. |
| `PrefabInfo.cs` | Finds the network prefabs (and the player prefab) by name hash. |

### `Backend/`: talking to the backend
| File | What it is |
|---|---|
| `Kudo.cs` | The HTTP calls to the backend (see [Backend](#backend)). |
| `Lobby.cs` | Several real players in one round: who's connected, who asked for a spawn, who's ready, how many to wait for. |
| `Lingering.cs` | Keeps connections alive (a harmless message every 3 s) whenever the server has nothing else to send them: eliminated players on their results screen, and everyone once a round is over. Without it they got "Connection to the server timed out". |

### `Game/`: rounds and shows
| File | What it is |
|---|---|
| `Show.cs` | The show: which rounds (picked like the original show director, or `-fground` / `-fgaionly`), round number, seed, timer, and **how many qualify** (`QualifyPercent`: races 67%, survival/logic 60%, team/hunt/final by their own rules). |
| `Round.cs` | One round's rules: players' states, finish zones and elimination volumes, qualifying and eliminating. Also the "QUALIFIED x/y" counter, when the round ends, results (sent in parts with the game's "more are coming" flag, so the qualification screen shows all 60), and the reconnect for the next round. |
| `Teams.cs` / `Tails.cs` | Team rounds (team counts and assignment, the losing team goes out) and Tail Tag / Royal Fumble / Jinxed tails. |
| `StartPositions.cs` | Loads each round's level and reads its start markers (and each team's). Spreads extra beans around them. |
| `LevelObjects.cs` | Networked level objects (Door Dash door rows, rotators...) sent to the clients in "possess" mode with their state. |
| `Directors.cs` | Round logic that only existed in the server build: Perfect Match's timeline (tiles flash, fruit on the screens, tiles drop). Also `LevelPrep`: the setup the server did before sending a level to the players, such as which rings Roll Out builds. |
| `Hoops.cs` / `Balls.cs` | Hoopsie Daisy's hoops; the Rock'n'Roll balls. |
| `SeeSaw.cs` / `WallGuysWalls.cs` | See Saw's planks (real players' weight on them, how stiff they are); Wall Guys' sinking walls. |
| `AntiCheat.cs` | The very obvious cheats only. `-fganticheat 0` turns it off, `-fganticheat log` only logs. |

### `Players/`
| File | What it is |
|---|---|
| `Players.cs` | The server copy of every bean. **Real players** are split in two: a *character copy* that runs the character code with their inputs (the pose the others see) and only touches the level, and a plain *pusher* capsule that follows their position and does the shoving (bots, eggs, balls). The character copy is steered right after the character code every physics step (`CopySteerPatch`), so it stays on the player. Their own movement samples go to the other players (`RelayToOthers`). **Bots**: run by the real character code (`StartSim`). Also grabs, carrying, turnstile pushing, and the anti-fling safety net (see below). |
| `CarrySync.cs` | Eggs, balls and other things players carry. |
| `BoxGrab.cs` | Players grabbing and climbing the blocks in Wall Guys. |

**Flinging:** with the character code and the follow code fighting over one body, a player's server copy got flung at up to 180,000 m/s and threw every bot it touched into the void. Now: the split above, every bean's bodies have their push-apart speed capped at 10 m/s (this Unity's default was unlimited), and anything moving over 100 m/s is stopped and put back (`[players] ... was flung`).

### `Bots/`: bot brains
The game's own bot AI needs navigation data this build doesn't have, so these are written for it. A bot "presses buttons" (motor tasks) like a player.

| File | What it is |
|---|---|
| `Bots.cs` | The common part: which round has a brain (`Brains`), steering, jumping, diving, getting unstuck, and the timing around GO. Block Party's brain is in here too. |
| `Race.cs` | Races (Hit Parade, Gate Crash, Slime Climb, The Whirlygig, Fruit Chute, See Saw, Fall Mountain): a map of each course made at load time, obstacles, and the route to the finish. |
| `RaceSpin.cs` | Dizzy Heights: the race brain plus turntables and balls. |
| `DoorDash.cs` | Door Dash: picking doors, learning which ones break. |
| `TipToe.cs` | Tip Toe. They know which tiles are fake, but play it like people anyway. |
| `PerfectMatch.cs` | Perfect Match: remembering tiles (with some deliberate mistakes), going to the right fruit. |
| `RollOut.cs` | Roll Out: staying on top of the turning rings, dodging or jumping what comes round. |
| `JumpClub.cs` | Jump Club and Jump Showdown. |
| `HexAGone.cs` | Hex-A-Gone: room on the tiles, cutting others off, saving tiles. |
| `TailTag.cs` | Tail Tag, Team Tail Tag, Royal Fumble and Jinxed, and the arena map Hoopsie Daisy uses too. |
| `HoopsBot.cs` | Hoopsie Daisy. |
| `FallBall.cs` | Fall Ball: attackers, defenders and a keeper. |
| `Hoarders.cs` | Hoarders: part of the team guards, the rest steals. |
| `RockNRoll.cs` | Rock'n'Roll: pushing the team's ball, and blocking other teams' at the end. |
| `EggScramble/` | Egg Scramble: the brain (`EggScramble.cs`), team tactics (`EggTactics.cs`), getting out of nests (`EggNav.cs`, `EggExits.cs`), avoiding the hammers (`EggHazards.cs`). |
| `BotGrab.cs` | Bots grabbing real players, and players' grabs on the server. |
| `BotNames.cs` | Their names. |

### `Tools/`
| File | What it is |
|---|---|
| `Admin.cs` | Admin commands sent from a client (`GMT_CLIENT_REQUEST_GENERIC`). See [the warning above](#before-you-let-strangers-in). |
| `Survey.cs` | `-fgsurvey`: loads every level as a server with no players, fakes a short round on each and logs what happens (a per-map to-do list). |
| `SyncDiag.cs` | `[sync]` / `[syncstamps]` lines: clocks and bot positions, to compare with a client's. `-fgsyncdiag 0` turns it off. |
| `ServerPerf.cs` | Where a server frame goes, only with more than 65 beans. |
| `AiLogs.cs` / `KeepLogs.cs` | Keeps a copy of the bots' logs and of the server's logs, so the next round doesn't overwrite them. |

## Arguments

| Argument | Default | Meaning |
|---|---|---|
| `-fgdummies <n>` | 0 | bots per round (capped so real players + bots ≤ the lobby size; 60 or more allows up to 200 beans) |
| `-fglobby <n>` | 60 | beans per round |
| `-fgaionly` | | shows use only rounds that have a bot brain |
| `-fground <id>` | | practice: always this round (add `-fgfinal` to play it as a one-round final) |
| `-fgrounds <n>` | 8 | a final by this round at the latest (shows are mostly 5 rounds) |
| `-fgqualifypct <n>` | by round type | one qualification percentage for every round |
| `-fgduration <s>` | per round | round length |
| `-fgwait <s>` | 60 | how long a round waits for slow players to spawn / get ready |
| `-fgplayers <n>` | 1 | real players to wait for when not run by the backend |
| `-fgresultstime <s>` | 16 | time from the end of a round to "reconnect for the next one" (the qualification screen is on for ~5 s less) |
| `-fganticheat 0`, `-fganticheat log` | on | the anti-cheat off, or only logging |
| `-fgrelay 0` | on | others see the server copy's movement instead of each player's own samples |
| `-fgmirror 0` | on | no character code on real players' server copies (no pusher either: the copy pushes by itself); others then see them without animations |
| `-fgofficialbots 0`, `-fgdummysim 0` | on | bot variants (testing) |
| `-fgteam <n>`, `-fgtail me\|none` | | testing: your team / who starts with a tail |
| `-fgnounspawn` | | keep finished and eliminated beans in the level |
| `-fgsurvey`, `-fgsurveyonly <list>`, `-fgsurveytime <s>` | | level survey (see Tools) |
| `-fghide` | | hide the server window |

There are a few more low-level switches for experiments (`-fghashmode`, `-fgplayerprefab`, `-fgnoproxies`, `-fgnoservermode`, `-fgnobootstrap`, `-fglocalballs`, `-fgteleportxform`, `-fgdummysync`, `-fgproxymass`, `-fgballteam`, `-fgrolloutthreshold`, `-fgearlygo`, `-fgscene`, `-fgsend`). Each is explained where it's read: search the code for its name.

## Logs

The server's `MelonLoader\Latest.log` (and older ones in `MelonLoader\Logs`, one per show) tags lines by topic:

| Tag | Topic |
|---|---|
| `[server]` | connections and messages |
| `[lobby]` | who's in the round, roster |
| `[round]`, `[show]` | qualifying, eliminations, results, show progress |
| `[kudo]` | backend calls |
| `[players]`, `[sim]`, `[push]` | server copies (and flings caught), movement sent to the clients, pushing |
| `[srv]` | spawns, RPCs, level objects |
| `[bots]`, `[race]`, `[pm]`, `[nav]`, `[climb]`, `[hazard]`, `[carry]` | bot brains |
| `[director]`, `[prep]`, `[tails]`, `[teams]`, `[hoops]` | round-specific logic |
| `[clock]`, `[sync]` | timing |

## Legal

Project Kudo is a fan project. It isn't affiliated with, endorsed by or connected to Mediatonic, Epic Games or Devolver Digital. Fall Guys and everything in it belongs to its owners. This repository only holds our own code, and none of the game's files.
