# CRANE simulation physics and runtime modes

This guide is the practical reference for vehicle authors, navigation developers, training
operators, and replay users. It describes what the current checkout actually simulates, the
coordinate and lifecycle conventions that components rely on, and how to launch each supported
runtime profile. Architecture rationale and measured performance remain in
[ArchitectureAndDesign.md](ArchitectureAndDesign.md) and
[PerformanceEngineering.md](PerformanceEngineering.md).

## Physical and software conventions

### Units and coordinate frames

CRANE uses SI units unless a serialized field or API explicitly says otherwise:

| Quantity | Convention |
|---|---|
| Position, distance | metres |
| Linear velocity | metres/second |
| Linear acceleration | metres/second² |
| Mass | kilograms |
| Force | newtons |
| Torque | newton-metres |
| Unity inspector angles | normally degrees |
| Angular velocity and hydrodynamic rates | radians/second unless the API says degrees |
| Simulation time | scaled Unity seconds |

Unity world space is left-handed and Y-up. A normally oriented vehicle uses local `+Z` as
forward, `+X` as right, and `+Y` as up. ROS messages use the conversions supplied by the Unity
ROS-TCP Connector, principally ROS FLU body coordinates (forward, left, up). Code that converts
between Unity and ROS must use `ROSGeometry` conversion helpers or an explicitly tested mapping;
do not swap or negate axes ad hoc. `FossenDynamics`, for example, forms its six-state body vector
in ROS FLU and converts the resulting force/torque back into Unity coordinates before applying it.

Topic frame IDs are strings configured on sensor components, such as `base_link`, `imu_link`,
`lidar_link`, and `front_camera_link`. A frame ID does not itself create or publish a TF edge.
The scene/prefab transform hierarchy and the external ROS TF configuration must agree. The
opt-in production navigation adapter described below is the exception: it publishes the
authoritative `odom -> base_link` edge together with odometry from the same PhysX body.

### Time and stepping

The project setting is a fixed physical step of `0.02` simulated seconds (50 Hz). A process-wide
CRANE clock advances its authoritative tick exactly once per Unity `FixedUpdate`. Scene loads
start a new episode generation. `Time.timeScale` changes how rapidly Unity attempts to execute
fixed steps in wall time; it does not enlarge the physical timestep.

Simulation-critical code still uses Unity lifecycle callbacks:

- `Awake`: cache required bodies/configuration and install transport helpers.
- `Start`: resolve cross-component references and allocate persistent buffers.
- `FixedUpdate`: actuator dynamics, forces, wheel/rotor commands, sensor schedules, and normal ROS
  publication schedules.
- `Update`/`LateUpdate`: presentation and a small number of legacy components.
- render callbacks and `AsyncGPUReadback`: RGB/depth acquisition.
- ROS and ArduPilot JSON/SITL callbacks: enqueue commands; actuator mutation occurs at a fixed-step boundary.
- `WaitForFixedUpdate`: authoritative replay capture after physics.

`Physics.Simulate()` alone does not invoke these callbacks. CRANE therefore does not currently
support a safe manual-step mode; using it would skip systems or run them twice.

### Physics bodies and contacts

`IPhysicsBody` is the shared force/pose abstraction. `RigidbodyAdapter` and
`ArticulationBodyAdapter` supply the implementation for Unity PhysX bodies. Normal vehicle motion
must come from forces, torques, WheelCollider commands, articulation drives, gravity, and contact.
Direct transform or velocity assignment is reserved for reset and authoritative replay.

Mass, inertia tensor, centre of mass, collider geometry, solver settings, and collision layers
are part of the physical model. Rendering LOD must not silently replace collision or sensor-query
geometry. WheelCollider tire friction is its own slip/friction model and does not use ordinary
`PhysicsMaterial` friction in the same way as a normal collider.

Collision-layer ownership is a project convention, not presentation LOD:

| Layer | Ownership |
|---|---|
| Environment | fixed terrain, pool walls, shore, tents, and other physical world geometry |
| Vehicle | colliders owned by a Rigidbody or ArticulationBody vehicle |
| DynamicObstacle | physical or script-moved docks, buoys, and obstacles |
| SensorQuery | geometry visible to explicit sensor queries but excluded from contacts |
| SimulationTrigger | trigger volumes that overlap vehicles/dynamic obstacles without contact response |

Production aquatic scenes follow this convention; Default-layer objects there have no colliders.
`CraneCollisionLayerAudit.Run` emits a machine-readable scene/prefab audit, while
`CraneCollisionLayerAudit.MigrateProduction` applies the deterministic classification and rejects
conflicting prefab ownership. Required contacts and exclusions must pass `--crane-collision-validation`
after any layer or collider edit.

## Surface-vehicle physics

The production `Roboboat Course` vehicle is a force-driven Rigidbody system coupled to HDRP
water. Its physical chain is:

```text
HDRP spectrum and displacement
  → CPU-accessible water search data
  → moving water patch around the hull
  → clipped submerged hull mesh
  → buoyancy/current/hydrodynamic forces
  → thruster forces and PhysX contacts
  → Rigidbody integration
```

`Submersion` constructs a grid patch around the hull. `Patch` batches HDRP
`WaterSimulationSearchJob` searches with an eight-iteration limit, 0.01 m error target, and water
deformation enabled. The hull mesh is clipped against that sampled surface to obtain submerged
triangles, face centres/normals, centroid, and displaced volume.

`Buoyancy` applies Archimedes' force at the calculated centre of buoyancy:

```text
F_b = ρ_water · g · V_displaced
```

where the checked-in constants use water density and gravitational acceleration in SI units.
`GeneralDynamics` can apply face-based viscous resistance and pressure/suction drag using the
local point velocity `v_body + ω × r`, submerged face area, and face normal. `Current` computes
quadratic relative-flow force per submerged face. Spatial HDRP current maps are queried per face;
when both large- and ripple-current maps are disabled, the uniform direction is queried once per
hull/tick and shared.

`Thruster` is a rotating-motor model with water-dependent thrust. It applies force at the
thruster location using:

```text
F = sign(ω) · ω² · K_thrust · direction · submersionFraction
```

Reverse thrust is multiplied by the configured `backK`. The submersion fraction ramps from zero
to one over the configured thruster height. Because the force is applied away from the centre of
mass, PhysX naturally produces the corresponding moment.

Optional `WindForce` integrates exposed mesh faces against a configured horizontal wind vector.
This is a simplified force model and is not a calibrated atmospheric solver.

Do not stack multiple buoyancy or drag implementations on the same hull unless the combined model
is intentional and validated. `Buoyancy`, voxelized buoyancy, simple drag, `GeneralDynamics`, and
`FossenDynamics` are alternative/complementary building blocks, not automatic fidelity tiers.

## Underwater-vehicle physics

Underwater vehicles use the same HDRP search, submersion, buoyancy, current, thruster, and PhysX
contact foundations as surface craft. The important differences are full or near-full
submersion, six-degree-of-freedom actuation, and stronger rotational/heave hydrodynamics.

`FossenDynamics` implements a configurable diagonal six-DOF approximation with:

- linear and quadratic damping in surge, sway, heave, roll, pitch, and yaw;
- diagonal added-mass derivatives;
- the added-mass Coriolis wrench −C_A(ν)ν for that diagonal M_A, which does no work;
- body-relative linear and angular velocity transformed through ROS FLU conventions.

The implementation estimates acceleration by a fixed-step finite difference (skipped on the first
tick and after an episode reset, so neither produces an impulse) and applies the sum of enabled
damping, Coriolis, and added-mass forces in body axes. `PhysicsInvariantTests` guard these laws. Coefficients must be identified for the actual
vehicle; the defaults are not universal hydrodynamic truth.

`FullOmniController` maps translation plus roll/yaw requests to four horizontal corner thrusters
and two vertical thrusters. `OmniXController` maps planar translation/yaw to four X-layout
thrusters. These classes are command mixers, not dynamics models. Real behavior still comes from
the configured motor/thruster, hull, mass/inertia, and water components. `Ballast` is a simple
offset downward force for Rigidbody experiments, not a dynamic ballast-tank/fluid model.

Aquatic execution is not graphics-free. HDRP's GPU simulation and readback must remain alive for
valid hull queries. Linux aquatic workers currently require a graphics-capable Vulkan path and
`SDL_VIDEODRIVER=x11` on the validated machine. `-nographics` aquatic runs are rejected by the
`train-cpu` profile rather than silently changing the physical water field.

## Ground-vehicle physics

The current representative land fixture is `AckermannRoverDynamics`, a four-wheel Rigidbody
vehicle backed by PhysX `WheelCollider`s. It does not set transforms or body velocity during
ordinary motion.

Inputs are normalized throttle `[-1, 1]`, steering `[-1, 1]`, and brake `[0, 1]`. The current
fixture is four-wheel drive: every wheel receives the filtered motor torque. Motor response is a
first-order lag:

```text
response = 1 - exp(-fixedDeltaTime / motorTimeConstant)
appliedTorque = lerp(appliedTorque, targetTorque, response)
```

Torque is suppressed when the configured maximum forward/reverse speed is reached. With no
throttle or brake command, a rolling-resistance brake torque is estimated from vehicle weight,
wheel radius, coefficient, and wheel count. An explicit brake command scales the maximum brake
torque.

Front-wheel steering uses Ackermann geometry. For wheelbase `L`, track `W`, and requested centre
steering angle `δ`, the centre radius is `R = L / tan(|δ|)`. Inner and outer wheel angles use
`atan(L / (R ∓ W/2))` and are rate-limited per fixed step. Wheel suspension, tire slip curves,
spring/damper values, wheel mass/radius, chassis mass/inertia, and centre of mass remain serialized
WheelCollider/Rigidbody properties in the validation scene.

The current automated fixture validates flat-ground acceleration, coast-down, braking distance,
and turning-radius response. Slope hold, curb traversal, suspension transients, calibrated slip,
skid steering, and physical omni wheels remain unqualified. Existing Ackermann/omni controller
names elsewhere in the project must not be treated as proof of those physical models.

## Aerial-vehicle physics

`MultirotorDynamics` is the current quadrotor vertical slice. It is a six-DOF Rigidbody with rotor
forces applied at four serialized transforms ordered front-left, front-right, rear-right,
rear-left. Mixer inputs are normalized collective `[0, 1]` and roll/pitch/yaw `[-1, 1]`. The
direct actuator contract accepts four normalized targets in the same FL/FR/RR/RL order; the UDP
adapter maps servo channels 0–3 to those targets and only applies them through `FixedUpdate`.

The mixer adds bounded axis terms to collective and clamps each normalized motor target. Motor
speed follows a first-order lag. Per-rotor thrust and reaction torque are:

```text
T_i = T_max · motorSpeed_i²
τ_i = yawSign_i · T_i · reactionTorquePerThrust
```

`AddForceAtPosition` generates roll/pitch moments from rotor placement. Alternating reaction
torque signs generate yaw. Hover speed is computed analytically as
`sqrt(mass · |g| / (4 · T_max))`.

Air-relative local velocity includes steady wind plus a sinusoidal gust. Each body axis receives
linear-plus-quadratic drag, and local angular rates receive axis-wise angular damping. Unity
supplies gravity, inertia integration, collision, takeoff, landing, and ground contact. The
current validation checks hover equilibrium, vertical acceleration, roll/pitch/yaw response,
motor saturation, wind/gust displacement, and landing.

This is not yet a calibrated production airframe. Propeller RPM/aerodynamic lookup tables,
voltage/battery sag, rotor inflow, ground effect, sensor/flight-controller qualification, and a
real PX4/ArduPilot flight-controller process remain future work. The direct-PWM UDP fixture
validates transport-to-plant actuation, not autopilot behavior.

## Sensors, ROS, and actions

RGB and GPU `32FC1` depth use bounded asynchronous readback queues. Depth is independent of RGB;
Train-GPU disables RGB but preserves GPU depth. Train-CPU replaces configured GPU depth components
with persistent, batched PhysX raycasts and Burst packing while leaving every `Camera` disabled.
Both backends publish top-to-bottom `32FC1` optical-axis Z in metres. Geometric misses outside the
near/far interval are quiet NaN. The current image contract records width, height,
encoding, row step, optical frame, acquisition tick/time, completion tick/time, episode, and byte
count in replay metadata. Camera info is published separately.

Geometric depth uses physical colliders and camera culling layers. It correctly models opaque
collider occlusion, thin colliders, and moving geometry, but it does not infer alpha-tested or
transparent appearance and cannot see an HDRP water surface without matching query geometry.
Those semantics are why it is currently a non-aquatic backend rather than a drop-in claim of GPU
image equivalence.

LiDAR uses persistent native arrays, Burst ray-command generation, hit classification/compaction,
scan summaries and PointCloud2 packing, plus batched PhysX raycasts. Exact legacy local-frame
conversion remains managed only for actual hits. The production 72,000-point scanner uses batch
size 64. Both training profiles disable presentation-only LiDAR debug rays without changing the
scan or PointCloud2 contract. Semantic 3D
detections use registered scene objects, camera frustum/range tests, centre-ray occlusion, and a
distance-based confidence model without RGB inference. If the aggregate centre is blocked, a
bounded adaptive path probes cached renderer centres and scales confidence by the visible sample
fraction; it does not expose every known object. Complex partial geometry, class confusion,
correlated noise, false negatives/positives, and temporal latency models remain limited.
The built-in `--crane-detection-visibility-validation` fixture covers clear, centre-occluded with
exposed component renderers, and fully occluded geometry; it is not a complete sensor-noise model.

ROS publishers run from simulated-time schedules and retain fractional period remainder. ROS or
SITL callbacks enqueue commands; `CraneActionGate` checks episode, sequence, source observation,
receive tick, and bounded-lag policy before fixed-step application. `--crane-disable-ros` suppresses
ROS-TCP and SITL while still exercising message construction for benchmarks. Use
`--crane-disable-ros-tcp` or `--crane-disable-sitl` when only one boundary should be disabled. This is not end-to-end
zero-copy: ROS-TCP remains a serialization boundary.

The optional production aquatic adapter subscribes to `geometry_msgs/TwistStamped` and maps ROS
FLU forward/lateral/yaw commands into the Omni-X mixer. It never mutates thrusters in the ROS
callback: a single-slot mailbox applies the newest valid command in `FixedUpdate`, and a
simulated-tick watchdog commands zero after a bounded hold interval. The header stamp is converted
to the source-observation tick. `OmniXController` combines translation and yaw before normalizing
all four thrusters, so a curved Nav2 command no longer discards its forward component.

Enable it with `--crane-ros-cmd-vel /crane/cmd_vel_stamped`. Velocity normalization defaults to
1 m/s and 1 rad/s and can be set with `--crane-cmd-vel-linear-scale` and
`--crane-cmd-vel-yaw-scale`. Use `--crane-command-timeout-ticks` for the hold watchdog and
`--crane-action-policy bounded --crane-max-action-lag-ticks N` for stale-action rejection.

Enable authoritative navigation state with `--crane-ros-nav-state`. The adapter locates the same
Rigidbody or ArticulationBody that owns the production Omni-X controller and publishes
`nav_msgs/Odometry` on `/crane/odom` plus `odom -> base_link` on `/tf` at 50 Hz. It also publishes
`base_link` edges for the discovered `lidar_link`, `front_camera_link`, `imu_link`, and `gps_link`
so task sensors have a coherent TF tree. Pose conversion is
Unity `(x,y,z)` to ROS `(z,-x,y)`; both linear and angular velocities are first transformed into
the body frame and then converted to ROS FLU. Odometry and TF share the same episode-relative
timestamp. Override topics, frames, or rate with `--crane-ros-odom-topic`,
`--crane-ros-tf-topic`, `--crane-ros-odom-frame`, `--crane-ros-base-frame`, and
`--crane-ros-nav-state-hz`; override the comma-separated child set with
`--crane-ros-nav-child-frames` or pass `none`.

### Boat thruster PWM input and sensor contract

`--crane-ros-thruster-pwm [/thrusters/pwm]` drives the four thrusters from
`std_msgs/UInt16MultiArray` ESC pulse widths (physical outputs 1-4, microseconds): the signal the
boat's ODROID puts on its PWM pins. mhseals_hardware's `thruster_pwm_node` publishes it with
`output_backend: topic`, after the boat's own mixer, channel map and calibration, so the simulator
exercises the tuned allocation rather than `OmniXController`'s mixer. Each pulse maps through the
shared `EscPwm` model (1100-1900 us, 1500 neutral) onto `+/-ThrusterConfig.GetMaxCommand()`;
`--crane-pwm-deadband` adds an ESC deadband in microseconds. `--crane-pwm-outputs FL,FR,RR,RL`
names the physical output wired to each thruster (default `1,2,3,4`), the simulator's equivalent
of the boat wiring that `thruster_identify` discovers. Like the velocity input it enqueues in the
callback, applies in `FixedUpdate`, and goes neutral after `--crane-command-timeout-ticks`; the
publisher repeats at 20 Hz so silence means a lost link. The input refuses to start beside
`--crane-ros-cmd-vel` or without `--crane-disable-sitl`, so two thruster sources never fight.

Driving the sim boat by hand (`crane sim up` starts the player with this input):

```bash
docker exec -it sim_up_ros bash -c 'source $BASH_ENV 2>/dev/null
  ros2 topic pub -r 20 /thrusters/pwm std_msgs/msg/UInt16MultiArray "{data: [1300,1300,1700,1700]}"'   # forward
```

The four values are physical outputs 1-4, microseconds, in the order FL, FR, RR, RL (with the default
`--crane-pwm-outputs 1,2,3,4`); 1500 is neutral, 1100 and 1900 are full reverse and full forward. Publish at
about 20 Hz: the boat goes neutral 25 physics ticks (0.5 s) after the last message.

| Motion | `data` (FL, FR, RR, RL) |
| --- | --- |
| forward | `[1300,1300,1700,1700]` |
| reverse | `[1700,1700,1300,1300]` |
| turn left in place (counter-clockwise) | `[1700,1300,1700,1300]` |
| turn right in place | `[1300,1700,1300,1700]` |
| sway left | `[1700,1300,1300,1700]` |
| forward while turning left | `[1500,1300,1700,1500]` |
| no thrust | `[1500,1500,1500,1500]` |

The rows are the boat's thruster matrix (`mhseals_hardware` `thruster_matrix`: surge, sway and yaw columns per
thruster) at +/-200 us. Four equal values cancel out, because the thrusters sit on the four diagonals: all four
at 1700 pushes diagonally against itself and the boat stays put. A mission or the boat's own
`thruster_pwm_node` publishing on the same topic competes with a manual publisher; stop it first.

`--crane-roboboat-contract` publishes what the boat's flight controller provides through MAVROS,
letting mhseals_nav's localization run unchanged with `odom.launch.py fcu:=false` and no ArduPilot:

| Topic | Type | Content |
| --- | --- | --- |
| `/odom/mavros` | `nav_msgs/Odometry`, 20 Hz | `odom` pose, body-frame (`base_link`) velocity; `--crane-fcu-velocity-sigma` adds noise |
| `/imu/raw` | `sensor_msgs/Imu`, 20 Hz | attitude, body rates and specific force (+g up at rest), `base_link` |
| `/gps/fix` | `sensor_msgs/NavSatFix`, 5 Hz | ENU position about `--crane-gps-origin lat,lon`; `--crane-gps-sigma` adds noise |

Frames follow REP 103 and the RoboBoat bow correction used by `CraneROSNavigationState`. The scene's
own `Imu` and `GPS` components are disabled under the contract: they publish the same topics
without the bow correction and with an empty fix. Ground truth stays on `/crane/odom` for scoring
but without `odom -> base_link` TF, which the EKF owns. `--crane-contract-seed` fixes the noise.

The boat's full stack therefore runs as:

```bash
<player> --crane-disable-sitl --crane-ros-thruster-pwm --crane-roboboat-contract
ros2 launch mhseals_nav robot.launch.py sim:=true fcu:=false
ros2 run mhseals_hardware thruster_pwm_node --ros-args -p output_backend:=topic
```

`python3 -m Tools.SimCheck axis RESULT.json` checks a command-response result against the FLU axis
contract. Step, speed and Nav2 runs on this stack are `astro test steps|speed|nav2` on `astro sim`.

`Clock.time` and published `/clock` are episode-relative, not process-uptime-relative. Scene load
or an explicit in-place reset starts the authoritative episode clock at zero. Runtime scene
selection disables the transient initial scene's sensors and transports before their `Start`
methods run, so only the requested scene owns the ROS graph.
On scene reload, the scene-owned `ROSConnection` cancels and joins its connection task before it is
destroyed. The paired endpoint must remove that socket's ROS nodes on disconnect; the validated
companion is `astro_dock` commit `3620237` (endpoint commit `3c3d405`). This prevents stale
callbacks and duplicate rosout node names when the replacement scene registers the same topics.

### Boat payload (RoboBoat Task 4)

`--crane-payload` fits a ball dropper and a water gun to the boat, commanded on the boat's own pin topics
(`/pins/ball_dropper`, `/pins/water_gun`, `std_msgs/Float64` switches, as astro_dock's tether), and gives
every supply-drop hull a receiver that logs what reaches it to `states.jsonl` for the referee. Without the
flag nothing changes. Flags, behaviour and scoring: [Payload](Payload.md).

## Runtime profiles

Profiles are presets over subsystem gates and presentation ownership. They do not select a
different physics implementation unless stated explicitly.

| Profile | Rendering and sensors | Physics/control intent | Current validation |
|---|---|---|---|
| `train-gpu` | RGB and spectators off; depth, detections, LiDAR and navigation sensors retained | Accelerated graphics-backed training, including aquatic | Roboboat valid at about 2× on reference hardware |
| `train-cpu` | All Cameras off; RGB/GPU passes off; geometric `32FC1` depth, camera info, detections and non-camera sensors remain | Strict `-nographics` non-aquatic training | Dense depth plus land/multirotor fixtures pass at 2×; 1/2/4/8 worker sweep valid; aquatic rejected |
| `interactive-low` | Task sensors unchanged; spectator/window defaults to 960×540 | Human/Nav2 development on weaker hardware | Aquatic validity retained; modest GPU saving |
| `interactive-high` | Full presentation and configured sensors | Human parameter tuning and Nav2 development | Profile application validated; hardware cost is scene-dependent |
| `evaluation-high` | Full presentation and configured sensors | Live high-fidelity evaluation | Implemented; task-specific evaluation remains user-owned |
| `replay-high` | Full presentation and arbitrary spectator view | Authoritative state playback; live vehicle physics/controllers disabled | Aquatic v5 replay validated |
| `custom` | Only explicit `--crane-disable-*` flags | Experimental combinations | Must be validated by the operator |

Every applied profile logs `CRANE_RUNTIME_PROFILE_RESOLVED`. Use
`--crane-runtime-report PATH` for the same data as JSON. It includes the resolved graphics device,
sensor gates, LiDAR debug-ray state, camera ownership, water-surface count, and aquatic
graphics-free status.

### Boat plant profiles

The RoboBoat plant (hull, added mass, damping, thrusters) comes from one profile asset in
`Assets/Config/Boats/Resources/`. Pick it with one flag; the default is `ideal`.

| `--crane-boat-profile` | Use it for | Numbers |
|---|---|---|
| `ideal` | Validating logic and ideas: nominal geometry, symmetric priors, no lag, dead band or noise | Priors (`Tools/Characterization/profiles/ideal.json`) |
| `characterized` | Runs that should behave like the real boat | Ideal, overwritten only where real data passed the quality gate; every parameter records its status and reason |

- `--crane-boat-profile-json PATH` overrides the selected asset with a profile JSON (same schema).
  For the sim vessel, use `Tools/Sim/sim_up up --profile-json PATH.json`.
- Every run logs `CRANE_PLANT_APPLIED profile=<name> sha256=<profile json> status=<summary>`.
  A result is only comparable with another
  result that has the same profile and sha256. `--crane-roboboat-legacy-physics` keeps the authored
  scene physics instead and logs `CRANE_PLANT_LEGACY`.
- Calibration faults (`--crane-calibration-faults`) are a separate error layer on top of either
  profile. They never change the profile's numbers.
- Today `characterized` equals `ideal`: the only saved characterization is crane's own
  `config/sim/hardware_crane.yaml`, which the gate rejects as `SIM_DERIVED`
  (`Tools/Characterization/profiles/characterized.gate.json` has the reasons).

To refresh `characterized` from a field survey (mhseals_testing characterization-v2), run:

    python3 -I Tools/Characterization/import_yaml.py --yaml <data>/characterization/<fit>-survey.yaml \
        --out-profile Tools/Characterization/profiles/characterized.json \
        --out-report Tools/Characterization/profiles/characterized.gate.json
    <Unity> -batchmode -quit -projectPath . -executeMethod \
        Sim.Physics.Water.Boat.Editor.CraneBoatProfileImport.ImportFromCommandLine \
        --crane-profile-json Tools/Characterization/profiles/characterized.json \
        --crane-profile-asset Assets/Config/Boats/Resources/Characterized.asset

The gate attributes every rejection to its source and never to the hull:
- provenance: `SIM_DERIVED`, `PROVENANCE_MISSING` (also a dirty mhseals_testing tree), `CALIBRATION_INVALID`;
- conditions: `CONDITIONS_POOR`;
- procedure: `HOLD_INVALID:baseline_unsettled` means the coast before a hold was too short.

`M_eff` stays at its prior until a survey records t95.

### Viewer camera

`Sim.Utils.Viewer.ViewerCameraRig` drives the on-screen camera. It follows whatever robot is spawned, with damped position and heading plus a fraction of the robot's roll and pitch, and it eases between presets instead of cutting. A runtime bootstrap attaches it to the enabled screen camera (one with no target texture), taking the robot from the camera's mount or from the scene's first articulated root. Sensor cameras, the water update driver and profiles with spectators off are left alone, and the rig never creates a camera. It stays off without graphics, in batch mode unless `--crane-viewer-preset` is given, and with `--crane-disable-viewer-camera`. The evidence overlay holds its fixed shot through the same rig.

Settings live in `Assets/Config/Viewer/Resources/ViewerCamera.asset`: damping time constants, roll fraction (0.2), transition time, orbit sensitivity, pitch limits, key bindings and presets. Keys use Input System paths. The default presets are 1 Chase, 2 Side, 3 Front, 4 Corner, 5 Overhead, 6 Map (north-up), 7 Task (frames the task area nearest the robot, from `--crane-roboboat-course` truth when present, otherwise the scene's root groups) and 8 Course. V cycles the presets. Right-drag orbits, the scroll wheel zooms, and reselecting a preset unwinds the orbit. Runtime flags: `--crane-viewer-preset NAME`, `--crane-viewer-roll F` and `--crane-viewer-target NAME`.

## Build and launch examples

Build the Linux player:

```bash
unity build /path/to/crane_sim \
  --editor-version 6000.5.10f1 \
  --target StandaloneLinux64 \
  --execute-method CranePerformanceBuild.BuildLinuxWorker \
  --allow-dirty-build --format json --no-tail
```

List profiles without entering a scene:

```bash
./Builds/CRANE-Worker/CRANE.x86_64 -batchmode -nographics \
  --crane-list-profiles
```

Run an interactive high-fidelity scene. `--crane-scene` works for ordinary profile launches:

```bash
SDL_VIDEODRIVER=x11 ./Builds/CRANE-Worker/CRANE.x86_64 \
  -screen-fullscreen 0 -screen-width 1280 -screen-height 720 \
  --crane-profile interactive-high \
  --crane-scene "Roboboat Course" \
  --crane-runtime-report ./runtime-profile.json
```

Run the weak-hardware interactive profile without changing robot sensor RenderTextures:

```bash
SDL_VIDEODRIVER=x11 ./Builds/CRANE-Worker/CRANE.x86_64 \
  -screen-fullscreen 0 \
  --crane-profile interactive-low \
  --crane-interactive-width 960 --crane-interactive-height 540 \
  --crane-scene "Roboboat Course"
```

Run a graphics-backed aquatic Train-GPU worker. Omit `--crane-disable-ros` when connecting to the
ROS-TCP endpoint:

```bash
SDL_VIDEODRIVER=x11 ./Builds/CRANE-Worker/CRANE.x86_64 \
  -screen-fullscreen 0 -screen-width 640 -screen-height 360 \
  --crane-worker --crane-profile train-gpu \
  --crane-scene "Roboboat Course" \
  --crane-seed 1000 --crane-disable-ros \
  --crane-record ./episodes/episode.crane \
  --crane-runtime-report ./episodes/runtime-profile.json
```

Run an interactive ROS/Nav2-development session with fixed-step stamped command application:

```bash
SDL_VIDEODRIVER=x11 ./Builds/CRANE-Worker/CRANE.x86_64 \
  -screen-fullscreen 0 -screen-width 1280 -screen-height 720 \
  --crane-profile interactive-high --crane-scene "Roboboat Course" \
  --crane-ros-ip 127.0.0.1 --crane-ros-port 10000 \
  --crane-ros-nav-state \
  --crane-ros-cmd-vel /crane/cmd_vel_stamped \
  --crane-action-policy bounded --crane-max-action-lag-ticks 10 \
  --crane-command-timeout-ticks 25
```

Benchmark results include an `actionTiming` block with known-source coverage, mean/maximum
observation-to-application and receive-to-application tick age, maximum application interval, and
watchdog stops.

Run the aquatic ArduPilot JSON/SITL UDP protocol fixture independently of ROS-TCP:

```bash
CRANE_RESULT_ROOT="$PWD/PerformanceResults/sitl-udp" \
CRANE_MAVROS_PORT=10302 Tools/SimCheck/run_sitl_udp.sh
```

The legacy filename/class `MAVROSConnection` implements ArduPilot's JSON backend rather than a
MAVROS node. The script runs `python3 -m Tools.SimCheck sitl-peer` and then `sitl`; it waits for the measured episode boundary, injects one malformed datagram,
sends valid 40-byte servo packets, receives JSON IMU/pose/velocity telemetry, and verifies that its
timestamp follows accelerated simulated time monotonically. The accepted 2× reference run applied
198 of 200 packets (two intentional latest-value replacements), returned 653 peer-visible telemetry
packets at a 1.999× clock rate, and sustained 2.003× worker RTF.

Launch the project-specific Nav2 graph separately with `use_sim_time:=true`. A single worker must
own one isolated ROS graph/domain and one `/clock`. If ROS nodes are split across Docker
containers while using Fast DDS, pass `--ipc host` to every participating container (or configure
an explicit non-shared-memory transport); graph discovery alone does not prove payload delivery.
If the full stack cannot keep up, lower the requested RTF or use bounded rejection; CRANE does not
currently provide a Nav2 lockstep barrier.

Nav2 navigation on the sim runs from the boat's own stack: `astro sim up`, then
`astro test nav2` (see `Tools/Sim/sim_up`).

Run strict graphics-free land or aerial physics:

```bash
./Builds/CRANE-Worker/CRANE.x86_64 -batchmode -nographics \
  --crane-worker --crane-profile train-cpu \
  --crane-scene "Land Vehicle Validation" \
  --crane-seed 1000 --crane-disable-ros \
  --crane-record ./episodes/land.crane
```

`train-cpu` exits with status 3 if the selected scene contains HDRP water. Its dense depth backend
uses PhysX geometry, not rendering. Override the profile default with
`--crane-depth-backend gpu|geometric|off`; using GPU depth under `-nographics` is invalid. These are
explicit capability boundaries, not launch errors to bypass.

Replay an authoritative episode at high visual fidelity:

```bash
SDL_VIDEODRIVER=x11 ./Builds/CRANE-Worker/CRANE.x86_64 \
  -screen-fullscreen 0 -screen-width 1920 -screen-height 1080 \
  --crane-profile replay-high \
  --crane-replay ./episodes/episode.crane \
  --crane-runtime-report ./episodes/replay-profile.json
```

Replay time comes from recorded ticks. Display FPS, pause, step, seek, and playback rate do not
redefine the recorded simulation timeline. The player applies exact recorded body/joint states and
water simulation time; it does not claim deterministic PhysX re-simulation.

For a measured benchmark command and worker sweeps, use
[PerformanceEngineering.md](PerformanceEngineering.md). For ROS-connected runs, give every worker
its own ROS-TCP port, ROS domain/namespace, seed, logs, recorder path, and MAVROS/SITL port where
applicable.

Multi-seed closed-loop Nav2 runs go through the cluster's `unity` backend, one player per seed.

Validate the in-place reset vertical slice without graphics:

```bash
./Builds/CRANE-Worker/CRANE.x86_64 -batchmode -nographics \
  --crane-profile train-cpu --crane-disable-ros \
  --crane-in-place-reset-validation \
  --crane-output ./PerformanceResults/in-place-reset/result.json
```

The fixture runs in `Aerial Vehicle Validation`, captures A, perturbs body/actuator/custom state,
and restores A while advancing the episode generation and zeroing `/clock`. It is an executable
test of the reset seam, not permission to replace scene reload in production aquatic campaigns.

## Authoring and validation rules

1. Treat scenes, prefabs, masses, inertias, colliders, sensor rates, and water settings as part of
   the experiment configuration.
2. Add forces/torques in `FixedUpdate`; do not move a live vehicle by assigning transforms.
3. Keep RGB, depth, camera-info, detections, and spectator rendering independently configurable.
4. Carry episode and acquisition identity through asynchronous work and reject prior-episode
   callbacks.
5. Use scene reload as the correctness reset baseline. The in-place coordinator is experimental
   until every task component and external ROS/controller state implements the reset contract.
6. Compare optimizations at equal simulated timestamps with the same seed, timestep, scene,
   sensors, water, and ROS configuration.
7. Do not describe aquatic `-nographics` as headless support and do not disable water to make it
   appear successful.
8. Keep oracle scene identity separate from policy observations. A detection sensor must apply
   visibility/range/occlusion rather than publishing all registered objects.
9. Record authoritative state for replay; do not promise arbitrary PhysX snapshot resume.
10. Label capabilities as implemented, validated, experimental, blocked, or absent.

The embedded ROS-TCP Connector is intentionally pinned under `Packages/`. Its CRANE patch removes
a pre-handshake publisher-registration duplicate and synchronizes topic creation with the
connection thread, gives concurrently queued system commands independent serializers, and performs
bounded connection-task teardown from `OnDestroy`. The paired
endpoint removes executor-owned ROS nodes and clears its registration tables on disconnect. Do not
replace either side with an unpinned upstream version without rerunning the live transport,
scene-reload, and reconnect fixtures.


## RoboBoat realism profile, courses and weather

With `--crane-roboboat-contract` the boat carries the real platform's numbers
(`RoboBoatPhysics.cs`; `--crane-roboboat-legacy-physics` keeps the scene as authored):

- 30 kg loaded, mass spread over the hull and frame links; rotor links untouched.
- Four Blue Robotics T200 at 16 V: 51.5 N forward, 40.2 N reverse, thrust with the square of
  the ESC command through a 0.1 s spin-up (the rotor joints top out near 150 rad/s, so their
  speed is not used as a thrust measure).
- One hull model replaces GeneralDynamics, the per-face current drag and Fossen damping: linear
  plus quadratic drag in REP-103 body axes on the velocity relative to the water (surge
  10 + 19.4|u|, top speed 2.5 m/s at full surge; sway 15 + 41.7|v|; yaw 10 + 19.3|r|; heave, roll and
  pitch damped). A current therefore carries the boat.
- The LiDAR is a VLP-16 (16 rings, 2 degrees apart over +-15 degrees, 0.2 degree steps, 10 Hz) in
  lidar_link REP-103 axes.

| Flag | Effect |
| --- | --- |
| `--crane-roboboat-course <json>` | Builds a course from a spec (course frame = boat start, x ahead, y to port) by cloning the scene's buoys, docks and vessels; hides the legacy task groups; registers every element with the detection sensor; adds banners to dock bays |
| `--crane-roboboat-course-truth <json>` | Writes what was placed (world frame of `/crane/odom`, each element tagged with its task, dock bays with banners and occupancy) for the referee |
| `--crane-water-current speed,toward_deg` | Sets the water current (toward, counter-clockwise from world +x) |
| `--crane-wind speed,toward_deg` | World-fixed wind: drag on the hull's above-water area (0.30 m^2 ahead, 0.40 m^2 abeam, Cd 1) with Ornstein-Uhlenbeck gusts (25 %, 8 s) and veer (10 deg, 30 s), seeded by `--crane-seed` |
| `--crane-disturbance-after s` | Wind and current start after `s` seconds and ramp in over 10 s, so runs begin where the boat was placed |
| `--crane-lidar-returns-only` | Publishes only LiDAR returns, as the Velodyne driver does |
| `--crane-lidar-water-level y` | Drops returns below the water surface (a LiDAR does not see the seabed) |

`Tools/RoboBoat/courses/roboboat_2025.json` lays out the 2025 tasks (handbook 3.2): navigation
channel, follow the path with yellow buoys, a three-bay dock (one bay occupied), the speed
challenge with its blue mark and black buoys, and the black return gate. Detections are published
in front_camera_link REP-103 axes. Run headless with `-batchmode` and an X display for the
Vulkan device (`CRANE_BATCHMODE=1 DISPLAY=:1`); without any display the NVIDIA Vulkan device
fails to start.
