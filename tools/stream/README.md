# Motion stream

The game on the laptop (`MotionStreamServer`) listens on port **7777** over
UDP, TCP, or both (its `Transport` setting). The phone app and the CV pipeline
send to it; the game answers each sender with a small `ack` once a second. The
game's top-right status box (toggle with `F2`) shows the laptop's IP, connected
clients, sample rate, and dropped and recovered samples.

## Protocol (version 2)

Both transports carry the same UTF-8 JSON messages, each with a `type`:

- **UDP:** exactly one message per datagram, no newline, at most 1200 bytes.
- **TCP:** one message per line (newline-delimited). Disable Nagle
  (`TCP_NODELAY`) so samples aren't batched.

Every message carries `"v": 2` and `sid`, a random positive 31-bit session ID
the sender picks each time it starts.

| type | direction | when | fields beyond `type`, `v`, `sid` |
| --- | --- | --- | --- |
| `hello` | sender → game | first, then every 1 s | `role` (`phone`, `cv`), `name` |
| `motion` | phone → game | each IMU sample (100 Hz) | `samples`: the newest sample and the 2 before it, newest first |
| `pose` | cv → game | each camera frame | `seq`, `t`, `model`, `world`, `image`, `vis` |
| `bye` | sender → game | on disconnect | none |
| `ack` | game → sender | every 1 s per client | `last` (highest motion seq handled), `rx`, `dropped`, `recovered` |

```json
{"type":"hello","v":2,"sid":381234,"role":"phone","name":"Darren's iPhone"}
{"type":"motion","v":2,"sid":381234,"samples":[{"seq":102,"t":5123.43,"ax":0.01,"ay":-0.02,"az":0.00,"gx":0.1,"gy":0.0,"gz":-0.3,"qx":0,"qy":0,"qz":0,"qw":1,"grx":0,"gry":0,"grz":-1},{"seq":101,...},{"seq":100,...}]}
{"type":"ack","v":2,"sid":381234,"last":102,"rx":102,"dropped":0,"recovered":4}
```

### Motion sample fields

| field | meaning |
| --- | --- |
| `seq` | increments by 1 per sample |
| `t` | sender clock, seconds (iOS: seconds since boot) |
| `ax ay az` | user acceleration with gravity removed, in g (`CMDeviceMotion.userAcceleration`) |
| `gx gy gz` | rotation rate, rad/s |
| `qx qy qz qw` | attitude quaternion, `xArbitraryZVertical` reference frame |
| `grx gry grz` | gravity direction in the device frame, in g (optional; used to sanity-check attitude) |

All vectors are in the phone's device frame, not converted to Unity's axes.

### Pose fields

The CV client (`tools/cv/live_pose.py`, `role: "cv"`) sends one `pose` per
camera frame. The landmark order is left shoulder, right shoulder, left elbow,
right elbow, left wrist, right wrist (MediaPipe pose 11-16). `world` is
MediaPipe's world landmarks in metres (18 floats; origin between the hips,
+x = your left, +y = down, -z = toward the camera). `image` holds normalized
image x, y (12 floats). `vis` is MediaPipe's visibility, 0-1 (6 floats).

### Rules

- **Clients** are identified by transport, address and port, plus `sid`. A new
  `sid` from the same address is a new client; the old one is dropped.
- **Repeated samples:** the game handles a packet's samples oldest first and
  skips any `seq` it already handled, so each sample reaches game code once.
- **Drops** are counted when a newer sample is handled after a gap. A sample
  first seen as a repeat (its own packet was lost) counts as `recovered`. With
  3 samples per packet, a sample is only lost when 3 packets in a row are.
- **Poses:** only the newest is used; a pose with `seq` at or below the last
  one used is ignored.
- **Heartbeat:** the game drops a client after 2 s with no packets (`bye` drops
  it at once). Senders show "game not responding" after 3 s with no `ack` but
  keep sending.
- **Bad packets** (invalid JSON, oversized, unknown `v`) are counted and ignored.
- **Legacy v1** (no `v` field: `hello` then bare `motion`/`pose` objects, one
  per line) is still accepted over TCP for old app builds. It gets no acks and
  no timeout. It will be removed once every sender speaks v2.

In Unity, subscribe to `MotionStreamServer.SampleReceived` and `PoseReceived`.
Events are raised on the main thread before other scripts' `Update`.
`PhoneMotionPunchDetector` is a placeholder consumer: an acceleration spike
over 1.8 g throws a right straight.

## Python client and receiver

`pieced_stream.py` (standard library only) implements both sides:

- `StreamSender(host, port, role, name, transport="udp"|"tcp")` with
  `send_motion(sample)`, `send_pose(fields)`, `status()` and `close()`.
- `StreamReceiver(port, transports=("udp", "tcp"), on_sample=..., on_pose=..., on_client=...)`,
  used by `tools/cv/record_session.py`.

```sh
python3 -m unittest discover tools/stream        # protocol tests
```

## Testing without a phone

```sh
python3 tools/stream/fake_phone.py                    # game on this laptop, UDP
python3 tools/stream/fake_phone.py --transport tcp
python3 tools/stream/fake_phone.py --loss 0.2         # drop 20% of packets on purpose
```

The fake phone sends a punch spike every 2 seconds and prints the game's acks.
The automated Unity version is `Assets/Pieced/Tests/PlayMode/MotionStreamTests.cs`.

## Networking gotchas

- The phone and the laptop must be on the same network. Campus Wi-Fi often
  blocks device-to-device traffic, so if nothing arrives, connect the laptop to
  the phone's Personal Hotspot instead.
- The first time the game listens, macOS asks whether Unity may accept incoming
  connections. Click Allow, or check System Settings > Network > Firewall.
- The first time the app connects, iOS asks for Local Network access. If you
  denied it, go to Settings > Privacy & Security > Local Network > app.
- Over UDP there is no connection to fail: if the game isn't running, the
  sender just never gets an `ack`.
- A browser pointed at `http://<laptop IP>:7777` gets a "reachable" page from
  the TCP transport.
