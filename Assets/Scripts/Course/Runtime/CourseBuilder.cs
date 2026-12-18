using System;
using System.Collections.Generic;
using Sim.Controllers;
using Sim.Controllers.Payload;
using Sim.Sensors.Vision;
using Sim.Utils.Viewer;
using Sim.Physics.Misc;
using UnityEngine;
using UnityEngine.Rendering.HighDefinition;

namespace Sim.Course {
    /// <summary>Applies a world-frame truth to the scene: each element from stream A's prefab,
    /// else the scene template during the transition, else a placeholder primitive behind the
    /// same <see cref="CourseObjectAnchor"/>; state components attached; detection targets with
    /// state-following labels and opaque ids. No scene edits.</summary>
    public static class CourseBuilder {
        public sealed class Built {
            public Transform Root;
            public readonly Dictionary<string, IStatefulCourseObject> States = new Dictionary<string, IStatefulCourseObject>();
            public readonly List<DetectionTarget> Targets = new List<DetectionTarget>();
            public int Placeholders;
        }

        public static Built Build(JObj truth, CourseObjectCatalog catalog, LabelMode mode, ulong seed, IEnumerable<string> hide) {
            var built = new Built { Root = new GameObject($"Course {truth.Str("name")}").transform };
            var stateKinds = new Dictionary<string, string>();
            foreach (JObj s in truth.Arr("states")) stateKinds[s.Str("id")] = s.Str("kind");
            var detectionIds = CourseTruth.DetectionIds(truth, mode, seed);  // the ids perception truth writes

            // Resolve scene templates before their groups are hidden (Find skips inactive objects).
            var templates = new Dictionary<string, GameObject>();
            foreach (var e in catalog.Entries)
                if (e.prefab == null && e.template.Length > 0 && !templates.ContainsKey(e.template))
                    templates[e.template] = GameObject.Find(e.template);
            var water = Water.Find(templates.Values);

            var taskAreas = new Dictionary<string, Bounds>();  // framed by the viewer's Task and Course views
            foreach (JObj e in truth.Arr("elements")) {
                var entry = catalog.Get(e.Str("kind"));
                GameObject go = Instantiate(entry, e, templates, water, built.Root, out bool placeholder);
                go.name = e.Str("id");
                string task = e.Str("task");
                if (!string.IsNullOrEmpty(task)) {
                    Bounds bounds = CourseVisuals.WorldBounds(go);
                    if (taskAreas.TryGetValue(task, out Bounds area)) bounds.Encapsulate(area);
                    taskAreas[task] = bounds;
                }
                if (placeholder) built.Placeholders++;
                // a fitted payload (--crane-payload): each supply-drop hull logs what reaches it for the referee
                string role = e.Str("role");
                if (PayloadFlags.Enabled && task == "supply_drop" && (role == "hull" || role == "slip_hull"))
                    PayloadReceiver.Attach(go, e.Str("id"), (float)e.Num("radius", 0.55),
                        water.Level + (float)e.Num("z", 0) + (float)e.Num("height", 0.3));
                IStatefulCourseObject stateful = null;
                string stateId = e.Str("state");
                if (stateId != null && stateKinds.TryGetValue(stateId, out string kind)) {
                    StatefulCourseObject c = kind == "light_sign" ? go.AddComponent<LightSign>()
                        : kind == "sign_face" ? (StatefulCourseObject)go.AddComponent<SignFace>() : go.AddComponent<IndicatorLight>();
                    c.Id = stateId;
                    built.States[stateId] = stateful = c;
                }
                string elementKind = e.Str("kind");
                if (catalog.Label(elementKind, "x", mode).Length == 0) continue;
                var source = stateful;
                built.Targets.Add(new DetectionTarget(go, () => catalog.Label(elementKind, source?.State, mode),
                    detectionIds[e.Str("id")]));
            }
            foreach (var area in taskAreas) ViewerAreas.Set(area.Key, area.Value);
            foreach (JObj s in truth.Arr("states"))
                if (s.Str("kind") == "horn") {
                    var horn = new GameObject(s.Str("id")).AddComponent<HornProgram>();
                    horn.transform.SetParent(built.Root, false);
                    horn.Id = s.Str("id");
                    built.States[horn.Id] = horn;
                }

            foreach (string name in hide ?? Array.Empty<string>()) {
                GameObject group = GameObject.Find(name);
                if (group != null) group.SetActive(false);
            }
            return built;
        }

        static Quaternion Heading(double rosYaw) =>
            Quaternion.LookRotation(new Vector3(-(float)Math.Sin(rosYaw), 0f, (float)Math.Cos(rosYaw)), Vector3.up);

        /// <summary>The scene's water: the surface the hand-placed floaters follow (their SimpleFloat target) and its
        /// rest level, which every generated element stands on (a template's own height is not the waterline: the pole
        /// buoys sit 7.5 cm low by design).</summary>
        sealed class Water {
            public WaterSurface Surface;
            public float Level;

            public static Water Find(IEnumerable<GameObject> templates) {
                WaterSurface surface = null;
                foreach (var t in templates) {
                    if (t == null) continue;
                    var f = t.GetComponentInChildren<SimpleFloat>(true);
                    if (f != null && f.targetSurface != null) { surface = f.targetSurface; break; }
                }
                if (surface == null) surface = UnityEngine.Object.FindAnyObjectByType<WaterSurface>();
                return new Water { Surface = surface, Level = surface != null ? surface.transform.position.y : 0f };
            }
        }

        static GameObject Instantiate(CourseObjectCatalog.Entry entry, JObj e, Dictionary<string, GameObject> templates,
            Water water, Transform root, out bool placeholder) {
            placeholder = false;
            var ros = new Vector2((float)e.Num("x"), (float)e.Num("y"));
            Quaternion heading = Heading(e.Num("yaw"));
            float z = (float)e.Num("z", 0);
            GameObject source = entry.prefab;
            if (source == null && entry.template.Length > 0) templates.TryGetValue(entry.template, out source);
            if (source == null && !string.IsNullOrEmpty(entry.resource)) source = Resources.Load<GameObject>(entry.resource);
            if (source != null) return FromModel(entry, e, source, entry.prefab == null, water, z, ros, heading, root);
            placeholder = true;
            return Placeholder(entry, e, RoboBoatCourse.RosToUnity(ros, water.Level + z), heading, root);
        }

        /// <summary>A course element from a model (a catalog prefab, else the hand-placed scene object it names), then
        /// the entry's options: tile it over a pier, keep only its top, keep its authored size (else scale it to the
        /// entry's radius), turn it so its bow follows the element's yaw, recolour it, seat it in the water, and make it
        /// solid so LiDAR and hulls meet it.</summary>
        static GameObject FromModel(CourseObjectCatalog.Entry entry, JObj e, GameObject source, bool template, Water water,
            float z, Vector2 ros, Quaternion heading, Transform root) {
            float baseY = water.Level + z;
            GameObject go;
            if (entry.tile) {
                go = new GameObject(entry.kind);
                go.transform.SetParent(root, false);
                go.transform.SetPositionAndRotation(RoboBoatCourse.RosToUnity(ros, baseY), heading);
                CourseModels.Tile(source, go.transform, (float)e.Num("length", 2 * entry.radius),
                    (float)e.Num("width", 2 * entry.radius), entry.height);
                if (entry.draft >= 0f) go.transform.position += Vector3.down * entry.draft;
                return go;
            }
            Quaternion turn = entry.ownHeading ? heading * Quaternion.Euler(0f, entry.yawOffsetDeg, 0f)
                : heading * (template ? source.transform.rotation : Quaternion.identity);
            // a template keeps its authored height over the water (its float offset) unless the entry seats it
            float y = template ? source.transform.position.y + z : baseY;
            go = UnityEngine.Object.Instantiate(source, RoboBoatCourse.RosToUnity(ros, y), turn, root);
            if (template) go.transform.localScale = source.transform.lossyScale;
            if (!entry.keepScale) {
                float r = CourseVisuals.HorizontalRadius(go);
                if (r > 1e-3f) go.transform.localScale *= entry.radius / r;
            }
            if (entry.topOnly) CourseModels.KeepTop(go);
            if (entry.color.Length > 0) {
                if (entry.recolorPaint) CourseVisuals.RecolorPaint(go, entry.color);
                else CourseVisuals.Recolor(go, entry.color);
            }
            bool buoy = entry.template.Contains("Buoy");
            bool standing = z > 0f || entry.topOnly;
            if (entry.addFloat && !standing && water.Surface != null && go.GetComponent<SimpleFloat>() == null) {
                var floater = go.AddComponent<SimpleFloat>();
                floater.useRotation = true;
                floater.length = floater.width = 0.7f;
                floater.verticalOffset = 0f;
            }
            CourseModels.LightLedScreens(go);
            CourseModels.Seat(go, water.Surface, water.Level, baseY, entry.draft, buoy ? entry.height : -1f, standing);
            // a floater the boat can push (buoys, light buoys, delivery boats), its body made before its colliders so
            // MakeSolid gives it convex ones
            if (!standing && entry.mass > 0f && go.GetComponent<SimpleFloat>() != null) CourseMooring.Moor(go, entry.mass);
            else CourseVisuals.MakeSolid(go, buoy);
            return go;
        }

        /// <summary>A primitive standing in for a missing prefab (design Appendix B).</summary>
        static GameObject Placeholder(CourseObjectCatalog.Entry entry, JObj e, Vector3 at, Quaternion heading, Transform root) {
            var go = new GameObject(entry.kind);
            go.transform.SetParent(root, false);
            go.transform.SetPositionAndRotation(at, heading);
            var anchor = go.AddComponent<CourseObjectAnchor>();
            anchor.Placeholder = true;
            anchor.FootprintRadius = entry.radius;
            float h = entry.height, r = entry.radius;
            Color color = entry.color.Length > 0 && ColorUtility.TryParseHtmlString(entry.color, out var c) ? c : new Color(0.9f, 0.9f, 0.9f);
            switch (entry.placeholder) {
                case PlaceholderShape.Box:
                    anchor.StateSlot = Part(go, PrimitiveType.Cube, new Vector3(0, h / 2, 0),
                        new Vector3((float)e.Num("width", 2 * r), h, (float)e.Num("length", 2 * r)), color);
                    break;
                case PlaceholderShape.Hull:
                    anchor.StateSlot = Part(go, PrimitiveType.Cube, new Vector3(0, h / 2, 0), new Vector3(0.41f, h, 1.07f), color);
                    break;
                case PlaceholderShape.Banner: {
                    // a 24 in banner board standing on its element's base (the pier deck), facing along the yaw
                    float side = 2 * r;
                    Part(go, PrimitiveType.Cube, new Vector3(0, side / 2, 0), new Vector3(side, side, 0.012f), Color.white);
                    var banner = Part(go, PrimitiveType.Quad, new Vector3(0, side / 2, 0.0065f), new Vector3(side, side, 1f), Color.white);
                    banner.transform.localRotation = Quaternion.Euler(0f, 180f, 0f);
                    anchor.StateSlot = banner;
                    break;
                }
                case PlaceholderShape.LedSign: {
                    // the speed challenge's LED sign, low on the water: a flat grey pontoon, a short post, a dark
                    // housing and an LED dot screen through it (one renderer, so both faces light) its state colours
                    Part(go, PrimitiveType.Cube, new Vector3(0, 0.03f, 0), new Vector3(0.62f, 0.14f, 0.62f), new Color(0.32f, 0.34f, 0.37f));
                    Part(go, PrimitiveType.Cylinder, new Vector3(0, 0.25f, 0), new Vector3(0.05f, 0.16f, 0.05f), new Color(0.55f, 0.56f, 0.58f));
                    Part(go, PrimitiveType.Cube, new Vector3(0, h - 0.22f, 0), new Vector3(0.62f, 0.44f, 0.1f), new Color(0.07f, 0.07f, 0.08f));
                    var screen = Part(go, PrimitiveType.Cube, new Vector3(0, h - 0.22f, 0), new Vector3(0.55f, 0.37f, 0.104f), Color.white);
                    var block = new MaterialPropertyBlock();
                    screen.GetPropertyBlock(block);
                    block.SetTexture("_BaseColorMap", CourseVisuals.LedDots());
                    screen.SetPropertyBlock(block);
                    anchor.StateSlot = screen;
                    break;
                }
                case PlaceholderShape.Panel:
                    Part(go, PrimitiveType.Cylinder, new Vector3(0, h / 2, 0), new Vector3(0.05f, h / 2, 0.05f), Color.gray);
                    // A quad shows its face toward -z; the panel faces along the element's yaw.
                    var face = Part(go, PrimitiveType.Quad, new Vector3(0, h, 0.03f), new Vector3(0.61f, 0.61f, 1f), Color.white);
                    face.transform.localRotation = Quaternion.Euler(0f, 180f, 0f);
                    anchor.StateSlot = face;
                    break;
                default:
                    anchor.StateSlot = Part(go, PrimitiveType.Cylinder, new Vector3(0, h / 2, 0), new Vector3(2 * r, h / 2, 2 * r), color);
                    break;
            }
            return go;
        }

        static Renderer Part(GameObject parent, PrimitiveType type, Vector3 local, Vector3 scale, Color color) {
            var part = GameObject.CreatePrimitive(type);
            part.transform.SetParent(parent.transform, false);
            part.transform.localPosition = local;
            part.transform.localScale = scale;
            part.layer = Sim.Physics.Contacts.CraneCollisionLayers.DynamicObstacle;
            var renderer = part.GetComponent<Renderer>();
            try { renderer.sharedMaterial = new Material(CourseVisuals.TemplateMaterial()); }
            catch (InvalidOperationException) { }
            renderer.material.SetColor("_BaseColor", color);
            return renderer;
        }
    }
}
