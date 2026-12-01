# CV experiments

MediaPipe pose tracking from the laptop webcam. Setup (creates `.venv/`, downloads models; both git-ignored):

```sh
tools/cv/setup.sh
```

## Pose benchmark

```sh
cd tools/cv
.venv/bin/python benchmark_pose.py --list-cameras
.venv/bin/python benchmark_pose.py --camera <index>
```

It records one clip: 4 s to get in position, 6 s holding your guard still, then 12 s of punching.
Then it runs lite / full / heavy on both CPU and GPU (Metal) over the same frames. It prints
inference time, detection rate, wrist jitter at rest (pixels, % of shoulder width, world mm,
depth mm), tracking loss while punching, and each model's wrist offset from heavy's.

Each run goes in `recordings/<timestamp>/`: `clip.avi`, frame timestamps, `summary.txt`, and
per-frame shoulder, elbow and wrist landmarks for every model as CSV. Re-run the analysis with
`--analyze recordings/<timestamp>`.

The first run asks for camera permission for your terminal app.

## Synchronized phone + camera session

```sh
cd tools/cv
.venv/bin/python record_session.py --camera 0 [--targets targets.json]
```

Stop Unity's Play mode first: the recorder listens on port 7777 itself. Connect the phone app to
the IP shown in the preview, then press SPACE. Hold the phone in your **right** fist. The prompts
walk you through sync jabs, holding guard, two calibration moves (slide your fist left-right
parallel to the camera, then push it straight at the lens), touching tape targets (if you pass
`--targets`), free punching, then sync jabs again. The start screen warns if AWDL (the AirDrop
radio) is on, since it causes ~100 ms Wi-Fi stalls twice a second; `sudo ifconfig awdl0 down`
turns it off until macOS re-enables it.

Afterwards it writes a report (camera rate, phone rate, dropped samples, network jitter) and runs
MediaPipe heavy (GPU) and full (CPU) on the clip. Everything is timestamped with one laptop clock.
Use `--reprocess recordings/session-<timestamp>` to redo the report and landmarks.

**Labelled punches:** `--protocol punch_types` replaces the side-on and free punching with prompts:
a beep and a big cue (STRAIGHT! / HOOK! / UPPERCUT!) one at a time in shuffled order, `--punches 8`
of each, `--punch-gap 2.2` s apart (jittered). Throw one punch of the called type with the phone fist
each time, then return to guard. Each prompt is its own step (`punch_straight` etc.) in
`session.json`, so its start is the cue time. Score it with `benchmark_punches.py` (below).

**Touch targets (ground truth):** copy `targets.example.json` to `targets.json`. Put 4-6 pieces of
tape within reach at different heights, sides and distances, and measure each one from the
camera lens with a tape measure. The coordinate convention is in the file.

## Depth benchmark (side camera)

A punch's depth is the one direction the main camera can't see, so a second camera off to your side
measures it: there, depth runs across the image. It's a benchmark only; nothing in the game uses it.

1. Put the side camera on the **same side as the phone hand**, at chest height, 1.5-2 m away,
   pointing square across your punches (the far hand is hidden behind your body). An iPhone on your Apple ID works as a Continuity Camera (landscape, on a stand).
   `record_session.py --list-cameras` prints the indices; the preview shows the side view as an inset.
2. Record: `.venv/bin/python record_session.py --camera 0 --side-camera 1 [--hand left]`
3. `.venv/bin/python fuse_session.py recordings/session-<ts>` (writes `fused.csv`)
4. `.venv/bin/python benchmark_depth.py recordings/session-<ts> --forearm 0.26` (your elbow-to-wrist
   length in metres sets the scale)

`benchmark.txt` scores the filter, camera-only depth (as the game does it today) and "always at
guard": depth error, reach at each punch peak and its spread, and lag. Any other technique can be
scored the same way with `--estimate other.csv` (columns `t`, `fwd` in metres, 0 at guard).
`benchmark.png` plots them against the side camera.
`render_benchmark.py recordings/session-<ts> --forearm 0.26` renders `benchmark_review.mp4`: the
side view with the real fist and the original vs current filter's depth drawn on it, which guard rule
is acting at each moment, and a scrolling depth graph (`--start free --seconds 20` for a clip).

## Live tracking into the game

```sh
cd tools/cv
.venv/bin/python live_pose.py --camera 0            # heavy model on GPU; --model full --delegate CPU also works
```

Start the game's Play mode first; the script keeps retrying until it can connect. Stand in guard
when tracking starts. A preview window shows the tracked arms, the frame rate and the inference
time (`--no-preview` hides it).

**Phone fist (phone + camera fusion).** With the phone app streaming too, the fist holding the phone
can use the fusion filter (real depth) instead of camera-only depth:
1. In Play mode, press **H** if the phone is in your left hand (the status line says which hand).
2. Stand in guard, press **C** and hold still for 1 s.
3. When the status says *SLIDE*, slide that fist side to side for 4 s (straight across, as in the
   recordings' `calib_slide` step). This tells the game which way the camera faces.

The status line then shows the live depth. Press C again to recalibrate if you move or turn. The
other hand stays camera-only.

**Gameplay on top of tracking (draft).** "Detect intent discretely, show motion continuously":
- Once the phone fist is calibrated, its punches become punch events (`PunchDetector.cs`, the rules
  in `punch_detect.py`); the status line shows the last one.
- **M** toggles hybrid punches (default) vs pure physics. Hybrid: between punches the gloves follow
  tracking; a punch event (phone, or the keyboard keys) plays the authored punch path from where the
  hand is, aimed at the bag, then blends back to tracking. Score and damage come from the event.
- Head dodges: `live_pose.py` now also sends the nose, ears and hips (protocol 2; `--arms-only` sends
  the old 6 landmarks). C also sets your neutral head position. Slip left/right and duck show in the
  status line; the camera sways with your head (**V** toggles the sway).
- **O** starts/stops a DRAFT telegraphed opponent: it calls JAB (slip or duck) or HOOK (duck) with a
  300-600 ms warning; both hands raised above guard blocks either.

## Fusion filter (phone + camera)

- `fusion.py`: the filter, written the way it has to run live. The phone predicts at 100 Hz.
  Camera frames are applied at their capture time (rewind and replay). It uses a perspective
  (pinhole) camera model.
- `fuse_session.py recordings/session-<ts>`: runs the flat and perspective camera models and scores
  them: next-frame prediction, camera-dropout tracking vs freezing, reach, latency. Writes
  `fusion.txt`, `fusion.png` and `fused.csv`. `--shoulder` and `--hfov` set the camera geometry
  (results barely change across realistic values).
- `render_fusion.py recordings/session-<ts>`: `fusion_review.mp4` shows the camera view with the
  fused fist, an overhead view with the camera ray, and graphs.
- The game runs a C# port: `game/Assets/Pieced/Scripts/Tracking/FistFusion.cs` (the filter) and
  `PhoneFistFusion.cs` (live clocks and calibration). After changing `fusion.py`, port the change and
  run `export_fusion_fixture.py recordings/session-<ts>`; the Unity test `FistFusionParityTests`
  checks that the C# filter matches Python on that recording.

## Punch detection (phone fist)

- `punch_detect.py`: the rules, on the fused fist velocity plus the phone's acceleration and
  rotation rate in the camera frame. Only "attack" velocity counts (forward, up, across the body);
  a punch fires when it passes 0.3 m/s while accelerating along it at 10 m/s^2 or more (or passes
  1 m/s), never while pulling back/down/outward faster. Type from the attack direction at onset:
  mostly up = uppercut, mostly across (or across with a fast yaw) = hook, else straight. Intensity
  from the acceleration at onset. Re-arms when the attack speed drops below 0.3 m/s, 0.3 s on.
- `benchmark_punches.py recordings/session-<ts> [--set onset_speed=0.4 ...] [--list]`: runs the
  fusion filter and the detector over a recording, as the game would live. On `--protocol
  punch_types` sessions: detection rate, confusion matrix, extra events, latency from the cue and
  from motion start. On any session: events per step (sync steps should have 5 straights each,
  guard none). Writes `punches.txt` and `punches.csv` into the session folder.
- The game runs a C# port, `game/Assets/Pieced/Scripts/Tracking/PunchDetector.cs`. After changing
  `punch_detect.py`, port the change and run `export_punch_fixture.py` (it reuses the fusion parity
  fixture); the Unity test `PunchDetectorParityTests` checks C# fires the same punches.
