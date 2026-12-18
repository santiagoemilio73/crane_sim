using System;
using System.Collections.Generic;
using RosMessageTypes.Std;
using Sim.Utils.Performance;
using Sim.Utils.ROS;
using UnityEngine;

namespace Sim.Controllers.Payload {
    /// <summary>
    /// A racquetball in flight (RoboBoat Task 4): a 57.15 mm, 40 g sphere with real rigidbody physics.
    /// A supply-drop hull's receiver catches it; a ball that falls below the boat (into the water) is gone.
    /// </summary>
    public sealed class PayloadBall : MonoBehaviour {
        public const float Radius = 0.028575f;  // m (2.25 in racquetball)
        public const float Mass = 0.040f;       // kg
        public const float LifetimeS = 30f;
        static readonly Color Blue = new Color(0.10f, 0.25f, 0.85f);

        public Rigidbody Body { get; private set; }
        public bool Caught { get; private set; }
        public float Age { get; private set; }
        float lostBelowY;

        /// <summary>A ball at <paramref name="at"/> moving at <paramref name="velocity"/>; it ignores the colliders of
        /// <paramref name="ignore"/> (the boat that releases it) and is lost once below <paramref name="lostBelowY"/>.</summary>
        public static PayloadBall Spawn(Vector3 at, Vector3 velocity, IEnumerable<Collider> ignore, float lostBelowY) {
            GameObject go = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            go.name = "payload_ball";
            go.transform.position = at;
            go.transform.localScale = Vector3.one * (2f * Radius);  // the primitive's collider is radius 0.5 locally
            Renderer renderer = go.GetComponent<Renderer>();
            if (renderer != null) {
                var block = new MaterialPropertyBlock();
                renderer.GetPropertyBlock(block);
                block.SetColor("_BaseColor", Blue);
                block.SetColor("_Color", Blue);
                renderer.SetPropertyBlock(block);
            }
            Collider own = go.GetComponent<Collider>();
            if (ignore != null && own != null)
                foreach (Collider c in ignore)
                    if (c != null && c != own) UnityEngine.Physics.IgnoreCollision(own, c);
            Rigidbody body = go.AddComponent<Rigidbody>();
            body.mass = Mass;
            body.linearDamping = 0.1f;
            body.angularDamping = 0.05f;
            body.interpolation = RigidbodyInterpolation.Interpolate;
            body.collisionDetectionMode = CollisionDetectionMode.ContinuousDynamic;
            body.linearVelocity = velocity;
            PayloadBall ball = go.AddComponent<PayloadBall>();
            ball.Body = body;
            ball.lostBelowY = lostBelowY;
            return ball;
        }

        /// <summary>Hold the ball where it is, as part of <paramref name="holder"/> (it landed in a hull's well).</summary>
        public void Catch(Transform holder) {
            if (Caught) return;
            Caught = true;
            if (Body != null) {
                Body.linearVelocity = Vector3.zero;
                Body.angularVelocity = Vector3.zero;
                Body.isKinematic = true;
            }
            Collider own = GetComponent<Collider>();
            if (own != null) own.enabled = false;  // no longer pushed around, and no longer a contact for anything
            transform.SetParent(holder, true);
        }

        /// <summary>Falling in (or nearly at rest): a receiver counts a ball only from above, not one skimming past.</summary>
        public bool Settling => Body == null || Body.linearVelocity.y <= 0.05f;

        void FixedUpdate() {
            if (Caught) return;
            Age += Time.fixedDeltaTime;
            if (transform.position.y < lostBelowY || Age > LifetimeS) Destroy(gameObject);
        }
    }

    /// <summary>
    /// The ball dropper: a magazine of racquetballs and a chute on the bow. Each rising edge of its command
    /// (the value going from below 0.5 to 0.5 or more, a switch pulse on <c>/pins/ball_dropper</c>) releases
    /// one ball at the chute's speed and pitch, carried at the boat's own velocity. An empty magazine releases
    /// nothing. Episode resets refill it and clear the balls it released.
    /// </summary>
    public sealed class BallDropper : MonoBehaviour, ICraneEpisodeResettable {
        public int Capacity { get; private set; } = 3;
        public int Remaining { get; private set; } = 3;
        public float Speed { get; private set; } = 3.3f;
        public float PitchDeg { get; private set; } = 30f;
        public Vector3 MountRos { get; private set; } = new Vector3(0.55f, 0f, 0.30f);
        public int ResetPriority => 0;

        /// <summary>Raised for each ball released (tests and logs).</summary>
        public event Action<PayloadBall> Released;

        Transform body;
        bool high;
        readonly List<PayloadBall> released = new List<PayloadBall>();
        Collider[] boatColliders = Array.Empty<Collider>();

        public void Configure(Transform boatBody, int capacity, Vector3 mountRos, float speed, float pitchDeg) {
            body = boatBody != null ? boatBody : transform;
            Capacity = Math.Max(0, capacity);
            Remaining = Capacity;
            MountRos = mountRos;
            Speed = speed;
            PitchDeg = pitchDeg;
            boatColliders = body.GetComponentsInChildren<Collider>(true);
            high = false;
        }

        public void Subscribe(string topic) {
            ROSSubscriber subscriber = gameObject.AddComponent<ROSSubscriber>();
            subscriber.Initialize<Float64Msg>(topic, message => Command(message.data));
        }

        /// <summary>The pin's new value; returns the ball it released, if any.</summary>
        public PayloadBall Command(double value) {
            bool on = value >= 0.5;
            bool rising = on && !high;
            high = on;
            if (!rising) return null;
            if (Remaining <= 0) {
                Debug.Log("CRANE_PAYLOAD_BALL_EMPTY");
                return null;
            }
            Remaining--;
            return Release();
        }

        PayloadBall Release() {
            Transform b = body != null ? body : transform;
            Vector3 at = PayloadGeometry.MountWorld(b.position, b.rotation, MountRos);
            Vector3 velocity = PayloadGeometry.LaunchVelocity(b.rotation, Speed, PitchDeg, PayloadGeometry.BodyVelocity(b));
            PayloadBall ball = PayloadBall.Spawn(at, velocity, boatColliders, b.position.y - 1f);
            released.Add(ball);
            Debug.Log($"CRANE_PAYLOAD_BALL_RELEASED remaining={Remaining}");
            Released?.Invoke(ball);
            return ball;
        }

        public void CaptureEpisodeInitialState() { }

        public void ResetEpisode(in CraneEpisodeResetContext context, CraneEpisodeResetPhase phase) {
            if (phase != CraneEpisodeResetPhase.BeforePhysics) return;
            foreach (PayloadBall ball in released)
                if (ball != null) Destroy(ball.gameObject);
            released.Clear();
            Remaining = Capacity;
            high = false;
        }
    }
}
