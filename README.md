# Sacred Gameserver

A reimplementation of the Sacred Gold (2004) gameserver: headless, cross-platform (Windows and Linux, no Wine)
and compatible with unmodified game clients.

The vanilla `gameserver.exe` is a Windows GUI application from 2006: it needs a desktop session, leaks memory
under Wine, has no supported way to run unattended and only partially works with the community lobby. This server
speaks the same protocol (TinCat over TCP, see [docs/protocol.md](docs/protocol.md)) from a single console process
that runs as a service.

## Status

Early. What works:

- TinCat transport, message packing (zlib and XOR-chained blocks) and checksums, byte-compatible with the original
- Joining: version check, data-file verification, session password, host selection and host transfer, player list
- Time sync, object ref and trigger allocation, chat (public, team, private, system), kicks
- LAN game list announcements on every network adapter
- `Gameserver.cfg` compatibility

Not yet:

- The server's own copy of the world. The original mirrors every object and sends players the objects of the
  sectors they enter; until that exists, game messages are relayed to all players, and someone joining a running
  session doesn't see the objects created before they arrived.
- Registering at a lobby server (Open Net / Closed Net)
- Trade validation and the original's cheat checks

## Building

Requires the .NET 9 SDK.

```sh
dotnet build -c Release
dotnet test
dotnet publish src/SacredGameserver -c Release -r linux-x64 --self-contained -o publish/linux-x64
```

## Running

```sh
sacred-gameserver --name="My session" --mode=campaign --level=bronze --max-players=8
```

It reads `Gameserver.cfg` from the working directory if there is one (`--config=<path>` for another), then
`SACREDGS_*` environment variables (`SACREDGS_TCP_PORT=2006`), then the command line. `--help` lists the options.

Players need TCP port 2006 open to the server. On a LAN the session shows up in the game's LAN list (UDP 2005).

Data files: players whose `Pak\*.pak` / `Bin\*.bin` differ from the session's are refused, as with the original.
With `--data-check=files --game-dir=<Sacred folder>` the reference is the server's copy of the game; by default
the first player to join sets it, so the server doesn't need the game installed.

The console accepts `status`, `kick <slot>`, `say <text>` and `quit`. SIGTERM and Ctrl+C shut down cleanly.

## Layout

| Path | Contents |
|---|---|
| `src/SacredGameserver.Protocol` | Wire formats: TinCat, packed blocks, game messages, LAN announcement |
| `src/SacredGameserver` | The server: networking, session, configuration |
| `tests/SacredGameserver.Tests` | Unit tests and loopback tests with a scripted client |
| `docs/protocol.md` | The protocol as far as it is reverse engineered, with addresses in the original |
