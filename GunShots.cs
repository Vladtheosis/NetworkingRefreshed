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
    /// Shooter-side gun shots (1.8.0). Needs Instant Weapons on the shooter and a host with
    /// RevivalSync 1.8+ and Host Assist on; anything else keeps the game's own shots.
    ///
    /// The game fires a gun on the HOST: the shooter's E press travels to the host, the host
    /// raycasts from ITS copy of the muzzle and broadcasts the shot. So a shot came a round
    /// trip late and went where the gun pointed on the host a moment earlier — not where the
    /// shooter was aiming.
    ///
    /// Now, on the press, the shooter:
    ///  1. fires the bullets itself, from its own muzzle (spread included) — what is under
    ///     the crosshair is what gets hit;
    ///  2. sends the result to the host, just ahead of the game's own press message;
    ///  3. plays the shot right away by running the game's own shot effects locally (sound,
    ///     flash, recoil, bullet lines, impact) — and skips the host's copy when it arrives.
    /// The host still decides: when its own shot code runs it checks the result (the sender
    /// holds the gun and pulled the trigger, the muzzle is where the host's copy is, every
    /// hit is in range and inside the gun's spread) and only then uses the shooter's hit
    /// points for its bullets. Damage, battery and state stay entirely with the host.
    ///
    /// A hit on a networked object (an enemy, mostly) is sent relative to that object, so the
    /// host's bullet lands on its own copy of the enemy, not on the empty spot where the
    /// shooter saw it a moment late.
    ///
    /// Only single-shot bullet guns (pistol, shotgun, tranq gun). The revolver has its own
    /// trigger logic and the laser is a beam — both keep the game's behaviour.
    /// </summary>
    internal static class GunShots
    {
        internal const byte EventCode = 189;

        private const float ResultMaxAge = 1f;    // a shot result the host has not used by then is dropped
        private const float MaxOriginError = 4f;  // shooter's muzzle vs the host's copy of it (m)
        private const float RangeSlack = 1f;
        private const float SpreadSlackDeg = 3f;
        private const float MaxAnchorShift = 3f;  // an anchored hit may move this far with its target (m)
        private const float PredMaxAge = 1.5f;    // the host's echo of our shot must come by then
        private const int MaxBullets = 32;

        private sealed class Pred
        {
            public float time;
            public int shootLeft;
            public int bulletsLeft;
            public float cooldownUntil;
        }

        private sealed class Result
        {
            public int actor;
            public float time;
            public Vector3 origin, fwd;
            public int n;
            public int[] flags;    // 1 = hit something, 2 = hit a surface, 4 = anchored to a networked object
            public int[] anchor;   // that object's view id
            public Vector3[] end;  // world hit point on the shooter's screen
            public Vector3[] local;// the hit point in the anchor object's own frame
        }

        private static readonly Dictionary<int, Pred> preds = new Dictionary<int, Pred>();
        private static readonly Dictionary<int, Result> results = new Dictionary<int, Result>();
        private static readonly RaiseEventOptions toHost = new RaiseEventOptions { Receivers = ReceiverGroup.MasterClient };
        private static bool predicting;
        private static Result active;
        private static int activeIndex;

        private static AccessTools.FieldRef<ItemGun, ItemGun.State> gunState;
        private static AccessTools.FieldRef<ItemBattery, int> batteryBars;
        private static AccessTools.FieldRef<ItemToggle, int> togglePlayer;
        private static bool refsTried, refsOk;

        private static bool Refs()
        {
            if (refsTried) return refsOk;
            refsTried = true;
            try
            {
                gunState = AccessTools.FieldRefAccess<ItemGun, ItemGun.State>("stateCurrent");
                batteryBars = AccessTools.FieldRefAccess<ItemBattery, int>("batteryLifeInt");
                togglePlayer = AccessTools.FieldRefAccess<ItemToggle, int>("playerTogglePhotonID");
                refsOk = true;
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning($"[shot] gun internals changed — shooter-side shots stay off: {e.Message}");
            }
            return refsOk;
        }

        private static bool Fin(Vector3 v)
        {
            return !float.IsNaN(v.x) && !float.IsNaN(v.y) && !float.IsNaN(v.z)
                && !float.IsInfinity(v.x) && !float.IsInfinity(v.y) && !float.IsInfinity(v.z);
        }

        // ---- shooter ----

        /// <summary>Prefix of ItemToggle.ToggleItem: the game is about to send our E press.</summary>
        internal static void OnLocalToggle(ItemToggle toggle, int player)
        {
            try
            {
                if (toggle == null || !GameManager.Multiplayer() || PhotonNetwork.IsMasterClient || !HostAssist.ShotsActive) return;
                if (PlayerAvatar.instance == null || player != SemiFunc.PhotonViewIDPlayerAvatarLocal()) return;
                ItemGun gun = toggle.GetComponent<ItemGun>();
                if (gun == null || !gun.hasOneShot || gun.GetComponent<ItemGunRevolver>() != null) return;
                PhotonView gunView = gun.GetComponent<PhotonView>();
                if (gun.gunMuzzle == null || gun.bulletPrefab == null || gunView == null || !Refs()) return;
                PhysGrabObject pgo = gun.GetComponent<PhysGrabObject>();
                SimManager.SimState st = SimManager.StateOf(pgo);
                if (st == null || !st.weapon || !st.localGrab || st.viewId == 0 || !HostAssist.For(st)) return;
                // the host only fires from Idle (and a press while it reloads is swallowed)
                if (gunState(gun) != ItemGun.State.Idle) return;
                ItemBattery battery = gun.GetComponent<ItemBattery>();
                if (battery == null || batteryBars(battery) <= 0) return;
                float now = Time.unscaledTime;
                if (preds.TryGetValue(st.viewId, out Pred p) && now < p.cooldownUntil) return;

                // 1. our own bullets, from our own muzzle — the game's shot code, our numbers
                int n = Mathf.Clamp(gun.numberOfBullets, 1, MaxBullets);
                Vector3 origin = gun.gunMuzzle.position;
                Vector3 fwd = gun.gunMuzzle.forward;
                int mask = (int)SemiFunc.LayerMaskGetVisionObstruct() + LayerMask.GetMask("Enemy");
                var ends = new Vector3[n];
                var surface = new bool[n];
                int[] ints = new int[2 + 2 * n];
                float[] floats = new float[6 + 6 * n];
                ints[0] = st.viewId;
                ints[1] = n;
                Put(floats, 0, origin);
                Put(floats, 3, fwd);
                for (int i = 0; i < n; i++)
                {
                    Vector3 dir = fwd;
                    if (gun.gunRandomSpread > 0f)
                    {
                        float tilt = UnityEngine.Random.Range(0f, gun.gunRandomSpread / 2f);
                        float spin = UnityEngine.Random.Range(0f, 360f);
                        Vector3 side = Vector3.Cross(dir, UnityEngine.Random.onUnitSphere).normalized;
                        dir = (Quaternion.AngleAxis(spin, dir) * Quaternion.AngleAxis(tilt, side) * dir).normalized;
                    }
                    int flags = 0, anchor = 0;
                    Vector3 local = Vector3.zero;
                    if (Physics.Raycast(origin, dir, out RaycastHit hit, gun.gunRange, mask))
                    {
                        ends[i] = hit.point;
                        surface[i] = true;
                        flags = 1 | 2;
                        PhotonView view = hit.collider != null ? hit.collider.GetComponentInParent<PhotonView>() : null;
                        if (view != null && view.ViewID != 0 && view.ViewID != st.viewId)
                        {
                            anchor = view.ViewID;
                            local = view.transform.InverseTransformPoint(hit.point);
                            flags |= 4;
                        }
                    }
                    else
                    {
                        // the game's miss: the line goes the full range straight ahead
                        ends[i] = origin + fwd * gun.gunRange;
                        flags = 1;
                    }
                    ints[2 + 2 * i] = flags;
                    ints[3 + 2 * i] = anchor;
                    Put(floats, 6 + 6 * i, ends[i]);
                    Put(floats, 9 + 6 * i, local);
                }

                // 2. to the host, reliably and ahead of the game's own press message (same
                // reliable channel, so it arrives first)
                PhotonNetwork.RaiseEvent(EventCode, new object[] { ints, floats }, toHost, SendOptions.SendReliable);

                // 3. play it now with the game's own effects; the host's copy will be skipped
                if (p == null)
                {
                    p = new Pred();
                    preds[st.viewId] = p;
                }
                p.time = now;
                p.shootLeft = 1;
                p.bulletsLeft = n;
                p.cooldownUntil = now + Mathf.Max(0.15f, gun.shootCooldown) + 0.1f;
                var info = new PhotonMessageInfo(PhotonNetwork.MasterClient, PhotonNetwork.ServerTimestamp, gunView);
                int shooter = PlayerAvatar.instance.photonView != null ? PlayerAvatar.instance.photonView.ViewID : -1;
                predicting = true;
                try
                {
                    gun.ShootRPC(info);
                    for (int i = 0; i < n; i++) gun.ShootBulletRPC(ends[i], true, shooter, surface[i], info);
                }
                finally
                {
                    predicting = false;
                }
                if (Plugin.VerboseLogging.Value)
                {
                    Plugin.Log.LogInfo($"[shot] {pgo.name}: fired on our side ({n} bullet{(n == 1 ? "" : "s")}), sent to the host");
                }
            }
            catch (Exception e)
            {
                predicting = false;
                if (Plugin.VerboseLogging.Value) Plugin.Log.LogWarning($"[shot] local shot failed: {e.Message}");
            }
        }

        private static Pred PredOf(ItemGun gun)
        {
            int id = ViewIdOf(gun);
            if (preds.Count == 0 || id == 0) return null;
            if (!preds.TryGetValue(id, out Pred p)) return null;
            if (Time.unscaledTime - p.time > PredMaxAge)
            {
                p.shootLeft = 0;
                p.bulletsLeft = 0;
            }
            return p;
        }

        /// <summary>Client: is this ShootRPC from the host the copy of a shot we already played?</summary>
        internal static bool ConsumeShootEcho(ItemGun gun)
        {
            if (predicting) return false;
            Pred p = PredOf(gun);
            if (p == null || p.shootLeft <= 0) return false;
            p.shootLeft--;
            return true;
        }

        /// <summary>Client: ... and this ShootBulletRPC one of its bullets?</summary>
        internal static bool ConsumeBulletEcho(ItemGun gun)
        {
            if (predicting) return false;
            Pred p = PredOf(gun);
            if (p == null || p.shootLeft > 0 || p.bulletsLeft <= 0) return false;
            p.bulletsLeft--;
            return true;
        }

        /// <summary>The host clicked empty instead of firing: nothing of ours is coming back.</summary>
        internal static void OnHostDryFire(ItemGun gun)
        {
            Pred p = PredOf(gun);
            if (p == null) return;
            if (p.shootLeft > 0 && Plugin.VerboseLogging.Value)
            {
                Plugin.Log.LogInfo($"[shot] {gun.name}: the host dry-fired instead of shooting (our shot was shown but did not happen)");
            }
            p.shootLeft = 0;
            p.bulletsLeft = 0;
        }

        private static int ViewIdOf(ItemGun gun)
        {
            PhotonView v = gun != null ? gun.GetComponent<PhotonView>() : null;
            return v != null ? v.ViewID : 0;
        }

        private static void Put(float[] a, int i, Vector3 v)
        {
            a[i] = v.x; a[i + 1] = v.y; a[i + 2] = v.z;
        }

        private static Vector3 Get(float[] a, int i)
        {
            return new Vector3(a[i], a[i + 1], a[i + 2]);
        }

        // ---- host ----

        /// <summary>Host: a shooter's result arrived (dispatched from HostAssist's event hook).</summary>
        internal static void OnShotEvent(EventData ev)
        {
            if (!PhotonNetwork.IsMasterClient || !HostAssist.HostServes) return;
            if (!(ev.CustomData is object[] d) || d.Length < 2 || !(d[0] is int[] ints) || !(d[1] is float[] floats)) return;
            if (ints.Length < 2) return;
            int viewId = ints[0], n = ints[1];
            if (n < 1 || n > MaxBullets || ints.Length != 2 + 2 * n || floats.Length != 6 + 6 * n) return;
            for (int i = 0; i < floats.Length; i++)
            {
                if (float.IsNaN(floats[i]) || float.IsInfinity(floats[i])) return;
            }
            var r = new Result
            {
                actor = ev.Sender,
                time = Time.unscaledTime,
                origin = Get(floats, 0),
                fwd = Get(floats, 3),
                n = n,
                flags = new int[n],
                anchor = new int[n],
                end = new Vector3[n],
                local = new Vector3[n],
            };
            float len = r.fwd.magnitude;
            if (len < 0.5f || len > 1.5f) return;
            r.fwd /= len;
            for (int i = 0; i < n; i++)
            {
                r.flags[i] = ints[2 + 2 * i];
                r.anchor[i] = ints[3 + 2 * i];
                r.end[i] = Get(floats, 6 + 6 * i);
                r.local[i] = Get(floats, 9 + 6 * i);
            }
            results[viewId] = r;
        }

        /// <summary>Host, start of its own ShootRPC: use the shooter's result if it checks out.</summary>
        internal static void HostShootBegin(ItemGun gun)
        {
            active = null;
            activeIndex = 0;
            int id = results.Count == 0 ? 0 : ViewIdOf(gun);
            if (id == 0 || !results.TryGetValue(id, out Result r)) return;
            results.Remove(id);
            string why = Check(gun, r);
            if (why != null)
            {
                if (Plugin.VerboseLogging.Value)
                {
                    Plugin.Log.LogInfo($"[shot] hosting: {gun.name}: shooter's result refused ({why}) — using our own raycast");
                }
                return;
            }
            active = r;
        }

        internal static void HostShootEnd()
        {
            if (active != null && Plugin.VerboseLogging.Value)
            {
                Plugin.Log.LogInfo($"[shot] hosting: {active.n} bullet(s) placed where the shooter (actor {active.actor}) aimed");
            }
            active = null;
            activeIndex = 0;
        }

        private static string Check(ItemGun gun, Result r)
        {
            if (!HostAssist.HostServes) return "Host Assist off";
            if (!Refs()) return "internals";
            if (Time.unscaledTime - r.time > ResultMaxAge) return "too old";
            PhysGrabObject pgo = gun.GetComponent<PhysGrabObject>();
            if (pgo == null || !HostAssist.ActorHolds(pgo, r.actor)) return "the sender does not hold it";
            ItemToggle toggle = gun.GetComponent<ItemToggle>();
            PlayerAvatar presser = toggle != null ? SemiFunc.PlayerAvatarGetFromPhotonID(togglePlayer(toggle)) : null;
            if (presser == null || presser.photonView == null || presser.photonView.OwnerActorNr != r.actor) return "someone else pulled the trigger";
            if (r.n > Mathf.Max(1, gun.numberOfBullets)) return "too many bullets";
            if (gun.gunMuzzle == null || (gun.gunMuzzle.position - r.origin).sqrMagnitude > MaxOriginError * MaxOriginError) return "muzzle too far from our copy";
            float range = gun.gunRange + RangeSlack;
            float spread = gun.gunRandomSpread * 0.5f + SpreadSlackDeg;
            for (int i = 0; i < r.n; i++)
            {
                Vector3 shot = r.end[i] - r.origin;
                if (shot.sqrMagnitude > range * range) return "hit out of range";
                if (shot.sqrMagnitude > 0.25f && Vector3.Angle(shot, r.fwd) > spread) return "hit outside the spread";
            }
            return null;
        }

        /// <summary>Host, each bullet of its own ShootRPC: swap in the shooter's hit point.</summary>
        internal static void HostBullet(ItemGun gun, ref Vector3 end, ref bool hit, ref bool surfaceHit)
        {
            Result r = active;
            if (r == null || gun == null || activeIndex >= r.n) return;
            int i = activeIndex++;
            Vector3 point = r.end[i];
            if ((r.flags[i] & 4) != 0 && r.anchor[i] != 0)
            {
                // land on OUR copy of what the shooter hit (an enemy moved on since they saw it)
                PhotonView view = PhotonView.Find(r.anchor[i]);
                if (view != null)
                {
                    Vector3 onCopy = view.transform.TransformPoint(r.local[i]);
                    if (Fin(onCopy) && (onCopy - point).sqrMagnitude <= MaxAnchorShift * MaxAnchorShift) point = onCopy;
                }
            }
            if (!Fin(point)) return;
            end = point;
            hit = true;
            surfaceHit = (r.flags[i] & 2) != 0;
        }
    }
}
