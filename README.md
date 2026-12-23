<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/brand/sboxserverconsole-logo-dark.png">
    <img src="docs/brand/sboxserverconsole-logo-light.png" alt="SboxServerConsole" width="480">
  </picture>
</p>

# SboxServerConsole

[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](LICENSE)
[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4.svg)](https://dotnet.microsoft.com/)
[![Platform: Windows + Linux](https://img.shields.io/badge/Platform-Windows%20%7C%20Linux-blue.svg)](#install)
[![Source RCON](https://img.shields.io/badge/Source_RCON-Built--in-green.svg)](https://developer.valvesoftware.com/wiki/Source_RCON_Protocol)
[![s&box](https://img.shields.io/badge/s%26box-Dedicated_Server-darkred.svg)](https://store.steampowered.com/app/590830/)

The s&box dedicated server has no RCON and no web console. SboxServerConsole adds them, plus bans and a whitelist that kick on join, scheduled commands, crash restarts, an audit log and Discord alerts. It's one program that runs next to the server on Windows or Linux, and it changes nothing in s&box or your game.

_SboxServerConsole is a community project and is not affiliated with or endorsed by Facepunch Studios._

> [SurvivalServers.com](https://www.survivalservers.com/services/game_servers/sbox/?utm_source=github&utm_medium=readme&utm_campaign=sbox_server_console) runs s&box servers with SboxServerConsole installed.

---

## Table of contents

- [Features](#features)
- [Install](#install)
- [Usage](#usage)
- [Ports and security](#ports-and-security)
- [Trust and first run](#trust-and-first-run)
- [Getting help](#getting-help)
- [Contributing](#contributing)
- [License](#license)

---

## Features

### 🖥️ Live web console

Open the dashboard in a browser to watch the server's console live, type commands, kick or ban online players, and manage bans, the whitelist and scheduled commands. It also shows the server's memory, CPU and player count. It's built into the program and needs no internet access.

<p align="center">
  <img src="docs/screenshots/dashboard-1.4.1.png" alt="SboxServerConsole dashboard on a running s&amp;box server: the live console after the status command, the Players tab and the server, process and agent status" width="860">
</p>

### 🚫 Bans and whitelist

SboxServerConsole kicks a banned player the moment they connect. With players on the whitelist, only they can join. With an empty whitelist, anyone can. Adding the first player doesn't kick anyone already on the server, so kick them from the Players tab if they should go. Both lists are saved as JSON files and kept across restarts. A list file that can't be read is set aside, never overwritten.

Since s&box 26.12.15 the dedicated server keeps the `+maxplayers` limit itself. Older builds ignore it: set `max-players` instead, and a player who joins a full server is kicked with the message "Server is full."

<p align="center">
  <img src="docs/screenshots/bans-1.4.1.png" alt="The dashboard's Bans tab with two banned SteamIDs, their reasons and unban buttons" width="400">
  <img src="docs/screenshots/allows-1.4.1.png" alt="The dashboard's Whitelist tab, turned on, with two SteamIDs and their notes" width="400">
</p>

### ⏰ Scheduled commands

Run any console command on a timer (`@every 30m`) or on a cron schedule (`0 4 * * *`, in UTC). Jobs are saved to disk and keep running across restarts.

<p align="center">
  <img src="docs/screenshots/scheduler-1.4.1.png" alt="The dashboard's Scheduler tab with an every-30-minutes job and a nightly cron job, each with its next run" width="400">
</p>

### 📊 Server status

See the server's name, player count and player list, its memory and CPU time, and who joined with their SteamIDs. If the server reports players but SboxServerConsole hasn't seen anyone join, the console says so, because bans can't see joins then either.

<p align="center">
  <img src="docs/screenshots/status-1.4.1.png" alt="The dashboard's status lines: server name and player count from A2S, the process's memory and CPU time, and the agent's uptime" width="400">
</p>

### Also built in

- **Source RCON:** any Source RCON client, such as [mcrcon](https://github.com/Tiiffi/mcrcon) or [rcon-cli](https://github.com/itzg/rcon-cli), can run console commands and read the replies.
- **Crash restarts:** if the server crashes, SboxServerConsole starts it again after a short wait. If it crashes again after 5 restarts in 10 minutes, SboxServerConsole leaves it stopped and exits with code 4 so systemd or a Windows service can take over. Restarts you ask for don't count.
- **Audit log and Discord alerts:** every command, RCON login, ban change, scheduled run and restart you ask for is written to an audit log, with a new file every 10 MB. Add a Discord webhook (`discord-webhook`) to post joins and leaves, when SboxServerConsole starts or closes the server, and when it gives up on one that keeps crashing.
- **HTTP API:** everything the dashboard does is an HTTP call with JSON in and out, including a live console feed (Server-Sent Events) that picks up where it left off after a reconnect. It can also list and read the files in your logs folder (`logs-dir`). Reference: [`docs/api.md`](docs/api.md).

---

## Install

You need an s&box dedicated server. Already have one? Go to [Windows](#windows-x64) or [Linux](#linux-x64).

### s&box dedicated server

Install it with [SteamCMD](https://developer.valvesoftware.com/wiki/SteamCMD) (app `1892930`, no Steam login needed). The server also needs Steam's client files, which it doesn't come with. The commands below point it at the ones SteamCMD has.

**Windows**, in PowerShell, with SteamCMD in `C:\steamcmd`. Skip the two `reg` lines if you have the Steam app on the same PC.

```powershell
C:\steamcmd\steamcmd.exe +force_install_dir C:\sbox-server +login anonymous +app_update 1892930 validate +quit
reg add HKCU\SOFTWARE\Valve\Steam\ActiveProcess /v SteamClientDll64 /t REG_SZ /d C:\steamcmd\steamclient64.dll /f
reg add HKCU\SOFTWARE\Valve\Steam\ActiveProcess /v SteamClientDll /t REG_SZ /d C:\steamcmd\steamclient.dll /f
```

**Linux**, as a user of its own called `sbox`:

```bash
sudo useradd -m -U -s /bin/bash sbox
sudo install -d -o sbox -g sbox /opt/sbox-server
sudo -iu sbox
```

Then, as `sbox`, with SteamCMD in `~/steamcmd`:

```bash
~/steamcmd/steamcmd.sh +force_install_dir /opt/sbox-server +login anonymous +app_update 1892930 validate +quit
mkdir -p ~/.steam/sdk64
ln -sf ~/steamcmd/linux64/steamclient.so ~/.steam/sdk64/steamclient.so
```

Facepunch's [dedicated server guide](https://sbox.game/dev/doc/networking/dedicated-servers) has more on both.

### Windows (x64)

1. Download [`SboxServerConsole-win-x64.zip`](https://github.com/HumanGenome/SboxServerConsole/releases/latest/download/SboxServerConsole-win-x64.zip) and extract it into `C:\sbox-server`, next to `sbox-server.exe`.
2. In PowerShell, make your config file from the example and open it:

   ```powershell
   cd C:\sbox-server
   Copy-Item .\examples\config.example.json .\config.json
   notepad .\config.json
   ```

   Set a strong `rcon-password`, your server's name in `child-args` and, if your server is somewhere else, the paths. Write each `\` in a path twice, as the example does.
3. Run it. If Windows shows "Windows protected your PC", choose **More info**, then **Run anyway**.

   ```powershell
   Unblock-File .\SboxServerConsole.exe
   .\SboxServerConsole.exe --config-file .\config.json
   ```

4. Open `http://127.0.0.1:27019/` in a browser on the same computer and enter the RCON password. Loading the game can take a minute.

To start it with Windows, install it as a service. Press Ctrl+C in the window from step 3 first. Then search for PowerShell in the Start menu, right-click it, choose **Run as administrator** and run:

```powershell
cd C:\sbox-server
reg add HKU\S-1-5-18\SOFTWARE\Valve\Steam\ActiveProcess /v SteamClientDll64 /t REG_SZ /d C:\steamcmd\steamclient64.dll /f
reg add HKU\S-1-5-18\SOFTWARE\Valve\Steam\ActiveProcess /v SteamClientDll /t REG_SZ /d C:\steamcmd\steamclient.dll /f
powershell -ExecutionPolicy Bypass -File .\scripts\install-service.ps1 -ExePath .\SboxServerConsole.exe -ConfigPath .\config.json
Start-Service SboxServerConsole
```

The service runs as Windows' own LocalSystem account, and the `reg` lines give that account Steam's client files. The service has full rights on this PC, so let only administrators change `C:\sbox-server` and `C:\steamcmd`. To remove the service, run this in an administrator PowerShell: `cd C:\sbox-server` then `powershell -ExecutionPolicy Bypass -File .\scripts\uninstall-service.ps1`

### Linux (x64)

1. If you're still `sbox`, go back to your own account with `exit`. Then make the folders the example config writes to, for the user that runs the server (`sbox` here):

   ```bash
   sudo install -d -o sbox -g sbox /var/log/sboxconsole /var/lib/sboxconsole
   ```

2. As that user (`sudo -iu sbox`), unpack the release next to the server and make your config file:

   ```bash
   cd /opt/sbox-server
   curl -L -o sboxconsole.tar.gz https://github.com/HumanGenome/SboxServerConsole/releases/latest/download/SboxServerConsole-linux-x64.tar.gz
   tar -xzf sboxconsole.tar.gz
   cp examples/config.linux.example.json sboxconsole.json
   chmod 600 sboxconsole.json
   ```

3. Open `sboxconsole.json` in an editor. Set a strong `rcon-password`, your server's name in `child-args` and, if your server is somewhere else, the paths.
4. Run it:

   ```bash
   ./SboxServerConsole --config-file ./sboxconsole.json
   ```

To start it with the computer, use the example systemd unit. Press Ctrl+C first, go back to your own account with `exit`, then:

```bash
sudo cp /opt/sbox-server/examples/sboxserverconsole.service /etc/systemd/system/
sudo systemctl daemon-reload
sudo systemctl enable --now sboxserverconsole
```

The unit uses the `sbox` user and the folders above. If yours are different, edit `User=`, `Group=`, `ExecStart=`, `WorkingDirectory=` and `ReadWritePaths=` in it first.

### Join your server

When the game has loaded, the server's console shows `Server started!` and a SteamID. Players open the console in s&box and type `connect <SteamID>`, or `connect <SteamID> <password>` if you set one.

The SteamID is new at every start unless you set `+net_game_server_token` (below).

### Server options

The server's own command line goes in `child-args`:

| Option | What it sets |
|---|---|
| `+game <package> [map]` | The game to run, and the map |
| `+hostname "My Server"` | The server's name |
| `+port 27015` | Game port |
| `+net_query_port 27016` | A2S query port, which is `27016` if you leave it out |
| `+maxplayers 16` | Player limit (s&box 26.12.15 and later) |
| `+sv_password <password>` | Password protection (s&box 26.10.27 and later) |
| `+net_game_server_token <token>` | Keeps the same SteamID at every start. [Create a token](https://steamcommunity.com/dev/managegameservers) with app ID `590830` |

Double quotes group words, and in the JSON file each one is written `\"`. Every other character reaches the server as written. If you change `+port` or `+net_query_port`, change `child-port` and `query-port` in the config to match. `listen-port` (dashboard and API) and `rcon-port` can stay as they are.

### Settings

Every `--flag` also works as a key in the JSON config file, and flags on the command line win. Run `SboxServerConsole --help` for the full list. A setting it doesn't know, such as a misspelled key, gets a warning at startup.

### Updating

Stop SboxServerConsole, which stops the server too. Replace the program with the one from the [latest release](https://github.com/HumanGenome/SboxServerConsole/releases/latest), or run the SteamCMD line again to update s&box, and start it. Your config, bans, whitelist and scheduled jobs stay.

---

## Usage

- **Dashboard:** open `http://127.0.0.1:27019/` (the game port + 4) and enter the RCON password. Use `127.0.0.1`, not `localhost`. The dashboard answers only on the address it's set to.
- **RCON:** connect any Source RCON client to port `27020` (the game port + 5), for example `mcrcon -H 127.0.0.1 -P 27020 -p YourPassword "status"`.
- **Terminal:** when you start SboxServerConsole in a terminal, the same window shows the server's console and takes commands.
- **Scripts:** see [`examples/curl.sh`](examples/curl.sh) for curl examples and [`examples/python_client.py`](examples/python_client.py) for a small Python client.

To use the dashboard or RCON from another computer, see [Ports and security](#ports-and-security).

Run a command and get its output:

```bash
# Linux
curl -X POST "http://127.0.0.1:27019/execute?collect=1" \
  -H "X-RCON-Password: YourPassword" -d '{"cmd":"status"}'
```

```powershell
# Windows PowerShell
Invoke-RestMethod -Method Post "http://127.0.0.1:27019/execute?collect=1" `
  -Headers @{ "X-RCON-Password" = "YourPassword" } -Body '{"cmd":"status"}'
```

`POST /server/start`, `/server/stop` and `/server/restart` start and stop the game server while SboxServerConsole keeps running. On Windows, send them with `Content-Length: 0` or a `{}` body, or Windows answers `411 Length Required`. `POST /chat` sends a chat message with the server's `say` command. s&box builds before 26.11.24 have no `say` unless the game adds one, and the API answers `422` on those. Every call is in [`docs/api.md`](docs/api.md), with the [RCON details](docs/api.md#source-rcon) for tool writers.

---

## Ports and security

| Port (defaults for game port 27015) | Protocol | Used for |
|---|---|---|
| 27015 | UDP | Game traffic (`+port`). With the server's default `net_hide_address` on, players come in through Steam's relay by the server's SteamID and nothing listens on this port |
| 27016 | UDP | A2S query (`+net_query_port`, or 27016 when not set) |
| 27019 | TCP | HTTP API, dashboard and live console (game port + 4) |
| 27020 | TCP | Source RCON (game port + 5) |

- Both ports answer only on `127.0.0.1` by default, the computer the server runs on.
- From another computer, use an SSH tunnel. Run `ssh -L 27019:127.0.0.1:27019 you@your-server` there, leave it open, and open `http://127.0.0.1:27019/` in that computer's browser. For RCON, tunnel port `27020` the same way.
- To open a port to other computers instead, set its address to `0.0.0.0` and let it through your firewall. `bind` is for RCON, `http-bind` for the dashboard and HTTP API. Nothing is encrypted, the password included, so do this only on a network you trust.
- On Windows, opening the dashboard to other computers needs the service, or a console you started as administrator.
- On Linux, keep `http-bind` on `127.0.0.1`, and don't put a reverse proxy in front of it either. The dashboard there runs on .NET's `HttpListener`, and [Microsoft's page about it](https://learn.microsoft.com/en-us/dotnet/api/system.net.httplistener#remarks) says why.
- One password, `rcon-password`, protects the HTTP API and RCON. Without one, the API answers `503` and RCON stays off.
- After 10 wrong passwords in a minute, that address is locked out of both for 5 minutes. Local connections are never locked out, and everything that comes through a tunnel or a reverse proxy on the same computer counts as local.
- Commands with line breaks or control characters are refused, and the log browser never serves hidden files, dot-files or links, which keeps SboxServerConsole's own config and anything outside the logs folder out of reach.

Report security problems privately, as described in [SECURITY.md](.github/SECURITY.md).

---

## Trust and first run

The program isn't signed, so Windows may show "Windows protected your PC" the first time. To check a download, compare it with `SHA256SUMS` on the [release page](https://github.com/HumanGenome/SboxServerConsole/releases/latest): `Get-FileHash .\SboxServerConsole-win-x64.zip` in PowerShell, or `sha256sum SboxServerConsole-linux-x64.tar.gz` on Linux.

If your company only allows signed programs, build it yourself from a copy of this repository, with the .NET 10 SDK:

```bash
dotnet publish src/SboxServerConsole.csproj -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -o publish/win-x64
```

A build of your own won't match the release file byte for byte.

---

## Getting help

- **Bugs and feature requests:** [GitHub issues](https://github.com/HumanGenome/SboxServerConsole/issues). Include your SboxServerConsole version (it's printed when it starts), the server build (first line of `.version` in the server folder) and SboxServerConsole's console output.
- **Problems with the s&box server itself:** [Facepunch's issue tracker](https://github.com/Facepunch/sbox-public/issues).
- **A server you rent:** ask your host.

## Contributing

Pull requests are welcome. [CONTRIBUTING.md](CONTRIBUTING.md) has the build and test commands.

## License

MIT, see [LICENSE](LICENSE). The .NET runtime and Cronos are built into the program. Their license notices are in [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt), which both release archives carry.
