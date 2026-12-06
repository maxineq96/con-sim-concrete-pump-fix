using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;
using Wb.MachineSystem;
using Wb.MachineSystem.ConcreteLogic;
using DriveMode = Wb.MachineSystem.WbMovementComponent.WbMovementDriveMode;
using MovementType = Wb.MachineSystem.WbMovementComponent.WbMovementType;
using PouringType = Wb.MachineSystem.ConcreteLogic.WbConcretePouringComponent.WbConcretePouringMachineType;

namespace FixConcretePumps;

/// <summary>
/// Locks a boom arm to the arm before it when both are driven by the same control.
///
/// Vanilla: every boom section is its own physics joint. Arms 2+3 (and 4+5) read the same input but
/// each runs its own velocity drive with its own start gate (parentStateDelay), its own tip-speed
/// limiter (slowDownChainBased) and its own load, so their angles drift apart over time and nothing
/// ever pulls them back together.
///
/// Fix: after the machine has run all of its components for this physics step, drive the follower
/// arm (3, optionally 5) so that its state tracks a fixed function of the leader's measured state:
///     target = (leaderState - d) / (1 - d),  d = follower.parentStateDelay
/// which keeps vanilla's small start offset near the folded position, and makes both arms reach the
/// fully folded / fully unfolded ends together. The leader keeps its vanilla behaviour.
/// </summary>
[HarmonyPatch]
internal static class BoomLock
{
    private sealed class Pair
    {
        public WbMovementComponent Leader;
        public WbMovementComponent Follower;
        public WbMovementComponent Tip; // last section of the boom (IsChainAutoMoving covers its ancestors)
        public int FollowerArm;      // 3 or 5
        public float LastLeaderState = float.NaN;
        public float LeaderRate;     // leader state change per second (smoothed)
        public bool Active;
        public float LastLoggedError;

        public void Reset()
        {
            LastLeaderState = float.NaN;
            LeaderRate = 0f;
            Active = false;
        }
    }

    private sealed class MachineEntry
    {
        public readonly List<Pair> Pairs = new();
        public int InstanceId;       // guards against a recycled native pointer
        public bool Complete;        // false while the machine is still initialising
        public int RetryCountdown;
    }

    private const float Deg2Rad = (float)(Math.PI / 180.0); // Unity constants are not in the interop assemblies

    private static readonly Dictionary<IntPtr, MachineEntry> Machines = new();

    [HarmonyPostfix]
    [HarmonyPatch(typeof(WbMachine), nameof(WbMachine.OnFixedUpdateMachine))]
    private static void AfterMachineFixedUpdate(WbMachine __instance)
    {
        if (!Settings.LockArm3ToArm2.Value && !Settings.LockArm5ToArm4.Value)
            return;

        try
        {
            var entry = GetEntry(__instance);
            if (entry == null || entry.Pairs.Count == 0)
                return;

            float dt = Time.fixedDeltaTime;
            for (int i = 0; i < entry.Pairs.Count; i++)
            {
                var pair = entry.Pairs[i];
                if (pair.Leader == null || pair.Follower == null)
                {
                    // Machine was rebuilt/destroyed; rescan next step.
                    Machines.Remove(__instance.Pointer);
                    return;
                }

                bool enabled = pair.FollowerArm == 3 ? Settings.LockArm3ToArm2.Value : Settings.LockArm5ToArm4.Value;
                if (enabled)
                    Step(pair, dt);
                else
                    pair.Reset();
            }
        }
        catch (Exception e)
        {
            Plugin.Log.LogError($"BoomLock failed on {__instance?.name}: {e}");
            Machines[__instance.Pointer] = new MachineEntry { Complete = true }; // disable for this machine
        }
    }

    private static MachineEntry GetEntry(WbMachine machine)
    {
        IntPtr key = machine.Pointer;
        if (Machines.TryGetValue(key, out var entry) && entry.InstanceId == machine.GetInstanceID())
        {
            if (entry.Complete || --entry.RetryCountdown > 0)
                return entry;
        }

        entry = Build(machine);
        Machines[key] = entry;
        return entry;
    }

    private static MachineEntry Build(WbMachine machine)
    {
        var entry = new MachineEntry { Complete = true, InstanceId = machine.GetInstanceID() };

        var pump = machine.GetComponentInChildren<WbConcretePouringComponent>(true);
        if (pump == null || pump.pouringMachineType != PouringType.Pump)
            return entry; // not a concrete pump: nothing to do, ever

        var components = machine.GetComponentsInChildren<WbMovementComponent>(true);
        foreach (var mc in components)
        {
            if (!mc.isInitialized)
            {
                // Chain links (parent/children) are set up during init; try again shortly.
                entry.Complete = false;
                entry.RetryCountdown = 50;
                return entry;
            }
        }

        foreach (var mc in components)
        {
            if (mc.movementType != MovementType.Rotation)
                continue;

            var parent = mc.ParentComponent;
            if (parent == null || parent.movementType != MovementType.Rotation)
                continue;
            if (parent.inputAxis != mc.inputAxis || parent.flipInput != mc.flipInput)
                continue;
            if (parent.hasSecondaryInput || mc.hasSecondaryInput)
                continue;

            int arm = ArmNumber(mc);
            if (arm != 3 && arm != 5)
                continue; // only the layouts we know: base, 1, 2+3, 4+5

            var tip = mc.hasLastComponentInChain && mc.lastComponentInChain != null ? mc.lastComponentInChain : mc;
            entry.Pairs.Add(new Pair { Leader = parent, Follower = mc, Tip = tip, FollowerArm = arm });
            bool on = arm == 3 ? Settings.LockArm3ToArm2.Value : Settings.LockArm5ToArm4.Value;
            Plugin.Log.LogInfo($"[{machine.name}] arm {arm} ({mc.name}) shares its control with arm {arm - 1} ({parent.name}): " +
                               (on ? "locked." : "not locked (disabled in config)."));
        }

        return entry;
    }

    /// <summary>Boom base = 0, first arm = 1, ...</summary>
    private static int ArmNumber(WbMovementComponent mc)
    {
        int depth = 0;
        for (var p = mc.ParentComponent; p != null && depth < 16; p = p.ParentComponent)
            depth++;
        return depth;
    }

    private static void Step(Pair pair, float dt)
    {
        var leader = pair.Leader;
        var follower = pair.Follower;

        if (!leader.properSetup || !follower.properSetup || !follower.canMoveComponent)
        {
            pair.Reset();
            return;
        }

        // Automatic fold/unfold sequences and scripted moves stay fully vanilla.
        if (pair.Tip.IsChainAutoMoving || follower.IsChainAutoMoving || leader.moveToState >= 0f || follower.moveToState >= 0f)
        {
            pair.Reset();
            return;
        }

        if (pair.FollowerArm == 5)
        {
            // Vanilla gate: arm 4 may only fold once arm 5 is below 95%. With arm 5 following arm 4 that
            // gate would deadlock, so open it while the lock is active.
            leader.childStateDelay = 1f;
        }

        float d = Mathf.Clamp(follower.parentStateDelay, 0f, 0.5f);
        float leaderState = leader.state;
        float followerState = follower.state;
        float target = Mathf.Clamp01((leaderState - d) / (1f - d));
        float error = target - followerState;

        // Leader speed, measured from its state (the game measures state from the real joint angle).
        float rate = 0f;
        if (!float.IsNaN(pair.LastLeaderState) && dt > 0f)
            rate = (leaderState - pair.LastLeaderState) / dt;
        pair.LastLeaderState = leaderState;
        pair.LeaderRate = Mathf.Lerp(pair.LeaderRate, rate, 0.5f);

        bool leaderMoving = leader.currentDriveMode == DriveMode.Velocity;
        bool followerHasInput = Mathf.Abs(follower.currentInput) > 0.02f;

        if (!leaderMoving && !followerHasInput && Mathf.Abs(error) <= Settings.Deadband.Value)
        {
            // In sync and nothing is moving: hand back to the game, which brakes and then holds the arm
            // with its stiff position drive.
            if (pair.Active && Settings.DebugLog.Value)
                Plugin.Log.LogInfo($"[{follower.name}] released, error {error:F4}");
            pair.Active = false;
            return;
        }

        if (!pair.Active && Settings.DebugLog.Value)
            Plugin.Log.LogInfo($"[{follower.name}] tracking {leader.name}: leader {leaderState:F3} follower {followerState:F3} target {target:F3}");
        pair.Active = true;

        // Feed-forward the leader's speed (mapped into follower state space) plus a proportional correction.
        float targetRate = (leaderState > d && target < 1f) ? pair.LeaderRate / (1f - d) : 0f;
        float stateRate = targetRate + Settings.CorrectionGain.Value * error;

        // state = angle / fullAngle (degrees); joint target velocity is in rad/s. Positive velocity
        // increases state for every boom section (that is what the vanilla input handling relies on).
        float omega = stateRate * follower.fullAngle * Deg2Rad;
        float vmax = follower.maxSpeed * Settings.MaxCatchUpSpeedFactor.Value;
        omega = Mathf.Clamp(omega, -vmax, vmax);

        // Respect collision / environment blocking of the follower.
        if (omega > 0f && follower.blockPositiveInput) omega = 0f;
        if (omega < 0f && follower.blockNegativeInput) omega = 0f;

        var joint = follower.joint;
        if (joint == null)
            return;

        // SetDrive zeroes the joint's target velocity when it switches mode, so it must come first.
        follower.SetDrive(DriveMode.Velocity, follower.velocityDamper, follower.velocityMaximumForce);
        joint.targetAngularVelocity = new Vector3(omega, 0f, 0f);

        if (Settings.DebugLog.Value && Mathf.Abs(error - pair.LastLoggedError) > 0.01f)
        {
            pair.LastLoggedError = error;
            Plugin.Log.LogInfo($"[{follower.name}] leader {leaderState:F3} follower {followerState:F3} target {target:F3} err {error:+0.000;-0.000} omega {omega:F3}");
        }
    }
}
