# NetworkingRefreshed

*Formerly **RevivalSync** — same mod, new name. Your settings carry over; if you had RevivalSync,
the RevivalSync package now just installs this one.*

Made by **Vladtheosis**

**Source code — help welcome:** https://github.com/Vladtheosis/NetworkingRefreshed
(issues, bug reports with logs, and pull requests are all appreciated; see `DEVLOG.md` there
for the architecture and lessons learned)

One mod that makes R.E.P.O. multiplayer feel like singleplayer — **the replacement for
NetworkingReworked**, which no longer works on current game versions. Also replaces (and
merges) NetworkingRevived and NetworkTweaksRevived. Rebuilt on NetworkingReworked's
architecture, including its host-state capture technique.

> **Still experimental.** It should work fine for normal play, but this mod predicts
> physics locally, so odd behaviour can still show up — an item in the wrong spot, a door
> disagreeing with the host, loot behaving strangely in a cart. Nothing that breaks a run
> permanently, and every feature can be switched off individually (see Config). Bug
> reports with a log attached are genuinely useful.

**Game version:** 1.3.0 and newer are for R.E.P.O. **v0.5.0+**. The game rewrote its object
sync in v0.5.0, so older RevivalSync versions switch themselves off on it (and 1.3.0 switches
itself off on older game versions). If the game updates and breaks something again, the mod
detects it at startup and turns itself off rather than misbehaving.

**Credits:** several core techniques are adopted from **readthisifbad's NetworkingReworked**
— the host-state capture design, the fully-local door model with event-level reconciliation,
and the release-state overwrite that makes throws fly clean. Thank you.

## Everyone installs it

**NetworkingRefreshed is made for every player in the lobby to have it, host included.** Then
**Host Assist** switches itself on: what you hold is sent straight to the host, so the
host's copy of your cart or loot follows yours instead of trailing a moment behind, a throw
flies the same on every screen, and your gun shots land where you aimed. Nothing to set up —
it turns on when it sees the host has the mod. Everyone should be on the same version. The
`Host Assist` switch in the config forces it off.

**It still works if the host doesn't have it** — you keep the instant carts, doors and
items on your own screen; you just lose what Host Assist adds.

**Status:** this is about as far as a client-side physics mod can take R.E.P.O.'s
networking, so NetworkingRefreshed is considered feature-complete. Further updates are unlikely
beyond fixes if a game update breaks it.

## What it does (works with unmodded hosts)

- **Instant grabs**: valuables, props, items and carts respond the moment you grab them,
  no host round trip. Carts follow you at full speed with the game's real steering feel;
  throws fly the way you threw them. Objects the host has to drive itself (vehicles,
  switched-on drones, the duck, enemy parts) use the game's normal sync.
- **Instant Weapons**: guns and melee weapons follow your hand instantly, with the game's
  own aiming, turning and swinging running on your side. With a host that has the mod,
  pistol, shotgun and tranq gun shots fire the moment you press and hit what you aimed at.
  You can switch it off in the config; weapons then use the game's normal sync.
- **Instant doors**: doors and cabinets run the game's own hinge logic locally, so they
  swing the moment you touch them (the host still decides when they break).
- **Synced world**: everything you're not holding glides smoothly toward the host's
  authoritative state, so desync cannot accumulate. Wedged/stuck objects snap free.
- **Emergency resync (F8)**: if something ever ends up in the wrong place, press F8 to
  teleport every synced object to exactly where the host has it. The key is rebindable —
  in the REPOConfig menu just type a key name (F8, K, Mouse3, None to disable) — and
  "Auto Resync Seconds" can do it for you on a timer.
- **Trajectory Matching (experimental, off by default)**: thrown items follow the host's
  flight path while in the air instead of settling after they land; pushed carts get
  only their real disagreements corrected, never the normal lag trail.
- **Smooth everything else**: enemies and other host-driven objects move with snapshot
  interpolation instead of choppy stepping.
- **No random timeout kicks**: Photon's client-side disconnect timer is neutralized via
  Photon's own settings (zero patches).
- **Faster networking**: packets processed every rendered frame.

Item *effects* — damage, explosions, battery drain, breaking — stay host-decided exactly
like vanilla; only the physics feel is local.

## Compatibility

- **CartSpeedSync — not supported.** If it is installed, NetworkingRefreshed switches it off
  automatically (it makes your copy of a held cart run ahead of the host's). NetworkingRefreshed
  already gives you instant carts.
- **REPO Fidelity — supported.** NetworkingRefreshed removes one REPO Fidelity performance shortcut
  that would otherwise disable Instant Cart Handle, and works around another that left destroyed
  doors and loot standing until something bumped them. The rest of REPO Fidelity is untouched.
- **Self_Hosted_Photon — supported.** On game v0.5.0 its region page crashes (a removed
  Steam login call); NetworkingRefreshed patches in the new call so hosting on your own Photon
  server works. PhotonV4ServerVoiceFix needs nothing from NetworkingRefreshed.
- **REPOConfig / MenuLib** — use the REPOModding versions (REPOConfig 1.2.7+, MenuLib
  2.6.0+), which work on game v0.5.0. The older nickklmao uploads do not. NetworkingRefreshed itself
  works fine without them — edit `BepInEx/config/com.Revival.revivalsync.cfg` instead.

## Known issues

- **Doors can still break.** That is the game: a hard hit snaps the hinges, and the next hard hit
  destroys the door. If one vanishes without being hit, please report it with a log.

Everyone can (and should) install it. While you host, the only thing it does is Host
Assist for your friends who have it; everything else activates when you are a client.

## Config

**If anything misbehaves for you, you can turn that part of the mod off** — every feature
has its own switch in section "1. Main". Easiest with the in-game settings menu from the
**REPOConfig** mod; otherwise edit `BepInEx/config/com.Revival.revivalsync.cfg`.
Three sections:

- **1. Main** — plain on/off switches (instant carts / doors / items, Host Assist, no
  timeout kicks, smooth enemies, instant weapons). Safe to flip; everything defaults to ON
  except Trajectory Matching, which is experimental.
- **2. Fine-Tuning** — numbers for how firmly things sync. The defaults are good; touch
  only if you're troubleshooting something specific.
- **3. Debug** — `Verbose Logging`: turn ON before reporting a bug and include your
  `BepInEx/LogOutput.log` with the report.

## Install

1. Install BepInEx (BepInExPack for R.E.P.O.).
2. Drop `NetworkingRefreshed.dll` into `BepInEx/plugins`.
3. Remove NetworkingRevived, NetworkTweaksRevived, NetworkingReworked and REPONetworkTweaks
   if you still have them — NetworkingRefreshed replaces all of them and will warn if they're present.
