# Fix Concrete Pumps

A BepInEx 6 (IL2CPP) plugin for **Construction Simulator** (Steam app 1273400, game build 1.0.0.4349) that fixes
two problems with the truck-mounted concrete pumps:

- **Boom pumps:** DAF CF430 / CIFA K53H, Scania P500 / Schwing S43 SX III, MAN TGS 41M5, Mack LR 41M5
  (both fixes)
- **Mixer pumps (Fahrmischerbetonpumpen):** DAF CF430 MK25H, Scania P500 FBP24 (hose fix only; their arms
  each have their own control and don't drift)

## What it fixes

### 1. Arms 2 and 3 drift out of sync

In vanilla, every boom section is its own physics joint. Arms 2 and 3 share one control (*Arm 1* in the
key bindings), but each runs its own motor:

- different start delays (arm 3 only starts once arm 2 is past 5 %),
- a tip-speed limiter only on arm 2 when folding,
- different loads.

The game has a built-in "synced components" feature, but it is empty on every pump. Nothing ever pulls the two
arms back together, so after a while the boom folds into odd shapes and becomes hard to control until it is reset.

**Fix:** arm 2 behaves exactly as before. Arm 3 is driven in closed loop so that its position always matches
arm 2: `arm3 = (arm2 − 0.05) / 0.95`, which keeps vanilla's small start offset near the folded position.
Automatic fold/unfold sequences are left untouched.

Arms 4 and 5 share the *Extend* control the same way. Locking them is available but **off by default** (see
config), because vanilla has an extra rule there: arm 5 must fold below 95 % before arm 4 may fold.

### 2. The end hose only drops when arm 2 is "high enough"

Vanilla only releases the end hose when certain arms are past fixed unfold fractions:

| Pump | Vanilla condition |
|---|---|
| DAF / CIFA K53H | arm 2 > 45 % |
| MAN 41M5 | arm 2 > 45 % |
| Mack 41M5 | arm 2 > 35 % |
| Scania / Schwing S43 | arm 1 > 10 % **and** arm 2 > 50 % **and** arm 3 > 60 % |

While the condition is false the hose stays up and you cannot pour, so low or close-in spots are unreachable.

**Fix:** the hose drops whenever it is **clear of the truck**: its pivot is outside the truck body's footprint
(plus a margin), or high enough above the truck that the hanging hose cannot touch it. In detail:

- **Dropping:** only while the boom is unfolded, i.e. arm 1 is above 10 % and at least one later arm is above
  20 %. In the folded transport position the DAF K53H's hose pivot sits behind the truck and would otherwise
  count as clear.
- **Retracting:** when you bring the hose back over or next to the truck, or when you fold the boom (arm 1
  below 7 %, or all arms after arm 1 below 15 %). The usual fold order (arms 2 onwards first, arm 1 still up)
  therefore stows the hose while it is high above the truck.
- **Only when the swing is free:** the game retracts the hose with a spring drive. If the hose swung into the
  truck body or the ground, that drive would keep pushing and throw the very light boom sections up into the
  air. So the plugin first checks the hose's whole swing back to its stowed position. Until that path is free,
  the hose simply stays hanging.
- **Scania FBP24 mixer pump:** its hose hinge locks as soon as the hose is within 100° of stowed (all other
  pumps use 1°). The physics engine then corrects the remaining angle in a single step, which throws the boom.
  The plugin caps this angle at 3°.

Vanilla gates for the mixer pumps, for reference: DAF MK25H arm 2 > 20 %, Scania FBP24 arm 3 > 15 %.

## Installation (Windows)

1. Download **BepInEx 6 Bleeding Edge, Unity IL2CPP, win-x64**, build #793 or newer:
   <https://builds.bepinex.dev/projects/bepinex_be>
   (`BepInEx-Unity.IL2CPP-win-x64-6.0.0-be.793+dbc82f0.zip`)
2. Extract the zip into the game folder, next to `ConSim.exe`
   (Steam: right-click the game → *Manage* → *Browse local files*).
3. Start the game once. The first start takes a few minutes while BepInEx generates its interop assemblies;
   it needs internet access once to download Unity base libraries. Quit at the main menu.
4. **Required for this game:** open `BepInEx\config\BepInEx.cfg` and set `UnityLogListening = false`
   in the `[Logging]` section. (See *Why UnityLogListening must be off* below.)
5. Copy `FixConcretePumps.dll` into `BepInEx\plugins\` (or extract the release zip into the game folder).
6. Start the game. `BepInEx\LogOutput.log` should contain `Fix Concrete Pumps 1.0.0 loaded`.

### Why UnityLogListening must be off

`GameAssembly.dll` is protected by Denuvo Anti-Tamper. Its exported IL2CPP API functions are wrapped in stubs
(`call <protector>; jmp <real function>`). Il2CppInterop's *class injection* setup looks for one internal function
by following the jumps in such an export and expects exactly one target, so it fails with
`InvalidOperationException: Sequence contains more than one element` (in `GenericMethod_GetMethod_Hook.FindTargetMethod`).
BepInEx uses class injection to hook up Unity's log callback before it loads plugins. When that fails,
no plugins are loaded at all.

This plugin doesn't need class injection; it only uses Harmony patches. Turning off `UnityLogListening` skips
that step. The only loss is that Unity's own log messages are not copied into the BepInEx log.

To uninstall, delete `BepInEx\plugins\FixConcretePumps\` (or `BepInEx\plugins\FixConcretePumps.dll`). To remove BepInEx completely, delete `BepInEx\`,
`winhttp.dll`, `doorstop_config.ini`, `.doorstop_version`, `changelog.txt` and `dotnet\` from the game folder.

## Configuration

After the first start with the plugin: `BepInEx\config\consim.fixconcretepumps.cfg`

| Section | Key | Default | Meaning |
|---|---|---|---|
| ArmLock | LockArm3ToArm2 | true | Lock arm 3 to arm 2 |
| ArmLock | LockArm5ToArm4 | false | Experimental: lock arm 5 to arm 4 |
| ArmLock | CorrectionGain | 3 | How hard the follower is pulled back onto its target (1/s) |
| ArmLock | MaxCatchUpSpeedFactor | 1.5 | Follower may move this much faster than normal to catch up |
| ArmLock | Deadband | 0.002 | Allowed difference (fraction of travel) before an idle arm is corrected |
| Hose | Mode | WhenClear | `WhenClear` or `Original` (vanilla) |
| Hose | ClearanceMargin | 0.75 | Extra distance (m) the hose pivot must keep from the truck |
| Hose | HoseLengthOverride | 0 | Hose length (m) for the "above the truck" test; 0 = measure automatically |
| Hose | MinMainArmUnfold | 0.1 | The hose only drops once arm 1 is unfolded this far (keeps it stowed when folded for transport) |
| Hose | OuterArmsFoldedState | 0.15 | A hanging hose is stowed once every arm after arm 1 is folded below this |
| Hose | MaxHoseLockAngle | 3 | A retracting hose is frozen once within this many degrees of stowed (the Scania FBP24 ships with 100°, which makes the boom jump) |
| Debug | Log | false | Log arm-lock and hose decisions |

## Tested

Construction Simulator 1.0.0.4349 with BepInEx 6.0.0-be.793, single player:

- **Arm lock:** DAF K53H, Scania S43, MAN 41M5. In every test, arm 3 stayed within 0.2 % of its target.
- **Hose:** DAF K53H, Scania S43, MAN 41M5, DAF MK25H, Scania FBP24: dropping, retracting near the truck,
  and stowing when folding for transport.
- **Not tested in game:** the Mack LR 41M5. It uses the same pump body as the MAN TGS 41M5, so it should
  behave the same.

## Multiplayer

The fix runs on whoever is controlling (simulating) the pump. Other players see the result through the game's
normal synchronisation. Multiplayer has not been tested.

## Building

Requirements: .NET SDK 6 or newer.

1. Install BepInEx in the game and start the game once (see above), so that `BepInEx/interop` exists.
2. Copy `Local.props.example` to `Local.props` and set `GameDir` to the game folder (a local path or a mounted share).
   Set `DeployToGame` to `true` to copy the DLL into `BepInEx/plugins` after each build.
3. `dotnet build -c Release` → `bin/Release/net6.0/FixConcretePumps.dll`

## How it works (for modders)

- `WbMachine.OnFixedUpdateMachine` (postfix): after the machine has updated all its components for this
  physics step, each locked follower arm (`WbMovementComponent`) gets a joint target velocity of
  `leaderRate + gain × error`, in velocity drive mode. When everything is idle and in sync, control goes back to the
  game, which brakes and holds the arm with its stiff position drive.
- `WbConcretePouringComponent.AllExtendedBoomStatesReached` (prefix): replaced with the clearance test. The game
  calls it every frame to lock or release the hose (`WbHingeLockComponent`).
- The truck footprint comes from the colliders on the rigidbody that the boom base joint connects to (`Driving`).

## Changelog

- **1.0.0:** first release.
