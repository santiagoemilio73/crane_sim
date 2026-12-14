# CRANE

A robot simulator I built on Unity and ROS 2. Boats, subs, drones and ground robots share one component model, so a
navigation stack written for one can be tested on another.

![The team boat behind the first gate of a RoboBoat course](Docs/media/readme/roboboat_chase.jpg)

- RoboBoat and RoboSub worlds with HDRP water, buoyancy and hydrodynamics.
- LiDAR, RGB and depth cameras, GPS and IMU over a ROS-TCP bridge. A Nav2 loop runs against it.
- Three fidelity tiers. T0 is abstract, T1 is a fast dynamic model, T2 is Unity. One seed makes the same course in all
  three.
- A batched engine runs thousands of seeds at once.
- Named profiles such as `train-gpu` and `replay-high` switch speed and fidelity without touching scenes.

The target is valid simulated seconds per wall-clock second, not frame rate. Four 2x workers with depth, detections and
LiDAR reached 8.0. Eight nonvisual aquatic workers reached about 25.8. Both numbers are from one machine and scene.

| | |
|---|---|
| ![Boat in front of the marina docks](Docs/media/readme/roboboat_docks.jpg) | ![Buoy channel](Docs/media/readme/roboboat_channel.jpg) |
| ![Underwater pool course](Docs/media/readme/sub_course_view.jpg) | ![AUV in the pool](Docs/media/readme/sub_rov_pool.jpg) |

## Quickstart

```sh
./install.sh --yes --components core,fast
crane doctor
crane sim up roboboat-high
```

To run the sim without a checkout, use `install.sh --release` ([install](Docs/Install.md)). `crane help` lists
every command. Without an install, `bin/crane` runs this checkout.

Docs: [CLI](Docs/CLI.md) · [install](Docs/Install.md) · [engine](Docs/Engine.md) ·
[physics and modes](Docs/SimulationPhysicsAndRuntimeModes.md) · [performance](Docs/PerformanceEngineering.md) ·
[vision datasets](Docs/Vision.md) ·
[code map](crane/README.md)
