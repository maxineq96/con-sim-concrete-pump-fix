using BepInEx.Configuration;

namespace FixConcretePumps;

internal enum HoseMode
{
    /// <summary>Drop the end hose whenever its pivot is clear of the truck body.</summary>
    WhenClear,
    /// <summary>Vanilla behaviour: fixed arm-angle thresholds from the prefab.</summary>
    Original,
}

internal static class Settings
{
    // Arm lock
    public static ConfigEntry<bool> LockArm3ToArm2;
    public static ConfigEntry<bool> LockArm5ToArm4;
    public static ConfigEntry<float> CorrectionGain;
    public static ConfigEntry<float> MaxCatchUpSpeedFactor;
    public static ConfigEntry<float> Deadband;

    // Hose
    public static ConfigEntry<HoseMode> Hose;
    public static ConfigEntry<float> ClearanceMargin;
    public static ConfigEntry<float> HoseLengthOverride;
    public static ConfigEntry<float> MinMainArmUnfold;
    public static ConfigEntry<float> MaxHoseLockAngle;
    public static ConfigEntry<float> OuterArmsFoldedState;

    // Debug
    public static ConfigEntry<bool> DebugLog;

    public static void Bind(ConfigFile cfg)
    {
        LockArm3ToArm2 = cfg.Bind("ArmLock", "LockArm3ToArm2", true,
            "Keep boom arm 3 locked to arm 2 (they share one control). Stops the two from drifting apart.");
        LockArm5ToArm4 = cfg.Bind("ArmLock", "LockArm5ToArm4", false,
            "Experimental: also lock arm 5 to arm 4 (they share the 'extend' control). " +
            "Removes the vanilla rule that arm 5 must fold below 95% before arm 4 may fold.");
        CorrectionGain = cfg.Bind("ArmLock", "CorrectionGain", 3f,
            new ConfigDescription("How hard the follower arm is pulled back onto its target (1/s).",
                new AcceptableValueRange<float>(0.5f, 20f)));
        MaxCatchUpSpeedFactor = cfg.Bind("ArmLock", "MaxCatchUpSpeedFactor", 1.5f,
            new ConfigDescription("Follower arm may move up to this multiple of its normal max speed to catch up.",
                new AcceptableValueRange<float>(1f, 5f)));
        Deadband = cfg.Bind("ArmLock", "Deadband", 0.002f,
            new ConfigDescription("Allowed difference (fraction of full travel) before an idle follower is corrected.",
                new AcceptableValueRange<float>(0.0005f, 0.05f)));

        Hose = cfg.Bind("Hose", "Mode", HoseMode.WhenClear,
            "WhenClear: the end hose drops as soon as it is clear of the truck. Original: vanilla arm-angle thresholds.");
        ClearanceMargin = cfg.Bind("Hose", "ClearanceMargin", 0.75f,
            new ConfigDescription("Extra distance (m) the hose pivot must keep from the truck body.",
                new AcceptableValueRange<float>(0f, 5f)));
        HoseLengthOverride = cfg.Bind("Hose", "HoseLengthOverride", 0f,
            new ConfigDescription("Hose length (m) used for the 'high enough above the truck' test. 0 = measure automatically.",
                new AcceptableValueRange<float>(0f, 15f)));

        MinMainArmUnfold = cfg.Bind("Hose", "MinMainArmUnfold", 0.1f,
            new ConfigDescription("The hose only drops once the main arm (arm 1) is unfolded at least this far (0..1). " +
                                  "Keeps it stowed in the folded transport position.",
                new AcceptableValueRange<float>(0f, 1f)));
        OuterArmsFoldedState = cfg.Bind("Hose", "OuterArmsFoldedState", 0.15f,
            new ConfigDescription("When every arm after arm 1 is folded below this (0..1), a hanging hose is stowed. " +
                                  "It drops again once one of them is unfolded 0.05 further.",
                new AcceptableValueRange<float>(0f, 1f)));
        MaxHoseLockAngle = cfg.Bind("Hose", "MaxHoseLockAngle", 3f,
            new ConfigDescription("Retracting hoses are frozen in place once within this many degrees of their stowed angle. " +
                                  "The Scania FBP24 mixer pump ships with 100 degrees, which makes the hose (and the boom) jump.",
                new AcceptableValueRange<float>(0.5f, 180f)));

        DebugLog = cfg.Bind("Debug", "Log", false,
            "Log arm-lock and hose decisions to the BepInEx console/log.");
    }
}
