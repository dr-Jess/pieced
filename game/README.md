# Pieced Punching Bag Prototype

Open this directory with Unity `6000.6.8f1`. The editor automatically opens
`Assets/Pieced/Scenes/PunchingBagPrototype.unity` when it would otherwise start
with an untitled or temporary scene. After pulling script changes, run
**Pieced > Build Prototype Scene** to regenerate the scene.

To play without the editor, run **Pieced > Build Windows Player** and launch
`Builds/Windows/PiecedPunchingBag.exe` (git-ignored). With the editor closed, the
same build runs from the command line:

```sh
Unity.exe -batchmode -projectPath <path>/game -executeMethod Pieced.Editor.PrototypeSceneBuilder.BuildWindowsDevelopment -logFile build.log
```

## Controls

| Key | Left hand | Right hand |
| --- | --- | --- |
| Straight | `F` | `J` / `Space` |
| Hook | `D` | `K` |
| Uppercut | `S` | `L` |

- Hold `Shift` while punching for a power punch
- `P`: toggle the demo combo loop
- `R`: reset the gloves and punching bag
- `F1`: toggle the physics debug overlay
- `F2`: toggle the motion stream status (laptop IP and connected phones)

While camera tracking drives the hands (`tools/cv/live_pose.py`):

- `C`: recalibrate guard (and the phone fist, and your neutral head position)
- `H`: switch which hand holds the phone; `[` / `]`: camera-only depth gain
- `M`: hybrid punches (punch events play authored paths from the tracked hand; default) vs pure
  physics tracked hands
- `V`: toggle the first-person camera sway from head slips/ducks
- `O`: start/stop the DRAFT telegraphed opponent (slip/duck/block its calls)

## Phone motion stream

`MotionStreamServer` listens on TCP port 7777 for the iOS app (and later the
CV pipeline). Without camera tracking, `PhoneMotionPunchDetector` (a placeholder)
turns a sharp phone acceleration into a right straight; with tracking and a calibrated
phone fist, `PhonePunchEventSource` classifies the phone fist's punches instead. See `tools/stream/README.md` for the
protocol and `tools/stream/fake_phone.py` to test without a phone.

### Camera-tracked hands

`PoseHandDriver` moves both tracked hands to where MediaPipe sees your wrists. The data comes
from `tools/cv/live_pose.py`, run from your own Terminal while the game is in Play mode. Each
wrist is placed relative to its own shoulder. The first pose received is taken as your guard,
and `C` recalibrates (hold guard and press it). Movement from guard is scaled by `gain` on the
component. Depth defaults to 2.5x, because MediaPipe under-reads motion toward the camera; press
`[` and `]` to adjust it live in steps of 0.25. While
poses arrive, the scripted punch controllers pause. The physics gloves chase the targets as usual.
Press `F1` to see the tracked bare fists next to the gloves.

### Punch events, hybrid gloves, head dodges (draft)

Raw tracking alone makes punches feel mushy (the fused depth is ~5-7 cm off at the median), so the
tracked mode works like Wii Sports Boxing: detect intent discretely, show motion continuously.
`PoseHandDriver` adds these at runtime if the scene predates them:

- `PhonePunchEventSource` runs `PunchDetector` (port of `tools/cv/punch_detect.py`) on the fused
  phone fist and emits ordinary `PunchEvent`s (Straight/Hook/Uppercut + intensity), ~50 ms into a jab.
- `HybridPunchDriver`: between punches the hand follows tracking; a punch event blends the target into
  the `PunchPaths` path from the hand's current position, shifted to follow the bag's movement (aim
  assist), holds at impact, and blends back to the live tracked hand. Score/damage/combo come from the
  event; physics still swings the bag. `M` switches back to the pure-physics tracked mode to compare.
- `HeadDodgeTracker`: nose position in the image vs your neutral (set with `C`), in shoulder widths:
  Neutral / SlipLeft / SlipRight / Duck with generous thresholds and hysteresis, plus a continuous
  offset that sways the camera (`V`).
- `TelegraphedOpponent` (DRAFT, `O`): calls a jab or hook every few seconds with a 300-600 ms
  telegraph; slip/duck or raise both hands to block.

### Phone drift scene

**Pieced > Build Phone Drift Scene** generates `Scenes/PhoneDrift.unity`. It
moves a phone-sized prism by dead reckoning (attitude for rotation, double-
integrated acceleration for position, both in `PhonePoseEstimator`) and graphs
both since the last reset, to measure how fast IMU-only tracking drifts. Keys:
`R` reset to zero, `Z` zero velocity while the phone is still, `F` camera
follows the phone, `C` clear the trail. "Frame check" should read near 0°; if
it doesn't, the CoreMotion-to-Unity axis conversion is wrong.

## How the physics works

Each glove is a dynamic rigidbody that chases a **tracked hand** (`Left/Right
Tracked Hand` under the camera) every physics step. Right now
`PlayerPunchController` moves the tracked hands along scripted Bezier punch
paths (`PunchPaths`); later, a phone/CV hand tracker can drive the same
transforms. The paths intentionally end inside the bag, so the collision, not
the animation, decides where the glove stops.

The real hand and the glove can separate (the player punches air, the bag
blocks the glove), and the bag is driven by the **real hand**:

- **Impact:** during a contact the bag receives `handMass × peak hand speed into
  the bag`, minus what the glove's own collision already delivered. A glove
  already resting on the bag still lands a full punch when the hand snaps.
- **Push:** a capped spring on how far the hand is past the glove
  (`pushStiffness`, `maxPushForce`), like leaning into the bag.

With the overlay on (`F1`), a translucent ghost shows the tracked hand and a
line shows how far the bag is holding the glove back.

The heavy bag is a rigidbody on a ball joint at its suspension point. Gravity
restores swing in any direction, and a weak spring restores twist so hooks spin
the bag (watch the smiley face) and it settles back facing forward. Physics
runs at 100 Hz (`ProjectSettings/TimeManager.asset`).

Tunables live on the components: `PhysicsGlove` (effective punch mass, max
acceleration, follow-through push), `PunchingBag` (mass, swing limit, twist
spring), and `PlayerPunchController` (hold and retraction timing).

## Tests

`Assets/Pieced/Tests/PlayMode` throws scripted punches in the real scene and
checks that gloves are stopped by the bag, hooks spin it in mirrored
directions, and it settles back. Run them from **Window > General > Test
Runner > PlayMode**; each test logs contact speed, impulse, penetration,
swing, and spin for tuning comparisons.

## Project structure

- `Assets/Pieced/Scenes`: playable scenes
- `Assets/Pieced/Scripts`: input, player, and environment behavior (`Pieced.Runtime` assembly)
- `Assets/Pieced/Materials`, `Assets/Pieced/Textures`: URP materials and the generated bag face
- `Assets/Pieced/Settings`: URP renderer and pipeline assets
- `Assets/Pieced/Editor`: scene generation and editor startup utilities
- `Assets/Pieced/Tests/PlayMode`: physics play mode tests

Unity-generated caches, logs, IDE files, and build output are excluded by
`.gitignore`.
