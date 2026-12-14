using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Sim.Sensors.Vision;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.HighDefinition;

namespace Sim.Course {
    /// <summary>
    /// <c>--crane-dataset DIR</c>: once the course is built, render labelled camera images of it for training an object
    /// detector (crane vision build turns them into a YOLO dataset). Each frame writes <c>DIR/images/NNNNN.png</c> and
    /// one line of <c>DIR/frames.jsonl</c>: the camera (pose, intrinsics), the sun, and every course object in view with
    /// its label (the detection label the sim publishes on /detections, e.g. red_buoy, green_light_buoy), its pixel box
    /// (x0, y0, x1, y1 from the image's top-left), how much of it is visible and how much the image edge cuts off.
    /// <c>DIR/dataset.json</c> says what made the frames.
    ///
    /// Boxes come from a grid of rays through the object's projected bounds against its colliders (the meshes are
    /// unreadable at runtime): the visible box covers the rays that reach the object first, the full box every ray that
    /// meets it; points under the water surface never count. An object with no collider keeps its projected bounds cut
    /// at the waterline and one centre ray for occlusion.
    ///
    /// Options: <c>--crane-dataset-frames N</c> (default 100), <c>--crane-dataset-view random|boat</c> (random: a
    /// camera at boat height looking at a random course object, from 1.5 to 30 m; boat: the robot's own camera every
    /// <c>--crane-dataset-every S</c> seconds while it drives), <c>--crane-dataset-seed N</c> (default the course
    /// seed), <c>--crane-dataset-size WxH</c> (default the robot camera's, at least 1280x720) and
    /// <c>--crane-dataset-fov DEG</c> (vertical; default the robot camera's), <c>--crane-dataset-height LO,HI</c> (metres above the water), <c>--crane-dataset-range LO,HI</c>
    /// (metres), <c>--crane-dataset-sun on|off</c> (random sun angle, strength and colour per frame; default on for
    /// random views), <c>--crane-dataset-empty F</c> (share of random frames aimed away from any object, default
    /// 0.08), <c>--crane-dataset-min-pixels N</c> (smallest box side kept, default 3), <c>--crane-dataset-settle N</c>
    /// (frames rendered before each capture, default 8), <c>--crane-dataset-quit</c> (quit after the last frame).
    /// Logs <c>CRANE_DATASET_START dir=</c> and <c>CRANE_DATASET dir= frames= objects=</c>.
    /// </summary>
    public sealed class CourseDataset : MonoBehaviour {
        public const string Schema = "crane.vision.raw/1";
        const int MaxGrid = 40;              // rays per side of an object's box at most
        const float WaterHide = 0.01f;       // a hit this far under the surface is under the water

        sealed class Target {
            public GameObject Object;
            public Func<string> Label;
            public string Id, Kind, Task;
            public Renderer[] Renderers;
            public Collider[] Colliders;
        }

        string dir;
        bool quit, randomView, sun;
        int frames, settle, minPixels, width, height;
        float fov, every, emptyShare;
        Vector2 heights, range;
        long courseSeed, seed;
        float waterLevel;
        string courseName, courseSha, size;
        bool debug;
        int blackFrames;
        System.Random rng;
        readonly List<Target> targets = new List<Target>();
        readonly RaycastHit[] hits = new RaycastHit[32];
        Camera robotCamera;
        Transform boat;                       // our own boat, hidden in random views (it is never in front of itself)
        readonly List<Renderer> hiddenBoat = new List<Renderer>();
        Light sunLight;
        Quaternion sunRotation;
        float sunIntensity, sunTemperature;

        public static void Install(string[] args, JObj truth, CourseBuilder.Built built) {
            string dir = Arg(args, "--crane-dataset");
            if (dir == null) return;
            var d = new GameObject("Course Dataset").AddComponent<CourseDataset>();
            try { d.Configure(args, dir, truth, built); }
            catch (Exception error) {
                Debug.LogError($"CRANE_DATASET_FAILED {error.Message}");
                Destroy(d.gameObject);
                if (Array.IndexOf(args, "--crane-dataset-quit") >= 0) Application.Quit(2);
            }
        }

        void Configure(string[] args, string outDir, JObj truth, CourseBuilder.Built built) {
            dir = Path.GetFullPath(outDir);
            quit = Array.IndexOf(args, "--crane-dataset-quit") >= 0;
            string view = Arg(args, "--crane-dataset-view") ?? "random";
            if (view != "random" && view != "boat")
                throw new ArgumentException($"--crane-dataset-view wants random or boat, got {view}");
            randomView = view == "random";
            frames = Int(args, "--crane-dataset-frames", 100);
            settle = Math.Max(1, Int(args, "--crane-dataset-settle", 8));
            minPixels = Math.Max(1, Int(args, "--crane-dataset-min-pixels", 3));
            every = Float(args, "--crane-dataset-every", 0.5f);
            emptyShare = Mathf.Clamp01(Float(args, "--crane-dataset-empty", 0.08f));
            string sunArg = Arg(args, "--crane-dataset-sun");
            sun = sunArg == null ? randomView : sunArg == "on";
            courseSeed = Json.Path(truth, "generator.seed") is double s ? (long)s : 0;
            seed = long.TryParse(Arg(args, "--crane-dataset-seed"), NumberStyles.Integer, CultureInfo.InvariantCulture,
                out long given) ? given : courseSeed;
            rng = new System.Random(unchecked((int)(seed * 7919 + 17)));
            courseName = truth.Str("name");
            courseSha = CourseTruth.Sha(truth);

            var elements = new Dictionary<string, JObj>();
            foreach (JObj e in truth.Arr("elements")) elements[e.Str("id")] = e;
            foreach (var t in built.Targets) {
                if (t.Object == null) continue;
                elements.TryGetValue(t.Object.name, out JObj e);
                targets.Add(new Target {
                    Object = t.Object, Label = t.Label, Id = t.Object.name, Kind = e?.Str("kind"), Task = e?.Str("task"),
                    Renderers = t.Object.GetComponentsInChildren<Renderer>(true)
                        .Where(r => r is MeshRenderer || r is SkinnedMeshRenderer).ToArray(),
                });
            }

            range = Pair(args, "--crane-dataset-range", new Vector2(1.5f, 30f));
            size = Arg(args, "--crane-dataset-size");
            if (size != null && !ParseSize(size, out _, out _))
                throw new ArgumentException($"--crane-dataset-size wants WIDTHxHEIGHT, e.g. 1280x720; got {size}");
            Float(args, "--crane-dataset-fov", 1f);                 // checked now, read in Start
            Pair(args, "--crane-dataset-height", Vector2.one);
        }

        static bool ParseSize(string text, out int w, out int h) {
            w = h = 0;
            string[] wh = text.ToLowerInvariant().Split('x');
            return wh.Length == 2 && int.TryParse(wh[0], out w) && int.TryParse(wh[1], out h) && w >= 16 && h >= 16;
        }

        /// <summary>The robot's camera (the boat view rides it; its size, FOV and height are the defaults), found once
        /// the sensors have started and set their render textures.</summary>
        void FindRobotCamera(string[] args) {
            foreach (var c in FindObjectsByType<ROSCameraAsync>())
                if (c.SensorCamera != null && (robotCamera == null || c.TopicName == "camera/image_raw"))
                    robotCamera = c.SensorCamera;
            RenderTexture rt = robotCamera != null ? robotCamera.targetTexture : null;
            // The robot camera may render small for speed (320x180); a detector trains on at least 1280x720.
            width = rt != null && rt.width >= 1280 ? rt.width : 1280;
            height = rt != null && rt.width >= 1280 ? rt.height : 720;
            if (size != null) ParseSize(size, out width, out height);
            fov = Float(args, "--crane-dataset-fov", robotCamera != null ? robotCamera.fieldOfView : 60f);
            if (!randomView && robotCamera == null)
                throw new InvalidOperationException("--crane-dataset-view boat needs the robot's camera; this scene has none");
        }

        /// <summary>Runs <see cref="Capture"/>; an error logs CRANE_DATASET_FAILED and, with --crane-dataset-quit,
        /// quits with 1 rather than leaving the player waiting.</summary>
        IEnumerator Start() {
            IEnumerator work = Capture();
            while (true) {
                object current;
                try {
                    if (!work.MoveNext()) yield break;
                    current = work.Current;
                }
                catch (Exception error) {
                    Debug.LogError($"CRANE_DATASET_FAILED {error}");
                    if (quit) Application.Quit(1);
                    yield break;
                }
                yield return current;
            }
        }

        IEnumerator Capture() {
            for (int k = 0; k < 90; k++) yield return null;   // let the water, floats, lights and exposure settle
            string[] args = Environment.GetCommandLineArgs();
            FindRobotCamera(args);
            // Colliders now: the mooring adds them when the course is laid out.
            foreach (var t in targets)
                t.Colliders = t.Object.GetComponentsInChildren<Collider>(true).Where(c => !c.isTrigger).ToArray();
            waterLevel = WaterLevel();
            float camHeight = robotCamera != null ? robotCamera.transform.position.y - waterLevel : 0.8f;
            heights = Pair(args, "--crane-dataset-height",
                robotCamera != null ? new Vector2(Mathf.Max(0.15f, camHeight - 0.25f), camHeight + 0.35f)
                    : new Vector2(0.4f, 1.2f));
            FindSun();
            if (randomView) HideBoat();

            Directory.CreateDirectory(Path.Combine(dir, "images"));
            string framesPath = Path.Combine(dir, "frames.jsonl");
            File.WriteAllText(framesPath, "");
            WriteMeta(0, new Dictionary<string, int>());
            Debug.Log($"CRANE_DATASET_START dir={dir} view={(randomView ? "random" : "boat")} frames={frames} " +
                      $"size={width}x{height} fov={fov:0.##} seed={seed} course_seed={courseSeed} targets={targets.Count}");

            var cam = new GameObject("Course Dataset Camera").AddComponent<Camera>();
            Camera template = robotCamera != null ? robotCamera : Camera.main;
            if (template != null) {
                cam.CopyFrom(template);
                // CopyFrom leaves out HDRP's own camera settings (volume layers, frame settings, exposure target):
                // copy them too, or the new camera renders with HDRP's defaults instead of the scene's.
                if (template.TryGetComponent(out HDAdditionalCameraData from)) {
                    var to = cam.GetComponent<HDAdditionalCameraData>();
                    if (to == null) to = cam.gameObject.AddComponent<HDAdditionalCameraData>();
                    from.CopyTo(to);
                }
            }
            Debug.Log($"CRANE_DATASET_CAMERA template={(template != null ? template.name : "none")} " +
                      $"hdrp_settings={(template != null && template.TryGetComponent(out HDAdditionalCameraData _))} " +
                      $"culling_mask={cam.cullingMask} main={(Camera.main != null ? Camera.main.name : "none")}");
            debug = Array.IndexOf(args, "--crane-dataset-debug") >= 0;
            cam.fieldOfView = fov;
            cam.nearClipPlane = 0.05f;
            cam.farClipPlane = 2000f;
            var rt = new RenderTexture(width, height, 24, RenderTextureFormat.ARGB32);
            cam.targetTexture = rt;
            var tex = new Texture2D(width, height, TextureFormat.RGB24, false);
            var counts = new Dictionary<string, int>();
            int written = 0, objects = 0;
            float nextAt = Time.time;
            try {
                for (int f = 0; f < frames; f++) {
                    JObj sunState = null;
                    string aim = null;
                    if (randomView) {
                        if (!PlaceRandom(cam.transform, out aim)) {
                            Debug.LogWarning("CRANE_DATASET no free spot for a camera after 200 tries; frame skipped");
                            continue;
                        }
                        if (sun) sunState = RandomSun();
                    }
                    else {
                        while (Time.time < nextAt) yield return null;
                        nextAt = Time.time + every;
                        cam.transform.SetPositionAndRotation(robotCamera.transform.position, robotCamera.transform.rotation);
                        if (sun) sunState = RandomSun();
                    }
                    // The camera renders itself each frame (as the ROS camera does: a manual Camera.Render gave black
                    // pictures under HDRP here); a few frames let temporal effects (TAA, exposure) converge.
                    for (int k = 0; k < settle; k++) {
                        if (!randomView)
                            cam.transform.SetPositionAndRotation(robotCamera.transform.position, robotCamera.transform.rotation);
                        yield return null;
                    }
                    yield return new WaitForEndOfFrame();          // this frame is drawn; nothing moves until the next
                    var readback = AsyncGPUReadback.Request(rt, 0, TextureFormat.RGB24);
                    UnityEngine.Physics.SyncTransforms();          // colliders where the floats were drawn
                    var labels = Label(cam);
                    while (!readback.done) yield return null;
                    if (readback.hasError) {
                        Debug.LogWarning("CRANE_DATASET the GPU readback failed; frame skipped");
                        continue;
                    }
                    var pixels = readback.GetData<byte>();
                    if (Black(pixels)) {
                        blackFrames++;
                        Debug.LogWarning($"CRANE_DATASET_BLACK frame={written}: the picture is all black (the camera drew " +
                                         "nothing); labels are kept but the image is useless for training");
                    }
                    tex.LoadRawTextureData(pixels);
                    tex.Apply();
                    if (debug && written == 0 && robotCamera != null && robotCamera.targetTexture != null) {
                        // the robot's own camera picture, to tell a dataset-camera fault from a scene-wide one
                        RenderTexture own = robotCamera.targetTexture;
                        var probe = AsyncGPUReadback.Request(own, 0, TextureFormat.RGB24);
                        while (!probe.done) yield return null;
                        if (!probe.hasError) {
                            var t = new Texture2D(own.width, own.height, TextureFormat.RGB24, false);
                            t.LoadRawTextureData(probe.GetData<byte>());
                            t.Apply();
                            File.WriteAllBytes(Path.Combine(dir, "debug-robot-camera.png"), t.EncodeToPNG());
                            Debug.Log($"CRANE_DATASET_DEBUG robot_camera={own.width}x{own.height} black={Black(probe.GetData<byte>())}");
                            Destroy(t);
                        }
                    }
                    string image = $"images/{written:D5}.png";
                    File.WriteAllBytes(Path.Combine(dir, image), tex.EncodeToPNG());
                    File.AppendAllText(framesPath, Json.Write(FrameLine(written, image, cam, sunState, aim, labels)) + "\n");
                    foreach (JObj o in labels) {
                        string l = o.Str("label");
                        counts[l] = counts.TryGetValue(l, out int n) ? n + 1 : 1;
                    }
                    objects += labels.Count;
                    written++;
                    if (written % 25 == 0) {
                        WriteMeta(written, counts);
                        Debug.Log($"CRANE_DATASET_PROGRESS frames={written}/{frames} objects={objects}");
                    }
                }
            }
            finally {
                RestoreSun();
                foreach (var r in hiddenBoat) if (r != null) r.enabled = true;
                cam.targetTexture = null;
                Destroy(cam.gameObject);
                rt.Release();
            }
            WriteMeta(written, counts);
            Debug.Log($"CRANE_DATASET dir={dir} frames={written} objects={objects}");
            if (quit) Application.Quit(written > 0 ? 0 : 1);
        }

        /// <summary>True when every sampled byte is 0 (a camera that drew nothing).</summary>
        static bool Black(Unity.Collections.NativeArray<byte> data) {
            int step = Math.Max(1, data.Length / 4096);
            for (int i = 0; i < data.Length; i += step) if (data[i] != 0) return false;
            return true;
        }

        // ---- where the camera goes ------------------------------------------------------------------------------

        /// <summary>A camera at boat height on open water, looking at a random labelled object (rarer labels more often)
        /// from a log-uniform distance, off-centre, tilted and rolled as a boat on small waves; now and then looking
        /// away from every object, for frames with nothing to find.</summary>
        bool PlaceRandom(Transform cam, out string aim) {
            aim = null;
            var live = targets.Where(t => t.Object != null && t.Object.activeInHierarchy && !string.IsNullOrEmpty(t.Label())).ToList();
            if (live.Count == 0) return false;
            var perLabel = live.GroupBy(t => t.Label()).ToDictionary(g => g.Key, g => g.Count());
            double total = live.Sum(t => 1.0 / perLabel[t.Label()]);
            for (int tries = 0; tries < 200; tries++) {
                double pick = rng.NextDouble() * total;
                Target target = live[live.Count - 1];
                foreach (var t in live) {
                    pick -= 1.0 / perLabel[t.Label()];
                    if (pick <= 0) { target = t; break; }
                }
                Bounds b = CourseVisuals.WorldBounds(target.Object);
                float d = Mathf.Exp(Mathf.Lerp(Mathf.Log(range.x), Mathf.Log(range.y), (float)rng.NextDouble()));
                float bearing = (float)(rng.NextDouble() * 2 * Math.PI);
                float h = Mathf.Lerp(heights.x, heights.y, (float)rng.NextDouble());
                var at = new Vector3(b.center.x + d * Mathf.Cos(bearing), waterLevel + h, b.center.z + d * Mathf.Sin(bearing));
                if (!OpenWater(at)) continue;

                bool empty = rng.NextDouble() < emptyShare;
                Vector3 look = b.center - at;
                look.y = 0f;
                float hfov = Camera.VerticalToHorizontalFieldOfView(fov, (float)width / height);
                float yaw = Mathf.Atan2(look.x, look.z) * Mathf.Rad2Deg +
                            (empty ? 180f + Range(-60f, 60f) : Range(-0.4f, 0.4f) * hfov);
                float aimHeight = Mathf.Max(b.center.y, waterLevel + 0.2f) - at.y;
                float pitch = -Mathf.Atan2(aimHeight, d) * Mathf.Rad2Deg + Range(-4f, 4f);
                float roll = Range(-5f, 5f);
                cam.SetPositionAndRotation(at, Quaternion.Euler(pitch, yaw, roll));
                aim = empty ? null : target.Id;
                return true;
            }
            return false;
        }

        /// <summary>Over water, out of every collider, and with nothing standing above the water under it (a pier, the
        /// shore).</summary>
        bool OpenWater(Vector3 at) {
            if (UnityEngine.Physics.CheckSphere(at, 0.35f, ~0, QueryTriggerInteraction.Ignore)) return false;
            if (UnityEngine.Physics.Raycast(at + Vector3.up * 20f, Vector3.down, out RaycastHit hit, 40f, ~0,
                    QueryTriggerInteraction.Ignore) && hit.point.y > waterLevel + 0.05f) return false;
            return true;
        }

        /// <summary>Hide the robot's own boat (the body the start reset moves, up to its topmost body): a random view
        /// is another boat's camera, and an unlabelled copy of ours would teach the detector that a boat is
        /// background. Its colliders stay, and <see cref="Cast"/> looks through them.</summary>
        void HideBoat() {
            boat = Sim.Controllers.RoboBoatStartReset.FindBoatBody();
            if (boat == null) return;
            while (boat.parent != null && (boat.parent.GetComponent<ArticulationBody>() != null ||
                                           boat.parent.GetComponent<Rigidbody>() != null))
                boat = boat.parent;
            foreach (var r in boat.GetComponentsInChildren<Renderer>())
                if (r.enabled) { r.enabled = false; hiddenBoat.Add(r); }
        }

        bool Hidden(Transform t) => boat != null && hiddenBoat.Count > 0 && (t == boat || t.IsChildOf(boat));

        float Range(float lo, float hi) => lo + (hi - lo) * (float)rng.NextDouble();

        // ---- the sun ---------------------------------------------------------------------------------------------

        void FindSun() {
            foreach (var l in FindObjectsByType<Light>())
                if (l.type == LightType.Directional && l.isActiveAndEnabled && (sunLight == null || l.intensity > sunLight.intensity))
                    sunLight = l;
            if (sunLight == null) { sun = false; return; }
            sunRotation = sunLight.transform.rotation;
            sunIntensity = sunLight.intensity;
            sunTemperature = sunLight.colorTemperature;
        }

        /// <summary>The sun from 8 to 80 degrees up at any bearing, 50 to 120 % as strong, 4500 to 7500 K when the light
        /// uses a colour temperature.</summary>
        JObj RandomSun() {
            if (sunLight == null) return null;
            float elevation = Range(8f, 80f), azimuth = Range(0f, 360f), scale = Range(0.5f, 1.2f);
            sunLight.transform.rotation = Quaternion.Euler(elevation, azimuth, 0f);
            sunLight.intensity = sunIntensity * scale;
            var state = new JObj().Set("elevation_deg", elevation).Set("azimuth_deg", azimuth).Set("intensity_scale", scale);
            if (sunLight.useColorTemperature) {
                sunLight.colorTemperature = Range(4500f, 7500f);
                state.Set("temperature_k", sunLight.colorTemperature);
            }
            return state;
        }

        void RestoreSun() {
            if (sunLight == null) return;
            sunLight.transform.rotation = sunRotation;
            sunLight.intensity = sunIntensity;
            sunLight.colorTemperature = sunTemperature;
        }

        float WaterLevel() {
            var surface = FindAnyObjectByType<UnityEngine.Rendering.HighDefinition.WaterSurface>();
            return surface != null ? surface.transform.position.y : 0f;
        }

        // ---- labels ----------------------------------------------------------------------------------------------

        List<JObj> Label(Camera cam) {
            var list = new List<JObj>();
            foreach (var t in targets) {
                if (t.Object == null || !t.Object.activeInHierarchy) continue;
                string label = t.Label();
                if (string.IsNullOrEmpty(label)) continue;
                JObj o = Box(cam, t);
                if (o == null) continue;
                list.Add(new JObj().Set("id", t.Id).Set("label", label).Set("kind", t.Kind).Set("task", t.Task)
                    .With(o));
            }
            return list;
        }

        /// <summary>The object's boxes in image pixels (top-left origin), or null when none of it is in view.</summary>
        JObj Box(Camera cam, Target t) {
            var renderers = t.Renderers.Where(r => r != null && r.enabled && r.gameObject.activeInHierarchy).ToArray();
            if (renderers.Length == 0) return null;

            // Projected bounds, cut at the waterline: the search window, and the fallback box.
            float x0 = float.MaxValue, y0 = float.MaxValue, x1 = float.MinValue, y1 = float.MinValue;
            int behind = 0, corners = 0;
            Vector3 centre = Vector3.zero;
            foreach (var r in renderers) {
                Bounds lb = r.localBounds;
                for (int i = 0; i < 8; i++) {
                    var c = new Vector3((i & 1) == 0 ? lb.min.x : lb.max.x, (i & 2) == 0 ? lb.min.y : lb.max.y,
                        (i & 4) == 0 ? lb.min.z : lb.max.z);
                    Vector3 w = r.transform.TransformPoint(c);
                    if (w.y < waterLevel) w.y = waterLevel;
                    centre += w;
                    corners++;
                    Vector3 s = cam.WorldToScreenPoint(w);
                    if (s.z < cam.nearClipPlane) { behind++; continue; }
                    x0 = Mathf.Min(x0, s.x); x1 = Mathf.Max(x1, s.x); y0 = Mathf.Min(y0, s.y); y1 = Mathf.Max(y1, s.y);
                }
            }
            centre /= corners;
            if (behind == corners) return null;
            if (behind > 0) { x0 = 0; y0 = 0; x1 = width; y1 = height; }      // straddles the camera: search it all
            float fullArea = Mathf.Max(1e-6f, (x1 - x0) * (y1 - y0));
            float cx0 = Mathf.Max(0, x0), cy0 = Mathf.Max(0, y0), cx1 = Mathf.Min(width, x1), cy1 = Mathf.Min(height, y1);
            if (cx1 - cx0 < 1 || cy1 - cy0 < 1) return null;
            float distance = Vector3.Distance(cam.transform.position, centre);
            float truncated = behind > 0 ? 0f : 1f - (cx1 - cx0) * (cy1 - cy0) / fullArea;

            float vx0, vy0, vx1, vy1, fx0, fy0, fx1, fy1, visible;
            string source;
            if (t.Colliders != null && t.Colliders.Length > 0) {
                source = "rays";
                float step = Mathf.Max(1f, Mathf.Max(cx1 - cx0, cy1 - cy0) / MaxGrid);
                int nx = Mathf.Max(1, Mathf.CeilToInt((cx1 - cx0) / step)), ny = Mathf.Max(1, Mathf.CeilToInt((cy1 - cy0) / step));
                float sx = (cx1 - cx0) / nx, sy = (cy1 - cy0) / ny;
                int seen = 0, met = 0;
                vx0 = vy0 = fx0 = fy0 = float.MaxValue;
                vx1 = vy1 = fx1 = fy1 = float.MinValue;
                for (int j = 0; j < ny; j++)
                for (int i = 0; i < nx; i++) {
                    float px = cx0 + (i + 0.5f) * sx, py = cy0 + (j + 0.5f) * sy;
                    int hit = Cast(cam.ScreenPointToRay(new Vector3(px, py, 0f)), t.Object.transform);
                    if (hit == 0) continue;
                    met++;
                    fx0 = Mathf.Min(fx0, px - sx / 2); fx1 = Mathf.Max(fx1, px + sx / 2);
                    fy0 = Mathf.Min(fy0, py - sy / 2); fy1 = Mathf.Max(fy1, py + sy / 2);
                    if (hit < 0) continue;
                    seen++;
                    vx0 = Mathf.Min(vx0, px - sx / 2); vx1 = Mathf.Max(vx1, px + sx / 2);
                    vy0 = Mathf.Min(vy0, py - sy / 2); vy1 = Mathf.Max(vy1, py + sy / 2);
                }
                if (seen == 0) return null;                    // under the water, hidden, or its collider is off screen
                visible = (float)seen / met;
            }
            else {
                source = "bounds";
                Vector3 origin = cam.transform.position, to = centre - origin;
                int n = UnityEngine.Physics.RaycastNonAlloc(origin, to.normalized, hits, to.magnitude, ~0,
                    QueryTriggerInteraction.Ignore);
                for (int i = 0; i < n; i++) {
                    Transform h = hits[i].transform;
                    if (Hidden(h) || h.IsChildOf(t.Object.transform) || hits[i].distance >= to.magnitude - 0.05f) continue;
                    return null;                                   // something stands between
                }
                vx0 = fx0 = cx0; vy0 = fy0 = cy0; vx1 = fx1 = cx1; vy1 = fy1 = cy1;
                visible = 1f;
            }
            vx0 = Mathf.Max(vx0, cx0); vy0 = Mathf.Max(vy0, cy0); vx1 = Mathf.Min(vx1, cx1); vy1 = Mathf.Min(vy1, cy1);
            if (vx1 - vx0 < minPixels || vy1 - vy0 < minPixels) return null;
            fx0 = Mathf.Max(fx0, cx0); fy0 = Mathf.Max(fy0, cy0); fx1 = Mathf.Min(fx1, cx1); fy1 = Mathf.Min(fy1, cy1);
            return new JObj()
                .Set("box", ImageBox(vx0, vy0, vx1, vy1))
                .Set("box_full", ImageBox(fx0, fy0, fx1, fy1))
                .Set("visible", Math.Round(visible, 3))
                .Set("truncated", Math.Round(Mathf.Clamp01(truncated), 3))
                .Set("distance_m", Math.Round(distance, 2))
                .Set("source", source);
        }

        /// <summary>1 when the ray meets the target first, -1 when something else is in front of it, 0 when it misses
        /// the target or meets it only under the water.</summary>
        int Cast(Ray ray, Transform target) {
            int n = UnityEngine.Physics.RaycastNonAlloc(ray, hits, 300f, ~0, QueryTriggerInteraction.Ignore);
            float mine = float.MaxValue, other = float.MaxValue;
            for (int i = 0; i < n; i++) {
                RaycastHit h = hits[i];
                if (Hidden(h.transform)) continue;
                bool own = h.transform == target || h.transform.IsChildOf(target);
                if (own) {
                    if (h.point.y >= waterLevel - WaterHide) mine = Mathf.Min(mine, h.distance);
                }
                else other = Mathf.Min(other, h.distance);
            }
            if (mine == float.MaxValue) return 0;
            return other < mine - 0.01f ? -1 : 1;
        }

        /// <summary>A screen box (bottom-left origin) as image pixels [x0, y0, x1, y1] from the top-left.</summary>
        List<object> ImageBox(float x0, float y0, float x1, float y1) =>
            new List<object> { Math.Round(x0, 1), Math.Round(height - y1, 1), Math.Round(x1, 1), Math.Round(height - y0, 1) };

        // ---- files -----------------------------------------------------------------------------------------------

        JObj FrameLine(int index, string image, Camera cam, JObj sunState, string aim, List<JObj> labels) {
            Transform c = cam.transform;
            double fy = height / 2.0 / Math.Tan(cam.fieldOfView * Math.PI / 360.0);
            return new JObj()
                .Set("frame", index).Set("image", image).Set("width", width).Set("height", height)
                .Set("t_sim", Math.Round(Time.time, 3))
                .Set("camera", new JObj()
                    .Set("position", new List<object> { c.position.x, c.position.y, c.position.z })
                    .Set("rotation", new List<object> { c.rotation.x, c.rotation.y, c.rotation.z, c.rotation.w })
                    .Set("height_m", Math.Round(c.position.y - waterLevel, 3))
                    .Set("fov_v_deg", cam.fieldOfView)
                    .Set("K", new List<object> { fy, 0.0, width / 2.0, 0.0, fy, height / 2.0, 0.0, 0.0, 1.0 }))
                .Set("sun", sunState).Set("aim", aim)
                .Set("objects", labels);
        }

        void WriteMeta(int written, Dictionary<string, int> counts) {
            var labels = new JObj();
            foreach (var kv in counts.OrderBy(k => k.Key, StringComparer.Ordinal)) labels.Set(kv.Key, kv.Value);
            var meta = new JObj()
                .Set("schema", Schema)
                .Set("course", new JObj().Set("name", courseName).Set("seed", courseSeed).Set("sha256", courseSha))
                .Set("view", randomView ? "random" : "boat").Set("seed", seed)
                .Set("frames", written).Set("frames_asked", frames).Set("black_frames", blackFrames)
                .Set("width", width).Set("height", height).Set("fov_v_deg", fov)
                .Set("height_m", new List<object> { heights.x, heights.y })
                .Set("range_m", new List<object> { range.x, range.y })
                .Set("sun", sun).Set("water_level", waterLevel)
                .Set("labels", labels)
                .Set("argv", Environment.GetCommandLineArgs().ToList<object>());
            File.WriteAllText(Path.Combine(dir, "dataset.json"), Json.Write(meta, true) + "\n");
        }

        // ---- flags -----------------------------------------------------------------------------------------------

        static string Arg(string[] args, string key) {
            int i = Array.IndexOf(args, key);
            return i >= 0 && i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal) ? args[i + 1] : null;
        }

        static int Int(string[] args, string key, int fallback) {
            string v = Arg(args, key);
            if (v == null) return fallback;
            return int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) && n >= 0 ? n
                : throw new ArgumentException($"{key} wants a whole number, got {v}");
        }

        static float Float(string[] args, string key, float fallback) {
            string v = Arg(args, key);
            if (v == null) return fallback;
            return float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out float x) && x > 0 ? x
                : throw new ArgumentException($"{key} wants a positive number, got {v}");
        }

        static Vector2 Pair(string[] args, string key, Vector2 fallback) {
            string v = Arg(args, key);
            if (v == null) return fallback;
            string[] p = v.Split(',');
            if (p.Length == 2 && float.TryParse(p[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float lo) &&
                float.TryParse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float hi) && 0 < lo && lo <= hi)
                return new Vector2(lo, hi);
            throw new ArgumentException($"{key} wants LO,HI with 0 < LO <= HI, e.g. 1.5,30; got {v}");
        }
    }

    static class JObjConcat {
        /// <summary>This object with another's pairs appended, in order.</summary>
        public static JObj With(this JObj a, JObj b) {
            foreach (var kv in b) a.Set(kv.Key, kv.Value);
            return a;
        }
    }
}
