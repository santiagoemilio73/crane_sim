# Boat payload: ball dropper and water gun (RoboBoat Task 4)

RoboBoat's Task 4 (supply drop, the 2027 "Delivery Run") scores delivering racquetballs and water to
target vessels: black hulls with a black plus take balls, yellow or orange hulls with a black triangle take
water. The course already places those hulls (`Assets/Scripts/Course/RoboBoat/Tasks/SupplyDropTask.cs`).
This page covers the boat's side: a ball dropper and a water gun the autonomy stack can fire in the sim,
hull receivers that notice a delivery, and the referee check that scores it.

## Turning it on

Start the player with `--crane-payload`. Without it nothing on this page exists in the run. Through `crane sim up`,
extra player flags go after `--`:

```bash
crane sim up roboboat-high -- --crane-payload
```

```text
--crane-payload                 fit the ball dropper and the water gun, and a receiver on every supply-drop hull
--crane-ball-topic T            default /pins/ball_dropper
--crane-water-topic T           default /pins/water_gun
--crane-payload-balls N         balls in the magazine, default 3
--crane-ball-speed V            m/s at the chute, default 3.3
--crane-ball-pitch DEG          above the bow, default 30
--crane-ball-mount x,y,z        chute in the boat's ROS body frame (m; x forward, y left, z up), default 0.55,0,0.30
--crane-water-speed V           m/s at the nozzle, default 6.5
--crane-water-pitch DEG         default 18
--crane-water-mount x,y,z       default 0.50,0,0.35
```

The player logs `CRANE_PAYLOAD_FITTED ...` once the dropper and the gun are on the boat.

## Commanding it

The topics and message are the boat's own: astro_dock's pin owner (`tether`) exposes every pin as
`/pins/<name>`, `std_msgs/Float64` in the pin kind's units, and a switch is 0 or 1. A real actuator driver
written against tether therefore works against the sim unchanged.

- **Ball dropper** (`/pins/ball_dropper`): each rising edge (the value going from below 0.5 to 0.5 or more)
  releases one ball. Hold it high and nothing more happens; go back to 0 and pulse again for the next ball.
  The magazine holds 3 (the team's count); an empty one releases nothing (`CRANE_PAYLOAD_BALL_EMPTY`).
- **Water gun** (`/pins/water_gun`): sprays while the value is 0.5 or more, and goes safe (off) once no
  command has arrived for 1 s, like tether's `timeout=1.0` switch. Keep publishing to keep it on.

```bash
# one ball
ros2 topic pub --once /pins/ball_dropper std_msgs/msg/Float64 "{data: 1.0}"
ros2 topic pub --once /pins/ball_dropper std_msgs/msg/Float64 "{data: 0.0}"
# water for as long as this runs
ros2 topic pub -r 5 /pins/water_gun std_msgs/msg/Float64 "{data: 1.0}"
```

The defaults aim at the team's standoffs (`mhseals_nav/config/tasks/supply_drop.yaml`): with the boat's
centre 1.5 m from a ball hull's centre the ball lands on it, and 3.0 m from a water hull the spray reaches it
(drag-free ranges about 0.96 m from the chute and 2.53 m from the nozzle; `PayloadTests` pins them).

## What the sim does

- **Balls** are 57.15 mm, 40 g rigidbodies (`Assets/Scripts/Controllers/Payload/BallDropper.cs`), released at
  the chute with the boat's own velocity added. They ignore the boat's colliders, bounce off everything else,
  and are gone once they fall a metre below the boat (into the water) or after 30 s.
- **Water** is simulated droplets, not rigidbodies (`WaterGun.cs`): 40 a second, a 2 degree spread, gravity
  and a light drag, raycast each physics step. A droplet that meets a hull tells its receiver; one that meets
  anything else stops there.
- **Receivers** (`Assets/Scripts/Course/Runtime/PayloadReceiver.cs`) sit on every supply-drop hull:
  - a catch volume over the deck (1.4 x the hull's footprint radius square, 0.30 m tall): a ball that enters
    it falling (not rising) is held there and counted. The hull's convex collider has no well, so the volume
    stands in for one.
  - a water clock: it runs while droplets keep landing on any part of the hull (hull or sail), within 0.25 s
    of the last one.

Both are simplifications of the real targets: the real ball has to land in the boat's well, and the real
water has to hit the target on the sail. Tighten them when the team knows the real targets' geometry.

## What it logs, and how it is scored

Each receiver writes the running total of what reached its hull to the session's `states.jsonl`
(`CourseStateRegistry.Log`), as `{t_sim, id, value}` lines:

```json
{"t_sim": 0.0, "id": "supply_drop.ball1.ball", "value": "0"}
{"t_sim": 0.0, "id": "supply_drop.ball1.water", "value": "0.0"}
{"t_sim": 41.3, "id": "supply_drop.ball1.ball", "value": "1"}
```

A fitted run starts with a 0 for every hull, which is how the referee tells "nothing delivered" from "no
payload on this run". `Tools/Sim/course_truth.py explain` turns the lines into supply-drop facts, and
`judge/packs/roboboat_course/referee.py` judges them:

| verdict | when |
| --- | --- |
| N/A | no payload lines at all (the run had no `--crane-payload`) |
| PASS | at least one delivery (a ball in a ball hull, or 3 s or more of water on a water hull, as astro_dock's actuator HIT evidence), nothing delivered to the wrong kind of hull, no contact |
| FAIL | otherwise; the checks say which part failed |

```bash
python3 -m judge.packs.roboboat_course SESSION_DIR supply_drop
python3 Tools/Sim/course_truth.py explain SESSION_DIR
```

Referee fixtures: `Tools/RoboBoat/tests/referee/supply_*` (written by `make_referee.py`).

## Not done yet

- The boat stack's actuators (`mhseals_nav/tasks/actuators.py`) are still stand-ins; a driver that commands
  these pins and reports HIT from the sim's evidence would let the mission tree run Task 4 end to end.
- The sim does not publish `/pins/state` for its two pins.
- RoboCommand's choice of target vessel (2027 rules) is not modelled; every delivery to the right kind of
  hull counts.
