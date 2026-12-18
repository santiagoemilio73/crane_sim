using System.Collections.Generic;
using NUnit.Framework;
using Sim.Controllers.Payload;
using UnityEngine;

namespace Sim.Course.Tests {
    /// <summary>A supply-drop hull's receiver: the lines it logs for the referee (Tools/Sim/course_truth.py
    /// deliveries: running totals, 0s at the start), the catch volume it adds, a caught ball counted once,
    /// and the water clock that runs only while droplets keep landing.</summary>
    public sealed class PayloadReceiverTests {
        readonly List<GameObject> made = new List<GameObject>();
        readonly List<(string id, string value)> lines = new List<(string, string)>();

        PayloadReceiver Hull(string id = "supply_drop.ball1") {
            var hull = new GameObject(id);
            made.Add(hull);
            hull.transform.position = new Vector3(4f, 0f, 7f);
            PayloadReceiver receiver = PayloadReceiver.Attach(hull, id, 0.55f, 0.3f);
            receiver.Log = (i, v) => lines.Add((i, v));
            return receiver;
        }

        [TearDown]
        public void Clean() {
            foreach (GameObject go in made)
                if (go != null) Object.DestroyImmediate(go);
            made.Clear();
            lines.Clear();
            foreach (PayloadBall ball in Object.FindObjectsByType<PayloadBall>(FindObjectsInactive.Include))
                Object.DestroyImmediate(ball.gameObject);
        }

        [Test]
        public void AFittedHullStartsWithZerosAndHasACatchVolumeOverItsDeck() {
            PayloadReceiver receiver = Hull();
            receiver.LogAll();
            CollectionAssert.AreEqual(new[] { ("supply_drop.ball1.ball", "0"), ("supply_drop.ball1.water", "0.0") }, lines);
            BoxCollider box = receiver.GetComponentInChildren<BoxCollider>();
            Assert.IsNotNull(box);
            UnityEngine.Physics.SyncTransforms();
            Assert.IsTrue(box.isTrigger);
            Assert.AreEqual(0.3f + PayloadReceiver.CatchHeight / 2f, box.transform.position.y, 1e-5f, "centred over the deck");
            Assert.AreEqual(1.4f * 0.55f, box.bounds.size.x, 1e-3f);
            Assert.IsNotNull(box.GetComponent<PayloadCatch>());
        }

        [Test]
        public void ACaughtBallIsCountedOnceAndStays() {
            PayloadReceiver receiver = Hull();
            PayloadBall ball = PayloadBall.Spawn(new Vector3(4f, 0.4f, 7f), Vector3.down, null, -5f);
            Assert.IsTrue(receiver.Catch(ball));
            Assert.IsFalse(receiver.Catch(ball), "already caught");
            Assert.AreEqual(1, receiver.Balls);
            Assert.IsTrue(ball.Caught);
            Assert.IsTrue(ball.Body.isKinematic);
            Assert.AreEqual(receiver.transform, ball.transform.parent);
            CollectionAssert.AreEqual(new[] { ("supply_drop.ball1.ball", "1") }, lines);
        }

        [Test]
        public void ABallRisingThroughTheVolumeIsNotCaught() {
            PayloadReceiver receiver = Hull();
            PayloadBall rising = PayloadBall.Spawn(new Vector3(4f, 0.4f, 7f), Vector3.up * 2f, null, -5f);
            receiver.Entered(rising.GetComponent<Collider>());
            Assert.AreEqual(0, receiver.Balls);
            PayloadBall falling = PayloadBall.Spawn(new Vector3(4f, 0.4f, 7f), Vector3.down, null, -5f);
            receiver.Entered(falling.GetComponent<Collider>());
            Assert.AreEqual(1, receiver.Balls);
        }

        [Test]
        public void SprayOnAHullRunsItsWaterClock() {
            var boat = new GameObject("boat");
            made.Add(boat);
            var gun = boat.AddComponent<WaterGun>();
            gun.Configure(boat.transform, PayloadFlags.WaterMount, PayloadFlags.WaterSpeed, PayloadFlags.WaterPitchDeg, 40f, 1f);
            // a hull-sized block 3.0 m off the bow (the team's water standoff), with its receiver
            Vector3 bow = PayloadGeometry.MountWorld(Vector3.zero, Quaternion.identity, Vector3.right);
            GameObject hull = GameObject.CreatePrimitive(PrimitiveType.Cube);
            made.Add(hull);
            hull.transform.position = bow * 3.0f + Vector3.up * 0.2f;
            hull.transform.rotation = Quaternion.LookRotation(bow);
            hull.transform.localScale = new Vector3(1.2f, 1.2f, 0.6f);
            PayloadReceiver receiver = PayloadReceiver.Attach(hull, "supply_drop.water1", 0.55f, 0.3f);
            receiver.Log = (i, v) => lines.Add((i, v));
            UnityEngine.Physics.SyncTransforms();
            for (int k = 0; k < 200; k++) {   // 4 s of spray, the command refreshed every 0.2 s
                if (k % 10 == 0) gun.Command(1.0);
                gun.Step(0.02f);
                receiver.Step(0.02);
            }
            Assert.Greater(gun.Hits, 60, "the spray lands on the hull");
            Assert.Greater(receiver.WaterSeconds, 3.0, "enough for a delivery (course_truth.WATER_HIT_S)");
            Assert.Less(receiver.WaterSeconds, 4.01);
            Assert.AreEqual("supply_drop.water1.water", lines[lines.Count - 1].id);
        }

        [Test]
        public void TheWaterClockRunsOnlyWhileDropletsKeepLanding() {
            PayloadReceiver receiver = Hull("supply_drop.water1");
            // droplets every 0.1 s (gaps under WaterGapS) for 3.2 s: every step counts; the last lands at 3.10 s
            for (int k = 0; k < 160; k++) {
                if (k % 5 == 0) receiver.WaterHit();
                receiver.Step(0.02);
            }
            Assert.AreEqual(3.2, receiver.WaterSeconds, 1e-6);
            // no more droplets: the clock runs on until WaterGapS (0.25 s) after the last one, to 3.34 s
            for (int k = 0; k < 50; k++) receiver.Step(0.02);
            Assert.AreEqual(3.34, receiver.WaterSeconds, 0.021, "runs to the gap after the last droplet, then stops");
            double held = receiver.WaterSeconds;
            for (int k = 0; k < 50; k++) receiver.Step(0.02);
            Assert.AreEqual(held, receiver.WaterSeconds, 1e-9, "a pause past the gap stops it");
            Assert.AreEqual("supply_drop.water1.water", lines[lines.Count - 1].id);
            Assert.AreEqual(System.Math.Floor(held * 10) / 10, double.Parse(lines[lines.Count - 1].value,
                System.Globalization.CultureInfo.InvariantCulture), 1e-9, "the last line is the total, by tenths");
            Assert.IsTrue(lines.TrueForAll(l => l.id == "supply_drop.water1.water"));
        }
    }
}
