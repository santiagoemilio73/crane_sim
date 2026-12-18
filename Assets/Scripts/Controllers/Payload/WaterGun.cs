using System;
using System.Collections.Generic;
using RosMessageTypes.Std;
using Sim.Utils.Performance;
using Sim.Utils.ROS;
using UnityEngine;

namespace Sim.Controllers.Payload {
    /// <summary>
    /// The water gun: while its command is 0.5 or more (<c>/pins/water_gun</c>, a switch), the nozzle on the bow
    /// emits droplets at a fixed rate, speed and pitch, with a small fixed spread. Like tether's switch with
    /// <c>timeout=1.0</c>, it goes safe (off) once no command has arrived for the timeout, so a sender must keep
    /// publishing. Droplets fly ballistic (gravity, light drag) and are raycast step to step: one that meets an
    /// <see cref="IWaterTarget"/> (a supply-drop hull's receiver) tells it; one that meets anything else, or falls
    /// below the boat, is gone. Droplets are simulated here, not as rigidbodies, so the spray stays cheap.
    /// </summary>
    public sealed class WaterGun : MonoBehaviour, ICraneEpisodeResettable {
        public const float DropletLifeS = 3f;
        public const float SpreadDeg = 2f;
        public const float Drag = 0.15f;          // 1/s, a light linear drag on each droplet
        const int MaxDroplets = 256;
        const int VisualPool = 96;
        static readonly Color WaterColor = new Color(0.55f, 0.75f, 1f);

        public float Speed { get; private set; } = 6.5f;
        public float PitchDeg { get; private set; } = 18f;
        public float Rate { get; private set; } = 40f;
        public float TimeoutS { get; private set; } = 1f;
        public Vector3 MountRos { get; private set; } = new Vector3(0.50f, 0f, 0.35f);
        public int ResetPriority => 0;

        /// <summary>Spraying now: commanded on, and the last command is within the timeout.</summary>
        public bool On => commanded && sinceCommand <= TimeoutS;
        public int Droplets => droplets.Count;
        /// <summary>Droplets that met a solid collider (anything but the boat), since the last reset.</summary>
        public int Landed { get; private set; }
        /// <summary>Of those, the ones that met an <see cref="IWaterTarget"/>.</summary>
        public int Hits { get; private set; }

        struct Droplet {
            public Vector3 Position, Velocity;
            public float Age;
        }

        readonly List<Droplet> droplets = new List<Droplet>();
        readonly RaycastHit[] hits = new RaycastHit[8];
        readonly HashSet<Collider> boatColliders = new HashSet<Collider>();
        readonly List<Transform> visuals = new List<Transform>();
        Transform body;
        bool commanded;
        double sinceCommand = double.PositiveInfinity;
        float owed;
        System.Random spread = new System.Random(0);

        public void Configure(Transform boatBody, Vector3 mountRos, float speed, float pitchDeg, float rate, float timeoutS) {
            body = boatBody != null ? boatBody : transform;
            MountRos = mountRos;
            Speed = speed;
            PitchDeg = pitchDeg;
            Rate = Mathf.Max(0f, rate);
            TimeoutS = Mathf.Max(0f, timeoutS);
            boatColliders.Clear();
            foreach (Collider c in body.GetComponentsInChildren<Collider>(true)) boatColliders.Add(c);
        }

        public void Subscribe(string topic) {
            ROSSubscriber subscriber = gameObject.AddComponent<ROSSubscriber>();
            subscriber.Initialize<Float64Msg>(topic, message => Command(message.data));
        }

        /// <summary>The pin's new value: on at 0.5 or more; any command restarts the timeout.</summary>
        public void Command(double value) {
            bool was = On;
            commanded = value >= 0.5;
            sinceCommand = 0;
            if (On != was) Debug.Log($"CRANE_PAYLOAD_WATER {(On ? "on" : "off")}");
        }

        void FixedUpdate() => Step(Time.fixedDeltaTime);

        /// <summary>Advance the spray by <paramref name="dt"/> seconds: time out, emit, fly, and land droplets.</summary>
        public void Step(float dt) {
            bool was = On;
            sinceCommand += dt;
            if (was && !On) Debug.Log("CRANE_PAYLOAD_WATER off reason=timeout");
            Transform b = body != null ? body : transform;
            if (On) {
                owed += Rate * dt;
                Vector3 carrier = PayloadGeometry.BodyVelocity(b);
                while (owed >= 1f && droplets.Count < MaxDroplets) {
                    owed -= 1f;
                    float pitch = PitchDeg + (float)(spread.NextDouble() * 2 - 1) * SpreadDeg;
                    float yaw = (float)(spread.NextDouble() * 2 - 1) * SpreadDeg;
                    Quaternion aim = b.rotation * Quaternion.AngleAxis(yaw, Vector3.up);
                    droplets.Add(new Droplet {
                        Position = PayloadGeometry.MountWorld(b.position, b.rotation, MountRos),
                        Velocity = PayloadGeometry.LaunchVelocity(aim, Speed, pitch, carrier),
                    });
                }
                if (owed > 1f) owed = 1f;  // at the droplet cap: do not bank a burst
            } else {
                owed = 0f;
            }
            float lostBelowY = b.position.y - 1f;
            Vector3 g = UnityEngine.Physics.gravity;
            for (int i = droplets.Count - 1; i >= 0; i--) {
                Droplet d = droplets[i];
                Vector3 next = d.Position + d.Velocity * dt + 0.5f * dt * dt * g;
                d.Velocity += (g - Drag * d.Velocity) * dt;
                d.Age += dt;
                if (Lands(d.Position, next) || d.Age > DropletLifeS || next.y < lostBelowY) {
                    droplets.RemoveAt(i);
                    continue;
                }
                d.Position = next;
                droplets[i] = d;
            }
            if (Application.isPlaying) Draw();
        }

        /// <summary>True when the segment meets a solid collider other than the boat's; tells it if it is a target.</summary>
        bool Lands(Vector3 from, Vector3 to) {
            Vector3 step = to - from;
            float length = step.magnitude;
            if (length < 1e-6f) return false;
            int n = UnityEngine.Physics.RaycastNonAlloc(from, step / length, hits, length, ~0, QueryTriggerInteraction.Ignore);
            Collider nearest = null;
            float best = float.PositiveInfinity;
            for (int k = 0; k < n; k++) {
                if (boatColliders.Contains(hits[k].collider) || hits[k].collider.GetComponentInParent<PayloadBall>() != null) continue;
                if (hits[k].distance < best) { best = hits[k].distance; nearest = hits[k].collider; }
            }
            if (nearest == null) return false;
            Landed++;
            IWaterTarget target = nearest.GetComponentInParent<IWaterTarget>();
            if (target != null) {
                target.WaterHit();
                Hits++;
            }
            return true;
        }

        void Draw() {
            while (visuals.Count < Math.Min(VisualPool, droplets.Count)) {
                GameObject go = GameObject.CreatePrimitive(PrimitiveType.Sphere);
                go.name = "payload_water";
                Destroy(go.GetComponent<Collider>());
                go.transform.localScale = Vector3.one * 0.03f;
                Renderer r = go.GetComponent<Renderer>();
                if (r != null) {
                    var block = new MaterialPropertyBlock();
                    r.GetPropertyBlock(block);
                    block.SetColor("_BaseColor", WaterColor);
                    block.SetColor("_Color", WaterColor);
                    r.SetPropertyBlock(block);
                }
                visuals.Add(go.transform);
            }
            for (int i = 0; i < visuals.Count; i++) {
                bool shown = i < droplets.Count;
                if (visuals[i].gameObject.activeSelf != shown) visuals[i].gameObject.SetActive(shown);
                if (shown) visuals[i].position = droplets[i].Position;
            }
        }

        public void CaptureEpisodeInitialState() { }

        public void ResetEpisode(in CraneEpisodeResetContext context, CraneEpisodeResetPhase phase) {
            if (phase != CraneEpisodeResetPhase.BeforePhysics) return;
            droplets.Clear();
            commanded = false;
            sinceCommand = double.PositiveInfinity;
            owed = 0f;
            Landed = 0;
            Hits = 0;
            spread = new System.Random(0);
            foreach (Transform v in visuals)
                if (v != null) v.gameObject.SetActive(false);
        }
    }
}
