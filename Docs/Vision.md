# Vision: labelled sim images for training a detector

```sh
crane build player                                   # once: a player from this checkout (the release one predates this)
crane vision render --seeds 0:20 --frames 150        # 20 course layouts, 150 labelled pictures each
crane vision check ~/.cache/crane/vision/raw --previews 12      # look at the boxes before training
crane vision build ~/.cache/crane/vision/raw --out ~/datasets/roboboat-sim --classes ~/model/data.yaml --augment 2
yolo detect train data=~/datasets/roboboat-sim/data.yaml model=yolov8n.pt imgsz=640
```

## What render does
`crane vision render` runs the T2 player once per course seed with `--crane-dataset DIR`
(`Assets/Scripts/Course/Runtime/CourseDataset.cs`). Each seed builds a new course layout (`roboboat_2026`). The
player then takes `--frames` pictures:

- **Camera.** At the robot camera's height above the water (-0.25 to +0.35 m), 1.5 to 30 m from a course object
  (log-uniform). It looks at the object off-centre, with a few degrees of pitch and roll, as a boat on small waves.
  Rarer labels are picked more often. About 8 % of pictures look away from every object (pictures with nothing in
  them). Spots on land, under a pier or inside an object are refused.
- **Size and lens.** The robot camera's vertical FOV and render size, at least 1280x720 (the robot camera may run at
  320x180 for speed), unless `--size` or `--fov` is given.
- **Light.** A random sun per picture: 8 to 80 degrees up, any bearing, 50 to 120 % strength, 4500 to 7500 K.
- **Our boat** is hidden (another boat's camera would not see it in front of itself).

Headless needs `xvfb-run` (`sudo pacman -S xorg-server-xvfb`). Without it, use `--display window`. A seed that
already has its frames is skipped, so a stopped render picks up where it left off.

## Labels
The labels are the ones the sim publishes on `/detections` (oracle mode): `red_buoy`, `green_buoy`, `black_buoy`,
`yellow_buoy`, `red_pole_buoy`, `green_pole_buoy`, `{red,green}_light_buoy`, `{red,green}_light_beacon`,
`{red,green}_light_sign`, `banner_{1,2,3}`, `{yellow,orange,black}_target_boat` and `boat`. A light's label follows
its colour at the moment the picture is taken.

Boxes come from a grid of up to 40 x 40 rays through the object's projected bounds, cast against its colliders.
Meshes are not readable at runtime, and projected bounds alone are about 40 % too wide for a turned buoy.
- `box` covers the rays that reach the object first: the visible part, as a person would label it.
- `box_full` covers every ray that meets the object, including the parts behind things.
- Points under the water surface never count.
- An object with no collider keeps its bounds cut at the waterline, and one centre ray decides whether it is hidden.

The boxes are only as tight as the colliders. Buoys get spheres and poles get capsules, which are tight. Hulls get
boxes, which are a little loose at the bow. Geometry with no collider (tents, trees) does not hide what is behind it.

## Files
Each seed dir has:
- `images/NNNNN.png`
- `frames.jsonl`, one line per picture: the camera position, rotation, height, FOV and K, the sun, the object aimed
  at, and per object `id`, `label`, `kind`, `task`, `box`, `box_full` (pixels from the top-left), `visible`,
  `truncated`, `distance_m` and `source` (rays or bounds)
- `dataset.json` (`crane.vision.raw/1`)
- `course_truth.json`
- `player.log`

`crane vision build` writes YOLO `images/{train,val}`, `labels/{train,val}`, `data.yaml` and `manifest.json`
(`crane.vision.dataset/1`). **The val seeds never appear in train**, so the val score is measured on course layouts
the model has not seen. `--classes` takes your model's class list, a label map (`{red_pole_buoy: red_buoy,
boat: null}`) or its `data.yaml`, so the sim's labels line up with the real detector's.

## Sim to real
A sim-only model is judged on **real** pictures:
1. Label a few hundred frames from the boat's own bags.
2. Train three models: sim only, sim plus a few real, and real only.
3. Compare their mAP on that one real test set.

What closes the gap, in order:
- Many seeds.
- `--augment` (exposure, white balance, noise, blur, JPEG, as the boat camera gives).
- The real camera's size and FOV (`--size`, `--fov`).
- Matching camera height (`--camera-height`).
