using System;
using System.Collections.Generic;
using ExitGames.Client.Photon;
using HarmonyLib;
using Photon.Pun;
using Photon.Realtime;
using UnityEngine;

namespace RevivalSync
{
    /// <summary>
    /// Host Assist (config, ON by default since 1.6.0 = automatic): when BOTH the host and a
    /// client run RevivalSync, the client streams the state of what it holds to the host and
    /// the host's copy follows it, instead of re-simulating the grab one upload-lag late.
    ///
    /// 1.7.0 rework — the host REPLAYS the holder's path instead of chasing its newest packet:
    ///  - every sample carries the server time it was taken at; the host keeps a short buffer
    ///    and plays it back a little behind (transit + a cushion sized from the measured
    ///    packet timing), interpolating between samples, so its copy moves along the holder's
    ///    exact path instead of overshooting and bouncing its own way;
    ///  - after letting go the holder keeps streaming until its copy is at rest, then sends
    ///    its exact final pose; once the replay reaches that moment the host puts its copy
    ///    exactly there. Nothing is left to settle on the holder's screen ("glitches when
    ///    dropped", 1.6.0 session).
    /// The host's body stays a real physics body the whole time (velocity-driven, not
    /// kinematic): collisions still happen on the host, so impacts, value loss and breaking
    /// work exactly as before. A kinematic replay would have needed every impact reported by
    /// the client — Unity gives no collision events between a kinematic body and the level.
    ///
    /// Everything else in the mod works around a host that does not know we exist; this is
    /// the one path that removes the client+host round trip instead of hiding it. A vanilla
    /// host ignores the event, and a client only sends once the host advertises support
    /// (player property "rsync"), so mixed lobbies behave exactly as before.
    ///
    /// The host never trusts blindly: the sender must be grabbing that object on the host
    /// (or have just let go of it with nobody else holding it), and the replayed state must
    /// be near the host's own copy and at a sane speed.
    /// </summary>
    internal static class HostAssist
    {
        // 187 = the 1.5/1.6 stream (no timestamps). A 1.7 host ignores it; 188 is the
        // time-stamped stream. A 1.6 client still streams 187 to a 1.7 host (it only checks
        // the protocol number is high enough) and simply gets no assist.
        private const byte EventCode = 188;
        private const string Prop = "rsync";
        // Value of the player property. 1 = 1.5.x (opt-in, items steered or not depending on
        // the build); 2 = 1.6.0: on by default, weapons streamed, scripted objects not;
        // 3 = 1.6.1: the host follows a release until the object rests (was 0.6s);
        // 4 = 1.7.0: time-stamped stream, buffered replay, exact final pose;
        // 5 = 1.8.0: also takes shooter-side gun shots (GunShots, event 189);
        // 6 = 1.9.4: shares its physics overrides (PhysMirror, event 190).
        // A client streams to a host speaking at least StreamProtocol, and fires its own shots
        // only with a host speaking ShotProtocol.
        private const int Protocol = 6;
        private const int StreamProtocol = 4;
        private const int ShotProtocol = 5;
        private const int MirrorProtocol = 6;

        private static int ProtocolOf(Player p)
        {
            return p != null && p.CustomProperties.TryGetValue(Prop, out object v) && v is int i ? i : 0;
        }

        // sample flags
        internal const byte Held = 0;
        internal const byte Released = 1;  // let go: the host keeps following while nobody else holds it
        internal const byte Final = 2;     // at rest: put the host copy exactly here, then stop
        internal const byte Sleeping = 4;  // (with Final) our copy was asleep
        internal const byte Abort = 8;     // stop now and leave it to host physics

        private const float MaxGap = 4f;      // metres between host copy and the replayed state
        private const float MaxSpeed = 30f;
        private const float Follow = 20f;     // position gain on top of the replayed velocity
        private const float Stale = 0.35f;    // no sample for this long: host physics alone
        private const float Forget = 1.5f;    // ... and this long: drop the entry
        private const int BufferSize = 32;    // ~1.3s at 25 samples/s

        private struct Sample
        {
            public int t;                      // PhotonNetwork.ServerTimestamp when taken (ms)
            public Vector3 pos, vel, angVel;
            public Quaternion rot;
        }

        private class Entry
        {
            public PhysGrabObject pgo;
            public int actor;
            public readonly Sample[] buf = new Sample[BufferSize];
            public int count;                  // samples in buf, oldest first
            public float lastHeard;
            // packet timing (ms) — sizes the replay delay
            public float transit = float.NaN;  // lowest seen arrival - sent, creeping up slowly
            public float jitter;
            public float interval = 40f;
            public int lastStamp;
            public bool hasStamp;
            // release / final
            public bool released;
            public float releasedAt;
            public bool hasFinal;
            public Sample final;
            public bool finalSleeping;
            public float finalArrived;
            public bool announced;
            // collisions switched off between the object and its holder's body (host side)
            public Collider[] objCols, bodyCols, pusherCols;
            // impact bookkeeping (see AfterImpactDetector)
            public PhysGrabObjectImpactDetector det;
            public bool isCart;
            public float doneAt = -1f;         // Time.fixedTime of the last follow tick
            public bool hasCmd;                // that tick set the velocities below
            public Vector3 intendedVel, intendedAng;
            public float blockedUntil;         // unscaledTime: push gently until then
            public Vector3 postStepVel;        // carts: velocity before CartSteer rewrote it
            public float postStepAt = -1f;
        }

        // "blocked": the physics step changed our commanded velocity by more than this (m/s)
        private const float BlockedDv = 1f;
        // while blocked, the most the velocity may change per physics tick (m/s; 25 m/s² at 50 Hz)
        private const float BlockedPush = 0.5f;
        // how long one detection keeps the gentle push on (s) — otherwise it would alternate
        // with full-speed ticks against the same obstacle
        private const float BlockedHold = 0.15f;

        // ---- host: our own velocity writes are not impacts ----
        // PhysGrabObjectImpactDetector.FixedUpdate scores the change of the body's velocity
        // since ITS previous tick, scaled by 1/dt: anything above ~0.02 m/s per tick is an
        // "impact", and its size becomes break force the moment the object touches anything.
        // Following writes a fresh velocity every tick, so a carried valuable brushing the
        // floor or a player was being "hit" by our own corrections (1.8.1 playtest: valuables
        // breaking in hand, a dropped unicorn horn breaking). Fix: run the follow right AFTER
        // the detector (its postfix) and then tell it the velocity we commanded, so on the
        // next tick it measures only what the physics step did to it — a real collision.
        private static AccessTools.FieldRef<PhysGrabObjectImpactDetector, Vector3> detPrevVel, detPrevAng, detPrevRaw;
        private static bool detFieldsTried;

        private static bool DetFields()
        {
            if (!detFieldsTried)
            {
                detFieldsTried = true;
                try
                {
                    detPrevVel = AccessTools.FieldRefAccess<PhysGrabObjectImpactDetector, Vector3>("previousVelocity");
                    detPrevAng = AccessTools.FieldRefAccess<PhysGrabObjectImpactDetector, Vector3>("previousAngularVelocity");
                    detPrevRaw = AccessTools.FieldRefAccess<PhysGrabObjectImpactDetector, Vector3>("previousVelocityRaw");
                }
                catch (Exception ex)
                {
                    detPrevVel = null;
                    Plugin.Log.LogWarning($"[assist] impact detector fields not found ({ex.Message}) — followed objects keep vanilla impact scoring");
                }
            }
            return detPrevVel != null;
        }

        private static void TellDetector(Entry e)
        {
            if (!e.hasCmd || e.det == null || !DetFields()) return;
            float dt = Time.fixedDeltaTime;
            detPrevVel(e.det) = e.intendedVel / dt;
            detPrevAng(e.det) = e.intendedAng / dt;
            detPrevRaw(e.det) = e.intendedVel;
        }

        /// <summary>Host: postfix of every impact detector's FixedUpdate. Follows that object
        /// now (after the detector has scored the last physics step) instead of in HostTick.</summary>
        internal static void AfterImpactDetector(PhysGrabObjectImpactDetector det)
        {
            if (entries.Count == 0 || det == null || !On || !PhotonNetwork.IsMasterClient) return;
            foreach (KeyValuePair<int, Entry> kv in entries)
            {
                Entry e = kv.Value;
                if (e.det != det || e.isCart) continue;
                if (e.doneAt != Time.fixedTime)
                {
                    e.doneAt = Time.fixedTime;
                    if (!Follow1(e))
                    {
                        RemoveEntry(kv.Key);
                        return; // the dictionary changed: stop iterating
                    }
                }
                TellDetector(e);
                return;
            }
        }

        // ---- host: the holder's own body ----
        // The replay runs on the holder's clock, a transit + cushion behind; the host draws
        // that player's avatar on a different, fresher one. Running forward, the avatar on the
        // host walks INTO the object it is carrying, and the follow keeps shoving it back out:
        // every tick of that contact read as an impact and broke valuables (1.8.0 playtest:
        // "running with it damages it — it goes through me even though I see it in front").
        // On the holder's own screen the object never touches them, so neither should it here.

        // 1.8.1 playtest #2: the host ALSO gives every remote player a PlayerPhysPusher — a
        // separate, host-only rigidbody that runs along with them and shoves physics objects
        // aside. It is not under the PlayerAvatar, so the first version of this missed it and
        // carried valuables kept getting bumped. Its collider object is switched off whenever
        // the player stands still, which can reset an ignore pair, so the pusher pairs are
        // re-applied every follow tick.
        private static void IgnoreHolder(Entry e, PhysGrabber grabber)
        {
            if (grabber == null || grabber.playerAvatar == null) return;
            if (e.objCols == null)
            {
                e.objCols = Solid(e.pgo.GetComponentsInChildren<Collider>(true));
                e.bodyCols = Solid(grabber.playerAvatar.GetComponentsInChildren<Collider>(true));
                PlayerPhysPusher pusher = grabber.playerAvatar.playerPhysPusher;
                e.pusherCols = pusher != null ? Solid(pusher.GetComponentsInChildren<Collider>(true)) : new Collider[0];
                Pairs(e.objCols, e.bodyCols, true);
            }
            Pairs(e.objCols, e.pusherCols, true);
        }

        private static Collider[] Solid(Collider[] all)
        {
            var list = new List<Collider>();
            foreach (Collider c in all) if (c != null && !c.isTrigger) list.Add(c);
            return list.ToArray();
        }

        private static void Pairs(Collider[] a, Collider[] b, bool ignore)
        {
            if (a == null || b == null) return;
            foreach (Collider x in a)
            {
                if (x == null) continue;
                foreach (Collider y in b)
                {
                    if (y == null) continue;
                    Physics.IgnoreCollision(x, y, ignore);
                }
            }
        }

        private static void SetIgnore(Entry e, bool ignore)
        {
            Pairs(e.objCols, e.bodyCols, ignore);
            Pairs(e.objCols, e.pusherCols, ignore);
        }

        /// <summary>Every way an entry ends goes through here, so the holder's body always
        /// collides with the object again afterwards.</summary>
        private static void EndEntry(Entry e)
        {
            if (e == null || e.objCols == null) return;
            SetIgnore(e, false);
            e.objCols = null;
            e.bodyCols = null;
            e.pusherCols = null;
        }

        private static void RemoveEntry(int viewId)
        {
            if (entries.TryGetValue(viewId, out Entry e)) EndEntry(e);
            entries.Remove(viewId);
        }

        /// <summary>The longest the holder keeps streaming after letting go; normally it stops
        /// as soon as its copy is at rest (SimManager.TickAssistTail) and sends its final pose
        /// (then SimManager.TickAwaitHostLanding holds its sync until the host has landed).</summary>
        internal const float Tail = 4f;

        /// <summary>Client: the host is following what we hold, so WE are the reference —
        /// nothing on our side should steer a just-released object toward the host.</summary>
        internal static bool Active => On && hostSupports;

        /// <summary>Client: is THIS object streamed to the host? Never for a host-driven one
        /// (see <see cref="HostDrivenReason"/>) — those keep the ordinary non-assist behaviour.</summary>
        internal static bool For(SimManager.SimState st) => Active && st != null && !st.hostDriven;

        // components every valuable carries (or level/UI helpers) that are not behaviour scripts
        private static readonly HashSet<string> plainTypes = new HashSet<string>
        {
            "ValuableObject", "NotValuableObject", "ValuablePropSwitch", "ValuableExtracting",
            "ValuableDiscover", "ValuableDiscoverCustom", "ValuableDiscoverGraphic",
            "ValuableVolume", "ValuableVolumeDebugDisplay",
            // valuables whose script only plays sounds, particles or visual springs (read for
            // side effects, 1.8.1): nothing in them moves the body, so streaming them is safe.
            // The pills were the 1.8.0 playtest's "throws go all over the place" — left on the
            // old prediction only because the script's name contains "Valuable".
            "ValuablePills", "ValuableRattleSnake", "ValuableSprings", "ValuableSawBlade",
            "ValuableForeverCandle", "ValuableLevitationPotion", "ValuableSmallPotion",
            "ValuableDesertPopcornStand", "MoneyValuable", "MapValuable",
            // full audit (1.8.1): only explode / sparkle / talk when they BREAK, which the host
            // still detects itself (it keeps owning impacts), or only touch the holder's
            // camera, voice or screen. EnemyValuable is the enemy orb — the most thrown loot.
            "EnemyValuable", "EnemyValuableExplosion", // (1.9.6: just the explosion sound child)
            "SurplusValuable", "PowerCrystalValuable", "ValuableCamera",
            "ValuableTeethBot", "ValuableDesertSnowGlobe", "ValuableEyeOfOrpigox",
            "CrystalBallValuable", "MusicalValuableLogic", "ValuableSpiderPotion",
            // spawned loot that sprays, hurts, weighs or affects nearby players while held
            // or when broken — none writes to its own body; the host keeps running those
            // effects on its copy, which now sits where the holder has it (user OK, 1.8.1)
            "FireExtinguisherValuable", "FlamethrowerValuable", "JackhammerValuable",
            "SnakeInACanValuable", "ValuableDesertBirdCage", "ValuableDesertZeroGravCrystal",
            "ValuableLovePotion", "ValuableDesertExplosiveTowerDynamite", "ValuableScale",
            "ValuableWizardCrystal", "ValuableDesertEnergyCrystalChunk",
        };

        // trap valuables whose trap only animates a child mesh, plays sound or switches a hurt
        // collider (1.8.3; read for body writes): the Arctic Fan (FanTrap), clown, grandfather
        // clock, radio, TV, gramophone, monkey box. The traps that push themselves (animal
        // crate, bottle, chomp book, frog, music box, propane tank, toy monkey) stay host-driven.
        private static readonly HashSet<string> streamableTraps = new HashSet<string>
        {
            "FanTrap", "ClownTrap", "GrandfatherClockTrap", "TrapRadio", "TrapTV", "TrapGramophone", "MonkeyBox",
            // NOT the bare base class "Trap": the Arctic Fan carries one next to its FanTrap, so
            // it stays host-driven - which the author tested in 1.8.3 and found right (it pushes
            // objects and players and syncs properly). Left that way on purpose.
        };

        // item scripts that leave the body alone while held or in flight (1.8.1 audit).
        // ItemGrenade only zeroes velocity / teleports in GrenadeReset and TickEndRPC (after
        // the blast); the Explosive/Human variants push what they SPAWN. ItemEquippable's
        // inventory teleports and kinematic switch happen when equipped, which ends the
        // stream (Follow1 stops on a kinematic body) — weapons have streamed with it since
        // 1.6.0. Everything else an item can carry (drones, orbs, mines, staffs, tracker,
        // walkie-talkie, ladder, health pack, revive item...) orients or pushes itself.
        private static readonly HashSet<string> plainItemTypes = new HashSet<string>
        {
            "ItemAttributes", "ItemEquippable", "ItemToggle", "ItemBattery",
            "ItemInfoUI", "ItemInfoExtraUI", "ItemDeactivatedUntilLevel",
            "ItemLight", // the glow grenades carry (1.8.1 log: "not streamed (ItemLight)"); no body writes
            // drones: ItemDrone only moves itself in BeamDeployed/Attached, and the kind
            // scripts only make it weightless once activated (and push the TARGET). Off or held,
            // a drone is plain physics; switched on and out of our hand the client hands it
            // to the host (SimManager drone exemption + Abort), so the stream never overlaps it.
            "ItemDrone", "ItemDroneSounds", "ItemDroneTargetingCondition", "ItemDroneBattery",
            "ItemDroneFeather", "ItemDroneHeal", "ItemDroneIndestructible", "ItemDroneTorque",
            "ItemDroneZeroGravity",
            // orbs (1.8.3): every orb effect acts on the objects AROUND it (all skip the orb
            // itself); the orb is plain physics. What it affects is handed to the host while
            // it acts on it (SimManager orb exemption), since only the host runs the effect.
            "ItemOrb", "ItemOrbZeroGravity", "ItemOrbFeather", "ItemOrbMagnet", "ItemOrbTorque",
            "ItemOrbIndestructible", "ItemOrbHeal", "ItemOrbBattery",
            "ItemGrenade", "ItemGrenadeExplosive", "ItemGrenadeStun", "ItemGrenadeShockwave",
            "ItemGrenadeDuctTaped", "ItemGrenadeHuman",
            // 1.9.6 shop audit: none of these touch the body while it is held or flying.
            // ItemVolume: a size tag on every shop item (no code that moves anything).
            // ItemHealthPack: only its "full health" reject pops it (host, while toggled).
            // Mines: the host damps a released mine to 15% (replicated in LocalThrow) and runs a
            // switched-on mine itself (arming, sticking, the stun mine's flight) - a switched-on
            // mine out of our hand goes to the host (SimManager mine exemption).
            "ItemVolume", "ItemHealthPack", "ItemWalkieBox", // the box only spawns the two walkies (host) when it leaves the shop
            "ItemMine", "ItemMineExplosive", "ItemMineStun", "ItemMineTrigger", "ItemShockwave",
        };

        // grabbable objects that move themselves in host-only code but whose script name
        // does not say "Valuable" (found by the 1.8.1 audit; streamed by mistake before)
        private static readonly HashSet<string> selfMovingTypes = new HashSet<string>
        {
            "Larva", "MineCart", "RockSlideRock", "CosmeticWorldObject", "BotPhysicsController",
        };

        /// <summary>
        /// Why the host has to keep driving this object itself, or null if it is plain physics
        /// (carts, ordinary loot, props). Following replaces EVERYTHING the host does to a held
        /// object: it switches off the host's grab forces (which also carry the TurnXYZ
        /// straightening item scripts ask for) and overwrites both velocities every tick. Fine
        /// for plain objects. For a scripted one it erases, for every player:
        ///  - items: recoil, melee swing forces and the hold orientation — and a gadget whose
        ///    rotation we mirror FROM the host would chase its own echo;
        ///  - trap/scripted valuables: the host-only jolts, shakes and pulls (scream doll,
        ///    phone, ice saw, baby head...) that are the whole point of the trap.
        /// Those stay on the non-assist path, which is how they behave on a vanilla host.
        /// Errs toward "host-driven": a wrong yes only costs the assist on that object.
        /// </summary>
        internal static string HostDrivenReason(PhysGrabObject pgo, bool isCart)
        {
            if (pgo == null || isCart) return null;
            // A weapon is only ever streamed by a client running the game's weapon logic for
            // it (Instant Weapons): its copy is the complete one, recoil and swings included.
            if (pgo.GetComponentInChildren<ItemGun>(true) != null || pgo.GetComponentInChildren<ItemMelee>(true) != null)
            {
                return null;
            }
            if (pgo.GetComponentInParent<ItemAttributes>() != null)
            {
                // an item is streamed only when EVERY item script on it is known to leave the
                // body alone while it is held or flying (1.8.1 audit). Anything unexpected on
                // the prefab keeps the whole item host-driven, and the log names it.
                foreach (MonoBehaviour c in pgo.GetComponentsInChildren<MonoBehaviour>(true))
                {
                    if (c == null) continue;
                    string n = c.GetType().Name;
                    if (!n.StartsWith("Item") || plainItemTypes.Contains(n)) continue;
                    // upgrades only change the local player's grab distance while held
                    // (ItemUpgrade) and are used up on activation; "...Logic" scripts belong
                    // to the player, not the item
                    if (n.StartsWith("ItemUpgrade") && !n.EndsWith("Logic")) continue;
                    return n;
                }
                return null;
            }
            foreach (MonoBehaviour c in pgo.GetComponentsInChildren<MonoBehaviour>(true))
            {
                if (c == null) continue;
                string n = c.GetType().Name;
                if (c is Trap && !streamableTraps.Contains(n)) return n;
                if (plainTypes.Contains(n)) continue;
                if (streamableTraps.Contains(n)) continue;
                if (selfMovingTypes.Contains(n)) return n;
                if (n.Contains("Valuable") || n.StartsWith("Museum")) return n;
            }
            return null;
        }

        private static readonly Dictionary<int, Entry> entries = new Dictionary<int, Entry>();
        private static readonly List<int> dead = new List<int>();
        private static readonly RaiseEventOptions toHost = new RaiseEventOptions { Receivers = ReceiverGroup.MasterClient };
        private static bool hooked;
        private static float nextPropCheck;
        private static bool hostSupports;
        private static bool hostShots;
        private static bool hostMirror;
        /// <summary>The host sends its physics overrides (PhysMirror) — no local drone fallback needed.</summary>
        internal static bool HostMirrors => hostMirror;
        private static bool announcedHost, announcedClient;

        internal static bool On => Plugin.HostAssistEnabled != null && Plugin.HostAssistEnabled.Value;

        /// <summary>Client: the host will take our own gun shots (GunShots).</summary>
        internal static bool ShotsActive => On && hostShots;

        /// <summary>Host: we follow clients and take their shots.</summary>
        internal static bool HostServes => On && PhotonNetwork.IsMasterClient;

        /// <summary>Is anyone other than this player (actor number) grabbing the object?</summary>
        private static bool HeldByOtherThan(PhysGrabObject pgo, int actor)
        {
            List<PhysGrabber> grabbing = pgo.playerGrabbing;
            for (int i = 0; i < grabbing.Count; i++)
            {
                PhysGrabber g = grabbing[i];
                if (g != null && g.photonView != null && g.photonView.OwnerActorNr != actor) return true;
            }
            return false;
        }

        /// <summary>Is this player (actor number) grabbing the object on our side?</summary>
        internal static bool ActorHolds(PhysGrabObject pgo, int actor) => pgo != null && GrabberOf(pgo, actor) != null;

        /// <summary>Per frame, once Photon is up: hook the event, advertise, read the host's flag.</summary>
        internal static void FrameUpdate()
        {
            if (!Plugin.PhotonReady) return;
            if (!hooked)
            {
                hooked = true;
                PhotonNetwork.NetworkingClient.EventReceived += OnEvent;
            }
            if (Time.unscaledTime < nextPropCheck) return;
            nextPropCheck = Time.unscaledTime + 2f;
            hostSupports = false;
            hostShots = false;
            hostMirror = false;
            if (!PhotonNetwork.InRoom) return;
            // Advertise what we speak — and 0 when switched off, so nobody keeps treating a
            // host that turned it off as one that follows them.
            Player me = PhotonNetwork.LocalPlayer;
            int mine = On ? Protocol : 0;
            if (me != null && ProtocolOf(me) != mine && (mine != 0 || me.CustomProperties.ContainsKey(Prop)))
            {
                me.SetCustomProperties(new Hashtable { { Prop, mine } });
            }
            if (!On) return;
            Player host = PhotonNetwork.MasterClient;
            hostSupports = host != null && !host.IsLocal && ProtocolOf(host) >= StreamProtocol;
            hostShots = hostSupports && ProtocolOf(host) >= ShotProtocol;
            hostMirror = hostSupports && ProtocolOf(host) >= MirrorProtocol;
            if (hostSupports && !announcedClient)
            {
                announcedClient = true;
                Plugin.Log.LogInfo("[assist] the host has NetworkingRefreshed — Host Assist is on: what you hold is streamed to it.");
            }
        }

        // ---- client: send what we hold ----

        /// <summary>One sample of our copy, stamped with the server clock. The stream itself may
        /// drop packets; the release moment (forceReliable), the final pose and an abort must
        /// arrive.</summary>
        internal static void ClientSend(SimManager.SimState st, byte flags, bool forceReliable = false)
        {
            if (!On || !hostSupports || st == null || st.rb == null || st.viewId == 0 || st.isHinge) return;
            if (st.hostDriven) return; // the host runs logic on it that we do not: it must not follow us
            Rigidbody rb = st.rb;
            bool kin = rb.isKinematic;
            object[] data =
            {
                st.viewId, PhotonNetwork.ServerTimestamp, rb.position, rb.rotation,
                kin ? Vector3.zero : rb.velocity, kin ? Vector3.zero : rb.angularVelocity, flags,
            };
            bool reliable = forceReliable || (flags != Held && flags != Released);
            PhotonNetwork.RaiseEvent(EventCode, data, toHost, reliable ? SendOptions.SendReliable : SendOptions.SendUnreliable);
        }

        // ---- host: receive ----

        private static void OnEvent(EventData ev)
        {
            if (ev.Code == PhysMirror.EventCode)
            {
                try { PhysMirror.OnEvent(ev); }
                catch (Exception ex) { if (Plugin.VerboseLogging.Value) Plugin.Log.LogWarning($"[physmirror] bad event: {ex.Message}"); }
                return;
            }
            if (ev.Code == GunShots.EventCode)
            {
                try { GunShots.OnShotEvent(ev); }
                catch (Exception ex) { if (Plugin.VerboseLogging.Value) Plugin.Log.LogWarning($"[shot] bad event: {ex.Message}"); }
                return;
            }
            if (ev.Code != EventCode || !On || !PhotonNetwork.IsMasterClient) return;
            try
            {
                if (!(ev.CustomData is object[] d) || d.Length < 7) return;
                if (!(d[0] is int viewId) || !(d[1] is int stamp) || !(d[2] is Vector3 pos) || !(d[3] is Quaternion rot)
                    || !(d[4] is Vector3 vel) || !(d[5] is Vector3 angVel) || !(d[6] is byte flags)) return;
                if (!Finite(pos) || !Finite(vel) || !Finite(angVel) || float.IsNaN(rot.w)) return;
                float q = rot.x * rot.x + rot.y * rot.y + rot.z * rot.z + rot.w * rot.w;
                if (q < 0.8f || q > 1.2f) return;
                rot = Quaternion.Normalize(rot);

                if ((flags & Abort) != 0)
                {
                    if (entries.TryGetValue(viewId, out Entry gone) && gone.actor == ev.Sender) RemoveEntry(viewId);
                    return;
                }

                if (!entries.TryGetValue(viewId, out Entry e) || e.actor != ev.Sender)
                {
                    EndEntry(e); // another player's hold of it ends here
                    PhotonView view = PhotonView.Find(viewId);
                    PhysGrabObject pgo = view != null ? view.GetComponent<PhysGrabObject>() : null;
                    if (pgo == null || pgo.rb == null) return;
                    // 1.9.7: no second opinion on WHAT may be streamed. Every client that speaks
                    // this event checks HostDrivenReason itself, and that list grows: an older
                    // host silently refused what a newer client streamed (mines, health packs),
                    // while the client waited out the whole release for a landing that never came.
                    e = new Entry
                    {
                        pgo = pgo, actor = ev.Sender,
                        isCart = pgo.GetComponent<PhysGrabCart>() != null,
                        det = pgo.GetComponent<PhysGrabObjectImpactDetector>(),
                    };
                    entries[viewId] = e;
                    if (!announcedHost)
                    {
                        announcedHost = true;
                        Plugin.Log.LogInfo("[assist] hosting: a client is streaming held objects — following them.");
                    }
                }

                // (only a sample NEWER than what we have: a late one from before the release
                // would otherwise throw the release and its path away - 1.9.6 audit)
                if (flags == Held && (e.released || e.hasFinal) && (!e.hasStamp || unchecked(stamp - e.lastStamp) > 0))
                {
                    // picked up again: a new hold, a new path
                    e.released = false;
                    e.hasFinal = false;
                    e.count = 0;
                    e.hasStamp = false;
                }
                if ((flags & Released) != 0 && !e.released)
                {
                    e.released = true;
                    e.releasedAt = Time.unscaledTime;
                }

                Sample s = new Sample
                {
                    t = stamp,
                    pos = pos,
                    rot = rot,
                    vel = Vector3.ClampMagnitude(vel, MaxSpeed),
                    angVel = Vector3.ClampMagnitude(angVel, MaxSpeed),
                };
                NoteTiming(e, stamp);
                Insert(e, s);
                e.lastHeard = Time.unscaledTime;

                if ((flags & Final) != 0)
                {
                    e.hasFinal = true;
                    e.final = s;
                    e.finalSleeping = (flags & Sleeping) != 0;
                    e.finalArrived = Time.unscaledTime;
                    e.released = true;
                }
            }
            catch (Exception ex)
            {
                if (Plugin.VerboseLogging.Value) Plugin.Log.LogWarning($"[assist] bad event: {ex.Message}");
            }
        }

        private static bool Finite(Vector3 v)
        {
            return !float.IsNaN(v.x) && !float.IsNaN(v.y) && !float.IsNaN(v.z)
                && !float.IsInfinity(v.x) && !float.IsInfinity(v.y) && !float.IsInfinity(v.z);
        }

        /// <summary>How late samples arrive and how unevenly — the replay plays this far behind.</summary>
        private static void NoteTiming(Entry e, int stamp)
        {
            float transit = unchecked(PhotonNetwork.ServerTimestamp - stamp);
            if (transit > -200f && transit < 2000f)
            {
                if (float.IsNaN(e.transit) || transit < e.transit) e.transit = transit;
                else e.transit += (transit - e.transit) * 0.01f; // let a route that got slower win, slowly
                e.jitter += (Mathf.Abs(transit - e.transit) - e.jitter) * 0.1f;
            }
            if (e.hasStamp)
            {
                float gap = unchecked(stamp - e.lastStamp);
                if (gap > 0f && gap < 500f) e.interval += (gap - e.interval) * 0.1f;
            }
            if (!e.hasStamp || unchecked(stamp - e.lastStamp) > 0)
            {
                e.lastStamp = stamp;
                e.hasStamp = true;
            }
        }

        /// <summary>Keeps the buffer in time order (unreliable samples can arrive out of order).</summary>
        private static void Insert(Entry e, Sample s)
        {
            int i = e.count;
            while (i > 0 && unchecked(e.buf[i - 1].t - s.t) > 0) i--;
            if (i > 0 && e.buf[i - 1].t == s.t)
            {
                e.buf[i - 1] = s; // same moment (the reliable copy of a release): keep one
                return;
            }
            if (e.count == BufferSize)
            {
                if (i == 0) return; // older than everything we keep
                Array.Copy(e.buf, 1, e.buf, 0, BufferSize - 1);
                e.count--;
                i--;
            }
            Array.Copy(e.buf, i, e.buf, i + 1, e.count - i);
            e.buf[i] = s;
            e.count++;
        }

        /// <summary>Server time (ms) the replay shows now: one transit behind, plus a cushion so
        /// the next sample has normally arrived before it is needed.</summary>
        private static int RenderStamp(Entry e)
        {
            float cushion = Mathf.Clamp(e.interval + 2f * e.jitter, 30f, 150f);
            // transit can measure slightly negative (each side's estimate of the server clock is
            // a few ms off); it still lines the replay up behind the newest sample, so no clamp
            float delay = (float.IsNaN(e.transit) ? 0f : e.transit) + cushion;
            return unchecked(PhotonNetwork.ServerTimestamp - Mathf.RoundToInt(delay));
        }

        /// <summary>The holder's state at server time t: interpolated between the samples around
        /// it (curved along both velocities), or carried forward briefly past the newest one.</summary>
        private static bool StateAt(Entry e, int t, out Vector3 pos, out Quaternion rot, out Vector3 vel, out Vector3 angVel)
        {
            pos = Vector3.zero; rot = Quaternion.identity; vel = Vector3.zero; angVel = Vector3.zero;
            if (e.count == 0) return false;
            Sample first = e.buf[0];
            if (e.count == 1 || unchecked(t - first.t) <= 0)
            {
                pos = first.pos; rot = first.rot; vel = first.vel; angVel = first.angVel;
                return true;
            }
            Sample last = e.buf[e.count - 1];
            int past = unchecked(t - last.t);
            if (past >= 0)
            {
                float ahead = Mathf.Min(past, 100) / 1000f; // never guess more than 0.1s ahead
                pos = last.pos + last.vel * ahead;
                float deg = last.angVel.magnitude * ahead * Mathf.Rad2Deg;
                rot = deg > 0.01f ? Quaternion.AngleAxis(deg, last.angVel.normalized) * last.rot : last.rot;
                vel = last.vel; angVel = last.angVel;
                return true;
            }
            int i = 1;
            while (i < e.count - 1 && unchecked(e.buf[i].t - t) < 0) i++;
            Sample a = e.buf[i - 1], b = e.buf[i];
            float span = unchecked(b.t - a.t) / 1000f;
            float u = span > 0.0001f ? Mathf.Clamp01(unchecked(t - a.t) / 1000f / span) : 1f;
            // cubic Hermite through both positions with both velocities as tangents
            float u2 = u * u, u3 = u2 * u;
            float h00 = 2f * u3 - 3f * u2 + 1f, h10 = u3 - 2f * u2 + u, h01 = -2f * u3 + 3f * u2, h11 = u3 - u2;
            pos = h00 * a.pos + h10 * span * a.vel + h01 * b.pos + h11 * span * b.vel;
            Vector3 straight = Vector3.Lerp(a.pos, b.pos, u);
            if ((pos - straight).sqrMagnitude > (b.pos - a.pos).sqrMagnitude + 0.04f) pos = straight; // a bounce between samples: no wild curve
            rot = Quaternion.Slerp(a.rot, b.rot, u);
            vel = Vector3.Lerp(a.vel, b.vel, u);
            angVel = Vector3.Lerp(a.angVel, b.angVel, u);
            return true;
        }

        private static PhysGrabber GrabberOf(PhysGrabObject pgo, int actor)
        {
            List<PhysGrabber> grabbing = pgo.playerGrabbing;
            for (int i = 0; i < grabbing.Count; i++)
            {
                PhysGrabber g = grabbing[i];
                if (g != null && g.photonView != null && g.photonView.OwnerActorNr == actor) return g;
            }
            return null;
        }

        // ---- host: follow ----

        /// <summary>Host, every physics tick: move each streamed object along its holder's path.</summary>
        internal static void HostTick()
        {
            PhysMirror.HostTick();
            if (entries.Count == 0) return;
            if (!On || !PhotonNetwork.IsMasterClient)
            {
                foreach (Entry e in entries.Values) EndEntry(e);
                entries.Clear();
                return;
            }
            dead.Clear();
            float now = Time.fixedTime;
            foreach (KeyValuePair<int, Entry> kv in entries)
            {
                Entry e = kv.Value;
                if (e.doneAt == now) continue; // already followed this tick (detector postfix / CartSteer)
                // objects with a running impact detector are followed from its postfix
                // (AfterImpactDetector); this loop only covers the rest, and takes over if
                // the detector stopped ticking (disabled object)
                if (!e.isCart && e.det != null && e.det.isActiveAndEnabled && now - e.doneAt <= Time.fixedDeltaTime * 1.5f) continue;
                e.doneAt = now;
                if (!Follow1(e)) dead.Add(kv.Key);
            }
            foreach (int id in dead) RemoveEntry(id);
        }

        /// <summary>The host's CartSteer rewrites a handle-held cart's velocity every tick
        /// toward a point behind where the HOST sees the player (always late) — it simply
        /// overwrote the assist in 1.5.0. Called right after it, so the holder's path has the
        /// last word.</summary>
        internal static void AfterCartSteer(PhysGrabCart cart)
        {
            if (entries.Count == 0 || cart == null || !On || !PhotonNetwork.IsMasterClient) return;
            foreach (KeyValuePair<int, Entry> kv in entries)
            {
                Entry e = kv.Value;
                if (e.pgo != null && e.pgo.gameObject == cart.gameObject)
                {
                    e.doneAt = Time.fixedTime; // HostTick: not again this tick
                    if (!Follow1(e)) RemoveEntry(kv.Key); // finished here: not again in HostTick
                    return;
                }
            }
        }

        /// <summary>Host, prefix of CartSteer: remember the velocity the physics step left on a
        /// followed cart before the steering overwrites it (Follow1's blocked check).</summary>
        internal static void BeforeCartSteer(PhysGrabCart cart)
        {
            if (entries.Count == 0 || cart == null || !On || !PhotonNetwork.IsMasterClient) return;
            foreach (Entry e in entries.Values)
            {
                if (e.pgo != null && e.pgo.rb != null && e.pgo.gameObject == cart.gameObject)
                {
                    e.postStepVel = e.pgo.rb.velocity;
                    e.postStepAt = Time.fixedTime;
                    return;
                }
            }
        }

        /// <summary>One tick of following. Returns false when the entry is finished.</summary>
        private static bool Follow1(Entry e)
        {
            float now = Time.unscaledTime;
            bool hadCmd = e.hasCmd;
            Vector3 lastIntended = e.intendedVel;
            e.hasCmd = false;
            if (e.pgo == null || e.pgo.rb == null) return false;
            Rigidbody rb = e.pgo.rb;

            // the final pose arrived and the replay has caught up with it (or it is overdue):
            // put the host copy exactly where the holder's came to rest
            if (e.hasFinal)
            {
                int render = RenderStamp(e);
                if (unchecked(render - e.final.t) >= 0 || now - e.finalArrived > 1f)
                {
                    Land(e, rb);
                    return false;
                }
            }

            if (now - e.lastHeard > Forget) return false;
            if (now - e.lastHeard > Stale && !e.hasFinal) return true;   // stream paused: host physics alone
            if (rb.isKinematic) return !e.released;                    // deactivated / owned by a game system

            PhysGrabber grabber = GrabberOf(e.pgo, e.actor);
            if (grabber == null)
            {
                // the holder's grab has not reached us yet: wait for it
                if (!e.released) return true;
                // only the player who just let go may keep moving it, and only while nobody
                // else has picked it up
                if (e.pgo.playerGrabbing.Count > 0 || now - e.releasedAt > Tail + 1f) return false;
            }

            // 1.9.2: someone else holds it too (the host player, or a third player). Following
            // would override their pull and hand the object to the streaming client; the
            // game's own physics adds every grab together, which is right for a shared hold.
            // The client hands it back too (SimManager shared-hold exemption + Abort).
            if (HeldByOtherThan(e.pgo, e.actor)) return true;

            // where the holder's copy was one transit + cushion ago, one tick ahead (the
            // velocities set now act over the coming physics step)
            int target = unchecked(RenderStamp(e) + Mathf.RoundToInt(Time.fixedDeltaTime * 1000f));
            if (!StateAt(e, target, out Vector3 pos, out Quaternion rot, out Vector3 vel, out Vector3 angVel)) return true;

            Vector3 gap = pos - rb.position;
            if (gap.sqrMagnitude > MaxGap * MaxGap) return true;       // snagged or bogus: host physics wins

            // our path replaces the host's lagged copy of that player's grab pull
            if (grabber != null)
            {
                grabber.OverridePhysGrabForcesDisable(0.1f);
                IgnoreHolder(e, grabber);
            }

            Vector3 v = Vector3.ClampMagnitude(vel + gap * Follow, MaxSpeed);

            // Blocked on the host by something the holder's copy did not meet (a door that is
            // already open on the holder's screen but still shut here): the last step took a
            // real bite out of the velocity we set. Re-imposing the full velocity every tick
            // makes the object an unstoppable ram — the 1.8.1 session's cart tore a door off
            // its hinges, and the game then deletes a broken door on its next hard hit. While
            // blocked, push like a grab does: a bounded change per tick.
            // a cart's velocity has been rewritten by CartSteer by now: use what the physics
            // step left, captured just before it (BeforeCartSteer)
            Vector3 actual = e.isCart && e.postStepAt == Time.fixedTime ? e.postStepVel : rb.velocity;
            if (hadCmd && (actual - lastIntended).magnitude > BlockedDv) e.blockedUntil = now + BlockedHold;
            if (now < e.blockedUntil)
            {
                v = actual + Vector3.ClampMagnitude(v - actual, BlockedPush);
            }

            e.intendedVel = v; // what the body should have after the step (TellDetector)
            if (rb.useGravity) v -= Physics.gravity * Time.fixedDeltaTime; // the step adds it back
            rb.velocity = v;

            (rot * Quaternion.Inverse(rb.rotation)).ToAngleAxis(out float angle, out Vector3 axis);
            if (angle > 180f) angle -= 360f;
            Vector3 turn = Vector3.zero;
            if (Mathf.Abs(angle) > 0.01f && !float.IsNaN(axis.x) && !float.IsInfinity(axis.x))
            {
                turn = axis * (angle * Mathf.Deg2Rad * Follow);
            }
            rb.angularVelocity = Vector3.ClampMagnitude(angVel + turn, MaxSpeed);
            e.intendedAng = rb.angularVelocity;
            e.hasCmd = true;

            if (!e.announced && Plugin.VerboseLogging.Value)
            {
                e.announced = true;
                Plugin.Log.LogInfo($"[assist] hosting: following {e.pgo.name} (actor {e.actor}) " +
                    $"{(float.IsNaN(e.transit) ? 0f : e.transit):F0}ms transit + {Mathf.Clamp(e.interval + 2f * e.jitter, 30f, 150f):F0}ms cushion");
            }
            return true;
        }

        private static void Land(Entry e, Rigidbody rb)
        {
            if (rb.isKinematic) return; // a game system owns it now
            if (e.pgo.playerGrabbing.Count > 0 && GrabberOf(e.pgo, e.actor) == null) return; // someone else has it
            float moved = Vector3.Distance(rb.position, e.final.pos);
            float turned = Quaternion.Angle(rb.rotation, e.final.rot);
            if (moved > MaxGap) return; // that far apart something else happened on the host: leave it be
            rb.position = e.final.pos;
            rb.rotation = e.final.rot;
            e.pgo.transform.SetPositionAndRotation(e.final.pos, e.final.rot);
            rb.velocity = e.final.vel;
            rb.angularVelocity = e.final.angVel;
            if (e.finalSleeping) rb.Sleep();
            // the snap itself is not an impact either
            e.intendedVel = e.final.vel;
            e.intendedAng = e.final.angVel;
            e.hasCmd = true;
            TellDetector(e);
            if (Plugin.VerboseLogging.Value)
            {
                Plugin.Log.LogInfo($"[assist] hosting: {e.pgo.name} landed on the holder's final pose " +
                    $"({moved * 100f:F0}cm / {turned:F0} deg from the replay)");
            }
        }
    }
}
