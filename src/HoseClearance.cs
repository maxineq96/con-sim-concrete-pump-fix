using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;
using Wb.MachineSystem;
using Wb.MachineSystem.ConcreteLogic;
using PouringType = Wb.MachineSystem.ConcreteLogic.WbConcretePouringComponent.WbConcretePouringMachineType;

namespace FixConcretePumps;

/// <summary>
/// Replaces the end-hose gate.
///
/// Vanilla: WbConcretePouringComponent.AllExtendedBoomStatesReached() returns true only when every
/// configured arm is past a fixed unfold fraction (DAF: arm 2 > 0.45; Scania: arm 1 > 0.1, arm 2 > 0.5
/// and arm 3 > 0.6; ...). While it returns false the hose is locked up and pouring is impossible, which
/// makes low or close-in spots unreachable.
///
/// Fix: the hose may drop whenever its pivot is clear of the truck body: either horizontally outside
/// the chassis footprint, or high enough above it that the hanging hose cannot touch it.
///
/// Retracting is a physical swing: the game drives the hose hinge back to its stowed angle with a
/// spring. If that swing is blocked by the truck body or the ground, the drive keeps pushing and the
/// (very light) boom sections get shoved away, which throws the arms up. So a hanging hose is only
/// retracted when its whole swing path back to the stowed position is free; otherwise it stays down
/// and retracts as soon as the path is free.
/// </summary>
[HarmonyPatch]
internal static class HoseClearance
{
    private sealed class PumpInfo
    {
        public Transform Chassis;       // frame of the truck's main rigidbody
        public WbHingeLockComponent Hose;
        public ConfigurableJoint HoseJoint;
        public Transform HosePivot;
        public Transform HoseEnd;       // pouring point at the hose end
        public Transform TipBody;       // boom section the hose hangs from
        public WbMovementComponent MainArm; // arm 1
        public List<WbMovementComponent> OuterArms = new(); // arm 2 .. tip
        public bool StowKnown;
        public Vector3 StowEndLocal;    // hose end when stowed, in TipBody space
        public string Name;
        public string LastDecision;
        public Vector3 Min, Max;        // chassis footprint in chassis-local space
        public float HoseLength;
        public int InstanceId;          // guards against a recycled native pointer
        public bool Valid;
        public bool LastClear;
    }

    private static readonly Dictionary<IntPtr, PumpInfo> Pumps = new();

    [HarmonyPrefix]
    [HarmonyPatch(typeof(WbConcretePouringComponent), nameof(WbConcretePouringComponent.AllExtendedBoomStatesReached))]
    private static bool AllExtendedBoomStatesReachedPrefix(WbConcretePouringComponent __instance, ref bool __result)
    {
        if (Settings.Hose.Value == HoseMode.Original)
            return true;

        try
        {
            if (__instance.pouringMachineType != PouringType.Pump)
                return true;

            var info = GetInfo(__instance);
            if (info == null || !info.Valid)
                return true; // fall back to vanilla

            LearnStowedPose(info);

            bool clear = IsClear(info);
            info.LastClear = clear;

            bool down;
            string decision;
            // Arm 1 (main arm) state; a small gap between the two thresholds avoids flip-flopping.
            // Fold state: arm 1, and the most unfolded of arms 2..tip. Small gaps between the "drop" and
            // "retract" thresholds avoid flip-flopping.
            float mainArm = info.MainArm != null ? info.MainArm.state : 1f;
            float outer = OuterArmsMaxState(info);
            float minUnfold = Settings.MinMainArmUnfold.Value;
            float outerFold = Settings.OuterArmsFoldedState.Value;

            if (info.Hose.isLocked)
            {
                bool boomUnfolded = mainArm > minUnfold && outer > outerFold + 0.05f;
                down = clear && boomUnfolded;
                decision = down ? "clear of truck -> drop" : clear ? "stowed (boom folded)" : "stowed";
            }
            else
            {
                // Typical fold: arms 2..tip are folded in first (with arm 1 still up, so the tip is high above the
                // truck and the swing is free), then arm 1 is lowered onto its rest.
                bool boomFolding = mainArm < minUnfold - 0.03f || outer < outerFold;
                string reason = boomFolding ? "boom folding" : "near truck";

                if (clear && !boomFolding)
                {
                    down = true;
                    decision = "down";
                }
                else if (RetractPathIsFree(info, out string blocker))
                {
                    down = false;
                    decision = $"{reason}, swing path free -> retract";
                }
                else
                {
                    down = true;
                    decision = $"{reason}, retracting would hit the {blocker} -> stay down";
                }
            }

            if (Settings.DebugLog.Value && decision != info.LastDecision)
                Plugin.Log.LogInfo($"[{info.Name}] hose: {decision}");
            info.LastDecision = decision;

            __result = down;
            return false;
        }
        catch (Exception e)
        {
            Plugin.Log.LogError($"HoseClearance failed on {__instance?.name}: {e}");
            Pumps[__instance.Pointer] = new PumpInfo { Valid = false, InstanceId = __instance.GetInstanceID() };
            return true;
        }
    }

    private static PumpInfo GetInfo(WbConcretePouringComponent pc)
    {
        if (Pumps.TryGetValue(pc.Pointer, out var info) && info.InstanceId == pc.GetInstanceID())
        {
            if (!info.Valid || (info.Chassis != null && info.HosePivot != null && info.TipBody != null && info.HoseEnd != null))
                return info;
        }

        info = Build(pc);
        Pumps[pc.Pointer] = info;
        return info;
    }

    private static PumpInfo Build(WbConcretePouringComponent pc)
    {
        var info = new PumpInfo { InstanceId = pc.GetInstanceID() };

        var hose = pc.hose;
        if (hose == null)
        {
            Plugin.Log.LogWarning($"[{pc.name}] has no hose; keeping vanilla hose logic.");
            return info;
        }

        // The boom base joint is connected to the truck's main rigidbody ("Driving").
        Rigidbody chassisBody = FindChassisBody(pc, out var mainArm);
        if (chassisBody == null)
        {
            Plugin.Log.LogWarning($"[{pc.name}] could not find the truck body; keeping vanilla hose logic.");
            return info;
        }

        var hoseJoint = hose.confJoint != null ? hose.confJoint : hose.GetComponent<ConfigurableJoint>();
        if (hoseJoint == null || hoseJoint.connectedBody == null)
        {
            Plugin.Log.LogWarning($"[{pc.name}] hose has no joint; keeping vanilla hose logic.");
            return info;
        }

        info.Name = pc.machine != null ? pc.machine.name : pc.transform.root.name;
        info.Chassis = chassisBody.transform;
        info.Hose = hose;
        info.HoseJoint = hoseJoint;
        info.HosePivot = hose.transform;
        info.HoseEnd = pc.raycastTransform != null ? pc.raycastTransform : pc.transform;
        info.TipBody = hoseJoint.connectedBody.transform;
        info.MainArm = mainArm;
        var tipArm = hoseJoint.connectedBody.GetComponent<WbMovementComponent>();
        for (var a = tipArm; a != null && (mainArm == null || a.Pointer != mainArm.Pointer); a = a.ParentComponent)
            info.OuterArms.Add(a);

        // A huge lock angle freezes the hinge while the hose is still far from stowed; the physics engine then
        // corrects the whole error in one step and the light boom jumps. Let the spring finish the swing first.
        float maxLock = Settings.MaxHoseLockAngle.Value;
        if (hose.lockCloseEnoughAngle > maxLock)
        {
            Plugin.Log.LogInfo($"[{info.Name}] hose lock angle {hose.lockCloseEnoughAngle:F0} deg -> {maxLock:F0} deg.");
            hose.lockCloseEnoughAngle = maxLock;
        }

        bool any = false;
        var min = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
        var max = new Vector3(float.MinValue, float.MinValue, float.MinValue);

        foreach (var col in chassisBody.GetComponentsInChildren<Collider>(true))
        {
            if (col.isTrigger || col.attachedRigidbody == null || col.attachedRigidbody.Pointer != chassisBody.Pointer)
                continue;

            foreach (var corner in LocalCorners(col, info.Chassis))
            {
                min = Vector3.Min(min, corner);
                max = Vector3.Max(max, corner);
                any = true;
            }
        }

        if (!any)
        {
            Plugin.Log.LogWarning($"[{pc.name}] truck body has no colliders; keeping vanilla hose logic.");
            return info;
        }

        info.Min = min;
        info.Max = max;
        info.HoseLength = MeasureHose(hose, pc);
        info.Valid = true;

        Plugin.Log.LogInfo($"[{info.Name}] hose gate: truck footprint x {min.x:F2}..{max.x:F2}, z {min.z:F2}..{max.z:F2}, " +
                           $"top {max.y:F2} m; hose length {info.HoseLength:F2} m.");
        return info;
    }

    private static Rigidbody FindChassisBody(WbConcretePouringComponent pc, out WbMovementComponent mainArm)
    {
        mainArm = null;
        WbMovementComponent arm = null;
        var checks = pc.checkComponents;
        if (checks != null)
        {
            foreach (var c in checks)
            {
                if (c != null && c.baseComponent != null) { arm = c.baseComponent; break; }
            }
        }

        if (arm == null)
            return null;

        var root = arm;
        for (int i = 0; i < 16 && root.ParentComponent != null; i++)
        {
            mainArm = root;   // ends as the section directly on the boom base (arm 1)
            root = root.ParentComponent;
        }

        var joint = root.joint;
        return joint != null ? joint.connectedBody : null;
    }

    private static IEnumerable<Vector3> LocalCorners(Collider col, Transform frame)
    {
        var box = col.TryCast<BoxCollider>();
        if (box != null)
        {
            // Exact oriented box corners.
            Vector3 c = box.center, h = box.size * 0.5f;
            var t = box.transform;
            for (int i = 0; i < 8; i++)
            {
                var local = new Vector3(
                    c.x + ((i & 1) == 0 ? -h.x : h.x),
                    c.y + ((i & 2) == 0 ? -h.y : h.y),
                    c.z + ((i & 4) == 0 ? -h.z : h.z));
                yield return frame.InverseTransformPoint(t.TransformPoint(local));
            }
            yield break;
        }

        // Other shapes: world AABB corners (slightly conservative).
        var b = col.bounds;
        for (int i = 0; i < 8; i++)
        {
            var w = new Vector3(
                (i & 1) == 0 ? b.min.x : b.max.x,
                (i & 2) == 0 ? b.min.y : b.max.y,
                (i & 4) == 0 ? b.min.z : b.max.z);
            yield return frame.InverseTransformPoint(w);
        }
    }

    private static float MeasureHose(WbHingeLockComponent hose, WbConcretePouringComponent pc)
    {
        if (Settings.HoseLengthOverride.Value > 0f)
            return Settings.HoseLengthOverride.Value;

        Vector3 pivot = hose.transform.position;
        float len = 0f;

        void Include(Bounds b)
        {
            for (int i = 0; i < 8; i++)
            {
                var w = new Vector3(
                    (i & 1) == 0 ? b.min.x : b.max.x,
                    (i & 2) == 0 ? b.min.y : b.max.y,
                    (i & 4) == 0 ? b.min.z : b.max.z);
                len = Mathf.Max(len, Vector3.Distance(pivot, w));
            }
        }

        // Only solid geometry: particle renderers (the concrete stream) have huge bounds.
        foreach (var col in hose.GetComponentsInChildren<Collider>(true))
            if (!col.isTrigger) Include(col.bounds);
        foreach (var r in hose.GetComponentsInChildren<MeshRenderer>(true))
            Include(r.bounds);

        // The pouring point sits at the hose end.
        len = Mathf.Max(len, Vector3.Distance(pivot, pc.transform.position));
        if (pc.raycastTransform != null)
            len = Mathf.Max(len, Vector3.Distance(pivot, pc.raycastTransform.position));

        return Mathf.Clamp(len, 1f, 8f);
    }

    private static float OuterArmsMaxState(PumpInfo info)
    {
        if (info.OuterArms.Count == 0)
            return 1f;
        float max = 0f;
        foreach (var a in info.OuterArms)
            if (a != null) max = Mathf.Max(max, a.state);
        return max;
    }

    /// <summary>While the hose sits locked in its stowed position, remember where its end is relative to the boom tip.</summary>
    private static void LearnStowedPose(PumpInfo info)
    {
        if (!info.Hose.isLocked || info.HoseJoint.angularXMotion != ConfigurableJointMotion.Locked)
            return;

        info.StowEndLocal = info.TipBody.InverseTransformPoint(info.HoseEnd.position);
        if (!info.StowKnown && Settings.DebugLog.Value)
            Plugin.Log.LogInfo($"[{info.Name}] learned stowed hose position {info.StowEndLocal}");
        info.StowKnown = true;
    }

    /// <summary>
    /// Sweeps the hose from where it hangs now to its stowed position around the hinge axis and checks
    /// that neither the hose end nor its middle passes through the truck body or below the current
    /// hose end (the ground, or whatever the hose is resting on).
    /// </summary>
    private static bool RetractPathIsFree(PumpInfo info, out string blocker)
    {
        Vector3 pivot = info.HosePivot.position;
        Vector3 axis = info.HosePivot.TransformDirection(info.HoseJoint.axis).normalized;
        Vector3 cur = info.HoseEnd.position - pivot;
        Vector3 curRadial = Vector3.ProjectOnPlane(cur, axis);
        Vector3 axial = cur - curRadial;

        if (info.StowKnown)
        {
            // Stowed pose seen this session: sweep to exactly there.
            Vector3 stow = info.TipBody.TransformPoint(info.StowEndLocal) - pivot;
            float angle = Vector3.SignedAngle(curRadial, Vector3.ProjectOnPlane(stow, axis), axis);
            return SweepIsFree(info, pivot, axis, curRadial, axial, angle, out blocker);
        }

        // Otherwise use the game's own definition: when stowed, the hose's forward makes `initAngle`
        // with the forward of the boom section it hangs from (about 180 degrees on every pump). That
        // gives up to two candidate directions in the swing plane; both swings must be free.
        Vector3 hoseFwd = Vector3.ProjectOnPlane(info.HosePivot.forward, axis);
        Vector3 tipFwd = Vector3.ProjectOnPlane(info.TipBody.forward, axis);
        float init = info.Hose.initAngle;

        for (int sign = -1; sign <= 1; sign += 2)
        {
            Vector3 stowFwd = Quaternion.AngleAxis(sign * init, axis) * tipFwd;
            float angle = Vector3.SignedAngle(hoseFwd, stowFwd, axis);
            if (!SweepIsFree(info, pivot, axis, curRadial, axial, angle, out blocker))
                return false;
        }

        blocker = null;
        return true;
    }

    private static bool SweepIsFree(PumpInfo info, Vector3 pivot, Vector3 axis, Vector3 curRadial, Vector3 axial,
                                    float angle, out string blocker)
    {
        const int steps = 16;
        const float bodyMargin = 0.3f;
        float floor = info.HoseEnd.position.y - 0.15f;

        for (int i = 1; i <= steps; i++)
        {
            Vector3 end = pivot + axial + Quaternion.AngleAxis(angle * i / steps, axis) * curRadial;
            Vector3 mid = (pivot + end) * 0.5f;

            if (end.y < floor || mid.y < floor)
            {
                blocker = "ground";
                return false;
            }

            if (InsideBox(info.Chassis.InverseTransformPoint(end), info, bodyMargin) ||
                InsideBox(info.Chassis.InverseTransformPoint(mid), info, bodyMargin))
            {
                blocker = "truck";
                return false;
            }
        }

        blocker = null;
        return true;
    }

    private static bool InsideBox(Vector3 p, PumpInfo info, float m) =>
        p.x > info.Min.x - m && p.x < info.Max.x + m &&
        p.y > info.Min.y - m && p.y < info.Max.y + m &&
        p.z > info.Min.z - m && p.z < info.Max.z + m;

    private static bool IsClear(PumpInfo info)
    {
        Vector3 p = info.Chassis.InverseTransformPoint(info.HosePivot.position);

        // Hysteresis: once clear, the pivot has to come a bit further back before the hose retracts.
        float m = Settings.ClearanceMargin.Value;
        if (info.LastClear)
            m = Mathf.Max(0f, m - 0.25f);

        bool outside = p.x < info.Min.x - m || p.x > info.Max.x + m ||
                       p.z < info.Min.z - m || p.z > info.Max.z + m;
        if (outside)
            return true;

        // Above the truck: the hanging hose must not reach the body.
        return p.y - info.HoseLength - m > info.Max.y;
    }
}
