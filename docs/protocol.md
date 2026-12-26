# Sacred Gold network protocol

What this server implements, as reverse engineered from the vanilla `gameserver.exe` (PE timestamp `0x451BBDBF`,
image base `0x400000`) and `tincat2.dll` (timestamp `0x422E05A2`, build 28). Addresses refer to those files. All
integers are little-endian.

The join sequence below was checked against a running original: `tests/SacredGameserver.Tests/VanillaTests.cs`
sends it a first contact built by this code and records the answer (set `SACREDGS_VANILLA=<ip:port>` and
`SACREDGS_VANILLA_DIR=<its folder>`). With `SACREDGS_REPLAY=<file>` it also plays back what a real client sent in
a `--capture` recording, to the original and to this server, and writes both answers next to the recording.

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
   | +0x000 | i32 lobby id (the Gold client sends 0 without a lobby) |
   | +0x004 | u16 version check: `game * tincat - tincat * 10` (Gold 2.28: `2028 * 28 - 280 = 56504`; `SacredClosedNet.exe` is 2.25: 56420) |
   | +0x006 | u8 the hero's save slot 1..8, its character block at the lobby; shown in the player list |
   | +0x007 | u8 hero class |
   | +0x008 | u8 data flow: 1 MODEM/ISDN, 2 LAN |
   | +0x009 | u8 nonzero: skip the level requirement |
   | +0x00E.. | u32 checksums of the data files, see below |
   | +0x08A | wchar[128] player name |
   | +0x18A | 556 bytes hero summary: +0x00 u32 level, +0x04 u32 class, +0x08 name, +0xF3 u8 hardcore, +0xF9 u8 deaths (capped at 255), ... |

   Data file checksums (`0x493EA0`) and their bit in the mismatch mask:
   `Pak\Creature.pak` +0x0E bit 0, `Pak\Weapon.pak` +0x12 bit 1, `Pak\Items.pak` +0x36 bit 2,
   `Pak\Items00..15.pak` +0x3A..+0x76 bits 3..18 (missing files count as `0xFFFFFFFF`), `Bin\Balance.bin` +0x16
   bit 19, `Bin\wpmod.bin` +0x1A bit 20, `Bin\World.bin` +0x1E bit 21, `Bin\World2.bin` +0x22 bit 22,
   `Bin\Wea.bin` +0x26 bit 23, unknown +0x2A bit 24 (taken from the first player). Each is the checksum function
   over the whole file, except: `wpmod.bin` covers its first `count * 224` bytes, `count` being its first u32;
   `Items13.pak` is always 0, because the presence check at the end of the table builder zeroes that entry.
3. Level requirement (`0x4EE080`), unless +0x009 is set: the hero's level must be inside the bracket of the
   session's difficulty, bounds included: bronze 1..B, silver A..C, gold B..D, platinum C..E, niobium D and up,
   A..E being the five u32 at `Bin\Balance.bin` +0x9B8 (20, 60, 100, 140, 180). Even with +0x009 set, a hardcore
   hero that died (summary +0xF3 and +0xF9) is refused.
4. Refusal: `0x03F {u32 reason, u32 mismatch mask}` and the connection is closed. Reasons: 1 version, 2 the lobby
   id is already in the session (checked only while the server is registered at a lobby), 3 level requirements,
   6 data files. The checks run in that order.
5. Acceptance: `0x011 {u8 flags, u8 slot, u8 0, u8 0, u16 0}`. Flags: 0x01 host, 0x02 session starting, 0x04 the
   session is running (the host is in the world), 0x08 the server is registered at a lobby.
6. Without a session password the server sends the player list. With one, the client sends `0x012` (the password,
   UTF-16) and gets `0x014` (accepted, then the player list) or `0x013` (wrong; after 3 to 10 tries the player is
   kicked). A host of a session without password may set one with `0x012`.
7. Time sync: the server sends `0x043 {u32 0, u32 server time, u32 server time, u32 last round trip}`; a client's
   `0x043` is answered with `0x044 {its two dwords, u32 server time}`; the round trip is measured from `0x044`.
   The host also gets 3000 object refs (`0x153`) right away.

Recorded from the original for a first player (no password): `0x011`, `0x01B`, `0x043`, `0x153` (3000 refs),
and `0x00B` somewhere among them: the network thread queues it (`0x4EC10E`) for the main loop.
8. When a player is accepted, every other player gets an empty `0x151` in the new player's name.
9. `0x016` (host) / `0x015` (player): started the game and loading the world (`0x4C9ABD`). The host's start sets
   the session flag 0x10000 (starting) and is passed on to the others; a player's is not.
10. While loading, the client sends `0x148` for the sectors around its hero (see Sectors) and stays in the loading
    screen until the server echoes it.
11. The host enters the world with `0x018 {u32 sector count}`: the session is running (flag 0x80), every other
    player gets 1000 object refs, and everyone, the host included, gets an empty `0x018` in the host's name. A
    player entering a running session sends `0x017`; the original sends it the objects of every sector
    (`UpdateSector` `0x4CD040`) and then the `0x017` back.
12. Once its hero is in the world the client sends `0x00F` (empty, `0x4CA1E1`): the server sets player +0x7A,
    which the player list shows, and sends the hero to the other players whose hero is in the world (`0x4CDA80`).
13. A player leaving (`0x4D6AC0`): the new host gets `0x00D` (see Host); a leaver in the world, with the host in the world,
    gives up its objects (TransferObjects `0x4CDE70`, all with origin 0, to the players that have each object but
    the leaver): its hero's equipment and the hero are destroyed; then, by ref, its items in an inventory and its
    objects bound to a sector nobody else has loaded (a creature's equipment first) are destroyed, the rest go to
    the host (`0x171`); then every player in the world gets the objects it lacks (`UpdateSector`). Then the others
    get `0x150 {u32 reason}` in the leaving player's name (9 connection lost, 8 kicked). A client leaves the game by sending `0x150 {u32 reason}`
    (`0x4CA4F9`; reason 7 is the cheat detection's, see Cheat checks): the server sets player +0x7D, does the
    above, sends the `0x150` to the leaver as well and then the player list if it changed (the leaver is still
    listed, but not in the world). The client shows "Disconnecting" until it gets its own `0x150`, then closes
    the connection; the server doesn't. `0x01C` is the same, except that the leaver is left out of the `0x150` and the server
    closes the connection.

The chat, ref, trigger, start and enter steps above, with two players, are compared message by message against a
running original in `VanillaTests.ScenarioTranscriptsMatch`.

The original does not check message sizes: a `0x016` from a client whose origin field is 0 crashed it.

### Player list `0x01B`

17 records of 834 bytes (`0x4D3030`), sent to every player that passed the password whenever it changes. Record 0
is the session: +0x00 u32 the server's public IPv4, +0x16 wchar[128] session name. Records 1..16 are the slots:

| Offset | Field |
|---|---|
| +0x000 | u32 the player's IPv4 address, host byte order |
| +0x004 | u8 hero class: the hero object's type, or without one the first contact's class (7, the Vampiress' bat form, is shown as 6) |
| +0x005 | u8 the hero's save slot (first contact +0x006) |
| +0x006 | u8 hero in the world (player +0x7A, set by `0x00F`) and not leaving (+0x7D) |
| +0x007 | u8 host |
| +0x00C | u32 data flow |
| +0x012 | i32 lobby id |
| +0x016 | wchar[128] name |
| +0x116 | 556 bytes hero summary |

### Host

The host simulates what nobody else owns. In a dedicated session the player in slot 1 becomes host on its first
contact, if there is no host and the session isn't running (`0x4EBBEF`): slots go by connection, so the first to
speak may not be host. It matters: a client runs the scripts that fill a new world only in slot 1 (sacred.exe
`0x4A5A20` and others). A host in slot 2 creates 155 objects instead of 1000, and no chests, quests or most
characters.

When the host leaves, the server picks the next player in the world (`TransferHost` `0x4CDC50`) and sends it `0x00D`
(empty); `0x00E` tells a former host it no longer is. With nobody in the world the session is over (`0x4D6B6C`): the
players in the room or loading are kicked with reason 0x10 (`0x157` to them, `0x150` to the others, the leaving host
included, all before the host's own `0x150`).

If a connection takes slot 1 and closes without a first contact, the original leaves the others in the room without
a host until someone takes the slot. This server kicks them with reason 0x10 as well, so that one of them can.

### Object refs and triggers

Object ids 1..16 are the heroes; the server hands out the rest (0x11..0x1FFFB) so clients can create objects
(`SendNewRefs` `0x4D6110`). Each ref remembers its owner slot.

- `0x153 {u32 count}`: the client asks for refs; answered with `0x153 {u32 refs[count]}`.
- `0x155 {u32 refs[]}`: the client already uses these (a savegame's objects).
- `0x154 {u32 lowest, u32 count}`: trigger ids; answered with `{u32 first, u32 count}`.

### Objects

Clients create and update the objects they own; the server keeps a copy of each (`0x4CE750`) and remembers
which players have it (object +0x3A, a bit per slot): the creator, and every player it is sent to.

| Type | Message | Body |
|---|---|---|
| `0x16E` | create | u32 ref, u32 object type, object data |
| `0x16F` | create with position | u32 ref, u32 object type, i32 x, i32 y, u32 layer, u32 sector, object data |
| `0x16D` | create (variant) | as `0x16E` |
| `0x16C` | update | as `0x16E` |
| `0x169`, `0x16B` | update with position | as `0x16F` |
| `0x11A`, `0x11B`, `0x14B` | further updates | u32 ref, u32 object type, ... |
| `0x166`, `0x167` | destroy | u32 ref, ... |
| `0x168` | the player dropped the object | u32 ref |

The object data starts with its own header: `u32 0xFEEDF00D, u32 ref, u32 type, u32 flags, u16 sector, i32 x,
i32 y, u8 layer`, so it carries the position also in the variants without one. Flags (object +0x14): 0x2 ethereal
(not in the world, e.g. carried), 0x10 destroyed.

An update for an object the server doesn't know is turned into the matching create ("Changed the
OBJECT_UPDATE/POS to CREATE/_POS"). What happens next (`0x4C4D07`):

- `0x16E`, `0x16F`: a create of an object that exists with the same type is dropped; one of another type replaces
  it. `UpdateSector` (`0x4CD040`) then serializes the server's copy, with origin 0, as `0x16F`, or `0x16E` when its
  position is 0, for the players in the world that don't have it: those with its sector loaded (all, for a carried
  object), its owner, and everyone if it has flag 0x800 or none of 0x90000000. An item in a hero's inventory goes
  only to that hero's player, one in the second inventory to its owner, a hero to nobody before its `0x00F`.
  `UpdateSector` also runs for every object when a player enters the world (`0x017`), after each `0x148` and when
  someone leaves; a creature walking into a loaded sector is sent by the next of these.
- `0x169`, `0x16B`, `0x16C` from a player that doesn't own the object (`0x4CE91D`) are refused, unless it is a
  creature other than a hero: the sender gets `0x167 {ref}` and the server's copy anew.
- `0x16C`, `0x169`, `0x11A`, `0x11B`: broadcast mode 6, the players that have the object.
- `0x16D`, `0x16B`, `0x14B`: only the server's copy changes.

`0x168` (`0x4C4FE6`), sent for instance for the monsters of a sector the client unloaded: the player no longer
has the object. If it owned it, a carried (ethereal) object is destroyed; any other goes (`0x171`, not to the
sender) to the lowest slot that has the object's sector loaded, the sender too, for an object that belongs to its
sector (flag 0x10000000, monsters a sector spawned), or to the first other player in the world; with nobody to
take it the server destroys it with its equipment, and a player entering the sector later doesn't get it.

Destroying (`0x4CE3B0`): `0x166 {u32 ref}` for a hero (creature kind 1, types 1..9) or when asked, else `0x167`,
with origin 0, to the players that have the object but its owner (an object without owner: to nobody); then the
copy is gone and the ref free. A creature's equipment (19 slots, the 19th the mount) goes first, slot by slot,
the mount only if it is carried and no horse (kind 4: types 201, 261, 550..558), after its own equipment.
`0x166` / `0x167 {u32 ref}` from a client (`0x4C4D86`): destroying an item a hero wears kicks that hero's player
(reason 14) instead; the sender no longer has the object, and unless it owns it that is all; the owner destroys
it, `0x166` forcing that type. A missing object's ref, if the sender's, is free again. A creature's equipment is
the 19 refs in its data at +125, after the creature's own header `0xC0DEF00D` at +121, taken in every full read
(all creates and updates but `0x16D`; `0x436828`), and what `0x11E` / `0x11D {u32 creature, u32 slot, u32 item}`
change since. Which inventory holds an item comes from `0x13F` / `0x13E {u32 item, u32 cell, u32 inventory}`
(1..16 a hero's, 0x11 the second; put in, it is carried).

Mercenaries: `0x12F {u32 master, u32 creature, u32 active}` (`0x4C5B1A`) has a hero hire a creature (the hero's
list +0x39C, the creature's master +0x251, +0x1F4 = +0x1F4 & 0xEFF62000 | 0x100, +0x1F0 3 if it was 6); if another hero had it, that hero's player first gets `0x12E {u32 old
master, u32 creature}` with origin 0. `0x12E {u32 master, u32 creature}` lets it go: the last of the list takes its
place, its master is -1, and where it is becomes its home (+0x2B9) if that is over 600 away. The original also works out
a hired creature's sheet for the hero's level (`0x4413D0`), not done here: its player sends it. Both are passed on even when
either isn't a creature, which changes nothing. A hero destroyed or leaving hands its list on (ProcessMercList
`0x4D3AA0`): to the first other member of its party, else the nearest other hero whose player has it in the world.
An active mercenary goes to that hero, told with `0x12F {u32 hero, u32 creature, u32 1}`, origin 0, to the players
that have that hero but the old one's; an inactive one is destroyed; with no hero to take them they stay,
masterless. In the original, destroying an inactive one shifts the list under its loop, so the mercenary after it
is skipped; this server hands every one on.

The server's copy is a real object, serialized by its own code (cObject `0x417A90`, cObject3D `0x418E30`, items
`0x41E170`, creatures `0x436534`). This server keeps the data of the last create or update and applies what the
original's reader and later messages change; what a joining player gets is byte-identical. The original simulates
nothing: the update function of all its object classes is empty (slot 1 of the vtables, `0x4181F0`, `0x41A810`,
`0x4338F0`), and with eight creatures on a path and an item in the air none of 847 objects changed in 37 s without
messages (1016 in a campaign), but for the heroes' 0x80000 below. Offsets in the data:

- +12 flags: 0x4001230 are the server's own (never taken from a client), 0x10000 is never sent; 0x400000 is set on
  reading an object that isn't ethereal; a `0x16F` clears 0x2. An item in an equipment slot has 0x1400 and not
  0x800200 (`0x43A980`), whether `0x11E` put it there or a create or update of its creature lists it (`0x43AD00`);
  `0x11D` clears them. An update first takes 0x1000 off what the creature wore before (`0x43AD60`). 0x80: a creature
  with something in slot 18.
- +31 trigger table entry, 0 after `0x11D`; +36 the owner, taken from creates only (0: the sender).
- cObject3D from +41 (`0xF00DFACE`): +65 facing, set to (1, 0, 0) by `0x11E`; +101 and +103, u16 set by `0x173` and
  `0x175 {u32 ref, u32}`; +105 gets bit 4 on reading, loses it in an equipment slot, and gets 0x10 with a `0x11E` to a
  creature with 0x104 at +205.
- Items: +121 `0xBAADC0DE`, u16 n, n + 1 records of 130 bytes, u32 the inventory that holds the item (1..16 a
  hero's, 0x11 the second; larger ones count as 0; the server always sends 0), `0xBAADC0DE`.
- Creatures: +121 `0xC0DEF00D`, +125 equipment, +201 71 bytes of fields (creature +0x1F0..+0x2CC), +272 0xAD bytes of
  movement (+0x2ED; +400 and +404, the length of the path), +445 the sheet (heroes: `0xDEADBEEF`), the mercenaries
  (+0x39C: u16 n, n times {u32 creature, u32, u8 active}), and in the last 10 bytes the rider or the mount (+0x570). The
  server keeps its own bits 0x44000000 at +205, 0xE2009C at +217 and 0x2BF7 at +250.
- The server's own at +217: 0x10, set by `0x120 {u32 creature, ...}` (`0x43319B`), cleared by `0x121` (`0x4331C9`),
  `0x165` and hiring; 0x8, a mount with a rider; 0x20000, set by `0x178 {u32 creature, u32, u32}` (`0x4329A0`), which also
  writes the two at +229 and +241, sets 0x40000 and ends the path.
- +217 bit 0x8000 follows the flags in `0x119 {u32 creature, u32 flags}` and `0x17F` (below).
- `0x176 {u32 ref, u32 flags}` (`0x4C547F`): of the flags, 0x2 takes the object out of the world, and 0x10000000 binds it
  to its sector. A player that loads the sector later doesn't get one taken out.
- `0x113 {u32 creature, u32 other}` (`0x4568C0`): +229 the other, no master, +205 without 4. The original may also turn
  the creature to the other, by chance.
- `0x183 {u32 creature, u32 size, data[size], ...}` (`0x432E9D`): with 1 at +0x20 of the data and negative coordinates at
  +8 and +0xC, the creature is put in the world at their absolute values, in sector 0; 0x10 at +217 goes.
- A hero's bit 0x80000 at +217 (creature +0x200): the server sets it when the player enters the world (`0x4C9FC0`)
  and clears it in its copy once 10 s have passed (`0x4CBDC1`, internal `0x103`, run with each LAN announcement),
  telling nobody. Real clients send it set all the time and never clear it.
- `0x11A {u32 ref, u32 type, u32 0xC0DEF00D, ...}` carries the 71 bytes, `0x11B` a hero's sheet, `0x11C {u32 ref, u32
  quest, u32 flags}` the quest it belongs to at +221 (creature +0x245) and the flags, `0x161` / `0x163` the movement,
  and of the flags at +217 only 0x800 (`0x436E1E`). A `0x161`'s path starts where the server's copy still is.
- `0x162 {u32 creature, i32 x, i32 y, u32 layer, u32 sector, f32 degrees, u32}`: it stops there, turned that way, its path
  ended. `0x165` and `0x179 {..., f32 degrees}` place and turn it like a landed item (flag 0x200).
- Fights change the server's copy too: `0x17B` / `0x17C {u32 creature, i32 x, i32 y, u32 layer, u32 sector, u32, f32, f32
  degrees, ...}` (an attack) moves it there, turns it, ends its path (+404) and puts it back in the world, `0x128 {u32 creature, u32 health}` sets the health (+457) if it is below
  the maximum (+453), `0x127 {u32 creature, u32 experience}` adds to the experience (+473), `0x17D` sets +105 bit 2
  and the health to 0. The damage, `0x17A`, changes nothing.

Riding: `0x160 {u32 rider, u32 mount}` (`0x432F42`) takes the rider out of the world (0x2) to where the mount is, facing
(1, -1, 0); each has the other in slot 18 and at +0x570, and the mount 0x8 at +217. A horse left for another one belongs
to its sector again (0x10000000), one a hero mounts doesn't. The rider then goes where the mount walks, stops or attacks
(not where it is turned, `0x165`); the mount goes along with a `0x163` or an attack of the rider (`0x4386A0`). `0x15E`
(`0x433000`) puts the rider back in the world where the mount is and empties both slots; +0x570 stays. A player that
loads the mount's sector gets the rider with it, as a carried item.

### Sectors

The world has `0x1964` sectors. Per sector the original keeps (40-byte table, `0x4C04B0`) the players that have
it loaded, whether its scripts ran, the player that simulates it (+0x24) and state that goes into the calendar.

`0x148`, client to server, exactly 62 bytes (`0x4C7202`, `0x4CF0D0`), sent when the player's view moves:

| Offset | Field |
|---|---|
| +0x00 | u16 current sector |
| +0x02 | u16 previous sector |
| +0x04 | u16[9] sectors entered (0: none) |
| +0x16 | u16[9] sectors left |
| +0x28 | u8[9] per entered sector: nobody had it loaded ("ENTERSECTOR with scripts"), set by the server |
| +0x31 | u8[9] per entered sector: nobody ever had it ("INITSECTOR with scripts"), set by the server |
| +0x3A | u32 refs the client has left; under 500 the server sends 1000 more |

For each entered sector the server sends the player its objects (`0x4CD4E0`, by ascending ref): `0x16F` for
those the player doesn't have, `0x169` for the others, with origin 0. It skips the player's own hero, what is in its
slot 18 (`0x4CD61D`: a client that gets the horse it rides makes up another one and rides that, unseen by the others),
heroes of players not in the world, ethereal and destroyed objects, objects whose owner is gone, and, for a player with
data flow 1, creatures with 0x20 at +0x200. A creature's equipped
items are sent along, and a creature far from its owner's hero (over 3000) and near the player's (under 1500)
is handed to the player (`0x4D6950`) unless its owner rides it. Then it echoes `0x148` with the current and
previous sector and the left list zeroed and the flags filled in. The loading client waits for this echo.

The player that simulates a sector: if nobody simulates the current sector, the player does and gets `0x020`
(empty). Otherwise, if it simulated the previous sector, it gets `0x01F` (empty). A previous sector it simulated
goes to the lowest other slot that has it loaded, with `0x020`, if that player's hero stands in it; else to
nobody.

Finally a player in the world gets the calendar `0x00B` (`0x4D4230`), and `UpdateSector` runs for all objects.

### Chat

- `0x005` public, `0x004` team: `{u32 0, wchar text[]}`, 0x104 bytes; the speaker is the message's origin, origin
  0 is a system message. The original takes the speaker from the origin field the client sets (a client puts its
  own slot there); this server uses the connection's slot, so nobody can speak in another player's name.
- `0x003` private: `{u32 target, wchar text[]}`; the target is a slot, `0x11` the server, or above 16 a lobby id.

### Other messages

- `0x009 {u32 code}`: error answer, e.g. 0x64 for a kick request from a non-host. A client's `0x009` goes to every
  player, the sender included, with its origin, then to the sender once more with origin 0 (`0x4CBD9D` falls into
  the `0x00A` block); `0x00A {u32 code}` comes back as `0x009 {code}`.
- Session requests, answered by the server and not passed on; a player that may not ask gets `0x009 {0x64}`:
  - `0x007` / `0x006 {u32 slot}`: the sender ignores / no longer ignores that player's chat (`0x4CAACD`).
  - `0x01A` / `0x019`: the host locks / unlocks the session (flag 0x4; nobody can join); everyone, the host
    included, gets the message with origin 0.
  - `0x01D`: the host of a campaign or underworld session, not yet in the world, sets the savegame flag (0x8000);
    everyone gets `0x01E {u32 flags}`.
  - `0x01E` (flags), `0x022` (session name), `0x023` (player limit): refused in a preconfigured session.
  - `0x01B`, a 0x342-byte player list record (`0x4D2EE0`): the sender's hero class, save slot, lobby id and hero
    summary change and everyone gets the player list. Another version check (+0x10) kicks the player with reason
    1, a lobby id another player has with reason 2.
  - `0x021 {u32 data flow}`: shown in the player list; above 2 becomes 0.
  - `0x041`: answered with `0x043`, as after joining.
  - `0x135` / `0x134`: pause / continue (any player); the clock and the idle kick stop. The other players get it,
    only when the state changes.
  - `0x15A`: the host of a campaign or underworld session stores the savegame's start position.
  - `0x15B {u8 slot}`: the host hands over (`TransferHost` `0x4CDC50`; 0 picks the first other player in the
    world): `0x00D` to the new host, nothing to the old one.
  - `0x152`: the sender's refs are free and it knows no object (`0x4CE2D0`).
- Object requests:
  - `0x172 {u32 ref}`: the sender asks to simulate an object other than a hero (`0x4C81F0`): `0x171 {ref, owner}`
    with origin 0 to the players that know it. setObjectOwner (`0x4D6950`) leaves the old owner out when a
    player's objects go to another (`0x168`, leaving).
  - `0x18A {u32 ref, u32 type}[]`: object types change in the server's copy.
  - `0x18C` / `0x18D {u32 chest, ...}`: a chest opens / closes (flag 0x4000); one already so is left alone. The
    chest switches its trigger (see Triggers), the opener gets `0x18B` with the same body (origin 0), the players
    around its hero the message, and the players in the world without that hero's sector loaded `0x1B0` / `0x1AF`
    with the trigger's id and state.
  - `0x111` / `0x112 {u32 door}` (`0x4C7881`, `0x4C7758`): a door whose trigger is set / not set switches it; then
    the players around the sender's hero get the message, the others in the world `0x1AF` / `0x1B0` with the
    trigger's id and state. A missing door drops it.
  - `0x19C` / `0x19D {u32 ref, u32 slot}` from the object's owner: the server sends its copy to that slot,
    `0x169` if the player has it, else `0x16F`.
  - `0x11E {u32 creature, u32 slot, u32 item}`: a creature equips an item; dropped for a slot past 18. First
    `UpdateSector` for the item: the players in the world that lack it get `0x16E` (carried, no position) or
    `0x16F`. `0x15E` / `0x160 {u32 rider, u32 mount}` of a hero do the same for the mount, then go to every player
    in the world.
  - `0x13C {u32 item, f32[3], i32 x, i32 y, u32 layer, u32 sector, f32[6] speed and spin, f32[3], u32 creature, ...}`,
    76 bytes: an item leaves the creature that had it and falls, a dead monster's weapon for instance (`0x496070`,
    `0x4184C2`). The copy is no longer worn (flag 0x400) or carried (0x2), is in motion (0x100000) and lies at that
    place, so a player that loads the sector later gets it. `0x146 {u32 item, i32 x, i32 y, u32 layer, u32 sector, f32
    degrees}`: it has landed (`0x4969D0`, flag 0x200) and is turned that way. Types of classes 9, 16 and 28 (potions,
    upgrades) don't react to these, nor do effects and arrows; both are relayed all the same.
  - `0x140 {u32 item, i32 x, i32 y, u32 layer, u32 sector}`: the owner drops an item; `0x147`, a throw, may move
    anyone's. The item is back in the world at that place, `UpdateSector` sends it to the players that lack it.
  - Creatures go to the players near them. Distances are the original's (`0x433660`): the rounded integer square
    root of dx² + dy², 32000 when an object is missing or over 32000 away on either axis.
    `0x17A {u32 victim, u32, u32, u32 attacker}` (damage): a creature fighting a hero goes to that hero's player if
    it is 800 or more from its owner's hero and over 100 nearer the fighting one, or if its owner sent nothing for
    10 s (`0x4C62B6`); then the message goes to the players that have the victim.
    The attacker's client computes the damage. Between two heroes it computes none unless the session is a player
    killer one and they are in different parties (sacred.exe `0x423580`), nor if either stands on a map tile with
    bit 2 at +0x1E (`0x4D4DA0`, called at `0x56B229`): the whole start island is safe, a town too.
    `0x17F {u32 creature, u32 flags, {u32 creature, u32 distance}[]}`: the creatures a creature of the sender's sees
    (`0x4CE530`, at most 55). Unless the first is a creature, nothing happens. Each listed creature not the
    sender's goes to it if its owner's hero is gone (the old owner isn't told), or is over 3000 from that hero and
    seen under 1500, or over 1600 and seen under 800. Not passed on. The flags' bit 0x8000 goes to the
    first creature (+0x200); a change is told to the other players in the world with `0x119 {u32 ref, u32 creature
    +0x200}`, origin 0.
- `0x00B`, 508 bytes: the world's calendar, `{u8 1, u8 0, u8 0, u8 1, u32 year, u16 month, u16 day, u16 hour,
  u16 minute, u16 second}`, at +0x1B4 the party info (below), the rest zero. Measured on the original: it starts at
  08:00 of 14.02.1370 and runs 24 times faster than real time, and stands still while the session is paused. Sent
  on joining, with the answer to every `0x148` of a player in the world (`0x4D4230`) and every 30 s to the players
  in the world. The original fills in more: the weather of the player's sector (sector table +4..+0x23) and region
  data.
- Parties (teams; singleton `0x475AA0`): per slot a team 1..16 (0 none), bit 31 marking its leader, at most 8
  members; and per slot the invitations it sent and received (slot masks). The party info a player gets, `0x13A`
  and the calendar's +0x1B4, is `{u32 team[16], u32 its invitations sent, u32 received}` (0x48 bytes).
  - `0x138 {u32 team}`: the sender joins the team (`0x475CF0`; its first member leads it, a full one refuses, the
    old team isn't left first) and loses its invitations (`0x475F80`); every other player gets the message.
  - `0x139 {u32 slot}`: the sender invites that player, who alone gets the message, with the sender as origin.
  - `0x13B {u32 team, u32 slot}`: that player, whoever sends it, leaves its team and loses its invitations; a
    leaving leader hands over to the lowest other member. Every other player gets the message.
  - Each is answered with `0x13A` to the sender, origin 0. A player leaving the game leaves its team; nothing is
    sent. Broadcast mode 5 reaches the members of the sender's team, if it has two or more, in the world or not.
- `0x00D` / `0x00E`: host change, see above.
- `0x035`, `0x036`: forwarded to the player whose lobby id is the first dword.
- `0x150 {u32 reason}`: a player left (origin: that player).
- `0x17D {u32 ref, u32 killer, u32 area}` from a client: a creature was killed (`0x4C647E`). If the server has the
  object, it is a creature (type class 3, see Object types) and not destroyed, the server marks its copy dead (state
  9; a second `0x17D` counts again); if the area is not 0 and the ref above 16, it counts the kill for the area's
  region and sends `0x17E {u32 monsters left, u32 region}` to every player in the world, the killer included. Then
  the kill counts in the hunt list, below. In any case the message goes on: a hero's (ref up to 16) to the players
  in the world, a creature's with mode 8. The owner's next `0x11B`, with no health, may take 2 s.

  The region table (`0x632D48`, 32 entries of 64 bytes: u8 areas[16], char name[32], u32 count, u8 flag, u32
  left, u32 index) is filled by the start script (`initRegionKill`, `0x4775E0`). Read from a running original, the
  same in every mode and difficulty:

  | Index | Name | Count | Areas |
  |---|---|---|---|
  | 1 | UI_REGION_SOUTHKERN | 7500 | 1-5, 10, 11, 13, 14 |
  | 2 | UI_REGION_NORTHKERN | 7500 | 6-9, 20-24, 30-33 |
  | 3 | UI_REGION_SUMPF | 5500 | 34-39, 42, 43 |
  | 4 | UI_REGION_WUSTE | 8500 | 12, 13, 15-19 |
  | 5 | UI_REGION_NORD | 6500 | 16, 25 |
  | 6 | UI_REGION_LAVA | 5500 | 27-29, 44 |
  | 7 | UI_REGION_SHADDARNUR | 3500 | 40, 41 |
  | 8 | UI_REGION_UW_UPPER | 7500 | 51-58 |
  | 9 | UI_REGION_UW_LOWER | 7500 | 59, 60 |

  The first region listing the area counts the kill; an unlisted area gives `0x17E {0, 0}`. Under 1000 left the
  region is flagged (+0x34). The table also goes into the world state (`0x1B2`).
- Hunt lists (`0x5D39FC`, `0x5D3A08`, ...): quests keep lists of creature types to kill (A), item types to
  collect (B), and a third list (C). Entries of A and B are 76 bytes, `{u32 type, u32 left, u32 total, char
  text[64]}` (the server reads only the first two), of C 12 bytes. A client's `0x1D3` / `0x1D4` / `0x1D5`
  replaces list A / B / C whole and goes to the other players in the world (`0x4C7FD0`); the `0x1B1` upload sets
  each list its header counts entries for (dwords 7..9; the lists end the message), and the `0x1B1` the server
  sends carries its current lists. A kill whose creature type is in list A counts it down (`0x44E4C0`):
  - more of the type left: `0x1D3` with the whole list to every player in the world, then `0x19F {u32 type}` to
    the players in the world with the creature's sector loaded, the killer included;
  - the last one (left reaches 0, or wraps above 200000): the entry goes, the last one moved into its place, and
    the killer gets `0x1A1 {u32 type}` (origin 0), every player in the world `0x1D3`, and the others with the
    sector loaded `0x19E {u32 0x10, u32 3, u32 0x44DF}` (a text id).

  Origins are those of the `0x17D`. `0x1D2 {u32 ref, u32 type}` changes a creature's type in the server's copy
  and goes to the other players in the world.
- `0x141 {u32 item, f32 facing}`: the sender's hero picks up an item (`0x4C6E88`). In order:
  1. the message goes to the players around the hero (mode 8 on the hero), whatever follows;
  2. no hero, or no such item: nothing more;
  3. an item already carried (ethereal): `0x142` with the same body to everyone that has the item, the sender
     included; nothing more;
  4. the item is carried (flag 0x2) and, if someone else owned it, the sender's (`0x171` to everyone that has it);
  5. list B counts it down (`0x44E5B0`; before that, entries of a creature type take the type the first list C
     entry `{u32 from, u32 to, u32}` maps them to, for good). One of several: the sender gets `0x1A2 {u32 item,
     u32 type}`, every player in the world `0x1D4` (list B), the players around the hero, the sender included,
     `0x1A0 {u32 type}`. The last one: `0x1A3 {u32 item, u32 type}`, `0x1D4`, and the others around the hero
     `0x19E {u32 0x10, u32 3, u32 0x44EB}`. Not in the list: the sender gets `0x143` with the same body;
  6. `0x142` with the same body to the other players that have the item.

  All of these but `0x171` keep the message's origin. There is no distance check and no check of the owner.
- Trades, `0x198 {u32 partner slot, u32 step, ...}` (`0x4C850E`). A client drops a `0x198` whose origin isn't the
  slot in its first dword, so the server writes the other player into both, and sends its answers `{u32 other, u32
  step}` with that origin. Each player has a state (idle, 1 requested, 3 trading, 2 accepted the offers, 4 can't take
  the partner's items), the partner, the request's time, the gold and up to 35 item refs offered, and the trade grid
  (0x1AC bytes). A partner not in the world closes the sender's trade: `{partner, 0x31}`, and the partner, if
  connected, gets the message with 0 in both. Steps (S the sender, P the partner; "passed on" means to P with S in
  both; a step in the wrong state is ignored):
  - `0x20` request: S busy: ignored; P not idle: S gets `0x24`; else S is 1 and the request is passed on. Unanswered
    for 10 s, the server acts as if S sent `{P, 0x23}`.
  - `0x21` accept, from P of a request in state 1: both trade (3), offers cleared, each gets `0x25`.
  - `0x22` cancel, in state 1: S idle, gets `0x31`; P gets the message with 0 in both.
  - `0x23` timeout, in state 1: S idle; S and P get the message with 0 in both.
  - `0x26 {u32 n, u32 refs[n], grid}` items and `0x27 {u32 gold}`, S trading and P not idle or requesting: the offer
    is S's. Items: P is back to trading if P's inventory takes them, else 4; S gets `0x2A` / `0x2C`, P `0x2B` /
    `0x2D`; passed on. Gold: an acceptance of P is withdrawn (S gets `0x2A`); passed on.
  - `0x28` accept the offers, S trading: S is 2, gets `0x29`; passed on. Both 2: the trade ends. With nothing offered
    each gets `0x31`; else each gets `{other, 0x2F, u32 gold received, u32 gold given, the other's grid, u32 0}`
    (0x1C0 bytes). Before that the last accepter's items are checked (see Items; one that can't exist ends the
    trade without a word).
  - `0x2A` withdraw the acceptance, S at 2: S trading, gets `0x2B`; passed on.
  - `0x2E` recheck S's inventory, S at 2..4: S gets `0x2D` / `0x29` / `0x2B` by its state (4, 2, 3), P `0x2C` /
    `0x28` / `0x2A`.
  - `0x30` exit, S at 2..4: both idle with nothing offered, each gets `0x31`.

  A player leaving the game closes the trade of a partner trading with it (`{leaver, 0x31}`). Items change hands
  afterwards: the giving client has the server send each item to the partner (`0x19C`), the receiving one asks for
  it (`0x172`) and places it (`0x13F`); gold travels in the hero's own update. Whether P's inventory takes the items
  (`0x45C010`): each in turn is put into the first free place of P's main grid, column by column, on a copy; one that
  finds none ends it. Every item that found a place ends up ethereal and in no inventory.
- World state: while loading, a client uploads `0x1B2`, `0x1B4`, `0x1B3` and `0x1B1` (quests, triggers and more,
  up to a megabyte each; `0x4CF6B0`, `0x4CFD50`, `0x4D0410`, `0x4D0AE0`). The server takes any client's, each
  time, into its own state and passes nothing on. A client entering the world asks for the state with `0x1B5`
  (empty, `0x4C4C86`) and gets the four back in that order, origin 0, serialized from that state (`0x4D1470`,
  `0x4D1AB0`, `0x4D1FD0`, `0x4D2510`). Each starts with ten u32 counts; most sections are arrays of fixed-size
  records, replaced by an upload whose count isn't 0 and kept otherwise:
  - `0x1B1`: three fixed blocks (0x80 bytes, 0x2198 bytes, the 256 factions of 24 bytes), then 368-byte records,
    a map {u32 key, u32 n, n x 8}, 16-, 36- (the variables) and 16-byte records, a map {u32 key, u32 n, n x 32},
    the trigger table (20-byte entries `{u32 0xDEAFFEED, u32 id, u16 flags, u16 state, u32, u32}`, which an upload
    only grows) and the hunt lists A, B, C. The answer has the same format; maps come in key order.
  - `0x1B2`: a map by name {char name[0x80], u32 n, n x u32 ref} (a tree ordered by `_stricmp`, the first record
    of a name kept), 0x80-byte records, per sector {u32 sector, u32 n, n x 76}
    (each listed sector replaced), the deaths (68 bytes), 72-, 100- and 60-byte records. The answer lists only
    sectors with records, ascending, sets h7 = 10 and ends with the region kill table's first ten entries
    `{u32 left, u8 index, u8 flag, u16 0}`.
  - `0x1B3`: a map of ref lists {u32 key, u32 n, n x u32 ref} (keys are groups or `0xFFFF0000 | sector`),
    292-byte quest entries (the answer carries only each one's dword at
    +0x120), pairs {u32, u32}, 88-, 280- and 88-byte records, and {u32 name hash, u32 ref} merged into a map that
    is never cleared (the answer in key order).
  - `0x1B4`: 80-byte records, pools (variable), 24-byte map icons, 8-, 88-byte records, quests (variable), 188-byte
    records, then {u32 sector, u32 flags} pairs that only mark sectors whose scripts ran (0x400) and that the
    uploader has loaded (0x800), and a 128-byte table whose entries 1..15 take entry 0's first dword. The answer
    has no sector pairs and h8 = 0x80.

  Trigger messages change the state before they go to the players in the world: `0x15D`, `0x185`..`0x188`
  (faction flags and values), `0x1B9`..`0x1BD`, `0x1BF`, `0x1C0`, `0x1C2`, `0x1C6`..`0x1C9`, `0x1CB`, `0x1CF`,
  `0x1D0`, as the table under Broadcast modes says, and:
  - `0x1AE {u32 id, u32, u32 state, char name[]}` and `0x1B7 {u32 ref, char name[]}` name a trigger and an object
    (`0x44D710`) in the 72-byte records `{char name[64], u32 id, u32 ref}` of `0x1B2`: the first with that name,
    compared without case, takes the new spelling, the id if it had none (0 or -1) and the ref if not 0; with none,
    one is added. `0x1B7` passes id -1, `0x1AE` its id (0: the next trigger's).
  - `0x1CE {u32 n, u32 value, {u32 x, u32 y, u32 z}[100]}` (`0x44D0E0`): each of the first n (100 at most) sets the
    pair with key `((x << 14 | y) << 4) | (z < 2 ? 0 : z)` in `0x1B3` to the value; one that has it already ends
    the run.

  - `0x1B8 {u32 pool, u32 todo[25], u32 n, u32 quest}` (TRIGGER_UPDATE_QUEST, `0x44C3C0`): each of the first n
    to-dos gets 0x1000000 added to its entry in the pool's first list and, unless quest is -1, goes to the end of the
    quest's last list. The original checks no index.
  - `0x1BE {u32 index, u32 length, quest record, u32 values[]}` (`0x497A20`): the quest is set (grown to the index),
    then the first list of the pool its byte 1 names becomes the values followed by 0x20 zeros.
  - `0x1C5 {u32 add, u32 key, u32 other, u8 entry[32]}` (`0x44BFC0`), on `0x1B1`'s map of 32-byte entries: adding
    puts the entry at the end of the key's list and, if other differs, of other's; a key without a list gets a copy
    of one temporary list that collects the entry each time, so a second new key gets it twice. Otherwise, in both
    lists, each entry whose first 12 bytes are zero (the empty temporary list it is compared with) is replaced by
    the last one, which isn't looked at again; a list over 65000 entries is emptied.
  - `0x1D1 {u32 ref, char name[127]}` (`0x44C9E0`): the ref goes to the end of the name's list in `0x1B2`'s map by
    name; a new name gets a list of its own.
  - `0x18F {u32 slot, u32 0, u32 op, u32 key, u32 ref}` (`0x498510`, after routing, only if the second dword is 0),
    on `0x1B3`'s map of ref lists: op 0 puts the ref at the end of the key's list unless it is there (`0x44DFF0`; a
    new key gets a list), op 1 takes it out, the last ref taking its place (`0x44E1F0`; a list over 1000 refs is
    emptied instead; a key whose list empties stays).
  - A create (`0x16E`, `0x16F`, also an update turned into one) is read into a new object (`0x46D230`); for a
    cObject3D (`0x418E30`, every class but the effects, 12, and the arrows, 27, whose readers skip it) it sets the
    name hash in `0x1B3` at the object data's +37 to the data's ref when the hash isn't the data's type
    (`0x44DAB0`). The data has to carry both headers, `0xFEEDF00D` and, at +41, `0xF00DFACE`.
  - An object leaving the server's copy (destroyed, or replaced by a create of its ref; `0x46B3A0`, `0x44CC00`), if
    a cObject3D: its ref leaves its sector's list (key `0xFFFF0000 | sector`); unless it is flagged `0x90000000`, its
    name hash goes (data +37, or its type's default name when 0: the type itself but for a few, none for class 26);
    an open chest's (class 4, flag `0x4000`) or a creature's death records go (OnDeath, below); its entry (first
    dword the ref) goes from its quest's (data +101, i16) list of 44-byte entries, the last taking its place, all of
    them over 10000; entries whose first u16 is the ref go from `0x1B1`'s map of 8-byte entries, one at a time, the
    last taking each one's place (lists over 1000 kept); a creature leaves its group's list (data +225, the
    creature's own data starting at +121 with `0xC0DEF00D`). The original also destroys what the creature wears.
  - `0x1C1 {u32 ref}`, a creature died: OnDeath (`0x44D470`) on `0x1B2`'s death records `{u32 ref, char text[64]}`:
    those of the ref that the death sets off (a creature's: text without ':' or starting "See:"; an item's: "Take:"
    or "Use:"), but for ones starting "wegw", go, the first such each time, the last record taking its place; over
    60000 records, all go.

  Lists grown by an index get empty records; the original's are default-constructed objects whose fixed fields hold
  whatever was in memory. Not applied here: `0x1CD {u32 key, ...}` (`0x44C560`), which moves a creature to
  another quest (its +0x245, the ref at +0x4C of the quests' 80-byte records in `0x1B4`) and adds the index of a
  script name in a table of the game data to a list; no recording has one. Checked against the original on a
  recorded session and with crafted messages, creates and destroys: `0x1B1` and `0x1B3` are the same bytes, `0x1B2`
  but for the stack bytes the original leaves after a new name, `0x1B4` but for the memory in grown records.
- Triggers, the table `0x1B1` carries (16 bytes each in memory: u32 id, u16 flags +4, u32 +6 the object its script
  acts on, u16 state +0xA, u32 +0xC):
  - `0x1AE {u32 id, u32 flags, u32 state, char name[]}` puts `{id, flags, 0, state, 0}` at the id, the table grown
    with empty entries (id 0: at the end, with that id), and names it; its state machine then runs on a copy only.
  - `0x1B0` / `0x1AF {u32 id, u32 value}`: setState / resetState of the entry, if its id is that id.
  - setState (`0x4754C0`): a value with 0x8000 holds the trigger first; a held trigger ignores a value with bit 0,
    a locked one (0x4000) everything; a trigger without flags 0x44 takes the value's bits; one with them fires only
    from state 0 on a value with bit 0: the state becomes the value with 0x4000, +0xC is cleared, and its script and
    an event a second later are scheduled, neither of which changes the table.
  - resetState (`0x475650`): a value with 0x8000 / 0x4000 releases / unlocks first; a held or locked trigger
    doesn't change further; one without flags 0x44 loses the value's bits; one with them fires only when bit 0 is
    set, on a value with bit 0: it loses the value's bits and locks. Only a client's value with 0x4000 unlocks.
  - An object used (event 0x21 from the server, `0x418200`, the base of doors, chests and creatures) switches the
    trigger its +0x34 names (`0x174 {u32 ref, u32 index}` sets it): none with index 0; a held trigger is released
    (resetState 0xC000), then one with bit 0 gets resetState 1, one without setState 1. Past the table the original
    has no entry and sends nothing.

  Checked against the original: the states doors and chests send and the trigger table a joiner gets are the same.
- `0x122` (a player's inventory), `0x123` and `0x197` (the client's free refs, `0x4C82C9`, only checked and
  logged): the server keeps them to itself.
- `0x151`, empty: a player joined (origin: that player).
- `0x156` / `0x157 {u32 slot, u32 reason}`: the host kicks a player quietly / with a message.

### Object types

The original's type table (0x7E60 records of 0x80 bytes, filled from the game data at start) gives each type a
class at +0x2E. Class 3 are the creatures, the heroes (1..9) among them: types 1-9, 32-109, 112-137, 140-146,
163-167, 170-368, 512-516, 520-528, 530-533, 536-538, 540-541, 543-545, 550-558, 560-563, 565-601, 640-663,
665-714, 1249, 1879, 6114 (read from a running original).

### Cheat checks

The original has no switch for them; this server skips them with `--insecure`.

- First contact: the level requirement, see Joining.
- A client that finds a cheat itself leaves with reason 7 (`0x4CA50F`): unless its lobby id is 1..38 or negative,
  and only once per player, every other player gets `0x009 {u32 0x6B}` (UI_ERROR_CHEATERKICK) in its name, then
  the usual `0x150 {7}`.
- A create or update of a hero (refs 1..16) is checked after the server applied it (`0x4CECBE`), with the type in
  the object data (data +8, not the message's type field):
  - `0x16E`, `0x16F`, `0x16C`, `0x169`, `0x16B` with a type from `0x20` on: the others get `0x009 {0x6B}` in the
    hero's name, and its player is kicked with reason 7;
  - any type other than the one the hero was created with, except for the Vampiress (6) and her bat form (7):
    kicked with reason 13.

  Kicked (`0x4D6AC0`): the player is sent `0x157 {u32 reason}` and its connection is closed (the original closes
  it before the `0x157` goes out), the others get `0x150 {reason}`; the message goes no further.
- Destroying an item a hero wears kicks the hero's player with reason 14 (`0x4C4D86`, see Objects).
- Items: one set with `0x13F` and the last accepter's in a trade go through CheckItem (`0x40F840`). It takes the
  upgrades' points off the item (each checked as an item of its own), then compares it with its type's template
  brought to its level and quality (`0x41CA40`). What has nothing more than that passes. Otherwise attack and defence
  have a limit by its strength, the bonuses by level and quality (`0x411E20`; a first bonus its type can't have is
  rolled anew, `0x4281F0`), and a unique item or set part must have its template's values. A changed item goes to
  every player that has it as `0x16A` (a `0x169` with another number), origin 0. One of an unknown type, with an
  upgrade that isn't one or stronger than level 255 allows is deleted on the server, and nobody is told.

  The data: `Pak\Weapon.pak` (256 bytes, then 258 per type: base type at +0x24, a 130-byte item record at +0x80,
  whose level the server works out when loading, `0x426D80`), the type classes in `Pak\Items.pak` (rows of 0x80
  bytes from 0x60100, class at +0x2E; what is missing there is in `Items03.pak`), what types can have in
  `Bin\wpmod.bin` (u32 n; per entry 0xD4 bytes, u32 m, m kinds of first bonus of 24 bytes) and the limits per
  bonus code in `Bin\Balance.bin`.

### Broadcast modes

The original's broadcast (`0x4D3EA0`, `Broadcast(except, body, length, type, origin, mode, ref)`) selects
recipients by mode: 1 everyone else, 2 players in the world, 3 / 4 players inside / outside the object's sector, 5
the origin's party (nobody unless it has two members or more), 6 players that know the object (object +0x3A bit
mask), 7 players whose hero is in the object's sector, 8 sector and object both. Every mode but 1, 5 and 6 takes
only players in the world. "Inside a sector" means having it loaded (`0x148`). The object's sector is its own
(+0x18), a rider's its mount's; any other carried (ethereal) object's is its owner's hero's. Without a sector modes 3, 4, 7 and 8 become 6, and
mode 6 with an unknown object reaches nobody.

Only creatures move: `0x161` / `0x163` `{u32 ref, u32 flags, i32 x, i32 y, u32 layer, u32 sector, ...}` and
`0x162`, `0x146`, `0x165`, `0x179`, `0x17C` `{u32 ref, i32 x, i32 y, u32 layer, u32 sector, ...}` set the position of a
creature's copy, even without the data stream that follows; any other object stays where it was created (checked
against the original). A hero's `0x161`..`0x163` mark its player as moved (player +0x79); once a second
(`0x4DC478`, internal `0x104` at `0x4CBEB1`) each marked hero goes as `0x169` with origin 0 to the players in the
world without its sector loaded (mode 4), and a riding hero's mount too.

The handlers the original ends with a relay keep the body and the origin field and skip the sender:

| Recipients | Types |
|---|---|
| nobody | `0x029`, `0x032`, `0x040`, `0x042`, `0x045`, `0x10C`, `0x10E`, `0x10F`, `0x118`, `0x129`..`0x12C`, `0x130`, `0x131`, `0x13E`, `0x13F`, `0x144`, `0x14F`, `0x176`, `0x17F` |
| 1 | `0x151` |
| 3, the body's first object | `0x12D`, `0x15C` |
| 3, the sender's hero | `0x111`, `0x112`, `0x18C`, `0x18D`, `0x199`, `0x19B`, `0x1A4`, `0x1A5` |
| 5 | `0x128`, `0x145` |
| 6 | `0x114`, `0x127`, `0x12E`, `0x173`, `0x175`, `0x177` (its second dword), `0x17A`, `0x1A6`, `0x1A9` |
| 7, the sender's hero | `0x14C` (a loop over the slots, `0x4C70D7`) |
| 8 | `0x141` (on the sender's hero), `0x113`, `0x119`, `0x11C`..`0x121`, `0x126`, `0x12F`, `0x13C`, `0x140`, `0x146`, `0x147`, `0x15E` / `0x160` of a creature, `0x161`..`0x165`, `0x170`, `0x174`, `0x178`, `0x179`, `0x17B`, `0x17C`, `0x17D` of a creature, `0x183` |
| the slot in the first dword, the sender too | `0x180`; `0x18E`..`0x195`, where 0 means mode 2 |
| 2 | every other type the original handles |

`0x111`, `0x112`, `0x11E`, `0x127`, `0x128`, `0x140`, `0x146`, `0x147`, `0x162`, `0x165`, `0x179`, `0x18C`, `0x18D`,
`0x1A4`..`0x1A6` and `0x1A9` are dropped when their first dword is not an object. Not implemented here: a
pingpong bat's or ball's owner when the new one has no player. In the pingpong minigame `0x1A4` / `0x1A5 {u32 bat,
u32 slot, u32 ball}` (`0x4C95F6`) give the bat to that player unless it owns it or batted last (object +0x68), and
with `0x1A4` the ball too.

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

A client that joins a session listed without 0x80 waits for the `0x018` before it lets its player start, so one that
is running has to be announced as such.

`Gameserver.cfg`: `NETWORK_PRECONFIG_MODE` 2 free game, 3 player killer, 4 campaign, 5 underworld campaign;
`NETWORK_PRECONFIG_LEVEL` 1 silver, 2 gold, 3 platinum, 4 niobium, otherwise bronze.

## Lobby

The gameserver connects to the lobby as a TinCat client with module 9910. Each lobby message carries a 14-byte
header after the CUSTOMDATA prefix (`0x48B800`): `u16 type, u32 key (from a per-type table, 0xDDCCBBxx),
u32 length (header included), u32 0x47`. The message types and layouts are those the
[Sacred Gold lobby server](https://github.com/kryotek777/Sacred-Gold-LobbyServer) implements.

It registers in channel 5 (Open Net). After every accepted first contact it sends UserJoinedServer `{i32 lobby
id, u16 block, u16 first}` (`0x48D130`), the block being the hero's save slot (first contact +0x006), and
UserLeftServer `{i32 lobby id}` when the player goes.

The lobby's connection events reach the main loop as internal messages: lost or closed (`0x037`, `0x039`,
`0x4CB901`) gets every player `0x009 {0x15}` (UI_ERROR_SERVER_LOSTLOBBY), origin 0; logged in again after that
(`0x03B`, `0x4CB899`) re-announces the players (UserJoinedServer with first = 0) and gets every player
`0x009 {0x16}` (UI_ERROR_SERVER_RECONNECT2LOBBY).

### Closed Net

In Closed Net the lobby keeps the characters. The client, Gold 2.28 or `SacredClosedNet.exe` (2.25, version check
56420), waits after the welcome (flag 0x08) for its character from the server. The original only has the loading
half, and no request for it:

- Lobby SendPublicData (type 11) `{i32 lobby id, i16 block, i32 size, i32 offset, i32 length, data[length]}`
  is queued as internal `0x029` (`0x48F19B`; one message, a transfer in parts is not joined). Its handler
  (`0x4CB287`) ignores block 0 (a cheat counter), block 10 (the profile) and data up to 0x230 bytes (a preview
  alone), and looks for the player with that lobby id whose first contact +0x006 is the block.
- The data is `u8 preview[556]` (the savegame's hero summary), `i32 zlib length`, then the savegame packed like
  `CompressMemory` (`u32 plain length`, zlib). The server loads it into the player's hero; the host's decides
  whether the session is hardcore. Then the first contact's summary must have a level, meet the level
  requirement (unless +0x009), be as hardcore as the session, and not be a dead hardcore hero; otherwise the
  player is kicked with reason 3.
- The player gets the data unchanged as `0x132`, origin 0; the client loads its hero from it.
- The request, ServerRequestsClientsPublicData (type 19) `{i32 lobby id, i16 block, i32 offset, i32 length}`
  (`0x48CCC0`), is never called. The Kryotek lobby answers it for blocks 1..8 with the data above, and sends
  nothing unasked.
- Nothing saves a character: no client uploads its savegame, and gameserver.exe never sends
  ReceiveClientPublicDataFromServer (type 18). It has the writer, though: `ItemDataMgr::saveHero` (`0x46E7E0`,
  preview builder `0x46E500`; the client's are `0x604BE0` / `0x604850`) saves a hero from the server's own copies;
  nothing calls it.

The client in a Closed Net game: after the welcome with flag 0x08 it skips its own 300-second save (`0x7F30C0`),
drops the lobby's hero on disconnecting, and, quitting through the menu, sends `0x16B` for its hero, but without
the object data (a client bug: 24 bytes, a heap pointer where the data should be). Otherwise it sends what a LAN
client sends: its inventories once (`0x122`, entering the world), its hero (`0x169` entering, then `0x11B` about
once a second while it changes), the player record `0x14F` (9940 bytes, every 31 s and on leaving).

#### Savegame (.pax)

A 0x100-byte header ('A', 'M', 'H', the object format version at +3, the entry count at +4), 16 table entries
`{u32 type, i32 offset, i32 length}` and the chunks in table order: `0xC7`, `0xCA`, `0xCB`, `0xC8`, `0xC3`, `0xC4`,
two empty entries, `0xCD`, `0xCE`, six empty. `0xC7`, `0xC8`, `0xCA`, `0xCB` and `0xCD` are packed: `{u32
0xBAADC0DE, i32 packed length, 24 zero bytes}` and zlib at level 9 (`0x470750`), the table giving the plain
length. `0xC4`'s entry says 0x22C, but 0x40 bytes follow. No checksums.

| Chunk | Contents | Built from |
|---|---|---|
| `0xC7` | the hero: u32 sector, x, y, layer, then the object in save format (vfunc +0x1C) | the old one, with every field the network carries taken from the hero's messages (below) |
| `0xCA`, `0xCB` | the two inventories (`0x45B500`): u16 id, u16 flags, ..., u16 width at +8 and height at +0xA, a grid of 12-byte cells at +0x40C, 5 weapon sets x 2 hands `{u32 item ref, ...}` at +0x100C, 10 entries of 20 bytes at +0x1084, u16[2] at +0x114C, then u32 n and n quest items `{u32, u32}`, u32 m and m scrolls `{u32}` | `0x122 {u32 id, chunk}` (id = the player's slot for `0xCA`, `0x11` for `0xCB`), then the changes below |
| `0xC8` | u32 count, then per item u32 type and the item in save format, or u32 0: the two grids row by row, the equipment slots but 0xC, 0xD, 0x12, the mount and what it wears (its empty slots left out, `0x46F0EF`), the weapon sets. Object +0x2C is the wearer (the hero or the mount; of the weapon sets only the hands' items have one), the hero is object 1 and every owner 1, whatever its slot was | the items' latest object data, converted (below) |
| `0xC3` | the preview, the 556-byte summary of FIRSTCONTACT +0x18A | the old one with level, class, equipped item types, completions and deaths (from `0x14F`), +0xFA = 0x20 (Closed Net), the number of items in the grid, experience and gold |
| `0xC4` | deaths, kills, seconds since the last death, a u16, play time (h, m, s), the creation date | `0x14F` and the old one |
| `0xCD` | the explored map | kept: it never goes over the network |
| `0xCE` | 100 bytes of stats | the last 100 bytes of `0x14F` |

The inventories: the client uploads them once entering the world and after sorting one, and reports every
other change; the original keeps its copies with these (`0x45C5E0` picks the inventory: id 1..16 a hero's main
one, `0x11` the sender's second):

- `0x13F {ref, cell, id}` (`0x4D37F0`): an item placed. It covers w x h cells from that one: the first
  `{u32 ref, u8 1, u8 w, u8 h, u8 0, u32 type}`, the others `{u32 0, u8 1, u8 x, u8 y, u8 0, u32 0}` with the
  first cell's position; refused if a cell is taken or it doesn't fit. The size (`0x404470`): 2 x 2 for type
  0xFA7, else the type's `Pak\Weapon.pak` record +0x1C / +0x1D, else one by type class; this server has it for
  every type of the vanilla data. Flags |= 0x10.
- `0x13E {ref, cell, id}` (`0x4D3740`): the item covering the cell is taken out; flags |= 0x10.
- `0x123 {id, u32 flags}`: the flags. `0x12B {id, set, hand, ref}`, `0x12C {id, set, left, right}`: weapon-set
  items. `0x129 {id, i, a, b, 16 bytes}`, `0x12A {id, i}`: the entry `2 * i + (flags >> 1 & 1)` at +0x1084 set to
  `{u16 a, u16 b, 16 bytes}` / cleared. `0x130 {value, index}`: u16 index of +0x114C (0: the active weapon set).
  `0x144 {scroll}`, `0x145 {a, b}`: added to the lists unless there (`0x45B1F0`, `0x458490`).
- `0x11E` / `0x11D {creature, slot, item}`: an item equipped / taken off (hero +0x1A4); the grid doesn't change.
- Picking up (`0x141`) and trading (`0x198`) change no grid: the client reports the placement.

The save format of an object differs from the network one (vfunc +0x20). For the hero (cCreature `0x435CF0`,
cObject3D `0x418AC0`, cObject `0x417810`, cCreatureHero `0x445980`): three bytes of update-manager registration
after `0xFEEDF00D` (0x81, 1, 0x32) and object +0x2C, +0x30; in cObject3D +0x5C, +0xB4, +0xC0, +0xCC and 88 bytes
of animation state (the network has +0x98 instead); creature +0xFC and +0x150 (0x54 bytes each), +0x1F0..+0x2EC
as one block (the network has some of its fields), 14 zero bytes, the +0x588 list; the hero's whole 0xEE-byte
sheet at +8 (the network has some of its fields) and its +0x11A list; and, when creature +0x200 has bit 0x40,
the enemies spotted (0x1B8 bytes and a count, as in `0x17F`). The hero's messages that carry its fields: the full
updates (`0x169`, `0x16C`, `0x16E`, `0x16F`), `0x11A` (creature fields), `0x11B` (hero fields), `0x161`, `0x163`
(movement), `0x162` (stopped), `0x17F` (enemies). Items: save = cObject 55 bytes (registration 0x82, 1, 0x40;
+0x2C 1 for an equipped item) and cObject3D 192 bytes, then the same modifier records with a u8 count instead of a
u16 and one more zero dword.

A savegame built this way from a recorded session, with the client's own save of it as the old one, comes out as
the client saved it except for the hero's motion after its last update, the inventories' runtime fields and the
items' animation state.

With `--closed-net` this server asks the lobby for each joining player's character (type 19, offset and length
0), handles the answer as above, and stores the character back (type 18 `{i32 lobby id, i16 block, i32 size, i32
0, i32 length, data}`, the data laid out as the lobby sends it; answered with LobbyResult 12) when the player
quits (the empty `0x16B`) or leaves, and every 5 minutes. A player without a lobby character gets `0x009 {0x6C}`
and is dropped.

The hero's attributes never go over the network: `0x11B` carries the points the player assigned (+0x1C..+0x23),
skills, combat arts, experience, level and gold, and the client recomputes the attributes from class, level and
points when it loads the hero (`0x585EB0`); the savegame keeps the rest of the sheet as it was loaded.
