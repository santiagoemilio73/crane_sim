using System;
using System.Globalization;
using Sim.Controllers.Payload;
using Sim.Utils.Performance;
using UnityEngine;

namespace Sim.Course {
    /// <summary>
    /// What reaches one supply-drop hull (RoboBoat Task 4), logged to states.jsonl for the referee
    /// (Tools/Sim/course_truth.py deliveries): <c>&lt;hull id&gt;.ball</c>, the balls caught in its well, and
    /// <c>&lt;hull id&gt;.water</c>, the seconds of water on it, each line the running total. A fitted run logs a 0 of
    /// each at the start, which is how the referee tells "nothing delivered" from "no payload".
    /// The well is a catch volume over the deck: a ball that enters it from above stays (the hull's convex
    /// collider has no well to hold it). Water counts while droplets keep landing on any part of the hull
    /// (hull or sail), within <see cref="WaterGapS"/> of the last one. Both are simplifications of the real
    /// targets; see Docs/Payload.md.
    /// </summary>
    public sealed class PayloadReceiver : MonoBehaviour, IWaterTarget, ICraneEpisodeResettable {
        public const double WaterGapS = 0.25;  // a pause longer than this stops the water clock
        public const float CatchHeight = 0.30f; // m of catch volume above the deck

        public string Id { get; private set; } = "";
        public int Balls { get; private set; }
        public double WaterSeconds { get; private set; }
        public int ResetPriority => 0;

        /// <summary>Where lines go: (id, value). Start binds it to the course's state registry when unset.</summary>
        public Action<string, string> Log;

        double now;
        double lastWater = double.NegativeInfinity;
        int loggedTenths;

        /// <summary>A receiver on <paramref name="hull"/> with its catch volume: a square of 1.4 x the hull's
        /// footprint radius, from the deck (world height <paramref name="deckY"/>) up <see cref="CatchHeight"/>.</summary>
        public static PayloadReceiver Attach(GameObject hull, string id, float radius, float deckY) {
            PayloadReceiver receiver = hull.GetComponent<PayloadReceiver>() ?? hull.AddComponent<PayloadReceiver>();
            receiver.Id = id;
            var catchGo = new GameObject("payload_catch");
            catchGo.transform.SetParent(hull.transform, false);
            Vector3 centre = hull.transform.position;
            centre.y = deckY + CatchHeight / 2f;
            catchGo.transform.position = centre;
            catchGo.transform.rotation = hull.transform.rotation;
            BoxCollider box = catchGo.AddComponent<BoxCollider>();
            box.isTrigger = true;
            Vector3 scale = catchGo.transform.lossyScale;
            Vector3 size = new Vector3(1.4f * radius, CatchHeight, 1.4f * radius);
            box.size = new Vector3(size.x / Safe(scale.x), size.y / Safe(scale.y), size.z / Safe(scale.z));
            catchGo.AddComponent<PayloadCatch>().Receiver = receiver;
            return receiver;
        }

        static float Safe(float s) => Mathf.Abs(s) > 1e-6f ? Mathf.Abs(s) : 1f;

        void Start() {
            if (Log == null) {
                CourseStateRegistry registry = FindAnyObjectByType<CourseStateRegistry>();
                if (registry != null) Log = registry.Log;
            }
            LogAll();
        }

        /// <summary>The running totals, one line each (the 0s a fitted run starts with).</summary>
        internal void LogAll() {
            Log?.Invoke(Id + ".ball", Balls.ToString(CultureInfo.InvariantCulture));
            Log?.Invoke(Id + ".water", (loggedTenths / 10.0).ToString("0.0", CultureInfo.InvariantCulture));
        }

        /// <summary>Keep <paramref name="ball"/> in the well and count it; false when it was already caught.</summary>
        public bool Catch(PayloadBall ball) {
            if (ball == null || ball.Caught) return false;
            ball.Catch(transform);
            Balls++;
            Log?.Invoke(Id + ".ball", Balls.ToString(CultureInfo.InvariantCulture));
            Debug.Log($"CRANE_PAYLOAD_DELIVERED hull={Id} payload=ball count={Balls}");
            return true;
        }

        internal void Entered(Collider other) {
            PayloadBall ball = other.GetComponentInParent<PayloadBall>();
            if (ball != null && ball.Settling) Catch(ball);
        }

        public void WaterHit() => lastWater = now;

        void FixedUpdate() => Step(Time.fixedDeltaTime);

        /// <summary>Advance the water clock by <paramref name="dt"/>; it runs while droplets keep landing.</summary>
        public void Step(double dt) {
            now += dt;
            if (now - lastWater > WaterGapS) return;
            WaterSeconds += dt;
            int tenths = (int)Math.Floor(WaterSeconds * 10 + 1e-9);
            if (tenths == loggedTenths) return;
            loggedTenths = tenths;
            Log?.Invoke(Id + ".water", (tenths / 10.0).ToString("0.0", CultureInfo.InvariantCulture));
            if (tenths == 30) Debug.Log($"CRANE_PAYLOAD_DELIVERED hull={Id} payload=water seconds=3.0");
        }

        public void CaptureEpisodeInitialState() { }

        public void ResetEpisode(in CraneEpisodeResetContext context, CraneEpisodeResetPhase phase) {
            if (phase != CraneEpisodeResetPhase.BeforePhysics) return;
            Balls = 0;
            WaterSeconds = 0;
            loggedTenths = 0;
            lastWater = double.NegativeInfinity;
            LogAll();
        }
    }

    /// <summary>The catch volume's trigger, forwarded to its hull's receiver.</summary>
    public sealed class PayloadCatch : MonoBehaviour {
        public PayloadReceiver Receiver;

        void OnTriggerEnter(Collider other) {
            if (Receiver != null) Receiver.Entered(other);
        }
    }
}
