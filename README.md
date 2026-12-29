# Sprocket Together

Multiplayer mod for [Sprocket](https://store.steampowered.com/app/1674170/Sprocket/). Adds two entries to the main menu:

- **Multiplayer Battle** – fight each other with your own tanks, in two teams, on any of the six maps
- **Shared Editor** – build one tank together at the same time

Up to 8 players. Made for Sprocket 0.2.57.2.

![Main menu](docs/menu.jpg)

## Install

1. Download the ZIP from [Releases](../../releases).
2. In Steam, right-click Sprocket > Manage > Browse local files.
3. Extract everything into that folder, so that `winhttp.dll` and `BepInEx` are next to `Sprocket.exe`.
4. Start the game. The first start takes a few minutes and needs internet becouse its downloading dotnet and BepInEx.

Everyone needs the mod and the same game version. To remove it, delete `BepInEx`, `dotnet`, `winhttp.dll`,
`doorstop_config.ini` and `.doorstop_version`.

## Play

**With Steam:** open one of the two entries, click *Host*, then *Invite Steam friends*. The friend accepts in Steam or clicks
*Join* in the mod's window. Everyone needs Sprocket on their own Steam account, otherwise Steam refuses the invite.

**By address:** the host clicks *Host*, the others enter the host's address and click *Join*. In the same network that is the
address shown in the window. Over the internet, use a VPN such as Tailscale or Radmin VPN, or forward TCP port 27886.

In a battle everyone picks a tank and clicks *Ready*, then the host starts. Press Space afterwards to get back to the lobby.
In the shared editor you work on the host's tank, and everyone saves their own copy at the end.

## Known issues

- Steam invites are new and not yet confirmed to work between two different Steam accounts. Please open an issue if they
  fail, with the message from the mod's window and `BepInEx/LogOutput.log`. The log can contain player names, so have a look before you post it. This would help me allot!
- Other people's changes in the editor clear your undo history.
- There is no cheat protection. Each game decides about its own tank, so play with people you trust.
- A game update can break the mod.

## Build

You need the .NET 8 SDK or newer and a copy of the game with the release installed and started once, because BepInEx creates
the assemblies in `BepInEx/interop` on the first start.

Put `Steamworks.NET.dll` and `steam_api64.dll` from
[Steamworks.NET Standalone 2025.165.0](https://github.com/rlabrecque/Steamworks.NET/releases) into `lib/steam`, then:

```
dotnet build Mod -c Release -p:GameDir="D:\Games\Sprocket"
dotnet build LoaderFix -c Release -p:GameDir="D:\Games\Sprocket"
```

`SprocketTogether.dll` goes to `BepInEx/plugins/SprocketTogether` together with the two Steam files,
`SprocketTogether.LoaderFix.dll` to `BepInEx/patchers`.

The network and document code has tests that run without the game. They take one or more folders with `.blueprint` files:

```
dotnet run --project Tests -c Release -- "<game folder>\Sprocket_Data\StreamingAssets\Blueprints\Vehicles"
```

| Folder | |
| --- | --- |
| `Core` | sessions, messages and the shared tank document, no game code |
| `Mod` | the plugin: menu, window, battle, editor |
| `Steam` | lobbies, invites and Steam connections |
| `LoaderFix` | BepInEx patcher that stops a crash on Unity 6000.3 |

## Credits

The release contains [BepInEx 6](https://github.com/BepInEx/BepInEx) (LGPL-2.1), the .NET 6 runtime (MIT),
[Steamworks.NET](https://github.com/rlabrecque/Steamworks.NET) (MIT) and Valve's `steam_api64.dll`.

Unofficial fan project, not connected to the developer of Sprocket.
