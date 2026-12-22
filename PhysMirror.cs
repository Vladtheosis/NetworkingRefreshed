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
    /// 1.9.4: the host's physics OVERRIDES, mirrored onto the client's simulated copies.
    ///
    /// Every timed physics change in R.E.P.O. — PhysGrabObject.OverrideMass / OverrideDrag /
    /// OverrideAngularDrag / OverrideZeroGravity — is asked for by scripts that run ONLY on the
    /// host (almost every caller is master-gated; the timers themselves do run here for what we
    /// simulate, see CartAuthorityPatch). Vanilla never needed more: clients just show
    /// the host's copy. We simulate held and nearby objects ourselves, so our copies silently
    /// kept their normal weight, drag and gravity — the feather drone "doesn't work" on the
    /// Arctic Science Station (still full weight in our hand), and the same was true of the
    /// feather and zero-gravity drones and orbs, zero-gravity crystals, the cauldron, the wizard
    /// staff, cube of knowledge, egg, broom, and every other item that changes how something
    /// moves (57 scripts call these overrides).
    ///
    /// Instead of copying each item's script, the host tells clients the result: every 0.1s it
    /// lists objects with an override running and their effective mass / drag / angular drag /
    /// gravity (only changes are sent, plus a full refresh every 2s for late joiners). Clients
    /// apply exactly those fields to their own copy and restore them when the override ends.
    /// Needs the host to run 1.9.4+ (protocol 6); without it a client falls back to replicating
    /// the feather and zero-gravity drones itself (SimManager.DroneFallbackParams).
    /// </summary>
    internal static class PhysMirror
    {
        internal const byte EventCode = 190;
        internal const byte FMass = 1, FDrag = 2, FAngDrag = 4, FNoGravity = 8;

        private static AccessTools.FieldRef<PhysGrabObject, float> tMass, tDrag, tAng, tZeroG;
        private static AccessTools.FieldRef<RoundDirector, List<PhysGrabObject>> rdObjects;
        private static bool tried, ok;

        private struct Sent { public byte f; public float m, d, a; }
        private static readonly Dictionary<int, Sent> sent = new Dictionary<int, Sent>();
        private static readonly HashSet<int> seen = new HashSet<int>();
        private static readonly List<int> stale = new List<int>();
        private static readonly List<int> outIds = new List<int>();
        private static readonly List<byte> outFlags = new List<byte>();
        private static readonly List<float> outVals = new List<float>();
        private static float nextScan, nextFull;
        private static bool announced;

        private static bool Init()
        {
            if (tried) return ok;
            tried = true;
            try
            {
                tMass = AccessTools.FieldRefAccess<PhysGrabObject, float>("timerAlterMass");
                tDrag = AccessTools.FieldRefAccess<PhysGrabObject, float>("timerAlterDrag");
                tAng = AccessTools.FieldRefAccess<PhysGrabObject, float>("timerAlterAngularDrag");
                tZeroG = AccessTools.FieldRefAccess<PhysGrabObject, float>("timerZeroGravity");
                rdObjects = AccessTools.FieldRefAccess<RoundDirector, List<PhysGrabObject>>("physGrabObjects");
                ok = true;
            }
            catch (Exception e)
            {
                ok = false;
                Plugin.Log.LogWarning($"[physmirror] disabled (game internals changed): {e.Message}");
            }
            return ok;
        }

        // ---- host ----

        /// <summary>Host, every physics tick (cheap when nothing is overridden).</summary>
        internal static void HostTick()
        {
            if (!HostAssist.On || !PhotonNetwork.IsMasterClient || !PhotonNetwork.InRoom
                || PhotonNetwork.CurrentRoom == null || PhotonNetwork.CurrentRoom.PlayerCount < 2)
            {
                if (sent.Count > 0) sent.Clear();
                return;
            }
            float now = Time.unscaledTime;
            if (now < nextScan) return;
            nextScan = now + 0.1f;
            if (!Init()) return;
            RoundDirector rd = RoundDirector.instance;
            List<PhysGrabObject> list = rd != null ? rdObjects(rd) : null;
            if (list == null) return;
            bool full = now >= nextFull;
            if (full) nextFull = now + 2f;

            outIds.Clear(); outFlags.Clear(); outVals.Clear();
            seen.Clear();
            for (int i = 0; i < list.Count; i++)
            {
                PhysGrabObject pgo = list[i];
                if (pgo == null || pgo.rb == null) continue;
                int id = ViewIdOf(pgo);
                if (id == 0) continue; // 0 also marks doors/cabinets: clients never apply them (hinge logic owns them)
                byte f = 0;
                if (tMass(pgo) > 0f) f |= FMass;
                if (tDrag(pgo) > 0f) f |= FDrag;
                if (tAng(pgo) > 0f) f |= FAngDrag;
                if (tZeroG(pgo) > 0f) f |= FNoGravity;
                bool had = sent.TryGetValue(id, out Sent s);
                if (f == 0)
                {
                    if (had) { Add(id, 0, 0f, 0f, 0f); sent.Remove(id); }
                    continue;
                }
                seen.Add(id);
                Rigidbody rb = pgo.rb;
                float m = rb.mass, d = rb.linearDamping, a = rb.angularDamping;
                bool changed = !had || s.f != f || Mathf.Abs(s.m - m) > 0.01f
                    || Mathf.Abs(s.d - d) > 0.01f || Mathf.Abs(s.a - a) > 0.01f;
                if (changed || full)
                {
                    Add(id, f, m, d, a);
                    sent[id] = new Sent { f = f, m = m, d = d, a = a };
                }
            }
            // objects that left the list (destroyed, extracted) with an override still "sent"
            if (full && sent.Count > seen.Count)
            {
                stale.Clear();
                foreach (int id in sent.Keys) if (!seen.Contains(id)) stale.Add(id);
                foreach (int id in stale) { Add(id, 0, 0f, 0f, 0f); sent.Remove(id); }
            }
            if (outIds.Count == 0) return;
            PhotonNetwork.RaiseEvent(EventCode,
                new object[] { outIds.ToArray(), outFlags.ToArray(), outVals.ToArray() },
                new RaiseEventOptions { Receivers = ReceiverGroup.Others }, SendOptions.SendReliable);
            if (!announced && Plugin.VerboseLogging.Value)
            {
                announced = true;
                Plugin.Log.LogInfo($"[physmirror] hosting: sharing physics overrides with clients (first batch: {outIds.Count} object(s))");
            }
        }

        private static readonly Dictionary<PhysGrabObject, int> viewIds = new Dictionary<PhysGrabObject, int>();

        private static int ViewIdOf(PhysGrabObject pgo)
        {
            if (viewIds.TryGetValue(pgo, out int id)) return id;
            if (viewIds.Count > 2048) viewIds.Clear();
            PhotonView v = pgo.GetComponent<PhotonView>();
            bool hinge = pgo.GetComponent<PhysGrabHinge>() != null;
            id = v != null && !hinge ? v.ViewID : 0;
            // a view that has no id YET is asked again; only doors are 0 for good
            if (id != 0 || hinge) viewIds[pgo] = id;
            return id;
        }

        private static void Add(int id, byte f, float m, float d, float a)
        {
            outIds.Add(id); outFlags.Add(f);
            outVals.Add(m); outVals.Add(d); outVals.Add(a);
        }

        // ---- client ----

        /// <summary>Client: the host's batch. Only the master client may send it.</summary>
        internal static void OnEvent(EventData ev)
        {
            if (PhotonNetwork.IsMasterClient) return;
            Player host = PhotonNetwork.MasterClient;
            if (host == null || ev.Sender != host.ActorNumber) return;
            if (!(ev.CustomData is object[] d) || d.Length < 3) return;
            if (!(d[0] is int[] ids) || !(d[1] is byte[] flags) || !(d[2] is float[] vals)) return;
            if (flags.Length != ids.Length || vals.Length != ids.Length * 3) return;
            for (int i = 0; i < ids.Length; i++)
            {
                float m = vals[i * 3], dr = vals[i * 3 + 1], an = vals[i * 3 + 2];
                if (float.IsNaN(m) || float.IsInfinity(m) || float.IsNaN(dr) || float.IsInfinity(dr)
                    || float.IsNaN(an) || float.IsInfinity(an)) continue;
                PhotonView view = PhotonView.Find(ids[i]);
                PhysGrabObject pgo = view != null ? view.GetComponent<PhysGrabObject>() : null;
                if (pgo == null) continue;
                SimManager.SetHostParams(pgo, flags[i], Mathf.Max(m, 0.01f), Mathf.Max(dr, 0f), Mathf.Max(an, 0f));
            }
        }
    }
}
