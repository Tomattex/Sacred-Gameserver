# Sacred Gold network protocol

What this server implements, as reverse engineered from the vanilla `gameserver.exe` (PE timestamp `0x451BBDBF`,
image base `0x400000`) and `tincat2.dll` (timestamp `0x422E05A2`, build 28). Addresses refer to those files. All
integers are little-endian.

The join sequence below was checked against a running original: `tests/SacredGameserver.Tests/VanillaTests.cs`
sends it a first contact built by this code and records the answer (set `SACREDGS_VANILLA=<ip:port>` and
`SACREDGS_VANILLA_DIR=<its folder>`).

## Layers

```
TCP 2006
 └ TinCat message: 28-byte header + body
    └ CUSTOMDATA body: u16 module (9911), u16 type (0), packed block
       └ packed block: 10-byte size/checksum header + zlib or XOR-chained payload
          └ game messages, concatenated: 16-byte header + body
```

## TinCat

Ascaron's network library. Each player has one TCP connection; the server never initiates one.

Header (28 bytes):

| Offset | Type | Field |
|---|---|---|
| +0x00 | u32 | magic `0xDABAFBEF` |
| +0x04 | u32 | source id (`0xEFFFFFCC` for the server) |
| +0x08 | u32 | destination id (`0xEFFFFFEE` in a logon request) |
| +0x0C | u32 | type |
| +0x10 | u32 | 0 |
| +0x14 | i32 | body length |
| +0x18 | u32 | CRC-32 of the body: polynomial `0xEDB88320`, seed 0, no final XOR (`0x1000EA10`) |

Types: 1 TIMESYNC, 2 CUSTOMDATA, 3 LOGMEON, 4 LOGMEOFF, 5 LOGONACCEPTED, 6 LOGOFFACCEPTED, 11 STAYINGALIVE.

- Logon: the client sends LOGMEON with a 52-byte body `{u32 magic, u32 0xEFFFFFEE, char user[32] "user",
  char password[8] "passwor", u32 0}`; the server answers LOGONACCEPTED with the same layout carrying the id it
  assigns. From then on the client uses that id as its source.
- STAYINGALIVE from the server has a 2-byte body.
- Timing the gameserver configures (`0x4E8FAA`): logon within 10 s, an alive message every 30 s, a connection
  silent for 70 s is dead, TCP_NODELAY on.
- CUSTOMDATA body: `u16 module, u16 type, data`. The game uses module 9911 (`0x26B7`) with type 0; the lobby
  uses module 9910.

## Packed blocks

`CompressMessage` `0x491F80` / `UncompressMessage` `0x4921F0`.

| Offset | Field |
|---|---|
| +0..+5 | sizes, nibble-interleaved: the low nibbles of bytes 0..4 are the packed size (20 bits); the high nibbles of bytes 0..5 are bits 4..27 of the plain size and the low nibble of byte 5 its bits 0..3 |
| +6 | u32 checksum of the payload (below) |
| +10 | payload |

A packed size of 0 means the payload is the plain block XOR-chained: every dword is XORed with the previous
cipher dword plus `0xB5D6C7A3`, the first with the plain length; the last `length % 4` bytes are copied. Otherwise
the payload is a zlib stream. The original XOR-chains blocks under 0x50 bytes and compresses the rest (level 3).

Checksum (`0x491500`): `state = 0x6F60093A, key = 0x3EF05ADB, acc = 0`; for each byte `acc = acc << 8 | byte`
and every fourth byte `key ^= acc; state ^= key; key += 0x63FE53BA`; the result is `state ^ acc`. The same
function checksums data files and messages.

The server collects a player's outgoing messages in a buffer and sends it as one block when it would exceed
0xFFA0 bytes or at the end of a processing step (`0x4EAB70`, `0x4EAD70`).

## Game messages

Header (16 bytes, built by `0x4EA540`):

| Offset | Type | Field |
|---|---|---|
| +0x00 | u32 | bits 0..21 total length; bits 22..26 sender slot (client to server; must match the connection's slot); bits 27..31 origin (server to client: 1..16 the player a relayed message comes from, 0 for the server's own answers, `0x11` for some server broadcasts) |
| +0x04 | u32 | checksum of the whole message with +0x04 and +0x08 zeroed |
| +0x08 | u16 | sequence number, per connection and direction; stamped when the block is flushed, not covered by the checksum |
| +0x0A | u32 | `"LH20"` |
| +0x0E | u16 | type |

The receive path (`0x4EB0A0`) checks the packed block's checksum, splits the messages, checks sender bits,
sequence (a gap is only logged) and checksum, and queues them for the main loop (`0x4C3F20`). Its dispatcher
(byte table `0x4CC9C4`, jump table `0x4CC6E0`, index `type - 3`) has 183 handlers for types 3..0x1D5; every other
type falls into a handler that only logs the message.

### Joining

1. TinCat logon. The server gives the connection the lowest free slot (1..16); slot n owns hero object id n.
2. `0x010` FIRSTCONTACT, client to server, at least 0x3B6 bytes:

   | Offset | Field |
   |---|---|
   | +0x000 | i32 lobby id (-1 without lobby) |
   | +0x004 | u16 version check: `game * tincat - tincat * 10` (Gold 2.28: `2028 * 28 - 280 = 56504`; `SacredClosedNet.exe` is 2.25) |
   | +0x006 | u8, shown in the player list |
   | +0x007 | u8 hero class |
   | +0x008 | u8 data flow: 1 MODEM/ISDN, 2 LAN |
   | +0x009 | u8 nonzero: skip the level requirement |
   | +0x00E.. | u32 checksums of the data files, see below |
   | +0x08A | wchar[128] player name |
   | +0x18A | 556 bytes hero summary, starting with the hero's level (u32) |

   Data file checksums (`0x493EA0`) and their bit in the mismatch mask:
   `Pak\Creature.pak` +0x0E bit 0, `Pak\Weapon.pak` +0x12 bit 1, `Pak\Items.pak` +0x36 bit 2,
   `Pak\Items00..15.pak` +0x3A..+0x76 bits 3..18 (missing files count as `0xFFFFFFFF`), `Bin\Balance.bin` +0x16
   bit 19, `Bin\wpmod.bin` +0x1A bit 20, `Bin\World.bin` +0x1E bit 21, `Bin\World2.bin` +0x22 bit 22,
   `Bin\Wea.bin` +0x26 bit 23, unknown +0x2A bit 24 (taken from the first player). Each is the checksum function
   over the whole file, except: `wpmod.bin` covers its first `count * 224` bytes, `count` being its first u32;
   `Items13.pak` is always 0, because the presence check at the end of the table builder zeroes that entry.
3. Level requirement (`0x4EE080`), unless +0x009 is set: the hero's level must be at least 1 and inside the
   bracket of the session's difficulty. The bracket limits are loaded at run time and are not known yet; this
   server doesn't check them.
4. Refusal: `0x03F {u32 reason, u32 mismatch mask}` and the connection is closed. Reasons: 1 version, 2 the lobby
   id is already in the session, 3 level requirements, 6 data files.
5. Acceptance: `0x011 {u8 flags, u8 slot, u8 0, u8 0, u16 0}`. Flags: 0x01 host, 0x02 session starting, 0x04 the
   session is running (the host is in the world), 0x08 the lobby verified the player.
6. Without a session password the server sends the player list. With one, the client sends `0x012` (the password,
   UTF-16) and gets `0x014` (accepted, then the player list) or `0x013` (wrong; after 3 to 10 tries the player is
   kicked). A host of a session without password may set one with `0x012`.
7. Time sync: the server sends `0x043 {u32 0, u32 server time, u32 server time, u32 last round trip}`; a client's
   `0x043` is answered with `0x044 {its two dwords, u32 server time}`; the round trip is measured from `0x044`.
   The host also gets 3000 object refs (`0x153`) right away.

Recorded from the original for a first player (no password): `0x011`, `0x01B`, `0x043`, `0x153` (3000 refs), and
at some point `0x00B`.
8. When a player is accepted, every other player gets an empty `0x151` in the new player's name.
9. `0x016` (host) / `0x015` (player): started the game and loading the world (`0x4C9ABD`). The host's start sets
   the session flag 0x10000 (starting) and is passed on to the others; a player's is not.
10. The host enters the world with `0x018 {u32 sector count}`: the session is running (flag 0x80), every other
    player gets 1000 object refs, and everyone, the host included, gets an empty `0x018` in the host's name. A
    player entering a running session sends `0x017`; the original sends it the objects of every sector
    (`UpdateSector` `0x4CD040`) and then the `0x017` back.
11. A player leaving: the new host gets `0x00D`, the others `0x150 {u32 reason}` in the leaving player's name
    (9 connection lost, 8 kicked).

The chat, ref, trigger, start and enter steps above, with two players, are compared message by message against a
running original in `VanillaTests.ScenarioTranscriptsMatch`.

The original does not check message sizes: a `0x016` from a client whose origin field is 0 crashed it.

### Player list `0x01B`

17 records of 834 bytes (`0x4D3030`), sent to every player that passed the password whenever it changes. Record 0
is the session: +0x00 u32 the server's public IPv4, +0x16 wchar[128] session name. Records 1..16 are the slots:

| Offset | Field |
|---|---|
| +0x000 | u32 the player's IPv4 address, host byte order |
| +0x004 | u8 hero class (7, the Vampiress' bat form, is shown as 6) |
| +0x005 | u8 (first contact +0x006) |
| +0x006 | u8 in the world |
| +0x007 | u8 host |
| +0x00C | u32 data flow |
| +0x012 | i32 lobby id |
| +0x016 | wchar[128] name |
| +0x116 | 556 bytes hero summary |

### Host

The host simulates what nobody else owns. In a dedicated session the first player becomes host; when the host
leaves, the server picks the next player in the world (`TransferHost` `0x4CDC50`) and sends it `0x00D` (empty);
`0x00E` tells a former host it no longer is.

### Object refs and triggers

Object ids 1..16 are the heroes; the server hands out the rest (0x11..0x1FFFB) so clients can create objects
(`SendNewRefs` `0x4D6110`). Each ref remembers its owner slot.

- `0x153 {u32 count}`: the client asks for refs; answered with `0x153 {u32 refs[count]}`.
- `0x155 {u32 refs[]}`: the client already uses these (a savegame's objects).
- `0x154 {u32 lowest, u32 count}`: trigger ids; answered with `{u32 first, u32 count}`.

### Objects

Clients create and update the objects they own; the server keeps a copy of each (`0x4CE750`) and forwards the
messages to the players that know the object.

| Type | Message | Body |
|---|---|---|
| `0x16E` | create | u32 ref, u32 object type, object data |
| `0x16F` | create with position | u32 ref, u32 object type, i32 x, i32 y, u32 layer, u32 sector, object data |
| `0x16D` | create (variant) | as `0x16E` |
| `0x16C` | update | as `0x16E` |
| `0x169`, `0x16B` | update with position | as `0x16F` |
| `0x11A`, `0x11B`, `0x14B` | further updates | u32 ref, u32 object type, ... |
| `0x166`, `0x167` | destroy | u32 ref, ... |

An update for an object the server doesn't know is turned into the matching create ("Changed the
OBJECT_UPDATE/POS to CREATE/_POS"). For a player entering a sector the server serializes its own copy into
`0x16E` / `0x16F` (`0x4CD040`): with a position when the object has one.

### Chat

- `0x005` public, `0x004` team: `{u32 0, wchar text[]}`, 0x104 bytes; the speaker is the message's origin, origin
  0 is a system message. The original takes the speaker from the origin field the client sets (a client puts its
  own slot there); this server uses the connection's slot, so nobody can speak in another player's name.
- `0x003` private: `{u32 target, wchar text[]}`; the target is a slot, `0x11` the server, or above 16 a lobby id.

### Other messages

- `0x009 {u32 code}`: error answer, e.g. 0x64 for a kick request from a non-host.
- `0x00B`, 508 bytes: the world's calendar, `{u8 1, u8 0, u8 0, u8 1, u32 year, u16 month, u16 day, u16 hour,
  u16 minute, u16 second}`, the rest zero. Measured on the original: it starts at 08:00 of 14.02.1370 and runs 24
  times faster than real time. Sent unprompted from time to time.
- `0x00D` / `0x00E`: host change, see above.
- `0x035`, `0x036`: forwarded to the player whose lobby id is the first dword.
- `0x150 {u32 reason}`: a player left (origin: that player).
- `0x151`, empty: a player joined (origin: that player).
- `0x156` / `0x157 {u32 slot, u32 reason}`: the host kicks a player quietly / with a message.

### Broadcast modes

The original's broadcast (`0x4D3EA0`) selects recipients by mode: 1 everyone else, 2 players in the world,
3 / 4 players inside / outside the object's sector, 5 a team, 6 players that know the object (object +0x3A bit
mask), 7 players in the same sector, 8 sector and object both. This server relays to everyone in the session until
it keeps a copy of the world.

## LAN game list

Every two seconds and on changes, the gameserver broadcasts to UDP 2005 (`0x4E99A0`) a 0xAE-byte announcement
packed like `CompressMemory` (`0x4918B0`): a u32 with the plain size, bit 27 set for an XOR-chained payload,
otherwise zlib.

| Offset | Field |
|---|---|
| +0x00 | u16 version check |
| +0x02 | u16 TCP port |
| +0x04 | u32 IPv4 address, host byte order (sacred.exe connects there, not to the sender) |
| +0x08 | u32 session flags |
| +0x0C | u8 players |
| +0x0D | u8 maximum players |
| +0x0E | wchar[80] session name |

Session flags (network object +0x5848, also what the lobby lists): 0x1 dedicated, 0x2 password, 0x4 locked,
0x8 preconfigured, 0x10 campaign, 0x20 free game, 0x40 player killer, 0x80 running, 0x100 silver, 0x200 gold,
0x400 platinum, 0x800 niobium, 0x1000 clan, 0x2000 special, 0x4000 VIP, 0x8000 savegame, 0x10000 starting,
0x20000 invisible, 0x40000 underworld.

`Gameserver.cfg`: `NETWORK_PRECONFIG_MODE` 2 free game, 3 player killer, 4 campaign, 5 underworld campaign;
`NETWORK_PRECONFIG_LEVEL` 1 silver, 2 gold, 3 platinum, 4 niobium, otherwise bronze.

## Lobby

The gameserver connects to the lobby as a TinCat client with module 9910. Each lobby message carries a 14-byte
header after the CUSTOMDATA prefix (`0x48B800`): `u16 type, u32 key (from a per-type table, 0xDDCCBBxx),
u32 length (header included), u32 0x47`. The message types and layouts are those the
[Sacred Gold lobby server](https://github.com/kryotek777/Sacred-Gold-LobbyServer) implements.
