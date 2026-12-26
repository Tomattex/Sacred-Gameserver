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
- Objects: the server keeps a copy of every object and writes it as the original does; players get the objects of
  the sectors they have loaded, not what others carry in their inventories; only an object's owner updates it; a
  leaving player's hero, worn and stored items and objects nobody else is near are destroyed, the rest go to the host
- Creatures' state: walking, stopping, turning, attacks, what they wear, riders and their mounts, mercenaries. Each type
  of message about an object in five recordings of real clients leaves the same copy as in the original
- Sectors: the sectors each player has loaded, their objects sent on entering, which player simulates each sector
- Relayed messages go to the players the original sends them to: by the sectors they have loaded, the objects they
  have, the creatures' positions; the requests the original answers itself (chests, owner changes, lock, pause,
  host handover, ignoring a player's chat) are answered here
- Parties: joining, invitations, leaving, the leader; party messages reach the members
- Trades between players, run by the server as the original does: requests, offers, whether they fit the
  partner's inventory, acceptance, the result
- Triggers: their state machine, and doors and chests switching theirs for the players far from them
- The world state a player entering the world gets, rebuilt from the uploads and the trigger messages since
- Kills and pickups: region kill counters, and the quests' lists of creatures to hunt and items to collect with
  their announcements; picking up an item makes it the picker's, a carried one is refused
- The original's cheat checks: the level requirement of the session's difficulty, heroes changing type,
  destroying a worn item; off with `--insecure`
- Registering at a lobby server (tested with the [Sacred Gold LobbyServer](https://github.com/kryotek777/Sacred-Gold-LobbyServer)):
  listing, player count, players joining and leaving, kicks and messages from the lobby
- LAN game list announcement
- `Gameserver.cfg` compatibility

Not yet:

- Part of the world state: the quest manager's 0x1CD

The joining sequence and a scripted two-player session (chat, refs, triggers, starting, entering the world,
leaving) are compared message by message against the original `gameserver.exe` (`VanillaTests`, see
[docs/protocol.md](docs/protocol.md)), and so is a recording of a real client loading the world (`--capture`,
replayed with `SACREDGS_REPLAY`); the rest of the tests use a scripted client. Two real clients (2.28) have played
in it together: chat, party, walking and portals, a trade, dropping and picking up, leaving and coming back, the
same creatures and items on both sides, killing monsters of their own and of each other, a player killer duel to the
death and the respawn, riding: mounting, through a portal, joining while the other rides, fighting on horseback, getting
off. In a campaign: the story and its quests for both, progress made by either, saving, loading
and coming back. In Closed Net, on a local copy of the Kryotek lobby: characters loaded and stored back with their
experience, gold, items and horse, also after a cut connection, a death and stopping the server.
Three at once: one joining late, a party, a trade while the third asks for one, hunting apart and meeting again,
the host dropping out. Four at once in a Closed Net campaign, the last joining late: the same quests for all, one
accepted by the late joiner, the host leaving and coming back, a trade, an item corrected by `--item-check=repair`.

## Building

Built packages are on the [releases page](https://github.com/Tomattex/Sacred-Gameserver/releases).

Requires the .NET 9 SDK.

```sh
dotnet build -c Release
dotnet test
deploy/package.sh linux-arm64    # or linux-x64: publish/sacred-gameserver-<rid>.tar.gz
```

`dotnet publish -r <rid>` makes one self-contained executable: the machine that runs it needs no .NET.

## Running as a service (Debian, Ubuntu, any systemd Linux)

```sh
scp publish/sacred-gameserver-linux-arm64.tar.gz server:
ssh server
tar xzf sacred-gameserver-linux-arm64.tar.gz
sudo sh sacred-gameserver/install.sh      # also updates an installed server
sudoedit /etc/sacred-gameserver/Gameserver.cfg
sudo systemctl start sacred-gameserver
journalctl -u sacred-gameserver -f
sudo sacred-gameserver ctl status         # kick <slot>, say <text>, save, quit
```

The executable goes to `/opt/sacred-gameserver`, the configuration to `/etc/sacred-gameserver/Gameserver.cfg`
(see [deploy/Gameserver.cfg](deploy/Gameserver.cfg)), state (character backups, captures) to
`/var/lib/sacred-gameserver`; it logs to the journal and runs as an unprivileged dynamic user. Open TCP 2006 in
the firewall and in the provider's network rules. Stopping the service tells the players, saves the Closed Net
characters to the lobby and logs out of it.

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

Heroes must match the level bracket of the session's difficulty (`Bin\Balance.bin` from `--game-dir`, or the
game's own 20/60/100/140/180), and the original's cheat checks apply; `--insecure` turns both off.

Items: with `--game-dir` the server works out from the game's item files what an item put into a bag or traded can
be. `--item-check=log` (default) writes the ones that can't be to the log, `repair` does what the original does:
values that are off are corrected, also in the player's game, and items that can't exist are refused. `off` skips it.
It needs `Pak\Weapon.pak`, `Items.pak`, `Items03.pak`, `Bin\wpmod.bin` and `Balance.bin`.

The console accepts `status`, `kick <slot>`, `say <text>`, `save` (Closed Net characters) and `quit`; with
`--control=<path>` a running server takes the same commands from `sacred-gameserver ctl --control=<path> <command>`.
SIGTERM, SIGHUP (a closed terminal, `tmux kill-session`) and Ctrl+C shut down cleanly.

To register at a lobby: `--internet --lobby-host=<host> --lobby-port=7066` (or `NETWORK_INTERNET : 1` and
`NETWORK_LOBBY` in `Gameserver.cfg`). The session is listed in the lobby's Open Net channel.

Closed Net: `--closed-net --lobby-channel=<n>` loads the players' characters from the lobby and stores them back
when they quit or leave and every 5 minutes; a copy of each one loaded and saved goes to `characters/`
(`--character-backups`). The Kryotek lobby numbers its channels from 0 on the wire: its `config.toml` channel `Id = n` is
`--lobby-channel=<n-1>`. Players need the server's game version, 2.28 unless `--client-version` says otherwise
(`SacredClosedNet.exe`, which the Kryotek lobby offers, is 2.25).

## Recording the original

`sacred-gameserver proxy` sits in front of another gameserver and writes every game message both ways, decoded,
to a JSON-lines file. Run the original `gameserver.exe` with `NETWORK_PORT_TCP : 2016`, then:

```sh
sacred-gameserver proxy --upstream=127.0.0.1:2016 --listen=2006 --capture=session.jsonl
```

The session appears in the LAN list a second time as `[capture] <name>`; players who join that one are recorded.
Recordings of real sessions are how the remaining message types get implemented.

## Layout

| Path | Contents |
|---|---|
| `src/SacredGameserver.Protocol` | Wire formats: TinCat, packed blocks, game messages, LAN announcement |
| `src/SacredGameserver` | The server: networking, session, configuration |
| `tests/SacredGameserver.Tests` | Unit tests and loopback tests with a scripted client |
| `docs/protocol.md` | The protocol as far as it is reverse engineered, with addresses in the original |
| `deploy/` | systemd unit, installer, example configuration, packaging script |

## License

[GNU Affero General Public License v3.0](LICENSE)
