using System;
using System.Collections.Generic;
using System.Linq;
using Il2Cpp;
using UnityEngine;

namespace IronBlightMP.Debugging
{
    /// <summary>Bicycle bench: list the bikes and the rider state, get on and off, ride with a scripted input.</summary>
    internal static unsafe partial class AiTest
    {
        private static string PathOf(Transform t, Transform stop = null)
        {
            var parts = new List<string>();
            for (; t != null && t != stop; t = t.parent) parts.Insert(0, t.name);
            return string.Join("/", parts);
        }

        private static Dictionary<string, object> BikeTree(GameObject go)
        {
            var nodes = new List<string>();
            foreach (var t in go.GetComponentsInChildren<Transform>(true))
            {
                var comps = t.GetComponents<Component>().Where(c => c != null).Select(c => c.GetIl2CppType().Name).Where(n => n != "Transform");
                nodes.Add($"{PathOf(t, go.transform.parent)} on={t.gameObject.activeSelf} layer={t.gameObject.layer} lp={EV(t.localPosition)} le={EV(t.localEulerAngles)} ls={EV(t.localScale)} [{string.Join(",", comps)}]");
            }
            return new Dictionary<string, object> { ["name"] = go.name, ["nodes"] = nodes };
        }

        // bikes [tree=1]: every bike in the scene, the local rider; tree = also the prefabs, the ride visuals and the first bike in full.
        private static Dictionary<string, object> CmdBikes(Args args)
        {
            var list = new List<object>();
            GameObject first = null;
            foreach (var io in SceneAll<InteractionObject>())
            {
                if (io.objectType != InteractionObject.ObjectType.bicycle) continue;
                var go = io.gameObject;
                if (first == null) first = go;
                var oss = go.GetComponentInParent<ObjectStateSave>(true) ?? go.GetComponentInChildren<ObjectStateSave>(true);
                list.Add(new Dictionary<string, object>
                {
                    ["path"] = PathOf(go.transform), ["iid"] = go.GetInstanceID(), ["pos"] = EV(go.transform.position), ["rot"] = EV(go.transform.eulerAngles),
                    ["color"] = io.bikeColor.ToString(), ["layer"] = go.layer, ["ioOn"] = io.enabled, ["awake"] = go.activeInHierarchy, ["on"] = go.activeSelf,
                    ["guid"] = oss != null ? oss.GetGuid() : null, ["runtime"] = oss != null && oss.wasSpawnedAtRuntime, ["prefab"] = oss != null ? oss.prefabName : null,
                    ["ossOwn"] = oss != null && oss.gameObject == go,
                    ["usable"] = io.enabled && Solid(go) && go.layer == 24 && !Sync.BikeSync.SeatOffered((int)io.bikeColor),
                });
            }
            var r = new Dictionary<string, object> { ["bikes"] = list };
            var bm = BicycleMovement.instance;
            var pm = PlayerMovement.instance;
            if (bm != null && pm != null)
            {
                r["riding"] = pm.isBikeMode; r["hopping"] = bm.isHopping; r["speed"] = bm.currentSpeed; r["steer"] = bm.currentSteer;
                r["color"] = bm.currentBikeColor.ToString(); r["canMove"] = pm.canMove;
                r["me"] = EV(bm.transform.position); r["bikeParent"] = PathOf(bm.bikeParent); r["bikeParentPos"] = EV(bm.bikeParent.position); r["bikeParentRot"] = EV(bm.bikeParent.eulerAngles);
                var visual = pm.isBikeMode ? bm.activeVisual : null;
                if (visual != null)
                {
                    r["bar"] = Sync.DollBike.Relative(bm.bikeParent.rotation, visual.handlebar);
                    r["wheel"] = Sync.DollBike.Relative(bm.bikeParent.rotation, visual.wheel);
                }
                var cc = bm.controller;
                r["cc"] = $"h={cc.height} r={cc.radius} c={EV(cc.center)} step={cc.stepOffset}";
            }
            if (args.Bool("tree", false) && bm != null)
            {
                r["prefabs"] = Enumerable.Range(0, bm.bikePrefabs.Count).Select(i => (object)BikeTree(bm.bikePrefabs[i])).ToList();
                r["visuals"] = Enumerable.Range(0, bm.bikeVisuals.Count).Select(i =>
                {
                    var v = bm.bikeVisuals[i];
                    return (object)$"wheel={PathOf(v.wheel)} frame={PathOf(v.frame)} handlebar={PathOf(v.handlebar)} hands={PathOf(v.hands.transform)} light={PathOf(v.bikeLight.transform)}";
                }).ToList();
                r["parentTree"] = BikeTree(bm.bikeParent.gameObject);
                r["reset"] = Enumerable.Range(0, bm.resetAfterHopOff.Count).Select(i => (object)PathOf(bm.resetAfterHopOff[i])).ToList();
                r["tune"] = $"max={bm.maxSpeed} rev={bm.maxReverseSpeed} steer={bm.maxSteerAngle} lean={bm.leanAngle} wheelR={bm.wheelRadius} wheelFwd={EV(bm.wheelForward)} hbOff={EV(bm.handlebarEulerOffset)} hbMax={bm.maxHandlebarAngle} onOff={bm.getOnOffTime} crash={bm.minImpactSpeed} hopMask={bm.hopCheckLayer.value:X} ground={bm.groundLayer.value:X}";
                if (first != null) r["first"] = BikeTree(first);
            }
            r["sync"] = Sync.BikeSync.Bench();
            return r;
        }

        private static bool Solid(GameObject go)
        {
            var box = go.GetComponent<BoxCollider>();
            return box != null && box.enabled;
        }

        // bikeoff: the game's own get-off path. bikeride v=<-1..1> h=<-1..1>: the pedal/steer input, held until changed. bikespeed v=: set the speed directly.
        private static Dictionary<string, object> CmdBikeOff(Args args)
        {
            var bm = BicycleMovement.instance;
            bool was = PlayerMovement.instance.isBikeMode, hop = bm.isHopping;
            bm.HopOffBike();
            return new Dictionary<string, object> { ["wasRiding"] = was, ["wasHopping"] = hop, ["hopping"] = bm.isHopping, ["speed"] = bm.currentSpeed };
        }

        private static Dictionary<string, object> CmdBikeRide(Args args)
        {
            var bm = BicycleMovement.instance;
            bm.moveInput = new Vector2(args.Float("h", 0f), args.Float("v", 0f));
            if (args.Has("yaw")) bm.bikeParent.rotation = Quaternion.Euler(0f, args.Float("yaw", 0f), 0f);
            if (args.Has("speed")) bm.currentSpeed = args.Float("speed", 0f);
            return new Dictionary<string, object> { ["input"] = $"{bm.moveInput.x:F2},{bm.moveInput.y:F2}", ["speed"] = bm.currentSpeed, ["riding"] = PlayerMovement.instance.isBikeMode };
        }

        private static (float Deg, float Dist, float Up)? _bikeCam;
        private static Vector3 _bikeCamHome;
        private static Quaternion _bikeCamHomeRot;

        private static Dictionary<string, object> CmdBikeCam(Args args)
        {
            var cam = Camera.main.transform;
            if (!_bikeCam.HasValue) (_bikeCamHome, _bikeCamHomeRot) = (cam.localPosition, cam.localRotation);
            _bikeCam = args.Bool("off", false) ? null : (args.Float("deg", 90f), args.Float("dist", 2.6f), args.Float("up", 0.4f));
            if (!_bikeCam.HasValue) (cam.localPosition, cam.localRotation) = (_bikeCamHome, _bikeCamHomeRot);
            return new Dictionary<string, object> { ["on"] = _bikeCam.HasValue };
        }

        private static void BikeCamTick()
        {
            if (!_bikeCam.HasValue || Camera.main == null || BicycleMovement.instance == null) return;
            var bm = BicycleMovement.instance;
            Vector3 at = bm.transform.position + bm.bikeParent.rotation * new Vector3(0f, 0f, -0.5f);
            Vector3 from = at + Quaternion.Euler(0f, bm.bikeParent.eulerAngles.y + _bikeCam.Value.Deg, 0f) * Vector3.forward * _bikeCam.Value.Dist + Vector3.up * _bikeCam.Value.Up;
            Camera.main.transform.SetPositionAndRotation(from, Quaternion.LookRotation(at - from));
        }

        private static Dictionary<string, object> CmdRayHits(Args args)
        {
            var cam = Camera.main.transform;
            var hits = Physics.RaycastAll(cam.position, cam.forward, args.Float("dist", 8f), ~0, QueryTriggerInteraction.Collide);
            var it = Interaction.instance;
            var gun = GunHandler.instance;
            return new Dictionary<string, object>
            {
                ["hits"] = hits.OrderBy(h => h.distance).Select(h => $"{h.distance:F2} {PathOf(h.collider.transform)} layer={h.collider.gameObject.layer} trigger={h.collider.isTrigger}").ToList(),
                ["triggers"] = Physics.queriesHitTriggers, ["scan"] = it != null ? $"{it.interractable.value:X} max={it.maxDist} noScan={it.isNoScan}" : null,
                ["gun"] = gun != null ? $"{gun.shootLayers.value:X}" : null,
            };
        }

        private static Dictionary<string, object> CmdBitten(Args args) => new Dictionary<string, object> { ["bitten"] = PlayerMovement.instance.isBitten = args.ReqBool("on") };

        private static Dictionary<string, object> CmdSeatRec(Args args) => Sync.BikePassenger.BenchPath(args.Bool("on", false));

        private static Dictionary<string, object> CmdChaseSpeed(Args args)
        {
            long calls = Hooks.BikeChaseDetours.Calls;
            var list = new List<object>();
            foreach (var n in SceneAll<NPC>())
            {
                if (SafeIsDead(n) || !n.gameObject.activeInHierarchy) continue;
                var (now, off, on) = Hooks.BikeChaseDetours.Bench(n);
                list.Add(new Dictionary<string, object>
                {
                    ["id"] = NpcId(n), ["variant"] = n.npcVariant.ToString(), ["target"] = DescribeTarget(n.npcTarget), ["alert"] = n.IsAlert, ["sprint"] = n.sprintSpeed,
                    ["now"] = now, ["off"] = off, ["on"] = on, ["agent"] = n.agent != null ? n.agent.speed : 0f,
                });
            }
            return new Dictionary<string, object> { ["npcs"] = list, ["calls"] = calls, ["flag"] = PlayerMovement.instance.isBikeMode };
        }
    }
}
