# CV experiments

MediaPipe pose tracking from the laptop webcam. Setup (creates `.venv/`, downloads models; both git-ignored):

```sh
tools/cv/setup.sh
```

**On Windows** (PowerShell): `powershell -ExecutionPolicy Bypass -File tools\cv\setup.ps1`, then
use `.venv\Scripts\python.exe` wherever this README says `.venv/bin/python`. Differences
(`compat.py` handles them):
- Cameras open through DirectShow in MJPG mode (a C920 only reaches 30 fps at 720p that way).
  Camera indices can differ from macOS: `benchmark_pose.py --list-cameras`.
- MediaPipe has no GPU delegate on Windows, so everything runs on the CPU and `live_pose.py`
  defaults to the **full** model (heavy is ~60 ms/frame on a CPU, too slow to run live;
  `--model lite` is cheaper and was as steady as heavy on the GPU in `cv_latency.py`).
- Recordings get `landmarks_heavy_cpu.csv` instead of `_heavy_gpu`; the analysis scripts fall back
  to it. Recordings made on the Mac work on Windows and vice versa.
- No AirDrop (AWDL) check; Wi-Fi power saving can cause similar stalls.
- Allow Unity (and Python) through Windows Firewall on **private** networks when asked, or the
  phone can't reach port 7777. The phone and the PC must be on the same Wi-Fi.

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

**Phone fists (phone + camera fusion).** With the phone app streaming too, a fist holding a phone
uses the fusion filter (real depth) instead of camera-only depth. One or two phones work, one per
hand: the first phone to connect is the right fist, the second the left.
1. In Play mode, check the status line says which phone is in which hand. Press **H** to swap them
   (with one phone, H moves it to the other hand).
2. Press **C**, then get into guard during the 3 s countdown and hold still for 1 s after it.
3. When the status says *SLIDE*, slide the phone fist(s) side to side for 4 s (straight across, as
   in the recordings' `calib_slide` step; with two phones, slide both together). This tells the
   game which way the camera faces in each phone's compass frame.

The status line then shows the live depth per fist. Press C again to recalibrate if you move or
turn; swapping hands or reconnecting a phone also needs a recalibration. A fist without a phone
stays camera-only.

**Punch types.** Each phone fist runs `punch_detect.py`'s rules (ported to `PunchDetector.cs`),
which name every punch straight, hook or uppercut from its direction in the first ~50-100 ms.
To measure and tune them, record labelled punches and score them:

    .venv/bin/python record_session.py --camera 0 --protocol punch_types --punches 8 [--hand left]
    .venv/bin/python benchmark_punches.py recordings/session-<timestamp> [--set hook_ratio=0.6 ...]

`--source phone` runs the same rules on the phone alone (`phone_only.py`: no camera, no fusion
filter; forward comes from the session's `sync_start` jabs, standing in for a "throw 3 straights"
calibration), so one recording compares both. Throw ONE punch of the prompted type with the phone fist on each beep. The report has a confusion
matrix (prompted vs detected type), misses, double fires and latency. After changing a threshold,
change it in `PunchDetector.cs` too and re-export the parity fixture (`export_punch_fixture.py`).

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
